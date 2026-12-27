#requires -Version 5.1
# This is a standard-user startup shortcut. It never starts a tunnel or requests elevation.
$ErrorActionPreference = 'Stop'
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Rovia\R15.3'
$app = "$root\15.3.1"
if ($PSScriptRoot -ne "$app\scripts") { return }
. "$app\scripts\RoviaSignIn.ps1"
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
if (!(Test-RoviaAutomaticSignIn)) { return }
$plan = Get-Content -LiteralPath "$root\primary.json" -Raw -Encoding UTF8 | ConvertFrom-Json
if ($plan.sid -ne $sid) { return }
$env:ROVIA_DATA_DIR = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Rovia'
$env:ROVIA_LISTEN_PORT = '10808'
$env:ROVIA_MODE = 'tun-proxy'
$week = Join-Path $env:ROVIA_DATA_DIR 'R15.3\week'
Start-Process -FilePath "$app\Rovia.Desktop.exe" -WorkingDirectory $app -WindowStyle Hidden -ArgumentList '--start-in-tray'

# Only resume an existing week. Watch-Rovia also takes an exclusive lock at startup.
if (!(Test-Path -LiteralPath "$week\window.json") -or (Test-Path -LiteralPath "$week\stop.flag")) { return }
if (Test-Path -LiteralPath "$week\summary.json") {
    $summary = Get-Content -LiteralPath "$week\summary.json" -Raw | ConvertFrom-Json
    if ($summary.phase -in 'complete','stopped') { return }
}
try {
    $lock = [IO.File]::Open("$week\running.lock", 'OpenOrCreate', 'ReadWrite', 'None')
    $lock.Dispose()
} catch [IO.IOException] {
    if (($_.Exception.HResult -band 65535) -eq 32) { return }
    throw
}
$arguments = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\Watch-Rovia.ps1" -OutputDirectory "{1}"' -f $root,$week
if (Test-RoviaAutomaticSignIn) {
    Start-Process -FilePath "$PSHOME\powershell.exe" -WorkingDirectory $root -WindowStyle Hidden -ArgumentList $arguments
}
