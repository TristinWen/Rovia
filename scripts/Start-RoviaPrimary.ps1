#requires -Version 5.1
#requires -RunAsAdministrator
# Run only from the administrator-owned installation, with an administrator-owned primary.json.
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('Takeover','Login','Open','Rollback','Check')][string]$Action)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$plan = Get-Content -LiteralPath "$root\primary.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ($plan.sid -ne $identity.User.Value -or $root -ne "$env:ProgramFiles\Rovia\R15.3") { throw 'Unexpected installation' }
$managedLogin = [IO.File]::Exists("$root\sign-in.enabled")
$app = if ($managedLogin) { "$root\15.3.1" } else { $root }
if ($managedLogin) { . "$app\scripts\RoviaSignIn.ps1" }
$cli = "$app\rovia.exe"
$desktop = "$app\Rovia.Desktop.exe"
$ps = "$PSHOME\powershell.exe"
$old = $plan.previous
$core = Join-Path (Split-Path -Parent $old) 'bin\xray\xray.exe'
$data = Join-Path $env:LOCALAPPDATA 'Rovia'
$week = Join-Path $data 'R15.3\week'
$enabled = "$root\primary.enabled"
$registry = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
$env:ROVIA_DATA_DIR = $data
$env:ROVIA_MODE = 'tun-proxy'
$env:ROVIA_LISTEN_PORT = '10808'
$env:ROVIA_START_NODE = $plan.preferred
$env:ROVIA_SING_BOX = "$root\core\sing-box.exe"
$env:ROVIA_ADOPT_LISTENER = '1'
$env:ROVIA_LOG_LEVEL = 'warning'
$env:ROVIA_ROUTE_POLICY = 'stable'
$env:PSModulePath = "$PSHOME\Modules;$env:ProgramFiles\WindowsPowerShell\Modules"
$env:PATH = "$env:SystemRoot\System32;$env:SystemRoot;$PSHOME"
if (Test-Path "$env:ProgramFiles\Git\usr\bin\openssl.exe") { $env:ROVIA_OPENSSL = "$env:ProgramFiles\Git\usr\bin\openssl.exe" }
$eventLog = "$root\handoff.log"
function Write-Stage([string]$Code) {
    [IO.File]::AppendAllText($eventLog, ([DateTimeOffset]::Now.ToString('o') + ' ' + $Action + ' ' + $Code + [Environment]::NewLine))
}
function Get-Listener {
    $tcp = @(Get-NetTCPConnection -LocalPort 10808 -State Listen -ErrorAction SilentlyContinue)
    if (!$tcp.Count) { return }
    if ($tcp.Count -ne 1 -or $tcp[0].LocalAddress -ne '127.0.0.1') { throw 'Unexpected listener' }
    Get-Process -Id $tcp[0].OwningProcess -ErrorAction Stop
}
function Get-Previous {
    $clients = @(Get-Process -Name v2rayN -ErrorAction SilentlyContinue)
    if (!$clients.Count) { return }
    if ($clients.Count -ne 1 -or $clients[0].Path -ne $old -or
        $clients[0].SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId) { throw 'Unknown client' }
    return $clients[0]
}
function Test-Original {
    if ((Get-FileHash -LiteralPath $old).Hash -ne $plan.previousHash -or
        (Get-FileHash -LiteralPath $core).Hash -ne $plan.coreHash) { throw 'The previous installation changed' }
}
function Test-Proxy {
    # Resolve the destination through the mixed inbound. Never retry without the proxy.
    $code = & "$env:SystemRoot\System32\curl.exe" -q -s --proxy http://127.0.0.1:10808 --noproxy 'localhost' --max-time 10 -o NUL -w '%{response_code}' https://www.google.com/generate_204
    return ($LASTEXITCODE -eq 0 -and $code -eq '204')
}
function Test-Installed {
    $owner = Get-Listener
    if (!$owner -or $owner.Path -ne $env:ROVIA_SING_BOX) { return $false }
    $state = Get-Content -LiteralPath "$data\runtime-state.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $setting = Get-ItemProperty -LiteralPath $registry
    $tun = [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
        Where-Object { $_.Name -eq 'Rovia' -and $_.OperationalStatus -eq 'Up' }
    return ($state.IsRunning -and $state.TrafficMode -eq 'tun-proxy' -and $state.BackendProcessId -eq $owner.Id -and
        $state.BackendStartedUtcTicks -eq $owner.StartTime.ToUniversalTime().Ticks -and
        $setting.ProxyEnable -eq 1 -and $setting.ProxyServer -eq '127.0.0.1:10808' -and $tun -and (Test-Proxy))
}
function Start-Observer {
    if (Test-Path -LiteralPath "$week\stop.flag") { return }
    if (Test-Path -LiteralPath "$week\summary.json") {
        $summary = Get-Content -LiteralPath "$week\summary.json" -Raw | ConvertFrom-Json
        if ($summary.phase -in 'stopped','complete') { return }
    }
    Start-Process -FilePath $ps -WindowStyle Hidden -WorkingDirectory $root -ArgumentList (
        '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\Watch-Rovia.ps1" -OutputDirectory "{1}"' -f $root,$week)
}
function Start-Primary {
    if (!(Get-Listener)) {
        $result = & $cli connect-auto --stable --json
        if ($LASTEXITCODE -ne 0) { throw 'Host startup failed' }
    }
    if (!(Test-Installed) -and !(Test-Installed)) { throw 'Listener validation failed' }
    Write-Stage 'verified'
}
function Restore-Previous {
    Test-Original
    $owner = Get-Listener
    if ($owner -and $owner.Path -notin @($env:ROVIA_SING_BOX,$core)) { throw 'Another proxy owns the port' }
    if (Test-Path -LiteralPath $enabled) { Remove-Item -LiteralPath $enabled }
    if ($managedLogin) { Disable-RoviaLogon $app }
    $loginLink = Join-Path ([Environment]::GetFolderPath('Startup')) 'Rovia R15.3.lnk'
    if (Test-Path -LiteralPath $loginLink) {
        $link = (New-Object -ComObject WScript.Shell).CreateShortcut($loginLink)
        $matchesLogin = $link.Arguments -eq (Get-LoginArguments) -or
            ($managedLogin -and $link.Arguments -eq (Get-RoviaTrayArguments $app))
        if ($link.TargetPath -eq $ps -and $matchesLogin) { Remove-Item -LiteralPath $loginLink }
    }
    if (Test-Path -LiteralPath $week) { [IO.File]::WriteAllText("$week\stop.flag", 'rollback') }
    $status = & $cli status --json | ConvertFrom-Json
    if ($status.result.isRunning) {
        $null = & $cli disconnect --wait --json
        if ($LASTEXITCODE -ne 0) { throw 'Disconnect refused' }
    }
    foreach ($ui in @(Get-Process -Name Rovia.Desktop -ErrorAction SilentlyContinue)) {
        if ($ui.Path -eq $desktop -and $ui.SessionId -eq [Diagnostics.Process]::GetCurrentProcess().SessionId) {
            if ($ui.MainWindowHandle -ne [IntPtr]::Zero) { $null = $ui.CloseMainWindow() }
            # A hidden tray can remain available for inspection, without its proxy host.
        }
    }
    $owner = Get-Listener
    if ($owner -and $owner.Path -ne $core) { throw 'Port still occupied' }
    if (!(Get-Previous)) {
        Start-Process -FilePath $old -WorkingDirectory (Split-Path -Parent $old) -WindowStyle Hidden
    }
    for ($i = 0; $i -lt 45; $i++) {
        Start-Sleep -Milliseconds 800
        $owner = Get-Listener
        if ($owner -and $owner.Path -eq $core -and (Test-Proxy)) {
            $now = Get-ItemProperty -LiteralPath $registry
            if (!$now.AutoConfigURL -and (!$now.ProxyEnable -or $now.ProxyServer -eq '127.0.0.1:10808')) {
                Set-ItemProperty -LiteralPath $registry -Name ProxyServer -Value '127.0.0.1:10808'
                Set-ItemProperty -LiteralPath $registry -Name ProxyOverride -Value $plan.bypass
                Set-ItemProperty -LiteralPath $registry -Name ProxyEnable -Type DWord -Value 1
                Write-Stage 'previous-verified'
                return
            }
            throw 'Proxy changed by another application'
        }
    }
    throw 'Previous client did not recover'
}
function Get-LoginArguments {
    return ('-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "{0}\Request-Rovia.ps1" -Action Login' -f $root)
}
function Register-Login {
    $loginLink = Join-Path ([Environment]::GetFolderPath('Startup')) 'Rovia R15.3.lnk'
    if (Test-Path -LiteralPath $loginLink) { throw 'Existing startup shortcut' }
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($loginLink)
    $link.TargetPath = $ps
    $link.Arguments = Get-LoginArguments
    $link.WorkingDirectory = $root
    $link.IconLocation = "$desktop,0"
    $link.WindowStyle = 7
    $link.Save()
}
function Get-CheckedPair {
    Test-Original
    $previous = Get-Previous
    $listener = Get-Listener
    $reg = Get-ItemProperty -LiteralPath $registry
    if (!$previous -or !$listener -or $listener.Path -ne $core -or $reg.ProxyEnable -ne 1 -or
        $reg.ProxyServer -ne '127.0.0.1:10808' -or $reg.AutoConfigURL -or
        $listener.SessionId -ne $previous.SessionId -or
        (Get-CimInstance Win32_Process -Filter "ProcessId=$($listener.Id)").ParentProcessId -ne $previous.Id) {
        throw 'Unexpected current session'
    }
    if ($previous.Id -ne $plan.clientId -or $listener.Id -ne $plan.listenerId) { throw 'Session changed' }
    return @{ client = $previous; listener = $listener }
}
$mutex = [Threading.Mutex]::new($false, "Local\Rovia.Primary.$($plan.sid)")
if (!$mutex.WaitOne(0)) { exit 3 }
$restore = $false
try {
    Write-Stage 'begin'
    if ($Action -eq 'Rollback') { Restore-Previous; return }
    if ($Action -eq 'Open') {
        if (!(Test-Path -LiteralPath $enabled)) { throw 'Primary disabled' }
        if ($managedLogin) {
            # Explicit user action only. Opening management must not change the active connection.
            Start-Process -FilePath $desktop -WorkingDirectory $app -WindowStyle Normal
        } else {
            Start-Process -FilePath $desktop -WorkingDirectory $root -WindowStyle Hidden -ArgumentList '--connect-auto --stable'
        }
        return
    }
    if ($Action -eq 'Check') {
        Test-Original
        if (!(Test-Installed)) { throw 'Host unavailable' }
        Write-Stage 'rollback-target-checked'
        return
    }
    if ($managedLogin) { throw 'Use the installed sign-in task' }
    if ($Action -eq 'Takeover') {
        $pair = Get-CheckedPair
        if (!(Test-Proxy)) { throw 'Check previous connectivity' }
        Write-Stage 'waiting-for-tray-exit'
        # The current client owns an elevated TUN. Let its tray exit handler release both resources.
        if (!$pair.client.WaitForExit(300000)) { throw 'Existing client still active' }
        $restore = $true
        if (!$pair.listener.WaitForExit(12000)) { throw 'Previous core still active' }
        if ((Get-Listener) -or (Get-Previous)) { throw 'Another client started' }
        Write-Stage 'port-released'
        Start-Primary
        [IO.File]::WriteAllText($enabled, 'enabled')
        Register-Login
        $restore = $false
    } else {
        if (!(Test-Path -LiteralPath $enabled) -or (Get-Previous)) { return }
        Start-Observer
        for ($attempt = 1; $attempt -le 5; $attempt++) {
            try { Start-Primary; break }
            catch {
                if ($attempt -eq 5 -or !(Test-Path -LiteralPath $enabled)) { throw }
                Start-Sleep -Seconds 12
            }
        }
    }
    Start-Process -FilePath $desktop -ArgumentList '--start-in-tray' -WorkingDirectory $root -WindowStyle Hidden
    if ($Action -eq 'Takeover') { Start-Observer }
    Write-Stage 'ready'
} catch {
    Write-Stage ("error-line-" + $_.InvocationInfo.ScriptLineNumber + '-' + $_.Exception.GetType().Name)
    if ($restore) {
        try { Restore-Previous } catch { Write-Stage ("restore-error-line-" + $_.InvocationInfo.ScriptLineNumber) }
    }
    exit 1
} finally {
    $mutex.ReleaseMutex()
    $mutex.Dispose()
}
