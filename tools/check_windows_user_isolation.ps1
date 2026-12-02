# Disposable CI probe only. It does not change the existing acceptance policy.
# https://learn.microsoft.com/powershell/module/netsecurity/new-netfirewallrule
param([Parameter(Mandatory=$true)][string]$Report)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This probe requires a disposable GitHub runner' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Creating the disposable acceptance user requires an elevated CI runner'
}
$token = [Guid]::NewGuid().ToString('N')
$username = 'wpilib' + $token.Substring(0, 12)
$rule = 'WPILib-user-probe-' + $token
$work = Join-Path $env:RUNNER_TEMP $rule
New-Item -ItemType Directory -Path $work | Out-Null
$reportPath = [IO.Path]::GetFullPath($Report)
New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($reportPath)) -Force | Out-Null
$result = @{status='running'; checks=@(); scope='disposable-user-isolation-probe'}
$created = $false
$child = $null
$worker = Join-Path $work 'worker.ps1'
@'
param([string]$Mode, [string]$ExpectedSid, [string]$Output)
$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ($identity.User.Value -ne $ExpectedSid) { throw 'Probe used the wrong user token' }
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Test user must not be an administrator' }
$client = New-Object Net.Sockets.TcpClient
$connected = $false
try {
    $task = $client.ConnectAsync('1.1.1.1', 443)
    if ($task.Wait(4000)) { $connected = $client.Connected }
} catch {} finally { $client.Dispose() }
$curl = Join-Path $env:SystemRoot 'System32/curl.exe'
if (-not (Test-Path -LiteralPath $curl)) { throw 'Missing independent native child probe' }
& $curl --silent --connect-timeout 4 --max-time 8 --output NUL 'https://1.1.1.1/' 2>$null
$childConnected = $LASTEXITCODE -eq 0
$expected = $Mode -eq 'allowed'
if ($connected -ne $expected -or $childConnected -ne $expected) {
    throw "Unexpected network access in mode ${Mode}: parent=$connected child=$childConnected"
}
# Test a real GUI under this user's token on the runner's interactive desktop.
Add-Type -AssemblyName System.Windows.Forms
$form = New-Object Windows.Forms.Form
$form.Text = 'WPILib disposable user isolation probe'
$form.Width = 500; $form.Height = 250
try {
    $form.Show()
    [Windows.Forms.Application]::DoEvents()
    if (-not $form.Visible -or $form.Handle -eq [IntPtr]::Zero) { throw 'No native test-user window' }
    @{mode=$Mode; user_sid=$identity.User.Value; parent_connected=$connected;
      child_connected=$childConnected; native_window=$true} |
        ConvertTo-Json | Set-Content -LiteralPath $Output -Encoding utf8
} finally { $form.Dispose() }
'@ | Set-Content -LiteralPath $worker -Encoding utf8

function Runner-Connected {
    $client = New-Object Net.Sockets.TcpClient
    try {
        $task = $client.ConnectAsync('1.1.1.1', 443)
        if (-not $task.Wait(5000) -or -not $client.Connected) { throw 'Runner connection unavailable' }
    } finally { $client.Dispose() }
}
try {
    $password = ConvertTo-SecureString ('W!9' + [Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    New-LocalUser -Name $username -Password $password -AccountNeverExpires -PasswordNeverExpires | Out-Null
    $created = $true
    $account = Get-LocalUser -Name $username
    $sid = $account.SID.Value
    Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $username
    $credential = New-Object Management.Automation.PSCredential("$env:COMPUTERNAME\$username", $password)
    $acl = Get-Acl -LiteralPath $work
    $access = New-Object Security.AccessControl.FileSystemAccessRule($account.SID, 'Modify', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.AddAccessRule($access)
    Set-Acl -LiteralPath $work -AclObject $acl
    $before = @(Get-NetFirewallProfile | Sort-Object Name | ForEach-Object { $_.Name + ':' + $_.DefaultOutboundAction })
    foreach ($mode in @('allowed', 'blocked', 'allowed')) {
        if ($mode -eq 'blocked') {
            New-NetFirewallRule -Name $rule -DisplayName $rule -Direction Outbound -Action Block `
                -Profile Any -LocalUser "D:(A;;CC;;;$sid)" | Out-Null
        } else {
            Get-NetFirewallRule -Name $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        }
        Runner-Connected
        $output = Join-Path $work ('probe-' + $result.checks.Count + '.json')
        $stdout = Join-Path $work ('probe-' + $result.checks.Count + '.stdout')
        $stderr = Join-Path $work ('probe-' + $result.checks.Count + '.stderr')
        $arguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File',
                      ('"' + $worker + '"'), '-Mode', $mode, '-ExpectedSid', $sid, '-Output', ('"' + $output + '"'))
        $child = Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" `
            -ArgumentList $arguments -Credential $credential -LoadUserProfile -WorkingDirectory $work `
            -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
        # Retain the native process handle before it can exit; a later PID lookup
        # cannot recover an exit code for a process that has already disappeared.
        $child.Handle | Out-Null
        if (-not $child.WaitForExit(60000)) { throw 'User isolation child timed out' }
        if ($child.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $output)) {
            $result.child = @{exit_code=$child.ExitCode; report_exists=(Test-Path -LiteralPath $output);
                              stdout=(Get-Content -LiteralPath $stdout -Raw);
                              stderr=(Get-Content -LiteralPath $stderr -Raw)}
            throw ('User isolation probe failed: ' + ($result.child | ConvertTo-Json -Compress))
        }
        $result.checks += Get-Content -LiteralPath $output -Raw | ConvertFrom-Json
        $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $reportPath -Encoding utf8
        Write-Output ('Passed user isolation mode: ' + $mode)
        $child = $null
    }
    $after = @(Get-NetFirewallProfile | Sort-Object Name | ForEach-Object { $_.Name + ':' + $_.DefaultOutboundAction })
    if (Compare-Object $before $after) { throw 'Probe changed the machine default firewall policy' }
    $result.status = 'passed'
} catch {
    $result.status = 'failed'; $result.error = [string]$_
    throw
} finally {
    if ($child -and -not $child.HasExited) { $child.Kill(); $child.WaitForExit(10000) | Out-Null }
    Get-NetFirewallRule -Name $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    if ($created) { Remove-LocalUser -Name $username }
    $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $reportPath -Encoding utf8
}
