"""Focused policy checks without network access."""
import importlib.util
import io
import ipaddress
import json
import os
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import socket
import threading
import unittest
from unittest.mock import patch, Mock

spec = importlib.util.spec_from_file_location('egress_proxy', Path(__file__).parents[2] / 'Runtime/proxy.py')
proxy = importlib.util.module_from_spec(spec)
spec.loader.exec_module(proxy)


class ProxyPolicy(unittest.TestCase):
    def setUp(self):
        environment = patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': ''})
        environment.start()
        self.addCleanup(environment.stop)
        with proxy._dns_lock:
            proxy._dns_cache.clear()

    def test_private_special_and_mixed_answers_rejected(self):
        for ip in ['127.0.0.1', '10.0.0.1', '172.16.0.1', '192.168.1.1', '169.254.169.254', '100.100.100.200',
                   '168.63.129.16', '0.0.0.0', '224.0.0.1', '::1', 'fc00::1', 'fe80::1', 'ff02::1',
                   '::ffff:127.0.0.1', '2002:7f00:1::', '64:ff9b::7f00:1', '64:ff9b:1::a00:1']:
            with self.subTest(ip=ip), patch.object(proxy, 'resolve_addresses', return_value=[
                (socket.AF_INET, socket.SOCK_STREAM, 6, '', ('1.1.1.1', 443)),
                (socket.AF_INET6 if ':' in ip else socket.AF_INET, socket.SOCK_STREAM, 6, '', (ip, 443))
            ]), patch.object(socket, 'socket') as create:
                with self.assertRaises(ValueError): proxy.connect('untrusted.example', 443)
                create.assert_not_called()

    def test_only_web_ports_and_unscoped_hosts(self):
        for host, port in [('public.example', 22), ('public.example', 2375), ('fe80::1%eth0', 443), ('', 80),
                           ('host.docker.internal', 80), ('localhost.', 443), ('metadata.google.internal', 80)]:
            with self.subTest(host=host, port=port), patch.object(proxy, 'resolve_addresses') as resolve:
                with self.assertRaises(ValueError): proxy.public_addresses(host, port)
                resolve.assert_not_called()

    def test_public_connection_uses_pinned_address(self):
        answer = (socket.AF_INET, socket.SOCK_STREAM, 6, '', ('1.1.1.1', 443))
        connection = Mock()
        with patch.object(proxy, 'resolve_addresses', return_value=[answer]) as resolve, patch.object(socket, 'socket', return_value=connection):
            self.assertIs(proxy.connect('public.example', 443), connection)
            resolve.assert_called_once_with('public.example', 443)
            connection.connect.assert_called_once_with(('1.1.1.1', 443))

    def test_fake_ip_uses_tls_numeric_resolver(self):
        response = Mock(status=200)
        response.read.return_value = b'{"Status":0,"Answer":[{"type":5,"data":"alias.example"},{"type":1,"data":"1.1.1.1"}]}'
        connection = Mock()
        connection.getresponse.return_value = response
        context = Mock()
        with patch.object(proxy, 'tls_context', return_value=context), patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection) as create, patch.object(socket, 'getaddrinfo', return_value=[
            (socket.AF_INET, socket.SOCK_STREAM, 6, '', ('198.18.0.1', 443))
        ]) as system_dns:
            self.assertEqual(proxy.resolve_addresses('public.example', 443), [(socket.AF_INET, socket.SOCK_STREAM, 6, '', ('1.1.1.1', 443))])
            create.assert_called_once_with('1.1.1.1', timeout=15, context=context)
            connection.request.assert_called_once_with('GET', '/dns-query?name=public.example&type=A', headers={'Accept': 'application/dns-json'})
            connection.close.assert_called_once()
            system_dns.assert_called_once_with('public.example', 443, type=socket.SOCK_STREAM)

    def test_system_public_dns_needs_no_doh(self):
        answer = [(socket.AF_INET, socket.SOCK_STREAM, 6, '', ('1.1.1.1', 443))]
        with patch.object(socket, 'getaddrinfo', return_value=answer), patch.object(proxy.http.client, 'HTTPSConnection') as doh:
            self.assertEqual(proxy.public_addresses('public.example', 443), answer)
            doh.assert_not_called()

    def test_http_upstream_auth_and_numeric_destination(self):
        connection = TunnelSocket(b'HTTP/1.1 200 Connection established\r\n\r\nremaining-tunnel-bytes')
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://user:p%40ss@host.docker.internal:7890'}), patch.object(socket, 'create_connection', return_value=connection) as create:
            self.assertIs(proxy.upstream_connect('1.1.1.1', 443), connection)
            create.assert_called_once_with(('host.docker.internal', 7890), timeout=15)
            self.assertEqual(connection.sent, [b'CONNECT 1.1.1.1:443 HTTP/1.1\r\nHost: 1.1.1.1:443\r\nProxy-Authorization: Basic dXNlcjpwQHNz\r\n\r\n'])
            self.assertEqual(connection.recv(100), b'remaining-tunnel-bytes')
            self.assertFalse(connection.closed)

    def test_https_upstream_validates_proxy_tls_name(self):
        connection = TunnelSocket(b'HTTP/1.1 200 OK\r\n\r\n')
        context = Mock()
        context.wrap_socket.return_value = connection
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'https://proxy.example:8443'}), patch.object(socket, 'create_connection', return_value=connection), patch.object(proxy, 'tls_context', return_value=context):
            self.assertIs(proxy.upstream_connect('2606:4700:4700::1111', 443), connection)
            context.wrap_socket.assert_called_once_with(connection, server_hostname='proxy.example')
            self.assertIn(b'CONNECT [2606:4700:4700::1111]:443 HTTP/1.1', connection.sent[0])

    def test_socks5_numeric_ipv4_and_ipv6_and_auth(self):
        cases = [('', '1.1.1.1', b'\x05\x00', [b'\x05\x01\x00', b'\x05\x01\x00\x01\x01\x01\x01\x01\x01\xbb']),
                 ('user:p%40ss@', '2606:4700:4700::1111', b'\x05\x02\x01\x00', [b'\x05\x01\x02', b'\x01\x04user\x04p@ss', b'\x05\x01\x00\x04' + socket.inet_pton(socket.AF_INET6, '2606:4700:4700::1111') + b'\x01\xbb'])]
        for auth, address, response, expected in cases:
            with self.subTest(auth=bool(auth)), patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'socks5://' + auth + 'proxy.example:1080'}):
                connection = TunnelSocket(response + b'\x05\x00\x00\x01\x7f\x00\x00\x01\x00\x00')
                with patch.object(socket, 'create_connection', return_value=connection):
                    self.assertIs(proxy.upstream_connect(address, 443), connection)
                self.assertEqual(connection.sent, expected)

    def test_upstream_errors_close_connection_and_never_fall_back(self):
        for address, reply in [('http://proxy.example', b'HTTP/1.1 407 Authentication required\r\n\r\n'),
                               ('socks5://proxy.example', b'\x05\xff')]:
            with self.subTest(address=address), patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': address}):
                connection = TunnelSocket(reply)
                with patch.object(socket, 'create_connection', return_value=connection):
                    with self.assertRaises(OSError):
                        proxy.upstream_connect('1.1.1.1', 443)
                self.assertTrue(connection.closed)
        answer = [(socket.AF_INET, socket.SOCK_STREAM, 6, '', ('1.1.1.1', 443))]
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://proxy.example'}), patch.object(proxy, 'public_addresses', return_value=answer), patch.object(proxy, 'upstream_connect', side_effect=OSError('down')) as upstream, patch.object(socket, 'socket') as direct:
            with self.assertRaises(OSError): proxy.connect('public.example', 443)
            upstream.assert_called_once_with('1.1.1.1', 443)
            direct.assert_not_called()

    def test_private_destinations_blocked_before_upstream(self):
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://proxy.example'}), patch.object(proxy, 'upstream_connect') as upstream:
            for host in ['127.0.0.1', '10.0.0.1', 'host.docker.internal', '169.254.169.254']:
                with self.subTest(host=host), self.assertRaises(ValueError): proxy.connect(host, 443)
            upstream.assert_not_called()

    def test_fake_ip_doh_uses_upstream_tunnel(self):
        response = Mock(status=200)
        response.read.return_value = b'{"Status":0,"Answer":[{"type":1,"data":"1.1.1.1"}]}'
        connection = Mock()
        connection.getresponse.return_value = response
        tunnel, wrapped = Mock(), Mock()
        context = Mock()
        context.wrap_socket.return_value = wrapped
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'socks5://proxy.example'}), patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection) as create, patch.object(socket, 'getaddrinfo', return_value=[(socket.AF_INET, socket.SOCK_STREAM, 6, '', ('198.18.0.1', 443))]), patch.object(proxy, 'upstream_connect', return_value=tunnel) as upstream, patch.object(proxy, 'tls_context', return_value=context):
            self.assertEqual(proxy.resolve_addresses('public.example', 443)[0][4], ('1.1.1.1', 443))
            upstream.assert_called_once_with('1.1.1.1', 443)
            context.wrap_socket.assert_called_once_with(tunnel, server_hostname='1.1.1.1')
            create.assert_called_once_with('1.1.1.1', timeout=15, context=context)
            self.assertIs(connection.sock, wrapped)
            connection.close.assert_called_once()

    def test_upstream_uses_doh_instead_of_polluted_system_dns(self):
        response = Mock(status=200)
        response.read.return_value = b'{"Status":0,"Answer":[{"type":1,"data":"142.250.72.196"}]}'
        connection = Mock()
        connection.getresponse.return_value = response
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://host.docker.internal:7897'}), \
                patch.object(socket, 'getaddrinfo', return_value=[(socket.AF_INET6, socket.SOCK_STREAM, 6, '', ('2001::1', 443))]) as local, \
                patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection), \
                patch.object(proxy, 'upstream_connect') as upstream, patch.object(proxy, 'tls_context'):
            self.assertEqual(proxy.public_addresses('www.google.com', 443), [(socket.AF_INET, socket.SOCK_STREAM, 6, '', ('142.250.72.196', 443))])
            local.assert_not_called()
            upstream.assert_called_once_with('1.1.1.1', 443)
            connection.request.assert_called_once_with('GET', '/dns-query?name=www.google.com&type=A', headers={'Accept': 'application/dns-json'})

    def test_upstream_doh_private_answer_is_still_blocked(self):
        response = Mock(status=200)
        response.read.return_value = b'{"Status":0,"Answer":[{"type":1,"data":"142.250.72.196"},{"type":1,"data":"127.0.0.1"}]}'
        connection = Mock()
        connection.getresponse.return_value = response
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://proxy.example'}), \
                patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection), \
                patch.object(proxy, 'upstream_connect') as upstream, patch.object(proxy, 'tls_context'):
            with self.assertRaises(ValueError):
                proxy.connect('www.google.com', 443)
            upstream.assert_called_once_with('1.1.1.1', 443)


