#requires -Version 5.1
#requires -RunAsAdministrator
# Install the checked Windows package for the currently signed-in user, then hand off 10808.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$Sha256,
    [Parameter(Mandatory)][string]$Previous
)
$ErrorActionPreference = 'Stop'
$target = "$env:ProgramFiles\Rovia\R15.3"
$old = (Get-Item -LiteralPath $Previous).FullName
$source = Join-Path $env:LOCALAPPDATA 'Rovia'
$selection = Join-Path $source 'R15.3\staged\selection.json'
$staged = Get-Content -LiteralPath $selection -Raw -Encoding UTF8 | ConvertFrom-Json
$catalog = Get-Content -LiteralPath "$source\nodes.json" -Raw -Encoding UTF8 | ConvertFrom-Json
if ($staged.id -notmatch '^[a-f0-9]{24,32}$' -or $staged.id -notin $catalog.Id -or
    !(Test-Path -LiteralPath "$source\routing.json")) { throw 'Check the staged migration' }
if ((Split-Path -Leaf $old) -ne 'v2rayN.exe') { throw 'Invalid client' }
if (Test-Path -LiteralPath $target) { throw 'Existing installation' }
if ((Test-Path -LiteralPath "$env:ProgramFiles\Rovia") -and
    ((Get-Item -LiteralPath "$env:ProgramFiles\Rovia").Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Unexpected installation root'
}
$client = @(Get-Process -Name v2rayN)
$listener = @(Get-NetTCPConnection -LocalPort 10808 -State Listen)
if ($client.Count -ne 1 -or $client[0].Path -ne $old -or $listener.Count -ne 1) { throw 'Check the previous client' }
$reg = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
$plan = @{
    sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    preferred = $staged.id
    previous = $old
    previousHash = (Get-FileHash -LiteralPath $old).Hash
    coreHash = (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $old) 'bin\xray\xray.exe')).Hash
    clientId = $client[0].Id
    listenerId = $listener[0].OwningProcess
    bypass = $reg.ProxyOverride
}
$folder = [Environment]::GetFolderPath('DesktopDirectory')
$links = @{ 'Open' = "$folder\Rovia.lnk"; 'Rollback' = "$folder\Rovia - Back to v2rayN.lnk" }
foreach ($link in $links.Values) { if (Test-Path -LiteralPath $link) { throw 'Shortcut already exists' } }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$null = [IO.Directory]::CreateDirectory("$target\core")
$copy = "$target\payload.zip"
Copy-Item -LiteralPath $Archive -Destination $copy
if ((Get-FileHash -LiteralPath $copy).Hash -ne $Sha256) { throw 'Archive verification failed' }
[IO.Compression.ZipFile]::ExtractToDirectory($copy, $target)
Remove-Item -LiteralPath $copy
foreach ($entry in Get-ChildItem -LiteralPath "$target\Rovia" -Force) {
    Move-Item -LiteralPath $entry.FullName -Destination $target
}
[IO.Directory]::Delete("$target\Rovia")
Copy-Item -LiteralPath "$source\bin\sing-box.exe" -Destination "$target\core\sing-box.exe"
foreach ($script in 'Watch-Rovia.ps1','Start-RoviaPrimary.ps1','Request-Rovia.ps1') {
    Copy-Item -LiteralPath "$PSScriptRoot\$script" -Destination "$target\$script"
}
[IO.File]::WriteAllText("$target\primary.json", ($plan | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
$runtime = & "$target\rovia.exe" runtime-info | ConvertFrom-Json
if ($runtime.ProductVersion -notin '15.3.0.0','15.3.1.0') { throw 'Unexpected installed version' }
$shell = New-Object -ComObject WScript.Shell
foreach ($key in $links.Keys) {
    $link = $shell.CreateShortcut($links[$key])
    $link.TargetPath = "$PSHOME\powershell.exe"
    $link.Arguments = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\Request-Rovia.ps1" -Action {1}' -f $target,$key
    $link.IconLocation = if ($key -eq 'Open') { "$target\Rovia.Desktop.exe,0" } else { "$old,0" }
    $link.WorkingDirectory = $target
    $link.WindowStyle = 7
    $link.Save()

}
& "$target\Start-RoviaPrimary.ps1" -Action Takeover
if ($LASTEXITCODE -ne 0) { exit 1 }
& "$target\Start-RoviaPrimary.ps1" -Action Check
