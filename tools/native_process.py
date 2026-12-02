"""Bounded native acceptance processes with file-backed diagnostic capture."""
import os
from pathlib import Path
import signal
import subprocess
import tempfile


class WindowsOwnedProcess:
    """Retain the identity of a just-launched acceptance application."""

    def __init__(self, pid, installation):
        if os.name != 'nt':
            raise ValueError('Windows process handles require Windows')
        import ctypes as C
        from ctypes import wintypes as W
        self.kernel = C.WinDLL('kernel32', use_last_error=True)
        self.kernel.OpenProcess.argtypes = [W.DWORD, W.BOOL, W.DWORD]
        self.kernel.OpenProcess.restype = W.HANDLE
        self.kernel.QueryFullProcessImageNameW.argtypes = [W.HANDLE, W.DWORD, W.LPWSTR, C.POINTER(W.DWORD)]
        self.kernel.QueryFullProcessImageNameW.restype = W.BOOL
        self.kernel.WaitForSingleObject.argtypes = [W.HANDLE, W.DWORD]
        self.kernel.WaitForSingleObject.restype = W.DWORD
        self.kernel.CloseHandle.argtypes = [W.HANDLE]
        self.kernel.CloseHandle.restype = W.BOOL
        self.pid = pid
        self.handle = self.kernel.OpenProcess(0x100000 | 0x1000, False, pid)
        if not self.handle:
            raise C.WinError(C.get_last_error())
        try:
            image, size = C.create_unicode_buffer(32768), W.DWORD(32768)
            if not self.kernel.QueryFullProcessImageNameW(self.handle, 0, image, C.byref(size)):
                raise C.WinError(C.get_last_error())
            if not Path(image.value).resolve().is_relative_to(Path(installation).resolve()):
                raise ValueError('Launched process is outside the owned installation')
        except BaseException:
            self.close()
            raise

    def exited(self, milliseconds=0):
        import ctypes as C
        result = self.kernel.WaitForSingleObject(self.handle, milliseconds)
        if result not in (0, 258):
            raise C.WinError(C.get_last_error())
        return result == 0

    def stop_tree(self):
        if self.exited():
            return
        # Keeping this handle open prevents reuse of the root PID, including
        # when the app exits between the wait and taskkill. See Microsoft's
        # https://devblogs.microsoft.com/oldnewthing/20110107-00/?p=11803
        result = subprocess.run(
            [str(Path(os.environ['SystemRoot']) / 'System32/taskkill.exe'),
             '/PID', str(self.pid), '/T', '/F'],
            capture_output=True, text=True, timeout=30)
        if not self.exited(30000):
            raise RuntimeError('Owned application did not exit: ' + result.stdout + result.stderr)
        # taskkill may report failure after a concurrent normal exit. Only the
        # retained process object's signaled state establishes successful cleanup.

    def close(self):
        if self.handle:
            self.kernel.CloseHandle(self.handle)
            self.handle = None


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

