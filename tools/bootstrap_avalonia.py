"""Prepare the pinned Avalonia sources with the installer's accessibility patches.

This is build tooling, never an installed-client dependency. Existing source
caches are checked before reuse; edited caches fail instead of being reset.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile

REPO = Path(__file__).resolve().parents[1]
VENDOR = REPO / 'client/vendor/avalonia'


def git(source, *args):
    return subprocess.check_output(
        ['git', '-c', 'core.autocrlf=false', '-c', 'core.filemode=false',
         '-c', 'core.longpaths=true', *args], cwd=source)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def inputs(vendor=VENDOR, sdk_file=REPO / 'client/global.json'):
    lock_bytes = (vendor / 'source-lock.json').read_bytes()
    lock = json.loads(lock_bytes)
    if lock['schema'] != 2 or not lock['patches']:
        raise ValueError('Avalonia source lock has no supported patch list')
    patches = []
    names = set()
    for record in lock['patches']:
        name = record['path']
        if Path(name).name != name or '\\' in name or not name.endswith('.patch') or name in names:
            raise ValueError('Avalonia patch must have a unique local filename')
        names.add(name)
        patch = (vendor / name).read_bytes()
        if digest(patch) != record['sha256']:
            raise ValueError('Avalonia source lock or patch hash mismatch')
        patches.append((name, patch))
    sdk = json.loads(sdk_file.read_bytes())['sdk']
    # SDK choice and preparation logic are build inputs too. A new input gets a
    # separate cache, leaving any concurrent or previous checkout untouched.
    fingerprint = digest(lock_bytes + b''.join(data for _, data in patches)
                         + json.dumps(sdk, sort_keys=True).encode()
                         + Path(__file__).read_bytes())
    return lock, patches, sdk, fingerprint


def verify_checkout(source, lock):
    if git(source, 'rev-parse', 'HEAD').decode().strip() != lock['commit']:
        raise ValueError('Avalonia checkout does not match the pinned commit')
    modules = git(source, 'submodule', 'status', '--recursive').decode().splitlines()
    actual = {}
    for line in modules:
        if not line.startswith(' '):
            raise ValueError('Avalonia submodule is missing or differs from its gitlink')
        commit, path, *_ = line.split()
        actual[path] = commit
    if actual != lock['submodules']:
        raise ValueError('Avalonia submodules do not match the source lock')
    for path in actual:
        if git(source / path, 'status', '--porcelain', '--untracked-files=normal').strip():
            raise ValueError(f'Avalonia submodule has local changes: {path}')
    if git(source, 'ls-files', '--others', '--exclude-standard').strip():
        raise ValueError('Avalonia source cache contains untracked files')


def tree_diff(source):
    return git(source, 'diff', '--no-ext-diff', '--binary', 'HEAD')


def verify_cache(directory, lock, fingerprint):
    source = directory / 'source'
    record = json.loads((directory / 'source.json').read_bytes())
    if record['schema'] != 2 or record['inputs_sha256'] != fingerprint:
        raise ValueError('Avalonia source cache has different build inputs')
    verify_checkout(source, lock)
    if digest(tree_diff(source)) != record['diff_sha256']:
        raise ValueError('Avalonia source cache has local changes; use a new cache directory')
    return source


def prepare(cache=REPO / '.tools/avalonia', *, vendor=VENDOR,
            sdk_file=REPO / 'client/global.json'):
    lock, patches, sdk, fingerprint = inputs(vendor, sdk_file)
    cache = Path(cache).resolve()
    directory = cache / fingerprint[:16]
    if directory.exists():
        return verify_cache(directory, lock, fingerprint)
    cache.mkdir(parents=True, exist_ok=True)
    # Publish only complete preparations. A failed clone/patch cannot become a
    # reusable cache, and a concurrent preparation never replaces another one.
    with tempfile.TemporaryDirectory(prefix='.prepare-', dir=cache) as temporary:
        stage = Path(temporary)
        source = stage / 'source'
        git(stage, 'clone', '--config', 'core.autocrlf=false', '--config', 'core.longpaths=true',
            '--depth', '1', '--branch', lock['tag'], lock['repository'], str(source))
        git(source, 'submodule', 'update', '--init', '--recursive', '--depth', '1')
        verify_checkout(source, lock)
        for name, data in patches:
            patch_file = stage / name
            patch_file.write_bytes(data)
            git(source, 'apply', '--check', str(patch_file))
            git(source, 'apply', str(patch_file))
            patch_file.unlink()
        # Approved patches may add source files. Include those in the recorded
        # diff so later edits are checked just like edits to upstream files.
        git(source, 'add', '--intent-to-add', '--all')
        # Preserve upstream MSBuild SDK and test-runner settings while selecting
        # the same .NET SDK as the installer. This is separate from the API patch.
        global_json = source / 'global.json'
        settings = json.loads(global_json.read_bytes())
        settings['sdk'] = sdk
        global_json.write_text(json.dumps(settings, indent=2) + '\n', encoding='utf-8')
        record = {'schema': 2, 'inputs_sha256': fingerprint,
                  'commit': lock['commit'], 'submodules': lock['submodules'],
                  'patches': lock['patches'], 'sdk': sdk,
                  'diff_sha256': digest(tree_diff(source))}
        (stage / 'source.json').write_text(json.dumps(record, indent=2) + '\n', encoding='utf-8')
        verify_cache(stage, lock, fingerprint)
        try:
            stage.rename(directory)
        except OSError:
            if not directory.exists():
                raise
            # Another successful preparation may have won the rename race.
            verify_cache(directory, lock, fingerprint)
    return verify_cache(directory, lock, fingerprint)


def build_environment(work, environment=None):
    """Keep SDK/tool state out of the verified source tree, including in Docker."""
    env = dict(os.environ if environment is None else environment)
    root = Path(work).resolve() / 'build-state'
    for name, child in (('XDG_CACHE_HOME', 'cache'), ('XDG_DATA_HOME', 'data'),
                        ('XDG_CONFIG_HOME', 'config')):
        directory = root / child
        directory.mkdir(parents=True, exist_ok=True)
        env[name] = str(directory)
    env['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    env['AVALONIA_TELEMETRY_OPTOUT'] = '1'
    return env


def build_properties(artifacts, configuration, *, no_restore=False):
    """Build the XAML compiler first with outputs isolated from other clients.

    Upstream themes consume a build task by path rather than a project reference.
    Preparing it explicitly avoids a parallel-build race on a cold checkout.
    """
    source = prepare()
    artifacts = Path(artifacts).resolve()
    command = [
        'dotnet', 'build', str(source / 'src/Avalonia.Build.Tasks/Avalonia.Build.Tasks.csproj'),
        '-c', configuration, '--artifacts-path', str(artifacts),
    ]
    if no_restore:
        command.append('--no-restore')
    subprocess.run(command, cwd=source, env=build_environment(artifacts.parent), check=True)
    compiler = artifacts / 'bin/Avalonia.Build.Tasks' / configuration.lower() / 'Avalonia.Build.Tasks.dll'
    if not compiler.is_file():
        raise ValueError('Pinned Avalonia XAML compiler output is missing')
    return source, [f'-p:AvaloniaSource={source}', '-p:AvsSkipBuildingLegacyTargetFrameworks=True',
            f'-p:AvaloniaBuildTasksLocation={compiler}']


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--cache', type=Path, default=REPO / '.tools/avalonia')
    args = parser.parse_args()
    print(prepare(args.cache))


if __name__ == '__main__':
    main()
