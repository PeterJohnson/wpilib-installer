"""Unchanged archive handoffs and real Qt extraction/upgrade ownership."""
import io
import json
import os
from pathlib import Path
import sys
import tarfile
import tempfile
import unittest
import warnings
import zipfile

from installer_tooling.common import atomic_json, digest, keygen
from installer_tooling.data_archives import stage
from installer_tooling.offline_acceptance import host_target
from installer_tooling.payload import inventory, verify_installed
from installer_tooling.qt_engine import build_installer, inventory as qt_inventory
from installer_tooling.reference_client import launch
from installer_tooling.release_archive import extract
from installer_tooling.release_composition import compose
from installer_tooling.repository import load_snapshot, publish
from installer_tooling.sdk_packages import release_tar


class DataArchiveTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix='wpilib-data-archive-')
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    def fixture(self, folder='input', suffix='.zip', revision=1):
        root = self.root / folder
        root.mkdir(parents=True)
        archive = root / ('original distribution' + suffix)
        files = {'Distribution/app.txt': b'upstream version ' + str(revision).encode(),
                 'Distribution/bin/editor': b'fixture executable',
                 ('Distribution/old.txt' if revision == 1 else 'Distribution/new.txt'): b'owned data'}
        if suffix == '.zip':
            with zipfile.ZipFile(archive, 'w') as stream:
                for name, value in files.items():
                    member = zipfile.ZipInfo(name)
                    member.external_attr = (0o100755 if name.endswith('/bin/editor') else 0o100644) << 16
                    stream.writestr(member, value)
                if os.name != 'nt':
                    link = zipfile.ZipInfo('Distribution/editor-link')
                    link.external_attr = 0o120777 << 16
                    stream.writestr(link, b'bin/editor')
        else:
            with tarfile.open(archive, 'w:gz') as stream:
                for name, value in files.items():
                    member = tarfile.TarInfo(name)
                    member.mode, member.size = (0o755 if name.endswith('/bin/editor') else 0o644), len(value)
                    stream.addfile(member, io.BytesIO(value))
                if os.name != 'nt':
                    link = tarfile.TarInfo('Distribution/editor-link')
                    link.type, link.linkname = tarfile.SYMTYPE, 'bin/editor'
                    stream.addfile(link)
        extract(archive, root / 'nested/payload/editor')
        record = {'path': archive.name, 'prefix': 'editor', 'size': archive.stat().st_size, 'sha256': digest(archive)}
        package = {'id': 'org.example.editor', 'version': str(revision) + '.0.0',
                   'name': 'Archive ownership fixture', 'payload': 'nested/payload',
                   'dependencies': {}, 'data_archive': record}
        spec = {'publisher': 'editor', 'target': host_target(), 'season': '2027',
                'channel': 'fixture', 'revision': revision, 'archive_format': '7z', 'packages': [package]}
        atomic_json(root / 'spec.json', spec)
        return root, record, inventory(root / 'nested/payload')

    def test_archive_bytes_and_normalized_inventory_survive_both_formats(self):
        for suffix in ('.zip', '.tar.gz'):
            with self.subTest(suffix=suffix):
                root, record, expected = self.fixture(suffix, suffix)
                copied = stage(record, root, expected, root / 'staged')
                self.assertEqual(copied.read_bytes(), (root / record['path']).read_bytes())
                extracted = root / 'proof' / record['prefix']
                extract(copied, extracted)
                self.assertEqual(inventory(root / 'proof'), expected)

    def test_wrong_length_digest_prefix_or_payload_cannot_stage(self):
        root, record, expected = self.fixture()
        changes = [{'size': record['size'] + 1}, {'sha256': '0' * 64},
                   {'prefix': 'another'}, {'prefix': '@HomeDir@'}, {'prefix': '../outside'},
                   {'path': '../outside.zip'}, {'url': 'https://example.invalid/ignored.zip'}]
        for change in changes:
            with self.subTest(change=change), self.assertRaises(ValueError):
                stage(record | change, root, expected, root / 'staged')
            self.assertFalse((root / 'staged').exists())
        (root / 'nested/payload/editor/Distribution/app.txt').write_bytes(b'normalized differently')
        with self.assertRaisesRegex(ValueError, 'declared payload'):
            stage(record, root, inventory(root / 'nested/payload'), root / 'staged')
        self.assertFalse((root / 'staged').exists())

    def test_unsafe_archive_is_rejected_even_with_matching_digest(self):
        for i, (name, message) in enumerate((('../outside', 'Unsafe relative'),
                                              ('Distribution/app.txt', 'Duplicate release'))):
            root, record, expected = self.fixture(f'malformed-{i}')
            with self.subTest(name=name):
                with warnings.catch_warnings(), zipfile.ZipFile(root / record['path'], 'a') as stream:
                    warnings.simplefilter('ignore', UserWarning)
                    stream.writestr(name, b'extra')
                record.update(size=(root / record['path']).stat().st_size, sha256=digest(root / record['path']))
                with self.assertRaisesRegex(ValueError, message):
                    stage(record, root, expected, root / 'staged')
                self.assertFalse((root / 'staged').exists())
        self.assertFalse((self.root / 'outside').exists())

    def test_archive_extension_and_regular_file_contract_are_enforced(self):
        root, record, expected = self.fixture(suffix='.tar.gz')
        renamed = root / 'renamed.zip'
        renamed.write_bytes((root / record['path']).read_bytes())
        with self.assertRaisesRegex(ValueError, 'ZIP format mismatch'):
            stage(record | {'path': renamed.name}, root, expected, root / 'staged')
        self.assertFalse((root / 'staged').exists())
        if os.name != 'nt':
            outside = self.root / 'outside.tar.gz'
            outside.write_bytes(renamed.read_bytes())
            link = root / 'linked.tar.gz'
            link.symlink_to(outside)
            with self.assertRaisesRegex(ValueError, 'regular file inside'):
                stage(record | {'path': link.name}, root, expected, root / 'staged')

    def test_composition_and_producer_handoff_keep_original_archive(self):
        root, record, expected = self.fixture()
        spec = compose([root / 'spec.json'], self.root / 'composed', ['org.example.editor'])
        package = json.loads(spec.read_text())['packages'][0]
        archive = spec.parent / package['data_archive']['path']
        self.assertEqual(digest(archive), record['sha256'])
        self.assertEqual(inventory(spec.parent / package['payload']), expected)
        handoff = release_tar(spec, self.root / 'handoff.tar')
        extract(handoff, self.root / 'unpacked')
        self.assertEqual(inventory(spec.parent), inventory(self.root / 'unpacked'))
        stage(package['data_archive'], self.root / 'unpacked', expected, self.root / 'restaged')
        archive.write_bytes(b'corrupt')
        with self.assertRaisesRegex(ValueError, 'locked bytes'):
            compose([spec], self.root / 'rejected', ['org.example.editor'])
        self.assertFalse((self.root / 'rejected').exists())

    @unittest.skipUnless(os.environ.get('IFW_PATH'), 'Set IFW_PATH to Qt IFW 4.11')
    def test_qt_preserves_bytes_and_owns_install_upgrade_and_remove(self):
        ifw = Path(os.environ['IFW_PATH'])
        suffix = '.exe' if os.name == 'nt' else '.app' if sys.platform == 'darwin' else ''
        engine = build_installer(ifw, self.root / ('engine' + suffix))
        key = self.root / 'publisher.pem'
        public = keygen(key)
        for number, archive_suffix in enumerate(('.zip', '.tar.gz')):
            with self.subTest(format=archive_suffix):
                store = self.root / f'store-{number}'
                registry = {'schema': 1, 'target': host_target(), 'season': '2027', 'channel': 'fixture',
                    'repositories': {'editor': {'url': (store / host_target() / 'editor').as_uri(),
                        'components': ['org.example.editor'], 'public_key': public}}}
                install = self.root / f'installation with spaces {number}'
                cache = self.root / f'cache-{number}'
                snapshots = []
                for revision in (1, 2):
                    root, record, expected = self.fixture(f'input-{number}-{revision}', archive_suffix, revision)
                    published = publish(root / 'spec.json', store, key, registry, ifw)
                    envelope = json.loads((published / 'release.json').read_text())
                    package = envelope['signed']['packages'][0]
                    self.assertNotIn('data_archive', package)  # No local build paths in metadata.
                    archive_name = f'org.example.editor/{revision}.0.0upstream{archive_suffix}'
                    self.assertEqual(digest(published / archive_name), record['sha256'])
                    snapshots = [load_snapshot(envelope, published.as_uri(), 'editor', registry)]
                    launch(engine if revision == 1 else install / ('maintenancetool' + suffix),
                           snapshots, cache, offline=True, root=install,
                           command='install' if revision == 1 else 'update', packages=['org.example.editor'], headless=True)
                    verify_installed(install, package)
                    self.assertEqual(qt_inventory(install), {'org.example.editor': f'{revision}.0.0'})
                    if revision == 2:
                        self.assertFalse((install / 'editor/Distribution/old.txt').exists())
                # A rejected candidate must leave the last successful index intact.
                index = store / host_target() / 'editor/index.json'
                before = index.read_bytes()
                bad = json.loads((root / 'spec.json').read_text())
                bad['revision'] = 3
                bad['packages'][0]['data_archive']['sha256'] = '0' * 64
                atomic_json(root / 'bad.json', bad)
                with self.assertRaisesRegex(ValueError, 'locked bytes'):
                    publish(root / 'bad.json', store, key, registry, ifw)
                self.assertEqual(index.read_bytes(), before)
                self.assertFalse((index.parent / 'releases/3').exists())
                (install / 'user-file.txt').write_text('preserve')
                launch(install / ('maintenancetool' + suffix), snapshots, cache, offline=True, root=install,
                       command='remove', packages=['org.example.editor'], headless=True)
                self.assertEqual(qt_inventory(install), {})
                self.assertTrue(all(not (install / name).exists() for name in expected))
                self.assertEqual((install / 'user-file.txt').read_text(), 'preserve')


if __name__ == '__main__':
    unittest.main()
