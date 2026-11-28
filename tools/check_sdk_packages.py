"""Prepare real SDK bundles and check the installed client without network access.

Linux checks use Ubuntu 26.04 containers; macOS/Windows checks use native OS
network isolation. The installer itself has broader support than this alpha SDK.
"""
import argparse
import errno
import json
import os
from pathlib import Path
import shutil
import subprocess
import socket
import signal
import tempfile
import uuid
import sys
from contextlib import nullcontext

from installer_tooling.archival import INDEFINITE_POLICY
from installer_tooling.bundle import assemble
from installer_tooling.common import atomic_json, keygen
from installer_tooling.offline_acceptance import host_target, windows_firewall
from installer_tooling.payload import inventory, verify_installed
from installer_tooling.qt_engine import inventory as installed_packages
from installer_tooling.registry_updates import publish_registry, refresh
from installer_tooling.repository import publish
from installer_tooling.sdk_packages import import_legacy, package_inputs, release_definition, release_tar
from installer_tooling import native_tool_packages, documentation_packages
from installer_tooling.release_composition import compose
from installer_tooling.dashboard_packages import verify_app
from installer_tooling.windows_dependencies import verify_private_runtime
from installer_tooling.tuf_repository import demo_trust

REPO = Path(__file__).resolve().parents[1]

MACOS_OFFLINE_POLICY = ('(version 1) (allow default) (deny network*) '
                        '(allow network-bind (local ip "localhost:*")) '
                        '(allow network-inbound (local ip "localhost:*")) '
                        '(allow network-outbound (remote ip "localhost:*")) '
                        '(allow network-bind (local unix-socket)) '
                        '(allow network-inbound (local unix-socket)) '
                        '(allow network-outbound (remote unix-socket))')


