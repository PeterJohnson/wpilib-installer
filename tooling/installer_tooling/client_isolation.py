"""macOS offline client acceptance: deny IP networking, allow coordinator IPC only.

This profile belongs to the test harness, not the delivered application. The
coordinator still authenticates its current-user peer independently of Seatbelt.
"""
import errno
import os
from pathlib import Path
import socket
import subprocess
import sys
import uuid

# /tmp is a symlink on macOS; Seatbelt may see its canonical /private/tmp path.
# Spell out the fixed-length suffix rather than depending on regex quantifiers.
_ENDPOINT = '^(/private)?/tmp/wpilib-op-' + '[0-9a-f]' * 32 + '$'
MACOS_CLIENT_OFFLINE_POLICY = (
    '(version 1) (allow default) (deny network*) '
    f'(allow network-bind (local unix-socket (path-regex #"{_ENDPOINT}"))) '
    f'(allow network-inbound (local unix-socket (path-regex #"{_ENDPOINT}"))) '
    f'(allow network-outbound (remote unix-socket (path-regex #"{_ENDPOINT}")))'
)
MACOS_CLIENT_ISOLATION = 'sandbox-exec-coordinator-ipc-only'


def verify_macos_client_isolation():
    """Fail unless this process can use coordinator IPC but cannot use IP sockets."""
    if sys.platform != 'darwin':
        raise RuntimeError('The macOS isolation probe must run on macOS')

    def denied(operation):
        try:
            operation()
        except OSError as error:
            if error.errno in (errno.EPERM, errno.EACCES):
                return
            raise AssertionError(f'Expected sandbox denial, got errno {error.errno}') from error
        raise AssertionError('Offline sandbox allowed forbidden socket access')

    for family, local, remote in (
        (socket.AF_INET, '127.0.0.1', '192.0.2.1'),
        (socket.AF_INET6, '::1', '2001:db8::1'),
    ):
        with socket.socket(family, socket.SOCK_STREAM) as stream:
            stream.settimeout(1)
            denied(lambda: stream.bind((local, 0)))
            denied(lambda: stream.connect((local, 9)))
            denied(lambda: stream.connect((remote, 9)))
        with socket.socket(family, socket.SOCK_DGRAM) as datagram:
            datagram.settimeout(1)
            denied(lambda: datagram.sendto(b'offline-probe', (local, 9)))
            denied(lambda: datagram.sendto(b'offline-probe', (remote, 9)))

    unrelated = Path('/tmp') / ('wpilib-unrelated-' + uuid.uuid4().hex)
    try:
        with socket.socket(socket.AF_UNIX) as stream:
            denied(lambda: stream.bind(str(unrelated)))
    finally:
        unrelated.unlink(missing_ok=True)

    endpoint = Path('/tmp') / ('wpilib-op-' + uuid.uuid4().hex)
    try:
        with socket.socket(socket.AF_UNIX) as server, socket.socket(socket.AF_UNIX) as client:
            server.settimeout(2)
            client.settimeout(2)
            server.bind(str(endpoint))
            os.chmod(endpoint, 0o600)
            server.listen(1)
            client.connect(str(endpoint))
            with server.accept()[0] as connection:
                connection.settimeout(2)
                client.sendall(b'private IPC')
                assert connection.recv(64) == b'private IPC'
                connection.sendall(b'ack')
                assert client.recv(64) == b'ack'
    finally:
        endpoint.unlink(missing_ok=True)
    print('Passed macOS coordinator IPC and IPv4/IPv6 TCP/UDP isolation checks', flush=True)


if __name__ == '__main__':
    if sys.argv[1:] == ['--probe']:
        verify_macos_client_isolation()
    elif not sys.argv[1:] and sys.platform == 'darwin':
        subprocess.run([
            'sandbox-exec', '-p', MACOS_CLIENT_OFFLINE_POLICY,
            sys.executable, '-m', 'installer_tooling.client_isolation', '--probe',
        ], check=True, timeout=30)
    else:
        raise SystemExit('Run on macOS without arguments, or --probe inside the offline sandbox')
