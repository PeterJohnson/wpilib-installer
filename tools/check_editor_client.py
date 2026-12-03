"""Real editor lifecycle through the delivered C# GUI/CLI and private Qt engine.

Prepared upstream inputs and installed editor bytes stay outside the repository
and uploaded artifacts. Reports contain observations from actual native processes;
this gate does not yet activate language extensions or build an SDK project.
"""
import argparse
from contextlib import nullcontext
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

if __package__:
    from .check_client_offline import app_path, unpack_manifest
    from .check_editor_startup import check as editor_startup
    from .check_sdk_packages import verify_network_isolation
    from .native_process import run_bounded
else:
    from check_client_offline import app_path, unpack_manifest
    from check_editor_startup import check as editor_startup
    from check_sdk_packages import verify_network_isolation
    from native_process import run_bounded

from installer_tooling.common import atomic_json, digest
from installer_tooling.editor_packages import COMPONENT
from installer_tooling.offline_acceptance import host_target
from installer_tooling.package_validation import verify_package
from installer_tooling.payload import inventory as file_inventory
from installer_tooling.qt_engine import inventory
from installer_tooling.windows_ci_firewall import windows_ci_firewall
from installer_tooling.macos_ci_firewall import macos_ci_firewall

REPO = Path(__file__).resolve().parents[1]


def worker(args):
    # VS Code creates a Unix-domain socket directly under user-data-dir. Long
    # CI/install paths exceed the OS limit, so use a short explicit user profile;
    # installation paths still include spaces and are not shortened or relocated.
    with tempfile.TemporaryDirectory(prefix='wpe-') as profile:
        return exercise(args, Path(profile))


