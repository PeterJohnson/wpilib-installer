"""Desktop cleanup must wait for portal mounts and preserve them on timeout."""
from pathlib import Path
import shutil
import unittest
from unittest.mock import patch

from tools.desktop_test_runtime import mounted_paths, private_runtime


class DesktopRuntimeTests(unittest.TestCase):
    def test_waits_for_unmount_before_removing_files(self):
        def mounts(runtime):
            self.assertTrue((Path(runtime) / 'marker').is_file())
            return [str(Path(runtime) / 'doc')] if pending.pop(0) else []

        pending = [True, True, False]
        with patch('tools.desktop_test_runtime.mounted_paths', side_effect=mounts), \
                patch('tools.desktop_test_runtime.time.sleep'):
            with private_runtime('wpilib-runtime-test-') as runtime:
                (Path(runtime) / 'marker').write_text('retained until unmounted')
        self.assertFalse(Path(runtime).exists())
        self.assertFalse(pending)

    def test_timeout_preserves_runtime_and_reports_mount(self):
        runtime = None
        try:
            with patch('tools.desktop_test_runtime.mounted_paths',
                       side_effect=lambda root: [str(Path(root) / 'doc')]):
                with self.assertRaisesRegex(RuntimeError, 'left mounts.*wpilib-runtime-test-'):
                    with private_runtime('wpilib-runtime-test-', cleanup_timeout=0) as runtime:
                        (Path(runtime) / 'marker').write_text('preserved')
            self.assertEqual((Path(runtime) / 'marker').read_text(), 'preserved')
        finally:
            if runtime is not None:
                shutil.rmtree(runtime)

    def test_application_failure_is_not_hidden_by_successful_cleanup(self):
        with patch('tools.desktop_test_runtime.mounted_paths', return_value=[]):
            with self.assertRaisesRegex(ValueError, 'application failed'):
                with private_runtime('wpilib-runtime-test-') as runtime:
                    raise ValueError('application failed')
        self.assertFalse(Path(runtime).exists())

    def test_mount_identity_decodes_paths_and_excludes_adjacent_sessions(self):
        root = str(Path('/tmp/wpilib runtime').resolve())
        escaped = root.replace(' ', r'\040')
        mountinfo = '\n'.join(f'1 2 3:4 / {path} rw - fuse portal rw' for path in
                              [escaped + '/doc', escaped + '-other/doc', '/unrelated'])
        with patch.object(Path, 'read_text', return_value=mountinfo):
            self.assertEqual(mounted_paths(root), [root + '/doc'])


if __name__ == '__main__':
    unittest.main()
