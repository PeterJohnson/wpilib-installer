"""Reviewed independent dashboard release plans, owned by the installer repository."""

import argparse
import json
from pathlib import Path

from .common import atomic_json, digest, version
from .coordinated_release import RUNNERS, contained, pin, publication
from .dashboard_packages import package_release, RECIPES
from .sdk_packages import release_tar


def definition(root, manifest, publisher):
    plan = json.loads(contained(root, manifest).read_text())
    if (
        plan.get('schema') != 1
        or plan.get('kind') != 'wpilib-dashboard-release'
        or publisher not in RECIPES
        or plan['publisher'] != publisher
    ):
        raise ValueError('Dashboard release plan differs from the selected publisher')
    lock_path = contained(root, plan['lock'])
    locked = json.loads(lock_path.read_text())['publishers'][publisher]
    release = next(
        (entry for entry in locked['releases'] if entry['tag'] == plan['release']), None
    )
    if release is None or set(plan['targets']) != set(RUNNERS):
        raise ValueError(
            'Dashboard plan requires a locked release for all four targets'
        )
    for target, config in plan['targets'].items():
        pin(release['assets'][target])
        pin(release['license'])
        if type(config['revision']) is not int or config['revision'] < 1:
            raise ValueError('Dashboard revision must be a positive integer')
        contained(root, config['publication_config'])
    if plan.get('baseline'):
        baseline = next(
            (entry for entry in locked['releases'] if entry['tag'] == plan['baseline']),
            None,
        )
        if baseline is None or version(baseline['version']) >= version(
            release['version']
        ):
            raise ValueError('Dashboard baseline must be a locked older version')
        for target in RUNNERS:
            pin(baseline['assets'][target])
        pin(baseline['license'])
    return plan


def matrix(root, manifest, publisher, *, publish=False):
    plan = definition(root, manifest, publisher)
    if publish:
        for target, config in plan['targets'].items():
            publication(
                root,
                config['publication_config'],
                publisher,
                target,
                plan['season'],
                plan['channel'],
            )
    return {
        'include': [
            dict(
                target=target,
                runner=runner,
                publication_config=plan['targets'][target]['publication_config'],
            )
            for target, runner in RUNNERS.items()
        ]
    }


def prepare(root, manifest, publisher, target, output, cache):
    plan = definition(root, manifest, publisher)
    output = Path(output)
    if output.exists():
        raise ValueError('Dashboard release workspace must be new')
    package_scope = {k: plan[k] for k in ('season', 'channel')}
    spec = package_release(
        contained(root, plan['lock']),
        publisher,
        target,
        plan['release'],
        output / 'current',
        cache,
        revision=plan['targets'][target]['revision'],
        **package_scope,
    )
    atomic_json(
        spec.parent / 'release-inputs.json',
        {
            'manifest': plan,
            'manifest_sha256': digest(contained(root, manifest)),
            'lock_sha256': digest(contained(root, plan['lock'])),
        },
    )
    release_tar(spec, output / 'handoff/release.tar')
    if plan.get('baseline'):
        package_release(
            contained(root, plan['lock']),
            publisher,
            target,
            plan['baseline'],
            output / 'baseline',
            cache,
            revision=1,
            **package_scope,
        )
    return spec


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=('matrix', 'prepare'))
    parser.add_argument('--root', type=Path, default=Path('.'))
    parser.add_argument('--manifest', required=True)
    parser.add_argument('--publisher', choices=tuple(RECIPES), required=True)
    parser.add_argument(
        '--publish',
        action='store_true',
        help='Also require reviewed replicated publication configurations',
    )
    parser.add_argument('--target', choices=tuple(RUNNERS))
    parser.add_argument('--output', type=Path)
    parser.add_argument('--cache', type=Path, default=Path('build/upstream-cache'))
    args = parser.parse_args()
    if args.action == 'matrix':
        print(
            json.dumps(
                matrix(args.root, args.manifest, args.publisher, publish=args.publish)
            )
        )
    else:
        if not args.target or not args.output:
            parser.error('prepare requires --target and --output')
        print(
            prepare(
                args.root,
                args.manifest,
                args.publisher,
                args.target,
                args.output,
                args.cache,
            )
        )


if __name__ == '__main__':
    main()
