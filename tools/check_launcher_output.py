"""NativeAOT launcher output-failure acceptance with a bounded synthetic child.

Builds the real launcher source around test-only child bytes. This does not
replace the installer lifecycle suite or claim that the fixture is distributable.
"""
import argparse
from contextlib import ExitStack
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess
import sys
import time
import zipfile

REPO = Path(__file__).resolve().parents[1]


def check(a):
    work = a.work.resolve()
    work.mkdir(parents=True)
    rid = ('win-x64' if os.name == 'nt' else
           ('osx-arm64' if platform.machine() == 'arm64' else 'osx-x64')
           if sys.platform == 'darwin' else 'linux-x64')
    properties = []
    if sys.platform == 'darwin':
        properties = ['-p:AppleMinOSVersion=14.0', '-p:UseLdClassicXCodeLinker=false']
    env = {**os.environ, 'DOTNET_CLI_TELEMETRY_OPTOUT': '1', 'MACOSX_DEPLOYMENT_TARGET': '14.0'}
    for project, output, extra in [
        ('launcher-tests/OutputFixture.csproj', 'child', []),
        ('launcher/Launcher.csproj', 'launcher', [f'-p:Payload={work / "application.zip"}']),
    ]:
        if output == 'launcher':
            with zipfile.ZipFile(work / 'application.zip', 'w', zipfile.ZIP_DEFLATED) as archive:
                for file in (work / 'child').iterdir():
                    if file.is_file() and file.suffix not in ('.pdb', '.dbg'):
                        archive.write(file, file.name)
        subprocess.run(['dotnet', 'publish', str(REPO / 'client' / project), '-c', 'Release',
                        '-r', rid, '-o', str(work / output), '--artifacts-path', str(work / 'artifacts'),
                        '--disable-build-servers', *properties, *extra], env=env, check=True)
    app = work / 'launcher' / ('WPILibManager.exe' if os.name == 'nt' else 'WPILibManager')
    results = []
    report = {'schema': 1, 'status': 'failed', 'rid': rid, 'build_mode': 'NativeAOT',
              'scope': 'production launcher with synthetic bounded native child',
              'application_sha256': hashlib.sha256(app.read_bytes()).hexdigest(), 'checks': results}
    try:
        result = subprocess.run([str(app), '--command', 'contracts'], capture_output=True, text=True, timeout=30)
        assert result.returncode == 0, result.stderr
        assert 'Passed normal, failing and disposed' in result.stdout
        results.append({'name': 'native-forwarding-contracts', 'passed': True})
        cases = ['normal', 'child-error', 'closed-stdout', 'closed-stderr', 'closed-both']
        if sys.platform == 'linux':
            cases += ['full-stdout', 'full-stderr']
        for name in cases:
            case = work / name
            case.mkdir()
            started = time.monotonic()
            with ExitStack() as files:
                def output(which):
                    if name in (f'closed-{which}', 'closed-both'):
                        return subprocess.PIPE
                    if name == f'full-{which}':
                        return files.enter_context(open('/dev/full', 'wb'))
                    return files.enter_context((case / f'{which}.log').open('wb'))
                process = subprocess.Popen([str(app), '--command', name], env={**env, 'WPILIB_OUTPUT_PROBE': str(case)},
                                           stdout=output('stdout'), stderr=output('stderr'), stdin=subprocess.DEVNULL)
                if name in ('closed-stdout', 'closed-both'):
                    process.stdout.close()
                if name in ('closed-stderr', 'closed-both'):
                    process.stderr.close()
                try:
                    process.wait(timeout=30)
                finally:
                    if process.poll() is None:
                        process.kill()  # owned direct child only; fixture has its own deadline
                        process.wait(timeout=10)
            assert (case / 'child-completed').is_file(), (name, 'child stalled or failed before completion', process.returncode)
            expected = (17,) if name == 'child-error' else (1,) if name.startswith('full-') else (0, 1) if name.startswith('closed-') else (0,)
            assert process.returncode in expected, (name, process.returncode)
            if name in ('normal', 'child-error'):
                for which in ('stdout', 'stderr'):
                    assert (case / f'{which}.log').stat().st_size == 4 * 1024 * 1024
            if name == 'full-stdout':
                with (case / 'stderr.log').open('rb') as log:
                    log.seek(-512, 2)
                    assert b'finished with exit code 0, but its output could not be delivered' in log.read()
            results.append({'name': name, 'passed': True, 'exit_code': process.returncode, 'seconds': time.monotonic() - started})
        # The actual launcher must return while a detached tool stays alive.
        # Merely redirecting that tool's standard streams to NUL on Windows is
        # insufficient: inherited non-standard copies can keep old pipes open.
        case = work / 'detached-child'
        case.mkdir()
        process = subprocess.Popen([str(app), '--command', 'detached-child'],
                                   env={**env, 'WPILIB_OUTPUT_PROBE': str(case)},
                                   stdout=subprocess.PIPE, stderr=subprocess.PIPE, stdin=subprocess.DEVNULL)
        started = time.monotonic()
        try:
            output, errors = process.communicate(timeout=10)
            assert process.returncode == 0 and b'Detached tool started' in output, errors
            deadline = time.monotonic() + 5
            while not (case / 'grandchild-started').exists() and time.monotonic() < deadline:
                time.sleep(.05)
            assert (case / 'grandchild-started').exists(), 'Detached tool never started'
            assert not (case / 'grandchild-completed').exists(), 'Tool did not outlive the manager'
        finally:
            (case / 'release-grandchild').write_text('release')
            if process.poll() is None:
                process.kill()
                process.wait(timeout=10)
        deadline = time.monotonic() + 5
        while not (case / 'grandchild-completed').exists() and time.monotonic() < deadline:
            time.sleep(.05)
        assert (case / 'grandchild-completed').exists(), 'Detached fixture did not finish'
        results.append({'name': 'detached-tool-does-not-retain-launcher-pipes', 'passed': True,
                        'seconds': time.monotonic() - started})
        report['status'] = 'passed'
    finally:
        a.report.parent.mkdir(parents=True, exist_ok=True)
        a.report.write_text(json.dumps(report, indent=2) + '\n')
    print(json.dumps(report, indent=2), flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--report', type=Path, required=True)
    check(parser.parse_args())
