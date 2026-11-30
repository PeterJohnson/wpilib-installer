"""Native acceptance of representative school TLS inspection, not an appliance certification."""
import argparse
from contextlib import contextmanager
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import threading

from check_client_offline import app_path, unpack_manifest
from network_fixture import prepare_tls, wrap_server
from school_tls_proxy import inspecting_proxy
from installer_tooling.common import atomic_json, digest
from installer_tooling.payload import verify_installed
from installer_tooling.qt_engine import inventory


@contextmanager
def origin_server(port, store, tls):
    class Handler(SimpleHTTPRequestHandler):
        protocol_version = 'HTTP/1.1'
        disable_nagle_algorithm = True
        def log_message(self, *_args): pass
        def handle(self):
            try:
                super().handle()
            except (ConnectionError, TimeoutError):
                pass
    class Server(ThreadingHTTPServer):
        request_queue_size = 64
    server = wrap_server(Server(('127.0.0.1', port), partial(Handler, directory=str(store))), {'tls': tls})
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield
    finally:
        server.shutdown(); thread.join(); server.server_close()


def check(args):
    fixture = args.fixture.resolve()
    config = json.loads((fixture / 'online-fixture.json').read_text())
    assert config.get('tls'), 'School inspection acceptance requires an HTTPS bootstrap'
    source = json.loads((fixture / 'online-source.json').read_text())
    home = Path(config['home'])
    def bundle(name):
        folder = fixture / name
        if config['real']: folder /= 'current'
        paths = list(folder.glob('*.zip'))
        assert len(paths) == 1, paths
        return paths[0]
    baseline, candidate = bundle('baseline'), bundle('candidate')
    initial, current = unpack_manifest(baseline), unpack_manifest(candidate)
    primary = next(name for name in initial if name.endswith('.elastic'))
    assert initial[primary]['version'] != current[primary]['version']
    work = args.work.resolve(); work.mkdir(parents=True, exist_ok=False)
    root = work / 'installation'
    download = work / 'download'
    if sys.platform == 'darwin':
        shutil.copytree(args.app.resolve().parents[2], download / 'WPILib Manager.app')
    else:
        download.mkdir(); shutil.copy2(args.app, app_path(download))
    application = app_path(download)
    app_hash = digest(application)
    media = work / 'baseline.zip'; shutil.copyfile(baseline, media)
    # Fresh transport certificates are independent of the fixture's signing keys
    # and compiled bootstrap. No system trust store is changed on any platform.
    origin_tls = prepare_tls(work / 'origin-tls')
    school_tls = prepare_tls(work / 'school-tls')
    settings = work / 'network.json'
    env = {name: value for name, value in os.environ.items()
           if not name.startswith(('WPILIB_', 'PYTHON', 'VIRTUAL_ENV'))}
    env.pop('WAYLAND_DISPLAY', None)
    env.update(PATH=str(work / 'no-external-runtimes'), WPILIB_NETWORK_CONFIG=str(settings))
    checks = []
    evidence = {'schema': 1, 'target': source['target'], 'application_sha256': app_hash,
                'acceptance': 'representative school TLS inspection', 'school_appliance_tested': False,
                'system_trust_store_modified': False, 'external_runtime_path': env['PATH'], 'checks': checks,
                'origin_ca_sha256': digest(Path(origin_tls) / 'ca.pem'),
                'inspection_ca_sha256': digest(Path(school_tls) / 'ca.pem')}
    assert evidence['origin_ca_sha256'] != evidence['inspection_ca_sha256']
    def record(name, **details):
        checks.append({'name': name, 'passed': True, **details})
        atomic_json(args.report, evidence)
        print('PASS', name, flush=True)
    def cli(name, command, *extra, ok=True, allow_pending=False):
        result = subprocess.run([str(application), '--root', str(root), '--command', command, *map(str, extra)],
                                env=env, cwd=work, capture_output=True, text=True, timeout=900)
        (work / (name + '.log')).write_text(result.stdout + '\n' + result.stderr, encoding='utf-8')
        value = json.loads(result.stdout)
        pending = allow_pending and result.returncode != 0 and value.get('message') == 'root-update-pending'
        assert pending or ((result.returncode == 0) == ok and (value['status'] == 'ok') == ok), (name, value, result.stderr)
        return value
    def gui(name, command, *extra):
        path = work / (name + '.json')
        result = subprocess.run([str(application), '--root', str(root), '--ui-test-report', str(path),
                                 '--ui-test-command', command, *map(str, extra)],
                                env=env, cwd=work, capture_output=True, text=True, timeout=900)
        (work / (name + '.log')).write_text(result.stdout + '\n' + result.stderr, encoding='utf-8')
        assert result.returncode == 0, (name, result.stderr)
        value = json.loads(path.read_text())
        assert value['native_window'] and Path(value['screenshot']).stat().st_size > 5000
        return value
    def configure(proxy, ca):
        atomic_json(settings, {'schema': 1, 'proxy_mode': 'manual', 'proxy_url': proxy,
                               'extra_ca_file': str(Path(ca) / 'ca.pem')})
    def unchanged(before, state_bytes, packages):
        assert inventory(root) == before
        assert (root / '.wpilib-manager.json').read_bytes() == state_bytes
        for component in before:
            verify_installed(root, packages[component])
    try:
        atomic_json(settings, {'schema': 1, 'proxy_mode': 'direct'})
        cli('offline-baseline', 'install', '--bundle', media, '--package', primary, '--accept-licenses')
        before = inventory(root); saved = (root / '.wpilib-manager.json').read_bytes()
        unchanged(before, saved, initial)
        record('offline-baseline-before-inspection')
        with origin_server(config['port'], home / 'store', origin_tls):
            with inspecting_proxy(config['port'], origin_tls, school_tls) as (proxy, inspector):
                configure(proxy, origin_tls)
                value = cli('untrusted-school-ca', 'verify', '--online', ok=False)
                assert 'SSL connection' in value['message'], value
                shown = gui('untrusted-school-ca-guidance', 'verify', '--online')
                assert shown['error'] and 'TLS certificate validation failed.' in shown['status_text'], shown
                assert shown['status_visible'] and shown['accessible_status'] == shown['status_text']
                unchanged(before, saved, initial)
                record('untrusted-school-ca-rejected-with-gui-guidance')
                configure(proxy, school_tls)
                saved_settings = settings.read_bytes()
                shown = gui('school-settings-cancel', 'network-settings')
                assert shown['error'] is None and shown['result']['status'] == 'ok'
                assert settings.read_bytes() == saved_settings
                reviewed = json.loads((work / 'school-settings-cancel.network-settings-ui.json').read_text())
                assert not reviewed['configuration_saved'] and reviewed['footer_visible']
                record('inspection-settings-cancel-preserves-configuration')
                # Catch up through the normal bounded TUF root protocol first.
                # Subsequent tampering must fail even with a verified warm cache.
                for attempt in range(2 + config['roots'] // 256):
                    found = cli('inspection-discovery-' + str(attempt), 'check-updates', '--online', allow_pending=True)
                    unchanged(before, saved, initial)
                    if found['status'] == 'ok':
                        break
                else:
                    raise AssertionError('Root catch-up did not finish within the fixture bound')
                assert found['registry']['repositories'][0]['root_version'] == config['roots'], found['registry']
                record('authenticated-discovery-and-long-root-history-through-inspection', operations=attempt + 1)
                inspector['tamper'] = 'metadata'
                rejected = cli('inspector-metadata-tampering', 'update', '--online', '--package', primary,
                               '--accept-licenses', ok=False)
                assert 'Timestamp signature verification failed' in rejected['message'], rejected
                assert any(path.endswith('/timestamp.json') for path in inspector['altered']), inspector['altered']
                unchanged(before, saved, initial)
                record('trusted-inspector-cannot-forge-metadata')
                inspector['tamper'] = 'payload'; inspector['altered'].clear()
                rejected = cli('inspector-payload-tampering', 'update', '--online', '--package', primary,
                               '--accept-licenses', ok=False)
                assert 'Corrupt downloaded payload' in rejected['message'], rejected
                assert any(path.endswith('.7z') for path in inspector['altered']), inspector['altered']
                unchanged(before, saved, initial)
                record('trusted-inspector-cannot-change-package-bytes')
                inspector['tamper'] = None; inspector['requests'].clear()
                cli('inspection-upgrade-retry', 'update', '--online', '--package', primary, '--accept-licenses')
                for component in inventory(root): verify_installed(root, current[component])
                assert inventory(root)[primary] == current[primary]['version']
                assert any(path.endswith('/timestamp.json') for path in inspector['requests'])
                assert any(path.endswith('.7z') and not path.endswith('meta.7z') for path in inspector['requests'])
                assert not inspector['upstream_errors'], inspector
                state = json.loads((root / '.wpilib-manager.json').read_text())
                archived = json.loads(saved)
                assert state['offline_registry'] == archived['registry']
                record('retry-upgrades-offline-install-through-trusted-inspection', requests=inspector['requests'])
            before = inventory(root); saved = (root / '.wpilib-manager.json').read_bytes()
            for variant in ['untrusted', 'wrong-host', 'expired']:
                certificate = 'valid' if variant == 'untrusted' else variant
                with inspecting_proxy(config['port'], origin_tls, school_tls, variant=certificate) as (proxy, _):
                    configure(proxy, origin_tls if variant == 'untrusted' else school_tls)
                    value = cli('inspector-' + variant, 'verify', '--online', ok=False)
                    assert 'SSL connection' in value['message'], value
                    unchanged(before, saved, current)
                    record('inspection-' + variant + '-certificate-not-hidden-by-cache')
        # Retained maintenance must work when the original media, proxy and its
        # configured public CA file are all unavailable.
        application = app_path(root)
        shutil.rmtree(download); media.unlink(); Path(school_tls, 'ca.pem').unlink()
        value = cli('offline-maintenance-without-inspector', 'list')
        assert value['inventory'] == before
        cli('offline-uninstall-without-inspector', 'uninstall', '--accept-licenses')
        assert not inventory(root)
        for component in before:
            assert all(not (root / name).exists() for name in current[component]['owned_files'])
        record('retained-offline-maintenance-and-uninstall-without-inspector-or-media')
        evidence['status'] = 'passed'
    except BaseException as error:
        evidence.update(status='failed', error=str(error))
        raise
    finally:
        atomic_json(args.report, evidence)
    print(f'Passed {len(checks)} native school TLS inspection checks', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ['app', 'fixture', 'work', 'report']:
        parser.add_argument('--' + name, required=True, type=Path)
    check(parser.parse_args())
