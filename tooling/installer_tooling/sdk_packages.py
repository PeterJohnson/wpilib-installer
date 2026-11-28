"""One locked SDK recipe for legacy imports and normalized producer outputs.

This first recipe supports the reviewed Linux Java/Systemcore closure. Packaging
never resolves a floating dependency or runs the legacy installer. New releases
and platforms require reviewed input inventories and functional acceptance.
"""
import argparse
import hashlib
import json
import os
import re
from pathlib import Path
import shutil
import tarfile
import tempfile

from .common import atomic_json, cached_file, canonical, digest, safe_path, version
from .dashboard_packages import binary_architectures
from .payload import entry, inventory, validate_ownership, validate_records
from .package_licenses import collect as collect_licenses
from .dependencies import satisfies
from .release_archive import extract

OWNERS = {
    'org.wpilib.java': 'core',
    'org.wpilib.sdk.common': 'core',
    'org.wpilib.build': 'gradlerio',
    'org.wpilib.gradle': 'distribution',
    'org.wpilib.jdk': 'distribution',
}
PUBLISHERS = ('core', 'gradlerio', 'distribution')


def release_definition(lock_path, release, target):
    lock = json.loads(Path(lock_path).read_text())
    if lock.get('schema') != 1 or lock.get('kind') != 'wpilib-java-sdk-lock':
        raise ValueError('Unsupported SDK lock')
    definition = lock['releases'][release]['targets'][target]
    if target != 'linux-x64':
        raise ValueError('SDK target has not completed recipe acceptance')
    # A lock refresh must not silently redefine an already allocated version.
    identities = {}
    for item in lock['releases'].values():
        for locked in item['targets'].get(target, {}).get('packages', []):
            identity = (locked['id'], locked['version'])
            if identity in identities and identities[identity] != locked:
                raise ValueError('Same-version SDK package definition differs across releases')
            identities[identity] = locked
    records = {}
    ids = set()
    for package in definition['packages']:
        if package['id'] in ids or OWNERS.get(package['id']) != package['publisher']:
            raise ValueError('Duplicate component or unknown SDK publisher')
        ids.add(package['id'])
        version(package['version'])
        validate_records(package['files'])
        validate_ownership([*records, *package['files']])
        records.update(package['files'])
    versions = {p['id']: p['version'] for p in definition['packages']}
    for package in definition['packages']:
        for name, constraint in package['dependencies'].items():
            if name not in versions or not satisfies(versions[name], constraint):
                raise ValueError('Incomplete SDK dependency closure')
    dependencies = {p['id']: p['dependencies'] for p in definition['packages']}
    def visit(name, ancestors):
        if name in ancestors:
            raise ValueError('Cyclic SDK dependencies')
        for dependency in dependencies[name]:
            visit(dependency, ancestors | {name})
    for name in dependencies:
        visit(name, set())
    return lock['releases'][release], definition


def verified_archive(record, cache, *, archive=None, offline=False):
    """Verify both downloads and caller-supplied local archives before opening."""
    if archive is None:
        candidate = Path(cache) / record['sha256']
        if offline:
            archive = candidate
        else:
            base, name = record['url'].rsplit('/', 1)
            archive = cached_file(base, name, record, cache)
    archive = Path(archive)
    if not archive.is_file():
        raise ValueError(f"Missing locked input: {record['url']}")
    if archive.stat().st_size != record['size'] or digest(archive) != record['sha256']:
        raise ValueError(f"Locked input differs: {record['url']}")
    return archive