def prepare(args):
    work = args.work.resolve()
    target = args.target
    if work.exists():
        raise ValueError('SDK acceptance workspace must be new')
    lock = json.loads(args.lock.read_text())
    releases = list(lock['releases'])
    if len(releases) != 2:
        raise ValueError('Acceptance requires a locked older/newer pair')
    _, definition = release_definition(args.lock, releases[0], target)
    tool_definition = native_tool_packages.release_definition(args.tools_lock, releases[0], target)[1] if args.tools_lock else None
    docs_definition = documentation_packages.release_definition(args.docs_lock, releases[0]) if args.docs_lock else None
    catalog = definition['packages'] + (tool_definition['packages'] if tool_definition else []) + (docs_definition['packages'] if docs_definition else [])
    keys, store = work / 'keys', work / 'store'
    registry = {'schema': 1, 'target': target, 'season': '2027', 'channel': 'sdk-development',
                'online_trust': 'tuf', 'archive_policy': dict(INDEFINITE_POLICY),
                'repositories': {}, 'repository_order': ['distribution', 'gradlerio', 'core'],
                'profiles': {'java': ['org.wpilib.java']}, 'bundle_public_key': keygen(keys / 'bundle.pem')}
    for publisher in registry['repository_order']:
        url = (store / target / publisher).as_uri()
        registry['repositories'][publisher] = {
            'url': url, 'components': [p['id'] for p in catalog if p.get('publisher', 'core') == publisher],
            'public_key': keygen(keys / f'{publisher}.pem'),
            'tuf': demo_trust(keys / (publisher + '-tuf'), f'sdk-{publisher}', url + '/tuf')}
    if tool_definition:
        registry['profiles']['tools'] = [p['id'] for p in tool_definition['packages']]
        registry['profiles']['java-and-tools'] = ['org.wpilib.java', *registry['profiles']['tools']]
        atomic_json(work / 'tools-lock.json', json.loads(args.tools_lock.read_text()))
    if docs_definition:
        registry['profiles']['documentation'] = [p['id'] for p in docs_definition['packages']]
        atomic_json(work / 'docs-lock.json', json.loads(args.docs_lock.read_text()))
    source = {'kind': 'registry-source', 'schema': 1, 'registry_id': f'sdk-{target}-acceptance',
              'target': target, 'season': '2027', 'channel': 'sdk-development', 'minimum_revision': 1,
              'archive_policy': dict(INDEFINITE_POLICY), 'public_key': keygen(keys / 'registry.pem'),
              'url': (store / target / 'registry/registry.json').as_uri()}
    source['tuf'] = demo_trust(keys / 'registry-tuf', 'sdk-registry', (store / target / 'registry/tuf').as_uri())
    atomic_json(work / 'registry-source.json', source)
    publish_registry(registry, source, keys / 'registry.pem', 1, store / target / 'registry')
    view = refresh(source, work / 'cache')
    bundles = {}
    for revision, (release, supplied) in enumerate(zip(releases, [args.baseline_inputs, args.candidate_inputs]), 1):
        print(f'Preparing {release}', flush=True)
        inputs = supplied or import_legacy(args.lock, release, target, work / f'inputs-{revision}',
                                           args.cache, offline=args.offline)
        tools_spec = None
        if tool_definition:
            tool_inputs = native_tool_packages.import_legacy(args.tools_lock, release, target, work / f'tool-inputs-{revision}', args.cache, offline=args.offline)
            tools_spec = native_tool_packages.package_inputs(args.tools_lock, release, target, tool_inputs, work / f'tool-release-{revision}', revision=revision)
            shutil.rmtree(tool_inputs)
        docs_spec = None
        if docs_definition:
            docs_inputs = documentation_packages.import_legacy(args.docs_lock, release, work / f'docs-inputs-{revision}', args.cache, offline=args.offline)
            docs_spec = documentation_packages.package_inputs(args.docs_lock, release, target, docs_inputs, work / f'docs-release-{revision}', revision=revision)
            shutil.rmtree(docs_inputs)
            if args.discard_downloads:
                imported_docs = documentation_packages.release_definition(args.docs_lock, release)
                (args.cache / imported_docs['archive']['sha256']).unlink(missing_ok=True)
        if supplied is None and args.discard_downloads:
            _, imported = release_definition(args.lock, release, target)
            (args.cache / imported['archive']['sha256']).unlink(missing_ok=True)
        for publisher in registry['repository_order']:
            out = work / f'release-{revision}' / publisher
            spec = package_inputs(args.lock, release, target, inputs, out,
                                  publisher=publisher, revision=revision)
            fragments = [value for value in (tools_spec, docs_spec) if value is not None]
            if publisher == 'core' and fragments:
                composed = work / f'composed-{revision}'
                spec = compose([spec, *fragments], composed, registry['repositories']['core']['components'])
                shutil.rmtree(out)
                out = composed
                for fragment in fragments:
                    shutil.rmtree(fragment.parent)
            # Exercise the exact producer workflow handoff, including symlinks.
            handoff = release_tar(spec, work / f'handoff-{revision}' / publisher / 'release.tar')
            from installer_tooling.release_archive import extract
            unpacked = work / f'unpacked-{revision}' / publisher
            extract(handoff, unpacked)
            if inventory(out) != inventory(unpacked):
                raise AssertionError('Publisher handoff changed payload bytes or modes')
            publish(unpacked / 'spec.json', store, keys / f'{publisher}.pem', registry, args.ifw)
            shutil.rmtree(unpacked)
            shutil.rmtree(out)
            handoff.unlink()
        if supplied is None:
            shutil.rmtree(inputs)  # The immutable repositories now own the verified bytes.
        bundle = assemble(registry, work / f'bundle-{revision}', keys / 'bundle.pem', work / 'cache',
                          registry_record=view.record, registry_evidence=view.tuf_evidence)
        bundles['baseline' if revision == 1 else 'candidate'] = str(bundle)
    atomic_json(work / 'bundles.json', bundles)
    print(work / 'registry-source.json', flush=True)


