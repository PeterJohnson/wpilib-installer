# Native acceptance infrastructure only; never shipped or invoked by the client.
param([Parameter(Mandatory=$true)][string]$Request,
      [Parameter(Mandatory=$true)][string]$Report)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'Requires a disposable Windows GitHub runner' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'The CI controller must be elevated'
}
$requestData = Get-Content -LiteralPath $Request -Raw | ConvertFrom-Json
if ($requestData.timeout_seconds -lt 1 -or $requestData.timeout_seconds -gt 5400) { throw 'Invalid deadline' }
# A private job object bounds the entire test tree, including detached tools.
# Closing its only handle kills descendants even if this controller is terminated.
Add-Type @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public sealed class OfflineJob : IDisposable {
    [StructLayout(LayoutKind.Sequential)] struct Basic {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr Minimum, Maximum;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] struct IO {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }
    [StructLayout(LayoutKind.Sequential)] struct Extended {
        public Basic Basic;
        public IO IO;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern IntPtr CreateJobObjectW(IntPtr security, string name);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool SetInformationJobObject(IntPtr job, int kind, ref Extended info, int size);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool CloseHandle(IntPtr handle);
    IntPtr handle;
    public OfflineJob() {
        handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) throw new Win32Exception();
        var info = new Extended(); info.Basic.Flags = 0x2000;
        if (!SetInformationJobObject(handle, 9, ref info, Marshal.SizeOf(typeof(Extended)))) {
            var error = new Win32Exception(); Dispose(); throw error;
        }
    }
    public void Assign(IntPtr process) {
        if (!AssignProcessToJobObject(handle, process)) throw new Win32Exception();
    }
    public void Dispose() {
        if (handle != IntPtr.Zero) { CloseHandle(handle); handle = IntPtr.Zero; }
    }
}
'@
$token = [Guid]::NewGuid().ToString('N')
$username = 'wpilib' + $token.Substring(0, 12)
$rule = 'WPILib-offline-user-' + $token
$work = Join-Path (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Temp') $rule
New-Item -ItemType Directory -Path $work | Out-Null
$privateAcl = New-Object Security.AccessControl.DirectorySecurity
$privateAcl.SetAccessRuleProtection($true, $false)
$privateAcl.SetOwner($identity.User)
foreach ($owner in @($identity.User, (New-Object Security.Principal.SecurityIdentifier('S-1-5-18')),
                    (New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))) {
    $privateAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($owner, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
}
Set-Acl -LiteralPath $work -AclObject $privateAcl
$scratch = Join-Path $env:RUNNER_TEMP ($rule + '-scratch')
New-Item -ItemType Directory -Path $scratch | Out-Null
$reportPath = [IO.Path]::GetFullPath($Report)
New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($reportPath)) -Force | Out-Null
$result = @{status='running'; isolation='user-scoped-firewall'}
$created = $false; $child = $null; $job = $null
$changedAcls = @()
$go = Join-Path $work 'go'
$stdout = Join-Path $work 'stdout.log'; $stderr = Join-Path $work 'stderr.log'
$worker = Join-Path $work 'worker.ps1'
# Copy a request that the child can read without exposing controller credentials.
$childRequest = Join-Path $work 'request.json'
$requestData | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $childRequest -Encoding utf8
@'
param([string]$Request, [string]$ExpectedSid, [string]$Go, [string]$Temp)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
$deadline = (Get-Date).AddSeconds(30)
while (-not (Test-Path -LiteralPath $Go)) {
    if ((Get-Date) -gt $deadline) { throw 'Controller did not attach the test job' }
    Start-Sleep -Milliseconds 50
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ($identity.User.Value -ne $ExpectedSid) { throw 'Wrong test-user identity' }
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Test user is elevated' }
$env:USERPROFILE = [Environment]::GetFolderPath('UserProfile')
$env:HOME = $env:USERPROFILE
$env:APPDATA = [Environment]::GetFolderPath('ApplicationData')
$env:LOCALAPPDATA = [Environment]::GetFolderPath('LocalApplicationData')
$env:TEMP = $Temp; $env:TMP = $env:TEMP
New-Item -ItemType Directory -Path $env:TEMP -Force | Out-Null
foreach ($name in @('GITHUB_TOKEN', 'GH_TOKEN', 'ACTIONS_RUNTIME_TOKEN', 'ACTIONS_ID_TOKEN_REQUEST_TOKEN')) {
    Remove-Item -LiteralPath ('Env:' + $name) -ErrorAction SilentlyContinue
}
$client = New-Object Net.Sockets.TcpClient
$connected = $false
try {
    $pending = $client.ConnectAsync('1.1.1.1', 443)
    if ($pending.Wait(4000)) { $connected = $client.Connected }
} catch {} finally { $client.Dispose() }
if ($connected) { throw 'Test user unexpectedly has external network access' }
$listener = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0)
$local = New-Object Net.Sockets.TcpClient
try {
    $listener.Start()
    $pending = $local.ConnectAsync('127.0.0.1', $listener.LocalEndpoint.Port)
    if (-not $pending.Wait(4000) -or -not $local.Connected) { throw 'Local daemon IPC is unavailable' }
    $accepted = $listener.AcceptTcpClient(); $accepted.Dispose()
} finally { $local.Dispose(); $listener.Stop() }
$proof = @{user_sid=$identity.User.Value; external_denied=$true; loopback_allowed=$true;
           user_profile=$env:USERPROFILE; elevated=$false} | ConvertTo-Json -Compress
Write-Output ('WPILIB_OFFLINE_PROOF ' + $proof)
$requestData = Get-Content -LiteralPath $Request -Raw | ConvertFrom-Json
Set-Location -LiteralPath $requestData.cwd
function Quote-Argument([string]$value) {
    # Preserve embedded quotes and trailing backslashes using the Windows CRT
    # convention instead of PowerShell 5's legacy native argument conversion.
    $quoted = [regex]::Replace($value, '(\\*)"', '$1$1\"')
    $quoted = [regex]::Replace($quoted, '(\\+)$', '$1$1')
    return '"' + $quoted + '"'
}
$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = $requestData.executable
$start.Arguments = (@($requestData.arguments | ForEach-Object { Quote-Argument $_ }) -join ' ')
$start.WorkingDirectory = $requestData.cwd
$start.UseShellExecute = $false
$process = [Diagnostics.Process]::Start($start)
$process.WaitForExit()
exit $process.ExitCode
'@ | Set-Content -LiteralPath $worker -Encoding utf8

function Runner-Connected {
    $client = New-Object Net.Sockets.TcpClient
    try {
        $pending = $client.ConnectAsync('1.1.1.1', 443)
        if (-not $pending.Wait(5000) -or -not $client.Connected) { throw 'Runner control account has no network access' }
    } finally { $client.Dispose() }
}
try {
    Runner-Connected
    $before = @(Get-NetFirewallProfile | Sort-Object Name | ForEach-Object { $_.Name + ':' + $_.DefaultOutboundAction })
    $password = ConvertTo-SecureString ('W!9' + [Guid]::NewGuid().ToString('N')) -AsPlainText -Force
    New-LocalUser -Name $username -Password $password -AccountNeverExpires -PasswordNeverExpires | Out-Null
    $created = $true
    $account = Get-LocalUser -Name $username; $sid = $account.SID.Value
    Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $username
    $credential = New-Object Management.Automation.PSCredential("$env:COMPUTERNAME\$username", $password)
    foreach ($group in @(@{paths=@($requestData.read_paths) + @($work); rights='ReadAndExecute'},
                         @{paths=@($requestData.write_paths) + @($scratch); rights='Modify'})) {
        foreach ($path in $group.paths) {
            if (-not (Test-Path -LiteralPath $path)) { New-Item -ItemType Directory -Path $path | Out-Null }
            $acl = Get-Acl -LiteralPath $path
            $changedAcls += @{path=$path; acl=(Get-Acl -LiteralPath $path)}
            $access = New-Object Security.AccessControl.FileSystemAccessRule($account.SID, $group.rights, 'ContainerInherit,ObjectInherit', 'None', 'Allow')
            $acl.AddAccessRule($access); Set-Acl -LiteralPath $path -AclObject $acl
        }
    }
    New-NetFirewallRule -Name $rule -DisplayName $rule -Direction Outbound -Action Block `
        -Profile Any -LocalUser "D:(A;;CC;;;$sid)" | Out-Null
    $filter = Get-NetFirewallRule -Name $rule | Get-NetFirewallSecurityFilter
    $descriptor = New-Object Security.AccessControl.RawSecurityDescriptor($filter.LocalUser)
    if ($descriptor.DiscretionaryAcl.Count -ne 1 -or $descriptor.DiscretionaryAcl[0].SecurityIdentifier.Value -ne $sid) {
        throw 'Firewall principal differs from the disposable user'
    }
    Runner-Connected
    $result.runner_connected_during_isolation = $true
    $job = New-Object OfflineJob
    $arguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $worker + '"'),
                  '-Request', ('"' + $childRequest + '"'), '-ExpectedSid', $sid,
                  '-Go', ('"' + $go + '"'), '-Temp', ('"' + (Join-Path $scratch 'temp') + '"'))
    $child = Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" `
        -ArgumentList $arguments -Credential $credential -LoadUserProfile -WorkingDirectory $work `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    $job.Assign($child.Handle)
    New-Item -ItemType File -Path $go | Out-Null
    if (-not $child.WaitForExit([int]$requestData.timeout_seconds * 1000)) { throw 'Offline acceptance exceeded its deadline' }
    $result.exit_code = $child.ExitCode
    $job.Dispose(); $job = $null
    $child.WaitForExit()
    # This stream is captured by the controller in its protected directory.
    # Never reopen a user-writable proof path with the controller's privileges.
    $proofLines = @(Get-Content -LiteralPath $stdout | Where-Object { $_.StartsWith('WPILIB_OFFLINE_PROOF ') })
    if ($proofLines.Count -lt 1) { throw 'Test user did not establish network isolation' }
    $result.proof = $proofLines[0].Substring('WPILIB_OFFLINE_PROOF '.Length) | ConvertFrom-Json
    if ($child.ExitCode -ne 0) { throw ('Offline acceptance failed with exit code ' + $child.ExitCode) }
    $result.status = 'passed'
} catch {
    $result.status = 'failed'; $result.error = [string]$_
    throw
} finally {
    if ($job) { $job.Dispose() }
    if ($child) { $child.WaitForExit(10000) | Out-Null }
    Get-NetFirewallRule -Name $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    for ($index = $changedAcls.Count - 1; $index -ge 0; $index--) {
        $entry = $changedAcls[$index]
        if (Test-Path -LiteralPath $entry.path) {
            $safe = $true
            $ancestor = Get-Item -LiteralPath $entry.path -Force
            while ($ancestor) {
                if ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) { $safe = $false; break }
                $ancestor = $ancestor.Parent
            }
            if ($safe) { Set-Acl -LiteralPath $entry.path -AclObject $entry.acl }
            else { $result.status='failed'; $result.error='Acceptance replaced an ACL-controlled path with a reparse point' }
        }
    }
    if ($created) { Remove-LocalUser -Name $username }
    foreach ($log in @($stdout, $stderr)) {
        if (Test-Path -LiteralPath $log) {
            Copy-Item -LiteralPath $log -Destination ($reportPath + '.' + [IO.Path]::GetFileName($log))
            Get-Content -LiteralPath $log
        }
    }
    if ($before) {
        $after = @(Get-NetFirewallProfile | Sort-Object Name | ForEach-Object { $_.Name + ':' + $_.DefaultOutboundAction })
        if (Compare-Object $before $after) { $result.status='failed'; $result.error='Machine default firewall policy changed' }
    }
    $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $reportPath -Encoding utf8
}
if ($result.status -ne 'passed') { throw $result.error }
