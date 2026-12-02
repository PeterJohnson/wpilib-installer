"""Freeze a signed generation, then replicate dependencies before discovery heads.

The generation contains only public artifacts, hashes and baseline fingerprints.
It is durable retry input: publication never signs or rebuilds it. The caller must
hold the same destination writer lock during preparation and every retry.
"""
import json
import hashlib
from pathlib import Path
import re
import shutil
from urllib.request import Request, build_opener
from urllib.parse import quote

from .common import atomic_json, canonical, safe_path
from .publication_storage import Object, PublicationConflict, content_info, https_origin, NoRedirect, publication_key

HEADS = {'index.json', 'registry.json', 'index.html', 'tuf/metadata/timestamp.json'}


def replica_destinations(config, source):
    """Bind the origin pair to the client's explicitly trusted delivery mapping."""
    primary, backup = config['storage'], config['replica_storage']
    if primary.get('type', 's3') != 's3' or backup.get('type') != 'artifactory':
        raise ValueError('Replicated publication requires an S3/R2 primary and Artifactory backup')
    primary_url = https_origin(primary['public_url']) + '/'
    backup_url = https_origin(backup['public_url']) + '/'
    if not any(primary_url.startswith(mapping['primary'])
               and backup_url == mapping['backup'] + primary_url[len(mapping['primary']):]
               for mapping in source.get('transport_mirrors', [])):
        raise ValueError('Replica public URLs do not match the trusted client mapping')
    keys = [publication_key(value) for value in (primary, backup)]
    if keys[0] == keys[1]:
        raise ValueError('Replica storage destinations must be distinct')
    bootstrap = hashlib.sha256(canonical(source)).hexdigest()
    return [{'storage': key, 'public_url': url, 'bootstrap_sha256': bootstrap}
            for key, url in zip(keys, (primary_url, backup_url))]


def verify_public_generation(destinations, files):
    """Stream the exact public bytes from both approved URLs before head updates."""
    opener = build_opener(NoRedirect())
    for destination in destinations:
        for name, value in files.items():
            expected = content_info(value)
            request = Request(destination['public_url'] + quote(str(safe_path(name)), safe='/'), headers={'Cache-Control': 'no-cache'})
            with opener.open(request, timeout=120) as response:
                hasher, size = hashlib.sha256(), 0
                while chunk := response.read(1024 * 1024):
                    size += len(chunk)
                    if size > expected['size']:
                        raise ValueError('Public replica object exceeds its frozen length')
                    hasher.update(chunk)
                if {'size': size, 'sha256': hasher.hexdigest()} != expected:
                    raise ValueError('Public replica bytes differ from the frozen generation')
                if name.endswith('.html') and (response.headers.get_content_type() != 'text/html'
                        or response.headers.get_content_disposition() == 'attachment'):
                    raise ValueError('Public replica must serve HTML inline')


def fingerprint(value):
    return None if value is None else content_info(value.data)


class FrozenPublication:
    """Store adapter that stages all writes without modifying either destination."""
    def __init__(self, directory, primary, backup, destinations):
        self.directory = Path(directory)
        self.directory.mkdir(parents=True, exist_ok=False)
        (self.directory / 'objects').mkdir()
        self.stores = (primary, backup)
        self.plan = {'schema': 1, 'state': 'preparing', 'destinations': destinations,
                     'immutable': {}, 'heads': {}, 'observed': {}, 'observed_artifacts': {}}
        self._save()

    def _save(self):
        atomic_json(self.directory / 'generation.json', self.plan)

    def _blob(self, value):
        record = content_info(value)
        path = self.directory / 'objects' / record['sha256']
        if not path.exists():
            if isinstance(value, Path):
                shutil.copyfile(value, path)
            else:
                path.write_bytes(value)
        if content_info(path) != record:
            raise ValueError('Frozen publication bytes changed during preparation')
        return record

    def _staged(self, name):
        record = self.plan['immutable'].get(name) or self.plan['heads'].get(name, {}).get('content')
        if record is None:
            return None
        path = self.directory / 'objects' / record['sha256']
        if content_info(path) != record:
            raise ValueError('Frozen publication object changed')
        return Object(path.read_bytes(), record['sha256'])

    def _read(self, name, method):
        safe_path(name)
        staged = self._staged(name)
        if staged is not None:
            return staged
        values = [getattr(store, method)(name) for store in self.stores]
        records = [fingerprint(value) for value in values]
        if records[0] != records[1]:
            raise PublicationConflict('Replica history differs; resume its frozen generation before signing again')
        if method == 'get':
            observed = self.plan['observed']
            if name in observed and observed[name] != records[0]:
                raise PublicationConflict('Origin changed during generation preparation')
            observed[name] = records[0]
            self._save()
        return values[0]

    def get(self, name):
        return self._read(name, 'get')

    def reserved(self, name):
        return self._read(name, 'reserved')

    def artifact_info(self, name):
        safe_path(name)
        record = self.plan['immutable'].get(name)
        if record is not None:
            path = self.directory / 'objects' / record['sha256']
            if content_info(path) != record:
                raise ValueError('Frozen artifact changed')
            return record
        records = [store.artifact_info(name) for store in self.stores]
        if records[0] != records[1]:
            raise PublicationConflict('Replica artifact history differs')
        observed = self.plan['observed_artifacts']
        if name in observed and observed[name] != records[0]:
            raise PublicationConflict('Origin artifact changed during generation preparation')
        observed[name] = records[0]
        self._save()
        return records[0]

    def publish_immutable(self, files):
        if self.plan['state'] != 'preparing':
            raise ValueError('Generation is already sealed')
        for name, value in files.items():
            safe_path(name)
            if name in HEADS:
                raise ValueError('Discovery heads cannot be immutable artifacts')
            record = self._blob(value)
            existing = self.plan['immutable'].get(name)
            if existing is not None and existing != record:
                raise PublicationConflict('Immutable identity changed within a generation')
            self.plan['immutable'][name] = record
        self._save()

    def verify_immutable(self, files):
        for name, value in files.items():
            if self.plan['immutable'].get(name) != content_info(value):
                # An unchanged bundle may already be present at both destinations.
                for store in self.stores:
                    store.verify_immutable({name: value})
                self.publish_immutable({name: value})
            else:
                path = self.directory / 'objects' / self.plan['immutable'][name]['sha256']
                if content_info(path) != content_info(value):
                    raise ValueError('Frozen immutable object changed')

    def put(self, name, value, *, previous=None):
        if self.plan['state'] != 'preparing' or name not in HEADS or name in self.plan['heads']:
            raise ValueError('Invalid or repeated generation head')
        current = self.get(name)
        if (current.etag if current else None) != previous:
            raise PublicationConflict('Origin head changed during preparation')
        self.plan['heads'][name] = {'before': fingerprint(current), 'content': self._blob(value)}
        self._save()

    def seal(self, result):
        if self.plan['state'] != 'preparing':
            raise ValueError('Generation is already sealed')
        self.plan.update(state='ready', result=result)
        self._save()


