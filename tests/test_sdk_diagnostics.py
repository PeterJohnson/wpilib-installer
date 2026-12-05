import json
import os
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from tools import check_sdk_packages as sdk
from tools.windows_resources import snapshot


class SdkDiagnosticTests(unittest.TestCase):
    def test_upgrade_pair_is_independent_of_extra_recipes_and_lock_order(self):
        lock = {'releases': {'unrelated-producer': {}, 'v2027.0.0-alpha-8': {},
                             'v2027.0.0-alpha-7': {}}}
        self.assertEqual(sdk.acceptance_releases(lock),
                         ('v2027.0.0-alpha-7', 'v2027.0.0-alpha-8'))
        del lock['releases']['v2027.0.0-alpha-7']
        with self.assertRaisesRegex(ValueError, 'Missing SDK acceptance releases.*alpha-7'):
            sdk.acceptance_releases(lock)

    def test_checked_in_locks_support_the_historical_upgrade_pair(self):
        for family in ('sdk', 'tools', 'docs', 'cpp', 'training'):
            with self.subTest(family=family):
                lock = json.loads((sdk.REPO / f'packaging/wpilib-{family}-lock.json').read_text())
                self.assertEqual(sdk.acceptance_releases(lock), sdk.ACCEPTANCE_RELEASES)

    def test_diagnostic_worker_rejects_non_windows_and_non_ci_hosts_before_setup(self):
        for platform in (SimpleNamespace(name='posix', environ={'GITHUB_ACTIONS': 'true'}),
                         SimpleNamespace(name='nt', environ={})):
            with self.subTest(platform=platform), patch.object(sdk, 'os', platform):
                with self.assertRaisesRegex(ValueError, 'disposable Windows GitHub runner'):
                    sdk.worker(SimpleNamespace(network_diagnostic=True))

    def test_diagnostic_label_cannot_be_confused_with_normal_isolation(self):
        for diagnostic, expected in ((False, 'per-operation-test-application-firewall'),
                                     (True, 'enabled-diagnostic')):
            args = SimpleNamespace(network_diagnostic=diagnostic)
            with patch.object(sdk, 'os', SimpleNamespace(name='nt', environ={})), patch.object(sdk, 'worker') as worker:
                sdk.check(args)
            self.assertEqual(args.isolation, expected)
            worker.assert_called_once_with(args)

    def test_normal_github_windows_uses_the_isolated_user_controller(self):
        args = SimpleNamespace(network_diagnostic=False, work=Path('fixture'), app=Path('manager.exe'),
                               lock=Path('lock.json'), target='windows-x64')
        with patch.object(sdk, 'os', SimpleNamespace(name='nt', environ={'GITHUB_ACTIONS': 'true'})), \
             patch.object(sdk, 'worker') as worker, patch.object(sdk, 'windows_offline') as controller:
            sdk.check(args)
        worker.assert_not_called()
        command = controller.call_args.args[0]
        self.assertIn('worker', command)
        self.assertEqual(command[-2:], ['--isolation', 'user-scoped-firewall'])
        self.assertEqual(controller.call_args.kwargs['timeout'], 5400)

    def test_resource_observation_contains_memory_and_existing_volumes_on_windows(self):
        report = snapshot(Path.cwd(), Path.home())
        if os.name != 'nt':
            self.assertEqual(report, {})
            return
        self.assertGreater(report['physical_bytes'], 0)
        self.assertGreaterEqual(report['available_physical_bytes'], 0)
        self.assertTrue(report['volumes'])
        for volume, value in report['volumes'].items():
            self.assertEqual(volume, Path(volume).anchor)
            self.assertGreater(value['total'], 0)
            self.assertGreaterEqual(value['free'], 0)


if __name__ == '__main__':
    unittest.main()
