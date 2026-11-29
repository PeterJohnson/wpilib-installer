"""Default-deny networking for test applications on disposable GitHub runners.

The CI agent must retain its control connection during long offline operations.
Only the running agent executables and the OS DNS service get outbound rules;
installer, worker, JVM, browser and newly spawned test programs remain denied.
"""
from contextlib import contextmanager
import os
from pathlib import Path
import subprocess
import tempfile
import uuid


INSTALL = r"""
$ErrorActionPreference = 'Stop'
$group = $env:WPILIB_FIREWALL_GROUP
$profiles = @(Get-NetFirewallProfile)
if ($profiles | Where-Object { -not $_.Enabled }) { throw 'Windows Firewall must be enabled' }
$runners = @(Get-Process -Name 'Runner.Listener', 'Runner.Worker' -ErrorAction SilentlyContinue |
    ForEach-Object { $_.Path } | Where-Object { $_ } | Sort-Object -Unique)
if ($runners.Count -eq 0) { throw 'Cannot identify the GitHub runner control processes' }
$allowed = @(Get-NetFirewallRule -Direction Outbound -Enabled True -Action Allow)
$state = @{
    Profiles = @($profiles | ForEach-Object { @{ Name = $_.Name; Outbound = [string]$_.DefaultOutboundAction } })
    AllowRules = @($allowed | ForEach-Object { $_.Name })
}
# Save before the first mutation so even partial setup can be rolled back.
$state | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $env:WPILIB_FIREWALL_STATE -Encoding utf8
$allowed | Disable-NetFirewallRule
$i = 0
foreach ($program in $runners) {
    New-NetFirewallRule -Name ($group + '-runner-' + $i) -DisplayName ($group + '-runner-' + $i) `
        -Group $group -Direction Outbound -Action Allow -Program $program -Profile Any | Out-Null
    $i += 1
}
# DNS is performed by the OS service, not by an unrestricted application rule.
# Keeping this service reachable lets the agent renew its own connections.
$servers = @(Get-DnsClientServerAddress | ForEach-Object { $_.ServerAddresses } |
    Where-Object { $_ } | Sort-Object -Unique)
if ($servers.Count -gt 0) {
    foreach ($protocol in @('TCP', 'UDP')) {
        New-NetFirewallRule -Name ($group + '-dns-' + $protocol) -DisplayName ($group + '-dns-' + $protocol) `
            -Group $group -Direction Outbound -Action Allow -Program ($env:SystemRoot + '\System32\svchost.exe') `
            -Service Dnscache -Protocol $protocol -RemotePort 53 -RemoteAddress $servers -Profile Any | Out-Null
    }
}
if (Get-NetFirewallRule -Direction Outbound -Enabled True -Action Allow | Where-Object { $_.Group -ne $group }) {
    throw 'An unreviewed outbound allow rule remains enabled'
}
Set-NetFirewallProfile -Profile Domain,Private,Public -DefaultOutboundAction Block
if (Get-NetFirewallProfile | Where-Object { $_.DefaultOutboundAction -ne 'Block' }) {
    throw 'Default-deny policy did not take effect'
}
Write-Output ('Offline firewall active; preserved runner executables: ' + ($runners -join ', '))
"""

RESTORE = r"""
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $env:WPILIB_FIREWALL_STATE) {
    $state = Get-Content -LiteralPath $env:WPILIB_FIREWALL_STATE -Raw | ConvertFrom-Json
    foreach ($name in $state.AllowRules) { Enable-NetFirewallRule -Name $name }
    foreach ($profile in $state.Profiles) {
        Set-NetFirewallProfile -Profile $profile.Name -DefaultOutboundAction $profile.Outbound
    }
}
Get-NetFirewallRule -Group $env:WPILIB_FIREWALL_GROUP -ErrorAction SilentlyContinue | Remove-NetFirewallRule
Clear-DnsClientCache -ErrorAction Stop
Write-Output 'Offline firewall restored'
"""


@contextmanager
def windows_ci_firewall():
    """Restore pre-existing rules/profiles after success, setup failure or error."""
    if os.name != 'nt' or os.environ.get('GITHUB_ACTIONS') != 'true':
        raise ValueError('Runner-preserving firewall is restricted to Windows GitHub CI')
    with tempfile.TemporaryDirectory(prefix='wpilib-firewall-') as temp:
        env = dict(os.environ, WPILIB_FIREWALL_GROUP='WPILib-offline-' + uuid.uuid4().hex,
                   WPILIB_FIREWALL_STATE=str(Path(temp) / 'state.json'))
        try:
            subprocess.run(['pwsh', '-NoProfile', '-Command', INSTALL], env=env, check=True, timeout=120)
            yield
        finally:
            subprocess.run(['pwsh', '-NoProfile', '-Command', RESTORE], env=env, check=True, timeout=120)
