"""Exercise real Windows policy and rollback on disposable native CI runners."""
import json
import os
import socket
import subprocess
import sys
import unittest

from installer_tooling.windows_ci_firewall import windows_ci_firewall


def policy():
    script = """@{
        Profiles = @(Get-NetFirewallProfile | Sort-Object Name | ForEach-Object { $_.Name + ':' + $_.DefaultOutboundAction })
        Allows = @(Get-NetFirewallRule -Direction Outbound -Enabled True -Action Allow | ForEach-Object { $_.Name } | Sort-Object)
    } | ConvertTo-Json -Depth 4"""
    result = subprocess.run(['pwsh', '-NoProfile', '-Command', script], capture_output=True, text=True, check=True, timeout=60)
    return json.loads(result.stdout)


@unittest.skipUnless(os.name == 'nt' and os.environ.get('GITHUB_ACTIONS') == 'true',
                     'Requires a disposable Windows GitHub runner')
class WindowsCiFirewallTests(unittest.TestCase):
    def test_blocks_new_child_connections_and_restores_after_body_error(self):
        before = policy()
        with socket.create_connection(('github.com', 443), timeout=10):
            pass
        class ExpectedFailure(Exception):
            pass
        with self.assertRaises(ExpectedFailure):
            with windows_ci_firewall():
                child = """import socket
try:
    socket.create_connection(('1.1.1.1', 443), timeout=3).close()
except OSError:
    print('Child outbound TCP denied')
else:
    raise SystemExit('Child unexpectedly reached the Internet')
"""
                subprocess.run([sys.executable, '-c', child], check=True, timeout=15)
                raise ExpectedFailure()
        self.assertEqual(policy(), before)
        with socket.create_connection(('github.com', 443), timeout=10):
            pass


if __name__ == '__main__':
    unittest.main()
