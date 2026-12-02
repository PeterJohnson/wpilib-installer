import base64
import hashlib
import json
from pathlib import Path
import tempfile
import unittest
import zipfile

from tools.collect_nuget_notices import collect


class NugetNoticesTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.cache = self.root / 'cache'
        self.package = self.cache / 'example/1.2.3'
        self.package.mkdir(parents=True)
        self.archive = self.package / 'example.1.2.3.nupkg'
        self.output = self.root / 'output'
        self.assets = self.root / 'project.assets.json'
        self.content_hash = base64.b64encode(b'c' * 64).decode()
        self.inventory = {'version': 4, 'packageFolders': {str(self.cache): {}}, 'libraries': {
            'Example/1.2.3': {'type': 'package', 'path': 'example/1.2.3', 'sha512': self.content_hash}}}
        self.assets.write_text(json.dumps(self.inventory))
        self.make_archive()

    def make_archive(self, *, license_file='terms.txt', extras=None, package_id='Example'):
        with zipfile.ZipFile(self.archive, 'w') as archive:
            archive.writestr('Example.nuspec', f'''<package xmlns="urn:nuget"><metadata>
              <id>{package_id}</id><version>1.2.3</version><authors>Example Author</authors>
              <license type="file">{license_file}</license>
              <repository type="git" url="https://example.test/source" commit="abc"/>
            </metadata></package>''')
            archive.writestr('terms.txt', 'upstream license bytes\r\n')
            archive.writestr('nested/THIRD-PARTY-NOTICES.txt', 'nested attribution')
            archive.writestr('lib/example.dll', b'not a notice')
            for name, data in (extras or {}).items():
                member = zipfile.ZipInfo('placeholder')
                member.filename = name
                archive.writestr(member, data)
        Path(str(self.archive) + '.sha512').write_text(base64.b64encode(hashlib.sha512(self.archive.read_bytes()).digest()).decode())
        (self.package / '.nupkg.metadata').write_text(json.dumps({'version': 2, 'contentHash': self.content_hash,
                                                                 'source': 'https://not-exported.test/private'}))

    def collect(self):
        return collect([self.assets, self.assets], self.output)

    def test_retains_exact_notices_and_metadata_without_cache_paths(self):
        report = self.collect()
        self.assertFalse(report['complete'])
        self.assertEqual(len(report['packages']), 1)
        record = report['packages'][0]
        self.assertEqual(record['notice_files'], ['nested/THIRD-PARTY-NOTICES.txt', 'terms.txt'])
        self.assertEqual(record['repository']['commit'], 'abc')
        self.assertEqual((self.output / 'example/1.2.3/terms.txt').read_bytes(), b'upstream license bytes\r\n')
        self.assertFalse((self.output / 'example/1.2.3/lib/example.dll').exists())
        serialized = (self.output / 'inventory.json').read_bytes()
        self.assertNotIn(str(self.root), serialized.decode())
        self.assertNotIn('not-exported', serialized.decode())
        (self.output / 'stale.txt').write_text('old notice')
        self.collect()
        self.assertEqual(serialized, (self.output / 'inventory.json').read_bytes())
        self.assertFalse((self.output / 'stale.txt').exists())

    def test_changed_archive_or_restore_identity_fails_without_replacing_inventory(self):
        self.collect()
        original = (self.output / 'inventory.json').read_bytes()
        with self.archive.open('ab') as stream:
            stream.write(b'changed')
        with self.assertRaisesRegex(ValueError, 'archive digest mismatch'):
            self.collect()
        self.assertEqual(original, (self.output / 'inventory.json').read_bytes())
        self.make_archive()
        self.inventory['libraries']['Example/1.2.3']['sha512'] = base64.b64encode(b'x' * 64).decode()
        self.assets.write_text(json.dumps(self.inventory))
        with self.assertRaisesRegex(ValueError, 'content hash mismatch'):
            self.collect()

    def test_source_supplement_is_bound_to_exact_dependency_and_file_bytes(self):
        notices = self.root / 'source-notices'
        notices.mkdir()
        data = b'exact upstream attribution'
        (notices / 'LICENSE').write_bytes(data)
        lock = {'schema': 1, 'packages': {'example': {
            'version': '1.2.3', 'repository': {'type': 'git', 'url': 'https://example.test/source', 'commit': 'abc'},
            'file': 'LICENSE', 'sha256': hashlib.sha256(data).hexdigest(),
            'source_url': 'https://example.test/source/blob/abc/LICENSE'}}}
        lock_path = notices / 'sources.json'
        lock_path.write_text(json.dumps(lock))
        report = collect([self.assets], self.output, source_notices=notices)
        self.assertEqual((self.output / 'example/1.2.3/upstream-source/LICENSE').read_bytes(), data)
        self.assertFalse(report['packages'][0]['needs_source_notice_review'])
        (notices / 'LICENSE').write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'source notice hash mismatch'):
            collect([self.assets], self.output, source_notices=notices)
        (notices / 'LICENSE').write_bytes(data)
        lock['packages']['example']['repository']['commit'] = 'different'
        lock_path.write_text(json.dumps(lock))
        with self.assertRaisesRegex(ValueError, 'changed NuGet dependency'):
            collect([self.assets], self.output, source_notices=notices)

    def test_missing_declared_license_and_wrong_package_identity_fail(self):
        self.make_archive(license_file='missing.txt')
        with self.assertRaisesRegex(ValueError, 'license file is missing'):
            self.collect()
        self.make_archive(package_id='Different')
        with self.assertRaisesRegex(ValueError, 'specification disagrees'):
            self.collect()

    def test_unsafe_or_colliding_archive_paths_fail_before_writing(self):
        for name in ('../LICENSE', '/LICENSE', 'nested\\LICENSE', 'nested/../LICENSE', 'TERMS.TXT'):
            with self.subTest(name=name):
                self.make_archive(extras={name: 'bad'})
                with self.assertRaises(ValueError):
                    self.collect()
                self.assertFalse(self.output.exists())

    def test_package_without_notice_is_reported_incomplete(self):
        with zipfile.ZipFile(self.archive, 'w') as archive:
            archive.writestr('Example.nuspec', '<package><metadata><id>Example</id><version>1.2.3</version><license type="expression">MIT</license></metadata></package>')
        Path(str(self.archive) + '.sha512').write_text(base64.b64encode(hashlib.sha512(self.archive.read_bytes()).digest()).decode())
        report = self.collect()
        self.assertEqual(report['packages'][0]['notice_files'], [])
        self.assertEqual(report['packages'][0]['license'], {'type': 'expression', 'value': 'MIT'})
        self.assertFalse(report['complete'])
