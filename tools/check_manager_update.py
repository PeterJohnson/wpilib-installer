"""Native manager replacement/restart with disposable TUF and executable variants.

Variants retain the current code: a harmless executable overlay on Linux/Windows,
or a changed bundle version and fresh ad-hoc seal on macOS. This proves replacement
of distinct delivered bytes, not production Developer ID or cross-version compatibility.
"""
import argparse
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import hashlib
import json
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
import threading
import time
import zipfile

from check_client_offline import app_path, unpack_manifest
from network_fixture import client_environment, wrap_server
from installer_tooling.common import atomic_json, canonical, digest
from installer_tooling.payload import verify_installed
from installer_tooling.tuf_repository import DirectoryStore, ROLES, publish_catalog


def check(args):
    fixture, work = args.fixture.resolve(), args.work.resolve()
    work.mkdir(parents=True)
    config = json.loads((fixture / 'online-fixture.json').read_bytes())
    source = json.loads((fixture / 'online-source.json').read_bytes())
    home = Path(config['home'])
    origin = work / 'origin'
    fixture_store = home / 'store'
    shutil.copytree(fixture_store, origin, ignore=lambda directory, names:
        ['manager'] if Path(directory) == fixture_store / source['target'] else [])
    store = DirectoryStore(origin / source['target'] / 'manager')
    keys = {role: [home / 'keys/manager-tuf' / (role + '.pem')] for role in ROLES}
    env = {k: v for k, v in os.environ.items() if not k.startswith(('PYTHON', 'WPILIB_PROXY'))}
    env.update(PATH=str(work / 'no-external-runtimes'), QT_QPA_PLATFORM='offscreen')
    env.pop('WAYLAND_DISPLAY', None)
    client_environment(config, work, env)
    root = work / 'installation'
    baseline = next((fixture / 'baseline').glob('*.zip'))
    candidate_bundle = next((fixture / 'candidate').glob('*.zip'))
    checks, requests = [], []
    unavailable = {'primary': False}
    completed = False

    class Handler(SimpleHTTPRequestHandler):
        def log_message(self, *_): pass
        def do_GET(self):
            requests.append((self.server.server_port, self.path))
            if unavailable['primary'] and self.server.server_port == config['port']:
                self.send_error(503)
                return
            super().do_GET()
    servers = []
    for port in [config['port'], *([config['backup_port']] if config.get('backup_port') else [])]:
        server = wrap_server(ThreadingHTTPServer(('127.0.0.1', port), partial(Handler, directory=str(origin))), config)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        servers.append((server, thread))

    def cli(name, command, *options, app=None, ok=True):
        result = subprocess.run([str(app or args.app.resolve()), '--command', command, '--root', str(root), *map(str, options)],
            env=env, capture_output=True, text=True, timeout=180)
        (work / (name + '.stdout')).write_text(result.stdout, encoding='utf-8')
        (work / (name + '.stderr')).write_text(result.stderr, encoding='utf-8')
        assert (result.returncode == 0) == ok, (name, result.returncode, result.stdout, result.stderr)
        value = json.loads(result.stdout)
        checks.append({'name': name, 'status': 'passed'})
        print('Passed: ' + name, flush=True)
        return value

    def publish(sequence):
        directory = work / ('release-' + str(sequence))
        directory.mkdir()
        application = app_path(directory)
        if sys.platform == 'darwin':
            bundle = directory / 'WPILib Manager.app'
            shutil.copytree(args.app.resolve().parents[2], bundle)
            info = bundle / 'Contents/Info.plist'
            value = plistlib.loads(info.read_bytes())
            value['CFBundleVersion'] = f'1.0.{sequence}'
            info.write_bytes(plistlib.dumps(value))
            subprocess.run(['/usr/bin/codesign', '--force', '--sign', '-', str(bundle)], check=True)
            subprocess.run(['/usr/bin/codesign', '--verify', '--deep', '--strict', str(bundle)], check=True)
        else:
            shutil.copy2(args.app, application)
            with application.open('ab') as stream:
                stream.write(('\nWPILib native update fixture ' + str(sequence) + '\n').encode())
        (directory / 'WPILib-LICENSE.txt').write_text('Native update acceptance fixture; never distribute.', encoding='utf-8')
        archive = work / ('release-' + str(sequence) + '.zip')
        with zipfile.ZipFile(archive, 'w', zipfile.ZIP_DEFLATED, compresslevel=1) as zipped:
            for path in sorted(directory.rglob('*')):
                if path.is_file():
                    zipped.write(path, path.relative_to(directory).as_posix())
        prefix = f'releases/{sequence}/{digest(archive)}/'
        records, files = {}, {}
        names = {'application': 'manager-application.zip', 'bootstrap': 'bootstrap.json',
                 'provenance': 'manager-provenance.json', 'sbom': 'manager-sbom.cdx.json', 'acceptance': 'acceptance.json'}
        if sys.platform == 'darwin':
            names['macos_signing'] = 'macos-signing.json'
        for name, filename in names.items():
            data = archive.read_bytes() if name == 'application' else b'{}'
            files[prefix + filename] = data
            records[name] = {'path': prefix + filename, 'size': len(data), 'sha256': hashlib.sha256(data).hexdigest()}
        release = {'kind': 'manager-release', 'schema': 1, 'sequence': sequence, 'version': f'1.0.{sequence}',
            **{name: source[name] for name in ('target', 'season', 'channel')},
            'bootstrap_sha256': hashlib.sha256(canonical(source)).hexdigest(), 'source_revision': 'a' * 40,
            'entrypoint': {'path': application.relative_to(directory).as_posix(), 'size': application.stat().st_size, 'sha256': digest(application)},
            'platform_signing': 'developer-id-notarized' if sys.platform == 'darwin' else 'windows-authenticode-deferred' if os.name == 'nt' else 'not-applicable',
            'artifacts': records}
        store.publish_immutable(files)
        publish_catalog(store, source['client_updates'], keys, release, initialize=sequence == 1)
        return release

    try:
        cli('install-before-manager-update', 'install', '--bundle', baseline, '--package', 'org.wpilib.elastic', '--accept-licenses')
        original = digest(app_path(root))
        state_path = root / '.wpilib-manager.json'
        first = publish(1)
        unavailable['primary'] = bool(config.get('backup_port'))
        plan = cli('review-authenticated-manager-update', 'check-manager-update', '--online')
        assert plan['manager_release'] == first and plan['changed']
        if unavailable['primary']:
            assert any(port == config['backup_port'] for port, _ in requests)
            checks.append({'name': 'manager-feed-availability-fallback', 'status': 'passed'})
        unavailable['primary'] = False
        cli('manager-update-requires-consent', 'prepare-manager-update', '--expected-plan', plan['plan_id'], ok=False)
        assert digest(app_path(root)) == original
        prepared = cli('prepare-authenticated-manager', 'prepare-manager-update', '--expected-plan', plan['plan_id'], '--confirm-manager-update')
        staged = Path(prepared['candidate_application'])
        cli('old-manager-cannot-apply-replacement', 'update-manager', '--cached', '--expected-plan', plan['plan_id'], '--confirm-manager-update', ok=False)
        requests.clear()
        cli('replace-manager-from-verified-candidate', 'update-manager', '--cached', '--expected-plan', plan['plan_id'], '--confirm-manager-update', app=staged)
        assert requests == [] and digest(app_path(root)) == first['entrypoint']['sha256'] != original
        assert json.loads(state_path.read_bytes())['manager_release'] == first
        second = publish(2)
        plan = cli('review-next-manager-version', 'check-manager-update', '--online', app=app_path(root))
        prepared = cli('prepare-next-manager-version', 'prepare-manager-update', '--expected-plan', plan['plan_id'], '--confirm-manager-update', app=app_path(root))
        staged = Path(prepared['candidate_application'])
        cli('older-media-maintains-packages-without-manager-downgrade', 'update', '--bundle', candidate_bundle, '--package', 'org.wpilib.elastic', '--accept-licenses')
        assert digest(app_path(root)) == first['entrypoint']['sha256'] and json.loads(state_path.read_bytes())['manager_release'] == first
        cli('package-change-invalidates-manager-consent', 'update-manager', '--cached', '--expected-plan', plan['plan_id'], '--confirm-manager-update', app=staged, ok=False)
        plan = cli('review-manager-again-after-package-change', 'check-manager-update', '--cached', app=app_path(root))
        report = work / 'restarted-gui.json'
        requests.clear()
        # The previous frontend has already exited. Process identity waiting and
        # cancellation are also exercised against a live process in core tests.
        result = subprocess.run([str(staged), '--manager-update-handoff', str(root), plan['plan_id'],
            str(os.getpid()), 'already-closed-frontend', '--ui-test-report', str(report)], env=env,
            capture_output=True, text=True, timeout=180)
        (work / 'handoff.stderr').write_text(result.stderr, encoding='utf-8')
        assert result.returncode == 0, result.stderr
        deadline = time.monotonic() + 60
        frames = [report, report.with_suffix('.compact.json'), report.with_suffix('.compact-details.json')]
        # The detached GUI writes its initial report before rendering the two
        # minimum-size layouts. Wait for all atomic report writes, not just the
        # first one; the handoff process exiting does not mean the GUI has exited.
        while not all(path.exists() for path in frames):
            if report.exists():
                initial = json.loads(report.read_bytes())
                assert initial.get('status') != 'error' and not initial.get('error'), initial
            if time.monotonic() >= deadline:
                raise TimeoutError('Restarted GUI did not finish reports: ' + ', '.join(
                    path.name for path in frames if not path.exists()))
            time.sleep(.2)
        value = json.loads(report.read_bytes())
        assert value.get('status') != 'error' and not value.get('error'), value
        assert value['native_window'] and value['actions_visible'] and value['status_visible'], value
        assert value['result']['status'] == 'ok' and value['catalog_kind'] == 'installed', value
        for suffix in ('.compact.json', '.compact-details.json'):
            frame = json.loads(report.with_suffix(suffix).read_bytes())
            assert frame['native_window'] and frame['actions_visible'] and frame['status_visible'], frame
        assert digest(app_path(root)) == second['entrypoint']['sha256'] != first['entrypoint']['sha256']
        assert json.loads(state_path.read_bytes())['manager_release'] == second
        assert not requests, requests
        verify_installed(root, unpack_manifest(candidate_bundle)['org.wpilib.elastic'])
        checks.append({'name': 'native-handoff-replacement-and-retained-GUI-restart', 'status': 'passed'})
        publish_catalog(store, source['client_updates'], keys, first)
        cli('manager-rollback-rejected', 'check-manager-update', '--online', app=app_path(root), ok=False)
        completed = True
    finally:
        atomic_json(args.report, {'schema': 1, 'status': 'passed' if completed else 'failed',
            'application_sha256': digest(args.app), 'target': source['target'],
            'fixture_variants_only': True, 'production_signing_accepted': False, 'checks': checks})
        for server, thread in servers:
            server.shutdown(); thread.join(timeout=5); server.server_close()


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('app', 'fixture', 'work', 'report'):
        parser.add_argument('--' + name, type=Path, required=True)
    check(parser.parse_args())
