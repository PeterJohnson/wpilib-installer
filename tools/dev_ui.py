"""Build and run the managed UI, reusing prepared assets instead of publishing AOT.

Run from the repository root. --startup-only needs no Qt fixture or public manager;
it captures the empty window and exits. Other runs reuse a native fixture build so
the real operation layer can verify bundles and retain a working public manager.
"""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys

if __package__:
    from .bootstrap_avalonia import build_environment, build_properties
else:
    from bootstrap_avalonia import build_environment, build_properties

REPO = Path(__file__).resolve().parents[1]


def arguments(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--work', type=Path, default=REPO / 'build/dev-ui',
                        help='Private build, report and installation directory')
    parser.add_argument('--assets', type=Path, default=REPO / 'build/client/assets')
    parser.add_argument('--manager', type=Path,
                        help='Matching packaged public manager (defaults to build/client/download)')
    parser.add_argument('--bundle', type=Path,
                        help='Signed bundle matching the assets; defaults to the client-fixture baseline')
    parser.add_argument('--root', type=Path, help='Disposable installation root (defaults under --work)')
    parser.add_argument('--package', action='append', default=[])
    parser.add_argument('--asset', action='append', type=Path, default=[])
    parser.add_argument('--download-assets', action=argparse.BooleanOptionalAction, default=None)
    parser.add_argument('--profile')
    parser.add_argument('--report', type=Path,
                        help='Capture UI reports/screenshots and exit; reviews cancel without applying')
    parser.add_argument('--maintenance-action', choices=('modify', 'uninstall'),
                        help='Exercise the public OS maintenance entry (requires --root)')
    parser.add_argument('--ui-command', default='verify',
                        help='Comma-separated UI actions for --report, e.g. verify,install')
    parser.add_argument('--cancel-on', help='Exercise Cancel at the first matching operation message (requires --report)')
    parser.add_argument('--startup-only', action='store_true',
                        help='Capture startup without assets or operations; always exits automatically')
    parser.add_argument('--build-only', action='store_true')
    parser.add_argument('--no-restore', action='store_true',
                        help='Skip NuGet restore after the first successful build with these settings')
    parser.add_argument('--language', help='Embedded UI language; qps-ploc expands text for automated layout checks')
    parser.add_argument('--contrast', choices=('light', 'dark'),
                        help='Exercise high-contrast rendering (requires --report or --startup-only)')
    return parser.parse_args(argv)


def require_file(path):
    path = path.resolve()
    if not path.is_file():
        raise ValueError(f'Missing {path}. Prepare a matching fixture build as described in CONTRIBUTING.md.')
    return path


def launch_arguments(args):
    work = args.work.resolve()
    root = (args.root or work / 'installation').resolve()
    command = ['--root', str(root)]
    if args.maintenance_action:
        if args.root is None or args.startup_only:
            raise ValueError('--maintenance-action requires an existing --root and fixture assets')
        command += ['--maintenance-action', args.maintenance_action]
    if args.contrast:
        if args.report is None and not args.startup_only:
            raise ValueError('--contrast requires --report or --startup-only')
        command += ['--ui-test-contrast', args.contrast]
    if args.language:
        command += ['--ui-language', args.language]
    if args.cancel_on:
        if args.report is None:
            raise ValueError('--cancel-on requires --report')
        command += ['--ui-test-cancel-on', args.cancel_on]
    env = {**os.environ, 'DOTNET_CLI_TELEMETRY_OPTOUT': '1',
           'AVALONIA_TELEMETRY_OPTOUT': '1'}
    # Never inherit another installer's identity from a parent process.
    env.pop('WPILIB_MANAGER_APPLICATION', None)
    if not args.startup_only:
        assets = args.assets.resolve()
        for name in ('bootstrap.json', 'engine.zip'):
            require_file(assets / name)
        if sys.platform == 'linux':
            require_file(assets / 'runtime.zip')
        manager = args.manager
        if manager is None:
            name = ('WPILibManager.exe' if os.name == 'nt' else
                    'WPILib Manager.app/Contents/MacOS/wpilib-manager' if sys.platform == 'darwin'
                    else 'wpilib-manager')
            manager = REPO / 'build/client/download' / name
        env['WPILIB_MANAGER_APPLICATION'] = str(require_file(manager))
        if not args.maintenance_action:
            bundle = args.bundle
            if bundle is None:
                candidates = list((REPO / 'build/client-fixture/baseline').glob('*.zip'))
                if len(candidates) != 1:
                    raise ValueError('Pass --bundle with the signed bundle matching --assets and --manager.')
                bundle = candidates[0]
            command += ['--bundle', str(require_file(bundle))]
        for package in args.package:
            command += ['--package', package]
        for asset in args.asset:
            command += ['--asset', str(require_file(asset))]
        if args.download_assets is not None:
            command += ['--download-assets' if args.download_assets else '--no-download-assets']
        if args.profile:
            command += ['--profile', args.profile]
    report = args.report or (work / 'startup.json' if args.startup_only else None)
    if report is not None:
        report = report.resolve()
        command += ['--ui-test-report', str(report)]
        if not args.startup_only and not args.maintenance_action:
            # No --accept-licenses: automated reviews must cancel before mutation.
            command += ['--ui-test-command', args.ui_command]
    return command, env, report