def verify_network_isolation():
    try:
        with socket.create_connection(('1.1.1.1', 443), timeout=3):
            pass
    except OSError as error:
        if sys.platform == 'darwin' and error.errno not in (errno.EPERM, errno.EACCES):
            raise ValueError('macOS outbound probe did not demonstrate sandbox denial') from error
    else:
        raise ValueError('Offline network restriction did not block outbound TCP')
    # The sandbox must permit local daemon IPC while denying external peers.
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as server:
        server.settimeout(3)
        server.bind(('127.0.0.1', 0))
        server.listen(1)
        with socket.create_connection(server.getsockname(), timeout=3):
            connection, _ = server.accept()
            connection.close()
    if sys.platform == 'darwin':
        # Chromium's singleton profile lock uses filesystem-local socket IPC.
        # Test that allowance separately from Gradle's IPv4 loopback sockets.
        with tempfile.TemporaryDirectory(prefix='wpi-') as directory:
            address = str(Path(directory) / 's')
            with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as server:
                server.settimeout(3)
                server.bind(address)
                server.listen(1)
                with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as client:
                    client.settimeout(3)
                    client.connect(address)
                    connection, _ = server.accept()
                    connection.close()


def run_bounded(command, *, env=None, cwd=None, timeout=300):
    """Bound the whole native process tree, including descendants holding stdout.

File-backed capture avoids subprocess.run's post-timeout pipe drain hanging when
a launcher or Gradle child still holds an inherited pipe open. The test fails on
timeout; output is retained and Windows firewall cleanup can run immediately.
"""
    command = list(map(str, command))
    with tempfile.TemporaryFile() as stdout, tempfile.TemporaryFile() as stderr:
        process = subprocess.Popen(command, env=env, cwd=cwd, stdout=stdout, stderr=stderr,
                                   start_new_session=os.name != 'nt')
        timed_out = False
        try:
            process.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            timed_out = True
            if os.name == 'nt':
                taskkill = Path(os.environ['SystemRoot']) / 'System32/taskkill.exe'
                subprocess.run([str(taskkill), '/PID', str(process.pid), '/T', '/F'],
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True, timeout=30)
            else:
                os.killpg(process.pid, signal.SIGKILL)
            process.wait(timeout=30)
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=30)
        stdout.seek(0)
        stderr.seek(0)
        output, errors = stdout.read().decode('utf-8', errors='replace'), stderr.read().decode('utf-8', errors='replace')
        if timed_out:
            errors += f'\nSDK acceptance process tree exceeded {timeout} seconds and was terminated.\n'
        return subprocess.CompletedProcess(command, 124 if timed_out else process.returncode, output, errors)


