"""Check the pinned Qt worker's lock inheritance after abrupt manager death.

Uses the managed core test executable and the actual private Qt build. This is
an ownership check at repository loading, not acceptance of interrupted mutation
or recovery. The native lifecycle suites separately exercise the delivered app.
"""
import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import threading
import time
import zipfile

from installer_tooling.common import atomic_json, digest


def check(a):
    work = a.work.resolve()
    work.mkdir(parents=True)
    root = work / 'installation'
    assets = a.assets.resolve()
    engine = assets / ('engine.exe' if os.name == 'nt' else 'engine')
    if sys.platform == 'darwin':
        engine, = (assets / 'engine.app/Contents/MacOS').iterdir()
    tests = a.tests.resolve()
    dotnet = shutil.which('dotnet')
    assert dotnet, 'The development check requires the pinned .NET SDK'
    env = dict(os.environ)
    if sys.platform == 'linux':
        runtime = work / 'runtime'
        with zipfile.ZipFile(assets / 'runtime.zip') as archive:
            archive.extractall(runtime)
        env['WPILIB_TEST_QT_RUNTIME'] = str(runtime)
    requested, release = threading.Event(), threading.Event()
    requests = []

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def do_GET(self):
            requests.append(self.path)
            requested.set()
            release.wait(30)
            body = b'<?xml version="1.0"?><Updates></Updates>'
            self.send_response(200)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            try:
                self.wfile.write(body)
            except (ConnectionResetError, BrokenPipeError):
                pass

    server = ThreadingHTTPServer(('127.0.0.1', 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    base = [dotnet, str(tests), '--installation-lease']

    def available():
        result = subprocess.run([*base, 'available', str(root)], env=env,
                                capture_output=True, text=True, timeout=10)
        assert result.returncode in (0, 2), result.stderr
        return result.returncode == 0

    evidence = {'schema': 1, 'status': 'failed', 'engine_sha256': digest(engine),
                'core_sha256': digest(tests.parent / 'Core.dll'),
                'scope': 'actual Qt repository loading; managed manager core; no package mutation',
                'platform': sys.platform, 'requests': requests, 'checks': []}
    process = None
    try:
        assert available(), 'Fresh installation lease unavailable'
        with (work / 'manager.log').open('wb') as log:
            process = subprocess.Popen([
                *base, 'qt', str(root), str(engine), '--set-temp-repository',
                f'http://127.0.0.1:{server.server_port}', '--cache-path', str(work / 'qt-cache'),
                '--type', 'package', '--accept-licenses', '--accept-messages',
                '--confirm-command', '--root', str(root), 'install', 'org.example.missing',
            ], env=env, stdout=log, stderr=subprocess.STDOUT)
            assert requested.wait(15), 'Qt did not reach the controlled repository'
            assert process.poll() is None, 'Manager exited before ownership check'
            assert not available(), 'Concurrent manager acquired the live lease'
            evidence['checks'].append({'name': 'live-manager-excluded', 'passed': True})
            # Popen owns this direct child. No PID from a state file is trusted.
            process.kill()
            process.wait(timeout=10)
            for _ in range(3):
                assert not available(), 'Manager death released the active Qt lease'
            evidence['checks'].append({'name': 'qt-retains-lease-after-manager-death', 'passed': True})
            release.set()
            deadline = time.monotonic() + 30
            while not available():
                assert time.monotonic() < deadline, 'Qt did not release the lease after exiting'
                time.sleep(.1)
            evidence['checks'].append({'name': 'qt-exit-releases-lease', 'passed': True})
        assert not (root / 'Components.xml').exists(), 'Ownership fixture unexpectedly installed packages'
        evidence['status'] = 'passed'
    finally:
        release.set()
        if process is not None and process.poll() is None:
            process.wait(timeout=35)
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)
        atomic_json(a.report, evidence)
    print(json.dumps(evidence, indent=2), flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--tests', type=Path, required=True)
    parser.add_argument('--assets', type=Path, required=True)
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--report', type=Path, required=True)
    check(parser.parse_args())
