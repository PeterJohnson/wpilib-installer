"""Prepare pinned producer handoffs and matching development installation media."""

import argparse
import json
from pathlib import Path

from installer_tooling.coordinated_release import contained, definition, prepare
from installer_tooling.external_assets import acquire
from installer_tooling.offline_acceptance import host_target
from prepare_first_release import publish_composed


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--manifest', required=True)
    parser.add_argument('--root', type=Path, default=Path('.'))
    parser.add_argument('--target', default=host_target())
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--cache', type=Path, required=True)
    parser.add_argument('--ifw', type=Path, default=Path('.tools/ifw'))
    parser.add_argument('--offline', action='store_true')
    parser.add_argument('--debugger-inputs', type=Path)
    args = parser.parse_args()
    manifest, config = definition(args.root, args.manifest)
    prepare(
        args.root,
        args.manifest,
        args.target,
        args.work,
        args.cache,
        offline=args.offline,
        debugger_inputs=args.debugger_inputs,
    )
    descriptor = json.loads((args.work / 'editor.json').read_text())
    editor = acquire(
        descriptor,
        {k: descriptor[k] for k in ('size', 'sha256')},
        args.cache,
        online=not args.offline,
    )
    # Disposable trust only. Production publisher jobs consume the handoffs,
    # never these development keys, bundles or repository metadata.
    editor_lock = contained(
        args.root, manifest['targets'][args.target]['recipes']['editor']['lock']
    )
    publish_composed(
        args,
        args.work.resolve(),
        config,
        editor,
        descriptor,
        external_origins=json.loads(editor_lock.read_text())['external_origins'],
    )


if __name__ == '__main__':
    main()
