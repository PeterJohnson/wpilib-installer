"""External publishers authorize references without rehosting upstream binaries."""
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import copy
import json
import os
import sys
from pathlib import Path
import tarfile
import tempfile
import threading
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.parse import quote

from installer_tooling.bundle import assemble
from installer_tooling.ci_publication import publisher_release, tuf_publisher_release
from installer_tooling.common import atomic_json, keygen, sign
from installer_tooling.external_assets import stage, validate_origins, validate_source
from installer_tooling.offline_acceptance import host_target
from installer_tooling.payload import verify_installed
from installer_tooling.qt_engine import build_installer, inventory as qt_inventory
from installer_tooling.reference_client import launch
from installer_tooling.release_composition import compose
from installer_tooling.repository import load_snapshot, publish, validate_index
from installer_tooling.sdk_packages import release_tar
from installer_tooling.tuf_repository import demo_trust, ROLES
from tests.test_ci_publication import MemoryStore
from tests import test_data_archives


class ExternalAssetTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix='wpilib-external-')
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.input, record, self.records = test_data_archives.DataArchiveTests.fixture(self, 'upstream')
        self.requests = []
        requests = self.requests

        class Handler(SimpleHTTPRequestHandler):
            def log_message(self, *_args):
                pass

            def do_GET(self):
                requests.append(self.path)
                if self.path == '/redirect':
                    self.send_response(302)
                    self.send_header('Location', '/' + quote(record['path']))
                    self.end_headers()
                    return
                super().do_GET()

        server = ThreadingHTTPServer(('127.0.0.1', 0), partial(Handler, directory=str(self.input)))
        self.addCleanup(server.server_close)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(thread.join)
        self.addCleanup(server.shutdown)
        self.origin = f'http://127.0.0.1:{server.server_port}'
        self.descriptor = {key: record[key] for key in ('prefix', 'size', 'sha256')}
        self.descriptor.update(url=self.origin + '/' + quote(record['path']) + '?download=1', download_name='editor-1.zip')
        self.key = self.root / 'publisher.pem'
        self.store = self.root / 'store'
        self.registry = {'schema': 1, 'target': host_target(), 'season': '2027', 'channel': 'fixture',
            'bundle_public_key': keygen(self.root / 'bundle.pem'),
            'repositories': {'editor': {'url': (self.store / host_target() / 'editor').as_uri(),
                'components': ['org.example.editor'], 'public_key': keygen(self.key),
                'external_origins': [self.origin]}}}
        self.policy = self.registry['repositories']['editor']
        self.spec = json.loads((self.input / 'spec.json').read_text())
        package = self.spec['packages'][0]
        package.pop('payload')
        package.pop('data_archive')
        package.update(external_archive=self.descriptor, file_records=self.records)
        self.handoff = self.root / 'handoff'
        self.handoff.mkdir()
        atomic_json(self.handoff / 'spec.json', self.spec)

    def test_only_registry_approved_direct_sources_are_fetched(self):
        archive = stage(self.descriptor, self.records, self.policy, self.root / 'verified')
        self.assertEqual(archive.read_bytes(), (self.input / 'original distribution.zip').read_bytes())
        self.assertEqual(self.requests, ['/original%20distribution.zip?download=1'])
        with self.assertRaises(HTTPError) as caught:
            stage(self.descriptor | {'url': self.origin + '/redirect'}, self.records, self.policy, self.root / 'redirected')
        self.assertEqual(caught.exception.code, 302)
        self.assertEqual(self.requests[-1], '/redirect')
        self.assertEqual(len(self.requests), 2)  # Even an approved-origin redirect is not followed.
        with patch('installer_tooling.external_assets.open_direct', side_effect=AssertionError('Unauthorized fetch')):
            with self.assertRaisesRegex(ValueError, 'not authorized'):
                stage(self.descriptor, self.records, {'external_origins': []}, self.root / 'denied')
        self.assertFalse((self.root / 'denied').exists())

    def test_origin_and_download_name_policy_rejects_ambiguous_inputs(self):
        for values in (None, [None], [{}], ['https://example.com/'], ['https://example.com/path'],
                       ['https://EXAMPLE.com'], ['https://example.com?query'], ['https://user@example.com'],
                       ['http://example.com'], ['https://example.com#fragment'],
                       ['https://example.com', 'https://example.com']):
            with self.subTest(values=values), self.assertRaises(ValueError):
                validate_origins(values)
        for name in ('../editor.zip', 'editor/file.zip', 'CON.zip', '.editor.zip', 'editor.zip?query', 'editor.exe'):
            with self.subTest(name=name), self.assertRaises(ValueError):
                validate_source({'url': self.descriptor['url'], 'download_name': name}, self.policy)

    def test_bad_digest_and_inventory_do_not_produce_a_staged_archive(self):
        for descriptor, records in ((self.descriptor | {'sha256': '0' * 64}, self.records),
                                    (self.descriptor, {})):
            with self.assertRaises(ValueError):
                stage(descriptor, records, self.policy, self.root / 'failed')
            self.assertFalse((self.root / 'failed').exists())

    def test_producer_handoff_contains_metadata_only_and_never_fetches(self):
        spec = compose([self.handoff / 'spec.json'], self.root / 'composed', ['org.example.editor'])
        package = json.loads(spec.read_text())['packages'][0]
        self.assertNotIn('payload', package)
        self.assertEqual(package['file_records'], self.records)
        self.assertEqual(package['external_archive'], self.descriptor)
        handoff = release_tar(spec, self.root / 'release.tar')
        with tarfile.open(handoff) as stream:
            self.assertEqual(set(stream.getnames()), {'spec.json', 'composition.json'})
        self.assertEqual(self.requests, [])

    @unittest.skipUnless(os.environ.get('IFW_PATH'), 'Set IFW_PATH to Qt IFW 4.11')
    def test_hosted_release_omits_archive_and_binds_source_to_signed_record(self):
        release = publish(self.handoff / 'spec.json', self.store, self.key, self.registry, os.environ['IFW_PATH'])
        envelope = json.loads((release / 'release.json').read_text())
        manifest = envelope['signed']
        self.assertEqual(manifest['schema'], 2)
        name = 'org.example.editor/1.0.0upstream.zip'
        self.assertEqual(manifest['external_files'], {name: {key: self.descriptor[key] for key in ('url', 'download_name')}})
        self.assertEqual(manifest['files'][name], {key: self.descriptor[key] for key in ('size', 'sha256')})
        self.assertFalse((release / name).exists())
        self.assertNotIn('external_archive', manifest['packages'][0])
        snapshot = load_snapshot(envelope, release.as_uri(), 'editor', self.registry)
        validate_index(snapshot, self.root / 'cache')
        with self.assertRaisesRegex(ValueError, 'explicit upstream or offline sidecar'):
            snapshot.file(name, self.root / 'cache')
        self.assertEqual({f.relative_to(release).as_posix() for f in release.rglob('*') if f.is_file()},
                         (set(manifest['files']) - {name}) | {'release.json'})
        for schema in (1, 99):
            with self.assertRaises(ValueError):
                load_snapshot(sign(manifest | {'schema': schema}, self.key), release.as_uri(), 'editor', self.registry)
        forged = copy.deepcopy(manifest)
        forged['external_files']['Updates.xml'] = forged['external_files'].pop(name)
        with self.assertRaisesRegex(ValueError, 'component data archive'):
            load_snapshot(sign(forged, self.key), release.as_uri(), 'editor', self.registry)
        forged = copy.deepcopy(manifest)
        extra = 'org.example.editor/1.0.0unreferenced.zip'
        forged['files'][extra] = forged['files'][name]
        forged['external_files'] = {extra: forged['external_files'][name]}
        snapshot = load_snapshot(sign(forged, self.key), release.as_uri(), 'editor', self.registry)
        with self.assertRaisesRegex(ValueError, 'Only Qt data archives'):
            validate_index(snapshot, self.root / 'cache')

    @unittest.skipUnless(os.environ.get('IFW_PATH'), 'Set IFW_PATH to Qt IFW 4.11')
    def test_both_ci_publication_paths_upload_only_hosted_files(self):
        ifw = os.environ['IFW_PATH']
        for tuf in (False, True):
            with self.subTest(tuf=tuf):
                store = MemoryStore()
                registry = copy.deepcopy(self.registry)
                if tuf:
                    keys_dir = self.root / 'tuf-keys'
                    registry['repositories']['editor']['tuf'] = demo_trust(keys_dir, 'external-editor', 'https://example.invalid/tuf')
                    keys = {role: [keys_dir / (role + '.pem')] for role in ROLES}
                    tuf_publisher_release(self.handoff / 'spec.json', registry, 'editor', store, self.key, ifw, keys, initialize=True)
                else:
                    publisher_release(self.handoff / 'spec.json', registry, 'editor', store, self.key, ifw, initialize=True)
                manifest = json.loads(store.objects['releases/1/release.json'].data)['signed']
                name = next(iter(manifest['external_files']))
                self.assertNotIn('releases/1/' + name, store.objects)
                self.assertTrue(all('releases/1/' + file in store.objects for file in manifest['files'] if file != name))

    @unittest.skipUnless(os.environ.get('IFW_PATH'), 'Set IFW_PATH to Qt IFW 4.11')
    def test_native_reference_online_install_and_offline_verified_archive_cache(self):
        ifw = os.environ['IFW_PATH']
        release = publish(self.handoff / 'spec.json', self.store, self.key, self.registry, ifw)
        envelope = json.loads((release / 'release.json').read_text())
        snapshot = load_snapshot(envelope, release.as_uri(), 'editor', self.registry)
        suffix = '.exe' if os.name == 'nt' else '.app' if sys.platform == 'darwin' else ''
        engine = build_installer(ifw, self.root / ('engine' + suffix))
        install, cache = self.root / 'installation with spaces', self.root / 'client-cache'
        self.requests.clear()
        launch(engine, [snapshot], cache, root=install, command='install',
               packages=['org.example.editor'], headless=True)
        verify_installed(install, envelope['signed']['packages'][0])
        self.assertEqual(self.requests, ['/original%20distribution.zip?download=1'])
        # Remove the only upstream copy. Offline maintenance must use the same
        # hash-verified archive cache and must never attempt an implicit fetch.
        (self.input / 'original distribution.zip').unlink()
        self.requests.clear()
        maintenance = install / ('maintenancetool' + suffix)
        launch(maintenance, [snapshot], cache, offline=True, root=install,
               command='remove', packages=['org.example.editor'], headless=True)
        self.assertEqual(qt_inventory(install), {})
        launch(maintenance, [snapshot], cache, offline=True, root=install,
               command='install', packages=['org.example.editor'], headless=True)
        verify_installed(install, envelope['signed']['packages'][0])
        self.assertEqual(self.requests, [])
        name = next(iter(snapshot.manifest['external_files']))
        (cache / self.descriptor['sha256']).write_bytes(b'corrupt')
        with self.assertRaisesRegex(ValueError, 'offline sidecar acquisition'):
            snapshot.file(name, cache)
        self.assertEqual(self.requests, [])

    @unittest.skipUnless(os.environ.get('IFW_PATH'), 'Set IFW_PATH to Qt IFW 4.11')
    def test_unsupported_bundle_assembly_preserves_last_success(self):
        ifw = os.environ['IFW_PATH']
        publish(self.input / 'spec.json', self.store, self.key, self.registry, ifw)
        output, cache = self.root / 'downloads', self.root / 'cache'
        assemble(self.registry, output, self.root / 'bundle.pem', cache)
        before = {p.name: p.read_bytes() for p in output.iterdir() if p.is_file()}
        self.spec['revision'] = 2
        self.spec['packages'][0]['version'] = '2.0.0'
        atomic_json(self.handoff / 'spec.json', self.spec)
        publish(self.handoff / 'spec.json', self.store, self.key, self.registry, ifw)
        self.requests.clear()
        with self.assertRaisesRegex(ValueError, 'sidecar-aware offline assembly'):
            assemble(self.registry, output, self.root / 'bundle.pem', cache)
        self.assertEqual(before, {p.name: p.read_bytes() for p in output.iterdir() if p.is_file()})
        self.assertEqual(self.requests, [])


if __name__ == '__main__':
    unittest.main()
