"""HTTP(S) egress for an isolated task network. No workspace or permanent mounts.

Resolve once, validate every answer, then connect to the validated numeric address.
The task has no public route; changing its proxy variables cannot bypass this policy.
"""
import ipaddress
import base64
import http.client
import json
import os
import select
import socket
import socketserver
import ssl
import struct
import sys
import threading
import time
from collections import OrderedDict
from concurrent.futures import Future
from http.server import BaseHTTPRequestHandler
from urllib.parse import unquote, urlencode, urlsplit, urlunsplit


MAX_CONNECTIONS = 48
CONNECTION_WAIT_TIMEOUT = 2
TUNNEL_START_TIMEOUT = 10
RELAY_IDLE_TIMEOUT = 30
DNS_CACHE_MAX_ENTRIES = 256
DNS_CACHE_MAX_TTL = 60
_fake_ranges = tuple(ipaddress.ip_network(prefix) for prefix in ('198.18.0.0/15', '2001:2::/48'))
_transition_ranges = tuple(ipaddress.ip_network(prefix) for prefix in ('2002::/16', '64:ff9b::/96', '64:ff9b:1::/48'))
_tls_context = None
_tls_lock = threading.Lock()
_dns_cache = OrderedDict()
_dns_inflight = {}
_dns_lock = threading.Lock()


def tls_context():
    """Share trust roots and TLS settings; never mutate this context after creation."""
    global _tls_context
    if _tls_context is None:
        with _tls_lock:
            if _tls_context is None:
                _tls_context = ssl.create_default_context()
    return _tls_context


def upstream_url():
    return os.environ.get('PLAYGROUND_UPSTREAM_PROXY', '').strip()


def read_exact(connection, count):
    data = b''
    while len(data) < count:
        chunk = connection.recv(count - len(data))
        if not chunk:
            raise OSError('Upstream proxy closed the connection')
        data += chunk
    return data


def upstream_socket(host, port):
    try:
        return socket.create_connection((host, port), timeout=15)
    except socket.gaierror:
        if host.lower().rstrip('.') != 'host.docker.internal':
            raise
        # Native Linux Docker does not provide Desktop's host DNS alias. Only the
        # trusted upstream may use the gateway; task destinations stay blocked.
        try:
            with open('/proc/net/route', encoding='ascii') as routes:
                gateways = [line.split() for line in routes.read().splitlines()[1:]]
            gateways = [route for route in gateways if route[1] == '00000000' and route[7] == '00000000'
                        and int(route[3], 16) & 2 and int(route[2], 16)]
            route = min(gateways, key=lambda item: int(item[6]))
            gateway = socket.inet_ntoa(struct.pack('<I', int(route[2], 16)))
        except (OSError, ValueError, IndexError) as error:
            raise OSError('Cannot locate the upstream host gateway') from error
        return socket.create_connection((gateway, port), timeout=15)


