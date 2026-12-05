"""Signing order, credential separation, failure handling and native ZIP sealing."""
import json
import os
from pathlib import Path
import plistlib
import subprocess
import tempfile
import unittest
from unittest.mock import patch

from tools.build_client import zip_tree
from tools.macos_signing import MacSigning


class MacSigningTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.platform = patch('tools.macos_signing.sys.platform', 'darwin')
        self.platform.start()
        self.addCleanup(self.platform.stop)

    def bundle(self):
        app = self.root / 'Engine.app'
        binary = app / 'Contents/MacOS/engine'
        binary.parent.mkdir(parents=True)
        binary.write_bytes(bytes.fromhex('cffaedfe') + b'fixture')
        binary.chmod(0o755)
        (app / 'Contents/Info.plist').write_bytes(plistlib.dumps({'CFBundleExecutable': 'engine'}))
        return app, binary

    def commands(self, status='Accepted'):
        def invoke(command, **kwargs):
            if command[0] == 'ditto':
                Path(command[-1]).write_bytes(b'submitted fixture')
            return subprocess.CompletedProcess(command, 0, json.dumps({'status': status, 'id': 'submission-id'}), '')
        return patch('tools.macos_signing.subprocess.run', side_effect=invoke)

    def test_release_cannot_omit_notarization_or_use_adhoc_identity(self):
        for identity, profile, adhoc in [(None, None, False), ('-', 'profile', False),
                                         ('Developer ID', None, False), ('Developer ID', 'profile', True),
                                         ('Developer ID', 'profile', False)]:
            with self.subTest(identity=identity, adhoc=adhoc), self.assertRaises(ValueError):
                MacSigning(identity, profile, adhoc=adhoc)

    def test_signs_inside_out_then_notarizes_staples_and_verifies(self):
        app, binary = self.bundle()
        with self.commands() as run:
            signing = MacSigning('Developer ID', 'private-profile', bundle_version='2027.0.8')
            signing.bundle(app, 'worker', jit=True)
        commands = [call.args[0] for call in run.call_args_list]
        signs = [command for command in commands if '--sign' in command]
        self.assertEqual([command[-1] for command in signs], [str(binary), str(app)])
        self.assertTrue(all('--deep' not in command and '--timestamp' in command for command in signs))
        self.assertTrue(all('--entitlements' in command for command in signs))
        submit = next(i for i, command in enumerate(commands) if 'submit' in command)
        staple = next(i for i, command in enumerate(commands) if 'staple' in command)
        self.assertLess(submit, staple)
        self.assertEqual(commands[-1][0:2], ['codesign', '--verify'])
        self.assertEqual(signing.records[0]['notarization'], 'Accepted')
        self.assertEqual(len(signing.records[0]['submitted_sha256']), 64)

    def test_rejected_notarization_does_not_staple_or_record_success(self):
        app, _ = self.bundle()
        signing = MacSigning('Developer ID', 'profile', bundle_version='2027.0.8')
        with self.commands('Invalid') as run, self.assertRaisesRegex(ValueError, 'did not accept'):
            signing.bundle(app, 'worker')
        self.assertFalse(any('staple' in call.args[0] for call in run.call_args_list))
        self.assertEqual(signing.records, [])

    def test_adhoc_mode_never_invokes_notary_or_uses_secure_timestamp(self):
        app, _ = self.bundle()
        with self.commands() as run:
            signing = MacSigning(adhoc=True)
            signing.bundle(app, 'worker')
            signing.report(self.root / 'report.json')
        self.assertFalse(any(call.args[0][0] in ('ditto', 'xcrun') for call in run.call_args_list))
        self.assertTrue(all('--timestamp=none' in call.args[0] for call in run.call_args_list if '--sign' in call.args[0]))
        self.assertEqual(json.loads((self.root / 'report.json').read_text())['mode'], 'adhoc-acceptance')

    def test_private_bundle_and_zip_roundtrip_preserve_code_notices_and_modes(self):
        inputs = self.root / 'private'
        inputs.mkdir()
        executable = inputs / 'wpilib-client'
        executable.write_bytes(bytes.fromhex('cffaedfe') + b'private fixture')
        executable.chmod(0o755)
        (inputs / 'libAvaloniaNative.dylib').write_bytes(executable.read_bytes())
        (inputs / 'avalonia-notices').mkdir()
        (inputs / 'avalonia-notices/LICENSE').write_text('test notice')
        (inputs / 'tuf-notices').mkdir()
        (inputs / 'tuf-notices/LICENSE.txt').write_text('TUF MIT license')
        (inputs / 'tuf-notices/source-lock.json').write_text('{}')
        (inputs / 'nuget-notices').mkdir()
        (inputs / 'nuget-notices/inventory.json').write_text('{}')
        (inputs / 'ifw-notices').mkdir()
        (inputs / 'ifw-notices/inventory.json').write_text('{"complete":false}')
        (inputs / 'qt-notices/qtbase').mkdir(parents=True)
        (inputs / 'qt-notices/qtbase/LICENSE').write_text('original Qt notice')
        (inputs / 'WPILib-LICENSE.txt').write_text('WPILib BSD license fixture')
        (inputs / 'wpilib-client.pdb').write_text('excluded symbols')
        (inputs / 'Avalonia.Base.xml').write_text('<doc>compiler documentation</doc>')
        (inputs / 'Avalonia.xml').write_text('<doc>compiler documentation</doc>')
        stage = self.root / 'payload'
        with self.commands():
            signing = MacSigning(adhoc=True)
            signing.private(inputs, stage)
        app = stage / 'WPILib Client.app'
        self.assertEqual((app / 'Contents/Resources/avalonia-notices/LICENSE').read_text(), 'test notice')
        self.assertEqual((app / 'Contents/Resources/tuf-notices/LICENSE.txt').read_text(), 'TUF MIT license')
        self.assertEqual((app / 'Contents/Resources/tuf-notices/source-lock.json').read_text(), '{}')
        self.assertEqual((app / 'Contents/Resources/nuget-notices/inventory.json').read_text(), '{}')
        self.assertEqual((app / 'Contents/Resources/ifw-notices/inventory.json').read_text(), '{"complete":false}')
        self.assertEqual((app / 'Contents/Resources/qt-notices/qtbase/LICENSE').read_text(), 'original Qt notice')
        self.assertEqual((app / 'Contents/Resources/WPILib-LICENSE.txt').read_text(), 'WPILib BSD license fixture')
        self.assertTrue((app / 'Contents/Resources/wpilib.icns').is_file())
        self.assertEqual(plistlib.loads((app / 'Contents/Info.plist').read_bytes())['CFBundleIconFile'], 'wpilib.icns')
        self.assertFalse(list(app.rglob('*.pdb')))
        self.assertFalse(list(app.rglob('*.xml')))
        archive = self.root / 'application.zip'
        zip_tree(stage, archive)
        def verify(path):
            self.assertEqual((path / 'Contents/Resources/tuf-notices/LICENSE.txt').read_text(), 'TUF MIT license')
            binary = path / 'Contents/MacOS/wpilib-client'
            if os.name != 'nt':
                self.assertEqual(binary.stat().st_mode & 0o777, 0o755)
            self.assertEqual(binary.read_bytes(), executable.read_bytes())
        with patch.object(signing, 'verify', side_effect=verify) as verifier:
            signing.verify_archive(archive)
            verifier.assert_called_once()
        if os.name != 'nt':
            real = self.root / 'canonical-temp'
            real.mkdir()
            alias = self.root / 'temp-alias'
            alias.symlink_to(real, target_is_directory=True)
            with patch('tools.macos_signing.tempfile.TemporaryDirectory') as temporary, patch.object(signing, 'verify', side_effect=verify):
                temporary.return_value.__enter__.return_value = str(alias)
                signing.verify_archive(archive)

    def test_unreviewed_nested_bundle_fails_before_signing(self):
        app, _ = self.bundle()
        (app / 'Contents/Frameworks/Nested.framework').mkdir(parents=True)
        with self.commands() as run, self.assertRaisesRegex(ValueError, 'Nested signing layout'):
            MacSigning(adhoc=True).bundle(app, 'worker')
        run.assert_not_called()


if __name__ == '__main__':
    unittest.main()
