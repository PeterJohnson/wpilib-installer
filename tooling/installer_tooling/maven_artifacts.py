"""Cross-package Maven claims, authenticated by the normal signed file inventories."""
import re

from .payload import validate_ownership


def shareable(name, record):
    parts = name.split('/')
    if (len(parts) < 5 or parts[0] != 'maven'
            or any(p in ('.', '..') or not re.fullmatch(r'[A-Za-z0-9_.+-]+', p) for p in parts[1:])
            or not isinstance(record, dict) or record.get('type') != 'file'
            or record.get('executable') is not False or 'xattrs' in record):
        return False
    artifact, version, filename = parts[-3:]
    prefix = artifact + '-' + version
    return (filename.startswith((prefix + '.', prefix + '-'))
            or version.endswith('-SNAPSHOT') and (
                filename == 'maven-metadata.xml' or filename.startswith('maven-metadata.xml.')
                or re.match(re.escape(artifact + '-' + version[:-9]) + r'-\d{8}\.\d{6}-\d+[.-]', filename) is not None))


def validate_claims(packages):
    claims = {}
    for package in packages:
        local = set()
        for name in package['owned_files']:
            folded = name.casefold()
            if folded in local:
                raise ValueError('Duplicate package file claim: ' + name)
            local.add(folded)
            record = package.get('file_records', {}).get(name)
            if folded in claims:
                previous_name, previous_record = claims[folded]
                if previous_name != name or not shareable(name, record) or previous_record != record:
                    raise ValueError('Conflicting ownership or Maven artifact content: ' + name)
            else:
                claims[folded] = name, record
    validate_ownership(name for name, record in claims.values())
