#requires -Version 5.1
# Only a user setting changes sign-in. This script never runs a task or changes a live connection.
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Status','Enable','Disable')][string]$Action)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Rovia\R15.3'
$app = "$root\15.3.1"
if ($PSScriptRoot -ne "$app\scripts" -or ![Environment]::Is64BitProcess) { throw 'Unexpected installation' }
$env:PSModulePath = "$PSHOME\Modules"
$env:Path = [Environment]::SystemDirectory + ';' + $PSHOME
. "$app\scripts\RoviaSignIn.ps1"
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$sid = $identity.User.Value
$plan = Get-Content -Raw -LiteralPath "$root\primary.json" -Encoding UTF8 | ConvertFrom-Json
if ($plan.sid -ne $sid -or [IO.File]::ReadAllText("$root\sign-in.enabled") -ne '15.3.1') {
    throw 'Unexpected installation owner or version'
}
$flag = "$root\auto-connect.enabled"
$login = Join-Path ([Environment]::GetFolderPath('Startup')) 'Rovia R15.3.lnk'
$ps = "$PSHOME\powershell.exe"
$name = Get-RoviaTaskName

function Get-LoginTask {
    $task = Get-ScheduledTask -TaskPath '\' -ErrorAction Stop | Where-Object TaskName -eq $name
    if ($task -and !(Test-RoviaTaskDefinition $task $app $sid)) { throw 'Unexpected task definition' }
    return $task
}
function Test-TrayEntry {
    if (![IO.File]::Exists($login)) { return $false }
    if ([IO.File]::GetAttributes($login) -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid sign-in link' }
    $entry = (New-Object -ComObject WScript.Shell).CreateShortcut($login)
    if ($entry.TargetPath -ne $ps -or $entry.Arguments -cne (Get-RoviaTrayArguments $app) -or
        ([IO.File]::ReadAllBytes($login)[0x15] -band 32)) { throw 'Unrelated startup link' }
    return $true
}
function Get-PolicyCode {
    $task = Get-LoginTask
    $hasLink = Test-TrayEntry
    if ((!$task -or $task.State -eq 'Disabled') -and !$hasLink -and ![IO.File]::Exists($flag)) { return 20 }
    if ($task -and $task.State -in 'Ready','Running','Queued' -and $task.Settings.Enabled -and
        $task.Triggers[0].Enabled -and $hasLink -and (Test-RoviaAutomaticSignIn)) { return 21 }
    return 22
}
function Remove-Policy {
    # Revoke consent first. A leftover task or link alone can never start the proxy.
    [IO.File]::Delete($flag)
    $task = Get-LoginTask
    if ($task -and $task.State -ne 'Disabled') { $null = Disable-ScheduledTask -InputObject $task }
    if (Test-TrayEntry) { [IO.File]::Delete($login) }
}
function Add-Policy {
    if ((Get-PolicyCode) -ne 20) { throw 'Refresh the current setting first' }
    $task = Get-LoginTask
    try {
        if (!$task) { Register-RoviaLogon $app }
        else { $null = Enable-ScheduledTask -InputObject $task }
        $shell = New-Object -ComObject WScript.Shell
        $link = $shell.CreateShortcut($login)
        $link.TargetPath = $ps
        $link.Arguments = Get-RoviaTrayArguments $app
        $link.WorkingDirectory = $app
        $link.IconLocation = "$app\Rovia.Desktop.exe,0"
        $link.WindowStyle = 7
        $link.Save()
        if (!(Test-TrayEntry)) { throw 'Missing tray entry' }
        if (![IO.File]::Exists("$root\primary.enabled")) { [IO.File]::WriteAllText("$root\primary.enabled",'enabled') }
        [IO.File]::WriteAllText($flag, $sid)
        if ((Get-PolicyCode) -ne 21) { throw 'Sign-in not confirmed' }
    } catch {
        Remove-Policy
        throw
    }
}
if ($Action -eq 'Status') { exit (Get-PolicyCode) }
if (![Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $parameters = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}" -Action {1}' -f $PSCommandPath,$Action
    $helper = Start-Process -FilePath $ps -WorkingDirectory $app -Verb RunAs -WindowStyle Hidden -ArgumentList $parameters -PassThru
    $helper.WaitForExit()
    exit $helper.ExitCode
}
$mutex = [Threading.Mutex]::new($false, "Local\Rovia.Primary.$sid")
if (!$mutex.WaitOne(0)) { exit 3 }
try {
    if ($Action -eq 'Enable') { Add-Policy }
    else {
        Remove-Policy
        if ((Get-PolicyCode) -ne 20) { throw 'Opt-out not confirmed' }
    }
} finally {
    $mutex.ReleaseMutex()
    $mutex.Dispose()
}
