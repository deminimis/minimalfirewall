#requires -Version 5.1

<#
.SYNOPSIS
Records resource usage for explicitly selected application, service, or WMI host processes.
.DESCRIPTION
Reads process counters only. Does not launch the application or change firewall policy.
CPUPercentOneCore uses 100 percent for one fully occupied logical processor.
The first sample has no CPU percentage because there is no preceding interval.
An exited or inaccessible process stops the capture instead of silently undercounting it.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateRange(1, 2147483647)]
    [int[]] $ProcessId,

    [Parameter(Mandatory = $true)]
    [string] $OutputPath,

    [ValidateRange(1, 86400)]
    [int] $DurationSeconds = 300,

    [ValidateRange(0.1, 3600)]
    [double] $IntervalSeconds = 1
)

$ErrorActionPreference = 'Stop'
if ($IntervalSeconds -gt $DurationSeconds) {
    throw 'IntervalSeconds must not exceed DurationSeconds.'
}
$OutputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if (Test-Path -LiteralPath $OutputPath) {
    throw "Output already exists: $OutputPath"
}

$processes = @()
try {
    $processes = @(Get-Process -Id ($ProcessId | Sort-Object -Unique) -ErrorAction Stop)
    # Read protected identity fields before creating any output. Elevation may be required.
    $started = @{}
    foreach ($process in $processes) {
        $started[$process.Id] = $process.StartTime.ToUniversalTime().ToString('o')
    }
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $OutputPath))
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $previous = @{}
    $sample = 0
    $invariant = [Globalization.CultureInfo]::InvariantCulture

    while ($true) {
        $rows = foreach ($process in $processes) {
            $process.Refresh()
            if ($process.HasExited) {
                throw "Process $($process.Id) exited. Capture stopped; earlier samples remain in '$OutputPath'."
            }
            $cpu = $process.TotalProcessorTime.TotalSeconds
            $elapsed = $clock.Elapsed.TotalSeconds
            $cpuPercent = $null
            if ($previous.ContainsKey($process.Id)) {
                $last = $previous[$process.Id]
                $cpuPercent = [math]::Round(100 * ($cpu - $last.Cpu) / ($elapsed - $last.Elapsed), 4).ToString($invariant)
            }
            [pscustomobject][ordered]@{
                Sample = $sample
                TimestampUtc = [DateTime]::UtcNow.ToString('o')
                ElapsedSeconds = [math]::Round($elapsed, 6).ToString($invariant)
                ProcessId = $process.Id
                ProcessName = $process.ProcessName
                SessionId = $process.SessionId
                StartedUtc = $started[$process.Id]
                CPUSeconds = $cpu.ToString('R', $invariant)
                CPUPercentOneCore = $cpuPercent
                PrivateBytes = $process.PrivateMemorySize64
                WorkingSetBytes = $process.WorkingSet64
                Handles = $process.HandleCount
            }
            $previous[$process.Id] = @{ Cpu = $cpu; Elapsed = $elapsed }
        }
        $rows | Export-Csv -LiteralPath $OutputPath -NoTypeInformation -Encoding UTF8 -Append:($sample -gt 0) -NoClobber
        $remaining = $DurationSeconds - $clock.Elapsed.TotalSeconds
        if ($remaining -le 0) {
            break
        }
        Start-Sleep -Milliseconds ([int][math]::Ceiling(1000 * [math]::Min($IntervalSeconds, $remaining)))
        $sample++
    }
    Write-Output $OutputPath
}
finally {
    foreach ($process in $processes) {
        $process.Dispose()
    }
}