def check_report(report, cancel_on=None, contrast=None):
    """The GUI reports operation failures in JSON even when its process exits 0."""
    sandbox = report.with_suffix('.sandbox-review-ui.json')
    if sandbox.exists():
        review = json.loads(sandbox.read_text())
        if not review['footer_visible'] or review['authorization_requested']:
            raise ValueError('Sandbox review clipped its actions or requested authorization in report mode')
        if not review['keyboard_accessibility']:
            raise ValueError('Sandbox review keyboard traversal was not checked')
        for suffix in ('.sandbox-review.png', '.sandbox-review-compact.png'):
            require_file(report.with_suffix(suffix))
    for phase in ('startup', 'final', 'compact', 'compact-details'):
        path = report if phase == 'final' else report.with_suffix(f'.{phase}.json')
        value = json.loads(path.read_text())
        if contrast and value.get('ui_contrast') != 'high-contrast-' + contrast:
            raise ValueError(f'Requested high-contrast palette was not rendered: {path}')
        if value['error'] or not value['native_window']:
            raise ValueError(f'UI check failed: {path}: {value["error"] or "no native window"}')
        if not value['status_visible'] or not value['actions_visible']:
            raise ValueError(f'UI controls are clipped: {path}')
        if (phase == 'compact' and value.get('package_labels')
                and not value.get('profile_visible') and not value.get('wizard_heading_visible')
                and not value.get('workload_controls_visible')):
            raise ValueError(f'Use-case selection is hidden below source settings: {path}')
        if value.get('accessible_status') != value.get('status_text'):
            raise ValueError(f'Accessible status does not expose its current text: {path}')
        if phase == 'compact-details' and not value.get('keyboard_accessibility'):
            raise ValueError(f'Keyboard traversal was not checked: {path}')
        require_file(Path(value['screenshot']))
        if phase == 'final' and cancel_on and not value.get('cancellation_test_triggered'):
            raise ValueError('Cancellation checkpoint was not reached: ' + cancel_on)


def main(argv=None):
    args = arguments(argv)
    try:
        command, env, report = launch_arguments(args)
        work = args.work.resolve()
        output = work / 'app'
        # Isolate bin AND obj for every project reference from native builds and
        # from other developers. Do not overwrite embedded assets or fixture keys.
        build = [
            'dotnet', 'build', str(REPO / 'client/app/App.csproj'), '-c', 'Debug',
            '--artifacts-path', str(work / 'artifacts'), '-o', str(output),
            '-p:PublishAot=false',
            f'-p:ManagerAssets={"" if args.startup_only else args.assets.resolve()}',
        ]
        _, avalonia = build_properties(work / 'artifacts', 'Debug', no_restore=args.no_restore)
        build += avalonia
        if args.no_restore:
            build.append('--no-restore')
        subprocess.run(build, cwd=REPO / 'client', env=build_environment(work, env), check=True)
        if args.build_only:
            return 0
        if report:
            report.parent.mkdir(parents=True, exist_ok=True)
            # Stale evidence must not turn a failed launch into a passing check.
            report.with_suffix('.sandbox-review-ui.json').unlink(missing_ok=True)
            for phase in ('startup', 'final', 'compact', 'compact-details'):
                path = report if phase == 'final' else report.with_suffix(f'.{phase}.json')
                path.unlink(missing_ok=True)
        subprocess.run(['dotnet', str(output / 'wpilib-client.dll'), *command],
                       cwd=REPO, env=env, check=True, timeout=120 if report else None)
        if report:
            check_report(report, args.cancel_on, args.contrast)
            print(f'UI reports and screenshots: {report.parent}', flush=True)
        return 0
    except (ValueError, OSError, subprocess.SubprocessError) as error:
        print(error, file=sys.stderr)
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
