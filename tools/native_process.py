"""Bounded native acceptance processes with file-backed diagnostic capture."""
import os
from pathlib import Path
import signal
import subprocess
import tempfile


def run_bounded(command, *, env=None, cwd=None, timeout=300):
    """Bound process completion and terminate its tree on timeout.

File-backed capture avoids subprocess.run's post-timeout pipe drain hanging when
a launcher or Gradle child still holds an inherited pipe open. The test fails on
timeout; output is retained and Windows firewall cleanup can run immediately.
"""
    command = list(map(str, command))
    with tempfile.TemporaryFile() as stdout, tempfile.TemporaryFile() as stderr:
        process = subprocess.Popen(command, env=env, cwd=cwd, stdout=stdout, stderr=stderr,
                                   start_new_session=os.name != 'nt')
        timed_out = False
        try:
            process.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            timed_out = True
            if os.name == 'nt':
                taskkill = Path(os.environ['SystemRoot']) / 'System32/taskkill.exe'
                subprocess.run([str(taskkill), '/PID', str(process.pid), '/T', '/F'],
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True, timeout=30)
            else:
                os.killpg(process.pid, signal.SIGKILL)
            process.wait(timeout=30)
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=30)
        stdout.seek(0)
        stderr.seek(0)
        output, errors = stdout.read().decode('utf-8', errors='replace'), stderr.read().decode('utf-8', errors='replace')
        if timed_out:
            errors += f'\nNative acceptance process tree exceeded {timeout} seconds and was terminated.\n'
        return subprocess.CompletedProcess(command, 124 if timed_out else process.returncode, output, errors)

