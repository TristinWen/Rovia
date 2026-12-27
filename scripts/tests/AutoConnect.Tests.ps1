# Tests use only a temporary directory, inert shell links and fake scheduled tasks.
$ErrorActionPreference = 'Stop'
$folder = Join-Path $PSScriptRoot '..'
. "$folder\RoviaSignIn.ps1"
$ast = [Management.Automation.Language.Parser]::ParseFile("$folder\Set-RoviaAutoConnect.ps1", [ref]$null, [ref]$null)
foreach ($fn in $ast.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst]}, $false)) {
    if ($fn.Name -in 'Get-LoginTask','Test-TrayEntry','Get-PolicyCode','Add-Policy','Remove-Policy') {
        . ([scriptblock]::Create($fn.Extent.Text))
    }
}
$root = Join-Path ([IO.Path]::GetTempPath()) ('rovia-signin-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($root)
$flag = "$root\auto-connect.enabled"
$app = $root
$login = "$root\test.lnk"
$ps = "$PSHOME\powershell.exe"
$sid = 'S-1-5-21-1-2-3-1001'
$name = 'test only'
$acl = [Security.AccessControl.FileSecurity]::new()
$acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
function Get-Acl { $acl }
function Get-ScheduledTask { $script:task }
function Test-RoviaTaskDefinition { $script:owned }
function Start-ScheduledTask { throw 'Unexpected task start' }
function Start-Process { throw 'Unexpected process' }
function Register-RoviaLogon {
    $script:task = @{ TaskName=$name; State='Ready'; Settings=@{Enabled=$true}; Triggers=@(@{Enabled=$true}) }
}
function Disable-ScheduledTask {
    if ([IO.File]::Exists($flag)) { throw 'Must revoke consent first' }
    $script:task.State = 'Disabled'
    $script:task.Settings.Enabled = $false
}
function Enable-ScheduledTask {
    $script:task.State = 'Ready'
    $script:task.Settings.Enabled = $true
}
function Assert-Policy([int]$Expected) {
    if ((Get-PolicyCode) -ne $Expected) { throw "Expected $Expected" }
}
$script:task = $null
$script:owned = $true
try {
    [IO.File]::WriteAllText("$root\sign-in.enabled",'15.3.1')
    Assert-Policy 20
    Add-Policy
    Assert-Policy 21
    [IO.File]::Delete($flag)
    Assert-Policy 22
    Remove-Policy
    Assert-Policy 20
    Add-Policy
    Assert-Policy 21
    $script:task.Triggers[0].Enabled = $false
    Assert-Policy 22
    Remove-Policy
    Assert-Policy 20
    $blocked = $false
    try { Add-Policy } catch { $blocked = $true }
    if (!$blocked -or [IO.File]::Exists($flag) -or [IO.File]::Exists($login)) { throw 'Partial opt-in survived' }
    Assert-Policy 20
    $script:owned = $false
    $blocked = $false
    try { Add-Policy } catch { $blocked = $true }
    if (!$blocked -or $script:task.State -ne 'Disabled') { throw 'Unrelated task modified' }
    'Auto-connect policy tests passed.'
} finally {
    foreach ($file in $login,$flag,"$root\primary.enabled","$root\sign-in.enabled") { [IO.File]::Delete($file) }
    [IO.Directory]::Delete($root)
}
