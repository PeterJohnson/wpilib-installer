"""Prepare initial public deployment files and private keys without publishing.

Run once on a trusted administration machine. Root keys stay offline. The output
is deliberately separate from the checkout; only public/ is suitable for Git.
"""

import argparse
import json
from pathlib import Path
import re

from .archival import INDEFINITE_POLICY
from .common import atomic_json, keygen
from .coordinated_release import definition, RUNNERS
from .publication_storage import https_origin
from .registry import validate_registry
from .registry_updates import validate_source
from .tuf_repository import create_root

PRIMARY = 'https://packages.wpilib.org/installer/'
BACKUP = 'https://frcmaven.wpi.edu/installer/'
MIRRORS = [{'primary': PRIMARY, 'backup': BACKUP}]


def provision(
    root,
    manifest,
    output,
    *,
    r2_endpoint,
    staging_repository,
    bundle_version,
    version=None,
    bucket='wpilib1-enam',
):
    release, composition = definition(root, manifest)
    endpoint = https_origin(r2_endpoint)
    if (
        not re.fullmatch(r'[A-Za-z][A-Za-z0-9._-]*', staging_repository)
        or staging_repository == 'installer'
    ):
        raise ValueError('Supply a distinct existing Artifactory staging repository')
    if not re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+', bundle_version):
        raise ValueError('Supply a numeric three-part macOS bundle version')
    version = version or composition['release'].removeprefix('v')
    if not re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?', version):
        raise ValueError('Invalid manager release version')
    output = Path(output).resolve()
    output.mkdir(parents=True, exist_ok=False, mode=0o700)
    private, public = output / 'private', output / 'public'
    private.mkdir(mode=0o700)
    secrets, roots = [], {}

    def key(authority, name, secret=None):
        directory = private / authority
        directory.mkdir(exist_ok=True, mode=0o700)
        path = directory / (name + '.pem')
        value = keygen(path)
        if secret:
            secrets.append(
                {
                    'environment': authority,
                    'name': secret,
                    'file': str(path.relative_to(output)),
                }
            )
        return value, path

    def authority(environment, prefix):
        keys = {}
        for role in ('root', 'targets', 'snapshot', 'timestamp'):
            secret = None if role == 'root' else prefix + role.upper() + '_KEY'
            _, path = key(environment, role, secret)
            keys[role] = [path]
        roots[environment] = create_root(keys)

    authority('registry-authority', 'REGISTRY_TUF_')
    registry_key, _ = key('registry-authority', 'archive', 'REGISTRY_SIGNING_KEY')
    authority('client-release', 'MANAGER_TUF_')
    bundle_key, _ = key('offline-bundles', 'bundle', 'BUNDLE_SIGNING_KEY')
    publisher_keys = {}
    for publisher in composition['publishers']:
        environment = 'publisher-' + publisher
        authority(environment, 'TUF_')
        publisher_keys[publisher], _ = key(
            environment, 'archive', 'PUBLISHER_SIGNING_KEY'
        )

    def trust(environment, identity, url):
        return {'repository_id': identity, 'url': url, 'root': roots[environment]}

    def destination(scope):
        return {
            'storage': {
                'type': 's3',
                'bucket': bucket,
                'prefix': 'installer/' + scope,
                'public_url': PRIMARY + scope,
                'endpoint_url': endpoint,
                'region': 'auto',
            },
            'replica_storage': {
                'type': 'artifactory',
                'api_url': 'https://frcmaven.wpi.edu/artifactory',
                'staging_repository': staging_repository,
                'release_repository': 'installer',
                'prefix': scope,
                'public_url': BACKUP + scope,
                'writer_repository': 'wpilibsuite/wpilib-installer',
            },
        }

    production = {
        'schema': 1,
        'kind': 'wpilib-production-release',
        'manifest': manifest,
        'version': version,
        'sequence': 1,
        'bundle_version': bundle_version,
        'initialize': True,
        'targets': {},
    }
    for target in RUNNERS:
        scope = '/'.join((composition['season'], release['channel'], target))
        identity = 'wpilib-' + scope.replace('/', '-')
        source_path = f'deployment/registries/{target}.json'
        registry_path = f'deployment/approved-registries/{target}.json'
        source = {
            'schema': 1,
            'kind': 'registry-source',
            'registry_id': identity,
            'season': composition['season'],
            'channel': release['channel'],
            'target': target,
            'minimum_revision': 1,
            'public_key': registry_key,
            'archive_policy': dict(INDEFINITE_POLICY),
            'wpilib_year_folder': composition['wpilib_year_folder'],
            'url': PRIMARY + scope + '/registry/registry.json',
            'tuf': trust(
                'registry-authority',
                identity + '-registry',
                PRIMARY + scope + '/registry/tuf',
            ),
            'client_updates': trust(
                'client-release',
                identity + '-manager',
                PRIMARY + scope + '/manager/tuf',
            ),
            'transport_mirrors': MIRRORS,
        }
        registry = {
            'schema': 1,
            'season': composition['season'],
            'channel': release['channel'],
            'target': target,
            'online_trust': 'tuf',
            'archive_policy': dict(INDEFINITE_POLICY),
            'bundle_public_key': bundle_key,
            'profiles': composition['profiles'],
            'repository_order': list(composition['publishers']),
            'repositories': {},
        }
        for publisher, components in composition['publishers'].items():
            location = scope + '/' + publisher
            registry['repositories'][publisher] = {
                'url': PRIMARY + location,
                'components': components,
                'public_key': publisher_keys[publisher],
                'tuf': trust(
                    'publisher-' + publisher,
                    identity + '-' + publisher,
                    PRIMARY + location + '/tuf',
                ),
            }
            config = {
                'source': source_path,
                'publisher': publisher,
                **destination(location),
            }
            atomic_json(
                public
                / release['targets'][target]['publishers'][publisher][
                    'publication_config'
                ],
                config,
            )
        editor_lock = (
            Path(root) / release['targets'][target]['recipes']['editor']['lock']
        )
        registry['repositories']['distribution']['external_origins'] = json.loads(
            editor_lock.read_text()
        )['external_origins']
        validate_registry(registry)
        validate_source(source)
        atomic_json(public / source_path, source)
        atomic_json(public / registry_path, registry)
        configs = {}
        for kind, suffix in [
            ('registry', '/registry'),
            ('bundle', ''),
            ('manager', '/manager'),
        ]:
            config_path = f'deployment/{kind}-publications/{target}.json'
            config = {'source': source_path, **destination(scope + suffix)}
            if kind == 'registry':
                config.update(
                    approved_registry=registry_path, valid_days=7, renew_before_days=3
                )
            if kind == 'manager':
                config['release'] = {'sequence': 1, 'version': version}
            atomic_json(public / config_path, config)
            configs[kind + '_config'] = config_path
        production['targets'][target] = {'source': source_path, **configs}
    atomic_json(public / 'deployment/production-release.json', production)
    atomic_json(private / 'secrets.json', secrets)
    (private / 'secrets.json').chmod(0o600)
    return public


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root', type=Path, default=Path('.'))
    parser.add_argument('--manifest', default='packaging/release.json')
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--r2-endpoint', required=True)
    parser.add_argument('--staging-repository', required=True)
    parser.add_argument('--bundle-version', required=True)
    parser.add_argument('--version')
    args = parser.parse_args()
    print(
        provision(
            args.root,
            args.manifest,
            args.output,
            r2_endpoint=args.r2_endpoint,
            staging_repository=args.staging_repository,
            bundle_version=args.bundle_version,
            version=args.version,
        )
    )


if __name__ == '__main__':
    main()
