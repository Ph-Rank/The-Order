param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$Profiles,
    [Parameter(Mandatory)][string]$Covers,
    [Parameter(Mandatory)][string]$Output,
    [int]$Samples = 5,
    [int]$Rounds = 120,
    [int[]]$Counts = @(1000,5000,10000),
    [ValidateRange(0,120)][int]$Minutes = 0,
    [ValidateRange(0,10000)][int]$PaceMs = 0,
    [ValidateSet('full','minimal')][string]$Diagnostics = 'full',
    [switch]$Interactions,
    [switch]$ObserveNoInput
)
$ErrorActionPreference = 'Stop'
foreach ($taskPath in @($Candidate,$Profiles,$Covers,$Output)) {
    if (-not [IO.Path]::IsPathFullyQualified($taskPath) -or $taskPath -notmatch '[\\/]\.artifacts[\\/]') { throw 'Explicit artifact paths required' }
}
New-Item -ItemType Directory -Force $Output | Out-Null
if (Get-ChildItem -LiteralPath $Output -Force | Select-Object -First 1) {
    throw "Use an empty output directory for a new UI run: $Output"
}
# Reserve the directory even if two callers checked it while it was empty.
$claim = [IO.File]::Open((Join-Path $Output 'run.claim'), 'CreateNew', 'Write', 'None')
$claim.Dispose()
if ($ObserveNoInput) {
    if ($Samples -ne 0 -or $Rounds -ne 1 -or $PaceMs -ne 10000 -or $Minutes -ne 0) { throw 'Use one round and a 10 second pause for idle observation' }
    if (!('OptimizationProcessIo' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class OptimizationProcessIo {
    [StructLayout(LayoutKind.Sequential)] public struct Counters {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }
    [DllImport("kernel32.dll", SetLastError=true)] public static extern bool GetProcessIoCounters(IntPtr process, out Counters counters);
}
"@
    }
}
function Measure-NoInput([Diagnostics.Process]$Target,[string]$Run) {
    $progress = Join-Path $Run 'progress.json'
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $progress)) {
        if ($Target.HasExited -or $watch.Elapsed.TotalSeconds -gt 180) { throw 'Did not reach the fixed pause' }
        Start-Sleep -Milliseconds 60
    }
    # Round zero published the current view and the driver now waits ten seconds.
    Start-Sleep -Milliseconds 1800
    $slices = for ($sampleIndex=0; $sampleIndex -le 6; $sampleIndex++) {
        if ($sampleIndex) { Start-Sleep -Milliseconds 1000 }
        $Target.Refresh()
        if ($Target.HasExited) { throw 'Exited inside the observation window' }
        $io = [OptimizationProcessIo+Counters]::new()
        if (![OptimizationProcessIo]::GetProcessIoCounters($Target.Handle,[ref]$io)) { throw 'OS I/O counters unavailable' }
        [pscustomobject]@{ elapsedMs=$watch.Elapsed.TotalMilliseconds; cpuMs=$Target.TotalProcessorTime.TotalMilliseconds;
            workingSet=$Target.WorkingSet64; privateBytes=$Target.PrivateMemorySize64; readBytes=$io.ReadBytes;
            writeBytes=$io.WriteBytes; otherBytes=$io.OtherBytes; readOperations=$io.ReadOperations; writeOperations=$io.WriteOperations }
    }
    $slices | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Run 'no-input.json') -Encoding utf8
}
$taskVariables = @('THE_ORDER_NATIVE_DATA_DIR','THE_ORDER_NATIVE_PROFILE_KIND','THE_ORDER_NATIVE_FIXTURE_PROFILE','THE_ORDER_NATIVE_DIAGNOSTICS','THE_ORDER_NATIVE_PERFORMANCE_OUTPUT','THE_ORDER_NATIVE_PERFORMANCE_COVERS','THE_ORDER_NATIVE_PERFORMANCE_ROUNDS','THE_ORDER_NATIVE_PERFORMANCE_MINUTES','THE_ORDER_NATIVE_PERFORMANCE_PACE_MS','THE_ORDER_NATIVE_PERFORMANCE_INTERACTIONS','THE_ORDER_NATIVE_ONLINE_FIXTURE','THE_ORDER_NATIVE_SCENARIO','THE_ORDER_NATIVE_PERFORMANCE_DIAGNOSTICS','THE_ORDER_NATIVE_PERFORMANCE_FULL_GC_DIAGNOSTIC','THE_ORDER_NATIVE_PERFORMANCE_IDLE_SECONDS')
$taskPrior = @{}
foreach ($name in $taskVariables) { $taskPrior[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
$taskRuns = @()
try {
    $env:THE_ORDER_NATIVE_PROFILE_KIND = 'Test'
    $env:THE_ORDER_NATIVE_FIXTURE_PROFILE = '0'
    $env:THE_ORDER_NATIVE_DIAGNOSTICS = '1'
    $env:THE_ORDER_NATIVE_PERFORMANCE_COVERS = $Covers
    $env:THE_ORDER_NATIVE_PERFORMANCE_INTERACTIONS = if ($Interactions) { '1' } else { '0' }
    $env:THE_ORDER_NATIVE_ONLINE_FIXTURE = '0'
    $env:THE_ORDER_NATIVE_SCENARIO = '0'
    $env:THE_ORDER_NATIVE_PERFORMANCE_MINUTES = [string]$Minutes
    $env:THE_ORDER_NATIVE_PERFORMANCE_PACE_MS = [string]$PaceMs
    $env:THE_ORDER_NATIVE_PERFORMANCE_DIAGNOSTICS = $Diagnostics
    # Forced collections and diagnostic idle stages never enter the acceptance workload.
    $env:THE_ORDER_NATIVE_PERFORMANCE_FULL_GC_DIAGNOSTIC = '0'
    $env:THE_ORDER_NATIVE_PERFORMANCE_IDLE_SECONDS = '0'
    foreach ($count in $Counts) {
        if ($count -notin @(1000,5000,10000)) { throw 'Unknown fixture size' }
        $env:THE_ORDER_NATIVE_DATA_DIR = Join-Path $Profiles "library-$count"
        for ($sample=0; $sample -le $Samples; $sample++) {
            $taskRun = Join-Path $Output "$count-$sample"
            New-Item -ItemType Directory -Path $taskRun | Out-Null
            $env:THE_ORDER_NATIVE_PERFORMANCE_OUTPUT = $taskRun
            $env:THE_ORDER_NATIVE_PERFORMANCE_ROUNDS = if ($sample -eq $Samples) { [string]$Rounds } else { '0' }
            $taskClock = [Diagnostics.Stopwatch]::StartNew()
            $taskProcess = Start-Process -FilePath $Candidate -WorkingDirectory (Split-Path $Candidate) -PassThru -WindowStyle Hidden
            try {
            if ($ObserveNoInput) { Measure-NoInput $taskProcess $taskRun }
            # This script is the independent watchdog; interactive tool waits remain short.
            if (-not $taskProcess.WaitForExit([Math]::Max(600000,($Minutes+10)*60000))) { throw "UI timeout pid=$($taskProcess.Id); process retained for diagnosis" }
            if ($taskProcess.ExitCode -ne 0) { throw "UI exit code=$($taskProcess.ExitCode)" }
            if (Test-Path (Join-Path $taskRun 'ui-failure.json')) { throw "UI fixture failure at $taskRun" }
            $startup = Get-Content -LiteralPath (Join-Path $taskRun 'startup.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($startup.entries -ne $count -or $startup.firstViewport.realizedContainerCount -le 0 -or $null -eq $startup.firstCoverMs) { throw "Unusable UI at $taskRun" }
            if ($Interactions -and $sample -eq $Samples -and $Rounds -gt 0 -and !(Test-Path (Join-Path $taskRun 'interactions.json'))) { throw "Interaction receipt missing at $taskRun" }
            $taskRuns += [pscustomobject]@{count=$count;sample=$sample;cacheDefinition=if($sample -eq 0){'cold-ish (first process, OS caches uncontrolled)'}else{'warm (repeat process)'};warmup=($sample -eq 0);pid=$taskProcess.Id;exitCode=$taskProcess.ExitCode;processLifetimeMs=$taskClock.Elapsed.TotalMilliseconds;startup=$startup;directory=$taskRun}
            $taskRuns | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $Output 'ui-runs.json') -Encoding UTF8
            Write-Output "UI count=$count sample=$sample firstUsableMs=$($startup.firstUsableMs)"
            } finally { $taskProcess.Dispose() }
        }
    }
} finally {
    foreach ($name in $taskVariables) { [Environment]::SetEnvironmentVariable($name, $taskPrior[$name], 'Process') }
}
