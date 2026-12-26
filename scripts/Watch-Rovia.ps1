# Windows PowerShell 5.1. Start hidden with -NoProfile -NonInteractive -WindowStyle Hidden.
# Use one new OutputDirectory per week. Relaunch with that same directory at logon.
# A stop.flag in the directory ends this run permanently. No proxy settings are changed.
[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$DataDirectory = (Join-Path $env:LOCALAPPDATA 'Rovia'),
    [ValidateRange(1, 65535)][int]$Port = 10808
)
$ErrorActionPreference = 'Stop'
$interval = 180
$weekSlots = [int]([TimeSpan]::FromDays(7).TotalSeconds / $interval)
$encoding = [Text.UTF8Encoding]::new($false)

function Write-RoviaJson([string]$Path, $Value) {
    $temp = $Path + '.tmp'
    [IO.File]::WriteAllText($temp, ($Value | ConvertTo-Json -Depth 4), $encoding)
    if ([IO.File]::Exists($Path)) {
        [IO.File]::Replace($temp, $Path, $Path + '.previous')
    } else {
        [IO.File]::Move($temp, $Path)
    }
}

# Read with FileShare.Delete so observation cannot block the host's atomic updates.
function Read-RoviaState([string]$Path) {
    $file = [IO.File]::Open($Path, 'Open', 'Read', [IO.FileShare]::Read -bor [IO.FileShare]::Delete)
    try {
        if ($file.Length -gt 65536) { throw 'Oversize state' }
        $reader = [IO.StreamReader]::new($file)
        try { return ($reader.ReadToEnd() | ConvertFrom-Json) } finally { $reader.Dispose() }
    } finally { $file.Dispose() }
}

function Get-RoviaWorker([int]$Id, [long]$Ticks, [string]$Name) {
    if ($Id -le 0 -or $Ticks -le 0) { throw 'Missing process identity' }
    $process = [Diagnostics.Process]::GetProcessById($Id)
    try {
        if ($process.ProcessName -ne $Name -or $process.StartTime.ToUniversalTime().Ticks -ne $Ticks) {
            throw 'Process changed'
        }
        $metrics = @{
            cpu = $process.TotalProcessorTime.TotalSeconds
            working = $process.WorkingSet64
            private = $process.PrivateMemorySize64
        }
        if ($process.HasExited) { throw 'Process stopped' }
        return $metrics
    } finally { $process.Dispose() }
}

function Get-RoviaSnapshot([string]$StatePath) {
    if (![IO.File]::Exists($StatePath)) { return @{ status = 'no-state' } }
    $state = Read-RoviaState $StatePath
    if ($state.IsRunning -ne $true) { return @{ status = 'stopped' } }
    if ($state.Switching) { return @{ status = 'switching' } }
    if ($state.LocalEndpoint -notmatch "^(http|socks5)://127\.0\.0\.1:$Port/?$" -or
        $state.BackendName -notin 'xray','sing-box' -or $state.ProcessId -eq $state.BackendProcessId) {
        return @{ status = 'other-endpoint' }
    }
    $listeners = @(Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue)
    if ($listeners.Count -ne 1 -or $listeners[0].LocalAddress -ne '127.0.0.1' -or
        $listeners[0].OwningProcess -ne $state.BackendProcessId) {
        return @{ status = 'unverified-listener' }
    }
    $launcher = Get-RoviaWorker $state.ProcessId $state.HostStartedUtcTicks 'rovia'
    $backend = Get-RoviaWorker $state.BackendProcessId $state.BackendStartedUtcTicks $state.BackendName
    return @{
        status = 'ready'
        hostKey = "$($state.ProcessId)/$($state.HostStartedUtcTicks)"
        coreKey = "$($state.BackendProcessId)/$($state.BackendStartedUtcTicks)"
        coreId = $state.BackendProcessId
        coreTicks = $state.BackendStartedUtcTicks
        coreName = $state.BackendName
        cpu = $launcher.cpu + $backend.cpu
        workingMiB = [Math]::Round(($launcher.working + $backend.working) / 1MB, 2)
        privateMiB = [Math]::Round(($launcher.private + $backend.private) / 1MB, 2)
    }
}

