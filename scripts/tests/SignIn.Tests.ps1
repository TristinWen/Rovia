# Offline checks. No task registration, application launch or changes to Windows.
$ErrorActionPreference = 'Stop'
$folder = Join-Path $PSScriptRoot '..'
. "$folder\RoviaSignIn.ps1"
$ast = [Management.Automation.Language.Parser]::ParseFile("$folder\Start-RoviaHost.ps1", [ref]$null, [ref]$null)
foreach ($node in $ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] },$false)) {
    if ($node.Name -eq 'Invoke-RoviaSignIn') { . ([scriptblock]::Create($node.Extent.Text)) }
}
$script:launches = 0
$script:delays = 0
function Get-HostDisposition { $script:state }
function Start-VerifiedHost {
    $script:launches++
    if ($script:launches -eq 3) { $script:state = 'existing'; return $true }
    return $false
}
function Start-Sleep { $script:delays++ }
foreach ($case in 'disabled','occupied','existing') {
    $script:state = $case
    if ((Invoke-RoviaSignIn) -ne $case -or $script:launches -ne 0) { throw 'Duplicate or conflicting host' }
}
$script:state = 'start'
if ((Invoke-RoviaSignIn) -ne 'connected' -or $script:launches -ne 3 -or $script:delays -ne 2) { throw 'Transient network failure' }
$script:state = 'start'
if ((Invoke-RoviaSignIn) -ne 'unavailable' -or $script:launches -ne 9) { throw 'Unbounded retry' }
$here = 'C:\Program Files\Rovia\R15.3\15.3.1'
$who = [Security.Principal.WindowsIdentity]::GetCurrent()
$action = New-ScheduledTaskAction -Execute "$PSHOME\powershell.exe" -Argument (Get-RoviaLaunchArguments $here) -WorkingDirectory $here
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $who.Name
$principal = New-ScheduledTaskPrincipal -UserId $who.User.Value -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero)
$spec = New-ScheduledTask -Action $action -Trigger $trigger -Principal $principal -Settings $settings
if (!(Test-RoviaTaskDefinition $spec $here $who.User.Value)) { throw 'Task definition not recognized' }
if (Test-RoviaTaskDefinition $spec $here 'S-1-5-18') { throw 'Unexpected account' }
if (Test-RoviaTaskDefinition $spec 'C:\other' $who.User.Value) { throw 'Unexpected command' }
if ((Get-RoviaTrayArguments $here) -match 'RunAs|Request-Rovia|Host.ps1') { throw 'Privileged tray' }
'Login and startup checks passed.'
