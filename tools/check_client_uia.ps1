# Exercise the shipped Windows GUI through UI Automation, not application test hooks.
# Run with Windows PowerShell 5.1: powershell -NoProfile -MTA -File ...
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$App,
    [Parameter(Mandatory = $true)][string]$Work,
    [Parameter(Mandatory = $true)][string]$Report,
    [int]$TimeoutSeconds = 30
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$applicationPath = (Resolve-Path -LiteralPath $App).Path
$workPath = [IO.Path]::GetFullPath($Work)
$reportPath = [IO.Path]::GetFullPath($Report)
if ((Test-Path -LiteralPath $workPath) -or $TimeoutSeconds -le 0) {
    throw 'Requires a fresh work directory and a positive timeout'
}
[IO.Directory]::CreateDirectory($workPath) | Out-Null
$installation = Join-Path $workPath 'installation'
$config = Join-Path $workPath 'network.json'
$configText = '{"schema":1,"proxy_mode":"manual","proxy_url":"http://proxy.example.org:8080"}'
[IO.File]::WriteAllText($config, $configText)
$checks = [Collections.Generic.List[string]]::new()
$result = [ordered]@{
    schema = 1
    platform = 'windows-x64'
    bridge = 'UIAutomation'
    application_sha256 = (Get-FileHash -LiteralPath $applicationPath -Algorithm SHA256).Hash.ToLowerInvariant()
    checks = $checks
    status = 'failed'
}
$launcher = $null
$guiPid = $null
$window = $null

function Require([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}
function Wait-Element([scriptblock]$Find, [string]$Description) {
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($launcher.HasExited) { throw "Application exited before $Description" }
        try {
            $found = & $Find
            if ($null -ne $found) { return $found }
        } catch [System.Windows.Automation.ElementNotAvailableException] {
            # A window can disappear while opening or dismissing a modal dialog.
        }
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out waiting for $Description"
}
function Find-Control($Root, [string]$Name, $Type) {
    $conditions = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $Type)
    )
    return $Root.FindFirst([Windows.Automation.TreeScope]::Descendants, $conditions)
}
function Top-Window([string]$Name, [int]$ProcessId) {
    $conditions = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name),
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)
    )
    # Never search all desktop descendants: only our process's top-level windows.
    return [Windows.Automation.AutomationElement]::RootElement.FindFirst(
        [Windows.Automation.TreeScope]::Children, $conditions)
}
function Network-Dialog {
    $dialog = Top-Window 'Network settings' $guiPid
    if ($null -ne $dialog) { return $dialog }
    # UIA may attach an owned modal window below its owner rather than desktop.
    return Find-Control $window 'Network settings' ([Windows.Automation.ControlType]::Window)
}
function Invoke-Control($Element) {
    Require ($null -ne $Element) 'Missing accessible action'
    $pattern = $Element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
    $pattern.Invoke()
}

