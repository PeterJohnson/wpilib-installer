"""AppArmor activation acceptance, only inside the disposable Desktop VM.

The VM's public throwaway sudo credential authorizes the privileged CLI helper.
Interactive polkit authentication remains a separate manual acceptance check.
"""
import json
import os
from pathlib import Path
import signal
import subprocess
import time

if __package__:
    from .linux_sandbox_probe import linux_sandboxed_children, process_tree
    from .check_tool_windows import linux as application_windows
else:
    from linux_sandbox_probe import linux_sandboxed_children, process_tree
    from check_tool_windows import linux as application_windows


def check(app, root, shared, backend, env):
    assert Path('/etc/hostname').read_text().strip() == 'wpilib-desktop'
    assert sorted(p.name for p in Path('/sys/class/net').iterdir()) == ['lo']
    restriction = Path('/proc/sys/kernel/apparmor_restrict_unprivileged_userns')
    before = restriction.read_text()
    assert before.strip() == '1', 'The pristine guest must restrict user namespaces'
    args = [str(app), '--root', str(root)]
    application_env = dict(env, XDG_SESSION_TYPE='x11', ELECTRON_OZONE_PLATFORM_HINT='x11')
    application_env.pop('WAYLAND_DISPLAY', None)

    def run(command, *extra, elevated=False):
        invocation = [*args, '--command', command, *extra]
        if elevated:
            invocation = ['/usr/bin/sudo', '-S', '-p', '', '--', *invocation]
        result = subprocess.run(invocation, input='wpilib-test-only\n' if elevated else None,
                                env=application_env if command == 'launch-advantagescope' else env,
                                capture_output=True, text=True, timeout=120)
        (shared / (backend + '-sandbox-' + command + ('.admin' if elevated else '') + '.log')).write_text(
            result.stdout + '\n' + result.stderr)
        return result

    plan_result = run('linux-sandbox-setup')
    assert plan_result.returncode == 0, plan_result.stderr
    plan = json.loads(plan_result.stdout)
    policy = Path(plan['suggested_path'])
    assert not policy.exists(), 'Fresh guest unexpectedly has a policy for this root'
    approve = ['--expected-plan', plan['plan_id'], '--confirm-linux-sandbox-setup']
    denied = run('apply-linux-sandbox-policy', *approve)
    assert denied.returncode != 0 and not policy.exists(), denied.stdout
    applied = run('apply-linux-sandbox-policy', *approve, elevated=True)
    assert applied.returncode == 0, applied.stdout + applied.stderr
    value = json.loads(applied.stdout)
    assert value['applied'] and value['verified_loaded'] and value['plan_id'] == plan['plan_id'], value
    assert policy.read_text() == plan['policy'] and policy.stat().st_uid == 0
    assert policy.stat().st_mode & 0o022 == 0
    assert restriction.read_text() == before, 'Global user-namespace restriction changed'
    fresh = json.loads(run('linux-sandbox-setup').stdout)
    repeated = run('apply-linux-sandbox-policy', '--expected-plan', fresh['plan_id'],
                   '--confirm-linux-sandbox-setup', elevated=True)
    assert repeated.returncode == 0 and json.loads(repeated.stdout)['verified_loaded']
    launched = run('launch-advantagescope')
    assert launched.returncode == 0, launched.stderr
    pid = json.loads(launched.stdout)['process_id']
    executable = root / 'tools/advantagescope/advantagescope-wpilib'
    profile = next(a['profile'] for a in plan['applications'] if a['component'] == 'org.wpilib.advantagescope')
    sandboxed = []
    try:
        deadline = time.monotonic() + 45
        while time.monotonic() < deadline:
            try:
                sandboxed = linux_sandboxed_children(pid, include_forked=True)
            except ValueError as error:
                if not str(error).startswith('No sandboxed application renderer'):
                    raise
            if sandboxed:
                break
            time.sleep(0.2)
        observer = 'same user'
        if not sandboxed:
            # The renderer may be nondumpable across its user namespace. Read
            # only the owned tree with the disposable VM's administrator; the
            # application itself stays unprivileged and its sandbox is unchanged.
            (shared / (backend + '-sandbox-processes.json')).write_text(
                json.dumps(process_tree(pid), indent=2))
            observed = subprocess.run(
                ['/usr/bin/sudo', '-S', '-p', '', '--', '/usr/bin/python3',
                 str(shared / 'linux_sandbox_probe.py'), '--parent', str(pid), '--include-forked'],
                input='wpilib-test-only\n', env=env, capture_output=True, text=True, timeout=30)
            (shared / (backend + '-sandbox-privileged-observer.log')).write_text(observed.stdout + observed.stderr)
            assert observed.returncode == 0, 'Renderer observation failed: ' + observed.stdout + observed.stderr
            sandboxed = json.loads(observed.stdout)['sandboxed_processes']
            observer = 'disposable VM administrator reading the unprivileged process tree'
        assert sandboxed, 'No sandboxed AdvantageScope child started'
        # The manager's native Wayland GUI is checked separately. Observe this
        # dashboard through XWayland without modifying its sandbox flags. A
        # renderer starting does not imply its application window is ready yet.
        windows, visible_since = [], None
        deadline = time.monotonic() + 45
        while time.monotonic() < deadline:
            windows = [window for window in application_windows(pid)
                       if window['width'] >= 400 and window['height'] >= 300]
            if windows:
                visible_since = visible_since or time.monotonic()
                if time.monotonic() - visible_since >= 3:
                    break
            else:
                visible_since = None
            time.sleep(0.2)
        assert windows, 'AdvantageScope did not own a visible application window'
        assert visible_since is not None and time.monotonic() - visible_since >= 3, 'AdvantageScope window was not stable'
        assert (Path('/proc') / str(pid) / 'attr/current').read_text().strip() == profile + ' (unconfined)'
    finally:
        try:
            if Path(os.readlink(f'/proc/{pid}/exe')) == executable:
                os.killpg(pid, signal.SIGTERM)
                deadline = time.monotonic() + 20
                while Path(f'/proc/{pid}/exe').exists() and time.monotonic() < deadline:
                    time.sleep(0.1)
                assert not Path(f'/proc/{pid}/exe').exists(), 'Owned application did not close'
        except FileNotFoundError:
            pass
    return {'name': backend + '-administrator-sandbox-activation', 'passed': True,
            'policy': str(policy), 'verified_loaded': True, 'unprivileged_apply_rejected': True,
            'global_restriction_unchanged': True, 'sandboxed_processes': sandboxed, 'observer': observer,
            'windows': windows, 'application_backend': 'x11-through-xwayland',
            'authorization': 'disposable VM sudo; interactive polkit prompt not automated'}
