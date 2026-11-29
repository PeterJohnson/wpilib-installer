from pathlib import Path
import struct
import tempfile
import unittest
from unittest.mock import patch

from installer_tooling.package_validation import verify_package
from installer_tooling.payload import inventory


class PackageValidationTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    def package(self, name, content, upstream):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(content)
        records = inventory(self.root)
        return {'id': 'org.example.component', 'owned_files': list(records),
                'file_records': records, 'upstream': upstream}

    def test_documentation_and_data_packages_do_not_require_an_executable(self):
        package = self.package('documentation/index.html', b'<h1>SDK API</h1>',
                               {'tag': 'v1', 'entry_point': 'documentation/index.html'})
        files, evidence = verify_package(self.root, package, 'linux-x64')
        self.assertEqual(evidence['checks'], ['owned-files', 'entry-point'])
        self.assertEqual(evidence['entry_point'], 'documentation/index.html')
        self.assertEqual(set(files), {'documentation/index.html'})
        package['upstream'] = {'tag': 'v1'}
        self.assertEqual(verify_package(self.root, package, 'linux-x64')[1]['checks'], ['owned-files'])
        del package['upstream']
        self.assertEqual(verify_package(self.root, package, 'linux-x64')[1]['checks'], ['owned-files'])

    def test_entry_points_must_be_owned_contained_verified_files(self):
        package = self.package('documentation/index.html', b'documentation', {'entry_point': 'documentation/index.html'})
        extra = self.root / 'unowned.html'
        extra.write_text('not part of this component')
        for name in ('unowned.html', 'documentation', '../outside', 'missing.html'):
            with self.subTest(name=name), self.assertRaises(ValueError):
                verify_package(self.root, package | {'upstream': {'entry_point': name}}, 'linux-x64')
        (self.root / 'documentation/index.html').write_text('changed')
        with self.assertRaises(ValueError):
            verify_package(self.root, package, 'linux-x64')

    @staticmethod
    def macho(cpu=0x1000007):
        return b'\xcf\xfa\xed\xfe' + struct.pack('<I', cpu) + bytes(56)

    def test_standalone_macos_compiler_checks_architecture_without_assuming_app(self):
        package = self.package('systemcore/bin/clang', self.macho(), {'executable': 'systemcore/bin/clang'})
        with patch('installer_tooling.dashboard_packages.sys.platform', 'darwin'), patch('installer_tooling.dashboard_packages.run') as command:
            files, evidence = verify_package(self.root, package, 'macos-x64')
            self.assertEqual(evidence['native']['architectures'], ['x64'])
            self.assertFalse(evidence['native']['codesign_verified'])
            self.assertIn('systemcore/bin/clang', files)
            command.assert_not_called()
        for target in ('macos-arm64', 'windows-x64', 'linux-x64'):
            with self.subTest(target=target), self.assertRaisesRegex(ValueError, 'does not support'):
                verify_package(self.root, package, target)

    def test_macos_app_retains_strict_signature_verification(self):
        name = 'tools/Example.app/Contents/MacOS/Example'
        package = self.package(name, self.macho(), {'executable': name})
        with patch('installer_tooling.dashboard_packages.sys.platform', 'darwin'), patch('installer_tooling.dashboard_packages.run') as command:
            _, evidence = verify_package(self.root, package, 'macos-x64')
            self.assertTrue(evidence['native']['codesign_verified'])
            self.assertEqual(command.call_args.args[0], ['codesign', '--verify', '--deep', '--strict', '--verbose=4', self.root / 'tools/Example.app'])
            command.side_effect = ValueError('invalid signature')
            with self.assertRaisesRegex(ValueError, 'invalid signature'):
                verify_package(self.root, package, 'macos-x64')


if __name__ == '__main__':
    unittest.main()
