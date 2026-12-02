"""Bind optional public source artifacts to the exact accepted manager build."""
import hashlib
import json
from pathlib import Path
import re
import stat
import zipfile

from .common import digest, safe_path

MAX_SOURCE = 8 * 1024**3


def source_artifacts(assets, identity, subjects, application, target):
    assets = Path(assets)
    snapshot, inputs = assets / 'manager-source.tar', assets / 'manager-sources.zip'
    result = {}
    for name, path in (('manager_source', snapshot), ('source_inputs', inputs)):
        if path.exists() or path.is_symlink():
            if path.is_symlink() or not path.is_file() or not 0 < path.stat().st_size <= MAX_SOURCE:
                raise ValueError('Invalid manager source artifact')
            result[name] = path
    expected = subjects.get(snapshot.name)
    if (expected is not None or 'manager_source' in result) and (
            'manager_source' not in result or expected != digest(snapshot)):
        raise ValueError('Manager source archive differs from build provenance')
    if 'source_inputs' not in result:
        return result
    if 'manager_source' not in result:
        raise ValueError('Source inputs require the provenance-bound manager source archive')
    with zipfile.ZipFile(inputs) as archive:
        members = archive.infolist()
        if len(members) > 10000 or len({item.orig_filename for item in members}) != len(members):
            raise ValueError('Invalid source input archive inventory')
        for item in members:
            safe_path(item.orig_filename)
            mode = item.external_attr >> 16
            if (item.orig_filename != item.filename or item.is_dir() or item.flag_bits & 1
                    or stat.S_IFMT(mode) not in (0, stat.S_IFREG) or mode & 0o7000
                    or item.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)):
                raise ValueError('Invalid source input archive entry')
        manifest_entry = archive.getinfo('manifest.json')
        if manifest_entry.file_size > 8 * 1024**2:
            raise ValueError('Source input manifest exceeds its bound')
        manifest = json.loads(archive.read(manifest_entry))
        if (manifest.get('schema') != 1 or manifest.get('target') != target
                or manifest.get('manager_source') != identity
                or manifest.get('application_sha256') != digest(application)
                or type(manifest.get('complete')) is not bool):
            raise ValueError('Source inputs differ from the accepted manager build')
        files = manifest['files']
        if set(files) | {'manifest.json'} != set(archive.namelist()) or 'manifest.json' in files:
            raise ValueError('Source input manifest does not cover the archive')
        required = {'manager/source.tar': expected,
                    'evidence/manager-provenance.json': digest(assets / 'manager-provenance.json'),
                    'evidence/manager-sbom.cdx.json': digest(assets / 'manager-sbom.cdx.json')}
        if any(files.get(name, {}).get('sha256') != hashed for name, hashed in required.items()):
            raise ValueError('Source inputs do not retain the accepted build evidence')
        total = 0
        for name, record in files.items():
            safe_path(name)
            member = archive.getinfo(name)
            if (set(record) != {'sha256', 'size'} or type(record['size']) is not int
                    or record['size'] < 0 or member.file_size != record['size']
                    or not isinstance(record['sha256'], str) or not re.fullmatch('[a-f0-9]{64}', record['sha256'])):
                raise ValueError('Invalid source input file record')
            total += record['size']
            if total > MAX_SOURCE:
                raise ValueError('Expanded source inputs exceed their bound')
            with archive.open(member) as stream:
                if hashlib.file_digest(stream, 'sha256').hexdigest() != record['sha256']:
                    raise ValueError('Source input file hash mismatch')
    return result
