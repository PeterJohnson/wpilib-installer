"""Default-deny networking for test applications on disposable GitHub runners.

The CI agent must retain its control connection during long offline operations.
Only the runner, scoped Azure guest-agent control traffic and OS DNS/DHCP get rules;
installer, worker, JVM, browser and newly spawned test programs remain denied.
"""
from contextlib import contextmanager
import os
from pathlib import Path
import subprocess
import shutil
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
if (Test-Path -LiteralPath $env:WPILIB_FIREWALL_ABORTED) { throw 'Firewall recovery already triggered' }
$allowed | Disable-NetFirewallRule
$i = 0
foreach ($program in $runners) {
    New-NetFirewallRule -Name ($group + '-runner-' + $i) -DisplayName ($group + '-runner-' + $i) `
        -Group $group -Direction Outbound -Action Allow -Program $program -Profile Any | Out-Null
    $i += 1
}
# The hosted VM's guest agent also needs its fabric heartbeat. Restrict this
# exception to detected Microsoft-signed Azure executables and WireServer ports.
# https://learn.microsoft.com/azure/virtual-network/what-is-ip-address-168-63-129-16
$azureRoot = (Join-Path $env:SystemDrive 'WindowsAzure') + '\'
$guests = @(Get-Process -Name 'WindowsAzureGuestAgent', 'WaAppAgent', 'RdAgent' -ErrorAction SilentlyContinue |
    ForEach-Object { $_.Path } | Where-Object { $_ } | Sort-Object -Unique)
foreach ($program in $guests) {
    if (-not $program.StartsWith($azureRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Guest agent is outside the expected WindowsAzure directory'
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $program
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
        throw 'Guest agent is not signed by Microsoft'
    }
    New-NetFirewallRule -Name ($group + '-fabric-' + $i) -DisplayName ($group + '-fabric-' + $i) `
        -Group $group -Direction Outbound -Action Allow -Program $program -Protocol TCP `
        -RemoteAddress '168.63.129.16' -RemotePort 80,32526 -Profile Any | Out-Null
    $i += 1
}
Write-Output ('Preserved WireServer agent executables: ' + ($guests -join ', '))
# Disabling the default outbound rules also disables DHCP renewal. Preserve only
# the OS DHCP service and its client/server UDP ports so long tests cannot expire
# the VM's lease. Test applications still have no outbound exception.
# https://learn.microsoft.com/troubleshoot/windows-server/networking/troubleshoot-problems-dhcp-client
foreach ($ports in @(@(68, 67), @(546, 547))) {
    $name = $group + '-dhcp-' + $ports[0]
    New-NetFirewallRule -Name $name -DisplayName $name -Group $group `
        -Direction Outbound -Action Allow -Program ($env:SystemRoot + '\System32\svchost.exe') `
        -Service Dhcp -Protocol UDP -LocalPort $ports[0] -RemotePort $ports[1] -Profile Any | Out-Null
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
if (Test-Path -LiteralPath $env:WPILIB_FIREWALL_ABORTED) { throw 'Firewall recovery already triggered' }
Set-NetFirewallProfile -Profile Domain,Private,Public -DefaultOutboundAction Block
if (Test-Path -LiteralPath $env:WPILIB_FIREWALL_ABORTED) {
    & $env:WPILIB_FIREWALL_RESTORE
    throw 'Firewall recovery interrupted setup'
}
if (Get-NetFirewallProfile | Where-Object { $_.DefaultOutboundAction -ne 'Block' }) {
    throw 'Default-deny policy did not take effect'
}
Write-Output ('Offline firewall active; preserved runner executables: ' + ($runners -join ', '))
"""

RESTORE = r"""
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $env:WPILIB_FIREWALL_STATE) {
    $state = Get-Content -LiteralPath $env:WPILIB_FIREWALL_STATE -Raw | ConvertFrom-Json
    # Recover the default policy first, even if restoring a pre-existing rule fails.
    foreach ($profile in $state.Profiles) {
        Set-NetFirewallProfile -Profile $profile.Name -DefaultOutboundAction $profile.Outbound
    }
    foreach ($name in $state.AllowRules) { Enable-NetFirewallRule -Name $name }
}
Get-NetFirewallRule -Group $env:WPILIB_FIREWALL_GROUP -ErrorAction SilentlyContinue | Remove-NetFirewallRule
Clear-DnsClientCache -ErrorAction Stop
Write-Output 'Offline firewall restored'
"""


# Runs independently of the acceptance process. If normal cleanup never runs,
# restore networking after a bounded interval and invalidate the test result.
WATCHDOG = r"""
$ErrorActionPreference = 'Stop'
$deadline = (Get-Date).AddSeconds(150)
$armed = $false
while (-not (Test-Path -LiteralPath $env:WPILIB_FIREWALL_STOP)) {
    if (-not $armed -and (Test-Path -LiteralPath $env:WPILIB_FIREWALL_ARMED)) {
        $deadline = (Get-Date).AddSeconds([int]$env:WPILIB_FIREWALL_SECONDS)
        $armed = $true
    }
    if ((Get-Date) -ge $deadline) {
        'Offline isolation exceeded its deadline; acceptance is invalid.' |
            Set-Content -LiteralPath $env:WPILIB_FIREWALL_ABORTED
        & $env:WPILIB_FIREWALL_RESTORE
        exit 1
    }
    Start-Sleep -Milliseconds 250
}
"""


@contextmanager
def windows_ci_firewall(*, max_seconds=360, diagnostics=None):
    """Restore policy on all exits; a watchdog recovery always fails acceptance."""
    if os.name != 'nt' or os.environ.get('GITHUB_ACTIONS') != 'true':
        raise ValueError('Runner-preserving firewall is restricted to Windows GitHub CI')
    if not isinstance(max_seconds, int) or not 1 <= max_seconds <= 1800:
        raise ValueError('Offline firewall deadline must be between 1 and 1800 seconds')
    with tempfile.TemporaryDirectory(prefix='wpilib-firewall-') as temp:
        directory = Path(temp)
        identity = 'WPILib-offline-' + uuid.uuid4().hex
        restore, watchdog = directory / 'restore.ps1', directory / 'watchdog.ps1'
        restore.write_text(RESTORE, encoding='utf-8')
        watchdog.write_text(WATCHDOG, encoding='utf-8')
        env = dict(os.environ, WPILIB_FIREWALL_GROUP=identity,
                   WPILIB_FIREWALL_STATE=str(directory / 'state.json'),
                   WPILIB_FIREWALL_STOP=str(directory / 'stop'),
                   WPILIB_FIREWALL_ARMED=str(directory / 'armed'),
                   WPILIB_FIREWALL_ABORTED=str(directory / 'aborted'),
                   WPILIB_FIREWALL_RESTORE=str(restore),
                   WPILIB_FIREWALL_SECONDS=str(max_seconds))
        with (directory / 'watchdog.log').open('w', encoding='utf-8') as log:
            guard = subprocess.Popen(['pwsh', '-NoProfile', '-File', str(watchdog)], env=env,
                                     stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
                                     creationflags=subprocess.CREATE_NEW_PROCESS_GROUP)
            try:
                subprocess.run(['pwsh', '-NoProfile', '-Command', INSTALL], env=env, check=True, timeout=120)
                if guard.poll() is not None:
                    raise RuntimeError('Offline firewall recovery process stopped during setup')
                (directory / 'armed').touch()
                yield
            finally:
                try:
                    (directory / 'stop').touch()
                    try:
                        guard.wait(timeout=130)
                    except subprocess.TimeoutExpired:
                        guard.kill()
                        guard.wait(timeout=10)
                        raise RuntimeError('Offline firewall recovery process did not stop')
                finally:
                    try:
                        subprocess.run(['pwsh', '-NoProfile', '-File', str(restore)], env=env, check=True, timeout=120)
                    finally:
                        log.flush()
                        if diagnostics is not None:
                            destination = Path(diagnostics) / identity
                            destination.mkdir(parents=True)
                            for name in ('state.json', 'watchdog.log', 'aborted'):
                                if (directory / name).exists():
                                    shutil.copy2(directory / name, destination / name)
            if (directory / 'aborted').exists() or guard.returncode != 0:
                raise RuntimeError('Offline isolation was restored by the watchdog; acceptance is invalid')
