"""Native CI contracts for the disposable-user Windows acceptance controller."""
import argparse
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import time

if __package__:
    from .windows_offline import run
else:
    from windows_offline import run

PAYLOAD = r'''
import json, os, subprocess, sys, time
from pathlib import Path
from tools.check_sdk_packages import verify_network_isolation
verify_network_isolation()
root = Path(sys.argv[1])
assert Path.home().name.startswith('wpilib'), 'Test process inherited the controller profile'
child = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(300)'],
                         stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                         creationflags=subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP)
(root / 'child.json').write_text(json.dumps({'pid': child.pid, 'home': str(Path.home())}))
print('Test user reached Python and spawned a detached child', flush=True)
if sys.argv[2] == 'timeout': time.sleep(300)
'''


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--report', type=Path, required=True)
    args = parser.parse_args()
    if os.name != 'nt' or os.environ.get('GITHUB_ACTIONS') != 'true':
        parser.error('Requires a disposable Windows GitHub runner')
    args.work = args.work.resolve(); args.work.mkdir(parents=True, exist_ok=False)
    args.report = args.report.resolve(); args.report.parent.mkdir(parents=True, exist_ok=True)
    repo = Path(__file__).resolve().parents[1]
    result = {'status': 'running', 'checks': []}
    try:
        try:
            run([sys.executable, '-c', 'pass'], cwd=repo, read_paths=[repo],
                write_paths=[os.environ['RUNNER_TEMP']], report=args.report.parent / 'invalid.json', timeout=30)
        except ValueError as error:
            assert 'dedicated writable subdirectories' in str(error)
        else:
            raise AssertionError('Controller accepted broad access to the runner temporary directory')
        result['checks'].append({'name': 'runner-directory-grant-rejected', 'passed': True})
        try:
            run([sys.executable, '-c', 'pass'], cwd=repo, read_paths=[repo],
                write_paths=[args.work], report=args.work / 'controller.json', timeout=30)
        except ValueError as error:
            assert 'outside acceptance-user writable directories' in str(error)
        else:
            raise AssertionError('Controller accepted a report writable by the test user')
        result['checks'].append({'name': 'writable-controller-report-rejected', 'passed': True})
        for mode in ('normal', 'timeout'):
            work = args.work / mode; work.mkdir()
            controller_report = args.report.parent / (mode + '-controller.json')
            try:
                run([sys.executable, '-u', '-c', PAYLOAD, work, mode], cwd=repo,
                    read_paths=[repo], write_paths=[work], report=controller_report,
                    timeout=60 if mode == 'normal' else 30)
            except subprocess.CalledProcessError:
                if mode != 'timeout': raise
            else:
                if mode == 'timeout': raise AssertionError('Expired operation unexpectedly passed')
            proof = json.loads(controller_report.read_text(encoding='utf-8-sig'))
            assert proof['status'] == ('passed' if mode == 'normal' else 'failed'), proof
            if mode == 'timeout': assert 'deadline' in proof['error'], proof
            assert proof['runner_connected_during_isolation'], proof
            child = json.loads((work / 'child.json').read_text())
            # The payload's descendant intentionally outlives its Python parent.
            # The controller must close the whole job on success and on timeout.
            deadline = time.monotonic() + 15
            while True:
                observed = subprocess.run(['powershell.exe', '-NoProfile', '-Command',
                    f'if (Get-Process -Id {child["pid"]} -ErrorAction SilentlyContinue) {{ exit 1 }}'],
                    timeout=15, capture_output=True)
                if observed.returncode == 0: break
                if time.monotonic() > deadline: raise AssertionError('Detached acceptance child survived job cleanup')
                time.sleep(.1)
            with socket.create_connection(('1.1.1.1', 443), timeout=5): pass
            result['checks'].append({'name': mode, 'passed': True, 'detached_child_stopped': True})
        result['status'] = 'passed'
    except Exception as error:
        result.update(status='failed', error=str(error)); raise
    finally:
        args.report.write_text(json.dumps(result, indent=2) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()
