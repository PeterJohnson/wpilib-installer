"""Observe the installed editor's CLI identity and a stable native editor window.

Uses the upstream Electron CLI entry point and ordinary editor arguments. No host
Node/Python/.NET is available on the app PATH, and no SDK discovery is simulated.
The caller must provide OS network isolation before invoking this check.
"""
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import time

if __package__:
    from .check_tool_windows import linux, linux_screenshot, macos, windows
    from .native_process import run_bounded
else:
    from check_tool_windows import linux, linux_screenshot, macos, windows
    from native_process import run_bounded


def linux_renderer_sandbox(parent, proc=Path('/proc')):
    records = {}
    for path in proc.iterdir():
        if not path.name.isdigit():
            continue
        try:
            status = dict(line.split(':', 1) for line in (path / 'status').read_text().splitlines())
            records[int(path.name)] = (int(status['PPid']), status, (path / 'cmdline').read_bytes())
        except (OSError, ValueError, KeyError):
            continue  # Short-lived helpers may exit while /proc is being read.
    descendants = {parent}
    while True:
        found = {pid for pid, (ppid, _, _) in records.items() if ppid in descendants}
        if found <= descendants:
            break
        descendants.update(found)
    renderers = []
    for pid in sorted(descendants - {parent}):
        _, status, arguments = records[pid]
        # Chromium rewrites /proc/cmdline as one space-separated process title
        # after forking from the zygote; it is no longer always NUL-delimited argv.
        tokens = arguments.replace(b'\0', b' ').split()
        if b'--type=renderer' not in tokens:
            continue
        evidence = {'pid': pid, 'no_new_privileges': status.get('NoNewPrivs', '').strip(),
                    'seccomp': status.get('Seccomp', '').strip(), 'namespace_pids': status.get('NSpid', '').split()}
        if (b'--no-sandbox' in tokens or evidence['no_new_privileges'] != '1'
                or evidence['seccomp'] != '2' or len(evidence['namespace_pids']) < 2):
            raise ValueError(f'Editor renderer is not isolated by namespaces and seccomp: {evidence}')
        renderers.append(evidence)
    if not renderers:
        raise ValueError('No sandboxed editor renderer was observed')
    return renderers


def check(root, recipe, work, release, commit, user_data):
    root, work = Path(root).resolve(), Path(work).resolve()
    work.mkdir(parents=True, exist_ok=True)
    executable = root / recipe['executable']
    cli = root / Path(recipe['product_manifest']).parent / 'out/cli.js'
    user_data, extensions = Path(user_data), work / 'user extensions'
    (user_data / 'User').mkdir(parents=True, exist_ok=True)
    extensions.mkdir(exist_ok=True)
    # Keep managed-file integrity separate from user settings. These are test
    # profile preferences, not modifications to the editor or a production policy.
    settings = user_data / 'User/settings.json'
    if not settings.exists():
        settings.write_text(json.dumps({
            'update.mode': 'none', 'extensions.autoUpdate': False,
            'extensions.autoCheckUpdates': False, 'telemetry.telemetryLevel': 'off',
            'workbench.startupEditor': 'none', 'workbench.enableExperiments': False}))
    document = work / 'WPILib editor acceptance.txt'
    document.write_text('WPILib managed editor offline startup acceptance.\n')
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(('PYTHON', 'VIRTUAL_ENV', 'VSCODE', 'ELECTRON', 'CHROME_', 'LD_', 'DYLD_'))}
    helpers = work / 'os-helpers'
    helpers.mkdir(exist_ok=True)
    if sys.platform == 'linux':
        # Ubuntu 26.04's stock GTK image loader uses bubblewrap by name. Permit
        # that one OS helper without exposing system language runtimes on PATH.
        bubblewrap = Path('/usr/bin/bwrap')
        if bubblewrap.is_file() and not (helpers / 'bwrap').exists():
            (helpers / 'bwrap').symlink_to(bubblewrap)
    env.update(PATH=str(helpers))
    env.pop('QT_QPA_PLATFORM', None)
    if sys.platform == 'linux':
        env.pop('WAYLAND_DISPLAY', None)
    arguments = ['--user-data-dir', str(user_data), '--extensions-dir', str(extensions)]
    identity = run_bounded([executable, cli, *arguments, '--version'],
                           env=env | {'ELECTRON_RUN_AS_NODE': '1'}, cwd=work, timeout=60)
    (work / 'version.log').write_text(identity.stdout + '\n' + identity.stderr, encoding='utf-8')
    lines = identity.stdout.splitlines()
    if identity.returncode or len(lines) < 3 or lines[:2] != [release, commit]:
        raise ValueError(f'Installed editor CLI identity mismatch: {identity.stdout} {identity.stderr}')
    probe = windows if os.name == 'nt' else macos if sys.platform == 'darwin' else linux
    command = [str(executable), *arguments, '--new-window', '--skip-welcome', '--skip-release-notes', str(document)]
    start, visible_since, evidence = time.monotonic(), None, None
    with (work / 'stdout.log').open('wb') as out, (work / 'stderr.log').open('wb') as err:
        process = subprocess.Popen(command, cwd=work, env=env, stdout=out, stderr=err,
                                   start_new_session=os.name != 'nt')
        try:
            while time.monotonic() - start < 60:
                if process.poll() is not None:
                    raise ValueError(f'Editor exited before its window was stable: {process.returncode}; see {work}')
                observed = probe(process.pid)
                (work / 'observed-windows.json').write_text(json.dumps(observed, indent=2))
                visible = [window for window in observed
                           if (window['width'] or 0) >= 400 and (window['height'] or 0) >= 300
                           and ((not window['title'] and sys.platform == 'darwin')
                                or 'WPILib editor acceptance' in (window['title'] or ''))]
                if visible:
                    if visible_since is None:
                        visible_since = time.monotonic()
                    evidence = visible
                    if time.monotonic() - visible_since >= 3:
                        sandbox = None
                        if sys.platform == 'linux':
                            sandbox = linux_renderer_sandbox(process.pid)
                            linux_screenshot(evidence[0], work / 'window.png')
                        return {'version': lines[0], 'commit': lines[1], 'architecture': lines[2],
                            'windows': evidence, 'startup_ms': round((visible_since - start) * 1000),
                            'stable_seconds': 3, 'arguments': command[1:], 'sandbox_disabled': False,
                            'linux_renderer_sandbox': sandbox}
                else:
                    visible_since = None
                time.sleep(0.1)
            if sys.platform == 'linux' and observed:
                linux_screenshot(observed[0], work / 'unexpected-window.png')
            raise ValueError(f'No stable native editor window within 60 seconds; see {work}')
        finally:
            # Electron has helper processes; a timeout or successful observation
            # must not leave any of this disposable editor instance running.
            if os.name == 'nt':
                if process.poll() is None:
                    subprocess.run([str(Path(os.environ['SystemRoot']) / 'System32/taskkill.exe'),
                                    '/PID', str(process.pid), '/T', '/F'], check=True,
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30)
            else:
                try:
                    os.killpg(process.pid, signal.SIGTERM)
                except ProcessLookupError:
                    pass
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                if os.name != 'nt':
                    os.killpg(process.pid, signal.SIGKILL)
                else:
                    process.kill()
                process.wait(timeout=10)
