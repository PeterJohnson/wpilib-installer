import hashlib
import io
import json
from pathlib import Path
import tarfile
import tempfile
import unittest

from tools.collect_qt_notices import MODULES, collect, prepare


class QtNoticesTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(); self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.archive = self.root / 'qt.tar.xz'
        self.notices, self.output = self.root / 'source-notices', self.root / 'private-notices'
        self.members = {module + '/LICENSES/MIT.txt': b'Original MIT license\r\n' for module in MODULES}
        self.members['qtbase/src/example/EXAMPLE-LICENSE.txt'] = b'Original component license'
        self.members['qtbase/src/example/qt_attribution.json'] = json.dumps({
            'Id': 'example', 'Name': 'Example', 'LicenseFile': 'EXAMPLE-LICENSE.txt'}).encode()
        self.pack()

    def pack(self):
        with tarfile.open(self.archive, 'w:xz') as archive:
            for name, data in self.members.items():
                member = tarfile.TarInfo('qt-src/' + name); member.size = len(data)
                archive.addfile(member, io.BytesIO(data))
        self.qt = {'version': '6.9.3', 'source_archive': {'sha256': hashlib.sha256(self.archive.read_bytes()).hexdigest()}}

    def test_original_bytes_and_source_scope_survive_build_collection(self):
        result = prepare(self.archive, self.notices, self.qt)
        worker = {'qt': self.qt, 'reported_qt_version': '6.9.3'}
        self.assertEqual(collect(worker, self.output, notices=self.notices), result)
        self.assertFalse(result['complete'])
        for name, data in self.members.items():
            self.assertEqual((self.output / name).read_bytes(), data)
        self.assertEqual(result['attributions']['qtbase/src/example/qt_attribution.json'][0]['Id'], 'example')

    def test_changed_worker_or_notice_preserves_previous_output(self):
        prepare(self.archive, self.notices, self.qt)
        worker = {'qt': self.qt, 'reported_qt_version': '6.9.3'}
        collect(worker, self.output, notices=self.notices)
        previous = (self.output / 'inventory.json').read_bytes()
        with self.assertRaisesRegex(ValueError, 'worker differs'):
            collect(dict(worker, reported_qt_version='6.9.4'), self.output, notices=self.notices)
        (self.notices / 'qtbase/src/example/EXAMPLE-LICENSE.txt').write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'hash mismatch'):
            collect(worker, self.output, notices=self.notices)
        self.assertEqual((self.output / 'inventory.json').read_bytes(), previous)

    def test_wrong_source_hash_and_missing_declared_license_fail(self):
        with self.assertRaisesRegex(ValueError, 'archive hash'):
            prepare(self.archive, self.notices, dict(self.qt, source_archive={'sha256': '0' * 64}))
        del self.members['qtbase/src/example/EXAMPLE-LICENSE.txt']; self.pack()
        with self.assertRaisesRegex(ValueError, 'Declared Qt license'):
            prepare(self.archive, self.notices, self.qt)
        self.assertFalse(self.notices.exists())

    def test_unsafe_archive_names_fail_without_extraction(self):
        self.members['qtbase/../../LICENSE'] = b'outside'; self.pack()
        with self.assertRaisesRegex(ValueError, 'Unsafe Qt notice path'):
            prepare(self.archive, self.notices, self.qt)
        self.assertFalse(self.notices.exists())
