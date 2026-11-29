"""Installed payload checks shared by the mixed-catalog publication gate.

Owned bytes, modes and links are required for every component. Optional signed
entry points add structural checks appropriate to a native program or document;
functional SDK builds and application behavior have separate acceptance suites.
"""
from pathlib import Path

from .common import safe_path
from .dashboard_packages import binary_architectures, verify_app
from .payload import verify_installed


def owned_entry(root, package, name):
    relative = str(safe_path(name))
    if relative not in package['owned_files']:
        raise ValueError('Declared entry point is not owned by its component')
    root = Path(root).resolve()
    path = root / relative
    if not path.resolve().is_relative_to(root) or not path.is_file():
        raise ValueError('Declared entry point is missing or escapes its installation')
    return path


def verify_package(root, package, target):
    files = verify_installed(root, package)
    evidence = {'checks': ['owned-files'], 'files_verified': len(files)}
    upstream = package.get('upstream', {})
    if not isinstance(upstream, dict):
        raise ValueError('Upstream package metadata must be an object')
    if 'executable' in upstream:
        path = owned_entry(root, package, upstream['executable'])
        system, arch = target.split('-')
        actual_os, architectures = binary_architectures(path)
        if actual_os != system or arch not in architectures:
            raise ValueError(f'Upstream executable does not support {target}: {path}')
        # A compiler/CLI Mach-O need not live in an application bundle. Preserve
        # the stricter codesign verification for every declared .app container;
        # never search above the package-relative path into the installation root.
        in_app = any(parent.suffix == '.app' for parent in Path(upstream['executable']).parents)
        native = (verify_app(root, package, target) if system == 'macos' and in_app else
                  {'executable': upstream['executable'], 'architectures': sorted(architectures),
                   'codesign_verified': False})
        evidence.update(native=native)
        evidence['checks'].append('native-executable')
    if 'entry_point' in upstream:
        owned_entry(root, package, upstream['entry_point'])
        evidence.update(entry_point=upstream['entry_point'])
        evidence['checks'].append('entry-point')
    return files, evidence
