# No UAC, real client launch, task lookup or changes to the installed program.
$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot '..\Install-RoviaSignIn.ps1'
$ast = [Management.Automation.Language.Parser]::ParseFile($installer,[ref]$null,[ref]$null)
foreach ($node in $ast.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst]}, $false)) {
    if ($node.Name -in 'Confirm-ManualMode','Update-ManualPackage') { . ([scriptblock]::Create($node.Extent.Text)) }
}
$testDir = 'Rovia-update-' + [Guid]::NewGuid().ToString('N')
$root = Join-Path ([IO.Path]::GetTempPath()) $testDir
$app = "$root\15.3.1"
$login = "$root\tray.lnk"
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$plan = @{ sid = $testDir }
$script:state = 'Disabled'
$script:damaged = $false
$script:running = $false
function Get-ScheduledTask { @{ TaskName = 'fixture'; State = $script:state } }
function Get-Process { $script:running }
function Start-Process { throw 'Unexpected process launch' }
function Confirm-Location([string]$Path) {
    if (![IO.Path]::GetFullPath($Path).StartsWith("$root\") -or !(Test-Path -LiteralPath $Path)) { throw 'Unexpected location' }
}
function Write-InstallStage { }
function Install-HostFiles {
    $null = [IO.Directory]::CreateDirectory("$app\scripts")
    [IO.File]::WriteAllText("$app\scripts\RoviaSignIn.ps1",'function Get-RoviaTaskName { "fixture" }; function Test-RoviaTaskDefinition { $true }')
    foreach ($file in 'Start-RoviaPrimary.ps1','Start-RoviaTray.ps1','Set-RoviaAutoConnect.ps1') {
        [IO.File]::WriteAllText("$app\scripts\$file", 'new')
    }
    if ($script:damaged) { throw 'Simulated extraction failure' }
}
function Assert-Blocked {
    $blocked = $false
    try { Confirm-ManualMode } catch { $blocked = $true }
    if (!$blocked) { throw 'Unsafe update allowed' }
}
if (Test-Path -LiteralPath $root) { throw 'Unexpected existing fixture' }
try {
    Install-HostFiles
    [IO.File]::WriteAllText("$root\sign-in.enabled",'15.3.1')
    [IO.File]::WriteAllText("$root\Start-RoviaPrimary.ps1",'old')
    [IO.File]::WriteAllText("$app\old.bin",'original')
    Confirm-ManualMode
    foreach ($path in $login,"$root\primary.enabled","$root\auto-connect.enabled") {
        [IO.File]::WriteAllText($path, 'fixture')
        Assert-Blocked
        [IO.File]::Delete($path)
    }
    $script:state = 'Ready'
    Assert-Blocked
    $script:state = 'Disabled'
    $script:running = $true
    Assert-Blocked
    $script:running = $false
    $script:damaged = $true
    try { Update-ManualPackage; throw 'Damaged update accepted' }
    catch { if ($_.Exception.Message -ne 'Simulated extraction failure') { throw } }
    if (![IO.File]::Exists("$app\old.bin") -or [IO.File]::ReadAllText("$root\Start-RoviaPrimary.ps1") -ne 'old') {
        throw 'Backup not restored'
    }
    $script:damaged = $false
    Update-ManualPackage
    Confirm-ManualMode
    if ([IO.File]::ReadAllText("$root\Start-RoviaPrimary.ps1") -ne 'new') { throw 'Update not installed' }
    'Manual update and recovery checks passed.'
} finally {
    $actual = (Resolve-Path -LiteralPath $root).Path
    if ($actual -eq [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) $testDir)) -and
        (Split-Path -Leaf $actual) -match '^Rovia-update-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
