"""The shipped JavaScript adapter runs under Node in CI and the pinned editor locally."""
from pathlib import Path
import shutil
import subprocess
import unittest

REPO = Path(__file__).resolve().parents[1]


class EditorAdapterTests(unittest.TestCase):
    @unittest.skipUnless(shutil.which('node'), 'Node contract runner; native acceptance also exercises the pinned editor')
    def test_managed_tool_discovery_and_shell_free_launch(self):
        subprocess.run([shutil.which('node'), str(REPO / 'tests/editor_adapter_test.js'),
                        str(REPO / 'tooling/installer_tooling/assets/wpilib_editor_adapter.js')],
                       check=True, timeout=30)
