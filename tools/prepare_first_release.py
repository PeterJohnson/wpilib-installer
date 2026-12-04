"""Build a complete real alpha-8 development catalog with disposable trust.

No production keys or endpoints are used. Input overrides are normalized recipe
outputs and undergo the same locked-byte validation as imported release inputs.
The Microsoft editor archive is retained separately, never placed in the bundle.
"""

import argparse
import json
from pathlib import Path
import shutil

from installer_tooling import (
    sdk_packages,
    cpp_packages,
    training_packages,
    native_tool_packages,
    documentation_packages,
    static_documentation,
    toolchain_packages,
    extension_packages,
    editor_packages,
    dashboard_packages,
    first_release,
)
from installer_tooling.archival import INDEFINITE_POLICY
from installer_tooling.bundle import assemble
from installer_tooling.common import atomic_json, digest, keygen
from installer_tooling.external_assets import acquire
from installer_tooling.offline_acceptance import host_target
from installer_tooling.registry_updates import publish_registry, refresh
from installer_tooling.repository import publish
from installer_tooling.tuf_repository import demo_trust

REPO = Path(__file__).resolve().parents[1]


def prepare(args):
    work = args.work.resolve()
    if work.exists():
        raise ValueError('First-release workspace must be new')
    config_path = REPO / 'packaging/first-release.json'
    config = first_release.definition(config_path)
    target, release = args.target, config['release']
    overrides = json.loads(args.inputs.read_text()) if args.inputs else {}
    if set(overrides) - {
        'sdk',
        'cpp',
        'training',
        'tools',
        'docs',
        'guide',
        'python',
        'extensions',
        'compiler',
        'editor',
    }:
        raise ValueError('Unknown normalized input override')
    work.mkdir(parents=True)
    fragments, owned_inputs = [], []

    def lock(name):
        return REPO / ('packaging/wpilib-' + name + '-lock.json')

    def normalized(name, importer):
        if name in overrides:
            return Path(overrides[name]).resolve()
        result = importer(work / 'inputs' / name)
        owned_inputs.append(result)
        return result

    def package(module, name, input_args):
        source = normalized(
            name,
            lambda output: module.import_legacy(
                *input_args, output, args.cache, offline=args.offline
            ),
        )
        spec = module.package_inputs(
            *input_args,
            source,
            work / 'fragments' / name,
            revision=1,
            season='2027',
            channel='release-development',
        )
        fragments.append(spec)

    sdk = normalized(
        'sdk',
        lambda output: sdk_packages.import_legacy(
            lock('sdk'), release, target, output, args.cache, offline=args.offline
        ),
    )
    for publisher in ('distribution', 'gradlerio', 'core'):
        fragments.append(
            sdk_packages.package_inputs(
                lock('sdk'),
                release,
                target,
                sdk,
                work / 'fragments' / ('sdk-' + publisher),
                publisher=publisher,
                revision=1,
                channel='release-development',
            )
        )
    package(cpp_packages, 'cpp', (lock('cpp'), release, target))
    package(training_packages, 'training', (lock('training'), release, target))
    package(native_tool_packages, 'tools', (lock('tools'), release, target))
    docs = normalized(
        'docs',
        lambda output: documentation_packages.import_legacy(
            lock('docs'), release, output, args.cache, offline=args.offline
        ),
    )
    fragments.append(
        documentation_packages.package_inputs(
            lock('docs'),
            release,
            target,
            docs,
            work / 'fragments/docs',
            revision=1,
            channel='release-development',
        )
    )
    for kind in static_documentation.KINDS:
        source = normalized(
            kind,
            lambda output: static_documentation.import_legacy(
                lock('static-docs'),
                release,
                kind,
                output,
                args.cache,
                offline=args.offline,
            ),
        )
        fragments.append(
            static_documentation.package_inputs(
                lock('static-docs'),
                release,
                kind,
                target,
                source,
                work / 'fragments' / kind,
                revision=1,
                channel='release-development',
            )
        )
    extensions = normalized(
        'extensions',
        lambda output: extension_packages.import_legacy(
            lock('extensions'),
            release,
            target,
            output,
            args.cache,
            offline=args.offline,
        ),
    )
    fragments.extend(
        extension_packages.package_inputs(
            lock('extensions'),
            release,
            target,
            extensions,
            work / 'fragments/extensions',
            revision=1,
            channel='release-development',
        ).values()
    )
    compiler_release = 'v2027-1-gdb2' if target == 'linux-x64' else 'v2027-1'
    compiler = normalized(
        'compiler',
        lambda output: toolchain_packages.normalize(
            lock('toolchain'),
            compiler_release,
            target,
            output,
            args.cache,
            offline=args.offline,
            debugger_inputs=args.debugger_inputs,
        ),
    )
    fragments.append(
        toolchain_packages.package_inputs(
            lock('toolchain'),
            compiler_release,
            target,
            compiler,
            work / 'fragments/compiler',
            revision=1,
            channel='release-development',
        )
    )
    _, editor_recipe, _, _ = editor_packages.definition(
        lock('editor'), config['editor_release'], target
    )
    descriptor = editor_recipe['external_archive']
    editor = acquire(
        descriptor,
        {key: descriptor[key] for key in ('size', 'sha256')},
        args.cache,
        local=Path(overrides['editor']) if 'editor' in overrides else None,
        online=not args.offline,
    )
    fragments.append(
        editor_packages.package_archive(
            lock('editor'),
            config['editor_release'],
            target,
            editor,
            work / 'fragments/editor',
            revision=1,
            channel='release-development',
        )
    )
    dashboard_lock = REPO / 'packaging/upstream-lock.json'
    for publisher, data in json.loads(dashboard_lock.read_text())['publishers'].items():
        # The dashboard importer rechecks the locked archive even on a cache hit.
        if args.offline:
            selected = data['releases'][-1]['assets'][target]
            if not (args.cache / selected['sha256']).is_file():
                raise ValueError('Offline dashboard archive is missing: ' + publisher)
        fragments.append(
            dashboard_packages.package_release(
                dashboard_lock,
                publisher,
                target,
                data['releases'][-1]['tag'],
                work / 'fragments' / publisher,
                args.cache,
                season='2027',
                channel='release-development',
                revision=1,
            )
        )
    for source in owned_inputs:
        shutil.rmtree(source)
    return finish(args, work, config, config_path, fragments, editor, descriptor)


