"""Compose recipe outputs into one complete, explicitly enumerated publisher release.

Recipes may own only part of a publisher's catalog. Publication still has one
writer and one complete component set; this handoff rejects missing components,
conflicting payload paths, duplicate IDs, or incompatible release coordinates.
"""
import argparse
import json
from pathlib import Path
import shutil
import tempfile

from .common import atomic_json, digest, safe_path
from .payload import inventory
from .repository import validate_packages
from .sdk_packages import release_tar

FIELDS = ('publisher', 'target', 'season', 'channel', 'revision', 'archive_format')


def compose(spec_paths, output, expected_components):
    paths = [Path(p).resolve() for p in spec_paths]
    expected = set(expected_components)
    output = Path(output).resolve()
    if not paths or not expected or output.exists() or any(output.is_relative_to(p.parent) for p in paths):
        raise ValueError('Composition requires inputs, expected components and a fresh external output')
    header, packages, sources, provenance = None, [], [], []
    for path in paths:
        spec = json.loads(path.read_text())
        coordinates = {key: spec[key] for key in FIELDS}
        if header is not None and header != coordinates:
            raise ValueError('Recipe release coordinates differ')
        header = coordinates
        provenance.append({'spec_sha256': digest(path), 'components': [p['id'] for p in spec['packages']]})
        for package in spec['packages']:
            if 'external_archive' in package:
                if any(field in package for field in ('payload', 'data_archive', 'macos_xattrs', 'macos_xattr_script')):
                    raise ValueError('External archive handoff must contain metadata only')
                payload, records = None, package['file_records']
            else:
                payload = path.parent / str(safe_path(package['payload']))
                if not payload.resolve().is_relative_to(path.parent):
                    raise ValueError('Recipe payload escapes its release directory')
                records = inventory(payload)
            packages.append(dict(package, file_records=records, owned_files=sorted(records)))
            sources.append((payload, path.parent))
    validate_packages(packages, expected)
    if {p['id'] for p in packages} != expected:
        raise ValueError('Recipe outputs do not contain the complete expected publisher catalog')
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='.compose-release-', dir=output.parent) as tmp:
        stage = Path(tmp) / 'release'
        stage.mkdir()
        composed = []
        for package, (payload, source_base) in zip(packages, sources):
            package = dict(package)
            if payload is not None:
                destination = stage / package['id']
                shutil.copytree(payload, destination, symlinks=True)
                if inventory(destination) != package['file_records']:
                    raise ValueError('Recipe payload changed during composition')
                package['payload'] = package['id']
            if 'data_archive' in package:
                from .data_archives import stage as stage_archive
                copied = stage_archive(package['data_archive'], source_base,
                                       package['file_records'], stage / 'archives' / package['id'])
                package['data_archive'] = dict(package['data_archive'], path=copied.relative_to(stage).as_posix())
            if payload is not None:
                package.pop('file_records')
            package.pop('owned_files')
            composed.append(package)
        atomic_json(stage / 'spec.json', header | {'packages': composed})
        atomic_json(stage / 'composition.json', {'schema': 1, 'inputs': provenance,
                                               'expected_components': sorted(expected)})
        stage.rename(output)
    return output / 'spec.json'


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--spec', type=Path, action='append', required=True)
    p.add_argument('--expected-component', action='append', required=True)
    p.add_argument('--output', type=Path, required=True)
    p.add_argument('--release-tar', type=Path)
    a = p.parse_args()
    spec = compose(a.spec, a.output, a.expected_component)
    if a.release_tar:
        release_tar(spec, a.release_tar)
    print(spec)


if __name__ == '__main__':
    main()