def exercise(args, profile):
    if args.isolation == 'none':
        raise ValueError('Real editor acceptance requires OS network isolation')
    verify_network_isolation(macos_sandbox=args.isolation != 'group-scoped-pf')
    if args.isolation == 'docker-network-none':
        Path(os.environ['HOME']).mkdir(parents=True, exist_ok=True)
    fixture, work, report = args.fixture.resolve(), args.work.resolve(), args.report.resolve()
    if work.exists() or work.is_relative_to(REPO) or report.is_relative_to(work):
        raise ValueError('Native editor workspace must be new and private; retain reports separately')
    config = json.loads((fixture / 'client-input.json').read_text())
    if (config.get('kind') != 'real-editor-acceptance-input' or config.get('schema') != 2
            or config['target'] != host_target() or fixture.is_relative_to(REPO)):
        raise ValueError('Invalid private native editor input workspace')
    baseline = config['baseline']
    required = {'client-input.json', 'registry-source.json', 'bundle.zip', config['archive'],
                'baseline.zip', baseline['archive']}
    if {p.name for p in fixture.iterdir()} != required or any(not p.is_file() or p.is_symlink() for p in fixture.iterdir()):
        raise ValueError('Unexpected editor input files; refusing destructive media-removal test')
    if digest(fixture / 'bundle.zip') != config['bundle_sha256']:
        raise ValueError('Editor bundle changed after preparation')
    if digest(fixture / 'baseline.zip') != baseline['bundle_sha256']:
        raise ValueError('Editor baseline bundle changed after preparation')
    work.mkdir(parents=True)
    report.parent.mkdir(parents=True, exist_ok=True)
    report.unlink(missing_ok=True)
    root = work / 'installation with spaces'
    media, download = work / 'USB with spaces', work / 'download'
    media.mkdir()
    if sys.platform == 'darwin':
        shutil.copytree(args.app.resolve().parents[2], download / 'WPILib Manager.app')
    else:
        download.mkdir()
        shutil.copy2(args.app, app_path(download))
    application = app_path(download)
    application_hash = digest(application)
    bundle = media / 'bundle.zip'
    asset = media / 'original browser download'
    shutil.copyfile(fixture / 'bundle.zip', bundle)
    shutil.copyfile(fixture / config['archive'], asset)
    baseline_bundle, baseline_asset = media / 'baseline.zip', media / 'previous browser download'
    shutil.copyfile(fixture / 'baseline.zip', baseline_bundle)
    shutil.copyfile(fixture / baseline['archive'], baseline_asset)
    packages = unpack_manifest(bundle)
    if set(packages) != {COMPONENT}:
        raise ValueError('Editor acceptance requires the real editor component only')
    package = packages[COMPONENT]
    old_packages = unpack_manifest(baseline_bundle)
    if set(old_packages) != {COMPONENT} or old_packages[COMPONENT]['version'] != baseline['release']:
        raise ValueError('Editor baseline does not contain the expected older release')
    env = {key: value for key, value in os.environ.items()
           if not key.startswith(('PYTHON', 'CARGO', 'RUSTUP', 'VIRTUAL_ENV', 'WPILIB_ASSET', 'VSCODE', 'ELECTRON'))}
    env.update(PATH=str(work / 'no-external-runtimes'), QT_QPA_PLATFORM='offscreen')
    if sys.platform == 'linux':
        env.pop('WAYLAND_DISPLAY', None)
    checks = []
    result = {'schema': 1, 'status': 'running', 'target': config['target'], 'version': config['release'],
              'network_isolation': args.isolation, 'application_sha256': application_hash,
              'bundle_sha256': config['bundle_sha256'],
              'upstream_sha256': config['recipe']['external_archive']['sha256'],
              'upgrade_from': baseline['release'], 'baseline_bundle_sha256': baseline['bundle_sha256'],
              'checks': checks}

    def record(name, value):
        checks.append({'name': name, 'passed': True, 'response': value})
        atomic_json(report, result)
        print('PASS ' + name, flush=True)
        return value

    def cli(name, command, *extra, ok=True):
        output = run_bounded([application, '--command', command, '--root', root, *extra],
                             env=env, cwd=work, timeout=900)
        (report.parent / (name + '.log')).write_text(output.stdout + '\n' + output.stderr, encoding='utf-8')
        try:
            value = json.loads(output.stdout)
        except ValueError as error:
            raise ValueError(f'{name}: manager did not return JSON; see acceptance log') from error
        if (output.returncode == 0) != ok or (value.get('status') == 'ok') != ok:
            raise ValueError(f'{name}: unexpected manager result: {value}')
        return record(name, value)

    def gui(name, command, *extra):
        ui = report.parent / (name + '.json')
        output = run_bounded([application, '--root', root, '--ui-test-report', ui,
                              '--ui-test-command', command, *extra], env=env, cwd=work, timeout=900)
        (report.parent / (name + '.log')).write_text(output.stdout + '\n' + output.stderr, encoding='utf-8')
        if output.returncode:
            raise ValueError(f'{name}: manager GUI failed; see acceptance log')
        value = json.loads(ui.read_text())
        if value.get('error') or not value['native_window']:
            raise ValueError(f'{name}: invalid GUI outcome: {value}')
        for suffix in ('.startup.json', '.compact.json', '.compact-details.json'):
            frame = json.loads(ui.with_suffix(suffix).read_text())
            if not frame['status_visible'] or not frame['actions_visible']:
                raise ValueError(f'{name}: operation status or actions are hidden')
        return record(name, value)

    def installed(name):
        if inventory(root) != {COMPONENT: config['release']}:
            raise ValueError('Installed editor inventory differs from the signed package')
        _, evidence = verify_package(root, package, config['target'])
        return record(name, evidence)

    def startup(name, selected=config):
        try:
            data = editor_startup(root, selected['recipe'], work / 'editor user profile', selected['release'], selected['commit'], profile)
        finally:
            output = report.parent / name
            output.mkdir(exist_ok=True)
            diagnostics = work / 'editor user profile'
            for path in diagnostics.iterdir() if diagnostics.exists() else []:
                if path.is_file() and path.suffix in ('.log', '.png', '.json'):
                    shutil.copyfile(path, output / path.name)
        return record(name, data)

    cli('catalog-verification', 'verify', '--bundle', bundle)
    missing = cli('missing-archive-preview', 'plan', '--operation', 'install', '--bundle', bundle, '--profile', 'editor')
    if missing['archive_prerequisites']['ready'] or root.exists():
        raise ValueError('Missing upstream archive was not shown as a prerequisite')
    gui('missing-archive-review', 'verify,install', '--bundle', bundle, '--profile', 'editor',
        '--no-download-assets', '--accept-licenses')
    review = json.loads((report.parent / 'missing-archive-review.review-ui.json').read_text())
    if review['archives_ready'] or review['apply_enabled'] or root.exists():
        raise ValueError('GUI allowed an offline installation without its archive')
    bad = work / 'wrong-download'
    bad.write_text('Wrong browser download')
    cli('wrong-archive-rejected', 'install', '--bundle', bundle, '--profile', 'editor', '--asset', bad, '--accept-licenses', ok=False)
    if root.exists():
        raise ValueError('Rejected archive changed the installation')
    cli('baseline-editor-install', 'install', '--bundle', baseline_bundle, '--profile', 'editor',
        '--asset', baseline_asset, '--accept-licenses')
    if inventory(root) != {COMPONENT: baseline['release']}:
        raise ValueError('Upgrade baseline was not installed')
    _, old_evidence = verify_package(root, old_packages[COMPONENT], config['target'])
    record('baseline-editor-files', old_evidence)
    startup('baseline-editor-startup', baseline)
    settings = profile / 'User/settings.json'
    preferences = json.loads(settings.read_text())
    preferences['editor.fontSize'] = 17
    settings.write_text('// User settings must survive editor upgrades.\n'
                        + json.dumps(preferences, indent=2)[:-2] + ',\n}\n', encoding='utf-8')
    settings_hash = digest(settings)
    preview = cli('verified-local-archive-preview', 'plan', '--operation', 'update', '--bundle', bundle,
                  '--asset', asset)
    if not preview['archive_prerequisites']['ready'] or not preview['storage']['sufficient']:
        raise ValueError('Verified archive did not satisfy the installation prerequisites')
    gui('offline-editor-upgrade', 'verify,update', '--bundle', bundle, '--asset', asset,
        '--expected-plan', preview['plan_id'], '--accept-licenses')
    review = json.loads((report.parent / 'offline-editor-upgrade.review-ui.json').read_text())
    if not review['license_text_loaded'] or not review['apply_enabled'] or not review['archives_ready']:
        raise ValueError('Editor installation bypassed prerequisite/license review')
    installed('installed-editor-files')
    if digest(settings) != settings_hash:
        raise ValueError('Manager upgrade changed user JSONC settings')
    startup('installed-editor-startup')
    obsolete = set(old_packages[COMPONENT]['owned_files']) - set(package['owned_files'])
    if any((root / name).exists() or (root / name).is_symlink() for name in obsolete):
        raise ValueError('Editor upgrade retained obsolete package files')
    if digest(settings) != settings_hash:
        # This is a disposable fixture profile, not real user configuration.
        shutil.copyfile(settings, report.parent / 'upgraded-editor-settings.jsonc')
        raise ValueError('Upgraded editor startup changed user JSONC settings; see fixture settings evidence')
    record('editor-version-upgrade-preserves-profile', {'from': baseline['release'], 'to': config['release'],
           'settings_sha256': settings_hash, 'obsolete_files_removed': len(obsolete)})
    if {'vscode/' + name: value for name, value in file_inventory(root / 'vscode').items()} != package['file_records']:
        raise ValueError('Editor startup created or modified files inside its immutable package')
    # Remove the delivered copy and every exported original input. Mounted empty
    # fixture directories may remain, but no input file is available for replay.
    shutil.rmtree(download)
    shutil.rmtree(media)
    for name in required:
        (fixture / name).unlink()
    application = app_path(root)
    if digest(application) != application_hash:
        raise ValueError('Retained manager differs from the delivered application')
    record('original-downloads-removed', {'installer': not download.exists(), 'media': not media.exists(),
                                        'prepared_inputs': not any(fixture.iterdir())})
    cli('retained-source-verification', 'verify')
    cli('same-version-update-is-idempotent', 'update', '--accept-licenses')
    sentinel = root / 'user-project.txt'
    sentinel.write_text('User project preserved through editor removal and uninstall')
    # A signed macOS .app is an immutable code bundle. Keep user data beside
    # that bundle rather than adding unsigned resources inside its seal.
    notes_parent = root / 'vscode' if sys.platform == 'darwin' else root / Path(config['recipe']['executable']).parent
    nested = notes_parent / 'user-notes.txt'
    nested.write_text('User file beside the editor')
    user_note = profile / 'User/user-note.txt'
    user_note.write_text('Existing editor user data')
    gui('retained-editor-remove', 'verify,remove', '--package', COMPONENT, '--accept-licenses')
    if inventory(root) or any((root / name).exists() or (root / name).is_symlink() for name in package['owned_files']):
        raise ValueError('Removal retained package-owned editor files')
    if not nested.exists() or not sentinel.exists() or not user_note.exists():
        raise ValueError('Editor removal changed user-owned files')
    gui('retained-editor-reinstall', 'verify,install', '--package', COMPONENT, '--accept-licenses')
    installed('reinstalled-editor-files')
    startup('reinstalled-editor-startup')
    if user_note.read_text() != 'Existing editor user data':
        raise ValueError('Editor maintenance changed existing user data')
    cli('retained-editor-uninstall', 'uninstall', '--accept-licenses')
    if inventory(root) or not sentinel.exists() or not nested.exists() or not user_note.exists():
        raise ValueError('Uninstall did not preserve user files or remove the editor inventory')
    if any((root / name).exists() or (root / name).is_symlink() for name in package['owned_files']):
        raise ValueError('Uninstall retained package-owned editor files')
    result.update(status='passed', original_installer_removed=True, original_media_removed=True,
                  prepared_inputs_removed=True, user_files_preserved=True)
    atomic_json(report, result)
    print(f'Passed {len(checks)} real editor client checks ({args.isolation})', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=('check', 'worker'))
    for name in ('app', 'fixture', 'work', 'report'):
        parser.add_argument('--' + name, type=Path, required=True)
    parser.add_argument('--isolation', default='none')
    args = parser.parse_args()
    for name in ('app', 'fixture', 'work', 'report'):
        setattr(args, name, getattr(args, name).resolve())
    args.report.unlink(missing_ok=True)
    if args.action == 'worker':
        try:
            worker(args)
        except Exception as error:
            result = json.loads(args.report.read_text()) if args.report.exists() else {'schema': 1, 'checks': []}
            result.update(status='failed', error=str(error))
            atomic_json(args.report, result)
            raise
        return
    command = [sys.executable, str(Path(__file__).resolve()), 'worker']
    for name in ('app', 'fixture', 'work', 'report'):
        command.extend(['--' + name, str(getattr(args, name))])
    context = nullcontext()
    if sys.platform == 'linux':
        if args.work.parent in (Path('/'), Path(tempfile.gettempdir()).resolve(), REPO):
            raise ValueError('Use a dedicated private parent directory for the Docker workspace')
        args.work.parent.mkdir(parents=True, exist_ok=True)
        # Desktop library closure is supplied by the test image, not the manager.
        # Relax Docker's syscall restriction on nested namespaces while retaining
        # its enforcing AppArmor profile, which authorizes user namespaces on
        # Ubuntu. No sandbox-disabling flag is passed to the application.
        command = ['docker', 'run', '--rm', '--init', '--network', 'none',
            '--security-opt', 'seccomp=unconfined',
            '--user', f'{os.getuid()}:{os.getgid()}', '-v', f'{REPO}:{REPO}',
            '-v', '/etc/passwd:/etc/passwd:ro', '-v', '/etc/group:/etc/group:ro',
            '-v', f'{args.fixture}:{args.fixture}', '-v', f'{args.work.parent}:{args.work.parent}',
            '-w', str(REPO), '-e', 'HOME=/tmp/editor-home', '-e', 'PYTHONPATH=tooling',
            '-e', 'AVALONIA_TELEMETRY_OPTOUT=1', 'wpilib-editor-runtime:26.04',
            'dbus-run-session', '--', 'xvfb-run', '-a', 'python3', str(Path(__file__).resolve()), 'worker',
            *command[3:], '--isolation', 'docker-network-none']
    elif sys.platform == 'darwin':
        # Electron must initialize its own Seatbelt sandbox. An inherited
        # sandbox-exec policy prevents that, so isolate the child's socket group.
        context = macos_ci_firewall()
        command += ['--isolation', 'group-scoped-pf']
    elif os.name == 'nt':
        context = windows_ci_firewall()
        command += ['--isolation', 'test-application-firewall']
    else:
        raise ValueError('No real editor isolation available on this host')
    with context as prefix:
        subprocess.run([*(prefix or []), *command], check=True, timeout=2700)


if __name__ == '__main__':
    main()
