"""Development runs must be isolated and fail when captured UI evidence fails."""
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from tools.dev_ui import arguments, check_report, launch_arguments


class DevUiTests(unittest.TestCase):
    def test_startup_does_not_inherit_installer_identity_or_run_operations(self):
        with tempfile.TemporaryDirectory() as tmp:
            args = arguments(['--startup-only', '--work', tmp, '--ui-command', 'install'])
            with patch.dict(os.environ, {'WPILIB_MANAGER_APPLICATION': '/another/manager'}):
                command, env, report = launch_arguments(args)
            self.assertNotIn('WPILIB_MANAGER_APPLICATION', env)
            self.assertNotIn('--ui-test-command', command)
            # macOS /var aliases and Windows short temp paths normalize at launch.
            self.assertEqual(command[:2], ['--root', str(Path(tmp).resolve() / 'installation')])
            self.assertEqual(report, Path(tmp).resolve() / 'startup.json')

    def test_fixture_review_uses_explicit_manager_and_cannot_auto_accept(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for name in ('bootstrap.json', 'engine.zip', 'runtime.zip', 'manager', 'bundle.zip'):
                (root / name).touch()
            args = arguments(['--work', tmp, '--assets', tmp, '--manager', str(root / 'manager'),
                              '--bundle', str(root / 'bundle.zip'), '--report', str(root / 'ui.json'),
                              '--ui-command', 'verify,install', '--package', 'org.example.sdk',
                              '--no-download-assets'])
            command, env, _ = launch_arguments(args)
            self.assertEqual(env['WPILIB_MANAGER_APPLICATION'], str((root / 'manager').resolve()))
            self.assertIn('verify,install', command)
            self.assertNotIn('--accept-licenses', command)
            self.assertIn('--no-download-assets', command)
            self.assertFalse((root / 'installation').exists())

    def test_maintenance_entry_uses_local_inventory_without_original_media(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for name in ('bootstrap.json', 'engine.zip', 'runtime.zip', 'manager'):
                (root / name).touch()
            with patch('tools.dev_ui.Path.glob', return_value=[]):
                command, _, _ = launch_arguments(arguments([
                    '--work', tmp, '--assets', tmp, '--manager', str(root / 'manager'),
                    '--root', str(root / 'installed'), '--report', str(root / 'ui.json'),
                    '--maintenance-action', 'uninstall']))
            self.assertIn('--maintenance-action', command)
            self.assertNotIn('--ui-test-command', command)
            self.assertNotIn('--bundle', command)
            self.assertNotIn('--accept-licenses', command)

    def test_cancellation_hook_requires_an_automated_report(self):
        with self.assertRaisesRegex(ValueError, '--cancel-on requires --report'):
            launch_arguments(arguments(['--cancel-on', 'Verifying offline bundle']))

    def test_contrast_hook_requires_a_report_and_is_forwarded_to_startup(self):
        with self.assertRaisesRegex(ValueError, '--contrast requires'):
            launch_arguments(arguments(['--contrast', 'dark']))
        with tempfile.TemporaryDirectory() as tmp:
            command, _, report = launch_arguments(arguments([
                '--startup-only', '--work', tmp, '--contrast', 'light']))
            self.assertEqual(command[command.index('--ui-test-contrast') + 1], 'light')
            self.assertIsNotNone(report)

    def test_missing_fixture_fails_before_build_or_launch(self):
        with tempfile.TemporaryDirectory() as tmp:
            with self.assertRaisesRegex(ValueError, 'Prepare a matching fixture'):
                launch_arguments(arguments(['--assets', tmp]))

    def test_reports_detect_gui_errors_clipping_and_missing_evidence(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            report = root / 'ui.json'
            screenshot = root / 'ui.png'
            screenshot.touch()
            value = dict(error=None, native_window=True, status_visible=True,
                         actions_visible=True, screenshot=str(screenshot), status_text='Ready',
                         accessible_status='Ready', keyboard_accessibility={'forward': {}, 'backward': {}})
            paths = [report, *(report.with_suffix(f'.{p}.json') for p in
                              ('startup', 'compact', 'compact-details'))]
            for path in paths:
                path.write_text(json.dumps(value))
            check_report(report)
            with self.assertRaisesRegex(ValueError, 'checkpoint was not reached'):
                check_report(report, 'Verifying offline bundle')
            for bad in ({'error': 'Fixture trust mismatch'}, {'native_window': False},
                        {'actions_visible': False}, {'status_visible': False}, {'accessible_status': 'Stale status'}):
                with self.subTest(bad=bad):
                    report.write_text(json.dumps({**value, **bad}))
                    with self.assertRaises(ValueError):
                        check_report(report)
            report.write_text(json.dumps(value))
            compact = report.with_suffix('.compact.json')
            compact.write_text(json.dumps({**value, 'package_labels': {'sdk': 'SDK'}, 'profile_visible': False}))
            with self.assertRaisesRegex(ValueError, 'Use-case selection is hidden'):
                check_report(report)
            compact.write_text(json.dumps(value))
            keyboard = report.with_suffix('.compact-details.json')
            keyboard.write_text(json.dumps({**value, 'keyboard_accessibility': None}))
            with self.assertRaisesRegex(ValueError, 'Keyboard traversal was not checked'):
                check_report(report)
            keyboard.write_text(json.dumps(value))
            screenshot.unlink()
            with self.assertRaises(ValueError):
                check_report(report)
            screenshot.touch()
            report.unlink()
            with self.assertRaises(FileNotFoundError):
                check_report(report)


if __name__ == '__main__':
    unittest.main()
