import copy
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

from tuf.api.metadata import Metadata
from cryptography.exceptions import UnsupportedAlgorithm

from installer_tooling.common import keygen, sign, verify
from installer_tooling.root_signing import (
    CONTEXT,
    RootSigner,
    SCHEME,
    load_private,
    public_pem,
    require_production_algorithms,
)
from installer_tooling.tuf_repository import fetch_catalog
from tools.check_post_quantum import prepare

REPO = Path(__file__).resolve().parents[1]


class PostQuantumTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temporary = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.temporary.cleanup)
        cls.work = Path(cls.temporary.name) / 'fixture'
        cls.fixture = json.loads(prepare(cls.work).read_text())

    def test_signatures_contexts_encodings_thresholds_and_rotation(self):
        for item in self.fixture['cases']:
            with self.subTest(case=item['name']):
                valid = False
                try:
                    if item['kind'] == 'archive':
                        verify(item['envelope'], item['key'])
                    else:
                        envelope = Metadata.from_dict(copy.deepcopy(item['envelope']))
                        root = Metadata.from_dict(copy.deepcopy(item['root']))
                        root.signed.verify_delegate(
                            item['role'], envelope.signed_bytes, envelope.signatures
                        )
                    valid = True
                except (ValueError, TypeError) as error:
                    if item['valid']:
                        raise error
                except Exception:
                    if item['valid']:
                        raise
                self.assertEqual(valid, item['valid'])

    def test_python_tuf_refreshes_and_rotates(self):
        catalog, status, evidence = fetch_catalog(
            self.fixture['trust'], self.work / 'python-cache'
        )
        self.assertEqual(catalog['revision'], 1)
        self.assertEqual(status, 'verified-online')
        self.assertEqual(evidence['root_version'], 2)

    def test_production_rejects_wrong_role_algorithm(self):
        require_production_algorithms(self.fixture['trust'])
        for role in ('root', 'targets', 'snapshot', 'timestamp'):
            trust = copy.deepcopy(self.fixture['trust'])
            root = trust['root']['signed']
            keyid = root['roles'][role]['keyids'][0]
            root['keys'][keyid]['scheme'] = 'ed25519'
            with (
                self.subTest(role=role),
                self.assertRaisesRegex(ValueError, 'Production trust'),
            ):
                require_production_algorithms(trust)

    def test_root_private_encoding_round_trips_and_is_not_archival_key(self):
        path = self.work / 'keys/root-0.pem'
        signer = RootSigner(path)
        self.assertEqual(signer.public_key.scheme, SCHEME)
        self.assertEqual(
            public_pem(load_private(path).pubkey), signer.public_key.keyval['public']
        )
        with self.assertRaises((UnsupportedAlgorithm, ValueError)):
            sign({'role': 'archive'}, path)
        with self.assertRaisesRegex(ValueError, 'overwrite'):
            keygen(path, root=True)

    def test_slh_interoperates_with_openssl_when_available(self):
        openssl = shutil.which('openssl')
        if not openssl:
            self.skipTest('OpenSSL 3.5+ is an optional independent oracle')
        algorithms = subprocess.run(
            [openssl, 'list', '-signature-algorithms'], capture_output=True
        )
        if algorithms.returncode:
            self.skipTest('Optional OpenSSL algorithm listing unavailable: '
                          + algorithms.stderr.decode(errors='replace').strip())
        if b'SLH-DSA-SHA2-256s' not in algorithms.stdout:
            self.skipTest('OpenSSL lacks SLH-DSA')
        key = self.work / 'keys/root-0.pem'
        signer = RootSigner(key)
        message = self.work / 'openssl-message'
        public = self.work / 'openssl-public.pem'
        signature = self.work / 'openssl-signature'
        message.write_bytes(b'WPILib root interoperability')
        public.write_text(signer.public_key.keyval['public'])
        signature.write_bytes(
            bytes.fromhex(signer.sign(message.read_bytes()).signature)
        )
        options = [
            '-rawin',
            '-in',
            str(message),
            '-pkeyopt',
            'context-string:' + CONTEXT.decode(),
        ]
        subprocess.run(
            [
                openssl,
                'pkeyutl',
                '-verify',
                '-pubin',
                '-inkey',
                str(public),
                '-sigfile',
                str(signature),
                *options,
            ],
            check=True,
            capture_output=True,
        )
        subprocess.run(
            [
                openssl,
                'pkeyutl',
                '-sign',
                '-inkey',
                str(key),
                '-out',
                str(signature),
                *options,
            ],
            check=True,
            capture_output=True,
        )
        self.assertTrue(
            load_private(key).pubkey.verify_pure(
                message.read_bytes(), signature.read_bytes(), ctx=CONTEXT
            )
        )


class TufSourceTests(unittest.TestCase):
    def test_only_recorded_patch_changes_upstream_source(self):
        vendor = REPO / 'client/vendor/tuf'
        lock = json.loads((vendor / 'source-lock.json').read_text())
        with tempfile.TemporaryDirectory() as temporary:
            source = Path(temporary) / 'source'
            shutil.copytree(vendor / 'src', source)
            subprocess.run(
                ['git', '-c', 'core.autocrlf=false', 'apply', '--reverse', str(vendor / 'slh-dsa.patch')],
                cwd=source,
                check=True,
                capture_output=True,
            )
            actual = {
                p.relative_to(source)
                .as_posix(): hashlib.sha256(p.read_bytes())
                .hexdigest()
                for p in source.rglob('*.cs')
            }
            self.assertEqual(actual, lock['upstream_files'])