def worker(args):
    target = args.target
    if target != host_target():
        raise ValueError('SDK native acceptance target differs from host')
    if sys.platform == 'darwin':
        verify_network_isolation()
    work = args.work.resolve()
    state = work / 'native'
    state.mkdir()
    root = state / 'SDK installation'
    media = state / 'media'
    media.mkdir()
    bundles = json.loads((work / 'bundles.json').read_text())
    for name, path in bundles.items():
        shutil.copyfile(path, media / (name + '.zip'))
    download = state / 'download'
    if sys.platform == 'darwin':
        shutil.copytree(args.app.resolve().parents[2], download / 'WPILib Manager.app')
    else:
        download.mkdir()
        shutil.copy2(args.app, app_path(download))
    application = app_path(download)
    home = state / 'home'
    home.mkdir()
    # Python drives the test outside the delivered application. Client calls have
    # no external runtimes on PATH; Gradle runs with the installed JDK only.
    env = {k: v for k, v in os.environ.items()
           if not k.startswith(('JAVA_', 'JDK_', 'GRADLE_', 'PYTHON', 'VIRTUAL_ENV', 'WPILIB_ASSET'))}
    env.update(HOME=str(home), QT_QPA_PLATFORM='offscreen')

    def run(command, values=None, *, manager=False, timeout=300, image='ubuntu:26.04'):
        values = dict(values or {})
        if manager:
            values['PATH'] = str(state / 'no-external-runtimes')
        container_name = None
        if sys.platform == 'linux':
            container_name = 'wpilib-sdk-' + uuid.uuid4().hex
            container = [shutil.which('docker') or 'docker', 'run', '--rm', '--init', '--name', container_name, '--network', 'none', '--user', f'{os.getuid()}:{os.getgid()}',
                         '-v', f'{REPO}:{REPO}', '-w', str(state), '-e', f'HOME={home}',
                         '-e', 'QT_QPA_PLATFORM=offscreen']
            for key, value in values.items():
                container += ['-e', f'{key}={value}']
            command = [*container, image, *map(str, command)]
        # Keep the Windows agent connected between operations; each manager/JVM
        # and all its children still run with all external traffic blocked.
        context = windows_firewall([], all_outbound=True) if os.name == 'nt' else nullcontext()
        try:
            with context:
                if os.name == 'nt':
                    verify_network_isolation()
                return run_bounded(command, env=env | values, cwd=state, timeout=timeout)
        finally:
            if container_name is not None:
                # Docker containers are owned by the daemon, not the CLI process
                # group. Remove one explicitly if a timed-out client left it alive.
                subprocess.run([shutil.which('docker') or 'docker', 'rm', '-f', container_name],
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30)

    checks = []

    def cli(name, command, *extra, ok=True):
        print('Running ' + name, flush=True)
        result = run([application, '--command', command, '--root', root, *extra], manager=True)
        (state / (name + '.log')).write_text(result.stdout + result.stderr, encoding='utf-8')
        try:
            value = json.loads(result.stdout)
        except ValueError as exc:
            raise AssertionError(f'{name}: no JSON response; inspect {state / (name + ".log")}: {result.stderr[-4000:]}') from exc
        if (result.returncode == 0) != ok or (value['status'] == 'ok') != ok:
            raise AssertionError(f'{name}: {value}')
        checks.append({'name': name, 'passed': True})
        print('Passed ' + name, flush=True)
        return value

    lock = json.loads(args.lock.read_text())
    releases = list(lock['releases'])
    definitions = [release_definition(args.lock, tag, target)[1] for tag in releases]
    tool_lock = work / 'tools-lock.json'
    tool_definitions = [native_tool_packages.release_definition(tool_lock, tag, target)[1] for tag in releases] if tool_lock.exists() else []
    for index, tools in enumerate(tool_definitions):
        definitions[index]['packages'].extend(tools['packages'])

    docs_lock = work / 'docs-lock.json'
    docs_definitions = [documentation_packages.release_definition(docs_lock, tag) for tag in releases] if docs_lock.exists() else []
    for index, docs in enumerate(docs_definitions):
        definitions[index]['packages'].extend(docs['packages'])

    def installed(index):
        packages = definitions[index]['packages']
        assert installed_packages(root) == {p['id']: p['version'] for p in packages}
        for package in packages:
            verify_installed(root, {'owned_files': list(package['files']), 'file_records': package['files']})
            if 'executable' in package:
                verify_app(root, {'upstream': {'executable': package['executable']}}, target)
                if os.name == 'nt':
                    verify_private_runtime(root / package['executable'])

    def tool_windows(name, index):
        if not tool_definitions:
            return
        print('Running ' + name, flush=True)
        for package in tool_definitions[index]['packages']:
            verify_installed(root, {'owned_files': list(package['files']), 'file_records': package['files']})
        prefix = ['/usr/bin/xvfb-run', '-a', '/usr/bin/python3'] if sys.platform == 'linux' else [sys.executable]
        result = run([*prefix, REPO / 'tools/check_tool_windows.py', '--lock', tool_lock,
                      '--release', releases[index], '--target', target, '--root', root, '--output', state / name],
                     image='wpilib-native-tools-runtime:26.04')
        (state / (name + '.log')).write_text(result.stdout + result.stderr, encoding='utf-8')
        if result.returncode:
            raise AssertionError(f'{name}: native tool startup failed: {(result.stdout + result.stderr)[-4000:]}')
        evidence = json.loads((state / name / 'windows.json').read_text())
        assert {c['component'] for c in evidence['checks']} == {p['id'] for p in tool_definitions[index]['packages']}
        checks.append({'name': name, 'passed': True, 'windows': evidence['checks']})
        print('Passed ' + name, flush=True)

    def documentation(name, index):
        if not docs_definitions:
            return
        print('Running ' + name, flush=True)
        for package in docs_definitions[index]['packages']:
            verify_installed(root, {'owned_files': list(package['files']), 'file_records': package['files']})
        if sys.platform == 'linux':
            prefix, browser = ['/usr/bin/python3'], '/usr/bin/chromium'
        else:
            prefix = [sys.executable]
            candidates = ([Path('/Applications/Google Chrome.app/Contents/MacOS/Google Chrome')] if sys.platform == 'darwin' else
                          [Path(os.environ.get(base, '')) / suffix for base in ('ProgramFiles', 'ProgramFiles(x86)')
                           for suffix in ('Google/Chrome/Application/chrome.exe', 'Microsoft/Edge/Application/msedge.exe')])
            browser = next((str(p) for p in candidates if p.is_file()), None)
            if browser is None:
                raise ValueError('Native documentation acceptance requires Chrome or Edge on the test runner')
        result = run([*prefix, REPO / 'tools/check_documentation.py', '--root', root,
                      '--browser', browser, '--output', state / name],
                     image='wpilib-documentation-acceptance:12', timeout=900)
        (state / (name + '.log')).write_text(result.stdout + result.stderr, encoding='utf-8')
        if result.returncode:
            raise AssertionError(f'{name}: offline documentation failed: {(result.stdout + result.stderr)[-4000:]}')
        report = json.loads((state / name / 'documentation-report.json').read_text())
        assert len(report['browser']) == 3 and report['browser'][-1]['math_typeset'], report
        checks.append({'name': name, 'passed': True, 'documentation': report})
        print('Passed ' + name, flush=True)

    def compile_project(name, tag):
        print('Running ' + name, flush=True)
        project = state / name
        shutil.copytree(REPO / 'packaging/sdk/java', project,
                        ignore=shutil.ignore_patterns('build', '.gradle', 'closure.json'))
        gradle = root / 'gradle/distributions' / definitions[releases.index(tag)]['gradle']['directory']
        java = root / ('jdk/bin/java.exe' if os.name == 'nt' else 'jdk/bin/java')
        java_options = {}
        if sys.platform == 'darwin':
            # Seatbelt's localhost matcher does not recognize IPv4-mapped IPv6
            # peers. Use real AF_INET sockets in every child JVM for local IPC.
            java_options['JAVA_TOOL_OPTIONS'] = '-Djava.net.preferIPv4Stack=true'
        # Invoke Gradle's actual CLI JAR with the installed Java executable. This
        # avoids relying on a host shell/JDK and exercises paths containing spaces.
        result = run([java, '-Xmx64m', '-Xms64m',
                      f'-javaagent:{gradle / "lib/agents/gradle-instrumentation-agent-9.4.1.jar"}',
                      '-Dorg.gradle.appname=gradle', '-jar', gradle / 'lib/gradle-gradle-cli-main-9.4.1.jar',
                      '-p', project, '--offline', '--no-daemon', 'test', 'sdkClosure'],
                     {'SDK_ROOT': str(root), 'SDK_VERSION': tag[1:], 'JAVA_HOME': str(root / 'jdk'),
                      'GRADLE_USER_HOME': str(project / 'gradle-home'), **java_options}, timeout=300)
        (state / (name + '.log')).write_text(result.stdout + result.stderr, encoding='utf-8')
        if result.returncode:
            raise AssertionError(f'{name}: inspect {state / (name + ".log")}: {(result.stdout + result.stderr)[-4000:]}')
        resolved = json.loads((project / 'closure.json').read_text())
        coordinates = sorted({':'.join(str(row[key] or '') for key in
                                      ('group', 'name', 'version', 'classifier', 'extension')) for row in resolved})
        expected = definitions[releases.index(tag)]['resolution']['artifacts']
        if coordinates != sorted(expected):
            raise AssertionError(f'{name}: resolved SDK closure differs from target lock')
        checks.append({'name': name, 'passed': True})
        print('Passed ' + name, flush=True)

    if docs_definitions:
        cli('independent-documentation-install', 'install', '--bundle', media / 'baseline.zip', '--profile', 'documentation', '--accept-licenses')
        assert installed_packages(root) == {p['id']: p['version'] for p in docs_definitions[0]['packages']}
        assert not (root / 'jdk').exists() and not (root / 'maven').exists()
        documentation('documentation-only-browser', 0)
    if tool_definitions:
        cli('independent-tools-install', 'install', '--bundle', media / 'baseline.zip', '--profile', 'tools', '--accept-licenses')
        assert installed_packages(root) == {p['id']: p['version'] for p in tool_definitions[0]['packages'] + (docs_definitions[0]['packages'] if docs_definitions else [])}
        assert not (root / 'jdk').exists() and not (root / 'maven').exists()
        tool_windows('tools-only-windows', 0)
    cli('offline-install', 'install', '--bundle', media / 'baseline.zip', '--profile', 'java', '--accept-licenses')
    installed(0)
    compile_project('baseline-build', releases[0])
    # The unselected Java package still requires the previous SDK/GradleRIO pair.
    # Reject a partial shared-SDK upgrade before Qt can mutate any installed file.
    blocked = cli('incompatible-partial-upgrade', 'update', '--bundle', media / 'candidate.zip',
                  '--package', 'org.wpilib.sdk.common', '--accept-licenses', ok=False)
    assert 'requires a compatible version' in blocked.get('message', '')
    installed(0)
    cli('offline-upgrade', 'update', '--bundle', media / 'candidate.zip', '--accept-licenses')
    installed(1)
    old_files = {f for p in definitions[0]['packages'] for f in p['files']}
    new_files = {f for p in definitions[1]['packages'] for f in p['files']}
    removed = old_files - new_files
    assert removed and all(not (root / f).exists() for f in removed)
    checks.append({'name': 'obsolete-release-files-removed', 'passed': True, 'files': len(removed)})
    compile_project('upgraded-build', releases[1])
    tool_windows('upgraded-tool-windows', 1)
    documentation('upgraded-documentation-browser', 1)
    shutil.rmtree(download)
    shutil.rmtree(media)
    # Neither the passed USB files nor the underlying fixture repositories remain
    # available: maintenance must use only the installed verified cache.
    shutil.rmtree(work / 'store')
    for path in bundles.values():
        Path(path).unlink()
    application = app_path(root)
    cli('retained-cache-verify', 'verify')
    blocked = cli('dependency-removal-blocked', 'remove', '--package', 'org.wpilib.jdk', '--accept-licenses', ok=False)
    assert blocked.get('message', '').startswith('Cannot remove dependency of installed package ')
    cli('remove-java', 'remove', '--package', 'org.wpilib.java', '--accept-licenses')
    assert 'org.wpilib.java' not in installed_packages(root)
    cli('reinstall-java-from-cache', 'install', '--package', 'org.wpilib.java', '--accept-licenses')
    installed(1)
    compile_project('retained-maintenance-build', releases[1])
    if tool_definitions:
        selected = [value for p in tool_definitions[1]['packages'] for value in ('--package', p['id'])]
        cli('remove-native-tools', 'remove', *selected, '--accept-licenses')
        assert not any(p['id'] in installed_packages(root) for p in tool_definitions[1]['packages'])
        assert all(not (root / f).exists() for p in tool_definitions[1]['packages'] for f in p['files'])
        cli('reinstall-native-tools-from-cache', 'install', '--profile', 'tools', '--accept-licenses')
        installed(1)
        tool_windows('retained-tool-windows', 1)
    if docs_definitions:
        selected = [value for p in docs_definitions[1]['packages'] for value in ('--package', p['id'])]
        cli('remove-documentation', 'remove', *selected, '--accept-licenses')
        assert all(not (root / f).exists() for p in docs_definitions[1]['packages'] for f in p['files'])
        cli('reinstall-documentation-from-cache', 'install', '--profile', 'documentation', '--accept-licenses')
        installed(1)
        documentation('retained-documentation-browser', 1)
    (root / 'user-project.txt').write_text('not package owned')
    cli('uninstall', 'uninstall', '--accept-licenses')
    assert (root / 'user-project.txt').read_text() == 'not package owned'
    assert all(not (root / f).exists() for f in new_files)
    atomic_json(work / 'sdk-report.json', {'target': target, 'network': args.isolation, 'checks': checks})
    print(f'{len(checks)} real SDK checks passed', flush=True)


