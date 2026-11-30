"""Loopback-only TLS inspection fixture; never an installed client dependency."""
from contextlib import contextmanager
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import ssl
import threading

from network_fixture import tls_context


@contextmanager
def inspecting_proxy(port, origin_tls, inspection_tls, *, variant='valid'):
    """Terminate client TLS with an independent CA and verify the real origin.

    Only one fixed loopback authority is reachable. The mutable test control can
    corrupt signatures or archive bytes without changing the origin on disk.
    """
    authority = f'127.0.0.1:{port}'
    downstream = tls_context({'tls': str(inspection_tls)}, variant)
    upstream = ssl.create_default_context(cafile=str(Path(origin_tls) / 'ca.pem'))
    control = {'tamper': None, 'requests': [], 'altered': [], 'tls_rejections': 0, 'upstream_errors': []}
    hop_headers = {'connection', 'proxy-connection', 'proxy-authorization', 'transfer-encoding',
                   'keep-alive', 'te', 'trailer', 'upgrade', 'host', 'accept-encoding'}

    class InspectedRequest(BaseHTTPRequestHandler):
        protocol_version = 'HTTP/1.1'
        disable_nagle_algorithm = True

        def log_message(self, *_args):
            pass

        def do_GET(self):
            if not self.path.startswith('/') or self.path.startswith('//'):
                self.send_error(403)
                return
            control['requests'].append(self.path)
            connection = http.client.HTTPSConnection('127.0.0.1', port, context=upstream, timeout=20)
            try:
                headers = {name: value for name, value in self.headers.items()
                           if name.lower() not in hop_headers}
                connection.request('GET', self.path, headers=headers)
                response = connection.getresponse()
                metadata = (control['tamper'] == 'metadata' and
                            '/registry/' in self.path and self.path.endswith('/timestamp.json') and
                            response.status == 200)
                payload = (control['tamper'] == 'payload' and self.path.endswith('.7z') and
                           not self.path.endswith('meta.7z') and response.status in (200, 206))
                body = None
                if metadata:
                    # Keep JSON well formed and alter only a signature: rejection
                    # must establish authenticity, rather than a JSON parse error.
                    body = response.read(8 * 1024 * 1024 + 1)
                    if len(body) > 8 * 1024 * 1024:
                        raise ValueError('Fixture metadata exceeds its bound')
                    value = json.loads(body)
                    signature = value['signatures'][0]['sig']
                    value['signatures'][0]['sig'] = ('0' if signature[0] != '0' else '1') + signature[1:]
                    body = json.dumps(value, separators=(',', ':')).encode()
                    control['altered'].append(self.path)
                self.send_response(response.status)
                for name, value in response.getheaders():
                    if name.lower() not in hop_headers | {'server', 'date', 'content-length'}:
                        self.send_header(name, value)
                if body is not None:
                    self.send_header('Content-Length', str(len(body)))
                elif response.getheader('Content-Length') is not None:
                    self.send_header('Content-Length', response.getheader('Content-Length'))
                else:
                    self.send_header('Connection', 'close')
                    self.close_connection = True
                self.end_headers()
                if body is not None:
                    self.wfile.write(body)
                else:
                    altered = False
                    while chunk := response.read(65536):
                        if payload and not altered:
                            chunk = bytes([chunk[0] ^ 1]) + chunk[1:]
                            control['altered'].append(self.path)
                            altered = True
                        self.wfile.write(chunk)
            except (ssl.SSLError, http.client.HTTPException, OSError) as error:
                # Failed client certificate checks close the downstream socket;
                # upstream trust failures remain visible to fixture assertions.
                if isinstance(error, ssl.SSLCertVerificationError):
                    control['upstream_errors'].append(str(error))
                self.close_connection = True
            finally:
                connection.close()

    class Connect(BaseHTTPRequestHandler):
        protocol_version = 'HTTP/1.1'
        disable_nagle_algorithm = True

        def log_message(self, *_args):
            pass

        def do_CONNECT(self):
            self.close_connection = True
            if self.path != authority:
                self.send_error(403)
                return
            self.send_response(200, 'Connection Established')
            self.end_headers()
            self.wfile.flush()
            self.connection.settimeout(30)
            try:
                with downstream.wrap_socket(self.connection, server_side=True) as connection:
                    InspectedRequest(connection, self.client_address, self.server)
            except (ssl.SSLError, ConnectionError, TimeoutError):
                control['tls_rejections'] += 1

    server = ThreadingHTTPServer(('127.0.0.1', 0), Connect)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield f'http://127.0.0.1:{server.server_port}', control
    finally:
        server.shutdown()
        thread.join()
        server.server_close()
