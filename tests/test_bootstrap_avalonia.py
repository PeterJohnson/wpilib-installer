"""Source preparations must reject drift and never reuse partial downloads."""
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

from tools.bootstrap_avalonia import REPO, VENDOR, build_environment, inputs, prepare


class AvaloniaSourceTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.upstream = self.root / 'upstream'
        self.upstream.mkdir()
        self.vendor = self.root / 'vendor'
        self.vendor.mkdir()
        self.cache = self.root / 'cache'
        self.sdk = self.root / 'sdk.json'
        self.sdk.write_text('{"sdk":{"version":"11.0.100","rollForward":"disable"}}')
        self.run_git('init', '-q')
        self.run_git('config', 'user.email', 'fixture@example.invalid')
        self.run_git('config', 'user.name', 'Fixture')
        self.run_git('config', 'core.autocrlf', 'false')
        (self.upstream / 'global.json').write_text('{"sdk":{"version":"10.0.201"},"msbuild-sdks":{"Example":"1"}}\n')
        (self.upstream / 'peer.txt').write_text('ordinary field\n')
        self.run_git('add', '.')
        self.run_git('commit', '-qm', 'Fixture source')
        commit = self.run_git('rev-parse', 'HEAD').decode().strip()
        self.run_git('tag', 'fixture')
        (self.upstream / 'peer.txt').write_text('protected field\n')
        change = self.run_git('diff')
        self.run_git('checkout', '--', 'peer.txt')
        (self.vendor / 'secure-password.patch').write_bytes(change)
        self.lock = {'schema': 1, 'repository': self.upstream.as_uri(), 'tag': 'fixture',
                     'commit': commit, 'submodules': {},
                     'patch_sha256': hashlib.sha256(change).hexdigest()}
        self.write_lock()

    def run_git(self, *args):
        return subprocess.check_output(['git', *args], cwd=self.upstream)

    def write_lock(self):
        (self.vendor / 'source-lock.json').write_text(json.dumps(self.lock))

    def prepare(self):
        return prepare(self.cache, vendor=self.vendor, sdk_file=self.sdk)

    def test_reuses_exact_preparation_and_preserves_upstream_settings(self):
        source = self.prepare()
        self.assertEqual((source / 'peer.txt').read_text(), 'protected field\n')
        settings = json.loads((source / 'global.json').read_text())
        self.assertEqual(settings['sdk']['version'], '11.0.100')
        self.assertEqual(settings['msbuild-sdks'], {'Example': '1'})
        self.assertEqual(source, self.prepare())

    def test_rejects_changed_patch_before_clone(self):
        (self.vendor / 'secure-password.patch').write_text('unexpected patch')
        with self.assertRaisesRegex(ValueError, 'hash mismatch'):
            self.prepare()
        self.assertFalse(self.cache.exists())

    def test_rejects_moved_tag_without_publishing_cache(self):
        self.lock['commit'] = '0' * 40
        self.write_lock()
        with self.assertRaisesRegex(ValueError, 'pinned commit'):
            self.prepare()
        self.assertEqual(list(self.cache.iterdir()), [])

    def test_rejects_cached_source_edits_without_deleting_them(self):
        source = self.prepare()
        (source / 'peer.txt').write_text('local work\n')
        with self.assertRaisesRegex(ValueError, 'local changes'):
            self.prepare()
        self.assertEqual((source / 'peer.txt').read_text(), 'local work\n')

    def test_rejects_untracked_compilation_inputs(self):
        source = self.prepare()
        (source / 'Unexpected.cs').write_text('class Unexpected {}')
        with self.assertRaisesRegex(ValueError, 'untracked files'):
            self.prepare()

    def test_sdk_change_uses_separate_preparation(self):
        source = self.prepare()
        self.sdk.write_text('{"sdk":{"version":"11.0.101","rollForward":"disable"}}')
        other = self.prepare()
        self.assertNotEqual(source, other)
        self.assertTrue(source.is_dir())

    def test_failed_clone_leaves_no_reusable_cache(self):
        with patch('tools.bootstrap_avalonia.git', side_effect=OSError('fixture download failed')):
            with self.assertRaisesRegex(OSError, 'download failed'):
                self.prepare()
        self.assertEqual(list(self.cache.iterdir()), [])

    def test_build_state_is_isolated_without_changing_the_user_home(self):
        inherited = {'HOME': '/fixture/user', 'NUGET_PACKAGES': '/fixture/packages',
                     'DOTNET_CLI_HOME': '/fixture/cli'}
        env = build_environment(self.root / 'build', inherited)
        self.assertEqual(env['HOME'], inherited['HOME'])
        self.assertEqual(env['NUGET_PACKAGES'], inherited['NUGET_PACKAGES'])
        self.assertEqual(env['DOTNET_CLI_HOME'], inherited['DOTNET_CLI_HOME'])
        self.assertNotIn('XDG_DATA_HOME', inherited)
        for key in ('XDG_DATA_HOME', 'XDG_CONFIG_HOME', 'XDG_CACHE_HOME'):
            self.assertTrue(Path(env[key]).is_relative_to(self.root / 'build'))
            self.assertTrue(Path(env[key]).is_dir())
        self.assertEqual(env['AVALONIA_TELEMETRY_OPTOUT'], '1')

    def test_windows_checkout_preserves_authenticated_patch_bytes(self):
        relative = Path('client/vendor/avalonia/secure-password.patch')
        source = self.upstream / relative
        source.parent.mkdir(parents=True)
        expected = (VENDOR / 'secure-password.patch').read_bytes()
        source.write_bytes(expected)
        (self.upstream / '.gitattributes').write_bytes((REPO / '.gitattributes').read_bytes())
        self.run_git('add', '.gitattributes', relative.as_posix())
        checkout = self.root / 'windows-checkout'
        checkout.mkdir()
        self.run_git('-c', 'core.autocrlf=true', 'checkout-index', '--all',
                     '--prefix=' + checkout.as_posix() + '/')
        self.assertEqual((checkout / relative).read_bytes(), expected)

    def test_checked_in_patch_matches_lock(self):
        inputs()


if __name__ == '__main__':
    unittest.main()