def app_path(root):
    return root / ('WPILibManager.exe' if os.name == 'nt' else
                   'WPILib Manager.app/Contents/MacOS/wpilib-manager' if sys.platform == 'darwin' else 'wpilib-manager')


def check(args):
    if sys.platform == 'linux' or os.name == 'nt':
        args.isolation = 'per-operation-all-outbound-firewall' if os.name == 'nt' else 'docker-network-none'
        worker(args)
        return
    command = [sys.executable, str(Path(__file__).resolve()), 'worker', '--work', str(args.work.resolve()),
               '--app', str(args.app.resolve()), '--lock', str(args.lock.resolve()), '--target', args.target]
    context = nullcontext()
    if sys.platform == 'darwin':
        # Gradle uses loopback TCP and Chromium uses Unix-domain profile sockets.
        # Both are local IPC; all external network access remains denied.
        command = ['sandbox-exec', '-p', MACOS_OFFLINE_POLICY, *command, '--isolation', 'sandbox-exec-local-ipc-only']
    else:
        raise ValueError('Unsupported native SDK acceptance host')
    with context:
        subprocess.run(command, check=True, timeout=3600)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['prepare', 'check', 'worker'])
    parser.add_argument('--lock', type=Path, default=REPO / 'packaging/wpilib-sdk-lock.json')
    parser.add_argument('--tools-lock', type=Path, help='Compose all five native tools into the same core publisher and test their lifecycle')
    parser.add_argument('--docs-lock', type=Path, help='Compose the two API documentation packages and test offline rendering through maintenance')
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--ifw', type=Path, default=REPO / '.tools/ifw')
    parser.add_argument('--cache', type=Path, default=REPO / 'build/upstream-cache')
    parser.add_argument('--offline', action='store_true')
    parser.add_argument('--discard-downloads', action='store_true', help='Delete each locked cache archive after import (disposable CI caches only)')
    parser.add_argument('--target', default=host_target())
    parser.add_argument('--isolation', default='none')
    parser.add_argument('--baseline-inputs', type=Path)
    parser.add_argument('--candidate-inputs', type=Path)
    parser.add_argument('--app', type=Path)
    args = parser.parse_args()
    if args.action in ('check', 'worker') and args.app is None:
        parser.error('check requires --app built with this workspace registry-source.json')
    {'prepare': prepare, 'check': check, 'worker': worker}[args.action](args)


if __name__ == '__main__':
    main()
