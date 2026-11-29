#requires -Version 5.1
$ErrorActionPreference = 'Stop'
$measure = Join-Path $PSScriptRoot '../../scripts/Measure-FirewallResources.ps1'
$output = Join-Path ([IO.Path]::GetTempPath()) ('minimalfirewall-performance-' + [guid]::NewGuid() + '.csv')
$child = $null
$invariant = [Globalization.CultureInfo]::InvariantCulture
$originalCulture = [Threading.Thread]::CurrentThread.CurrentCulture

function Assert($condition, [string] $message) {
    if (!$condition) { throw $message }
}

try {
    [Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::GetCultureInfo('fr-FR')
    # Exercise real CPU deltas without launching Minimal Firewall or changing its settings.
    $child = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList @(
        '-NoProfile', '-NonInteractive', '-Command',
        '"$clock = [Diagnostics.Stopwatch]::StartNew(); while ($clock.Elapsed.TotalSeconds -lt 30) { [void][math]::Sqrt(12345) }"'
    ) -WindowStyle Hidden -PassThru
    & $measure -ProcessId @($child.Id, $PID, $child.Id) -OutputPath $output -DurationSeconds 2 -IntervalSeconds 0.25 | Out-Null
    $rows = @(Import-Csv -LiteralPath $output)
    $samples = @($rows | Group-Object Sample)
    Assert ($samples.Count -ge 3) 'Expected several samples.'
    foreach ($sample in $samples) {
        Assert ($sample.Count -eq 2) 'Each sample must contain exactly the two distinct selected PIDs.'
        Assert (@($sample.Group | Where-Object { [int]$_.ProcessId -notin @($child.Id, $PID) }).Count -eq 0) 'Unexpected PID.'
    }
    foreach ($group in ($rows | Group-Object ProcessId)) {
        $previous = $null
        foreach ($row in $group.Group) {
            Assert ([long]$row.PrivateBytes -gt 0 -and [long]$row.WorkingSetBytes -gt 0) 'Memory counters must be populated.'
            Assert ([int]$row.Handles -gt 0) 'Handle count must be populated.'
            Assert (![string]::IsNullOrEmpty($row.StartedUtc)) 'Process identity must include its start time.'
            if ($null -eq $previous) {
                Assert ($row.CPUPercentOneCore -eq '') 'First sample must not claim an interval CPU percentage.'
            }
            else {
                $elapsed = [double]::Parse($row.ElapsedSeconds, $invariant) - [double]::Parse($previous.ElapsedSeconds, $invariant)
                $cpu = [double]::Parse($row.CPUSeconds, $invariant) - [double]::Parse($previous.CPUSeconds, $invariant)
                $actual = [double]::Parse($row.CPUPercentOneCore, $invariant)
                Assert ($elapsed -gt 0 -and $cpu -ge 0) 'Counter deltas must be monotonic.'
                Assert ([math]::Abs($actual - 100 * $cpu / $elapsed) -lt 0.05) 'CPU percentage must use actual elapsed time and one core.'
            }
            $previous = $row
        }
    }
    $busyRows = @($rows | Where-Object { [int]$_.ProcessId -eq $child.Id -and $_.CPUPercentOneCore -ne '' })
    Assert (@($busyRows | Where-Object { [double]::Parse($_.CPUPercentOneCore, $invariant) -gt 0 }).Count -gt 0) 'Busy process must register CPU usage.'

    $before = [IO.File]::ReadAllText($output)
    $rejected = $false
    try { & $measure -ProcessId $PID -OutputPath $output -DurationSeconds 1 | Out-Null }
    catch { $rejected = $_.Exception.Message -like 'Output already exists:*' }
    Assert $rejected 'Existing capture must not be overwritten.'
    Assert ([IO.File]::ReadAllText($output) -eq $before) 'Rejected capture must leave existing data intact.'

    $rejected = $false
    try { & $measure -ProcessId $PID -OutputPath "$output.invalid" -DurationSeconds 1 -IntervalSeconds 2 | Out-Null }
    catch { $rejected = $_.Exception.Message -eq 'IntervalSeconds must not exceed DurationSeconds.' }
    Assert $rejected 'Reject an interval longer than the capture.'
    Assert (!(Test-Path -LiteralPath "$output.invalid")) 'Invalid input must not create output.'

    $child.Kill()
    $child.WaitForExit()
    $child.Dispose()
    $child = $null
    # Exit only after the first CSV write, making the mid-capture exit deterministic.
    $exitCommand = "while (!(Test-Path -LiteralPath '$($output.Replace("'", "''")).exit')) { Start-Sleep -Milliseconds 25 }"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($exitCommand))
    $child = Start-Process -FilePath (Get-Process -Id $PID).Path -ArgumentList @(
        '-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded
    ) -WindowStyle Hidden -PassThru
    $rejected = $false
    try { & $measure -ProcessId $child.Id -OutputPath "$output.exit" -DurationSeconds 5 -IntervalSeconds 0.25 | Out-Null }
    catch { $rejected = $_.Exception.Message -like 'Process * exited. Capture stopped;*' }
    Assert $rejected 'An exited process must stop capture instead of silently disappearing.'
    Assert (@(Import-Csv -LiteralPath "$output.exit").Count -ge 1) 'Keep earlier samples after a process exits.'
    Write-Output 'Performance checks passed.'
}
finally {
    [Threading.Thread]::CurrentThread.CurrentCulture = $originalCulture
    if ($null -ne $child) {
        if (!$child.HasExited) { $child.Kill() }
        $child.Dispose()
    }
    if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output }
    if (Test-Path -LiteralPath "$output.exit") { Remove-Item -LiteralPath "$output.exit" }
    if (Test-Path -LiteralPath "$output.invalid") { Remove-Item -LiteralPath "$output.invalid" }
}
