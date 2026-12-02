"""Retain upstream notices from hash-verified resolved NuGet build inputs.

This records package declarations, not a legal determination or a complete
inventory of native code linked into those packages. No network access is used.
"""
import base64
import hashlib
import json
from pathlib import Path, PurePosixPath
import re
import shutil
import tempfile
import xml.etree.ElementTree as ET
import zipfile


NOTICE = re.compile(r'(license|licence|notice|copying|copyright)', re.I)
MAX_TEXT = 16 * 1024 * 1024


def safe_path(name):
    if (not name or name.startswith('/') or '\\' in name or ':' in name
            or any(part in ('', '.', '..') for part in name.split('/'))):
        raise ValueError('Invalid NuGet member path: ' + name)
    return PurePosixPath(name)


def collect(inputs, destination, *, package_folders=None, source_notices=None):
    """Copy notices from archives consistent with the completed NuGet restore.

    Explicit package_folders is useful when inspecting container restore evidence
    on its host. Output never includes cache paths or environment variables.
    """
    packages = {}
    source_notices = Path(source_notices) if source_notices is not None else Path(__file__).resolve().parents[1] / 'client/vendor/nuget-notices'
    source_lock = json.loads((source_notices / 'sources.json').read_text(encoding='utf-8'))
    if source_lock.get('schema') != 1:
        raise ValueError('Unsupported source notice inventory')
    for path in inputs:
        assets = json.loads(Path(path).read_text(encoding='utf-8'))
        if assets.get('version') != 4:
            raise ValueError('Unsupported NuGet asset inventory')
        folders = package_folders if package_folders is not None else assets['packageFolders']
        for identity, item in assets['libraries'].items():
            if item['type'] != 'package':
                continue
            name, version = identity.rsplit('/', 1)
            relative = safe_path(item['path'])
            if str(relative).lower() != identity.lower() or len(relative.parts) != 2:
                raise ValueError('NuGet package path disagrees with identity')
            expected = base64.b64decode(item['sha512'], validate=True)
            if len(expected) != 64:
                raise ValueError('Invalid NuGet package digest')
            key = identity.lower()
            if key in packages:
                if packages[key]['sha512'] != expected.hex():
                    raise ValueError('Conflicting NuGet package digest: ' + identity)
                continue
            candidates = [Path(root) / relative / (name.lower() + '.' + version.lower() + '.nupkg') for root in folders]
            archive_path = next((candidate for candidate in candidates if candidate.is_file()), None)
            if archive_path is None:
                raise ValueError('Missing restored NuGet archive: ' + identity)
            # Signed NuGet content hashes exclude the signature, unlike the archive
            # SHA-512 sidecar. NuGet performs signature verification during restore.
            # https://github.com/NuGet/Home/wiki/Nupkg-Metadata-File
            metadata = json.loads((archive_path.parent / '.nupkg.metadata').read_text(encoding='utf-8'))
            if base64.b64decode(metadata['contentHash'], validate=True) != expected:
                raise ValueError('NuGet restore content hash mismatch: ' + identity)
            archive_expected = base64.b64decode(Path(str(archive_path) + '.sha512').read_text().strip(), validate=True)
            if len(archive_expected) != 64:
                raise ValueError('Invalid NuGet archive digest')
            # Use the same opened file for hashing and ZIP reads.
            with archive_path.open('rb') as stream:
                archive_hash = hashlib.sha512()
                for chunk in iter(lambda: stream.read(1024 * 1024), b''):
                    archive_hash.update(chunk)
                if archive_hash.digest() != archive_expected:
                    raise ValueError('NuGet archive digest mismatch: ' + identity)
                stream.seek(0)
                with zipfile.ZipFile(stream) as archive:
                    members = {}
                    for member in archive.infolist():
                        if member.is_dir():
                            continue
                        safe_path(member.orig_filename)
                        if member.orig_filename != member.filename:
                            raise ValueError('Normalized NuGet member path')
                        folded = member.filename.casefold()
                        if folded in members:
                            raise ValueError('Duplicate NuGet member path')
                        members[folded] = member
                    specs = [member for member in members.values()
                             if '/' not in member.filename and member.filename.lower().endswith('.nuspec')]
                    if len(specs) != 1 or specs[0].file_size > MAX_TEXT:
                        raise ValueError('Expected one bounded NuGet specification')
                    spec_bytes = archive.read(specs[0])
                    spec = ET.fromstring(spec_bytes)
                    metadata = spec.find('{*}metadata')
                    if metadata is None:
                        raise ValueError('Missing NuGet metadata')
                    def value(tag):
                        return metadata.findtext('{*}' + tag, default='').strip()
                    if (value('id').lower(), value('version').lower()) != (name.lower(), version.lower()):
                        raise ValueError('NuGet specification disagrees with restore identity')
                    license_node = metadata.find('{*}license')
                    license_info = None if license_node is None else {
                        'type': license_node.get('type', ''), 'value': (license_node.text or '').strip()}
                    selected = {m.filename for m in members.values() if NOTICE.search(PurePosixPath(m.filename).name)}
                    if license_info and license_info['type'] == 'file':
                        declared = str(safe_path(license_info['value']))
                        if declared.casefold() not in members:
                            raise ValueError('Declared NuGet license file is missing')
                        selected.add(members[declared.casefold()].filename)
                    selected.add(specs[0].filename)
                    contents = {}
                    for filename in sorted(selected):
                        member = members[filename.casefold()]
                        if member.file_size > MAX_TEXT:
                            raise ValueError('NuGet notice exceeds size limit')
                        contents[filename] = archive.read(member)
                    repository = metadata.find('{*}repository')
                    packages[key] = {
                        'id': name, 'version': version, 'sha512': expected.hex(),
                        'archive_sha512': archive_expected.hex(),
                        'license': license_info, 'copyright': value('copyright'),
                        'authors': value('authors'), 'project_url': value('projectUrl'),
                        'repository': {} if repository is None else {
                            key: repository.get(key, '') for key in ('type', 'url', 'commit')},
                        'notice_files': [filename for filename in sorted(selected) if filename != specs[0].filename],
                        'files': {filename: hashlib.sha256(content).hexdigest() for filename, content in contents.items()},
                        '_contents': contents,
                    }
    destination = Path(destination)
    destination.parent.mkdir(parents=True, exist_ok=True)
    # Validate everything before replacing an earlier generated inventory.
    with tempfile.TemporaryDirectory(prefix='nuget-notices-', dir=destination.parent) as temp:
        staging = Path(temp) / 'notices'
        staging.mkdir()
        records = []
        for key in sorted(packages):
            record = packages[key]
            supplemental = source_lock['packages'].get(record['id'].lower())
            record['source_notices'] = []
            if supplemental is not None:
                if (supplemental['version'] != record['version'] or supplemental['repository'] != record['repository']):
                    raise ValueError('Review upstream source notices for changed NuGet dependency: ' + record['id'])
                filename = str(safe_path(supplemental['file']))
                content = (source_notices / filename).read_bytes()
                if hashlib.sha256(content).hexdigest() != supplemental['sha256']:
                    raise ValueError('Upstream source notice hash mismatch: ' + filename)
                target_name = 'upstream-source/' + filename
                if target_name in record['_contents']:
                    raise ValueError('Upstream source notice collides with archive member')
                record['_contents'][target_name] = content
                record['files'][target_name] = supplemental['sha256']
                record['source_notices'].append({'path': target_name, 'source_url': supplemental['source_url'],
                                                 'sha256': supplemental['sha256']})
            record['needs_source_notice_review'] = not (record['notice_files'] or record['source_notices'])
            for filename, content in record.pop('_contents').items():
                target = staging / key / filename
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(content)
            record['path'] = key
            records.append(record)
        report = {'schema': 1, 'scope': 'Resolved App and Launcher NuGet build inputs; includes inputs that may be trimmed.',
                  'complete': False,
                  'limitations': ['Package metadata records upstream declarations only.',
                                  'Native transitive dependencies, SDK packs, source archives and relinking obligations require separate review.',
                                  'Packages without archive or pinned source notices require upstream source attribution review.'],
                  'packages': records}
        (staging / 'inventory.json').write_text(json.dumps(report, sort_keys=True, indent=2) + '\n', encoding='utf-8')
        if destination.exists():
            shutil.rmtree(destination)
        staging.rename(destination)
    return report
