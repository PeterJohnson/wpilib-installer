"""Exercise real Windows policy and rollback on disposable native CI runners."""
import json
import os
import socket
import subprocess
import tempfile
import time
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch
import sys
import unittest

from installer_tooling.windows_ci_firewall import windows_ci_firewall
from installer_tooling import windows_ci_firewall as firewall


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
                # Exercise the long-run lease boundary immediately rather than
                # waiting for Azure's current lease to expire. No release or
                # adapter reset is performed on the disposable runner.
                renew = """
$ErrorActionPreference = 'Stop'
$adapters = @(Get-CimInstance Win32_NetworkAdapterConfiguration |
    Where-Object { $_.IPEnabled -and $_.DHCPEnabled })
if ($adapters.Count -eq 0) { throw 'No active DHCP adapter to verify' }
foreach ($adapter in $adapters) {
    $result = Invoke-CimMethod -InputObject $adapter -MethodName RenewDHCPLease
    if ($result.ReturnValue -ne 0) { throw ('DHCP renewal failed: ' + $result.ReturnValue) }
}
Write-Output 'DHCP renewed with offline application policy active'
"""
                subprocess.run(['pwsh', '-NoProfile', '-Command', renew], check=True, timeout=90)
                child = """import socket
for address, port in [('1.1.1.1', 443), ('168.63.129.16', 80), ('168.63.129.16', 32526)]:
    try:
        socket.create_connection((address, port), timeout=3).close()
    except OSError:
        print('Child outbound TCP denied:', address, port)
    else:
        raise SystemExit('Child unexpectedly reached a remote endpoint')
"""
                subprocess.run([sys.executable, '-c', child], check=True, timeout=30)
                raise ExpectedFailure()
        self.assertEqual(policy(), before)
        with socket.create_connection(('github.com', 443), timeout=10):
            pass

    def test_watchdog_restores_policy_and_cannot_pass_acceptance(self):
        before = policy()
        with tempfile.TemporaryDirectory() as temporary:
            with self.assertRaisesRegex(RuntimeError, 'acceptance is invalid'):
                with windows_ci_firewall(max_seconds=1, diagnostics=temporary):
                    time.sleep(3)
            self.assertEqual(policy(), before)
            self.assertTrue(list(Path(temporary).glob('*/aborted')))
        with socket.create_connection(('github.com', 443), timeout=10):
            pass


class FirewallRecoveryContracts(unittest.TestCase):
    def exercise(self, body, *, setup_failure=False):
        guard = Mock(returncode=0)
        guard.poll.return_value = None
        guard.wait.return_value = 0
        def invoke(command, **kwargs):
            if setup_failure and command[-1] == firewall.INSTALL:
                raise subprocess.CalledProcessError(1, command)
            return subprocess.CompletedProcess(command, 0)
        with patch.object(firewall, 'os', SimpleNamespace(name='nt', environ={'GITHUB_ACTIONS': 'true'})), \
             patch.object(subprocess, 'CREATE_NEW_PROCESS_GROUP', 512, create=True), \
             patch.object(subprocess, 'Popen', return_value=guard) as spawn, \
             patch.object(subprocess, 'run', side_effect=invoke) as run:
            try:
                body(spawn)
            finally:
                # A failed setup or failed test body still stops the watchdog and
                # restores the original policy before deleting its recovery files.
                self.assertTrue(guard.wait.called)
                self.assertEqual(run.call_args.args[0][-2], '-File')
                temporary = Path(spawn.call_args.kwargs['env']['WPILIB_FIREWALL_STATE']).parent
                self.assertFalse(temporary.exists())

    def test_cleanup_after_body_failure(self):
        def body(_spawn):
            with self.assertRaisesRegex(RuntimeError, 'body failed'):
                with windows_ci_firewall():
                    raise RuntimeError('body failed')
        self.exercise(body)

    def test_cleanup_after_setup_failure(self):
        def body(_spawn):
            with self.assertRaises(subprocess.CalledProcessError):
                with windows_ci_firewall():
                    self.fail('Failed setup must not enter the acceptance body')
        self.exercise(body, setup_failure=True)

    def test_watchdog_marker_invalidates_successful_body(self):
        def body(spawn):
            with self.assertRaisesRegex(RuntimeError, 'acceptance is invalid'):
                with windows_ci_firewall():
                    Path(spawn.call_args.kwargs['env']['WPILIB_FIREWALL_ABORTED']).touch()
        self.exercise(body)


if __name__ == '__main__':
    unittest.main()
