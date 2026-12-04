"""Native offline acceptance of the exact dashboard handoff that CI will publish."""
import argparse
import json
from pathlib import Path
import shutil

from installer_tooling.archival import INDEFINITE_POLICY
from installer_tooling.bundle_publication import paths, prepare_bundle, render_page
from installer_tooling.common import atomic_json, digest, keygen
from installer_tooling.offline_acceptance import check_candidate, host_target
from installer_tooling.publication_storage import Object
from installer_tooling.registry_updates import publish_registry
from installer_tooling.release_archive import extract
from installer_tooling.repository import publish
from installer_tooling.tuf_repository import demo_trust


def check(handoff, baseline, ifw, work, report):
    work = Path(work).resolve()
    if work.exists():
        raise ValueError('Dashboard acceptance workspace must be new')
    extract(handoff, work / 'current')
    spec_path = work / 'current/spec.json'
    spec = json.loads(spec_path.read_text())
    provenance = json.loads((spec_path.parent / 'release-inputs.json').read_text())
    if provenance['manifest'].get('baseline') and (baseline is None or not Path(baseline).is_file()):
        raise ValueError('Declared dashboard upgrade baseline is missing')
    publisher, target = spec['publisher'], spec['target']
    if target != host_target() or publisher not in ('elastic', 'advantagescope'):
        raise ValueError('Dashboard handoff must match this native runner')
    ids = [p['id'] for p in spec['packages']]
    if ids != ['org.wpilib.' + publisher]:
        raise ValueError('Dashboard handoff must contain its complete single-component catalog')
    keys, store, public = work / 'keys', work / 'store', work / 'public'
    url = (store / target / publisher).as_uri()
    registry = {'schema': 1, 'target': target, 'season': spec['season'], 'channel': spec['channel'],
                'online_trust': 'tuf', 'archive_policy': dict(INDEFINITE_POLICY),
                'profiles': {'tools': ids}, 'repository_order': [publisher],
                'bundle_public_key': keygen(keys / 'bundle.pem'), 'repositories': {publisher: {
                    'url': url, 'components': ids, 'public_key': keygen(keys / (publisher + '.pem')),
                    'tuf': demo_trust(keys / (publisher + '-tuf'), 'handoff-' + target + '-' + publisher, url + '/tuf')}}}
    source_url = (store / target / 'registry/registry.json').as_uri()
    source = {'schema': 1, 'kind': 'registry-source', 'registry_id': 'dashboard-handoff-' + target,
              'target': target, 'season': spec['season'], 'channel': spec['channel'], 'minimum_revision': 1,
              'archive_policy': dict(INDEFINITE_POLICY), 'url': source_url,
              'public_key': keygen(keys / 'registry.pem'),
              'tuf': demo_trust(keys / 'registry-tuf', 'handoff-registry-' + target, source_url.rsplit('/', 1)[0] + '/tuf')}
    atomic_json(work / 'registry-source.json', source)
    publish_registry(registry, source, keys / 'registry.pem', 1, store / target / 'registry')
    public.mkdir()

    class Origin:
        def get(self, name):
            path = public / name
            return Object(path.read_bytes(), 'local-handoff-test') if path.exists() else None

    specs = []
    if baseline and Path(baseline).is_file():
        shutil.copytree(Path(baseline).parent, work / 'baseline-input', symlinks=True)
        specs.append(work / 'baseline-input/spec.json')
    specs.append(spec_path)
    for revision, path in enumerate(specs, 1):
        data = json.loads(path.read_text())
        # Only disposable repository revision numbers change; payloads and
        # immutable package metadata remain exactly those in the handoff.
        data['revision'] = revision
        atomic_json(path, data)
        publish(path, store, keys / (publisher + '.pem'), registry, ifw)
        destination = work / ('candidate' if path == spec_path else 'baseline')
        plan = prepare_bundle(source, Origin(), keys / 'bundle.pem', work / 'cache', destination,
                              public.as_uri(), initialize=revision == 1)
        if path != spec_path:
            record = plan['current']
            publication = record['publication']['signed']
            dest = public / paths(publication)['bundle']
            dest.parent.mkdir(parents=True)
            shutil.copyfile(destination / 'current' / (publication['id'] + '.zip'), dest)
            (public / 'index.html').write_bytes(render_page({'current': record}))
    result = check_candidate(work / 'candidate', work / 'registry-source.json', ifw, work / 'native', report)
    atomic_json(work / 'handoff-acceptance.json', {'handoff_sha256': digest(handoff),
                'report_sha256': digest(report), 'target': target, 'publisher': publisher, 'status': result['status']})
    return result


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--handoff', type=Path, required=True)
    parser.add_argument('--baseline', type=Path)
    parser.add_argument('--ifw', type=Path, required=True)
    parser.add_argument('--work', type=Path, required=True)
    parser.add_argument('--report', type=Path, required=True)
    args = parser.parse_args()
    check(args.handoff, args.baseline, args.ifw, args.work, args.report)
