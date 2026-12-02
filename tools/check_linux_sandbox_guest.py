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


def check(app, root, shared, backend, env):
    assert Path('/etc/hostname').read_text().strip() == 'wpilib-desktop'
    assert sorted(p.name for p in Path('/sys/class/net').iterdir()) == ['lo']
    restriction = Path('/proc/sys/kernel/apparmor_restrict_unprivileged_userns')
    before = restriction.read_text()
    assert before.strip() == '1', 'The pristine guest must restrict user namespaces'
    args = [str(app), '--root', str(root)]

    def run(command, *extra, elevated=False):
        invocation = [*args, '--command', command, *extra]
        if elevated:
            invocation = ['/usr/bin/sudo', '-S', '-p', '', '--', *invocation]
        result = subprocess.run(invocation, input='wpilib-test-only\n' if elevated else None,
                                env=env, capture_output=True, text=True, timeout=120)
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
    renderers = []
    try:
        deadline = time.monotonic() + 45
        while time.monotonic() < deadline:
            for entry in Path('/proc').iterdir():
                if not entry.name.isdigit():
                    continue
                try:
                    if Path(os.readlink(entry / 'exe')) != executable:
                        continue
                    command = (entry / 'cmdline').read_bytes().replace(b'\0', b' ').split()
                    if b'--type=renderer' not in command:
                        continue
                    status = dict(line.split(':', 1) for line in (entry / 'status').read_text().splitlines() if ':' in line)
                    assert (b'--no-sandbox' not in command and status['Seccomp'].strip() == '2'
                            and status['NoNewPrivs'].strip() == '1' and len(status['NSpid'].split()) >= 2), command
                    renderers.append({'pid': int(entry.name), 'seccomp': 2, 'no_new_privileges': True,
                                      'namespace_pids': status['NSpid'].split()})
                except (FileNotFoundError, PermissionError, ProcessLookupError):
                    continue
            if renderers:
                break
            time.sleep(0.2)
        assert renderers, 'No sandboxed AdvantageScope renderer started'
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
            'global_restriction_unchanged': True, 'renderers': renderers,
            'authorization': 'disposable VM sudo; interactive polkit prompt not automated'}
