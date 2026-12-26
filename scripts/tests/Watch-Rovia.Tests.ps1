# Offline regression tests. All probes, route state and TCP ownership are synthetic.
$ErrorActionPreference = 'Stop'
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('rovia-week-' + [Guid]::NewGuid().ToString('N'))
. (Join-Path $PSScriptRoot '..\Watch-Rovia.ps1') -OutputDirectory $testRoot -DataDirectory $testRoot
function Assert-RoviaTest($Condition, [string]$Description) {
    if (!$Condition) { throw $Description }
}

function New-FakeState {
    return @{
        LocalEndpoint = 'socks5://127.0.0.1:10808/'
        IsRunning = $true
        NodeName = 'SECRET-NODE'
        LastMessage = 'SECRET-MESSAGE'
        ProcessId = 101
        HostStartedUtcTicks = 638415320101112223
        BackendProcessId = 202
        BackendStartedUtcTicks = 638415320101112224
        BackendName = 'sing-box'
    }
}

# Stale process identities must never authorize a probe, even for the same image.
$actual = [Diagnostics.Process]::GetCurrentProcess()
try {
    $ticks = $actual.StartTime.ToUniversalTime().Ticks
    $verified = Get-RoviaWorker $actual.Id $ticks $actual.ProcessName
    Assert-RoviaTest ($verified.working -gt 0) 'Process metrics unavailable'
    $rejected = $false
    try { $null = Get-RoviaWorker $actual.Id ($ticks - 1) $actual.ProcessName }
    catch { $rejected = $true }
    Assert-RoviaTest $rejected 'Recycled PID accepted'
} finally { $actual.Dispose() }

function Get-NetTCPConnection {
    return @{ OwningProcess = $script:owner; LocalAddress = '127.0.0.1' }
}
function Get-RoviaWorker([int]$Id, [long]$Ticks, [string]$Name) {
    if ($Id -eq 202 -and $Ticks -ne 638415320101112224) { throw 'Identity mismatch' }
    return @{ cpu = 10.0; private = 30MB; working = 40MB }
}
function Invoke-RoviaProbe {
    $script:probes++
    if ($script:flip) { $script:owner++ }
    return 'ok'
}
function Start-Sleep {
    # A single tick of the main loop suffices for this test.
    [IO.File]::WriteAllText((Join-Path $testRoot 'stop.flag'), '')
}

try {
    $null = [IO.Directory]::CreateDirectory($testRoot)
    $statePath = Join-Path $testRoot 'runtime-state.json'
    $summaryPath = Join-Path $testRoot 'summary.json'
    $windowPath = Join-Path $testRoot 'window.json'
    $samplePath = Join-Path $testRoot 'samples.jsonl'
    $script:probes = 0
    $script:owner = 203
    $state = New-FakeState
    Write-RoviaJson $statePath $state
    $record = Measure-RoviaSlot $statePath $null
    Assert-RoviaTest ($record.row.status -eq 'unverified-listener') 'Wrong owner accepted'
    $script:owner = 202
    $state.BackendStartedUtcTicks--
    Write-RoviaJson $statePath $state
    $record = Measure-RoviaSlot $statePath $null
    Assert-RoviaTest ($record.row.status -eq 'unverified-process') 'Stale backend accepted'
    $state = New-FakeState
    $state.LocalEndpoint = 'http://127.0.0.1:2080/'
    Write-RoviaJson $statePath $state
    $record = Measure-RoviaSlot $statePath $null
    Assert-RoviaTest ($record.row.status -eq 'other-endpoint' -and $script:probes -eq 0) 'Probed wrong port'
    Write-RoviaJson $statePath (New-FakeState)
    $script:flip = $true
    $record = Measure-RoviaSlot $statePath $null
    Assert-RoviaTest ($record.row.status -eq 'route-changed') 'Route change counted as success'
    $script:owner = 202
    $script:flip = $false
    $record.prior.cpu = 18
    $record.prior.at = [DateTimeOffset]::UtcNow.AddSeconds(-100)
    $record = Measure-RoviaSlot $statePath $record.prior
    Assert-RoviaTest ($record.row.cpuOneCorePct -gt 1.8 -and $record.row.cpuOneCorePct -lt 2.1) 'CPU accounting error'
    Assert-RoviaTest ($record.row.privateMiB -eq 60 -and $record.row.workingMiB -eq 80) 'Working set accounting error'

    $lockFile = [IO.File]::Open((Join-Path $testRoot 'running.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    try { Start-RoviaObservation } finally { $lockFile.Dispose() }
    Assert-RoviaTest (![IO.File]::Exists($windowPath)) 'Second process created a second schedule'
    Start-RoviaObservation
    $summary = Read-RoviaState $summaryPath
    $window = Read-RoviaState $windowPath
    Assert-RoviaTest (([DateTimeOffset]$window.deadlineUtc - [DateTimeOffset]$window.startUtc).TotalDays -eq 7) 'Wrong duration'
    Assert-RoviaTest ($summary.phase -eq 'stopped' -and $summary.samples -eq 1) 'Stop signal failed'
    Assert-RoviaTest ($summary.probeSuccesses -eq 1 -and $summary.metrics.workingMiB.peak -eq 80) 'Missing first sample'
    Assert-RoviaTest ([IO.File]::ReadAllText($samplePath) -notmatch 'SECRET|10808|6384153') 'Private state leaked'
    [IO.File]::Delete((Join-Path $testRoot 'stop.flag'))
    $before = $script:probes
    Start-RoviaObservation
    Assert-RoviaTest ($before -eq $script:probes) 'Stopped run resumed'

    # Simulate shutdown, a partial last row and logon after the deadline.
    [IO.File]::Delete($summaryPath)
    [IO.File]::AppendAllText($samplePath, '{"slot":1')
    $old = [DateTimeOffset]::UtcNow.AddDays(-8)
    Write-RoviaJson $windowPath @{ startUtc = $old.ToString('o'); deadlineUtc = $old.AddDays(7).ToString('o') }
    Start-RoviaObservation
    $summary = Read-RoviaState $summaryPath
    Assert-RoviaTest ($summary.phase -eq 'complete' -and $summary.probeSuccesses -eq 1) 'Failed to resume'
    Assert-RoviaTest ($summary.missedSlots -eq 3359 -and $summary.malformedRows -eq 1) 'Missing gaps'
    Assert-RoviaTest ($script:probes -eq $before) 'Probe after deadline'

    $totals = New-RoviaTotals
    foreach ($index in 0..19) {
        Add-RoviaSlot $totals @{ slot = 2 + $index; status = 'ok'; probeMs = 101 + $index }
    }
    Add-RoviaSlot $totals @{ slot = 24; status = 'probe-error'; probeMs = 12000; backendChanged = $true }
    $stats = Get-RoviaSummary $window $totals 25 running
    Assert-RoviaTest ($stats.missedSlots -eq 4 -and $stats.largestGapSlots -eq 2) 'Gap metrics incorrect'
    Assert-RoviaTest ($stats.probeAttempts -eq 21 -and $stats.backendChangesObserved -eq 1) 'Summary counts incorrect'
    Assert-RoviaTest ($stats.metrics.successMs.p95 -eq 119) 'Latency includes failures'
    'Watch-Rovia offline checks passed.'
} finally {
    if ([IO.Path]::GetDirectoryName($testRoot) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        [IO.Path]::GetFileName($testRoot) -match '^rovia-week-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}
