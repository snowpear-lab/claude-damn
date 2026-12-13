param(
    [Parameter(Mandatory)][int]$ProcessId,
    [ValidateRange(1, 2592000)][int]$DurationSeconds = 259200,
    [ValidateRange(1, 3600)][int]$IntervalSeconds = 60
)

$ErrorActionPreference = 'Stop'
$process = Get-Process -Id $ProcessId
if ($process.ProcessName -ne 'ClaudeDesktopGuardian.App') { throw 'Select the Guardian desktop process.' }
$started = $process.StartTime
$outputDir = Join-Path (Split-Path -Parent $PSScriptRoot) 'build'
[void][System.IO.Directory]::CreateDirectory($outputDir)
$outputFile = Join-Path $outputDir ('guardian-' + [guid]::NewGuid().ToString('N') + '.csv')
Write-Output $outputFile
$timer = [System.Diagnostics.Stopwatch]::StartNew()
while ($true) {
    $process.Refresh()
    if ($process.HasExited -or $process.StartTime -ne $started) { throw 'Guardian exited or restarted. Measurement incomplete.' }
    $elapsed = $timer.Elapsed.TotalSeconds
    [pscustomobject]@{
        TimeUtc = [DateTime]::UtcNow.ToString('O')
        ElapsedSeconds = [math]::Round($elapsed, 2)
        CpuSeconds = [math]::Round($process.TotalProcessorTime.TotalSeconds, 3)
        WorkingSetBytes = $process.WorkingSet64
        PrivateBytes = $process.PrivateMemorySize64
        Handles = $process.HandleCount
        Threads = $process.Threads.Count
        Responding = $process.Responding
    } | Export-Csv -LiteralPath $outputFile -Append -NoTypeInformation -Encoding UTF8
    if ($elapsed -ge $DurationSeconds) { break }
    Start-Sleep -Seconds ([math]::Min($IntervalSeconds, [math]::Ceiling($DurationSeconds - $elapsed)))
}
