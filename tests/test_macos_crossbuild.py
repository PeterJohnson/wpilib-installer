"""Target selection must stay explicit and preserve bootstrap binding."""

import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from tools.build_client import build, build_target
from tools.check_macos_crossbuild import check


class MacCrossbuildTests(unittest.TestCase):
    def test_only_same_os_mac_crossbuild_is_enabled(self):
        for host in ('macos-arm64', 'macos-x64', 'linux-x64', 'windows-x64'):
            with patch('tools.build_client.platform.system', return_value={'macos': 'Darwin', 'linux': 'Linux', 'windows': 'Windows'}[host.split('-')[0]]), patch('tools.build_client.platform.machine', return_value='arm64' if host.endswith('arm64') else 'x86_64'):
                self.assertEqual(build_target(), host)
                for target in ('macos-arm64', 'macos-x64', 'linux-x64', 'windows-x64', 'linux-arm64', 'unknown'):
                    allowed = target == host or host.startswith('macos-') and target.startswith('macos-')
                    with self.subTest(host=host, target=target):
                        if allowed:
                            self.assertEqual(build_target(target), target)
                        else:
                            with self.assertRaises(ValueError):
                                build_target(target)

    def test_bootstrap_must_match_explicit_target_before_building(self):
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            source = work / 'source.json'
            source.write_text(json.dumps({'target': 'macos-arm64'}))
            with patch('tools.build_client.platform.system', return_value='Darwin'), patch('tools.build_client.platform.machine', return_value='arm64'), patch('installer_tooling.registry_updates.validate_source'), patch('tools.client_provenance.source_identity', return_value={'modified': True}):
                with self.assertRaisesRegex(ValueError, 'Bootstrap must match selected'):
                    build(source, work / 'ifw', work / 'output', work / 'assets', target='macos-x64')
            self.assertFalse((work / 'assets').exists())

    def test_architecture_audit_rejects_wrong_manager_and_translated_host(self):
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            for name in ('aot/private/wpilib-client', 'assets/engine.app/Contents/MacOS/engine'):
                path = work / name
                path.parent.mkdir(parents=True)
                path.write_bytes(bytes.fromhex('cffaedfe'))
            with patch('tools.check_macos_crossbuild.sys.platform', 'darwin'), patch('tools.check_macos_crossbuild.platform.machine', return_value='arm64'), patch('tools.check_macos_crossbuild.subprocess.run') as run, patch('tools.check_macos_crossbuild.subprocess.check_output') as lipo:
                run.return_value.returncode = 0
                run.return_value.stdout = '0\n'
                lipo.return_value = 'arm64\n'
                with self.assertRaisesRegex(ValueError, 'Unexpected architectures'):
                    check('macos-x64', work, work / 'probe', work / 'report.json')
                lipo.return_value = 'x86_64\n'
                check('macos-x64', work, work / 'probe', work / 'report.json')
                self.assertEqual(json.loads((work / 'report.json').read_text())['manager_execution'], 'Rosetta')
                run.return_value.stdout = '1\n'
                with self.assertRaisesRegex(ValueError, 'must not run under Rosetta'):
                    check('macos-x64', work, work / 'probe', work / 'report.json')
