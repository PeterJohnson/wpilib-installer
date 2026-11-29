"""Disposable TLS/CONNECT origins for native acceptance, never deployment trust."""
import base64
from contextlib import contextmanager
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import ipaddress
from pathlib import Path
import select
import socket
import ssl
import threading

from installer_tooling.common import atomic_json


def prepare_tls(directory):
    from cryptography import x509
    from cryptography.hazmat.primitives import hashes, serialization
    from cryptography.hazmat.primitives.asymmetric import rsa
    from cryptography.x509.oid import ExtendedKeyUsageOID, NameOID

    directory = Path(directory).resolve()
    directory.mkdir(parents=True)
    now = datetime.now(timezone.utc)
    key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, 'Disposable acceptance root')])
    root = (x509.CertificateBuilder().subject_name(name).issuer_name(name)
            .public_key(key.public_key()).serial_number(x509.random_serial_number())
            .not_valid_before(now - timedelta(days=30)).not_valid_after(now + timedelta(days=30))
            .add_extension(x509.BasicConstraints(ca=True, path_length=0), critical=True)
            .add_extension(x509.SubjectKeyIdentifier.from_public_key(key.public_key()), critical=False)
            .add_extension(x509.KeyUsage(False, False, False, False, False, True, True, False, False), critical=True)
            .sign(key, hashes.SHA256()))
    (directory / 'ca.pem').write_bytes(root.public_bytes(serialization.Encoding.PEM))
    for variant in ('valid', 'wrong-host', 'expired'):
        leaf_key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        san = (x509.DNSName('wrong.example.test') if variant == 'wrong-host'
               else x509.IPAddress(ipaddress.ip_address('127.0.0.1')))
        leaf = (x509.CertificateBuilder().subject_name(x509.Name([
                    x509.NameAttribute(NameOID.COMMON_NAME, 'Disposable acceptance server')]))
                .issuer_name(name).public_key(leaf_key.public_key()).serial_number(x509.random_serial_number())
                .not_valid_before(now - timedelta(days=2))
                .not_valid_after(now + timedelta(hours=-1 if variant == 'expired' else 24))
                .add_extension(x509.BasicConstraints(ca=False, path_length=None), critical=True)
                .add_extension(x509.AuthorityKeyIdentifier.from_issuer_public_key(key.public_key()), critical=False)
                .add_extension(x509.SubjectAlternativeName([san]), critical=False)
                .add_extension(x509.ExtendedKeyUsage([ExtendedKeyUsageOID.SERVER_AUTH]), critical=True)
                .sign(key, hashes.SHA256()))
        (directory / (variant + '.pem')).write_bytes(leaf.public_bytes(serialization.Encoding.PEM))
        (directory / (variant + '.key')).write_bytes(leaf_key.private_bytes(
            serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
    return str(directory)


def tls_context(config, variant='valid'):
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    load_certificate(context, config, variant)
    return context


def load_certificate(context, config, variant='valid'):
    directory = Path(config['tls'])
    context.load_cert_chain(directory / (variant + '.pem'), directory / (variant + '.key'))


def wrap_server(server, config):
    if config.get('tls'):
        server.socket = tls_context(config).wrap_socket(server.socket, server_side=True)
    return server


def client_environment(config, work, env):
    # The public app reads exactly the documented user settings, with no test-only
    # certificate bypass. These explicit roots are local to this child process.
    for name in ('WPILIB_NETWORK_CONFIG', 'WPILIB_PROXY_USER', 'WPILIB_PROXY_PASSWORD'):
        env.pop(name, None)
    settings = Path(work) / 'network.json'
    value = {'schema': 1, 'proxy_mode': 'direct'}
    if config.get('tls'):
        value['extra_ca_file'] = str(Path(config['tls']) / 'ca.pem')
    atomic_json(settings, value)
    env['WPILIB_NETWORK_CONFIG'] = str(settings)
    return settings


@contextmanager
def authenticated_proxy(port):
    # Forward only to this fixture's loopback origin, never arbitrary destinations.
    user, password = 'fixture-user', 'fixture-password-never-saved'
    authorization = 'Basic ' + base64.b64encode((user + ':' + password).encode()).decode()
    counters = {'challenges': 0, 'tunnels': 0}
    class Handler(BaseHTTPRequestHandler):
        protocol_version = 'HTTP/1.1'
        def log_message(self, *_args):
            pass
        def do_CONNECT(self):
            if self.path != f'127.0.0.1:{port}':
                self.send_error(403)
                return
            if self.headers.get('Proxy-Authorization') != authorization:
                counters['challenges'] += 1
                self.send_response(407)
                self.send_header('Proxy-Authenticate', 'Basic realm="fixture"')
                self.send_header('Content-Length', '0')
                self.send_header('Connection', 'close')
                self.end_headers()
                self.close_connection = True
                return
            counters['tunnels'] += 1
            with socket.create_connection(('127.0.0.1', port), timeout=30) as upstream:
                self.send_response(200, 'Connection Established')
                self.end_headers()
                self.wfile.flush()
                while True:
                    readable, _, _ = select.select([self.connection, upstream], [], [], 30)
                    if not readable:
                        break
                    for source in readable:
                        data = source.recv(65536)
                        if not data:
                            self.close_connection = True
                            return
                        (upstream if source is self.connection else self.connection).sendall(data)
            self.close_connection = True
    server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield f'http://127.0.0.1:{server.server_port}', user, password, counters
    finally:
        server.shutdown()
        thread.join()
        server.server_close()