try {
    $start = [Diagnostics.ProcessStartInfo]::new($applicationPath)
    $start.UseShellExecute = $false
    $start.Arguments = '--root "' + $installation + '"'
    # These credentials and settings belong only to the disposable child process.
    foreach ($key in @($start.EnvironmentVariables.Keys)) {
        if ($key.StartsWith('WPILIB_')) { $start.EnvironmentVariables.Remove($key) }
    }
    $start.EnvironmentVariables['WPILIB_NETWORK_CONFIG'] = $config
    $start.EnvironmentVariables['WPILIB_PROXY_USER'] = 'uia-fixture'
    $secret = 'disposable-uia-password'
    $start.EnvironmentVariables['WPILIB_PROXY_PASSWORD'] = $secret
    $launcher = [Diagnostics.Process]::Start($start)
    $child = Wait-Element {
        Get-CimInstance Win32_Process -Filter "ParentProcessId = $($launcher.Id) AND Name = 'wpilib-client.exe'" |
            Select-Object -First 1
    } 'private GUI process'
    $guiPid = [int]$child.ProcessId
    $window = Wait-Element { Top-Window 'WPILib Manager' $guiPid } 'native application window'
    $checks.Add('native-application-registered')
    $folder = Wait-Element {
        Find-Control $window 'Installation folder' ([Windows.Automation.ControlType]::Edit)
    } 'named installation folder'
    Require (-not $folder.Current.IsPassword) 'Ordinary installation folder has a password role'
    $folderValue = $folder.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    Require (-not $folderValue.Current.IsReadOnly) 'Installation folder is not accessibly editable'
    Require ($folderValue.Current.Value -eq $installation) 'Installation folder value is incorrect'
    $checks.Add('named-editable-installation-folder')
    $network = Find-Control $window ('Network settings' + [char]0x2026) ([Windows.Automation.ControlType]::Button)
    Invoke-Control $network
    $dialog = Wait-Element { Network-Dialog } 'network settings dialog'
    $checks.Add('external-action-opens-dialog')
    $password = Wait-Element {
        Find-Control $dialog 'Proxy password for this session' ([Windows.Automation.ControlType]::Edit)
    } 'named password field'
    Require $password.Current.IsEnabled 'Password field is disabled in manual proxy mode'
    $value = $password.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    Require (-not $value.Current.IsReadOnly) 'Password has no accessible editing'
    Require ($value.Current.Value -eq '') 'Password readable through UI Automation'
    $value.SetValue('replacement-uia-fixture')
    Require ($value.Current.Value -eq '') 'Edited password readable through UI Automation'
    $descendants = $password.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)
    Require ($descendants.Count -eq 0) 'Password exposes template text descendants'
    $text = $null
    if ($password.TryGetCurrentPattern([Windows.Automation.TextPattern]::Pattern, [ref]$text)) {
        Require ($text.DocumentRange.GetText(-1) -eq '') 'Password readable through TextPattern'
    }
    # Value privacy and the OS protected role are independent requirements.
    $result['password_role'] = $password.Current.IsPassword
    Require $password.Current.IsPassword 'Password lacks the native protected role'
    $checks.Add('password-has-native-protected-role')
    $checks.Add('password-editable-without-value-or-text-readback')
    Invoke-Control (Find-Control $dialog 'Cancel' ([Windows.Automation.ControlType]::Button))
    Wait-Element {
        if ($null -eq (Network-Dialog)) { return $true }
        return $null
    } 'dialog dismissal' | Out-Null
    Require ([IO.File]::ReadAllText($config) -eq $configText) 'Cancel saved network settings'
    Require (-not (Test-Path -LiteralPath $installation)) 'Accessibility check modified installation'
    $checks.Add('external-cancel-preserves-settings')
    $result['status'] = 'passed'
} catch {
    $result['error'] = $_.Exception.Message
    if ($null -ne $window) {
        try {
            $nodes = $window.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)
            $result['controls'] = @($nodes | Select-Object -First 200 | ForEach-Object {
                $name = $_.Current.Name.Replace('disposable-uia-password', '[redacted]').Replace('replacement-uia-fixture', '[redacted]')
                @{ name = $name; control_type = $_.Current.ControlType.ProgrammaticName;
                   enabled = $_.Current.IsEnabled; offscreen = $_.Current.IsOffscreen }
            })
        } catch { $result['diagnostic_error'] = 'Accessibility tree unavailable after failure' }
    }
    throw
} finally {
    if ($null -ne $window) {
        try {
            $pattern = $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern)
            $pattern.Close()
        } catch { }
    }
    if ($null -ne $launcher -and -not $launcher.HasExited) {
        if (-not $launcher.WaitForExit(5000)) {
            # Terminate only the launched application tree, never other installed managers.
            & "$env:SystemRoot\System32\taskkill.exe" /PID $launcher.Id /T /F | Out-Null
        }
    }
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($reportPath)) | Out-Null
    [IO.File]::WriteAllText($reportPath, ($result | ConvertTo-Json -Depth 8))
}
$result | ConvertTo-Json -Depth 8