def upstream_connect(address, port):
    """Tunnel to a validated numeric destination. Never delegate destination DNS."""
    target = ipaddress.ip_address(address)
    proxy = urlsplit(upstream_url())
    if proxy.scheme not in ('http', 'https', 'socks5') or not proxy.hostname or proxy.path not in ('', '/') or proxy.query or proxy.fragment:
        raise OSError('Invalid upstream proxy configuration')
    proxy_port = proxy.port or (1080 if proxy.scheme == 'socks5' else 443 if proxy.scheme == 'https' else 80)
    connection = upstream_socket(proxy.hostname, proxy_port)
    try:
        if proxy.scheme == 'https':
            connection = tls_context().wrap_socket(connection, server_hostname=proxy.hostname)
        username = unquote(proxy.username or '')
        password = unquote(proxy.password or '')
        if proxy.scheme == 'socks5':
            auth = bool(proxy.username is not None)
            connection.sendall(b'\x05\x01' + (b'\x02' if auth else b'\x00'))
            if read_exact(connection, 2) != (b'\x05\x02' if auth else b'\x05\x00'):
                raise OSError('Upstream SOCKS5 authentication method rejected')
            if auth:
                user, secret = username.encode(), password.encode()
                if not 1 <= len(user) <= 255 or len(secret) > 255:
                    raise OSError('Invalid upstream SOCKS5 credentials')
                connection.sendall(b'\x01' + bytes([len(user)]) + user + bytes([len(secret)]) + secret)
                if read_exact(connection, 2) != b'\x01\x00':
                    raise OSError('Upstream SOCKS5 authentication failed')
            connection.sendall(b'\x05\x01\x00' + (b'\x01' if target.version == 4 else b'\x04') + target.packed + struct.pack('!H', port))
            header = read_exact(connection, 4)
            if header[:3] != b'\x05\x00\x00' or header[3] not in (1, 3, 4):
                raise OSError('Upstream SOCKS5 connection rejected')
            size = 4 if header[3] == 1 else 16 if header[3] == 4 else read_exact(connection, 1)[0]
            read_exact(connection, size + 2)
        else:
            authority = ('[' + str(target) + ']' if target.version == 6 else str(target)) + ':' + str(port)
            request = 'CONNECT ' + authority + ' HTTP/1.1\r\nHost: ' + authority + '\r\n'
            if proxy.username is not None:
                request += 'Proxy-Authorization: Basic ' + base64.b64encode((username + ':' + password).encode()).decode('ascii') + '\r\n'
            connection.sendall((request + '\r\n').encode('ascii'))
            response = bytearray()
            while not response.endswith(b'\r\n\r\n'):
                if len(response) >= 16384:
                    raise OSError('Upstream proxy response too large')
                response.extend(read_exact(connection, 1))
            status = bytes(response).split(b'\r\n', 1)[0].split()
            if len(status) < 2 or status[1] != b'200':
                raise OSError('Upstream HTTP proxy connection rejected')
        return connection
    except BaseException:
        connection.close()
        raise


def validate_public_ips(addresses):
    if not addresses:
        raise ValueError('Destination has no addresses')
    for ip in addresses:
        # Reject transition formats too; their embedded IPv4 can route into private networks.
        transition = any(ip in prefix for prefix in _transition_ranges)
        if not ip.is_global or ip.is_multicast or transition or getattr(ip, 'teredo', None) or str(ip) == '168.63.129.16':
            raise ValueError('Private, host and special-use destinations are blocked')


def query_doh(name):
    context = tls_context()
    # Supplying the context also prevents HTTPSConnection allocating its own trust store.
    connection = http.client.HTTPSConnection('1.1.1.1', timeout=15, context=context)
    try:
        if upstream_url():
            tunnel = upstream_connect('1.1.1.1', 443)
            try:
                connection.sock = context.wrap_socket(tunnel, server_hostname='1.1.1.1')
            except BaseException:
                tunnel.close()
                raise
        connection.request('GET', '/dns-query?' + urlencode({'name': name, 'type': 'A'}),
                           headers={'Accept': 'application/dns-json'})
        response = connection.getresponse()
        body = response.read(65537)
        if response.status != 200 or len(body) > 65536:
            raise OSError('Public DNS unavailable')
        answer = json.loads(body)
        if answer.get('Status') != 0:
            raise OSError('Public DNS lookup failed')
        records = [item for item in answer.get('Answer', []) if item.get('type') in (1, 5, 28)]
        addresses = tuple(ipaddress.ip_address(item['data']) for item in records if item['type'] in (1, 28))
        # Never cache empty, mixed or blocked answers, even when called outside connect().
        validate_public_ips(addresses)
        ttl = DNS_CACHE_MAX_TTL
        for item in records:
            value = item.get('TTL', 0)
            # CNAME expiry also limits the address lifetime. Missing/invalid TTLs disable caching.
            ttl = min(ttl, value if type(value) is int and value >= 0 else 0)
        return addresses, ttl
    finally:
        connection.close()


