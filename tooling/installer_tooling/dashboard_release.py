"""Reviewed independent dashboard release plans, owned by the installer repository."""
import argparse
import json
from pathlib import Path

from .common import atomic_json, digest, version
from .coordinated_release import RUNNERS, contained, pin, publication
from .dashboard_packages import package_release, RECIPES
from .sdk_packages import release_tar


def definition(root, manifest, publisher):
    value = json.loads(contained(root, manifest).read_text())
    if (value.get('schema') != 1 or value.get('kind') != 'wpilib-dashboard-release'
            or publisher not in RECIPES or value['publisher'] != publisher):
        raise ValueError('Dashboard release plan differs from the selected publisher')
    lock_path = contained(root, value['lock'])
    locked = json.loads(lock_path.read_text())['publishers'][publisher]
    selected = next((r for r in locked['releases'] if r['tag'] == value['release']), None)
    if selected is None or set(value['targets']) != set(RUNNERS):
        raise ValueError('Dashboard plan requires a locked release for all four targets')
    for target, config in value['targets'].items():
        pin(selected['assets'][target])
        pin(selected['license'])
        if type(config['revision']) is not int or config['revision'] < 1:
            raise ValueError('Dashboard revision must be a positive integer')
        contained(root, config['publication_config'])
    if value.get('baseline'):
        old = next((r for r in locked['releases'] if r['tag'] == value['baseline']), None)
        if old is None or version(old['version']) >= version(selected['version']):
            raise ValueError('Dashboard baseline must be a locked older version')
        for target in RUNNERS:
            pin(old['assets'][target])
        pin(old['license'])
    return value


def matrix(root, manifest, publisher, *, publish=False):
    value = definition(root, manifest, publisher)
    if publish:
        for target, config in value['targets'].items():
            publication(root, config['publication_config'], publisher, target, value['season'], value['channel'])
    return {'include': [dict(target=t, runner=r, publication_config=value['targets'][t]['publication_config'])
                        for t, r in RUNNERS.items()]}


def prepare(root, manifest, publisher, target, output, cache):
    value = definition(root, manifest, publisher)
    output = Path(output)
    if output.exists():
        raise ValueError('Dashboard release workspace must be new')
    kwargs = {k: value[k] for k in ('season', 'channel')}
    spec = package_release(contained(root, value['lock']), publisher, target, value['release'],
                           output / 'current', cache, revision=value['targets'][target]['revision'], **kwargs)
    atomic_json(spec.parent / 'release-inputs.json', {'manifest': value,
                'manifest_sha256': digest(contained(root, manifest)), 'lock_sha256': digest(contained(root, value['lock']))})
    release_tar(spec, output / 'handoff/release.tar')
    if value.get('baseline'):
        package_release(contained(root, value['lock']), publisher, target, value['baseline'],
                        output / 'baseline', cache, revision=1, **kwargs)
    return spec


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=('matrix', 'prepare'))
    parser.add_argument('--root', type=Path, default=Path('.'))
    parser.add_argument('--manifest', required=True)
    parser.add_argument('--publisher', choices=tuple(RECIPES), required=True)
    parser.add_argument('--publish', action='store_true', help='Also require reviewed replicated publication configurations')
    parser.add_argument('--target', choices=tuple(RUNNERS))
    parser.add_argument('--output', type=Path)
    parser.add_argument('--cache', type=Path, default=Path('build/upstream-cache'))
    args = parser.parse_args()
    if args.action == 'matrix':
        print(json.dumps(matrix(args.root, args.manifest, args.publisher, publish=args.publish)))
    else:
        if not args.target or not args.output:
            parser.error('prepare requires --target and --output')
        print(prepare(args.root, args.manifest, args.publisher, args.target, args.output, args.cache))


if __name__ == '__main__':
    main()
