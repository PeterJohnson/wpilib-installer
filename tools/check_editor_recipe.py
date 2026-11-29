"""Real editor recipe and isolated Qt installation gate; not extension activation.

All upstream archives, extracted editor files and installed copies are temporary
and must never be uploaded as Actions artifacts. Only reports and the metadata
handoff are suitable for retention. Disposable trust here is not release trust.
"""
import argparse
import json
import shutil
from pathlib import Path
import tempfile

from installer_tooling.archival import INDEFINITE_POLICY
from installer_tooling.bundle_publication import prepare_bundle
from installer_tooling.common import atomic_json, keygen, digest
from installer_tooling.editor_packages import COMPONENT, definition, package_archive
from installer_tooling.external_assets import acquire
from installer_tooling.offline_acceptance import check_candidate, host_target
from installer_tooling.registry_updates import publish_registry
from installer_tooling.release_composition import compose
from installer_tooling.repository import publish
from installer_tooling.tuf_repository import demo_trust


def check(lock, release, legacy_config, ifw, report, client_work=None):
    target = host_target()
    _, recipe, _, _ = definition(lock, release, target)
    report = Path(report).resolve()
    report.unlink(missing_ok=True)
    if client_work is not None:
        client_work = Path(client_work).resolve()
        if client_work.exists() or client_work.is_relative_to(Path(__file__).resolve().parents[1]):
            raise ValueError('Client inputs require a new private directory outside the repository')
    with tempfile.TemporaryDirectory(prefix='wpilib-editor-acceptance-') as tmp:
        root = Path(tmp)
        descriptor = recipe['external_archive']
        archive = acquire(descriptor, {k: descriptor[k] for k in ('size', 'sha256')},
                          root / 'private-input', online=True)
        producer = package_archive(lock, release, target, archive, root / 'producer', revision=1,
                                   channel='editor-development')
        legacy = package_archive(lock, release, target, archive, root / 'legacy', revision=1,
                                 legacy_config=legacy_config, channel='editor-development')
        if json.loads(producer.read_text()) != json.loads(legacy.read_text()):
            raise ValueError('Legacy and producer editor packages differ')
        spec = compose([producer], root / 'release', [COMPONENT])
        # This fixture's complete distribution contains only the editor. A real
        # distribution feed must compose all of its JDK/Gradle/editor components.
        store = root / 'store'
        url = (store / target / 'distribution').as_uri()
        bundle_key, registry_key = root / 'keys/bundle.pem', root / 'keys/registry.pem'
        source_url = (store / target / 'registry/registry.json').as_uri()
        registry = {'schema': 1, 'target': target, 'season': '2027', 'channel': 'editor-development',
            'online_trust': 'tuf', 'archive_policy': dict(INDEFINITE_POLICY),
            'bundle_public_key': keygen(bundle_key), 'profiles': {'editor': [COMPONENT]},
            'repository_order': ['distribution'], 'repositories': {'distribution': {
                'url': url, 'components': [COMPONENT], 'minimum_revision': 1,
                'public_key': keygen(root / 'keys/distribution.pem'),
                'external_origins': json.loads(Path(lock).read_text())['external_origins'],
                'tuf': demo_trust(root / 'keys/distribution-tuf', 'editor-distribution-' + target, url + '/tuf')}}}
        source = {'kind': 'registry-source', 'schema': 1, 'registry_id': 'editor-acceptance-' + target,
            'target': target, 'season': registry['season'], 'channel': registry['channel'],
            'minimum_revision': 1, 'public_key': keygen(registry_key), 'url': source_url,
            'archive_policy': registry['archive_policy'],
            'tuf': demo_trust(root / 'keys/registry-tuf', 'editor-registry-' + target,
                             source_url.rsplit('/', 1)[0] + '/tuf')}
        source_path = root / 'registry-source.json'
        atomic_json(source_path, source)
        publish(spec, store, root / 'keys/distribution.pem', registry, ifw)
        publish_registry(registry, source, registry_key, 1, store / target / 'registry')

        class EmptyOrigin:
            def get(self, name):
                return None

        candidate = root / 'candidate'
        plan = prepare_bundle(source, EmptyOrigin(), bundle_key, root / 'assembly-cache',
                              candidate, (root / 'public').as_uri(), initialize=True)
        publication = plan['current']['publication']['signed']
        if len(publication['external_downloads']) != 1:
            raise ValueError('Real editor bundle lost its upstream archive prerequisite')
        result = check_candidate(candidate, source_path, ifw, root / 'native', report)
        if (result['inventory'] != {COMPONENT: release}
                or result['upgrade_mode'] != 'initial-reinstall'
                or 'native-executable' not in result['package_validation'][COMPONENT]['checks']):
            raise ValueError('Real editor recipe did not pass native initial installation and maintenance')
        if target.startswith('macos') and not result['package_validation'][COMPONENT]['native']['codesign_verified']:
            raise ValueError('Installed editor application signature was not verified')
        if client_work is not None:
            client_work.mkdir(parents=True)
            shutil.copyfile(source_path, client_work / 'registry-source.json')
            bundle = candidate / 'current' / (publication['id'] + '.zip')
            shutil.copyfile(bundle, client_work / 'bundle.zip')
            shutil.copyfile(archive, client_work / descriptor['download_name'])
            atomic_json(client_work / 'client-input.json', {
                'kind': 'real-editor-acceptance-input', 'schema': 1, 'target': target,
                'release': release, 'commit': json.loads(Path(lock).read_text())['versions'][release]['commit'],
                'recipe': recipe, 'bundle_sha256': digest(bundle), 'archive': descriptor['download_name']})
        # No second editor release is fabricated: both pinned legacy SDK releases
        # use this editor version. Extension/SDK upgrade tests are a separate gate.
        print(json.dumps({'target': target, 'status': result['status'], 'version': release,
                          'upgrade_mode': result['upgrade_mode'],
                          'package_validation': result['package_validation']}, indent=2))
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--lock', type=Path, default=Path('packaging/wpilib-editor-lock.json'))
    parser.add_argument('--release', default='1.134.0')
    parser.add_argument('--legacy-config', type=Path, default=Path('packaging/editor/legacy-v2027.0.0-alpha-8.json'))
    parser.add_argument('--ifw', type=Path, required=True)
    parser.add_argument('--report', type=Path, required=True)
    parser.add_argument('--client-work', type=Path, help='Export temporary inputs outside the repository for the C# manager gate')
    args = parser.parse_args()
    check(args.lock.resolve(), args.release, args.legacy_config.resolve(), args.ifw.resolve(), args.report, args.client_work)


if __name__ == '__main__':
    main()
