"""Run native acceptance as a disposable network-denied Windows user.

The GitHub/Azure control accounts keep their existing policy. No installer code
uses this helper; creating the user and rule is restricted to disposable CI.
"""
import json
import os
from pathlib import Path
import subprocess
import tempfile


def run(command, *, cwd, read_paths, write_paths, report, timeout):
    if os.name != 'nt' or os.environ.get('GITHUB_ACTIONS') != 'true':
        raise ValueError('User-scoped Windows isolation requires a disposable GitHub runner')
    if not isinstance(timeout, int) or not 1 <= timeout <= 5400:
        raise ValueError('Invalid Windows offline acceptance deadline')
    if not command or not Path(command[0]).is_file():
        raise ValueError('Windows offline acceptance needs an explicit executable')
    writable = [Path(p).resolve() for p in write_paths]
    protected = {Path(os.environ['RUNNER_TEMP']).resolve(), Path(cwd).resolve(), Path.home().resolve()}
    if any(path in protected or path == Path(path.anchor) for path in writable):
        raise ValueError('Windows offline acceptance requires dedicated writable subdirectories')
    report = Path(report).resolve()
    if any(report.is_relative_to(path) for path in writable):
        raise ValueError('The controller report must be outside acceptance-user writable directories')
    report.parent.mkdir(parents=True, exist_ok=True)
    request = {'executable': str(Path(command[0]).resolve()), 'arguments': list(map(str, command[1:])),
               'cwd': str(Path(cwd).resolve()), 'read_paths': [str(Path(p).resolve()) for p in read_paths],
               'write_paths': list(map(str, writable)), 'timeout_seconds': timeout}
    with tempfile.TemporaryDirectory(prefix='wpilib-offline-control-', dir=os.environ['RUNNER_TEMP']) as temporary:
        path = Path(temporary) / 'request.json'
        path.write_text(json.dumps(request), encoding='utf-8')
        powershell = Path(os.environ['SystemRoot']) / 'System32/WindowsPowerShell/v1.0/powershell.exe'
        subprocess.run([powershell, '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                        '-File', str(Path(__file__).with_suffix('.ps1')), '-Request', str(path),
                        '-Report', str(report)], check=True, timeout=timeout + 240)
