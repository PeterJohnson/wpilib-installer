"""Require native ARM orchestration and audit the experiment's Mach-O targets.

Successful lifecycle execution of a thin x86_64 manager on this host establishes
Rosetta execution. The universal Qt worker may run natively and is reported
separately; this does not establish native Intel or full SDK acceptance.
"""

import argparse
import json
from pathlib import Path
import platform
import subprocess
import sys

if __package__:
    from .macos_signing import macho
else:
    from macos_signing import macho


def check(target, work, probe, report):
    if sys.platform != 'darwin' or platform.machine() != 'arm64':
        raise ValueError('Experiment requires native ARM macOS Python')
    translated = subprocess.run(
        ['sysctl', '-in', 'sysctl.proc_translated'], capture_output=True, text=True,
    )
    if translated.returncode not in (0, 1) or translated.stdout.strip() not in ('', '0'):
        raise ValueError('Python orchestration must not run under Rosetta')
    architecture = {'macos-arm64': 'arm64', 'macos-x64': 'x86_64'}[target]
    work = Path(work)
    launcher = work / 'download/WPILib Manager.app/Contents/MacOS/wpilib-manager'
    private = work / 'aot/private'
    engine = work / 'assets/engine.app'
    records = []
    groups = (
        ('manager', [launcher]), ('crypto-probe', [Path(probe)]),
        ('private', [p for p in private.rglob('*') if macho(p)]),
        ('qt-worker', [p for p in engine.rglob('*') if macho(p)]),
    )
    for role, binaries in groups:
        if not binaries:
            raise ValueError('No Mach-O binaries found for ' + role)
        for binary in sorted(binaries):
            architectures = subprocess.check_output(['lipo', '-archs', str(binary)], text=True).split()
            # NuGet libraries and Qt can be universal, but the two application
            # entrypoints must be thin so a passing x64 run proves translation.
            if architecture not in architectures or (
                (role in ('manager', 'crypto-probe') or binary.name == 'wpilib-client')
                and architectures != [architecture]
            ):
                raise ValueError(f'Unexpected architectures for {binary}: {architectures}')
            records.append({'role': role, 'file': binary.name, 'architectures': architectures})
    Path(report).write_text(json.dumps({
        'schema': 1, 'target': target, 'host_machine': platform.machine(),
        'manager_execution': 'Rosetta' if architecture == 'x86_64' else 'native ARM',
        'scope': 'Architecture audit; lifecycle results reported separately. Qt may execute natively.',
        'binaries': records,
    }, indent=2) + '\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--target', choices=['macos-arm64', 'macos-x64'], required=True)
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--probe', type=Path, required=True)
    parser.add_argument('--report', type=Path, required=True)
    args = parser.parse_args()
    check(args.target, args.work, args.probe, args.report)
