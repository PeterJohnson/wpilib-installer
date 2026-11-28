"""Explicit browser configuration must never silently fall back to a host app."""
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from tools.check_documentation import native_browser


class DocumentationBrowserTests(unittest.TestCase):
    def test_explicit_browser_is_resolved(self):
        with tempfile.TemporaryDirectory() as temp:
            browser = Path(temp) / 'browser'
            browser.write_bytes(b'test path only')
            with patch.dict(os.environ, {'WPILIB_DOCUMENTATION_BROWSER': str(browser)}):
                self.assertEqual(native_browser(), str(browser.resolve()))

    def test_missing_explicit_browser_fails_instead_of_using_desktop_browser(self):
        with tempfile.TemporaryDirectory() as temp:
            with patch.dict(os.environ, {'WPILIB_DOCUMENTATION_BROWSER': str(Path(temp) / 'missing')}):
                with self.assertRaisesRegex(ValueError, 'Configured documentation browser is missing'):
                    native_browser()


if __name__ == '__main__':
    unittest.main()
