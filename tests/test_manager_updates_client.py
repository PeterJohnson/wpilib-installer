"""Real TUF/C# discovery and staging, using inert executable bytes and test keys.

This does not execute a candidate or establish platform signing acceptance.
Set WPILIB_CORE_TESTS to the compiled Tests DLL or native contract executable.
"""
from datetime import datetime, timedelta, timezone
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading
import unittest
import zipfile

from installer_tooling.common import canonical, digest, keygen
from installer_tooling.manager_publication import entrypoint
from installer_tooling.offline_acceptance import host_target
from installer_tooling.tuf_repository import DirectoryStore, demo_trust, publish_catalog, ROLES


@unittest.skipUnless(os.environ.get('WPILIB_CORE_TESTS'), 'Requires the compiled C# core contracts')
class ManagerUpdateClientTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.origin = self.root / 'origin'
        self.origin.mkdir()
        self.requests = []
        requests = self.requests
        class Handler(SimpleHTTPRequestHandler):
            def log_message(self, *_args): pass
            def do_GET(self):
                requests.append(self.path)
                super().do_GET()
        self.server = ThreadingHTTPServer(('127.0.0.1', 0), partial(Handler, directory=str(self.origin)))
        thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        thread.start()
        def stop():
            self.server.shutdown(); thread.join(timeout=5); self.server.server_close()
        self.addCleanup(stop)
        base = 'http://127.0.0.1:' + str(self.server.server_port)
        self.source = {'kind': 'registry-source', 'schema': 1, 'registry_id': 'manager-fixture',
            'target': host_target(), 'season': '2027', 'channel': 'alpha',
            'public_key': keygen(self.root / 'archive.pem'), 'allow_loopback_http': True,
            'url': base + '/registry.json',
            'archive_policy': {'name': 'wpilib-archive-v2', 'lifetime': 'indefinite'},
            'tuf': demo_trust(self.root / 'registry-keys', 'registry', base + '/registry/tuf'),
            'client_updates': demo_trust(self.root / 'manager-keys', 'manager', base + '/manager/tuf')}
        self.source_path = self.root / 'source.json'
        self.source_path.write_bytes(canonical(self.source))
        self.store = DirectoryStore(self.origin / 'manager')
        self.keys = {role: [self.root / 'manager-keys' / (role + '.pem')] for role in ROLES}
        self.cache = self.root / 'cache'
        self.attempt = 0

    def publish(self, sequence=1, *, initialize=False, source_artifacts=False, **options):
        archive = self.root / ('manager-' + str(sequence) + '.zip')
        main = entrypoint(self.source['target'])
        executable = ('inert manager fixture ' + str(sequence)).encode()
        with zipfile.ZipFile(archive, 'w') as zipped:
            info = zipfile.ZipInfo(main); info.external_attr = 0o100755 << 16
            zipped.writestr(info, executable)
            zipped.writestr('WPILib-LICENSE.txt', 'Inert fixture only')
        prefix = f'releases/{sequence}/{digest(archive)}/'
        records = {}
        files = {}
        for name, filename in [('application', 'manager-application.zip'), ('bootstrap', 'bootstrap.json'),
                               ('provenance', 'manager-provenance.json'), ('sbom', 'manager-sbom.cdx.json'),
                               ('acceptance', 'acceptance.json'),
                               *([('manager_source', 'manager-source.tar'), ('source_inputs', 'manager-sources.zip')] if source_artifacts else []),
                               *([('macos_signing', 'macos-signing.json')] if self.source['target'].startswith('macos-') else [])]:
            data = archive.read_bytes() if name == 'application' else b'{}'
            files[prefix + filename] = data
            records[name] = {'path': prefix + filename, 'size': len(data), 'sha256': hashlib.sha256(data).hexdigest()}
        release = {'kind': 'manager-release', 'schema': 1, 'sequence': sequence, 'version': f'1.0.{sequence}',
            'target': self.source['target'], 'season': '2027', 'channel': 'alpha',
            'bootstrap_sha256': hashlib.sha256(canonical(self.source)).hexdigest(), 'source_revision': 'a' * 40,
            'entrypoint': {'path': main, 'size': len(executable), 'sha256': hashlib.sha256(executable).hexdigest()},
            'platform_signing': 'developer-id-notarized' if self.source['target'].startswith('macos-') else
                               'windows-authenticode-deferred' if os.name == 'nt' else 'not-applicable',
            'artifacts': records}
        self.store.publish_immutable(files)
        publish_catalog(self.store, self.source['client_updates'], self.keys, release, initialize=initialize, **options)
        return release

    def probe(self, *, cached=False, ok=True, cache=None):
        self.attempt += 1
        program = str(Path(os.environ['WPILIB_CORE_TESTS']).resolve())
        command = (['dotnet', program] if program.endswith('.dll') else [program])
        destination = self.root / ('staged-' + str(self.attempt))
        result = subprocess.run([*command, '--manager-update-probe', str(self.source_path),
            str(cache or self.cache), 'cache' if cached else 'live', str(destination)],
            capture_output=True, text=True, timeout=60)
        self.assertEqual(result.returncode == 0, ok, result.stderr)
        if ok:
            return json.loads(result.stdout)
        self.assertFalse(destination.exists(), result.stderr)
        return result.stderr

    def test_signed_source_artifacts_do_not_expand_the_updater_download(self):
        release = self.publish(initialize=True, source_artifacts=True)
        self.assertEqual(self.probe()['sequence'], release['sequence'])
        self.assertFalse(any(path.endswith(('manager-source.tar', 'manager-sources.zip')) for path in self.requests))

    def test_real_signature_download_and_cache_reverification(self):
        release = self.publish(initialize=True)
        result = self.probe()
        self.assertEqual(result['sha256'], release['entrypoint']['sha256'])
        self.requests.clear()
        self.assertEqual(self.probe(cached=True)['status'], 'verified-cache')
        self.assertEqual(self.requests, [])
        payload = self.cache / 'objects' / release['artifacts']['application']['sha256']
        payload.write_bytes(b'corrupt cache')
        self.probe(cached=True, ok=False)

    def test_fresh_signed_metadata_cannot_roll_back_manager_sequence(self):
        old = self.publish(initialize=True)
        self.probe()
        self.publish(2)
        self.assertEqual(self.probe()['sequence'], 2)
        publish_catalog(self.store, self.source['client_updates'], self.keys, old)
        self.assertIn('rollback', self.probe(ok=False))

    def test_tampered_online_metadata_never_falls_back_to_valid_cache(self):
        self.publish(initialize=True)
        self.probe()
        path = self.origin / 'manager/tuf/metadata/timestamp.json'
        value = json.loads(path.read_bytes()); value['signed']['version'] += 10
        path.write_bytes(canonical(value))
        self.probe(ok=False)

    def test_changed_download_bytes_and_expired_metadata_are_rejected(self):
        release = self.publish(initialize=True)
        payload = self.origin / 'manager' / release['artifacts']['application']['path']
        original = payload.read_bytes()
        payload.write_bytes(b'X' + original[1:])
        self.probe(ok=False)
        payload.write_bytes(original)
        self.probe()
        publish_catalog(self.store, self.source['client_updates'], self.keys, release,
                        now=datetime.now(timezone.utc) - timedelta(days=3))
        self.probe(cache=self.root / 'expired-cache', ok=False)


if __name__ == '__main__': unittest.main()
