#requires -Version 5.1
# Upgrade an existing R15.3 primary installation without disconnecting its host.
# Run from an ordinary 64-bit Windows PowerShell window. Only the installation stage needs UAC.
[CmdletBinding(DefaultParameterSetName='Install')]
param(
    [Parameter(Mandatory,ParameterSetName='Install')][string]$Archive,
    [Parameter(Mandatory,ParameterSetName='Install')][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$Sha256,
    [Parameter(ParameterSetName='Install')][switch]$CheckOnly,
    [Parameter(ParameterSetName='Install')][switch]$InstallHost,
    [Parameter(Mandatory,ParameterSetName='Repair')][switch]$RepairManagement
)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Rovia\R15.3'
$app = "$root\15.3.1"
$ps = "$PSHOME\powershell.exe"
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$admin = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (!$IsWindows -and $PSVersionTable.PSEdition -ne 'Desktop') { throw 'Windows is required' }
if ($PSVersionTable.PSEdition -ne 'Desktop' -or ![Environment]::Is64BitProcess) { throw 'Use Windows PowerShell x64' }
if ($admin -ne $InstallHost.IsPresent) { throw 'Run installer as the interactive user' }
$env:PSModulePath = "$PSHOME\Modules"
$env:PATH = "$env:SystemRoot\System32;$PSHOME"
$plan = Get-Content -Raw -Encoding UTF8 -LiteralPath "$root\primary.json" | ConvertFrom-Json
if ($plan.sid -ne $identity.User.Value -or !(Test-Path -LiteralPath "$root\primary.enabled")) { throw 'Primary inactive or owned by another user' }
if (!$RepairManagement) {
    $Archive = (Get-Item -LiteralPath $Archive).FullName
    if ($Archive.Contains('"') -or (Get-FileHash -LiteralPath $Archive).Hash -ne $Sha256) { throw 'Archive changed' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $package = [IO.Compression.ZipFile]::OpenRead($Archive)
    try {
        foreach ($part in 'Rovia.Desktop.exe','Rovia.Desktop.dll','rovia.exe','rovia.dll','runtime/rovia.exe',
            'runtime/rovia.dll','scripts/RoviaSignIn.ps1','scripts/Start-RoviaHost.ps1','scripts/Start-RoviaTray.ps1',
            'scripts/Start-RoviaPrimary.ps1') {
            if (!$package.GetEntry("Rovia/$part")) { throw 'Package lacks R15.3.1 sign-in support' }
        }
    } finally { $package.Dispose() }
    foreach ($reserved in $app,"$root\upgrade-15.3.1.zip","$root\upgrade-15.3.1","$root\before-sign-in.ps1","$root\sign-in.enabled") {
        if (Test-Path -LiteralPath $reserved) { throw 'Existing installation or unfinished upgrade. Check upgrade.log.' }
    }
}
$login = Join-Path ([Environment]::GetFolderPath('Startup')) 'Rovia R15.3.lnk'
$desk = [Environment]::GetFolderPath('DesktopDirectory')
$open = "$desk\Rovia.lnk"
$menu = [Environment]::GetFolderPath('Programs')
$manage = "$menu\Rovia - Manage.lnk"
$rollback = "$menu\Rovia - Back to v2rayN.lnk"
$oldArgs = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\Request-Rovia.ps1" -Action ' -f $root
$statePath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Rovia\runtime-state.json'
function Confirm-Location([string]$Path) {
    $item = Get-Item -LiteralPath $Path
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Installation links are not allowed' }
    $acl = Get-Acl -LiteralPath $Path
    # Reject installations where a non-administrator could change the privileged action.
    $known = 'S-1-5-18','S-1-5-32-544','S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $known) { throw 'Unsafe installation owner' }
    foreach ($ace in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        if ($ace.AccessControlType -ne 'Allow' -or $ace.IdentityReference.Value -in $known -or
            $ace.PropagationFlags.HasFlag([Security.AccessControl.PropagationFlags]::InheritOnly)) { continue }
        if ([long]$ace.FileSystemRights -band 0x500d0156) { throw 'Writable installation path' }
    }
}
function Get-IdentityStamp {
    $snapshot = Get-Content -Raw -Encoding UTF8 -LiteralPath $statePath | ConvertFrom-Json
    $listener = @(Get-NetTCPConnection -LocalPort 10808 -State Listen)
    if (!$snapshot.IsRunning -or $snapshot.TrafficMode -ne 'tun-proxy' -or $listener.Count -ne 1 -or
        $listener[0].LocalAddress -ne '127.0.0.1' -or $listener[0].OwningProcess -ne $snapshot.BackendProcessId) {
        throw 'Active combined proxy unavailable'
    }
    return "$($snapshot.ProcessId):$($snapshot.HostStartedUtcTicks)/$($snapshot.BackendProcessId):$($snapshot.BackendStartedUtcTicks)"
}
function Write-InstallStage([string]$Message) {
    [IO.File]::AppendAllText("$root\upgrade.log", [DateTimeOffset]::UtcNow.ToString('o') + ' ' + $Message + [Environment]::NewLine)
}
function Install-HostFiles {
    $payload = "$root\upgrade-15.3.1.zip"
    $stage = "$root\upgrade-15.3.1"
    if ((Test-Path -LiteralPath $payload) -or (Test-Path -LiteralPath $stage) -or (Test-Path -LiteralPath $app)) {
        throw 'Existing stage or installation'
    }
    [IO.File]::Copy($Archive,$payload,$false)
    if ((Get-FileHash -LiteralPath $payload).Hash -ne $Sha256) { throw 'Payload mismatch' }
    [IO.Compression.ZipFile]::ExtractToDirectory($payload,$stage)
    foreach ($file in 'Rovia.Desktop.dll','rovia.dll','runtime\rovia.dll') {
        if ([Reflection.AssemblyName]::GetAssemblyName("$stage\Rovia\$file").Version.ToString() -ne '15.3.1.0') {
            throw 'Version mismatch'
        }
    }
    if ((Resolve-Path -LiteralPath "$stage\Rovia").Path -ne "$root\upgrade-15.3.1\Rovia") { throw 'Unexpected stage' }
    [IO.Directory]::Move("$stage\Rovia",$app)
    [IO.Directory]::Delete($stage)
    [IO.File]::Delete($payload)
    $null = [IO.Directory]::CreateDirectory("$root\host-temp")
    foreach ($path in $app,"$app\scripts","$app\scripts\Start-RoviaHost.ps1","$app\rovia.exe","$root\host-temp") {
        Confirm-Location $path
    }
}
function Install-SignIn {
    $stamp = Get-IdentityStamp
    $registered = $false
    $rootScript = "$root\Start-RoviaPrimary.ps1"
    $backup = "$root\before-sign-in.ps1"
    $changed = $false
    try {
        Write-InstallStage 'start'
        Install-HostFiles
        . "$app\scripts\RoviaSignIn.ps1"
        $name = Get-RoviaTaskName
        Write-InstallStage 'package-verified'
        [IO.File]::Copy($rootScript,$backup,$false)
        [IO.File]::Copy("$app\scripts\Start-RoviaPrimary.ps1",$rootScript,$true)
        $changed = $true
        [IO.File]::WriteAllText("$root\sign-in.enabled",'15.3.1')
        Register-RoviaLogon $app
        $registered = $true
        Write-InstallStage 'task-registered'
        # Exercise the real task against the live host. It must attach without replacing either process.
        $before = if (Test-Path -LiteralPath "$root\login.log") { (Get-Item -LiteralPath "$root\login.log").Length } else { 0 }
        Start-ScheduledTask -TaskName $name -TaskPath '\'
        $confirmed = $false
        for ($i = 0; $i -lt 60; $i++) {
            Start-Sleep -Milliseconds 500
            if (!(Test-Path -LiteralPath "$root\login.log") -or (Get-Item -LiteralPath "$root\login.log").Length -le $before) { continue }
            if ((Get-Content -LiteralPath "$root\login.log" -Tail 1) -notlike '* existing') { throw 'Unexpected activation' }
            if ((Get-ScheduledTask -TaskName $name -TaskPath '\').State -ne 'Ready') { continue }
            $confirmed = (Get-ScheduledTaskInfo -TaskName $name -TaskPath '\').LastTaskResult -eq 0
            if ($confirmed) { break }
        }
        if (!$confirmed -or (Get-IdentityStamp) -ne $stamp) { throw 'Login test failed' }
        Write-InstallStage 'task-tested-host-unchanged'
        # Only the old hidden UI may be retired. The detached host, core and sampler stay alive.
        foreach ($window in @(Get-Process -Name Rovia.Desktop -ErrorAction SilentlyContinue)) {
            if ($window.Path -eq "$root\Rovia.Desktop.exe" -and $window.SessionId -eq [Diagnostics.Process]::GetCurrentProcess().SessionId -and
                $window.MainWindowHandle -eq [IntPtr]::Zero -and !$window.HasExited) {
                Stop-Process -InputObject $window -Force
            }
        }
        Write-InstallStage 'installed'
    } catch {
        Write-InstallStage ('error-' + $_.InvocationInfo.ScriptLineNumber + '-' + $_.Exception.GetType().Name)
        if ($registered) { Disable-RoviaLogon $app }
        if ($changed) {
            [IO.File]::Delete("$root\sign-in.enabled")
            [IO.File]::Copy($backup,$rootScript,$true)
        }
        throw
    }
}
foreach ($protected in (Split-Path -Parent $root),$root,"$root\core","$root\core\sing-box.exe","$root\primary.json","$root\Start-RoviaPrimary.ps1") {
    Confirm-Location $protected
}
if ($InstallHost) { Install-SignIn; exit 0 }
$shell = New-Object -ComObject WScript.Shell
function Confirm-Shortcut([string]$Path, [string]$Action) {
    if (!(Test-Path -LiteralPath $Path)) { throw 'Missing shortcut' }
    $link = $shell.CreateShortcut($Path)
    if ($link.TargetPath -ne $ps -or $link.Arguments -ne ($oldArgs + $Action)) { throw 'Unexpected shortcut' }
}
function Write-Shortcut([string]$Path,[string]$Target,[string]$Arguments) {
    $link = $shell.CreateShortcut($Path)
    $link.TargetPath = $Target
    $link.Arguments = $Arguments
    $link.WorkingDirectory = $app
    $link.IconLocation = "$app\Rovia.Desktop.exe,0"
    $link.WindowStyle = if ($Target -eq $ps) { 7 } else { 1 }
    $link.Save()
    $saved = $shell.CreateShortcut($Path)
    if ($saved.TargetPath -ne $Target -or $saved.Arguments -ne $Arguments) { throw 'Shortcut mismatch' }
}
function Replace-RoviaShortcut([string]$Source, [string]$Destination) {
    $backup = $Source + '.bak'
    [IO.File]::Replace($Source, $Destination, $backup)
    [IO.File]::Delete($backup)
}
function Set-ManagementShortcut([string]$Path) {
    $argsOpen = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\Start-RoviaPrimary.ps1" -Action Open' -f $root
    if (Test-Path -LiteralPath $Path) {
        $current = $shell.CreateShortcut($Path)
        if ($current.TargetPath -ne $ps -or $current.Arguments -notin @($argsOpen, ($oldArgs + 'Open'))) {
            throw 'Unrelated shortcut at management path'
        }
    }
    # Create a fresh shell link. Preserve the previous file until Windows can read the new one.
    $tmp = Join-Path (Split-Path -Parent $Path) ('Rovia-' + [Guid]::NewGuid().ToString('N') + '.lnk')
    try {
        $link = $shell.CreateShortcut($tmp)
        $link.TargetPath = $ps
        $link.Arguments = $argsOpen
        $link.WorkingDirectory = $root
        $link.IconLocation = "$app\Rovia.Desktop.exe,0"
        $link.WindowStyle = 1
        $link.Description = 'Manage Rovia connections with Windows administrator approval'
        $link.Save()
        # MS-SHLLINK ShellLinkHeader.LinkFlags: RunAsUser (0x2000).
        # The shell prompts before starting the protected Open action, with no intermediate launcher.
        $bytes = [IO.File]::ReadAllBytes($tmp)
        if ($bytes.Length -lt 76 -or [BitConverter]::ToString($bytes,0,20) -ne
            '4C-00-00-00-01-14-02-00-00-00-00-00-C0-00-00-00-00-00-00-46') { throw 'Invalid link header' }
        $bytes[0x15] = $bytes[0x15] -bor 0x20
        [IO.File]::WriteAllBytes($tmp, $bytes)
        $saved = $shell.CreateShortcut($tmp)
        if ($saved.TargetPath -ne $ps -or $saved.Arguments -cne $argsOpen -or $saved.WorkingDirectory -ne $root -or
            !([IO.File]::ReadAllBytes($tmp)[0x15] -band 0x20)) { throw 'Invalid management shortcut' }
        if ([IO.File]::Exists($Path)) { Replace-RoviaShortcut $tmp $Path }
        else { [IO.File]::Move($tmp, $Path) }
    } finally { if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) } }
}
function Set-ManagementDesktop([string]$Path, [string]$source, [string]$folder) {
    $null = [IO.Directory]::CreateDirectory($folder)
    $copy = Join-Path $folder 'Open-RoviaManagement.ps1'
    $parameters = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}"' -f $copy
    if (Test-Path -LiteralPath $Path) {
        $old = $shell.CreateShortcut($Path)
        $direct = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\Start-RoviaPrimary.ps1" -Action Open' -f $root
        if ($old.TargetPath -ne $ps -or $old.Arguments -notin @($parameters,$direct)) {
            throw 'Unrelated desktop shortcut'
        }
    }
    $sourceHash = (Get-FileHash -LiteralPath $source).Hash
    if (![IO.File]::Exists($copy)) { [IO.File]::Copy($source, $copy, $false) }
    if ((Get-FileHash -LiteralPath $copy).Hash -ne $sourceHash) { throw 'Existing management launcher differs' }
    # Never inherit the elevation flag from an older shortcut on a user-writable script.
    $tmp = Join-Path (Split-Path -Parent $Path) ('Rovia-' + [Guid]::NewGuid().ToString('N') + '.lnk')
    try {
        $link = $shell.CreateShortcut($tmp)
        $link.TargetPath = $ps
        $link.Arguments = $parameters
        $link.IconLocation = "$app\Rovia.Desktop.exe,0"
        $link.WorkingDirectory = $root
        $link.WindowStyle = 1
        $link.Description = 'Show the running Rovia management window or request Windows approval to open it'
        $link.Save()
        $saved = $shell.CreateShortcut($tmp)
        if ($saved.TargetPath -ne $ps -or $saved.Arguments -cne $parameters -or
            ([IO.File]::ReadAllBytes($tmp)[0x15] -band 0x20)) { throw 'Invalid desktop activation shortcut' }
        if ([IO.File]::Exists($Path)) { Replace-RoviaShortcut $tmp $Path }
        else { [IO.File]::Move($tmp, $Path) }
    } finally { if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) } }
}
$helper = Join-Path $PSScriptRoot 'Open-RoviaManagement.ps1'
$folder = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Rovia\R15.3'
$desktopLink = Join-Path $desk ('Rovia ' + [char]0x7ba1 + [char]0x7406 + '.lnk')
if ($RepairManagement) {
    if (![IO.File]::Exists($helper)) { throw 'Keep Open-RoviaManagement.ps1 next to this installer.' }
    foreach ($part in $app,"$app\Rovia.Desktop.exe","$app\scripts","$app\scripts\Start-RoviaPrimary.ps1",
            "$app\scripts\RoviaSignIn.ps1","$root\sign-in.enabled") { Confirm-Location $part }
    if ([IO.File]::ReadAllText("$root\sign-in.enabled") -ne '15.3.1' -or
        (Get-FileHash "$app\scripts\Start-RoviaPrimary.ps1").Hash -ne (Get-FileHash "$root\Start-RoviaPrimary.ps1").Hash) {
        throw 'Missing or mismatched managed installation'
    }
    Set-ManagementShortcut $manage
    Set-ManagementDesktop $desktopLink $helper $folder
    'Management shortcuts ready.'
    exit 0
}
Confirm-Shortcut $login 'Login'
Confirm-Shortcut $open 'Open'
if (Test-Path -LiteralPath $rollback) { Confirm-Shortcut $rollback 'Rollback' }
if (Test-Path -LiteralPath $manage) { throw 'Management shortcut exists' }
$stamp = Get-IdentityStamp
if ($CheckOnly) { 'Package, installation protection, live listener and shortcuts verified.'; exit 0 }
$params = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}" -Archive "{1}" -Sha256 {2} -InstallHost' -f $PSCommandPath,$Archive,$Sha256
try {
    $installer = Start-Process -FilePath $ps -ArgumentList $params -WorkingDirectory $root -Verb RunAs -WindowStyle Hidden -PassThru
} catch {
    $cause = $_.Exception.GetBaseException()
    if ($cause -is [ComponentModel.Win32Exception] -and $cause.NativeErrorCode -eq 1223) {
        Write-Warning 'Windows approval was cancelled or timed out. No changes were made.'
        exit 1223
    }
    throw
}
$installer.WaitForExit()
if ($installer.ExitCode -ne 0 -or !(Test-Path -LiteralPath "$root\sign-in.enabled")) { throw 'Installation incomplete' }
. "$app\scripts\RoviaSignIn.ps1"
Set-ManagementShortcut $manage
if (!(Test-Path -LiteralPath $rollback)) { Write-Shortcut $rollback $ps ($oldArgs + 'Rollback') }
Write-Shortcut $open "$app\Rovia.Desktop.exe" ''
Write-Shortcut $login $ps (Get-RoviaTrayArguments $app)
& "$app\scripts\Start-RoviaTray.ps1"
if ((Get-IdentityStamp) -ne $stamp) { throw 'Unexpected session change' }
# A missing optional helper must never leave the sign-in migration half done.
if ([IO.File]::Exists($helper) -and !(Test-Path -LiteralPath $desktopLink)) {
    try { Set-ManagementDesktop $desktopLink $helper $folder }
    catch { Write-Warning 'Management remains available from the Start menu. Check the desktop link before repairing it.' }
}
'Sign-in verified. Existing proxy retained.'
