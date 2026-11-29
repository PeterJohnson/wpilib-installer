"""Pinned tool cache reuse must never bypass acquisition verification."""
import hashlib
import io
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from tools.bootstrap_ifw import acquire


class BuildCacheTests(unittest.TestCase):
    def test_reuses_verified_archive_and_repairs_corrupt_cache(self):
        data = b'pinned public Qt tool archive'
        lock = {'url': 'https://example.invalid/ifw.7z', 'sha256': hashlib.sha256(data).hexdigest()}
        with tempfile.TemporaryDirectory() as tmp:
            with patch('tools.bootstrap_ifw.urlopen', return_value=io.BytesIO(data)) as request:
                archive = acquire(lock, tmp)
                request.assert_called_once()
            with patch('tools.bootstrap_ifw.urlopen', side_effect=AssertionError('Unexpected download')):
                self.assertEqual(acquire(lock, tmp), archive)
            archive.write_bytes(b'corrupt cached tools')
            with patch('tools.bootstrap_ifw.urlopen', return_value=io.BytesIO(data)):
                self.assertEqual(acquire(lock, tmp).read_bytes(), data)

    def test_bad_download_never_enters_cache(self):
        lock = {'url': 'https://example.invalid/ifw.7z', 'sha256': 'a' * 64}
        with tempfile.TemporaryDirectory() as tmp:
            with patch('tools.bootstrap_ifw.urlopen', return_value=io.BytesIO(b'wrong')):
                with self.assertRaises(ValueError):
                    acquire(lock, tmp)
            self.assertEqual(list(Path(tmp).iterdir()), [])


if __name__ == '__main__':
    unittest.main()
