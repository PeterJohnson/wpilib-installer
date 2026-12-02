"""Assemble verified Linux manager source inputs without network access.

This archive binds source inputs to existing unsigned build evidence. It is not
complete corresponding-source/relinking coverage or a signed release approval.
Archives are retained as opaque files; no upstream archive is extracted.
"""
import argparse
import hashlib
import io
import json
from pathlib import Path
import re
import subprocess
import tarfile
import tempfile
from urllib.parse import urlparse
import zipfile

if __package__:
    from .client_provenance import canonical
    from .collect_debian_sources import digest, verify
else:
    from client_provenance import canonical
    from collect_debian_sources import digest, verify

REPO = Path(__file__).resolve().parents[1]


def safe_name(name):
    if not isinstance(name, str) or not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9._+~-]*', name):
        raise ValueError('Unsafe source filename')
    return name


def read_inventory(archive, name, prefix, files):
    with zipfile.ZipFile(archive) as source:
        if source.namelist().count(name) != 1:
            raise ValueError('Missing or duplicated source inventory: ' + name)
        data = source.read(name)
    if hashlib.sha256(data).hexdigest() != files.get(prefix + name):
        raise ValueError('Source inventory differs from the built manager: ' + name)
    return data, json.loads(data)


def verify_shipped(inventory, prefix, files):
    if inventory.get('schema') != 1 or inventory.get('distribution') != 'Ubuntu 22.04' or not inventory.get('files'):
        raise ValueError('Unsupported shipped source inventory')
    result = set()
    for name, entry in inventory['files'].items():
        if files.get(prefix + name) != entry['sha256']:
            raise ValueError('Inventoried file differs from the built manager: ' + name)
        result.add((entry['source_package'], entry['source_version']))
    return result


def source_tree(archive, expected):
    records = {}
    with tarfile.open(archive) as source:
        for member in source:
            if member.isdir():
                continue
            if member.name in records:
                raise ValueError('Duplicate manager source file')
            if member.issym():
                records[member.name] = {'link': member.linkname}
            elif member.isfile():
                records[member.name] = {'sha256': hashlib.file_digest(source.extractfile(member), 'sha256').hexdigest()}
            else:
                raise ValueError('Unsupported manager source entry')
    if hashlib.sha256(canonical(records)).hexdigest() != expected:
        raise ValueError('Git archive differs from the build source tree')


class Bundle:
    def __init__(self, archive):
        self.archive = archive
        self.files = {}

    def add(self, name, stream, expected=None, size=None):
        if name in self.files:
            raise ValueError('Duplicate source bundle entry')
        hashed, count = hashlib.sha256(), 0
        info = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
        info.external_attr = 0o100644 << 16
        with self.archive.open(info, 'w', force_zip64=True) as target:
            while chunk := stream.read(1024 * 1024):
                hashed.update(chunk); count += len(chunk); target.write(chunk)
        if expected is not None and hashed.hexdigest() != expected or size is not None and count != size:
            raise ValueError('Source input checksum or size mismatch: ' + name)
        self.files[name] = {'sha256': hashed.hexdigest(), 'size': count}

    def file(self, name, path, expected=None, size=None):
        if path.is_symlink() or not path.is_file():
            raise ValueError('Source input must be a regular file: ' + name)
        with path.open('rb') as stream:
            self.add(name, stream, expected, size)

    def data(self, name, data):
        self.add(name, io.BytesIO(data))


