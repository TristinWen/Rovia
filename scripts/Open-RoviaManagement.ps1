#requires -Version 5.1
# Ordinary user launcher. Only the fixed Program Files Open action is elevated by Windows.
$ErrorActionPreference = 'Stop'

function Get-ManagementSignal([string]$Directory) {
    # Keep in sync with DesktopLaunch.ActivationName(directory, administrator: true).
    $full = [IO.Path]::GetFullPath($Directory).TrimEnd('\').ToUpperInvariant()
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($full)) } finally { $sha.Dispose() }
    'Local\Rovia.Desktop.Admin.' + [BitConverter]::ToString($hash,0,12).Replace('-','').ToLowerInvariant()
}
function Show-ExistingManagement([string]$Name) {
    try { $signal = [Threading.EventWaitHandle]::OpenExisting($Name) }
    catch [Threading.WaitHandleCannotBeOpenedException] { return $false }
    catch [UnauthorizedAccessException] { return $false }
    try { return $signal.Set() } finally { $signal.Dispose() }
}
function New-ManagementStart([string]$RootPath) {
    # Only the admin-owned entry point can run elevated. No parameters come from a shortcut.
    $start = [Diagnostics.ProcessStartInfo]::new("$PSHOME\powershell.exe")
    $start.Arguments = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\Start-RoviaPrimary.ps1" -Action Open' -f $RootPath
    $start.WorkingDirectory = $RootPath
    $start.UseShellExecute = $true
    $start.Verb = 'runas'
    return $start
}
function Open-Management {
    $root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Rovia\R15.3'
    $data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Rovia'
    if (![IO.File]::Exists("$root\primary.enabled") -or ![IO.File]::Exists("$root\sign-in.enabled")) {
        throw 'Inactive installation'
    }
    $name = Get-ManagementSignal $data
    if (Show-ExistingManagement $name) { return }

    $start = New-ManagementStart $root
    $launcher = [Diagnostics.Process]::Start($start)
    try {
        if ($launcher -and (!$launcher.WaitForExit(15000) -or $launcher.ExitCode -ne 0)) {
            throw 'Open action failed'
        }
    } finally { if ($launcher) { $launcher.Dispose() } }
    # A newly started window may already be in the tray. The event can only request Show.
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 250
        if (Show-ExistingManagement $name) { return }
    }
    throw 'Management did not signal readiness'
}
try { Open-Management } catch {
    $cause = $_.Exception.GetBaseException()
    if ($cause -is [ComponentModel.Win32Exception] -and $cause.NativeErrorCode -eq 1223) { exit 1223 }
    $null = (New-Object -ComObject WScript.Shell).Popup(
        '无法显示管理窗口。请从开始菜单打开「Rovia - Manage」，在 Windows 提示时点「是」。', 30, 'Rovia 管理', 48)
    exit 1
}
