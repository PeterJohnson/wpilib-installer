"""Native runner must not wait indefinitely for inherited output pipe handles."""
import os
from pathlib import Path
import signal
import subprocess
import sys
import time
import unittest

from tools.native_process import run_bounded


class NativeProcessTests(unittest.TestCase):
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
