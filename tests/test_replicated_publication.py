import copy
import json
import io
import os
from pathlib import Path
import tempfile
import unittest
from email.message import Message
from unittest.mock import patch

from installer_tooling.publication_storage import PublicationConflict
from installer_tooling.replicated_publication import (FrozenPublication, publish_generation,
    replica_destinations, verify_public_generation)
from installer_tooling.tuf_repository import ROLES, demo_trust, origin_state, publish_catalog
from tests.test_ci_publication import MemoryStore


class ReplicatedPublicationTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.stores = [MemoryStore(), MemoryStore()]
        self.destinations = ['primary-identity', 'backup-identity']
        self.generation = self.root / 'generation'

    def prepare(self):
        frozen = FrozenPublication(self.generation, *self.stores, self.destinations)
        frozen.publish_immutable({'releases/1/payload.bin': b'payload'})
        frozen.verify_immutable({'releases/1/payload.bin': b'payload'})
        frozen.put('index.json', b'{"revision":1}')
        frozen.seal({'status': 'published', 'revision': 1})
        return frozen

    def publish(self):
        return publish_generation(self.generation, self.stores, self.destinations)

    def test_prepare_does_not_write_and_both_payloads_precede_any_head(self):
        self.prepare()
        self.assertTrue(all(not store.writes for store in self.stores))
        events = []
        for i, store in enumerate(self.stores):
            store.before_put = lambda name, i=i: events.append((i, name))
        self.assertEqual(self.publish()['revision'], 1)
        self.assertEqual(events[:2], [(0, 'releases/1/payload.bin'), (1, 'releases/1/payload.bin')])
        self.assertEqual(self.stores[0].objects, self.stores[1].objects)

    def test_interrupted_immutable_upload_keeps_heads_and_retries_exact_bytes(self):
        self.prepare()
        original = (self.generation / 'generation.json').read_bytes()
        with patch.object(self.stores[1], 'publish_immutable', side_effect=OSError('offline')):
            with self.assertRaises(OSError):
                self.publish()
        self.assertTrue(all(store.get('index.json') is None for store in self.stores))
        self.assertEqual((self.generation / 'generation.json').read_bytes(), original)
        self.publish()
        self.assertEqual(self.stores[0].objects, self.stores[1].objects)

    def test_partial_head_commit_is_recoverable_without_signing(self):
        self.prepare()
        original_put = self.stores[1].put
        def unavailable(name, value, **kwargs):
            if name == 'index.json':
                raise OSError('backup offline')
            return original_put(name, value, **kwargs)
        with patch.object(self.stores[1], 'put', side_effect=unavailable):
            with self.assertRaises(OSError):
                self.publish()
        self.assertIsNotNone(self.stores[0].get('index.json'))
        self.assertIsNone(self.stores[1].get('index.json'))
        self.publish()
        self.assertEqual(self.stores[0].objects, self.stores[1].objects)
        # A successful generation remains safe to replay, without advancing a head.
        writes = [list(store.writes) for store in self.stores]
        self.publish()
        self.assertEqual([store.writes for store in self.stores], writes)

    def test_lost_success_response_is_verified(self):
        self.prepare()
        original_put = self.stores[0].put
        def lost_response(name, value, **kwargs):
            original_put(name, value, **kwargs)
            if name == 'index.json':
                raise OSError('lost response')
        with patch.object(self.stores[0], 'put', side_effect=lost_response):
            self.publish()
        self.assertEqual(self.stores[0].objects, self.stores[1].objects)

    def test_changed_head_is_never_overwritten(self):
        self.prepare()
        self.stores[1].seed('index.json', b'{"revision":2}')
        before = copy.deepcopy(self.stores[1].objects)
        with self.assertRaises(PublicationConflict):
            self.publish()
        self.assertEqual(self.stores[1].objects, before)
        self.assertFalse(self.stores[0].writes)

    def test_conflicting_immutable_or_failed_verification_cannot_advance_heads(self):
        self.prepare()
        self.stores[1].seed('releases/1/payload.bin', b'corrupt')
        with self.assertRaises(PublicationConflict):
            self.publish()
        self.assertTrue(all(store.get('index.json') is None for store in self.stores))
        self.stores[1].objects.clear()
        with patch.object(self.stores[1], 'verify_immutable', side_effect=ValueError('corrupt')):
            with self.assertRaises(ValueError):
                self.publish()
        self.assertTrue(all(store.get('index.json') is None for store in self.stores))

    def test_corrupt_frozen_bytes_changed_destinations_and_incomplete_generation_rejected(self):
        frozen = self.prepare()
        with self.assertRaises(ValueError):
            publish_generation(self.generation, self.stores, ['other', 'backup-identity'])
        record = frozen.plan['immutable']['releases/1/payload.bin']
        blob = self.generation / 'objects' / record['sha256']
        blob.write_bytes(b'corrupt')
        with self.assertRaises(ValueError):
            self.publish()
        frozen.plan['state'] = 'preparing'
        frozen._save()
        with self.assertRaises(ValueError):
            self.publish()
        self.assertTrue(all(not store.writes for store in self.stores))

    def test_divergent_history_requires_retry_before_any_new_signing(self):
        self.stores[0].seed('index.json', b'old')
        frozen = FrozenPublication(self.generation, *self.stores, self.destinations)
        with self.assertRaises(PublicationConflict):
            frozen.get('index.json')
        self.stores[1].seed('index.json', b'old')
        head = frozen.get('index.json')
        self.stores[0].seed('index.json', b'new')
        self.stores[1].seed('index.json', b'new')
        with self.assertRaises(PublicationConflict):
            frozen.put('index.json', b'candidate', previous=head.etag)

    def test_real_tuf_release_and_renewal_preserve_identical_signed_history(self):
        trust = demo_trust(self.root / 'keys', 'replica-test', 'https://packages.wpilib.org/installer/test/tuf')
        keys = {role: [self.root / 'keys' / (role + '.pem')] for role in ROLES}
        frozen = FrozenPublication(self.generation, *self.stores, self.destinations)
        first = publish_catalog(frozen, trust, keys, {'revision': 1}, initialize=True)
        frozen.seal(first)
        self.publish()
        history = dict(self.stores[0].objects)
        second_path = self.root / 'renewal'
        renewal = FrozenPublication(second_path, *self.stores, self.destinations)
        result = publish_catalog(renewal, trust, keys)
        self.assertEqual(result['tuf_revision'], 2)
        renewal.seal(result)
        # Retry needs only public signed bytes; private keys are not consulted.
        with patch('installer_tooling.tuf_repository.signer', side_effect=AssertionError('signed again')):
            publish_generation(second_path, self.stores, self.destinations)
        self.assertEqual(self.stores[0].objects, self.stores[1].objects)
        for name, value in history.items():
            if name != 'tuf/metadata/timestamp.json':
                self.assertEqual(self.stores[0].get(name), value)
        for store in self.stores:
            self.assertEqual(origin_state(store, trust)[3], {'revision': 1})
        from installer_tooling.common import canonical, keygen
        from installer_tooling.tuf_repository import create_root
        new_key = self.root / 'new-root.pem'
        keygen(new_key)
        root_keys = {**keys, 'root': [new_key], 'old_root': [self.root / 'keys/root.pem']}
        rotated = create_root(root_keys, version=2, previous=trust['root'])
        rotation_path = self.root / 'rotation'
        rotation = FrozenPublication(rotation_path, *self.stores, self.destinations)
        rotation.publish_immutable({'tuf/metadata/2.root.json': canonical(rotated)})
        rotation.seal(publish_catalog(rotation, trust, keys))
        publish_generation(rotation_path, self.stores, self.destinations)
        self.assertEqual(self.stores[0].objects, self.stores[1].objects)
        for store in self.stores:
            self.assertEqual(origin_state(store, trust)[0].signed.version, 2)

    def test_public_delivery_verification_failure_preserves_both_heads(self):
        self.prepare()
        def corrupt(_):
            raise ValueError('public object differs')
        with self.assertRaises(ValueError):
            publish_generation(self.generation, self.stores, self.destinations, public_check=corrupt)
        self.assertTrue(all(store.get('index.json') is None for store in self.stores))

    def config(self):
        return {'source': 'source.json', 'storage': {
            'type': 's3', 'bucket': 'public', 'prefix': 'installer/test',
            'public_url': 'https://packages.wpilib.org/installer/test'},
            'replica_storage': {'type': 'artifactory', 'api_url': 'https://frcmaven.wpi.edu/artifactory',
                'release_repository': 'installer', 'prefix': 'test',
                'public_url': 'https://frcmaven.wpi.edu/installer/test'}}

    def source(self):
        from installer_tooling.common import keygen
        return {'kind': 'registry-source', 'schema': 1, 'registry_id': 'test', 'target': 'linux-x64',
                'season': '2027', 'channel': 'stable',
                'url': 'https://packages.wpilib.org/installer/test/registry.json',
                'public_key': keygen(self.root / 'archive.pem'),
                'archive_policy': {'name': 'wpilib-archive-v2', 'lifetime': 'indefinite'},
                'tuf': demo_trust(self.root / 'trust', 'test', 'https://packages.wpilib.org/installer/test/tuf'),
                'transport_mirrors': [{'primary': 'https://packages.wpilib.org/installer/',
                                       'backup': 'https://frcmaven.wpi.edu/installer/'}]}

    def test_configuration_must_match_client_trust_and_distinct_storage(self):
        config, source = self.config(), self.source()
        self.assertEqual(len(replica_destinations(config, source)), 2)
        for url in ('https://unapproved.example/installer/test',
                    'https://frcmaven.wpi.edu/installer/different', 'http://frcmaven.wpi.edu/installer/test'):
            changed = copy.deepcopy(config)
            changed['replica_storage']['public_url'] = url
            with self.assertRaises(ValueError):
                replica_destinations(changed, source)
        with self.assertRaises(ValueError):
            replica_destinations(config, dict(source, transport_mirrors=[]))
        self.assertNotEqual(replica_destinations(config, source),
                            replica_destinations(config, dict(source, minimum_revision=5)))

    def test_cli_resume_uses_frozen_generation_without_private_signing_keys(self):
        from installer_tooling.ci_publication import main
        config, source = self.config(), self.source()
        self.destinations = replica_destinations(config, source)
        self.prepare()
        (self.root / 'config.json').write_text(json.dumps(config))
        (self.root / 'source.json').write_text(json.dumps(source))
        report = self.root / 'result.json'
        with patch('sys.argv', ['ci_publication', 'resume', '--root', str(self.root), '--config', 'config.json',
                               '--generation', str(self.generation), '--output', str(report)]), \
                patch('installer_tooling.ci_publication.storage_from_config', side_effect=self.stores) as factory, \
                patch('installer_tooling.replicated_publication.verify_public_generation') as public, \
                patch('installer_tooling.ci_publication.secret_key', side_effect=AssertionError('private signing key accessed')), \
                patch.dict(os.environ, {}, clear=True), patch('sys.stdout', new_callable=io.StringIO):
            main()
        self.assertEqual(json.loads(report.read_text())['status'], 'published')
        self.assertEqual(factory.call_args_list[1].kwargs['serialization_key'], self.destinations[0]['storage'])
        self.assertEqual(public.call_count, 2)
        self.assertEqual(self.stores[0].objects, self.stores[1].objects)

    def test_public_delivery_compares_bytes_not_only_content_length(self):
        class Response(io.BytesIO):
            def __init__(self, data):
                super().__init__(data)
                self.headers = Message()
                self.headers['Content-Type'] = 'application/octet-stream'
        destinations = [{'public_url': 'https://packages.wpilib.org/installer/'}]
        with patch('installer_tooling.replicated_publication.build_opener') as opener:
            opener.return_value.open.return_value = Response(b'altered')
            with self.assertRaises(ValueError):
                verify_public_generation(destinations, {'payload.bin': b'correct'})
            opener.return_value.open.return_value = Response(b'correct')
            verify_public_generation(destinations, {'payload.bin': b'correct'})


if __name__ == '__main__':
    unittest.main()
