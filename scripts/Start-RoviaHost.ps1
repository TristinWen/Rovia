#requires -Version 5.1
#requires -RunAsAdministrator
# Fixed task action. No caller-supplied arguments, commands, executable paths or credentials.
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::Combine([Environment]::GetFolderPath('ProgramFiles'), 'Rovia', 'R15.3')
$app = "$root\15.3.1"
if ($args.Count -ne 0 -or $PSScriptRoot -ne "$app\scripts") { throw 'Invalid login context' }
$system = [Environment]::SystemDirectory
$env:PSModulePath = "$PSHOME\Modules"
$env:Path = "$system;$PSHOME"
. "$app\scripts\RoviaSignIn.ps1"
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
if (!(Test-RoviaAutomaticSignIn)) { exit 0 }
$plan = [IO.File]::ReadAllText("$root\primary.json") | ConvertFrom-Json
if ($sid -ne $plan.sid) { throw 'Invalid login identity' }
$cli = "$app\rovia.exe"
$core = "$root\core\sing-box.exe"
$data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Rovia'
$log = "$root\login.log"

function Write-LoginEvent([string]$Code) {
    [IO.File]::AppendAllText($log, [DateTimeOffset]::UtcNow.ToString('o') + ' ' + $Code + [Environment]::NewLine)
}
function Get-HostDisposition {
    if (!(Test-RoviaAutomaticSignIn) -or (Get-Process -Name v2rayN -ErrorAction SilentlyContinue)) { return 'disabled' }
    $proxy = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction Stop
    if ($proxy.AutoConfigURL -or ($proxy.ProxyEnable -and $proxy.ProxyServer -ne '127.0.0.1:10808')) { return 'disabled' }
    # A failed ownership lookup must not be mistaken for an unused port.
    $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object LocalPort -eq 10808)
    if ($listeners.Count -eq 0) { return 'start' }
    if ($listeners.Count -ne 1 -or $listeners[0].LocalAddress -ne '127.0.0.1') { return 'occupied' }
    $owner = Get-Process -Id $listeners[0].OwningProcess -ErrorAction SilentlyContinue
    if (!$owner -or $owner.Path -ne $core) { return 'occupied' }
    $state = Get-Content -Raw -Encoding UTF8 -LiteralPath "$data\runtime-state.json" | ConvertFrom-Json
    $hostProcess = Get-Process -Id $state.ProcessId -ErrorAction SilentlyContinue
    if (!$state.IsRunning -or $state.TrafficMode -ne 'tun-proxy' -or
        $state.BackendProcessId -ne $owner.Id -or $state.BackendStartedUtcTicks -ne $owner.StartTime.ToUniversalTime().Ticks -or
        !$hostProcess -or $hostProcess.Path -notin @($cli,"$root\rovia.exe","$app\runtime\rovia.exe","$root\runtime\rovia.exe") -or
        $state.HostStartedUtcTicks -ne $hostProcess.StartTime.ToUniversalTime().Ticks -or
        $hostProcess.SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId) { return 'occupied' }
    return 'existing'
}
function Start-VerifiedHost {
    # Never inherit user-selected executable paths, profilers or startup hooks.
    $start = [Diagnostics.ProcessStartInfo]::new($cli, 'connect-auto --stable --json')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.WorkingDirectory = $app
    $vars = $start.EnvironmentVariables
    $vars.Clear()
    $vars['SystemRoot'] = [IO.Directory]::GetParent($system).FullName
    $vars['WINDIR'] = $vars['SystemRoot']
    $vars['PATH'] = $env:Path
    $vars['USERPROFILE'] = [Environment]::GetFolderPath('UserProfile')
    $vars['LOCALAPPDATA'] = [Environment]::GetFolderPath('LocalApplicationData')
    $vars['TEMP'] = "$root\host-temp"
    $vars['TMP'] = $vars['TEMP']
    $vars['ROVIA_SING_BOX'] = $core
    $vars['ROVIA_DATA_DIR'] = $data
    $vars['ROVIA_MODE'] = 'tun-proxy'
    $vars['ROVIA_LISTEN_PORT'] = '10808'
    $vars['ROVIA_START_NODE'] = $plan.preferred
    $vars['ROVIA_ADOPT_LISTENER'] = '1'
    $vars['ROVIA_LOG_LEVEL'] = 'warning'
    $vars['ROVIA_ROUTE_POLICY'] = 'stable'
    if ((Get-HostDisposition) -ne 'start') { return $false }
    $p = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $p.StandardOutput.ReadToEndAsync()
        $stderr = $p.StandardError.ReadToEndAsync()
        $p.WaitForExit()
        $null = $stdout.GetAwaiter().GetResult()
        $null = $stderr.GetAwaiter().GetResult()
        return ($p.ExitCode -eq 0)
    } finally { $p.Dispose() }
}
function Invoke-RoviaSignIn {
    for ($i = 0; $i -lt 6; $i++) {
        $decision = Get-HostDisposition
        if ($decision -ne 'start') { return $decision }
        if (Start-VerifiedHost) {
            if ((Get-HostDisposition) -eq 'existing') { return 'connected' }
        }
        if ($i -lt 5) { Start-Sleep -Seconds 12 }
    }
    return 'unavailable'
}
try {
    $result = Invoke-RoviaSignIn
    Write-LoginEvent $result
    if ($result -notin 'existing','connected','disabled') { exit 2 }
} catch {
    Write-LoginEvent ('error-line-' + $_.InvocationInfo.ScriptLineNumber)
    exit 1
}
