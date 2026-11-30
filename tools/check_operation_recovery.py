"""Terminate an owned managed operation at journal boundaries, then recover with
its matching packaged application and exercise retained offline maintenance.

The fault hook lives only in the development contract executable. Qt and package
archives are real; this is process-termination acceptance, not power-loss testing.
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time

from installer_tooling.common import atomic_json, digest


def executable(root):
    return root / ('WPILibManager.exe' if os.name == 'nt' else
                   'WPILib Manager.app/Contents/MacOS/wpilib-manager'
                   if sys.platform == 'darwin' else 'wpilib-manager')


def review(application, root, report):
    """Review without applying; assert the actual native window and its controls."""
    result = subprocess.run([str(application), '--root', str(root),
                             '--ui-test-command', 'recover', '--ui-test-report', str(report)],
                            capture_output=True, text=True, timeout=60)
    report.with_suffix('.log').write_text(result.stdout + '\n' + result.stderr, encoding='utf-8')
    assert result.returncode == 0, result.stderr
    for suffix in ('json', 'compact.json', 'compact-details.json'):
        state = json.loads(report.with_suffix('.' + suffix).read_text())
        assert state['error'] is None and state['native_window'], state
        assert state['actions_visible'] and state['result']['pending'], state
    controls = json.loads(report.with_suffix('.recovery-review-ui.json').read_text())
    assert controls['apply_enabled'] and controls['footer_visible'], controls
    for direction in ('forward', 'backward'):
        assert controls['keyboard_accessibility'][direction]['required_reached'] == 3, controls


def check(a):
    work = a.work.resolve()
    work.mkdir(parents=True)
    app, tests, assets = a.app.resolve(), a.tests.resolve(), a.assets.resolve()
    dotnet = shutil.which('dotnet')
    assert dotnet, 'Development fault injection requires the pinned .NET SDK'
    report = {'schema': 1, 'status': 'failed', 'platform': sys.platform,
              'application_sha256': digest(app), 'core_sha256': digest(tests.parent / 'Core.dll'),
              'scope': 'owned managed process termination; actual Qt; ' +
                       ('managed recovery' if a.managed_recovery else 'packaged recovery and retained maintenance'),
              'checks': []}
    sequence = 0

    def invoke(application, root, arguments, label, expect=True):
        nonlocal sequence
        sequence += 1
        if a.managed_recovery:
            prefix = [dotnet, str(tests), '--recovery-operation', str(assets),
                      str(application), 'none', 'unused']
        else:
            prefix = [str(application)]
        result = subprocess.run([*prefix, '--root', str(root), *arguments],
                                capture_output=True, text=True, timeout=180)
        (work / f'{sequence:02d}-{label}.log').write_text(
            result.stdout + '\n' + result.stderr, encoding='utf-8')
        assert (result.returncode == 0) == expect, (label, result.stdout, result.stderr)
        if not expect:
            return None
        return json.loads(result.stdout.strip().splitlines()[-1])

    def reject_changed_maintenance(root, original_status, label):
        """Check delivered recovery against changes outside the package payload."""
        candidates = [root / '.wpilib-engine.ini', root / 'network.xml',
                      next(p for p in (root / 'installerResources').rglob('*') if p.is_file()),
                      root / '.wpilib-engine.dat']
        for index, path in enumerate(candidates):
            original = path.read_bytes()
            name = f'{label}-maintenance-tamper-{index}'
            try:
                path.write_bytes(original + b'fixture modification')
                status = invoke(app, root, ['--command', 'recovery-status'], name)
                assert status['pending'] and not status['can_recover'], status
                invoke(app, root, ['--command', 'recover', '--expected-plan', original_status['plan_id'],
                                  '--confirm-recovery'], name + '-apply', expect=False)
                assert not (root / '.wpilib-manager.json').exists()
            finally:
                path.write_bytes(original)
            restored = invoke(app, root, ['--command', 'recovery-status'], name + '-restored')
            assert restored['can_finish'] and restored['plan_id'] == original_status['plan_id'], restored
        report['maintenance_tamper_rejections'] = len(candidates)

    def verify_payloads(root):
        state = json.loads((root / '.wpilib-manager.json').read_text())
        for package in state['packages'].values():
            for name, record in package['file_records'].items():
                path = root / name
                if record['type'] == 'symlink':
                    assert path.is_symlink() and os.readlink(path) == record['target'], name
                else:
                    assert not path.is_symlink() and path.stat().st_size == record['size'], name
                    assert digest(path) == record['sha256'], name
        return state

    try:
        for operation, checkpoint in [('install', 'prepared'), ('install', 'started'),
                                      ('install', 'completed'), ('install', 'saved-application'),
                                      ('update', 'completed'), ('remove', 'completed'),
                                      ('uninstall', 'state-saved')]:
            label = operation + '-' + checkpoint
            data = work / label
            data.mkdir()
            root = data / 'installation'
            download = data / 'download'
            local_app = executable(download)
            local_app.parent.mkdir(parents=True)
            shutil.copy2(app, local_app)
            if sys.platform == 'darwin':
                shutil.copy2(app.parent.parent / 'Info.plist', local_app.parent.parent / 'Info.plist')
            bundle = data / 'bundle.zip'
            shutil.copy2(a.baseline if operation != 'update' else a.candidate, bundle)
            before = None
            if operation != 'install':
                invoke(local_app, root, ['--command', 'install', '--bundle', str(a.baseline.resolve()),
                                       '--profile', 'cpp', '--accept-licenses'], label + '-baseline')
                before = verify_payloads(root)
            arguments = ['--command', operation, '--accept-licenses']
            if operation in ('install', 'update'):
                arguments += ['--bundle', str(bundle)]
                if operation == 'install':
                    arguments += ['--profile', 'cpp']
            elif operation == 'remove':
                arguments += ['--package', 'org.wpilib.cpp']
            marker = data / 'checkpoint'
            with (work / (label + '-fault.log')).open('wb') as log:
                process = subprocess.Popen([
                    dotnet, str(tests), '--recovery-operation', str(assets), str(local_app),
                    checkpoint, str(marker), '--root', str(root), *arguments,
                ], stdout=log, stderr=subprocess.STDOUT)
                try:
                    deadline = time.monotonic() + 180
                    while not marker.exists():
                        assert process.poll() is None, f'{label}: exited before checkpoint; see fault log'
                        assert time.monotonic() < deadline, f'{label}: checkpoint timeout'
                        time.sleep(.05)
                    assert marker.read_text() == checkpoint
                finally:
                    if process.poll() is None:
                        process.kill()  # This Popen owns the child; no persisted PID is trusted.
                    process.wait(timeout=15)
            local_app.unlink()
            bundle.unlink()
            status = invoke(app, root, ['--command', 'recovery-status'], label + '-status')
            assert status['pending']
            invoke(app, root, ['--command', 'list'], label + '-guard', expect=False)
            if checkpoint == 'started':
                assert not status['can_recover']
                invoke(app, root, ['--command', 'recover', '--expected-plan', status['plan_id'],
                                  '--confirm-recovery'], label + '-blocked', expect=False)
                assert not (root / '.wpilib-manager.json').exists()
            else:
                assert status['can_recover']
                if operation == 'install' and checkpoint == 'completed':
                    reject_changed_maintenance(root, status, label)
                    if not a.managed_recovery:
                        review(app, root, work / 'recovery-review.json')
                invoke(app, root, ['--command', 'recover', '--expected-plan', status['plan_id']],
                       label + '-no-consent', expect=False)
                invoke(app, root, ['--command', 'recover', '--expected-plan', 'stale',
                                  '--confirm-recovery'], label + '-stale', expect=False)
                result = invoke(app, root, ['--command', 'recover', '--expected-plan', status['plan_id'],
                                           '--confirm-recovery'], label + '-recover')
                assert result['recovered']
                assert not invoke(app, root, ['--command', 'recovery-status'], label + '-clear')['pending']
                if checkpoint == 'prepared':
                    assert not root.exists(), 'Preparation recovery created an installation'
                else:
                    state = verify_payloads(root)
                    if before:
                        assert state['offline_registry'] == before['offline_registry']
                    if operation == 'uninstall':
                        assert not state['packages']
                    retained = executable(root)
                    assert retained.is_file()
                    invoke(retained, root, ['--command', 'list'], label + '-retained-list')
                    invoke(retained, root, ['--command', 'uninstall', '--accept-licenses'],
                           label + '-retained-uninstall')
                    assert not verify_payloads(root)['packages']
            report['checks'].append({'name': label, 'passed': True,
                                     'recovery_action': status['action']})
            shutil.rmtree(data)  # Only this successful scenario's disposable files.
        report['status'] = 'passed'
    finally:
        atomic_json(a.report, report)
    print(json.dumps(report, indent=2))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('tests', 'assets', 'app', 'baseline', 'candidate', 'work', 'report'):
        parser.add_argument('--' + name, type=Path, required=True)
    parser.add_argument('--managed-recovery', action='store_true',
                        help='Local development only; does not establish packaged recovery acceptance')
    check(parser.parse_args())
