"""HTTP(S) egress for an isolated task network. No workspace or host mounts.

Resolve once, validate every answer, then connect to the validated numeric address.
The task has no public route; changing its proxy variables cannot bypass this policy.
"""
import ipaddress
import http.client
import json
import select
import socket
import socketserver
import sys
import threading
from http.server import BaseHTTPRequestHandler
from urllib.parse import urlencode, urlsplit, urlunsplit


def resolve_addresses(host, port):
    try:
        addresses = [ipaddress.ip_address(host)]
    except ValueError:
        # Pin validated system DNS answers. Some development hosts replace all
        # answers with benchmark-range fake IPs; only that case uses public DoH.
        resolved = socket.getaddrinfo(host, port, type=socket.SOCK_STREAM)
        fake_ranges = [ipaddress.ip_network('198.18.0.0/15'), ipaddress.ip_network('2001:2::/48')]
        if not any(any(ipaddress.ip_address(item[4][0]) in prefix for prefix in fake_ranges) for item in resolved):
            return resolved
        name = host.encode('idna').decode('ascii')
        if len(name) > 253:
            raise ValueError('Invalid hostname')
        connection = http.client.HTTPSConnection('1.1.1.1', timeout=15)
        try:
            connection.request('GET', '/dns-query?' + urlencode({'name': name, 'type': 'A'}),
                               headers={'Accept': 'application/dns-json'})
            response = connection.getresponse()
            body = response.read(65537)
            if response.status != 200 or len(body) > 65536:
                raise OSError('Public DNS unavailable')
            answer = json.loads(body)
            if answer.get('Status') != 0:
                raise OSError('Public DNS lookup failed')
            addresses = [ipaddress.ip_address(item['data']) for item in answer.get('Answer', []) if item.get('type') == 1]
        finally:
            connection.close()
    return [(socket.AF_INET6 if ip.version == 6 else socket.AF_INET, socket.SOCK_STREAM, 6, '',
             (str(ip), port, 0, 0) if ip.version == 6 else (str(ip), port)) for ip in addresses]


def public_addresses(host, port):
    if port not in (80, 443) or not host or '%' in host:
        raise ValueError('Only public HTTP(S) destinations on ports 80 and 443 are allowed')
    hostname = host.lower().rstrip('.')
    if hostname in ('localhost', 'host.docker.internal', 'gateway.docker.internal') or hostname.endswith(('.localhost', '.local', '.internal')):
        raise ValueError('Host and internal names are blocked')
    addresses = resolve_addresses(host, port)
    if not addresses:
        raise ValueError('Destination has no addresses')
    for family, _, _, _, address in addresses:
        ip = ipaddress.ip_address(address[0])
        # Reject transition formats too; their embedded IPv4 can route into private networks.
        transition = any(ip in ipaddress.ip_network(prefix) for prefix in ('2002::/16', '64:ff9b::/96', '64:ff9b:1::/48'))
        if not ip.is_global or ip.is_multicast or transition or getattr(ip, 'teredo', None) or address[0] == '168.63.129.16':
            raise ValueError('Private, host and special-use destinations are blocked')
    return addresses


def connect(host, port):
    error = None
    for family, kind, protocol, _, address in public_addresses(host, port):
        connection = socket.socket(family, kind, protocol)
        connection.settimeout(15)
        try:
            connection.connect(address)
            return connection
        except OSError as failure:
            error = failure
            connection.close()
    raise error or OSError('Destination unreachable')


class Proxy(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    # Do not buffer body bytes before handing the connection to the relay.
    rbufsize = 0
    timeout = 15

    def log_message(self, *_):
        pass

    def do_CONNECT(self):
        self.forward(tunnel=True)

    def do_GET(self):
        self.forward(tunnel=False)

    do_HEAD = do_POST = do_PUT = do_PATCH = do_DELETE = do_OPTIONS = do_GET

    def forward(self, tunnel):
        self.close_connection = True
        try:
            target = urlsplit('//' + self.path if tunnel else self.path)
            if (not tunnel and target.scheme != 'http') or target.username or target.password or target.fragment:
                raise ValueError('Invalid proxy destination')
            host, port = target.hostname, target.port or (443 if tunnel else 80)
            remote = connect(host, port)
        except (ValueError, UnicodeError):
            self.send_error(403, 'Destination blocked')
            return
        except OSError:
            self.send_error(502, 'Destination unavailable')
            return
        with remote:
            if tunnel:
                self.send_response(200, 'Connection established')
                self.end_headers()
                self.wfile.flush()
            else:
                path = urlunsplit(('', '', target.path or '/', target.query, ''))
                headers = [(key, value) for key, value in self.headers.items()
                           if key.lower() not in ('proxy-authorization', 'proxy-connection', 'host', 'connection')]
                authority = '[' + host + ']' if ':' in host else host
                if port != 80:
                    authority += ':' + str(port)
                headers.extend([('Host', authority), ('Connection', 'close')])
                message = self.command + ' ' + path + ' HTTP/1.1\r\n'
                message += ''.join(key + ': ' + value + '\r\n' for key, value in headers) + '\r\n'
                remote.sendall(message.encode('latin-1'))
            try:
                while True:
                    ready, _, _ = select.select([self.connection, remote], [], [], 120)
                    if not ready:
                        return
                    for source in ready:
                        chunk = source.recv(65536)
                        if not chunk:
                            return
                        (remote if source is self.connection else self.connection).sendall(chunk)
            except OSError:
                return


class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True
    slots = threading.BoundedSemaphore(24)

    def process_request(self, request, address):
        if not self.slots.acquire(blocking=False):
            self.shutdown_request(request)
            return
        try:
            super().process_request(request, address)
        except BaseException:
            self.slots.release()
            raise

    def process_request_thread(self, request, address):
        try:
            super().process_request_thread(request, address)
        finally:
            self.slots.release()


if __name__ == '__main__':
    # Bind only to the alias on the isolated network, never the public interface.
    address = socket.gethostbyname(sys.argv[1])
    with Server((address, 3128), Proxy) as server:
        server.serve_forever()
