import hashlib
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

from tools.debian_runtime_sources import inventory, owner


class DebianRuntimeSourcesTests(unittest.TestCase):
    def test_exact_binary_and_source_versions_are_distinct(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'libfixture.so'; path.write_bytes(b'actual shipped bytes')
            path = path.resolve()
            with patch('tools.debian_runtime_sources.query', side_effect=[
                f'libfixture1:amd64: {path}',
                'libfixture1:amd64\t1.2-3ubuntu4\tfixture\t1.2-3ubuntu4\tamd64',
            ]):
                value = inventory({'lib/libfixture.so': path})
            record = value['files']['lib/libfixture.so']
            self.assertEqual(record['binary_package'], 'libfixture1:amd64')
            self.assertEqual(record['source_package'], 'fixture')
            self.assertEqual(record['sha256'], hashlib.sha256(path.read_bytes()).hexdigest())
            self.assertFalse(value['source_delivery_complete'])

    def test_ambiguous_missing_and_incomplete_ownership_fail(self):
        with tempfile.NamedTemporaryFile() as file:
            path = Path(file.name).resolve()
            for answers in ([f'one: {path}\ntwo: {path}'],
                            [f'one: {path}', 'one\t1\t\t\tamd64'],
                            [subprocess.CalledProcessError(1, 'dpkg-query')]):
                with self.subTest(answers=answers), patch('tools.debian_runtime_sources.query', side_effect=answers):
                    with self.assertRaises(ValueError):
                        owner(path)

    def test_unsafe_or_empty_file_mapping_fails(self):
        for name in ('../outside', '/absolute', 'a\\b', 'a//b'):
            with self.subTest(name=name), self.assertRaises(ValueError):
                inventory({name: 'missing'})
        with self.assertRaises(ValueError):
            inventory({})
