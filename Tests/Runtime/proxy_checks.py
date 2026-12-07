"""Focused policy checks without network access."""
import importlib.util
from pathlib import Path
import socket
import unittest
from unittest.mock import patch, Mock

spec = importlib.util.spec_from_file_location('egress_proxy', Path(__file__).parents[2] / 'Runtime/proxy.py')
proxy = importlib.util.module_from_spec(spec)
spec.loader.exec_module(proxy)


class ProxyPolicy(unittest.TestCase):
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
        with patch.object(proxy.http.client, 'HTTPSConnection', return_value=connection) as create, patch.object(socket, 'getaddrinfo', return_value=[
            (socket.AF_INET, socket.SOCK_STREAM, 6, '', ('198.18.0.1', 443))
        ]) as system_dns:
            self.assertEqual(proxy.resolve_addresses('public.example', 443), [(socket.AF_INET, socket.SOCK_STREAM, 6, '', ('1.1.1.1', 443))])
            create.assert_called_once_with('1.1.1.1', timeout=15)
            connection.request.assert_called_once_with('GET', '/dns-query?name=public.example&type=A', headers={'Accept': 'application/dns-json'})
            connection.close.assert_called_once()
            system_dns.assert_called_once_with('public.example', 443, type=socket.SOCK_STREAM)

    def test_system_public_dns_needs_no_doh(self):
        answer = [(socket.AF_INET, socket.SOCK_STREAM, 6, '', ('1.1.1.1', 443))]
        with patch.object(socket, 'getaddrinfo', return_value=answer), patch.object(proxy.http.client, 'HTTPSConnection') as doh:
            self.assertEqual(proxy.public_addresses('public.example', 443), answer)
            doh.assert_not_called()


if __name__ == '__main__':
    unittest.main()