def doh_addresses(name):
    # Credentials and routing settings must not share DNS results across upstreams.
    key = (upstream_url(), name)
    with _dns_lock:
        cached = _dns_cache.get(key)
        if cached is not None:
            expires, addresses = cached
            if time.monotonic() < expires:
                _dns_cache.move_to_end(key)
                return addresses
            del _dns_cache[key]
        lookup = _dns_inflight.get(key)
        owner = lookup is None
        if owner:
            lookup = _dns_inflight[key] = Future()
    if not owner:
        # Share the in-flight result even for TTL zero, without holding the cache lock.
        return lookup.result()
    try:
        addresses, ttl = query_doh(name)
        if ttl > 0:
            with _dns_lock:
                _dns_cache[key] = (time.monotonic() + ttl, addresses)
                while len(_dns_cache) > DNS_CACHE_MAX_ENTRIES:
                    _dns_cache.popitem(last=False)
        lookup.set_result(addresses)
        return addresses
    except BaseException as error:
        lookup.set_exception(error)
        raise
    finally:
        with _dns_lock:
            del _dns_inflight[key]


def resolve_addresses(host, port):
    try:
        addresses = [ipaddress.ip_address(host)]
    except ValueError:
        # Proxy mode must resolve through the upstream too: local DNS can return
        # polluted public addresses or transition IPv6 addresses for blocked sites.
        # Direct mode retains system DNS with the existing fake-IP DoH fallback.
        if not upstream_url():
            resolved = socket.getaddrinfo(host, port, type=socket.SOCK_STREAM)
            if not any(any(ipaddress.ip_address(item[4][0]) in prefix for prefix in _fake_ranges) for item in resolved):
                return resolved
        name = host.encode('idna').decode('ascii').lower().rstrip('.')
        if not name or len(name) > 253:
            raise ValueError('Invalid hostname')
        addresses = doh_addresses(name)
    return [(socket.AF_INET6 if ip.version == 6 else socket.AF_INET, socket.SOCK_STREAM, 6, '',
             (str(ip), port, 0, 0) if ip.version == 6 else (str(ip), port)) for ip in addresses]


def public_addresses(host, port):
    if port not in (80, 443) or not host or '%' in host:
        raise ValueError('Only public HTTP(S) destinations on ports 80 and 443 are allowed')
    hostname = host.lower().rstrip('.')
    if hostname in ('localhost', 'host.docker.internal', 'gateway.docker.internal') or hostname.endswith(('.localhost', '.local', '.internal')):
        raise ValueError('Host and internal names are blocked')
    addresses = resolve_addresses(host, port)
    # Revalidate cached answers on every use, before opening any destination connection.
    validate_public_ips(tuple(ipaddress.ip_address(item[4][0]) for item in addresses))
    return addresses


def connect(host, port):
    error = None
    for family, kind, protocol, _, address in public_addresses(host, port):
        if upstream_url():
            try:
                return upstream_connect(address[0], port)
            except OSError as failure:
                error = failure
                continue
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
            # A CONNECT without any tunnel bytes need not hold a worker for the
            # full transfer idle allowance. Once traffic starts, allow stalls.
            relay_timeout = TUNNEL_START_TIMEOUT if tunnel else RELAY_IDLE_TIMEOUT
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
                    pending = isinstance(remote, ssl.SSLSocket) and remote.pending() > 0
                    ready, _, _ = select.select([self.connection, remote], [], [], 0 if pending else relay_timeout)
                    if pending and remote not in ready:
                        ready.append(remote)
                    if not ready:
                        return
                    for source in ready:
                        chunk = source.recv(65536)
                        if not chunk:
                            return
                        (remote if source is self.connection else self.connection).sendall(chunk)
                        relay_timeout = RELAY_IDLE_TIMEOUT
            except OSError:
                return


class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True
    request_queue_size = 64

    def __init__(self, *args, **kwargs):
        self.slots = threading.BoundedSemaphore(MAX_CONNECTIONS)
        super().__init__(*args, **kwargs)

    def process_request(self, request, address):
        # Wait in the accept loop: existing workers can finish while bursts stay
        # in the bounded TCP backlog, without allocating queued worker threads.
        if not self.slots.acquire(timeout=CONNECTION_WAIT_TIMEOUT):
            try:
                # Respond in the accept loop so overload cannot create extra worker threads.
                request.settimeout(1)
                request.sendall(b'HTTP/1.1 503 Service Unavailable\r\nConnection: close\r\n'
                                b'Retry-After: 1\r\nContent-Length: 0\r\n\r\n')
            except OSError:
                pass
            finally:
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
