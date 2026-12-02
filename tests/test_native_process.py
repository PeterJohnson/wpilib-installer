"""Native runner must not wait indefinitely for inherited output pipe handles."""
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

from tools.native_process import run_bounded, WindowsOwnedProcess


class NativeProcessTests(unittest.TestCase):
    def owned_child(self, source):
        process = subprocess.Popen([sys.executable, '-c', source], stdin=subprocess.PIPE)
        def cleanup():
            if process.poll() is None:
                process.kill()
            process.wait(timeout=10)
            if process.stdin:
                process.stdin.close()
        self.addCleanup(cleanup)
        return process

    @unittest.skipUnless(os.name == 'nt', 'Native Windows handles')
    def test_owned_cleanup_accepts_a_verified_normal_exit(self):
        process = self.owned_child('import sys; sys.stdin.read(1)')
        owned = WindowsOwnedProcess(process.pid, Path(sys.executable).parent)
        self.addCleanup(owned.close)
        process.communicate(b'x', timeout=10)
        with mock.patch('tools.native_process.subprocess.run') as taskkill:
            owned.stop_tree()
            taskkill.assert_not_called()
        self.assertTrue(owned.exited())

    @unittest.skipUnless(os.name == 'nt', 'Native Windows handles')
    def test_owned_cleanup_waits_for_its_running_process(self):
        process = self.owned_child('import time; time.sleep(30)')
        owned = WindowsOwnedProcess(process.pid, Path(sys.executable).parent)
        self.addCleanup(owned.close)
        owned.stop_tree()
        self.assertTrue(owned.exited())
        self.assertIsNotNone(process.poll())

    @unittest.skipUnless(os.name == 'nt', 'Native Windows handles')
    def test_owned_cleanup_verifies_exit_after_taskkill_race(self):
        process = self.owned_child('import sys; sys.stdin.read(1)')
        owned = WindowsOwnedProcess(process.pid, Path(sys.executable).parent)
        self.addCleanup(owned.close)
        def exited_before_taskkill(command, **_):
            process.communicate(b'x', timeout=10)
            return subprocess.CompletedProcess(command, 128, '', 'Process already exited')
        with mock.patch('tools.native_process.subprocess.run', side_effect=exited_before_taskkill) as taskkill:
            owned.stop_tree()
            taskkill.assert_called_once()
        self.assertTrue(owned.exited())

    @unittest.skipUnless(os.name == 'nt', 'Native Windows handles')
    def test_owned_cleanup_rejects_an_unrelated_executable(self):
        process = self.owned_child('import time; time.sleep(30)')
        with tempfile.TemporaryDirectory() as unrelated:
            with self.assertRaisesRegex(ValueError, 'outside the owned installation'):
                WindowsOwnedProcess(process.pid, unrelated)
        self.assertIsNone(process.poll())

    def test_returns_when_parent_exits_even_if_child_inherits_output(self):
        source = "import subprocess,sys; p=subprocess.Popen([sys.executable,'-c','import time; time.sleep(30)']); print(p.pid,flush=True)"
        child = None
        started = time.monotonic()
        try:
            result = run_bounded([sys.executable, '-c', source], timeout=5)
            child = int(result.stdout.strip())
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertLess(time.monotonic() - started, 10)
        finally:
            if child:
                if os.name == 'nt':
                    subprocess.run([str(Path(os.environ['SystemRoot']) / 'System32/taskkill.exe'),
                                    '/PID', str(child), '/T', '/F'],
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=10)
                else:
                    try:
                        os.kill(child, signal.SIGKILL)
                    except ProcessLookupError:
                        pass

    def test_timeout_preserves_diagnostics_and_returns_failure(self):
        result = run_bounded([sys.executable, '-c',
                              "import time,sys; print('started',flush=True); print('diagnostic',file=sys.stderr,flush=True); time.sleep(30)"],
                             timeout=2)
        self.assertEqual(result.returncode, 124)
        self.assertIn('started', result.stdout)
        self.assertIn('diagnostic', result.stderr)
        self.assertIn('was terminated', result.stderr)

    def test_utf8_diagnostics_are_decoded_consistently(self):
        result = run_bounded([sys.executable, '-c', "import sys; sys.stdout.buffer.write('Robôt'.encode('utf-8')); sys.stderr.buffer.write(b'\\xff')"])
        self.assertEqual(result.returncode, 0)
        self.assertEqual(result.stdout, 'Robôt')
        self.assertEqual(result.stderr, '\ufffd')


if __name__ == '__main__':
    unittest.main()