def import_legacy(lock_path, release, target, output, cache, *, archive=None, offline=False):
    """Normalize only selected, locked members; unrelated sysroots stay excluded."""
    _, definition = release_definition(lock_path, release, target)
    output = Path(output).resolve()
    if output.exists():
        raise ValueError('SDK input directory must be new')
    source = verified_archive(definition['archive'], cache, archive=archive, offline=offline)
    output.parent.mkdir(parents=True, exist_ok=True)
    # Keep staging beside the result so failures never leave a usable partial tree.
    with tempfile.TemporaryDirectory(prefix='.sdk-import-', dir=output.parent) as tmp:
        tmp = Path(tmp)
        inner = tmp / 'artifacts.tar.gz'
        found = False
        with tarfile.open(source, 'r|gz') as outer:
            for member in outer:
                if member.name != definition['artifacts_member']:
                    continue
                if found or not member.isfile():
                    raise ValueError('Invalid legacy artifacts member')
                found = True
                with outer.extractfile(member) as src, inner.open('xb') as dst:
                    shutil.copyfileobj(src, dst)
        if not found:
            raise ValueError('Legacy artifacts member is missing')
        selected = definition['legacy_files']
        validate_records(selected)
        validate_ownership(selected)
        seen = set()
        subset = tmp / 'selected.tar'
        with tarfile.open(inner, 'r|gz') as src, tarfile.open(subset, 'w') as dst:
            for member in src:
                if member.name not in selected:
                    continue
                if member.name in seen:
                    raise ValueError('Duplicate selected legacy member')
                seen.add(member.name)
                if not (member.isfile() or member.issym()):
                    raise ValueError('Selected member must be a file or contained link')
                dst.addfile(member, src.extractfile(member) if member.isfile() else None)
        if seen != set(selected):
            raise ValueError(f'Missing selected legacy files: {sorted(set(selected) - seen)}')
        tree = tmp / 'tree'
        extract(subset, tree)
        if inventory(tree) != selected:
            raise ValueError('Selected legacy contents differ from the reviewed inventory')
        gradle = definition['gradle']
        archive_path = tree / gradle['legacy_archive']
        extracted = tmp / 'gradle'
        extract(archive_path, extracted)
        destination = tree / 'gradle/distributions'
        destination.mkdir(parents=True)
        shutil.move(str(archive_path), destination / Path(gradle['legacy_archive']).name)
        shutil.move(str(extracted / gradle['directory']), destination / gradle['directory'])
        (tree / 'installUtils').rmdir()
        # License text is pinned along with every other installed byte. No network
        # lookup occurs when packaging either imported or producer-built inputs.
        for name, text in definition['texts'].items():
            path = tree / str(safe_path(name))
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(text, encoding='utf-8', newline='\n')
        expected = {name: rec for p in definition['packages'] for name, rec in p['files'].items()}
        if inventory(tree) != expected:
            raise ValueError('Normalized legacy SDK differs from the installed-layout lock')
        tree.rename(output)
    return output


