"""Acceptance must observe the editor's own renderer sandbox, not another app's."""
from pathlib import Path
import tempfile
import unittest

from tools.check_editor_startup import linux_renderer_sandbox


class EditorSandboxTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.proc = Path(self.tmp.name)

    def process(self, pid, parent, arguments, *, privileges='1', seccomp='2', namespace='44 7'):
        path = self.proc / str(pid)
        path.mkdir(exist_ok=True)
        (path / 'status').write_text(
            f'PPid:\t{parent}\nNoNewPrivs:\t{privileges}\nSeccomp:\t{seccomp}\nNSpid:\t{namespace}\n')
        (path / 'cmdline').write_bytes(b'code\0' + b'\0'.join(arguments) + b'\0')

    def test_follows_helpers_and_ignores_unrelated_renderer(self):
        self.process(11, 10, [b'--type=zygote'])
        self.process(12, 11, [b'--type=renderer'])
        self.process(80, 79, [b'--type=renderer', b'--no-sandbox'], seccomp='0')
        evidence = linux_renderer_sandbox(10, self.proc)
        self.assertEqual([entry['pid'] for entry in evidence], [12])
        self.assertEqual(evidence[0]['namespace_pids'], ['44', '7'])

    def test_recognizes_chromium_rewritten_process_title(self):
        self.process(12, 10, [b'--type=renderer'])
        (self.proc / '12/cmdline').write_bytes(
            b'/install with spaces/code --type=renderer --enable-sandbox\0')
        self.assertEqual(linux_renderer_sandbox(10, self.proc)[0]['pid'], 12)

    def test_unreadable_helper_command_does_not_break_owned_ancestry(self):
        self.process(11, 10, [b'--type=zygote'])
        (self.proc / '11/cmdline').unlink()
        self.process(12, 11, [b'--type=renderer'])
        self.assertEqual(linux_renderer_sandbox(10, self.proc)[0]['pid'], 12)

    def test_rejects_each_missing_sandbox_boundary(self):
        for changes in ({'privileges': '0'}, {'seccomp': '0'}, {'namespace': '44'}):
            with self.subTest(changes=changes):
                self.process(12, 10, [b'--type=renderer'], **changes)
                with self.assertRaisesRegex(ValueError, 'not isolated'):
                    linux_renderer_sandbox(10, self.proc)

    def test_rejects_explicit_sandbox_disable_even_with_kernel_flags(self):
        self.process(12, 10, [b'--type=renderer', b'--no-sandbox'])
        with self.assertRaisesRegex(ValueError, 'not isolated'):
            linux_renderer_sandbox(10, self.proc)

    def test_other_processes_and_partial_command_matches_cannot_satisfy_gate(self):
        self.process(12, 10, [b'--type=renderer-helper'])
        self.process(80, 79, [b'--type=renderer'])
        (self.proc / '13').mkdir()  # A helper exited while /proc was being read.
        with self.assertRaisesRegex(ValueError, 'No sandboxed application renderer'):
            linux_renderer_sandbox(10, self.proc)


if __name__ == '__main__':
    unittest.main()
