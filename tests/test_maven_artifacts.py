import copy
import unittest

from installer_tooling.maven_artifacts import validate_claims
from installer_tooling.repository import validate_packages, package_map, Snapshot


class MavenClaimsTests(unittest.TestCase):
    def package(self, name='maven/org/example/common/1.0/common-1.0.jar', id='sdk'):
        return {'id': id, 'version': '1.0', 'dependencies': {}, 'owned_files': [name],
                'file_records': {name: {'type': 'file', 'size': 10, 'sha256': 'a' * 64, 'executable': False}}}

    def test_independent_publisher_claims_and_versions(self):
        a, b = self.package(), self.package(id='vendor')
        validate_packages([a, b], ['sdk', 'vendor'])
        values = package_map([Snapshot({'packages': [a]}, {}, ''), Snapshot({'packages': [b]}, {}, '')])
        self.assertEqual(set(values), {'sdk', 'vendor'})
        b = self.package('maven/org/example/common/2.0/common-2.0.jar', 'vendor')
        validate_claims([a, b])

    def test_content_permissions_case_and_non_maven_conflicts(self):
        for case in ('hash', 'size', 'executable', 'xattrs', 'case', 'path', 'duplicate'):
            a, b = self.package(), self.package(id='vendor')
            name = a['owned_files'][0]
            if case == 'hash': b['file_records'][name]['sha256'] = 'b' * 64
            elif case == 'size': b['file_records'][name]['size'] = 11
            elif case == 'executable':
                for p in (a, b): p['file_records'][name]['executable'] = True
            elif case == 'xattrs':
                for p in (a, b): p['file_records'][name]['xattrs'] = {}
            elif case == 'case': b = self.package(name.upper(), 'vendor')
            elif case == 'path': a, b = self.package('tools/common.jar'), self.package('tools/common.jar', 'vendor')
            else: b['owned_files'].append(name)
            with self.subTest(case=case), self.assertRaises(ValueError): validate_claims([a, b])

    def test_snapshot_files_and_parent_poms(self):
        for name in ('maven/org/example/parent/1.0/parent-1.0.pom',
                     'maven/org/example/common/1.0-SNAPSHOT/common-1.0-20261204.120000-1.jar',
                     'maven/org/example/common/1.0-SNAPSHOT/maven-metadata.xml'):
            validate_claims([self.package(name), self.package(name, 'vendor')])
