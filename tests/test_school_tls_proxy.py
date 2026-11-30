"""Use real TLS sockets to verify the inspector fixture's independent trust legs."""
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import ssl
import sys
import tempfile
import threading
import unittest
from urllib.parse import urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))
from network_fixture import prepare_tls, wrap_server
from school_tls_proxy import inspecting_proxy


class SchoolTlsProxyTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.work = tempfile.TemporaryDirectory(prefix='school-tls-test-')
        cls.origin = prepare_tls(Path(cls.work.name) / 'origin')
        cls.school = prepare_tls(Path(cls.work.name) / 'school')
        cls.metadata = json.dumps({'signed': {'version': 1}, 'signatures': [{'sig': 'ab' * 64}]}).encode()
        cls.payload = b'archive bytes' * 10000
        class Origin(BaseHTTPRequestHandler):
            protocol_version = 'HTTP/1.1'
            disable_nagle_algorithm = True
            def log_message(self, *_args): pass
            def do_GET(self):
                body = cls.metadata if self.path.endswith('.json') else cls.payload
                self.send_response(200)
                self.send_header('Content-Length', str(len(body)))
                self.end_headers()
                self.wfile.write(body)
        cls.server = wrap_server(ThreadingHTTPServer(('127.0.0.1', 0), Origin), {'tls': cls.origin})
        cls.thread = threading.Thread(target=cls.server.serve_forever, daemon=True)
        cls.thread.start()

    @classmethod
    def tearDownClass(cls):
        cls.server.shutdown(); cls.thread.join(); cls.server.server_close(); cls.work.cleanup()

    def fetch(self, proxy, path, ca, port=None):
        context = ssl.create_default_context(cafile=str(Path(ca) / 'ca.pem'))
        connection = http.client.HTTPSConnection('127.0.0.1', urlsplit(proxy).port, context=context, timeout=5)
        connection.set_tunnel('127.0.0.1', port or self.server.server_port)
        try:
            connection.request('GET', path)
            response = connection.getresponse()
            self.assertEqual(response.status, 200)
            return response.read()
        finally:
            connection.close()

    def test_inspection_requires_school_ca_and_preserves_verified_origin_bytes(self):
        self.assertNotEqual(Path(self.origin, 'ca.pem').read_bytes(), Path(self.school, 'ca.pem').read_bytes())
        with inspecting_proxy(self.server.server_port, self.origin, self.school) as (proxy, state):
            with self.assertRaises(ssl.SSLCertVerificationError):
                self.fetch(proxy, '/registry/tuf/metadata/timestamp.json', self.origin)
            self.assertEqual(self.fetch(proxy, '/registry/tuf/metadata/timestamp.json', self.school), self.metadata)
            self.assertEqual(self.fetch(proxy, '/releases/package.7z', self.school), self.payload)
            self.assertFalse(state['upstream_errors'])

    def test_tampering_preserves_json_structure_and_archive_length(self):
        with inspecting_proxy(self.server.server_port, self.origin, self.school) as (proxy, state):
            state['tamper'] = 'metadata'
            modified = self.fetch(proxy, '/registry/tuf/metadata/timestamp.json', self.school)
            self.assertEqual(json.loads(modified)['signed'], json.loads(self.metadata)['signed'])
            self.assertNotEqual(json.loads(modified)['signatures'], json.loads(self.metadata)['signatures'])
            state['tamper'] = 'payload'
            modified = self.fetch(proxy, '/releases/package.7z', self.school)
            self.assertEqual(len(modified), len(self.payload))
            self.assertNotEqual(modified, self.payload)
            self.assertEqual(len(state['altered']), 2)

    def test_certificate_identity_expiry_and_destination_remain_enforced(self):
        for variant in ['wrong-host', 'expired']:
            with self.subTest(variant=variant), inspecting_proxy(self.server.server_port, self.origin, self.school,
                                                                variant=variant) as (proxy, _):
                with self.assertRaises(ssl.SSLCertVerificationError):
                    self.fetch(proxy, '/registry/tuf/metadata/timestamp.json', self.school)
        with inspecting_proxy(self.server.server_port, self.origin, self.school) as (proxy, state):
            with self.assertRaisesRegex(OSError, '403'):
                self.fetch(proxy, '/', self.school, port=self.server.server_port + 1)
            self.assertFalse(state['requests'])

    def test_inspector_does_not_bypass_upstream_certificate_trust(self):
        with inspecting_proxy(self.server.server_port, self.school, self.school) as (proxy, state):
            with self.assertRaises(http.client.RemoteDisconnected):
                self.fetch(proxy, '/', self.school)
            self.assertTrue(state['upstream_errors'])


if __name__ == '__main__':
    unittest.main()
