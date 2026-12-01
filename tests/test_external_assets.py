"""External publishers authorize references without rehosting upstream binaries."""
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import copy
import json
import os
import shutil
import zipfile
import sys
from pathlib import Path
import tarfile
import tempfile
import threading
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.parse import quote

from installer_tooling.bundle import assemble, load_bundle
from installer_tooling.ci_publication import publisher_release, tuf_publisher_release
from installer_tooling.common import atomic_json, keygen, sign
from installer_tooling.external_assets import stage, validate_origins, validate_source, validate_downloads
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

    def test_local_publication_input_is_verified_without_fetch_or_rehosting(self):
        local = self.input / 'original distribution.zip'
        with patch('installer_tooling.external_assets.open_direct', side_effect=AssertionError('Unexpected fetch')):
            archive = stage(self.descriptor, self.records, self.policy, self.root / 'local', local=local)
            self.assertEqual(archive.read_bytes(), local.read_bytes())
            with self.assertRaisesRegex(ValueError, 'not authorized'):
                stage(self.descriptor, self.records, {'external_origins': []}, self.root / 'denied-local', local=local)
            local.write_bytes(b'corrupt')
            with self.assertRaises(ValueError):
                stage(self.descriptor, self.records, self.policy, self.root / 'corrupt-local', local=local)
        self.assertEqual(self.requests, [])
        self.assertFalse((self.root / 'corrupt-local').exists())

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

    def test_publication_sidecars_are_private_verified_and_removed_after_failure(self):
        from installer_tooling.offline_acceptance import prepared_sidecars, verify_sidecars
        requirement = {'publisher': 'editor', 'package': 'org.example.editor',
            'file': 'org.example.editor/1.0.0upstream.zip',
            **{key: self.descriptor[key] for key in ('url', 'download_name', 'size', 'sha256')}}
        record = {'registry_record': {'signed': {'registry': self.registry}},
                  'publication': {'signed': {'external_downloads': [requirement]}}}
        plan = {'current': record, 'previous': copy.deepcopy(record)}
        self.requests.clear()
        with self.assertRaisesRegex(RuntimeError, 'worker failed'):
            with prepared_sidecars(plan) as assets:
                self.assertEqual(len(assets), 1)  # Same bytes in both bundles need one download.
                verify_sidecars(plan, assets)
                self.assertFalse(assets[0].is_relative_to(self.root))
                with self.assertRaisesRegex(ValueError, 'exact candidate'):
                    verify_sidecars(plan, [])
                with self.assertRaisesRegex(ValueError, 'exact candidate'):
                    verify_sidecars(plan, [*assets, *assets])
                assets[0].write_bytes(b'corrupt')
                with self.assertRaisesRegex(ValueError, 'digest/length'):
                    verify_sidecars(plan, assets)
                raise RuntimeError('worker failed')
        self.assertFalse(assets[0].parent.exists())
        self.assertEqual(self.requests, ['/original%20distribution.zip?download=1'])

    @unittest.skipUnless(os.environ.get('IFW_PATH'), 'Set IFW_PATH to Qt IFW 4.11')
    def test_exact_offline_publication_gate_acquires_sidecars_and_keeps_last_success(self):
        from installer_tooling.bundle_publication import prepare_bundle, publish_candidate, read_page
        from installer_tooling.external_assets import acquire
        from installer_tooling.offline_acceptance import check_candidate, verify_acceptance
        from installer_tooling.registry_updates import publish_registry
        ifw = Path(os.environ['IFW_PATH'])
        self.registry['profiles'] = {'editor': ['org.example.editor']}
        source = {'kind': 'registry-source', 'schema': 1, 'registry_id': 'sidecar-publication-gate',
            **{key: self.registry[key] for key in ('target', 'season', 'channel')},
            'public_key': keygen(self.root / 'authority.pem'), 'url': (self.root / 'feed/registry.json').as_uri()}
        publish_registry(self.registry, source, self.root / 'authority.pem', 1, self.root / 'feed')
        source_path = self.root / 'source.json'
        atomic_json(source_path, source)
        destination, private = MemoryStore(), []
        public_url = 'https://downloads.example.invalid/' + host_target()

        def remember(source, record, cache, **kwargs):
            private.append(Path(cache))
            return acquire(source, record, cache, **kwargs)

        def baseline(_url, name, _record, _cache):
            path = self.root / 'baseline-download.zip'
            path.write_bytes(destination.objects[name].data)
            return path

        for revision in (1, 2):
            if revision == 2:
                _upstream, record, records = test_data_archives.DataArchiveTests.fixture(self, 'upstream/candidate', revision=2)
                self.spec['revision'] = revision
                self.spec['packages'][0].update(version='2.0.0', file_records=records,
                    external_archive={key: record[key] for key in ('prefix', 'size', 'sha256')} |
                    {'url': self.origin + '/candidate/' + quote(record['path']), 'download_name': 'editor-2.zip'})
                atomic_json(self.handoff / 'spec.json', self.spec)
            publish(self.handoff / 'spec.json', self.store, self.key, self.registry, ifw)
            candidate = self.root / f'candidate-{revision}'
            with patch('installer_tooling.bundle_publication.cached_file', side_effect=baseline):
                plan = prepare_bundle(source, destination, self.root / 'bundle.pem', self.root / 'assembly-cache',
                                      candidate, public_url, initialize=revision == 1)
            before = dict(destination.objects)
            self.requests.clear()
            with patch('installer_tooling.external_assets.acquire', side_effect=remember):
                report = check_candidate(candidate, source_path, ifw, self.root / f'native-{revision}',
                                         self.root / f'acceptance-{revision}.json')
            self.assertEqual(len(report['external_archives']), revision)
            self.assertEqual(report['suite'], 3)
            self.assertEqual(report['inventory']['org.example.editor'], f'{revision}.0.0')
            self.assertEqual(len(self.requests), revision)  # Acquisition only, never inside the isolated worker.
            self.assertTrue(all(not path.exists() for path in private))
            for bad in (report | {'external_archives': []}, report | {'suite': 2}):
                with self.assertRaisesRegex(ValueError, 'acceptance report'):
                    verify_acceptance(bad, candidate, plan)
            self.assertEqual(destination.objects, before)
            publish_candidate(source, destination, candidate, report, public_url, public_check=lambda *_: None)
            self.assertTrue(all(value.data != (self.input / 'original distribution.zip').read_bytes()
                                for value in destination.objects.values()))
            self.assertEqual(read_page(destination.objects['index.html'].data, source)['current'], plan['current'])

        successful = dict(destination.objects)
        # A corrupt or disappeared upstream source cannot produce a new passing
        # report, reuse a stale report, or mutate the previous public download.
        broken = self.input / 'candidate/original distribution.zip'
        broken.write_bytes(b'corrupt upstream')
        failed_report = self.root / 'failed-acceptance.json'
        atomic_json(failed_report, report)
        with patch('installer_tooling.external_assets.acquire', side_effect=remember):
            with self.assertRaises(ValueError):
                check_candidate(candidate, source_path, ifw, self.root / 'failed-native', failed_report)
        self.assertFalse(failed_report.exists())
        self.assertTrue(all(not path.exists() for path in private))
        self.assertEqual(destination.objects, successful)

    @unittest.skipUnless(os.environ.get('IFW_PATH'), 'Set IFW_PATH to Qt IFW 4.11')
    def test_sidecar_bundle_omits_upstream_bytes_and_binds_its_download_list(self):
        ifw = os.environ['IFW_PATH']
        publish(self.handoff / 'spec.json', self.store, self.key, self.registry, ifw)
        output, cache = self.root / 'downloads', self.root / 'cache'
        self.requests.clear()
        archive = assemble(self.registry, output, self.root / 'bundle.pem', cache)
        self.assertEqual(self.requests, [])
        with zipfile.ZipFile(archive) as stream:
            self.assertFalse(any(name.endswith('upstream.zip') for name in stream.namelist()))
            stream.extractall(self.root / 'media')
        bundle = self.root / 'media' / archive.stem
        path = bundle / 'bundle-manifest.json'
        manifest = json.loads(path.read_text())['signed']
        self.assertEqual(manifest['schema'], 4)
        requirement = manifest['external_downloads'][0]
        self.assertEqual(requirement['sha256'], self.descriptor['sha256'])
        self.assertEqual(requirement['url'], self.descriptor['url'])
        self.assertEqual(requirement['package'], 'org.example.editor')
        snapshots, _ = load_bundle(bundle, self.registry, self.root / 'client-cache')
        self.assertEqual(len(snapshots), 1)
        page = (output / 'index.html').read_text()
        self.assertIn('Additional upstream downloads', page)
        self.assertIn('editor-1.zip', page)
        self.assertIn(self.descriptor['sha256'], page)
        for change in ({'schema': 3}, {'external_downloads': []}):
            atomic_json(path, sign(manifest | change, self.root / 'bundle.pem'))
            with self.assertRaisesRegex(ValueError, 'external downloads differ'):
                load_bundle(bundle, self.registry, self.root / 'client-cache')
        atomic_json(path, sign(manifest, self.root / 'bundle.pem'))
        embedded = bundle / 'repos/editor/org.example.editor/1.0.0upstream.zip'
        shutil.copyfile(self.input / 'original distribution.zip', embedded)
        with self.assertRaisesRegex(ValueError, 'must not be embedded'):
            load_bundle(bundle, self.registry, self.root / 'client-cache')
        collision = copy.deepcopy(requirement)
        collision.update(file='org.example.editor/1.0.0another.zip', sha256='0' * 64)
        with self.assertRaisesRegex(ValueError, 'different archives'):
            validate_downloads([requirement, collision], self.registry)

    @unittest.skipUnless(os.environ.get('IFW_PATH'), 'Set IFW_PATH to Qt IFW 4.11')
    def test_offline_sidecars_selection_upgrade_and_retained_maintenance(self):
        ifw = os.environ['IFW_PATH']
        helper = self.handoff / 'helper/tools'
        helper.mkdir(parents=True)
        (helper / 'readme.txt').write_text('independent package')
        self.spec['packages'].append({'id': 'org.example.helper', 'name': 'Independent tools',
            'version': '1.0.0', 'dependencies': {}, 'payload': 'helper'})
        self.policy['components'].append('org.example.helper')
        self.registry['profiles'] = {'tools': ['org.example.helper'], 'editor': ['org.example.editor']}
        atomic_json(self.handoff / 'spec.json', self.spec)
        media, bundles, packages = self.root / 'media', [], []
        for revision in (1, 2):
            if revision == 2:
                upstream, record, expected = test_data_archives.DataArchiveTests.fixture(self, 'upstream/candidate', revision=2)
                self.spec['revision'] = revision
                self.spec['packages'][0].update(version='2.0.0', file_records=expected,
                    external_archive={key: record[key] for key in ('prefix', 'size', 'sha256')} |
                    {'url': self.origin + '/candidate/' + quote(record['path']), 'download_name': 'editor-2.zip'})
                atomic_json(self.handoff / 'spec.json', self.spec)
            published = publish(self.handoff / 'spec.json', self.store, self.key, self.registry, ifw)
            envelope = json.loads((published / 'release.json').read_text())
            packages.append(envelope['signed']['packages'][0])
            archive = assemble(self.registry, self.root / f'bundles-{revision}', self.root / 'bundle.pem', self.root / 'assembly-cache')
            with zipfile.ZipFile(archive) as stream:
                stream.extractall(media)
            bundles.append(media / archive.stem)
        cache = self.root / 'client-cache'
        old, _ = load_bundle(bundles[0], self.registry, cache)
        new, _ = load_bundle(bundles[1], self.registry, cache)
        suffix = '.exe' if os.name == 'nt' else '.app' if sys.platform == 'darwin' else ''
        engine = build_installer(ifw, self.root / ('engine' + suffix))
        # The tools profile requires no external download, even with an empty cache.
        tools = self.root / 'tools installation'
        self.requests.clear()
        with patch('installer_tooling.external_assets.open_direct', side_effect=AssertionError('Offline network used')):
            launch(engine, old, cache, offline=True, root=tools, command='install', profile='tools',
                   profiles=self.registry['profiles'], headless=True)
            self.assertEqual(qt_inventory(tools), {'org.example.helper': '1.0.0'})
            installation = self.root / 'editor installation'
            with self.assertRaisesRegex(ValueError, 'offline sidecar acquisition'):
                launch(engine, old, cache, offline=True, root=installation, command='install',
                       packages=['org.example.editor'], headless=True)
            self.assertFalse(installation.exists())
            sidecar1, sidecar2 = media / 'editor-1.zip', media / 'editor-2.zip'
            sidecar1.write_bytes(b'wrong download')
            with self.assertRaisesRegex(ValueError, 'sidecar differs'):
                launch(engine, old, cache, offline=True, root=installation, command='install',
                       packages=['org.example.editor'], assets=[sidecar1], headless=True)
            self.assertFalse(installation.exists())
            shutil.copyfile(self.input / 'original distribution.zip', sidecar1)
            shutil.copyfile(self.input / 'candidate/original distribution.zip', sidecar2)
            launch(engine, old, cache, offline=True, root=installation, command='install',
                   packages=['org.example.editor'], assets=[sidecar1], headless=True)
            verify_installed(installation, packages[0])
            maintenance = installation / ('maintenancetool' + suffix)
            launch(maintenance, new, cache, offline=True, root=installation, command='update',
                   packages=['org.example.editor'], assets=[sidecar2], headless=True)
            verify_installed(installation, packages[1])
            self.assertFalse((installation / 'editor/Distribution/old.txt').exists())
            # Retained metadata and archive caches must suffice after all origins,
            # original media, sidecars and the first engine have disappeared.
            shutil.rmtree(media)
            shutil.rmtree(self.input)
            shutil.rmtree(self.store)
            if engine.is_dir():
                shutil.rmtree(engine)
            else:
                engine.unlink()
            launch(maintenance, new, cache, offline=True, root=installation, command='remove',
                   packages=['org.example.editor'], headless=True)
            launch(maintenance, new, cache, offline=True, root=installation, command='install',
                   packages=['org.example.editor'], headless=True)
            verify_installed(installation, packages[1])
            current = self.spec['packages'][0]['external_archive']
            (cache / current['sha256']).write_bytes(b'corrupt')
            # Removing an installed component never needs its original archive.
            launch(maintenance, new, cache, offline=True, root=installation, command='remove',
                   packages=['org.example.editor'], headless=True)
            with self.assertRaisesRegex(ValueError, 'offline sidecar acquisition'):
                launch(maintenance, new, cache, offline=True, root=installation, command='install',
                       packages=['org.example.editor'], headless=True)
            self.assertEqual(qt_inventory(installation), {})
        self.assertEqual(self.requests, [])


if __name__ == '__main__':
    unittest.main()
