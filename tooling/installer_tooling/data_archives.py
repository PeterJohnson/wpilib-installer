"""Keep an upstream data archive byte-for-byte while Qt owns its extraction.

The normalized payload remains the inventory contract. A publisher cannot replace
that contract with a filename or digest: we inspect the copied archive and prove
that extracting it below the declared prefix produces exactly the same inventory.
"""
from pathlib import Path
import re
import shutil
import tempfile
import tarfile
import zipfile

from .common import digest, safe_path
from .payload import inventory
from .release_archive import extract


def stage(record, base, expected, destination, *, replacements=None):
    if not isinstance(record, dict) or set(record) != {'path', 'prefix', 'size', 'sha256'}:
        raise ValueError('Data archive requires path, prefix, size and sha256')
    prefix = str(safe_path(record['prefix']))
    # Qt substitutes @variables@ in operation arguments. A publisher-selected
    # prefix must be a literal relative directory, never another Qt variable.
    if not re.fullmatch(r'[A-Za-z0-9._/-]+', prefix):
        raise ValueError('Data archive prefix must be a literal directory')
    if (type(record['size']) is not int or record['size'] < 1
            or not isinstance(record['sha256'], str)
            or not re.fullmatch(r'[0-9a-f]{64}', record['sha256'])):
        raise ValueError('Invalid data archive length or digest')
    base = Path(base).resolve()
    source = base / str(safe_path(record['path']))
    if source.is_symlink() or not source.is_file() or not source.resolve().is_relative_to(base):
        raise ValueError('Data archive must be a regular file inside the release')
    suffix = '.tar.gz' if source.name.endswith('.tar.gz') else '.zip' if source.name.endswith('.zip') else None
    if suffix is None:
        raise ValueError('Data archive must be ZIP or tar.gz')
    destination = Path(destination)
    destination.mkdir(parents=True)
    archive = destination / ('upstream' + suffix)
    try:
        shutil.copyfile(source, archive)
        if archive.stat().st_size != record['size'] or digest(archive) != record['sha256']:
            raise ValueError('Data archive differs from its locked bytes')
        # The extension determines the Qt archive handler; reject disguised files.
        if suffix == '.zip' and (tarfile.is_tarfile(archive) or not zipfile.is_zipfile(archive)):
            raise ValueError('Data archive ZIP format mismatch')
        if suffix == '.tar.gz':
            with archive.open('rb') as stream:
                if stream.read(2) != b'\x1f\x8b':
                    raise ValueError('Data archive gzip format mismatch')
        with tempfile.TemporaryDirectory(prefix='ifw-data-archive-') as tmp:
            payload = Path(tmp) / 'payload'
            attributes = extract(archive, payload / prefix)
            if attributes:
                raise ValueError('Unchanged data archives do not yet support extended attributes')
            if replacements is not None:
                from .archive_replacements import apply
                apply(payload, replacements, prefix)
            actual = inventory(payload)
            if not actual or actual != expected:
                raise ValueError('Data archive extraction differs from the declared payload')
        return archive
    except Exception:
        shutil.rmtree(destination)
        raise