class ProxyResources(unittest.TestCase):
    setUp = ProxyPolicy.setUp

    def doh_connection(self, records):
        response = Mock(status=200)
        response.read.return_value = json.dumps({'Status': 0, 'Answer': records}).encode()
        connection = Mock()
        connection.getresponse.return_value = response
        return connection

    def test_doh_cache_respects_address_and_cname_ttl_and_pins_port(self):
        for address_ttl, cname_ttl in [(5, 20), (20, 5), (600, 600)]:
            with self.subTest(address_ttl=address_ttl, cname_ttl=cname_ttl):
                self.setUp_cache()
                connection = self.doh_connection([
                    {'type': 5, 'data': 'alias.example', 'TTL': cname_ttl},
                    {'type': 1, 'data': '1.1.1.1', 'TTL': address_ttl}])
                now = Mock(return_value=100)
                ttl = min(address_ttl, cname_ttl, 60)
                with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://proxy.example'}), \
                        patch.object(proxy, 'tls_context'), patch.object(proxy, 'upstream_connect'), \
                        patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection) as create, \
                        patch.object(proxy.time, 'monotonic', now):
                    self.assertEqual(proxy.resolve_addresses('PUBLIC.example.', 443)[0][4], ('1.1.1.1', 443))
                    now.return_value = 100 + ttl - 0.01
                    self.assertEqual(proxy.resolve_addresses('public.example', 80)[0][4], ('1.1.1.1', 80))
                    self.assertEqual(create.call_count, 1)
                    now.return_value = 100 + ttl
                    self.assertEqual(proxy.resolve_addresses('public.example', 443)[0][4], ('1.1.1.1', 443))
                    self.assertEqual(create.call_count, 2)
                    self.assertEqual(connection.close.call_count, 2)

    def setUp_cache(self):
        with proxy._dns_lock:
            proxy._dns_cache.clear()

    def test_zero_missing_and_invalid_ttl_are_not_cached(self):
        for ttl in [0, -1, None, '30', True, 1.5]:
            with self.subTest(ttl=ttl):
                record = {'type': 1, 'data': '1.1.1.1'}
                if ttl is not None:
                    record['TTL'] = ttl
                connection = self.doh_connection([record])
                with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://proxy.example'}), \
                        patch.object(proxy, 'tls_context'), patch.object(proxy, 'upstream_connect'), \
                        patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection) as create:
                    for _ in range(2):
                        self.assertEqual(proxy.public_addresses('public.example', 443)[0][4], ('1.1.1.1', 443))
                    self.assertEqual(create.call_count, 2)
                    self.assertFalse(proxy._dns_cache)

    def test_cache_key_includes_upstream_credentials_and_configuration(self):
        addresses = (ipaddress.ip_address('1.1.1.1'),)
        settings = ['http://alice:secret@proxy.example', 'http://bob:secret@proxy.example',
                    'http://bob:other@proxy.example', 'http://bob:other@other.example',
                    'https://bob:other@other.example']
        with patch.object(proxy, 'query_doh', return_value=(addresses, 30)) as query:
            for setting in settings:
                with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': setting}):
                    self.assertEqual(proxy.resolve_addresses('public.example', 443)[0][4], ('1.1.1.1', 443))
            self.assertEqual(query.call_count, len(settings))
            with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': settings[0]}):
                self.assertEqual(proxy.resolve_addresses('public.example', 80)[0][4], ('1.1.1.1', 80))
            self.assertEqual(query.call_count, len(settings))

    def test_cached_doh_connection_uses_validated_numeric_destination(self):
        addresses = (ipaddress.ip_address('1.1.1.1'),)
        connection = Mock()
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://user:secret@proxy.example'}), \
                patch.object(proxy, 'query_doh', return_value=(addresses, 30)) as query, \
                patch.object(proxy, 'upstream_connect', return_value=connection) as upstream, \
                patch.object(socket, 'socket') as direct, patch.object(socket, 'getaddrinfo') as local:
            for _ in range(2):
                self.assertIs(proxy.connect('public.example', 443), connection)
            query.assert_called_once_with('public.example')
            self.assertEqual(upstream.call_count, 2)
            for call in upstream.call_args_list:
                self.assertEqual(call.args, ('1.1.1.1', 443))
            direct.assert_not_called()
            local.assert_not_called()

    def test_cache_is_bounded_and_evicts_least_recently_used_host(self):
        addresses = (ipaddress.ip_address('1.1.1.1'),)
        with patch.object(proxy, 'query_doh', return_value=(addresses, 30)) as query, \
                patch.object(proxy, 'DNS_CACHE_MAX_ENTRIES', 2):
            proxy.doh_addresses('first.example')
            proxy.doh_addresses('second.example')
            proxy.doh_addresses('first.example')
            proxy.doh_addresses('third.example')
            self.assertEqual(len(proxy._dns_cache), 2)
            self.assertEqual(query.call_count, 3)
            proxy.doh_addresses('second.example')
            self.assertEqual(query.call_count, 4)
            self.assertEqual(len(proxy._dns_cache), 2)

    def test_cached_mixed_answers_are_revalidated_before_connection(self):
        settings = 'http://proxy.example'
        addresses = tuple(map(ipaddress.ip_address, ['1.1.1.1', '127.0.0.1']))
        proxy._dns_cache[(settings, 'public.example')] = (float('inf'), addresses)
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': settings}), \
                patch.object(proxy, 'query_doh') as query, \
                patch.object(proxy, 'upstream_connect') as upstream, patch.object(socket, 'socket') as direct:
            with self.assertRaises(ValueError):
                proxy.connect('public.example', 443)
            query.assert_not_called()
            upstream.assert_not_called()
            direct.assert_not_called()

    def test_failed_and_blocked_doh_answers_are_not_cached_or_sent_directly(self):
        cases = [b'{invalid', b'{"Status":2}', b'{"Status":0,"Answer":[]}',
                 json.dumps({'Status': 0, 'Answer': [
                     {'type': 1, 'data': '1.1.1.1', 'TTL': 30},
                     {'type': 1, 'data': '127.0.0.1', 'TTL': 30}]}).encode()]
        for body in cases:
            with self.subTest(body=body):
                connection = self.doh_connection([])
                connection.getresponse.return_value.read.return_value = body
                with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://proxy.example'}), \
                        patch.object(proxy, 'tls_context'), patch.object(proxy, 'upstream_connect') as upstream, \
                        patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection) as create, \
                        patch.object(socket, 'socket') as direct, patch.object(socket, 'getaddrinfo') as local:
                    for _ in range(2):
                        with self.assertRaises((OSError, ValueError)):
                            proxy.connect('public.example', 443)
                    self.assertEqual(create.call_count, 2)
                    self.assertEqual(connection.close.call_count, 2)
                    self.assertFalse(proxy._dns_cache)
                    self.assertFalse(proxy._dns_inflight)
                    self.assertEqual(upstream.call_count, 2)
                    for call in upstream.call_args_list:
                        self.assertEqual(call.args, ('1.1.1.1', 443))
                    direct.assert_not_called()
                    local.assert_not_called()

    def test_doh_network_failure_retries_upstream_without_direct_fallback(self):
        connection = self.doh_connection([])
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://proxy.example'}), \
                patch.object(proxy, 'tls_context'), patch.object(proxy, 'upstream_connect', side_effect=OSError('down')) as upstream, \
                patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection), \
                patch.object(socket, 'socket') as direct, patch.object(socket, 'getaddrinfo') as local:
            for _ in range(2):
                with self.assertRaises(OSError):
                    proxy.connect('public.example', 443)
            self.assertEqual(upstream.call_count, 2)
            connection.request.assert_not_called()
            self.assertEqual(connection.close.call_count, 2)
            self.assertFalse(proxy._dns_cache)
            self.assertFalse(proxy._dns_inflight)
            direct.assert_not_called()
            local.assert_not_called()

    def test_concurrent_same_host_lookups_share_single_flight_including_zero_ttl(self):
        for ttl in [0, 30]:
            with self.subTest(ttl=ttl):
                self.setUp_cache()
                entered, release, waiting = threading.Event(), threading.Event(), threading.Event()
                waiter_lock = threading.Lock()
                waiter_count = 0
                addresses = (ipaddress.ip_address('1.1.1.1'),)

                class ObservedFuture(proxy.Future):
                    def result(self, *args, **kwargs):
                        nonlocal waiter_count
                        with waiter_lock:
                            waiter_count += 1
                            if waiter_count == 3:
                                waiting.set()
                        return super().result(*args, **kwargs)

                def lookup(name):
                    entered.set()
                    if not release.wait(5):
                        raise TimeoutError('Test did not release lookup')
                    return addresses, ttl

                with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://proxy.example'}), \
                        patch.object(proxy, 'Future', ObservedFuture), \
                        patch.object(proxy, 'query_doh', side_effect=lookup) as query, \
                        ThreadPoolExecutor(max_workers=4) as pool:
                    owner = pool.submit(proxy.resolve_addresses, 'PUBLIC.example.', 443)
                    try:
                        self.assertTrue(entered.wait(5), 'Initial lookup did not start')
                        followers = [pool.submit(proxy.resolve_addresses, 'public.example', port) for port in (80, 443, 80)]
                        self.assertTrue(waiting.wait(5), 'Followers did not join the in-flight lookup')
                    finally:
                        release.set()
                    self.assertEqual(owner.result(timeout=5)[0][4], ('1.1.1.1', 443))
                    for future, port in zip(followers, (80, 443, 80)):
                        self.assertEqual(future.result(timeout=5)[0][4], ('1.1.1.1', port))
                    query.assert_called_once_with('public.example')
                    self.assertFalse(proxy._dns_inflight)
                    self.assertEqual(bool(proxy._dns_cache), ttl > 0)

    def test_tls_context_is_created_once_for_concurrent_callers(self):
        context = Mock()
        start = threading.Barrier(8)

        def get_context():
            start.wait(timeout=5)
            return proxy.tls_context()

        with patch.object(proxy, '_tls_context', None), \
                patch.object(proxy.ssl, 'create_default_context', return_value=context) as create, \
                ThreadPoolExecutor(max_workers=8) as pool:
            results = [pool.submit(get_context) for _ in range(8)]
            for future in results:
                self.assertIs(future.result(timeout=5), context)
            create.assert_called_once_with()

    def test_doh_and_https_upstream_share_verified_tls_context(self):
        context = Mock()
        tunnels = [TunnelSocket(b'HTTP/1.1 200 OK\r\n\r\n') for _ in range(4)]
        context.wrap_socket.side_effect = lambda connection, **kwargs: connection
        connection = self.doh_connection([{'type': 1, 'data': '1.1.1.1', 'TTL': 0}])
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'https://proxy.example'}), \
                patch.object(proxy, '_tls_context', None), \
                patch.object(proxy.ssl, 'create_default_context', return_value=context) as create, \
                patch.object(socket, 'create_connection', side_effect=tunnels), \
                patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection) as https:
            for _ in range(2):
                self.assertEqual(proxy.resolve_addresses('public.example', 443)[0][4], ('1.1.1.1', 443))
                self.assertIs(proxy.upstream_connect('1.1.1.1', 443), tunnels[_ * 2 + 1])
            create.assert_called_once_with()
            self.assertEqual(https.call_count, 2)
            for call in https.call_args_list:
                self.assertIs(call.kwargs['context'], context)
            self.assertEqual([call.kwargs['server_hostname'] for call in context.wrap_socket.call_args_list],
                             ['proxy.example', '1.1.1.1', 'proxy.example'] * 2)

    def test_doh_tls_failure_closes_tunnel_without_request_or_fallback(self):
        context = Mock()
        context.wrap_socket.side_effect = OSError('TLS verification failed')
        tunnel = Mock()
        connection = self.doh_connection([])
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://proxy.example'}), \
                patch.object(proxy, 'tls_context', return_value=context), \
                patch.object(proxy, 'upstream_connect', return_value=tunnel), \
                patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection):
            with self.assertRaises(OSError):
                proxy.resolve_addresses('public.example', 443)
            tunnel.close.assert_called_once_with()
            connection.close.assert_called_once_with()
            connection.request.assert_not_called()
            self.assertFalse(proxy._dns_cache)

    def test_saturation_returns_503_retry_after_without_starting_worker(self):
        server = proxy.Server(('127.0.0.1', 0), proxy.Proxy, bind_and_activate=False)
        self.addCleanup(server.server_close)
        for _ in range(48):
            self.assertTrue(server.slots.acquire(blocking=False))
        self.assertFalse(server.slots.acquire(blocking=False))
        request = Mock()
        with patch.object(proxy.socketserver.ThreadingTCPServer, 'process_request') as spawn, \
                patch.object(server, 'shutdown_request') as close:
            # Model an expired wait without sleeping or starting a network listener.
            with patch.object(server.slots, 'acquire', return_value=False) as acquire:
                server.process_request(request, ('127.0.0.1', 1234))
                acquire.assert_called_once_with(timeout=2)
            request.settimeout.assert_called_once_with(1)
            request.sendall.assert_called_once_with(
                b'HTTP/1.1 503 Service Unavailable\r\nConnection: close\r\n'
                b'Retry-After: 1\r\nContent-Length: 0\r\n\r\n')
            close.assert_called_once_with(request)
            spawn.assert_not_called()
            server.slots.release()
            server.process_request(request, ('127.0.0.1', 1234))
            spawn.assert_called_once_with(request, ('127.0.0.1', 1234))

    def test_burst_waits_for_worker_to_finish_and_admits_without_503(self):
        server = proxy.Server(('127.0.0.1', 0), proxy.Proxy, bind_and_activate=False)
        self.addCleanup(server.server_close)
        waiting = threading.Event()

        class ObservedSemaphore(threading.BoundedSemaphore):
            def acquire(self, *args, **kwargs):
                if kwargs.get('timeout') == 2:
                    waiting.set()
                return super().acquire(*args, **kwargs)

        server.slots = ObservedSemaphore(48)
        for _ in range(48):
            self.assertTrue(server.slots.acquire(blocking=False))
        request = Mock()
        with patch.object(proxy.socketserver.ThreadingTCPServer, 'process_request') as spawn, \
                patch.object(proxy.socketserver.ThreadingTCPServer, 'process_request_thread') as finish, \
                ThreadPoolExecutor(max_workers=1) as pool:
            pending = pool.submit(server.process_request, request, ('127.0.0.1', 1234))
            try:
                self.assertTrue(waiting.wait(5), 'Admission did not start a bounded wait')
                spawn.assert_not_called()
            finally:
                # An existing relay finishing releases its slot through the real cleanup path.
                server.process_request_thread(Mock(), ('127.0.0.1', 1233))
            pending.result(timeout=5)
            finish.assert_called_once()
            spawn.assert_called_once_with(request, ('127.0.0.1', 1234))
            request.sendall.assert_not_called()
            self.assertFalse(server.slots.acquire(blocking=False))

    def test_saturation_send_failure_still_closes_request(self):
        server = proxy.Server(('127.0.0.1', 0), proxy.Proxy, bind_and_activate=False)
        self.addCleanup(server.server_close)
        server.slots = threading.BoundedSemaphore(0)
        request = Mock()
        request.sendall.side_effect = OSError('client disconnected')
        with patch.object(server, 'shutdown_request') as close, \
                patch.object(server.slots, 'acquire', return_value=False) as acquire:
            server.process_request(request, ('127.0.0.1', 1234))
            acquire.assert_called_once_with(timeout=2)
            close.assert_called_once_with(request)

    def test_worker_slot_is_released_after_handler_failure_and_spawn_failure(self):
        server = proxy.Server(('127.0.0.1', 0), proxy.Proxy, bind_and_activate=False)
        self.addCleanup(server.server_close)
        server.slots = threading.BoundedSemaphore(1)
        request = Mock()
        with patch.object(proxy.socketserver.ThreadingTCPServer, 'process_request', side_effect=RuntimeError('spawn')):
            with self.assertRaises(RuntimeError):
                server.process_request(request, ('127.0.0.1', 1234))
        self.assertTrue(server.slots.acquire(blocking=False))
        with patch.object(proxy.socketserver.ThreadingTCPServer, 'process_request_thread', side_effect=RuntimeError('handler')):
            with self.assertRaises(RuntimeError):
                server.process_request_thread(request, ('127.0.0.1', 1234))
        self.assertTrue(server.slots.acquire(blocking=False))

    def test_unused_connect_tunnel_closes_after_ten_seconds(self):
        handler = object.__new__(proxy.Proxy)
        handler.path = 'public.example:443'
        handler.connection = Mock()
        handler.wfile = Mock()
        handler.send_response = Mock()
        handler.end_headers = Mock()
        remote = Mock()
        remote.__enter__ = Mock(return_value=remote)
        remote.__exit__ = Mock(return_value=False)
        with patch.object(proxy, 'connect', return_value=remote) as connect, \
                patch.object(proxy.select, 'select', return_value=([], [], [])) as select:
            handler.forward(tunnel=True)
            connect.assert_called_once_with('public.example', 443)
            handler.send_response.assert_called_once_with(200, 'Connection established')
            select.assert_called_once_with([handler.connection, remote], [], [], 10)
            self.assertTrue(handler.close_connection)
            remote.__exit__.assert_called_once()

    def test_active_connect_tunnel_keeps_thirty_second_idle_allowance(self):
        handler = object.__new__(proxy.Proxy)
        handler.path = 'public.example:443'
        handler.connection = Mock()
        handler.connection.recv.side_effect = [b'client hello', b'get package']
        handler.wfile = Mock()
        handler.send_response = Mock()
        handler.end_headers = Mock()
        remote = Mock()
        remote.__enter__ = Mock(return_value=remote)
        remote.__exit__ = Mock(return_value=False)
        remote.recv.return_value = b'package response'
        readiness = [([handler.connection], [], []), ([handler.connection], [], []),
                     ([remote], [], []), ([], [], [])]
        with patch.object(proxy, 'connect', return_value=remote), \
                patch.object(proxy.select, 'select', side_effect=readiness) as select:
            handler.forward(tunnel=True)
            self.assertEqual([call.args[3] for call in select.call_args_list], [10, 30, 30, 30])
            self.assertEqual([call.args[0] for call in remote.sendall.call_args_list],
                             [b'client hello', b'get package'])
            handler.connection.sendall.assert_called_once_with(b'package response')
            remote.__exit__.assert_called_once()

    def test_origin_headers_exclude_proxy_credentials_and_preserve_origin_auth(self):
        handler = object.__new__(proxy.Proxy)
        handler.path = 'http://public.example/package?version=1'
        handler.command = 'GET'
        handler.connection = Mock()
        handler.headers = proxy.http.client.HTTPMessage()
        handler.headers['Proxy-Authorization'] = 'Basic client-secret'
        handler.headers['Proxy-Connection'] = 'keep-alive'
        handler.headers['Host'] = 'untrusted.example'
        handler.headers['Connection'] = 'keep-alive'
        handler.headers['Authorization'] = 'Bearer origin-token'
        remote = Mock()
        remote.__enter__ = Mock(return_value=remote)
        remote.__exit__ = Mock(return_value=False)
        with patch.dict(os.environ, {'PLAYGROUND_UPSTREAM_PROXY': 'http://user:upstream-secret@proxy.example'}), \
                patch.object(proxy, 'connect', return_value=remote), \
                patch.object(proxy.select, 'select', return_value=([], [], [])):
            handler.forward(tunnel=False)
            remote.sendall.assert_called_once_with(
                b'GET /package?version=1 HTTP/1.1\r\nAuthorization: Bearer origin-token\r\n'
                b'Host: public.example\r\nConnection: close\r\n\r\n')


class TunnelSocket:
    def __init__(self, response):
        self.response = io.BytesIO(response)
        self.sent = []
        self.closed = False

    def recv(self, count):
        return self.response.read(count)

    def sendall(self, data):
        self.sent.append(data)

    def close(self):
        self.closed = True


if __name__ == '__main__':
    unittest.main()
