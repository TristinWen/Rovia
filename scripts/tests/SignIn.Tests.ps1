# Offline checks. No task registration, application launch or changes to Windows.
$ErrorActionPreference = 'Stop'
$folder = Join-Path $PSScriptRoot '..'
. "$folder\RoviaSignIn.ps1"
& {
    $root = Join-Path ([IO.Path]::GetTempPath()) ('rovia-opt-in-' + [guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($root)
    $sid = 'S-1-5-21-1-2-3-1001'
    $flag = "$root\auto-connect.enabled"
    $acl = [Security.AccessControl.FileSecurity]::new()
    function Get-Acl { $acl }
    function Get-Process { $otherClient }
    function Get-ItemProperty { $proxy }
    function Get-NetTCPConnection { $fakeListeners }
    $otherClient = $false
    $proxy = @{ ProxyEnable = 0 }
    $fakeListeners = @()
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    try {
        foreach ($file in 'Start-RoviaTray.ps1','Start-RoviaHost.ps1') {
            $errors = $null
            $ast = [Management.Automation.Language.Parser]::ParseFile("$folder\$file", [ref]$null, [ref]$errors)
            if ($errors) { throw $errors[0].Message }
            foreach ($node in $ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] },$false)) {
                if ($node.Name -in 'Test-RoviaAutomaticSignIn','Get-HostDisposition','Invoke-RoviaSignIn') {
                    . ([scriptblock]::Create($node.Extent.Text))
                }
            }
            [IO.File]::WriteAllText("$root\primary.enabled",'enabled')
            [IO.File]::WriteAllText("$root\sign-in.enabled",'15.3.1')
            [IO.File]::Delete($flag)
            if (Test-RoviaAutomaticSignIn) { throw "$file opted in by default" }
            foreach ($bad in '',"$sid-1","$sid | extra",($sid + [Environment]::NewLine)) {
                [IO.File]::WriteAllText($flag, $bad)
                if (Test-RoviaAutomaticSignIn) { throw "$file accepted a malformed or foreign identity" }
            }
            [IO.File]::WriteAllText($flag, $sid)
            $acl.SetOwner([Security.Principal.SecurityIdentifier]::new($sid))
            if (Test-RoviaAutomaticSignIn) { throw "$file accepted a user-owned marker" }
            $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
            if (!(Test-RoviaAutomaticSignIn)) { throw "$file rejected explicit opt-in" }
            foreach ($marker in 'primary.enabled','sign-in.enabled') {
                [IO.File]::Delete("$root\$marker")
                if (Test-RoviaAutomaticSignIn) { throw "$file ignored $marker" }
                [IO.File]::WriteAllText("$root\$marker", '15.3.1')
            }
        }
        foreach ($proxy in @(@{ AutoConfigURL = 'https://example.test/pac' },
                             @{ ProxyEnable = 1; ProxyServer = '127.0.0.1:9999' },
                             @{ ProxyEnable = 1; ProxyServer = 'proxy.example:10808' })) {
            if ((Get-HostDisposition) -ne 'disabled') { throw 'Overrode another proxy' }
        }
        $proxy = @{ ProxyEnable = 1; ProxyServer = '127.0.0.1:10808' }
        $otherClient = $true
        if ((Get-HostDisposition) -ne 'disabled') { throw 'Competing client ignored' }
        $otherClient = $false
        $fakeListeners = @(@{ LocalPort = 10808; LocalAddress = '127.0.0.1'; OwningProcess = 1 })
        if ((Get-HostDisposition) -ne 'occupied') { throw 'Unknown owner ignored' }
        $fakeListeners = @()
        if ((Get-HostDisposition) -ne 'start') { throw 'No eligible startup' }
        $attempt = [ref]0
        function Start-VerifiedHost { $attempt.Value++; return $false }
        function Start-Sleep { [IO.File]::Delete($flag) }
        if ((Invoke-RoviaSignIn) -ne 'disabled' -or $attempt.Value -ne 1) { throw 'Retried after opt-out' }
    } finally {
        foreach ($file in 'auto-connect.enabled','sign-in.enabled','primary.enabled') { [IO.File]::Delete("$root\$file") }
        [IO.Directory]::Delete($root)
    }
}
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
