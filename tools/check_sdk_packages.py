"""Prepare real SDK bundles and check the installed client without network access.

Linux x64 is the first accepted SDK target. Container checks use Ubuntu 26.04,
matching the upstream SDK baseline; the installer itself has broader support.
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess

from installer_tooling.archival import INDEFINITE_POLICY
from installer_tooling.bundle import assemble
from installer_tooling.common import atomic_json, keygen
from installer_tooling.payload import inventory, verify_installed
from installer_tooling.qt_engine import inventory as installed_packages
from installer_tooling.registry_updates import publish_registry, refresh
from installer_tooling.repository import publish
from installer_tooling.sdk_packages import import_legacy, package_inputs, release_definition, release_tar
from installer_tooling.tuf_repository import demo_trust

REPO = Path(__file__).resolve().parents[1]


def prepare(args):
    work = args.work.resolve()
    if work.exists():
        raise ValueError('SDK acceptance workspace must be new')
    lock = json.loads(args.lock.read_text())
    releases = list(lock['releases'])
    if len(releases) != 2:
        raise ValueError('Acceptance requires a locked older/newer pair')
    _, definition = release_definition(args.lock, releases[0], 'linux-x64')
    keys, store = work / 'keys', work / 'store'
    registry = {'schema': 1, 'target': 'linux-x64', 'season': '2027', 'channel': 'sdk-development',
                'online_trust': 'tuf', 'archive_policy': dict(INDEFINITE_POLICY),
                'repositories': {}, 'repository_order': ['distribution', 'gradlerio', 'core'],
                'profiles': {'java': ['org.wpilib.java']}, 'bundle_public_key': keygen(keys / 'bundle.pem')}
    for publisher in registry['repository_order']:
        url = (store / 'linux-x64' / publisher).as_uri()
        registry['repositories'][publisher] = {
            'url': url, 'components': [p['id'] for p in definition['packages'] if p['publisher'] == publisher],
            'public_key': keygen(keys / f'{publisher}.pem'),
            'tuf': demo_trust(keys / (publisher + '-tuf'), f'sdk-{publisher}', url + '/tuf')}
    source = {'kind': 'registry-source', 'schema': 1, 'registry_id': 'sdk-linux-x64-acceptance',
              'target': 'linux-x64', 'season': '2027', 'channel': 'sdk-development', 'minimum_revision': 1,
              'archive_policy': dict(INDEFINITE_POLICY), 'public_key': keygen(keys / 'registry.pem'),
              'url': (store / 'linux-x64/registry/registry.json').as_uri()}
    source['tuf'] = demo_trust(keys / 'registry-tuf', 'sdk-registry', (store / 'linux-x64/registry/tuf').as_uri())
    atomic_json(work / 'registry-source.json', source)
    publish_registry(registry, source, keys / 'registry.pem', 1, store / 'linux-x64/registry')
    view = refresh(source, work / 'cache')
    bundles = {}
    for revision, (release, supplied) in enumerate(zip(releases, [args.baseline_inputs, args.candidate_inputs]), 1):
        print(f'Preparing {release}', flush=True)
        inputs = supplied or import_legacy(args.lock, release, 'linux-x64', work / f'inputs-{revision}',
                                           args.cache, offline=args.offline)
        for publisher in registry['repository_order']:
            out = work / f'release-{revision}' / publisher
            spec = package_inputs(args.lock, release, 'linux-x64', inputs, out,
                                  publisher=publisher, revision=revision)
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


def check(args):
    work = args.work.resolve()
    state = work / 'native'
    state.mkdir()
    root = state / 'installation'
    media = state / 'media'
    media.mkdir()
    bundles = json.loads((work / 'bundles.json').read_text())
    for name, path in bundles.items():
        shutil.copyfile(path, media / (name + '.zip'))
    application = state / 'wpilib-manager'
    shutil.copy2(args.app, application)
    home = state / 'home'
    home.mkdir()
    # Explicitly no host network, user Gradle caches, JDK, dotnet or Python runtime.
    container = ['docker', 'run', '--rm', '--network', 'none', '--user', f'{os.getuid()}:{os.getgid()}',
                 '-v', f'{REPO}:{REPO}', '-w', str(state), '-e', f'HOME={home}',
                 '-e', 'QT_QPA_PLATFORM=offscreen']
    checks = []

    def cli(name, command, *extra, ok=True):
        result = subprocess.run([*container, '-e', 'PATH=/no-external-runtimes', 'ubuntu:26.04', str(application),
                                 '--command', command, '--root', str(root), *map(str, extra)],
                                capture_output=True, text=True, timeout=900)
        (state / (name + '.log')).write_text(result.stdout + result.stderr)
        value = json.loads(result.stdout)
        if (result.returncode == 0) != ok or (value['status'] == 'ok') != ok:
            raise AssertionError(f'{name}: {value}')
        checks.append({'name': name, 'passed': True})
        return value

    lock = json.loads(args.lock.read_text())
    releases = list(lock['releases'])
    definitions = [release_definition(args.lock, tag, 'linux-x64')[1] for tag in releases]

    def installed(index):
        packages = definitions[index]['packages']
        assert installed_packages(root) == {p['id']: p['version'] for p in packages}
        for package in packages:
            verify_installed(root, {'owned_files': list(package['files']), 'file_records': package['files']})

    def compile_project(name, tag):
        project = state / name
        shutil.copytree(REPO / 'packaging/sdk/java', project,
                        ignore=shutil.ignore_patterns('build', '.gradle', 'closure.json'))
        result = subprocess.run([*container, '-e', f'SDK_ROOT={root}', '-e', f'SDK_VERSION={tag[1:]}',
                                 '-e', f'JAVA_HOME={root / "jdk"}', '-e', f'GRADLE_USER_HOME={project / "gradle-home"}',
                                 'ubuntu:26.04', str(root / 'gradle/distributions/gradle-9.4.1/bin/gradle'),
                                 '-p', str(project), '--offline', '--no-daemon', 'test', 'sdkClosure'],
                                capture_output=True, text=True, timeout=600)
        (state / (name + '.log')).write_text(result.stdout + result.stderr)
        if result.returncode:
            raise AssertionError(f'{name}: inspect {state / (name + ".log")}')
        checks.append({'name': name, 'passed': True})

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
    application.unlink()
    shutil.rmtree(media)
    # Neither the passed USB files nor the underlying fixture repositories remain
    # available: maintenance must use only the installed verified cache.
    shutil.rmtree(work / 'store')
    for path in bundles.values():
        Path(path).unlink()
    application = root / 'wpilib-manager'
    cli('retained-cache-verify', 'verify')
    blocked = cli('dependency-removal-blocked', 'remove', '--package', 'org.wpilib.jdk', '--accept-licenses', ok=False)
    assert blocked.get('message', '').startswith('Cannot remove dependency of installed package ')
    cli('remove-java', 'remove', '--package', 'org.wpilib.java', '--accept-licenses')
    assert 'org.wpilib.java' not in installed_packages(root)
    cli('reinstall-java-from-cache', 'install', '--package', 'org.wpilib.java', '--accept-licenses')
    installed(1)
    compile_project('retained-maintenance-build', releases[1])
    (root / 'user-project.txt').write_text('not package owned')
    cli('uninstall', 'uninstall', '--accept-licenses')
    assert (root / 'user-project.txt').read_text() == 'not package owned'
    assert all(not (root / f).exists() for f in new_files)
    atomic_json(work / 'sdk-report.json', {'target': 'linux-x64', 'network': 'none', 'checks': checks})
    print(f'{len(checks)} real SDK checks passed', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['prepare', 'check'])
    parser.add_argument('--lock', type=Path, default=REPO / 'packaging/wpilib-sdk-lock.json')
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--ifw', type=Path, default=REPO / '.tools/ifw')
    parser.add_argument('--cache', type=Path, default=REPO / 'build/upstream-cache')
    parser.add_argument('--offline', action='store_true')
    parser.add_argument('--baseline-inputs', type=Path)
    parser.add_argument('--candidate-inputs', type=Path)
    parser.add_argument('--app', type=Path)
    args = parser.parse_args()
    if args.action == 'check' and args.app is None:
        parser.error('check requires --app built with this workspace registry-source.json')
    (prepare if args.action == 'prepare' else check)(args)


if __name__ == '__main__':
    main()