# No redirects, credentials, cookies, direct DNS or direct socket fallback. Authenticate
# the HTTPS target normally. Confirm ownership of the accepted socket before sending bytes.
function Invoke-RoviaProbe($Snapshot) {
    $client = [Net.Sockets.TcpClient]::new()
    $tls = $null
    try {
        if (!$client.ConnectAsync([Net.IPAddress]::Loopback, $Port).Wait(2000)) { return 'timeout' }
        $connection = @{
            State = 'Established'
            LocalAddress = '127.0.0.1'
            LocalPort = $Port
            RemoteAddress = '127.0.0.1'
            RemotePort = $client.Client.LocalEndPoint.Port
        }
        $peer = @(Get-NetTCPConnection @connection -ErrorAction SilentlyContinue)
        if ($peer.Count -ne 1 -or $peer[0].OwningProcess -ne $Snapshot.coreId) { return 'peer-changed' }
        $null = Get-RoviaWorker $Snapshot.coreId $Snapshot.coreTicks $Snapshot.coreName
        $stream = $client.GetStream()
        $stream.WriteTimeout = 3000
        $stream.ReadTimeout = 10000
        $target = 'www.google.com'
        $request = "CONNECT $($target):443 HTTP/1.1`r`nHost: $($target):443`r`n`r`n"
        if ((Read-RoviaResponse $stream $request) -ne '200') { return 'connect-error' }
        $tls = [Net.Security.SslStream]::new($stream)
        # Use OS protocol negotiation even on the legacy .NET Framework PowerShell host.
        $protocols = [Security.Authentication.SslProtocols]::None
        if (!$tls.AuthenticateAsClientAsync($target, $null, $protocols, $false).Wait(10000)) { return 'timeout' }
        $request = "GET /generate_204 HTTP/1.1`r`nHost: $target`r`nConnection: close`r`n`r`n"
        if ((Read-RoviaResponse $tls $request) -ne '204') { return 'http-error' }
        return 'ok'
    } catch { return 'probe-error' }
    finally {
        if ($null -ne $tls) { $tls.Dispose() }
        $client.Dispose()
    }
}

function Read-RoviaResponse($Stream, [string]$Request) {
    $bytes = [Text.Encoding]::ASCII.GetBytes($Request)
    $Stream.Write($bytes, 0, $bytes.Length)
    $buffer = [byte[]]::new(16384)
    $length = 0
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($length -lt $buffer.Length -and $timer.ElapsedMilliseconds -lt 10000) {
        $read = $Stream.Read($buffer, $length, $buffer.Length - $length)
        if ($read -le 0) { break }
        $length += $read
        $header = [Text.Encoding]::ASCII.GetString($buffer, 0, $length)
        if ($header.Contains("`r`n`r`n") -and $header -match '^HTTP/1\.[01] (\d{3})\b') {
            return $Matches[1]
        }
    }
    throw 'Invalid or incomplete HTTP headers'
}

function Measure-RoviaSlot([string]$StatePath, $Prior) {
    $now = [DateTimeOffset]::UtcNow
    $row = [ordered]@{
        utc = $now.ToString('o')
        status = 'unverified-process'
        probeMs = $null
        cpuOneCorePct = $null
        workingMiB = $null
        privateMiB = $null
        hostChanged = $false
        backendChanged = $false
    }
    $current = $null
    try {
        $current = Get-RoviaSnapshot $StatePath
        $row.status = $current.status
        if ($current.status -eq 'ready') {
            $row.workingMiB = $current.workingMiB
            $row.privateMiB = $current.privateMiB
            $current.at = $now
            if ($null -ne $Prior) {
                $row.hostChanged = $Prior.hostKey -ne $current.hostKey
                $row.backendChanged = $Prior.coreKey -ne $current.coreKey
                $elapsed = ($now - $Prior.at).TotalSeconds
                if (!$row.hostChanged -and !$row.backendChanged -and $elapsed -gt 0 -and
                    $elapsed -lt 1.5 * $interval -and $current.cpu -ge $Prior.cpu) {
                    $row.cpuOneCorePct = [Math]::Round(100 * ($current.cpu - $Prior.cpu) / $elapsed, 3)
                }
            }
            $row.status = 'probe-error'
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $result = Invoke-RoviaProbe $current
            $row.probeMs = $timer.ElapsedMilliseconds
            $row.status = 'route-changed'
            $after = Get-RoviaSnapshot $StatePath
            if ($after.hostKey -eq $current.hostKey -and $after.coreKey -eq $current.coreKey) {
                $row.status = $result
            }
        }
    } catch {
        # Don't log exceptions or state contents. Either can include private route details.
    }
    if ($current.status -ne 'ready') { $current = $Prior }
    return @{ row = $row; prior = $current }
}

function New-RoviaTotals {
    return @{
        counts = @{}
        samples = 0
        probes = 0
        hostChanges = 0
        backendChanges = 0
        malformedRows = 0
        largestGap = 0
        lastSlot = -1
        metrics = @{
            successMs = [Collections.Generic.List[double]]::new()
            cpuOneCorePct = [Collections.Generic.List[double]]::new()
            workingMiB = [Collections.Generic.List[double]]::new()
            privateMiB = [Collections.Generic.List[double]]::new()
        }
    }
}

function Add-RoviaSlot($Totals, $Row) {
    if ($null -eq $Row.slot -or $Row.slot -le $Totals.lastSlot -or $Row.slot -ge $weekSlots -or
        $Row.status -notin 'ok','no-state','stopped','switching','other-endpoint','unverified-listener',
        'unverified-process','peer-changed','connect-error','http-error','timeout','probe-error','route-changed') {
        throw 'Unexpected sample'
    }
    $Totals.largestGap = [Math]::Max($Totals.largestGap, [int]$Row.slot - $Totals.lastSlot - 1)
    $Totals.lastSlot = [int]$Row.slot
    $Totals.samples++
    $Totals.counts[$Row.status]++
    if ($Row.hostChanged) { $Totals.hostChanges++ }
    if ($Row.backendChanged) { $Totals.backendChanges++ }
    if ($null -ne $Row.probeMs) { $Totals.probes++ }
    if ($Row.status -eq 'ok') { $Totals.metrics.successMs.Add($Row.probeMs) }
    foreach ($metric in 'cpuOneCorePct','workingMiB','privateMiB') {
        if ($null -ne $Row.$metric) { $Totals.metrics[$metric].Add($Row.$metric) }
    }
}

