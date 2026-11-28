import json
from pathlib import Path
import unittest
from unittest.mock import patch

from installer_tooling.dependencies import bounds, satisfies, qt_expressions
from installer_tooling.repository import Snapshot, select


class DependencyTests(unittest.TestCase):
    def test_shared_native_contract_vectors(self):
        vectors = json.loads((Path(__file__).parent / 'data/dependencies.json').read_text())
        for case in vectors['valid']:
            with self.subTest(case=case):
                self.assertEqual(satisfies(case['actual'], case['constraint']), case['satisfies'])
                self.assertEqual(qt_expressions({'org.example.runtime': case['constraint']}), case['qt'])
        for constraint in vectors['invalid']:
            with self.subTest(constraint=constraint), self.assertRaises(ValueError):
                bounds(constraint)

    def test_cross_publisher_selection_holds_back_incompatible_newer_runtime(self):
        def snapshot(name, revision, deps):
            package = {'id': 'org.example.' + name, 'version': f'{revision}.0.0',
                       'owned_files': [name], 'dependencies': deps}
            return Snapshot({'publisher': name, 'revision': revision, 'packages': [package]}, {}, '')
        app = snapshot('app', 1, {'org.example.runtime': {'minimum': '1', 'maximum_exclusive': '2'}})
        r1, r2 = snapshot('runtime', 1, {}), snapshot('runtime', 2, {})
        with patch('installer_tooling.repository.candidates', return_value={'app': [app], 'runtime': [r2, r1]}):
            selected, held = select({})
            self.assertEqual([s.manifest['revision'] for s in selected], [1, 1])
            self.assertEqual(held[0]['publisher'], 'runtime')
        with patch('installer_tooling.repository.candidates', return_value={'app': [app], 'runtime': [r2]}):
            with self.assertRaisesRegex(ValueError, 'No complete compatible'):
                select({})