def finish(args, work, config, config_path, fragments, editor, descriptor):
    target = args.target
    catalog = first_release.compose_release(config_path, fragments, work / 'composed')
    shutil.rmtree(work / 'fragments')
    shutil.copyfile(catalog, work / 'catalog.json')
    return publish_composed(args, work, config, editor, descriptor)


def publish_composed(args, work, config, editor, descriptor, *, external_origins=None):
    target = args.target
    catalog = json.loads((work / 'catalog.json').read_text())
    keys, store = work / 'keys', work / 'store'
    registry = {
        'schema': 1,
        'target': target,
        'season': catalog['season'],
        'channel': catalog['channel'],
        'online_trust': 'tuf',
        'archive_policy': dict(INDEFINITE_POLICY),
        'profiles': config['profiles'],
        'repository_order': list(config['publishers']),
        'repositories': {},
        'bundle_public_key': keygen(keys / 'bundle.pem'),
    }
    for publisher, components in config['publishers'].items():
        url = (store / target / publisher).as_uri()
        registry['repositories'][publisher] = {
            'url': url,
            'components': components,
            'public_key': keygen(keys / (publisher + '.pem')),
            'tuf': demo_trust(
                keys / (publisher + '-tuf'),
                'first-release-' + publisher + '-' + target,
                url + '/tuf',
            ),
        }
    registry['repositories']['distribution']['external_origins'] = (
        external_origins
        if external_origins is not None
        else json.loads((REPO / 'packaging/wpilib-editor-lock.json').read_text())[
            'external_origins'
        ]
    )
    source_url = (store / target / 'registry/registry.json').as_uri()
    source = {
        'schema': 1,
        'kind': 'registry-source',
        'registry_id': 'first-release-acceptance-' + target,
        'target': target,
        'season': registry['season'],
        'channel': registry['channel'],
        'minimum_revision': 1,
        'archive_policy': dict(INDEFINITE_POLICY),
        'public_key': keygen(keys / 'registry.pem'),
        'url': source_url,
        'wpilib_year_folder': config['wpilib_year_folder'],
        'tuf': demo_trust(
            keys / 'registry-tuf',
            'first-release-registry-' + target,
            source_url.rsplit('/', 1)[0] + '/tuf',
        ),
    }
    atomic_json(work / 'registry-source.json', source)
    for publisher in config['publishers']:
        print('Publishing', publisher, flush=True)
        spec = work / 'composed' / publisher / 'spec.json'
        publish(
            spec,
            store,
            keys / (publisher + '.pem'),
            registry,
            args.ifw,
            external_inputs=(
                {descriptor['sha256']: editor} if publisher == 'distribution' else None
            ),
        )
        shutil.rmtree(spec.parent)
    publish_registry(
        registry, source, keys / 'registry.pem', 1, store / target / 'registry'
    )
    return finish_bundle(work, editor, descriptor)


def finish_bundle(work, editor, descriptor):
    source = json.loads((work / 'registry-source.json').read_text())
    view = refresh(source, work / 'assembly-cache')
    bundle = assemble(
        view.registry,
        work / 'bundle',
        work / 'keys/bundle.pem',
        work / 'assembly-cache',
        registry_record=view.record,
        registry_evidence=view.tuf_evidence,
    )
    shutil.copyfile(editor, work / descriptor['download_name'])
    atomic_json(
        work / 'acceptance-input.json',
        {
            'schema': 1,
            'kind': 'first-release-acceptance-input',
            'bundle': str(bundle.relative_to(work)),
            'bundle_sha256': digest(bundle),
            'editor': descriptor,
            'target': source['target'],
            'catalog': 'catalog.json',
        },
    )
    shutil.rmtree(work / 'assembly-cache')
    print(work / 'registry-source.json', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--cache', type=Path, default=REPO / 'build/upstream-cache')
    parser.add_argument('--ifw', type=Path, default=REPO / '.tools/ifw')
    parser.add_argument('--target', choices=sdk_packages.TARGETS, default=host_target())
    parser.add_argument('--debugger-inputs', type=Path)
    parser.add_argument(
        '--inputs',
        type=Path,
        help='JSON map of already normalized, locked recipe inputs',
    )
    parser.add_argument(
        '--offline',
        action='store_true',
        help='Use cached recipe inputs and verify the original editor sidecar without fetching',
    )
    prepare(parser.parse_args())
