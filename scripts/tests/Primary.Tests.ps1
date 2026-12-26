# Exercise the handoff decision functions with fake Windows and CLI state.
# The script entry point, UAC, scheduled startup and desktop shortcuts are never invoked.
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '..\Start-RoviaPrimary.ps1'
$ast = [Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$null, [ref]$null)
$allowed = 'Get-CheckedPair','Restore-Previous','Get-LoginArguments'
foreach ($node in $ast.FindAll({param($part) $part -is [Management.Automation.Language.FunctionDefinitionAst]}, $false)) {
    if ($node.Name -in $allowed) { . ([scriptblock]::Create($node.Extent.Text)) }
}
$plan = @{ clientId = 17; listenerId = 21; bypass = '<local>' }
$root = 'C:\Program Files\Rovia\R15.3'
$managedLogin = $true
$app = "$root\15.3.1"
function Disable-RoviaLogon { $script:events += 'disable-task' }
$core = 'old-backend'
$registry = 'simulated-registry'
$desktop = 'simulated-desktop'
$old = 'C:\previous\dummy.exe'
$enabled = 'no-file'
$week = 'no-samples'
$cli = 'Test-FakeCli'
$script:listener = @{ Path = $core; Id = 21; SessionId = 5 }
$script:client = @{ Id = 17; SessionId = 5 }
$script:parent = 17
$script:events = @()
function Test-Original { }
function Get-Listener { $script:listener }
function Get-Previous { $script:client }
function Get-CimInstance { @{ ParentProcessId = $script:parent } }
function Get-ItemProperty { @{ ProxyServer = '127.0.0.1:10808'; ProxyEnable = 1 } }
function Set-ItemProperty { $script:events += 'restore-proxy' }
function Get-Process { }
function Test-Path { return $false }
function Remove-Item { throw 'Unexpected file operation' }
function Start-Sleep { }
function Test-Proxy { return $true }
function Write-Stage([string]$Step) { $script:events += $Step }
function Start-Process {
    if ($script:listener) { throw 'Attempted duplicate listener' }
    $script:listener = @{ Path = $core }
    $script:events += 'launch'
}
function Test-FakeCli($operation) {
    $global:LASTEXITCODE = 0
    if ($operation -eq 'status') { return '{"result":{"isRunning":true}}' }
    if ($operation -ne 'disconnect') { throw 'Unexpected command' }
    $script:events += 'disconnect'
    $script:listener = $null
}
function Assert-Refusal([scriptblock]$Attempt) {
    $blocked = $false
    try { $null = & $Attempt } catch { $blocked = $true }
    if (!$blocked -or $script:events.Count) { throw 'Unsafe transition' }
}
if ((Get-CheckedPair).client.Id -ne 17) { throw 'Expected pair missing' }
$script:parent = 18
Assert-Refusal { Get-CheckedPair }
$script:parent = 17
$script:listener.Path = 'another-owner'
Assert-Refusal { Get-CheckedPair }
Assert-Refusal { Restore-Previous }
$script:listener = $null
$script:client = $null
Restore-Previous
if (($script:events -join ',') -ne 'disable-task,disconnect,launch,restore-proxy,restore-proxy,restore-proxy,previous-verified') {
    throw 'Missing rollback evidence'
}
'Offline primary handoff checks passed.'
