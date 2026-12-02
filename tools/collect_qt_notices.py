"""Retain original notices from the Qt modules used by the pinned IFW build.

This records source-distribution attribution, including optional/test inputs. It
does not claim every listed component is linked into the delivered worker.
"""
import argparse
import hashlib
import json
from pathlib import Path, PurePosixPath
import posixpath
import re
import shutil
import tarfile
import tempfile

REPO = Path(__file__).resolve().parents[1]
MODULES = ('qtbase', 'qtsvg', 'qtdeclarative', 'qttools', 'qttranslations', 'qt5compat')
NOTICE = re.compile(r'(^|[-_.])(license|licence|notice|copying|copyright)([-_.]|$)', re.I)


def safe_path(name):
    if (not name or name.startswith('/') or '\\' in name or ':' in name
            or any(part in ('', '.', '..') for part in name.split('/'))):
        raise ValueError('Unsafe Qt notice path')
    return name


def replace_tree(output, contents, inventory):
    output = Path(output)
    if output.is_symlink():
        raise ValueError('Qt notice destination must not be a symlink')
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='.qt-notices-', dir=output.parent) as temporary:
        staged = Path(temporary) / 'notices'; staged.mkdir()
        for name, data in contents.items():
            path = staged / name; path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
        (staged / 'inventory.json').write_text(json.dumps(inventory, indent=2) + '\n', encoding='utf-8')
        if output.exists():
            shutil.rmtree(output)
        staged.replace(output)


def prepare(source, output, qt):
    """Development-only regeneration from the full hash-pinned Qt source tarball."""
    contents, attributions = {}, {}
    with Path(source).open('rb') as stream:
        if hashlib.file_digest(stream, 'sha256').hexdigest() != qt['source_archive']['sha256']:
            raise ValueError('Qt source archive hash mismatch')
        stream.seek(0)
        with tarfile.open(fileobj=stream, mode='r|*') as archive:
            for member in archive:
                parts = member.name.split('/')
                if len(parts) < 3 or parts[1] not in MODULES:
                    continue
                name = safe_path('/'.join(parts[1:]))
                if not (parts[-1] == 'qt_attribution.json' or 'LICENSES' in parts[2:]
                        or NOTICE.search(parts[-1])) or member.isdir():
                    continue
                if not member.isfile() or member.size > 8 * 1024 * 1024 or name in contents:
                    raise ValueError('Invalid Qt source notice entry: ' + name)
                data = archive.extractfile(member).read()
                contents[name] = data
                if len(contents) > 2000 or sum(map(len, contents.values())) > 32 * 1024 * 1024:
                    raise ValueError('Qt source notice inventory exceeds bounds')
                if parts[-1] == 'qt_attribution.json':
                    # Some upstream attribution strings contain literal control
                    # characters. Preserve the original bytes and parse their text.
                    value = json.loads(data, strict=False)
                    attributions[name] = value if isinstance(value, list) else [value]
    if not contents or {name.split('/')[0] for name in contents} != set(MODULES):
        raise ValueError('Missing Qt module notice sources')
    for name, values in attributions.items():
        for entry in values:
            if entry.get('LicenseFile'):
                license_path = safe_path(posixpath.normpath(str(PurePosixPath(name).parent / entry['LicenseFile'])))
                if license_path not in contents:
                    raise ValueError('Declared Qt license was not collected: ' + license_path)
    inventory = {'schema': 1, 'qt': qt, 'modules': list(MODULES), 'complete': False,
                 'scope': 'Original source notices and attribution for IFW Qt modules; includes optional, tool and test code',
                 'limitations': ['Source attribution does not establish which optional components were linked',
                                 'Supplier build modifications and source/relinking coverage require separate review'],
                 'attributions': attributions,
                 'files': {name: hashlib.sha256(data).hexdigest() for name, data in sorted(contents.items())}}
    replace_tree(output, contents, inventory)
    return inventory


def collect(ifw_inventory, output, *, notices=REPO / 'client/vendor/qt-notices'):
    notices = Path(notices)
    inventory = json.loads((notices / 'inventory.json').read_bytes())
    if (inventory.get('schema') != 1 or inventory.get('qt') != ifw_inventory['qt']
            or inventory['qt']['version'] != ifw_inventory['reported_qt_version']
            or inventory.get('modules') != list(MODULES) or not inventory.get('files')):
        raise ValueError('Qt worker differs from the reviewed source notices')
    contents = {}
    for name, expected in inventory['files'].items():
        name = safe_path(name)
        path = notices / name
        if path.is_symlink() or not path.is_file() or path.stat().st_size > 8 * 1024 * 1024:
            raise ValueError('Invalid Qt source notice file')
        data = path.read_bytes()
        if hashlib.sha256(data).hexdigest() != expected:
            raise ValueError('Qt source notice hash mismatch: ' + name)
        contents[name] = data
    replace_tree(output, contents, inventory)
    return inventory


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    lock = json.loads((REPO / 'client/vendor/ifw-notices/source-lock.json').read_bytes())
    result = prepare(args.source, args.output, lock['qt'])
    print(json.dumps({'files': len(result['files']), 'attribution_files': len(result['attributions'])}))
