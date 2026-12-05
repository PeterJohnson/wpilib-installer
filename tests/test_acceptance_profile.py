"""Profiling must preserve failure semantics and omit sensitive arguments."""

import json
from pathlib import Path
import sys
import tempfile
import unittest

from installer_tooling import root_signing
from tools.profile_acceptance import profile


class AcceptanceProfileTests(unittest.TestCase):
    def test_reports_success_exit_and_failure_without_changing_them(self):
        original = root_signing.RootSigner.sign
        original_argv = sys.argv
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            script, report = work / 'probe.py', work / 'report.json'
            for code, result, exception in (
                ('pass', 'passed', None),
                ('raise SystemExit(0)', 'passed', SystemExit),
                ('raise SystemExit(7)', 'failed', SystemExit),
                ('raise RuntimeError("sensitive error")', 'failed', RuntimeError),
            ):
                script.write_text(code)
                with self.subTest(code=code):
                    if exception:
                        with self.assertRaises(exception) as caught:
                            profile(script, ['secret-argument'], report)
                        if exception == SystemExit:
                            self.assertEqual(caught.exception.code, 0 if result == 'passed' else 7)
                    else:
                        profile(script, ['secret-argument'], report)
                    evidence = json.loads(report.read_text())
                    self.assertEqual(evidence['status'], result)
                    self.assertGreaterEqual(evidence['wall_seconds'], 0)
                    self.assertNotIn('secret-argument', report.read_text())
                    self.assertNotIn('sensitive error', report.read_text())
                    self.assertIs(root_signing.RootSigner.sign, original)
                    self.assertIs(sys.argv, original_argv)

    def test_subprocess_measurement_includes_failed_calls(self):
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            script, report = work / 'probe.py', work / 'report.json'
            script.write_text('import subprocess, sys\nsubprocess.run([sys.executable, "-c", "raise SystemExit(2)"], check=True)\n')
            with self.assertRaises(Exception):
                profile(script, [], report)
            counters = json.loads(report.read_text())['counters']
            self.assertEqual(counters['subprocess_wall']['calls'], 1)
            self.assertGreater(counters['subprocess_wall']['seconds'], 0)