function Get-RoviaSummary($Window, $Totals, [int]$Due, [string]$Phase) {
    $metrics = @{}
    foreach ($entry in $Totals.metrics.GetEnumerator()) {
        $values = $entry.Value.ToArray()
        if ($values.Length -eq 0) { continue }
        [Array]::Sort($values)
        $metrics[$entry.Key] = @{
            samples = $values.Length
            p50 = $values[[Math]::Ceiling($values.Length * 0.5) - 1]
            p95 = $values[[Math]::Ceiling($values.Length * 0.95) - 1]
            peak = $values[-1]
        }
    }
    return [ordered]@{
        startUtc = $Window.startUtc
        deadlineUtc = $Window.deadlineUtc
        updatedUtc = [DateTimeOffset]::UtcNow.ToString('o')
        phase = $Phase
        intervalSeconds = $interval
        samples = $Totals.samples
        missedSlots = [Math]::Max(0, $Due - $Totals.samples)
        largestGapSlots = [Math]::Max($Totals.largestGap, $Due - $Totals.lastSlot - 1)
        malformedRows = $Totals.malformedRows
        statusCounts = $Totals.counts
        probeAttempts = $Totals.probes
        probeSuccesses = [int]$Totals.counts['ok']
        hostChangesObserved = $Totals.hostChanges
        backendChangesObserved = $Totals.backendChanges
        metrics = $metrics
    }
}

function Start-RoviaObservation {
    if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { throw 'Specify a new -OutputDirectory for each observation week.' }
    $root = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
    $state = Join-Path $DataDirectory 'runtime-state.json'
    $schedule = Join-Path $root 'window.json'
    $summary = Join-Path $root 'summary.json'
    $samples = Join-Path $root 'samples.jsonl'
    $stop = Join-Path $root 'stop.flag'
    # A file lock is released on process termination, including shutdown and crashes.
    try { $lock = [IO.File]::Open((Join-Path $root 'running.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [IO.IOException] {
        if (($_.Exception.HResult -band 65535) -eq 32) { return }
        throw
    }
    try {
        if (![IO.File]::Exists($schedule)) {
            $start = [DateTimeOffset]::UtcNow
            Write-RoviaJson $schedule @{ startUtc = $start.ToString('o'); deadlineUtc = $start.AddDays(7).ToString('o') }
        }
        $window = Read-RoviaState $schedule
        $start = [DateTimeOffset]$window.startUtc
        $end = [DateTimeOffset]$window.deadlineUtc
        if ($end -ne $start.AddDays(7)) { throw 'Invalid observation window' }
        if ([IO.File]::Exists($summary) -and (Read-RoviaState $summary).phase -in 'stopped','complete') { return }
        $totals = New-RoviaTotals
        if ([IO.File]::Exists($samples)) {
            foreach ($line in [IO.File]::ReadLines($samples)) {
                if ([string]::IsNullOrWhiteSpace($line)) { continue }
                try { Add-RoviaSlot $totals ($line | ConvertFrom-Json) }
                catch { $totals.malformedRows++ }
            }
            # Isolate an incomplete final record after power loss.
            if ($totals.malformedRows) { [IO.File]::AppendAllText($samples, [Environment]::NewLine, $encoding) }
        }
        $prior = $null
        while ($true) {
            $now = [DateTimeOffset]::UtcNow
            $slot = [int][Math]::Floor(($now - $start).TotalSeconds / $interval)
            if ($now -ge $end -or [IO.File]::Exists($stop)) {
                $phase = if ($now -ge $end) { 'complete' } else { 'stopped' }
                $due = [Math]::Min($weekSlots, $slot + 1)
                Write-RoviaJson $summary (Get-RoviaSummary $window $totals $due $phase)
                return
            }
            if ($slot -gt $totals.lastSlot) {
                $measured = Measure-RoviaSlot $state $prior
                $prior = $measured.prior
                $measured.row.slot = $slot
                $line = ($measured.row | ConvertTo-Json -Compress) + [Environment]::NewLine
                [IO.File]::AppendAllText($samples, $line, $encoding)
                Add-RoviaSlot $totals $measured.row
                Write-RoviaJson $summary (Get-RoviaSummary $window $totals ($slot + 1) 'running')
            }
            # Re-check UTC after sleep/resume. Do not make catch-up requests for missed slots.
            $until = ($start.AddSeconds(($totals.lastSlot + 1) * $interval) - [DateTimeOffset]::UtcNow).TotalSeconds
            Start-Sleep -Seconds ([Math]::Max(1, [int][Math]::Min(10.0, [Math]::Ceiling($until))))
        }
    } finally { $lock.Dispose() }
}

if ($MyInvocation.InvocationName -ne '.') { Start-RoviaObservation }