def publish_generation(directory, stores, destinations, *, public_check=None):
    """Retry exact bytes after partial upload, head publication or lost response.

    An independently advanced head is never overwritten. No discovery head changes
    until immutable objects have been verified at both endpoints. A generation
    marked published is still rechecked on retry, not treated as proof by itself.
    """
    directory = Path(directory)
    plan = json.loads((directory / 'generation.json').read_text())
    if (plan.get('schema') != 1 or plan.get('state') not in ('ready', 'published')
            or plan.get('destinations') != destinations or len(stores) != 2):
        raise ValueError('Incomplete generation or changed publication destinations')

    def blob(record):
        if (set(record) != {'sha256', 'size'} or not isinstance(record['sha256'], str)
                or not re.fullmatch('[0-9a-f]{64}', record['sha256'])
                or type(record['size']) is not int or record['size'] < 0):
            raise ValueError('Invalid frozen object record')
        path = directory / 'objects' / record['sha256']
        if (path.is_symlink() or not path.is_file() or not path.resolve().is_relative_to(directory.resolve())
                or content_info(path) != record):
            raise ValueError('Frozen publication object is missing or corrupt')
        return path

    files = {str(safe_path(name)): blob(record) for name, record in plan['immutable'].items()}
    if HEADS.intersection(files) or not set(plan['heads']) <= HEADS:
        raise ValueError('Invalid frozen discovery heads')
    heads = {name: blob(head['content']).read_bytes() for name, head in plan['heads'].items()}
    for name in plan['observed']:
        safe_path(name)
    for name, record in plan.get('observed_artifacts', {}).items():
        safe_path(name)
        if record is not None and (set(record) != {'sha256', 'size'}
                or not isinstance(record['sha256'], str) or not re.fullmatch('[0-9a-f]{64}', record['sha256'])
                or type(record['size']) is not int or record['size'] < 0):
            raise ValueError('Invalid observed artifact record')

    def verify_baseline():
        for store in stores:
            for name, expected in plan.get('observed_artifacts', {}).items():
                if store.artifact_info(name) != expected:
                    raise PublicationConflict('Origin artifact changed; frozen generation cannot renew it')
            for name, expected in plan['observed'].items():
                actual = fingerprint(store.get(name))
                committed = plan['heads'].get(name, {}).get('content') or plan['immutable'].get(name)
                if actual != expected and (committed is None or actual != committed):
                    raise PublicationConflict('Origin advanced or changed; frozen generation cannot overwrite it')

    verify_baseline()
    # Each backend already supports identical immutable retries and collision
    # rejection. A crash here preserves old heads and the complete retry input.
    for store in stores:
        if files:
            store.publish_immutable(files)
        store.verify_immutable(files)
    if public_check is not None:
        public_check(files)
    verify_baseline()
    for name, data in heads.items():
        for store in stores:
            current = store.get(name)
            if current is not None and current.data == data:
                continue
            if fingerprint(current) != plan['heads'][name]['before']:
                raise PublicationConflict('Origin head changed before commit')
            # Artifactory deliberately permits only one head write per verified
            # promotion. Re-establish that proof for each head, including retries.
            if hasattr(store, 'promoted') and not store.promoted:
                store.publish_immutable(files)
            try:
                store.put(name, data, previous=current.etag if current else None)
            except Exception:
                committed = store.get(name)
                if committed is None or committed.data != data:
                    raise
            committed = store.get(name)
            if committed is None or committed.data != data:
                raise ValueError('Published head differs from the frozen generation')
    # Check both again before reporting success, including an ambiguous retry.
    for store in stores:
        for name, data in heads.items():
            current = store.get(name)
            if current is None or current.data != data:
                raise PublicationConflict('Replica head changed before final verification')
    if public_check is not None:
        public_check(heads)
    plan['state'] = 'published'
    atomic_json(directory / 'generation.json', plan)
    return plan['result']
