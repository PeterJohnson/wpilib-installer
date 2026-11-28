"""Security and contract checks for the shared SDK recipe (no network needed)."""
import io
import json
import os
from pathlib import Path
import shutil
import tarfile
import tempfile
import unittest
from unittest.mock import patch
import zipfile

from installer_tooling.common import digest
from installer_tooling.payload import inventory
from installer_tooling.release_archive import extract
from installer_tooling.sdk_packages import import_legacy, package_inputs, release_definition, release_tar, verified_archive


class SdkPackageTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.inputs = self.root / 'producer'
        (self.inputs / 'maven/example/sdk/1').mkdir(parents=True)
        with zipfile.ZipFile(self.inputs / 'maven/example/sdk/1/sdk-1.jar', 'w') as jar:
            jar.writestr('example/Sdk.class', b'not executable test data')
        (self.inputs / 'licenses').mkdir()
        (self.inputs / 'licenses/sdk.txt').write_text('license')
        self.definition = {'packages': [{'id': 'org.wpilib.java', 'name': 'Java SDK',
            'publisher': 'core', 'version': '2027.0.8.1', 'dependencies': {}, 'release_date': '2026-11-28', 'provenance': {'commit': 'a' * 40}, 'files': inventory(self.inputs)}]}
        self.lock = {'kind': 'wpilib-java-sdk-lock', 'schema': 1, 'releases': {'v1': {
            'date': '2026-11-28', 'source': {'commit': 'a' * 40}, 'targets': {'linux-x64': self.definition}}}}
        self.lock_path = self.root / 'lock.json'
        self.save()

    def save(self):
        self.lock_path.write_text(json.dumps(self.lock))

    def package(self, output='release'):
        return package_inputs(self.lock_path, 'v1', 'linux-x64', self.inputs, self.root / output,
                              publisher='core', revision=1)

    def test_producer_needs_only_owned_files_and_tar_preserves_contract(self):
        (self.inputs / 'unrelated-build-output').write_text('must not ship')
        spec = self.package()
        actual = json.loads(spec.read_text())
        self.assertEqual(actual['packages'][0]['dependencies'], {})
        self.assertEqual(json.loads((spec.parent / 'provenance.json').read_text())['recipe_lock_sha256'], digest(self.lock_path))
        self.assertEqual(inventory(spec.parent / 'org.wpilib.java'), self.definition['packages'][0]['files'])
        handoff = release_tar(spec, self.root / 'handoff/release.tar')
        extract(handoff, self.root / 'unpacked')
        self.assertEqual(inventory(spec.parent), inventory(self.root / 'unpacked'))

    def test_tar_ending_in_jar_is_not_extracted_as_the_inner_zip(self):
        jar = self.inputs / 'maven/example/sdk/1/sdk-1.jar'
        archive = self.root / 'release.tar'
        with tarfile.open(archive, 'w') as out:
            out.add(jar, arcname='payload/library.jar')
        self.assertTrue(zipfile.is_zipfile(archive))  # Ambiguous probe caused the real failure.
        extract(archive, self.root / 'unpacked')
        self.assertEqual((self.root / 'unpacked/payload/library.jar').read_bytes(), jar.read_bytes())
        self.assertFalse((self.root / 'unpacked/example').exists())

    def test_bad_or_missing_producer_file_leaves_no_publishable_output(self):
        path = self.inputs / 'maven/example/sdk/1/sdk-1.jar'
        path.write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'differs from lock'):
            self.package()
        self.assertFalse((self.root / 'release').exists())
        path.unlink()
        with self.assertRaises(FileNotFoundError):
            self.package()
        self.assertFalse((self.root / 'release').exists())

    def test_colliding_ownership_and_incomplete_dependencies_are_rejected(self):
        self.definition['packages'].append(dict(self.definition['packages'][0], id='org.wpilib.sdk.common'))
        self.save()
        with self.assertRaisesRegex(ValueError, 'Conflicting ownership'):
            self.package()
        self.definition['packages'].pop()
        self.definition['packages'][0]['dependencies'] = {'org.wpilib.build': '2027.0.8.1'}
        self.save()
        with self.assertRaisesRegex(ValueError, 'Incomplete SDK'):
            self.package()

    def test_offline_cache_never_fetches_and_local_archives_are_verified(self):
        archive = self.root / 'source.tar'
        archive.write_bytes(b'locked')
        record = {'url': 'https://example.invalid/sdk.tar', 'size': 6, 'sha256': digest(archive)}
        cache = self.root / 'cache'
        cache.mkdir()
        with patch('installer_tooling.sdk_packages.cached_file', side_effect=AssertionError('network used')):
            with self.assertRaisesRegex(ValueError, 'Missing locked input'):
                verified_archive(record, cache, offline=True)
            shutil.copy2(archive, cache / record['sha256'])
            self.assertEqual(verified_archive(record, cache, offline=True), cache / record['sha256'])
            (cache / record['sha256']).write_bytes(b'broken')
            with self.assertRaisesRegex(ValueError, 'Locked input differs'):
                verified_archive(record, cache, offline=True)
            self.assertEqual(verified_archive(record, cache, archive=archive), archive)

    @unittest.skipIf(os.name == 'nt', 'POSIX SDK link/mode contract')
    def test_symlink_escape_is_rejected_before_copy(self):
        path = self.inputs / 'licenses/sdk.txt'
        path.unlink()
        path.symlink_to(self.root / 'outside')
        (self.root / 'outside').write_text('license')
        with self.assertRaises(ValueError):
            self.package()
        self.assertFalse((self.root / 'release').exists())

    def legacy(self, duplicate=False, missing=False):
        raw = self.root / 'raw'
        shutil.copytree(self.inputs, raw)
        (raw / 'licenses/sdk.txt').unlink()
        (raw / 'licenses').rmdir()
        (raw / 'installUtils').mkdir()
        gradle = raw / 'installUtils/gradle.zip'
        with zipfile.ZipFile(gradle, 'w') as archive:
            archive.writestr('gradle-test/LICENSE', b'Gradle license')
        self.definition.update({'legacy_files': inventory(raw), 'texts': {'licenses/sdk.txt': 'license'},
                                'gradle': {'legacy_archive': 'installUtils/gradle.zip', 'directory': 'gradle-test'},
                                'artifacts_member': 'release/artifacts.tar.gz'})
        (self.inputs / 'gradle/distributions/gradle-test').mkdir(parents=True)
        shutil.copy2(gradle, self.inputs / 'gradle/distributions/gradle.zip')
        (self.inputs / 'gradle/distributions/gradle-test/LICENSE').write_bytes(b'Gradle license')
        self.definition['packages'][0]['files'] = inventory(self.inputs)
        inner = self.root / 'inner.tar.gz'
        with tarfile.open(inner, 'w:gz') as out:
            for name in self.definition['legacy_files']:
                if missing and name.endswith('.jar'):
                    continue
                out.add(raw / name, arcname=name)
                if duplicate and name.endswith('.jar'):
                    out.add(raw / name, arcname=name)
            # Unselected legacy payload may have platform-specific case collisions.
            for name in ['sysroot/header.h', 'sysroot/HEADER.h']:
                member = tarfile.TarInfo(name)
                out.addfile(member, io.BytesIO())
        outer = self.root / 'legacy.tar.gz'
        with tarfile.open(outer, 'w:gz') as out:
            out.add(inner, arcname='release/artifacts.tar.gz')
        self.definition['archive'] = {'url': 'https://example.invalid/legacy.tar.gz',
                                      'size': outer.stat().st_size, 'sha256': digest(outer)}
        self.save()
        return outer

    def test_import_and_producer_outputs_match_the_locked_upstream_layout(self):
        archive = self.legacy()
        imported = import_legacy(self.lock_path, 'v1', 'linux-x64', self.root / 'imported',
                                 self.root / 'cache', archive=archive, offline=True)
        self.assertEqual(inventory(imported), self.definition['packages'][0]['files'])
        original = self.package()
        copied = package_inputs(self.lock_path, 'v1', 'linux-x64', imported, self.root / 'from-import',
                                publisher='core', revision=1)
        self.assertEqual(inventory(original.parent), inventory(copied.parent))

    def test_duplicate_selected_member_is_rejected(self):
        archive = self.legacy(duplicate=True)
        with self.assertRaisesRegex(ValueError, 'Duplicate selected'):
            import_legacy(self.lock_path, 'v1', 'linux-x64', self.root / 'imported', self.root / 'cache', archive=archive)
        self.assertFalse((self.root / 'imported').exists())

    def test_missing_selected_member_is_rejected(self):
        archive = self.legacy(missing=True)
        with self.assertRaisesRegex(ValueError, 'Missing selected'):
            import_legacy(self.lock_path, 'v1', 'linux-x64', self.root / 'imported', self.root / 'cache', archive=archive)
        self.assertFalse((self.root / 'imported').exists())

    def test_same_version_cannot_gain_new_release_metadata(self):
        other = json.loads(json.dumps(self.lock['releases']['v1']))
        other['targets']['linux-x64']['packages'][0]['release_date'] = '2026-11-29'
        self.lock['releases']['v2'] = other
        self.save()
        with self.assertRaisesRegex(ValueError, 'Same-version'):
            self.package()

    def test_unaccepted_target_is_not_silently_packaged(self):
        self.lock['releases']['v1']['targets']['windows-x64'] = self.definition
        self.save()
        with self.assertRaisesRegex(ValueError, 'not completed'):
            release_definition(self.lock_path, 'v1', 'windows-x64')


if __name__ == '__main__':
    unittest.main()