def prepare(*, application, provenance, sbom, private, runtime, ubuntu_sources,
            source_cache, output, repo=REPO, recipes=REPO / 'tools/manager-source-recipes.json'):
    application, provenance, sbom, private, runtime, ubuntu_sources, source_cache, output, repo, recipes = map(
        Path, (application, provenance, sbom, private, runtime, ubuntu_sources, source_cache, output, repo, recipes))
    statement = json.loads(provenance.read_bytes())
    subjects = {entry['name']: entry['digest']['sha256'] for entry in statement['subject']}
    if len(subjects) != len(statement['subject']) or subjects.get(application.name) != digest(application) or subjects.get(sbom.name) != digest(sbom):
        raise ValueError('Application or BOM differs from build provenance')
    build = statement['predicate']['buildDefinition']
    source = build['externalParameters']['source']
    if build['externalParameters']['target'] != 'linux-x64' or source['modified'] or not re.fullmatch(r'[a-f0-9]{40}', source['revision']):
        raise ValueError('Expected a clean Linux manager build')
    bom = json.loads(sbom.read_bytes())
    files = {}
    for entry in bom['components']:
        if entry['type'] == 'file':
            identity = entry['bom-ref']
            if identity in files or len(entry['hashes']) != 1 or entry['hashes'][0]['alg'] != 'SHA-256':
                raise ValueError('Invalid or duplicated build file inventory')
            files[identity] = entry['hashes'][0]['content']
    inventories = []
    needed = set()
    for archive, name, prefix in ((private, 'OpenSSL-source-packages.json', 'private:'),
                                   (runtime, 'source-packages.json', 'runtime:')):
        data, value = read_inventory(archive, name, prefix, files)
        inventories.append((name, data))
        needed |= verify_shipped(value, prefix, files)
    ifw_data, ifw = read_inventory(private, 'ifw-notices/inventory.json', 'private:', files)
    sources = json.loads((ubuntu_sources / 'manifest.json').read_bytes())
    if sources.get('schema') != 1 or sources.get('ubuntu_sources_verified') is not True:
        raise ValueError('Expected verified Ubuntu source collection')
    source_records = {(entry['source_package'], entry['source_version']): entry for entry in sources['sources']}
    if len(source_records) != len(sources['sources']) or set(source_records) != needed:
        raise ValueError('Collected Ubuntu sources differ from the shipped inventory')
    if {entry['sha256'] for entry in sources['inputs']} != {hashlib.sha256(data).hexdigest() for _, data in inventories}:
        raise ValueError('Ubuntu source collection used different inventories')
    recipe_lock = json.loads(recipes.read_bytes())
    required_recipes = {('ifw', ifw['commit']), ('qt', ifw['reported_qt_version'])}
    selected_recipes = [entry for entry in recipe_lock['sources'] if (entry['component'], entry['revision']) in required_recipes]
    if recipe_lock.get('schema') != 1 or {(e['component'], e['revision']) for e in selected_recipes} != required_recipes:
        raise ValueError('Missing exact upstream build recipe sources')
    if output.exists() or output.is_symlink():
        raise ValueError('Source bundle destination already exists')
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='.manager-sources-', dir=output.parent) as temporary:
        temporary = Path(temporary)
        manager = temporary / 'manager.tar'
        subprocess.run(['git', '-C', str(repo.resolve()), 'archive', '--format=tar',
                        '--output=' + str(manager.resolve()), source['revision']], check=True)
        source_tree(manager, source['tracked_tree_sha256'])
        with tarfile.open(manager) as tree:
            lock_data = tree.extractfile('client/vendor/ifw-notices/source-lock.json').read()
        lock = json.loads(lock_data)
        if (lock['commit'] != ifw['commit'] or lock['source_archive'] != ifw['source_archive']
                or lock['qt'] != ifw['qt']):
            raise ValueError('Worker source pins differ from the manager source revision')
        staged = temporary / 'sources.zip'
        with zipfile.ZipFile(staged, 'w', allowZip64=True) as archive:
            bundle = Bundle(archive)
            bundle.file('manager/source.tar', manager)
            for name, path in (('manager-provenance.json', provenance), ('manager-sbom.cdx.json', sbom)):
                bundle.file('evidence/' + name, path)
            for name, data in inventories:
                bundle.data('evidence/' + name, data)
            bundle.data('evidence/ifw-inventory.json', ifw_data)
            bundle.file('evidence/source-recipes.json', recipes)
            bundle.file('ubuntu/manifest.json', ubuntu_sources / 'manifest.json')
            for entry in sources['sources']:
                directory = safe_name(entry['directory'])
                source_dir = ubuntu_sources / directory
                if source_dir.is_symlink() or verify(source_dir, entry['source_package'], entry['source_version']) != entry['files']:
                    raise ValueError('Ubuntu source descriptor differs from collection manifest')
                for name, record in entry['files'].items():
                    bundle.file('ubuntu/' + directory + '/' + safe_name(name), source_dir / name,
                                record['sha256'], record['size'])
            upstream = [dict(entry, file=safe_name(Path(urlparse(entry['url']).path).name))
                        for entry in (ifw['source_archive'], ifw['qt']['source_archive'])]
            for entry in upstream + selected_recipes:
                name = safe_name(entry['file'])
                bundle.file('upstream/' + name, source_cache / name, entry['sha256'], entry.get('size'))
            manifest = {'schema': 1, 'target': 'linux-x64', 'manager_source': source,
                        'application_sha256': subjects[application.name],
                        'scope': 'Manager tree, IFW/Qt source and upstream build recipes, exact Ubuntu sources and patches',
                        'complete': False,
                        'remaining': ['Native transitive attribution and source/relinking coverage for .NET and NuGet inputs',
                                      'Supplier build modifications not established by source/version correspondence',
                                      'Production authentication and publication of source artifacts'],
                        'upstream': upstream + selected_recipes, 'files': dict(bundle.files)}
            bundle.data('manifest.json', canonical(manifest) + b'\n')
        # A failed check never publishes a partial archive or replaces prior evidence.
        staged.replace(output)
    return manifest


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('application', 'provenance', 'sbom', 'private', 'runtime', 'ubuntu-sources', 'source-cache', 'output'):
        parser.add_argument('--' + name, type=Path, required=True)
    parser.add_argument('--repo', type=Path, default=REPO)
    args = parser.parse_args()
    result = prepare(**vars(args))
    print(json.dumps({'output': str(args.output), 'files': len(result['files']), 'complete': result['complete']}))
