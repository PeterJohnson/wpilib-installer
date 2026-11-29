"""The editor firewall must preserve the runner and unwind partial setup."""
from contextlib import ExitStack
import os
import subprocess
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from installer_tooling.macos_ci_firewall import macos_ci_firewall


class MacOSFirewallTests(unittest.TestCase):
    def setup_firewall(self, fail=None, active='anchor "com.apple/*" all\n'):
        stack = ExitStack()
        self.addCleanup(stack.close)
        stack.enter_context(patch('installer_tooling.macos_ci_firewall.sys.platform', 'darwin'))
        stack.enter_context(patch.dict(os.environ, GITHUB_ACTIONS='true'))
        stack.enter_context(patch('installer_tooling.macos_ci_firewall.os.geteuid', return_value=501, create=True))
        stack.enter_context(patch('installer_tooling.macos_ci_firewall.os.getegid', return_value=20, create=True))
        stack.enter_context(patch.dict('sys.modules', grp=SimpleNamespace(getgrnam=lambda _: SimpleNamespace(gr_gid=1))))

        def response(*args, **kwargs):
            if args == fail:
                raise RuntimeError('setup failed')
            return SimpleNamespace(stdout=active if args == ('-sr',) else '', stderr='Token : 1234\n')
        return stack.enter_context(patch('installer_tooling.macos_ci_firewall.pfctl', side_effect=response))

    def test_child_keeps_user_but_changes_group_and_cleanup_runs_after_failure(self):
        control = self.setup_firewall()
        with self.assertRaisesRegex(RuntimeError, 'child failed'):
            with macos_ci_firewall() as prefix:
                self.assertEqual(prefix[:5], ['sudo', '-n', '-E', sys.executable, '-c'])
                self.assertIn('os.setgroups([1]); os.setgid(1); os.setuid(501); os.execvpe', prefix[5])
                rules = control.call_args_list[1].kwargs['input']
                self.assertIn('on ! lo0 inet proto { tcp udp } from any to ! 127.0.0.0/8 user 501 group 1', rules)
                self.assertIn('on ! lo0 inet6 proto { tcp udp } from any to ! ::1 user 501 group 1', rules)
                self.assertNotIn('pass ', rules)
                raise RuntimeError('child failed')
        calls = control.call_args_list
        self.assertEqual(calls[-2].args[2:], ('-F', 'rules'))
        self.assertEqual(calls[-1].args, ('-X', '1234'))
        self.assertEqual(calls[1].args[1], calls[-2].args[1])

    def test_failed_enable_still_removes_loaded_anchor(self):
        control = self.setup_firewall(fail=('-E',))
        with self.assertRaisesRegex(RuntimeError, 'setup failed'):
            with macos_ci_firewall():
                self.fail('Failed setup must not launch the test')
        self.assertEqual(control.call_args_list[-1].args[2:], ('-F', 'rules'))

    def test_custom_system_ruleset_is_not_replaced(self):
        control = self.setup_firewall(active='block all\n')
        with self.assertRaisesRegex(ValueError, 'wildcard anchor'):
            with macos_ci_firewall():
                self.fail('Missing system anchor must fail closed')
        control.assert_called_once_with('-sr')

    def test_rejects_local_machine(self):
        with patch.dict(os.environ, GITHUB_ACTIONS='false'), patch('installer_tooling.macos_ci_firewall.pfctl') as control:
            with self.assertRaisesRegex(ValueError, 'GitHub CI'):
                with macos_ci_firewall():
                    self.fail('Local firewall must not be changed')
            control.assert_not_called()

    @unittest.skipUnless(sys.platform == 'darwin' and os.environ.get('GITHUB_ACTIONS') == 'true',
                         'Requires a disposable macOS GitHub runner')
    def test_native_child_network_is_blocked_and_local_ipc_remains_available(self):
        with macos_ci_firewall() as prefix:
            subprocess.run([*prefix, sys.executable, '-c',
                            'import grp, os; '
                            'assert os.getegid() == grp.getgrnam("daemon").gr_gid; '
                            'from tools.check_sdk_packages import verify_network_isolation; '
                            'verify_network_isolation(macos_sandbox=False)'],
                           check=True, timeout=30)


if __name__ == '__main__':
    unittest.main()