def package_inputs(lock_path, release, target, inputs, output, *, publisher, revision,
                   season='2027', channel='sdk-development', source_revision=None):
    """The producer entry point also consumes the legacy adapter's normalized tree.

A publisher needs only its own files, not another publisher's outputs or the old
installer. The reviewed lock describes the complete tested compatibility set.
"""
    upstream, definition = release_definition(lock_path, release, target)
    if publisher not in PUBLISHERS or type(revision) is not int or revision < 1:
        raise ValueError('Unknown publisher or invalid publication revision')
    if source_revision is not None and not re.fullmatch(r'[0-9a-f]{40}|[0-9a-f]{64}', source_revision):
        raise ValueError('Producer source revision must be an immutable commit digest')
    inputs, output = Path(inputs).resolve(), Path(output).resolve()
    if output.exists() or output.is_relative_to(inputs):
        raise ValueError('Package output must be new and outside the inputs')
    packages = [p for p in definition['packages'] if p['publisher'] == publisher]
    if not packages:
        raise ValueError('Lock has no components for this publisher')
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='.sdk-package-', dir=output.parent) as tmp:
        stage = Path(tmp) / 'release'
        stage.mkdir()
        specs = []
        for package in packages:
            payload = stage / package['id']
            payload.mkdir()
            # Copy files first and links last. Each component must be independently
            # extractable; cross-component symlinks are deliberately unsupported.
            for name, expected in sorted(package['files'].items(), key=lambda row: row[1]['type'] == 'symlink'):
                if entry(inputs, name) != expected:
                    raise ValueError(f'Producer input differs from lock: {name}')
                dest = payload / name
                dest.parent.mkdir(parents=True, exist_ok=True)
                if expected['type'] == 'symlink':
                    os.symlink(expected['target'], dest)
                else:
                    shutil.copy2(inputs / name, dest)
            if inventory(payload) != package['files']:
                raise ValueError('Packaged inventory differs from the reviewed inputs')
            if package['id'] == 'org.wpilib.jdk':
                if binary_architectures(payload / 'jdk/bin/java') != ('linux', {'x64'}):
                    raise ValueError('JDK architecture differs from target')
            specs.append({key: package[key] for key in ('id', 'name', 'version', 'dependencies')}
                         | {'description': package['name'], 'payload': package['id'],
                            'release_date': package['release_date'],
                            'licenses': collect_licenses(payload, package.get('license_sources', [])),
                            'sdk_provenance': {'source': package['provenance'],
                                'definition_sha256': hashlib.sha256(canonical(package)).hexdigest()}})
        atomic_json(stage / 'spec.json', {'publisher': publisher, 'target': target, 'season': season,
                    'channel': channel, 'revision': revision, 'archive_format': 'tar.gz', 'packages': specs})
        # This audit report belongs to the publication handoff, not to an
        # installed component's immutable identity. In particular a newer SDK
        # importing the same JDK does not change that JDK's component metadata.
        atomic_json(stage / 'provenance.json', {'release': release, 'source': upstream['source'],
                    'producer_revision': source_revision, 'recipe_lock_sha256': digest(lock_path),
                    'publisher': publisher, 'target': target})
        stage.rename(output)
    return output / 'spec.json'


def release_tar(spec_path, destination):
    """Preserve executable bits and links in the existing publisher-release handoff."""
    root, destination = Path(spec_path).resolve().parent, Path(destination).resolve()
    if destination.exists() or destination.is_relative_to(root):
        raise ValueError('release.tar must be new and outside its source tree')
    destination.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=destination.parent, delete=False) as temp:
        pending = Path(temp.name)
    try:
        with tarfile.open(pending, 'w', dereference=False) as stream:
            for path in sorted(root.iterdir()):
                stream.add(path, arcname=path.name)
        pending.rename(destination)
    finally:
        pending.unlink(missing_ok=True)
    return destination


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=('import-legacy', 'package'))
    parser.add_argument('--lock', type=Path, default=Path('packaging/wpilib-sdk-lock.json'))
    parser.add_argument('--release', required=True)
    parser.add_argument('--target', default='linux-x64')
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--cache', type=Path, default=Path('build/upstream-cache'))
    parser.add_argument('--archive', type=Path)
    parser.add_argument('--offline', action='store_true')
    parser.add_argument('--inputs', type=Path)
    parser.add_argument('--publisher', choices=PUBLISHERS)
    parser.add_argument('--revision', type=int)
    parser.add_argument('--source-revision')
    parser.add_argument('--season', default='2027')
    parser.add_argument('--channel', default='sdk-development')
    parser.add_argument('--release-tar', type=Path)
    args = parser.parse_args()
    if args.action == 'import-legacy':
        print(import_legacy(args.lock, args.release, args.target, args.output, args.cache,
                            archive=args.archive, offline=args.offline))
    else:
        if args.inputs is None or args.publisher is None or args.revision is None:
            parser.error('package requires --inputs, --publisher and --revision')
        spec = package_inputs(args.lock, args.release, args.target, args.inputs, args.output,
                              publisher=args.publisher, revision=args.revision, season=args.season,
                              channel=args.channel, source_revision=args.source_revision)
        if args.release_tar:
            release_tar(spec, args.release_tar)
        print(spec)


if __name__ == '__main__':
    main()
