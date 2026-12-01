"""Native HTTPS replica acceptance using disposable trust and identical signed bytes."""
import argparse
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import subprocess
import threading

from check_client_offline import unpack_manifest
from network_fixture import client_environment, load_certificate, wrap_server
from installer_tooling.common import atomic_json, digest
from installer_tooling.payload import verify_installed


def check(args):
    fixture, work = args.fixture.resolve(), args.work.resolve()
    config = json.loads((fixture / 'online-fixture.json').read_text())
    source = json.loads((fixture / 'online-source.json').read_text())
    if not config.get('tls') or not config.get('backup_port') or config['real']:
        raise ValueError('Prepare a synthetic HTTPS fixture with --mirrors')
    work.mkdir(parents=True)
    store = Path(config['home']) / 'store'
    backup = work / 'backup-store'
    shutil.copytree(store, backup)
    candidate = next((fixture / 'candidate').glob('*.zip'))
    packages = unpack_manifest(candidate)
    component = 'org.wpilib.elastic'
    release = store / source['target'] / 'elastic/releases/2/release.json'
    files = json.loads(release.read_text())['signed']['files']
    payload = next(name for name in files if name.endswith('prototype.7z'))
    payload_file = release.parent / payload
    payload_url = '/' + payload_file.relative_to(store).as_posix()
    modes = {'primary': {}, 'backup': {}}
    requests = {'primary': [], 'backup': []}
    transfer = {'enabled': False, 'interrupted': False, 'cut': max(1, payload_file.stat().st_size // 2)}
    ranges, checks = [], []
    env = {k: v for k, v in os.environ.items() if not k.startswith(('PYTHON', 'WPILIB_PROXY'))}
    env.update(PATH=str(work / 'no-external-runtimes'), QT_QPA_PLATFORM='offscreen')
    client_environment(config, work, env)

    class Handler(SimpleHTTPRequestHandler):
        protocol_version = 'HTTP/1.1'
        disable_nagle_algorithm = True

        def __init__(self, *a, role, **kw):
            self.role = role
            super().__init__(*a, **kw)

        def log_message(self, *_):
            pass

        def handle(self):
            try:
                super().handle()
            except (ConnectionResetError, BrokenPipeError):
                pass

        def do_GET(self):
            requests[self.role].append(self.path)
            mode = modes[self.role]
            if mode.get('status') and (not mode.get('path') or self.path == mode['path']):
                self.send_error(mode['status'])
                return
            if self.path == payload_url and transfer['enabled']:
                data = Path(self.translate_path(self.path)).read_bytes()
                if self.role == 'primary' and not transfer['interrupted']:
                    transfer['interrupted'] = True
                    self.send_response(200)
                    self.send_header('Content-Length', str(len(data)))
                    self.end_headers()
                    self.wfile.write(data[:transfer['cut']])
                    self.wfile.flush()
                    self.close_connection = True
                    return
                if self.role == 'backup':
                    ranges.append(self.headers.get('Range'))
                    if self.headers.get('Range') == f"bytes={transfer['cut']}-":
                        cut = transfer['cut']
                        self.send_response(206)
                        self.send_header('Content-Length', str(len(data) - cut))
                        self.send_header('Content-Range', f'bytes {cut}-{len(data)-1}/{len(data)}')
                        self.end_headers()
                        self.wfile.write(data[cut:])
                        return
            super().do_GET()

    servers = []
    for role, port, directory in [('primary', config['port'], store), ('backup', config['backup_port'], backup)]:
        server = wrap_server(ThreadingHTTPServer(('127.0.0.1', port), partial(Handler, role=role, directory=str(directory))), config)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        servers.append((server, thread))

    def reset():
        for role in requests:
            requests[role].clear()
            modes[role].clear()

    def cli(name, command='verify', *extra, root='installation', ok=True):
        catchup = []
        # The normal CI fixture exceeds the client's per-operation root budget.
        # Continue only its explicit authenticated-history progress response;
        # never retry a transport, signature, or other verification failure.
        for attempt in range((config['roots'] + 1023) // 1024 + 1):
            result = subprocess.run([str(args.app.resolve()), '--root', str(work / root), '--command', command, *map(str, extra)],
                                    env=env, capture_output=True, text=True, timeout=300)
            (work / (name + f'-{attempt}.log')).write_text(result.stdout + '\n' + result.stderr)
            value = json.loads(result.stdout)
            if value.get('message') != 'root-update-pending':
                break
            assert result.returncode != 0 and value['status'] == 'error', value
            catchup.append({role: list(paths) for role, paths in requests.items()})
            for paths in requests.values():
                paths.clear()
        else:
            raise AssertionError('Authenticated root catch-up did not finish: ' + name)
        assert (result.returncode == 0) == ok and (value['status'] == 'ok') == ok, (name, value, result.stderr)
        checks.append({'name': name, 'passed': True, 'primary_requests': list(requests['primary']),
                       'backup_requests': list(requests['backup']), 'root_catchup': catchup})
        atomic_json(args.report, {'schema': 1, 'status': 'running', 'application_sha256': digest(args.app), 'checks': checks})
        print('PASS', name, flush=True)
        return value

    completed = False
    try:
        primary = cli('healthy-primary-and-optional-root-absence', 'verify', '--online')
        assert requests['primary'] and not requests['backup']

        reset()
        timestamp_path = '/' + source['target'] + '/registry/tuf/metadata/timestamp.json'
        modes['primary'].update(status=404, path=timestamp_path)
        missing = cli('missing-required-metadata-uses-backup', 'verify', '--online', root='missing-metadata')
        assert missing['registry'] == primary['registry'] and timestamp_path in requests['backup']
        reset()
        modes['primary']['status'] = 503
        mirrored = cli('registry-roots-and-publishers-use-backup', 'verify', '--online', root='fallback')
        assert primary['registry'] == mirrored['registry'] and primary['packages'] == mirrored['packages']
        assert len(requests['primary']) == 1 and requests['backup'], requests
        reset()
        cli('next-operation-prefers-primary', 'verify', '--online', root='fallback')
        assert requests['primary'] and not requests['backup']

        for status in (520, 521, 522, 523, 524):
            reset()
            modes['primary']['status'] = status
            edge = cli(f'cloudflare-{status}-uses-trusted-backup', 'verify', '--online', root='fallback')
            assert len(requests['primary']) == 1 and requests['backup']
            assert edge['registry']['registry_sha256'] == mirrored['registry']['registry_sha256']

        reset()
        plan = cli('review-before-payload-outage', 'plan', '--online', '--package', component, root='payload')
        reset()
        modes['primary'].update(status=503, path=payload_url)
        cli('same-approved-plan-installs-backup-payload', 'install', '--online', '--package', component,
            '--expected-plan', plan['plan_id'], '--accept-licenses', root='payload')
        assert payload_url in requests['primary'] and payload_url in requests['backup']
        verify_installed(work / 'payload', packages[component])

        reset()
        original = payload_file.read_bytes()
        try:
            payload_file.write_bytes(bytes([original[0] ^ 1]) + original[1:])
            cli('primary-payload-hash-failure-is-not-fallback', 'install', '--online', '--package', component,
                '--accept-licenses', root='bad-payload', ok=False)
            assert not requests['backup'] and not (work / 'bad-payload').exists()
        finally:
            payload_file.write_bytes(original)

        reset()
        transfer['enabled'] = True
        cli('interrupted-payload-resumes-from-backup', 'install', '--online', '--package', component,
            '--accept-licenses', root='resume')
        assert ranges == [f"bytes={transfer['cut']}-"], ranges
        verify_installed(work / 'resume', packages[component])
        transfer['enabled'] = False

        timestamp = store / source['target'] / 'registry/tuf/metadata/timestamp.json'
        reset()
        modes['primary']['status'] = 503
        backup_timestamp = backup / timestamp.relative_to(store)
        current_timestamp = backup_timestamp.read_bytes()
        try:
            older = Path(config['home']) / 'long-history/origin/tuf/metadata/timestamp.json'
            backup_timestamp.write_bytes(older.read_bytes())
            stale = cli('backup-cannot-reset-shared-rollback-floor', 'verify', '--online', root='fallback', ok=False)
            assert 'rollback' in stale['message'].lower(), stale
        finally:
            backup_timestamp.write_bytes(current_timestamp)
        for location, name, outage in [(timestamp, 'primary-signature-failure-is-not-fallback', False),
                (backup / timestamp.relative_to(store), 'backup-signature-failure-is-rejected', True)]:
            reset()
            if outage:
                modes['primary']['status'] = 503
            original = location.read_bytes()
            try:
                value = json.loads(original)
                value['signatures'][0]['sig'] = '0' * len(value['signatures'][0]['sig'])
                location.write_text(json.dumps(value))
                cli(name, 'verify', '--online', root=name, ok=False)
                assert bool(requests['backup']) == outage
            finally:
                location.write_bytes(original)

        for variant in ('wrong-host', 'expired'):
            reset()
            try:
                load_certificate(servers[0][0].socket.context, config, variant)
                cli('primary-tls-' + variant + '-is-not-fallback', 'verify', '--online', root='fallback', ok=False)
                assert not requests['backup']
            finally:
                load_certificate(servers[0][0].socket.context, config)

        reset()
        modes['primary']['status'] = 403
        cli('authorization-failure-is-not-fallback', 'verify', '--online', root='denied', ok=False)
        assert not requests['backup']
        reset()
        modes['primary']['status'] = modes['backup']['status'] = 503
        cli('both-unavailable-without-cache', 'verify', '--online', root='no-cache', ok=False)
        assert len(requests['primary']) == len(requests['backup']) == 1
        cached = cli('both-unavailable-revalidate-existing-cache', 'verify', '--online', root='fallback')
        assert all(cached['registry'][key] == mirrored['registry'][key]
                   for key in ('registry_id', 'registry_revision', 'registry_sha256'))
        assert cached['registry']['status'] == 'verified-cache'
        assert [(r['repository'], r['root_version']) for r in cached['registry']['repositories']] == [
            (r['repository'], r['root_version']) for r in mirrored['registry']['repositories']]
        reset()
        modes['primary']['status'] = 404
        modes['backup']['status'] = 503
        cli('required-missing-with-unavailable-backup-is-not-cache-permission', 'verify', '--online', root='fallback', ok=False)
        assert requests['primary'] and requests['backup']
        requests['primary'].clear()
        requests['backup'].clear()
        cli('cache-only-does-not-contact-replicas', 'verify', '--cached', root='fallback')
        baseline = next((fixture / 'baseline').glob('*.zip'))
        cli('offline-bundle-does-not-contact-replicas', 'verify', '--bundle', baseline, root='offline')
        assert not requests['primary'] and not requests['backup']
        completed = True
        print(f'Passed {len(checks)} native HTTPS mirror checks', flush=True)
    finally:
        atomic_json(args.report, {'schema': 1, 'status': 'passed' if completed else 'failed',
                                 'application_sha256': digest(args.app), 'checks': checks})
        for server, thread in servers:
            server.shutdown()
            server.server_close()
            thread.join(timeout=5)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('app', 'fixture', 'work', 'report'):
        parser.add_argument('--' + name, type=Path, required=True)
    check(parser.parse_args())
