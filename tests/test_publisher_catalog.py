"""Bounded TUF catalog references, independent manifest signatures and old formats."""
import copy
import json
from pathlib import Path
import tempfile
import unittest

from installer_tooling.common import canonical, keygen, sign
from installer_tooling.repository import catalog_releases, publisher_catalog, release_reference


class PublisherCatalogTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(); self.addCleanup(self.tmp.cleanup)
        self.key = Path(self.tmp.name) / 'publisher.pem'
        self.registry = {'schema': 1, 'target': 'linux-x64', 'season': '2027', 'channel': 'stable',
            'repositories': {'core': {'url': 'https://example.test/core', 'public_key': keygen(self.key),
                                    'components': ['org.wpilib.docs.cpp']}}}
        self.envelopes = [self.envelope(1), self.envelope(2)]
        self.objects = {f'releases/{r["signed"]["revision"]}/release.json': canonical(r) + b'\n' for r in self.envelopes}
        self.catalog = publisher_catalog(self.registry, 'core', self.envelopes)

    def envelope(self, revision, files=2):
        records = {f'documentation/page-{i:06d}.html': {'type': 'file', 'size': 10, 'sha256': 'a'*64,
                   'executable': False} for i in range(files)}
        return sign({'schema': 1, 'publisher': 'core', 'target': 'linux-x64', 'season': '2027',
            'channel': 'stable', 'revision': revision, 'packages': [{'id': 'org.wpilib.docs.cpp',
            'name': 'C++ API', 'version': str(revision), 'dependencies': {}, 'owned_files': list(records),
            'file_records': records}], 'files': {'Updates.xml': {'size': 10, 'sha256': 'b'*64}}}, self.key)

    def read(self, catalog=None):
        return catalog_releases(catalog or self.catalog, self.registry, 'core', read_release=self.objects.get)

    def test_exact_manifests_and_legacy_catalog(self):
        self.assertEqual(self.read(), self.envelopes)
        inline = self.catalog | {'schema': 1, 'releases': self.envelopes}
        self.assertEqual(self.read(inline), self.envelopes)
        self.registry['repositories']['core']['minimum_revision'] = 2
        self.assertEqual(self.read(), self.envelopes)  # Validate withdrawn history before selection.

    def test_large_retained_inventories_do_not_enlarge_the_catalog(self):
        releases = [self.envelope(1, 24000), self.envelope(2, 24000)]
        self.assertGreater(len(canonical(releases)), 8 * 1024 * 1024)
        catalog = publisher_catalog(self.registry, 'core', releases)
        self.assertLess(len(canonical(catalog)), 1024)
        data = {f'releases/{r["signed"]["revision"]}/release.json': canonical(r) + b'\n' for r in releases}
        self.assertEqual(catalog_releases(catalog, self.registry, 'core', read_release=data.get), releases)

    def test_hash_length_and_signature_each_required(self):
        original = self.objects['releases/2/release.json']
        for changed in (original + b'\n', b'X' + original[1:], None):
            self.objects['releases/2/release.json'] = changed
            with self.assertRaises(ValueError): self.read()
        invalid = copy.deepcopy(self.envelopes[1]); invalid['signature'] = self.envelopes[0]['signature']
        self.objects['releases/2/release.json'] = canonical(invalid) + b'\n'
        self.catalog['releases'][1] = release_reference(invalid)
        with self.assertRaisesRegex(ValueError, 'signature'): self.read()

    def test_bounds_and_history_rejected_before_fetch(self):
        for mutation in ({'revision': 0}, {'revision': '../2'},
                         {'manifest': {'size': 8*1024*1024+1, 'sha256': 'a'*64}},
                         {'manifest': {'size': 42, 'sha256': '../escape'}}):
            catalog = copy.deepcopy(self.catalog); catalog['releases'] = [catalog['releases'][0] | mutation]
            with self.assertRaises(ValueError):
                catalog_releases(catalog, self.registry, 'core', read_release=lambda _: self.fail('Invalid reference was fetched'))
        for rows in ([], [self.catalog['releases'][0]]*9, list(reversed(self.catalog['releases']))):
            with self.assertRaises(ValueError): self.read(self.catalog | {'releases': rows})

    def test_reference_revision_scope_and_publisher_cannot_be_substituted(self):
        for field, value in [('revision', 3), ('publisher', 'another'), ('season', '2028')]:
            altered = copy.deepcopy(self.envelopes[1]['signed']); altered[field] = value
            envelope = sign(altered, self.key)
            self.objects['releases/2/release.json'] = canonical(envelope) + b'\n'
            reference = release_reference(envelope); reference['revision'] = 2
            with self.assertRaises(ValueError):
                self.read(self.catalog | {'releases': [reference]})


if __name__ == '__main__': unittest.main()
