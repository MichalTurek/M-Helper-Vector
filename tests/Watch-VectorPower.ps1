# Windows PowerShell 5.1. Run during the game. Polling can wake the GPU.
# .\Watch-VectorPower.ps1 -Seconds 90
# .\Watch-VectorPower.ps1 -SelfTest     # synthetic samples only
[CmdletBinding()]
param(
    [ValidateRange(1,1800)][int]$Seconds = 90,
    [switch]$SelfTest,
    [switch]$Snapshot
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

# Only numeric fields and simple driver flags, never device names or paths.
$basic = [ordered]@{
    Index = 'index'
    State = 'pstate'
    BusyPct = 'utilization.gpu'
    DrawW = 'power.draw'
    ClockMHz = 'clocks.current.graphics'
    TempC = 'temperature.gpu'
}
$optional = [ordered]@{
    EnforcedLimitW = 'enforced.power.limit'
    PowerCap = 'clocks_event_reasons.sw_power_cap'
    ThermalSW = 'clocks_event_reasons.sw_thermal_slowdown'
    ThermalHW = 'clocks_event_reasons.hw_thermal_slowdown'
    PowerBrake = 'clocks_event_reasons.hw_power_brake_slowdown'
    MemoryMHz = 'clocks.current.memory'
}

function ConvertFrom-VectorSample([string]$Line, [string[]]$Columns, [string]$PowerSource) {
    $values = $Line.Trim() -split '\s*,\s*'
    if ($values.Count -ne $Columns.Count -or $values[0] -notmatch '^\d+$') {
        throw "Unexpected nvidia-smi response: $Line"
    }
    $row = [ordered]@{ Time = [DateTimeOffset]::Now.ToString('o'); AC = $PowerSource }
    for ($i = 0; $i -lt $Columns.Count; $i++) {
        $row[$Columns[$i]] = $values[$i]
    }
    foreach ($key in $optional.Keys) {
        if (!$row.Contains($key)) { $row[$key] = 'N/A' }
    }
    return [pscustomobject]$row
}

if ($SelfTest) {
    $cols = @($basic.Keys) + @($optional.Keys)
    $row = ConvertFrom-VectorSample '0, P0, 98, 159.57, 2340, 64, 170.00, Active, Not Active, Not Active, Not Active, 12000' $cols Online
    if ($row.MemoryMHz -ne '12000' -or $row.DrawW -ne '159.57' -or $row.EnforcedLimitW -ne '170.00' -or $row.PowerCap -ne 'Active' -or $row.AC -ne 'Online') {
        throw 'Full telemetry mapping failed'
    }
    $row = ConvertFrom-VectorSample '1, P8, 2, [N/A], 210, 41' @($basic.Keys) Offline
    if ($row.Index -ne '1' -or $row.DrawW -ne '[N/A]' -or $row.PowerCap -ne 'N/A' -or $row.EnforcedLimitW -ne 'N/A') {
        throw 'Unavailable fields were misread'
    }
    $rejected = $false
    try { $null = ConvertFrom-VectorSample '0, P0' $cols Online } catch { $rejected = $true }
    if (!$rejected) { throw 'Accepted incomplete sample' }
    Write-Host 'PASS NVIDIA sample parser (full, unsupported, truncated)'
    return
}

$smi = (Get-Command nvidia-smi.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
Add-Type -AssemblyName System.Windows.Forms
$helpText = (& $smi --help-query-gpu | Out-String)
$columns = @($basic.Keys)
$fields = @($basic.Values)
foreach ($key in $optional.Keys) {
    if ($helpText.Contains($optional[$key])) {
        $columns += $key
        $fields += $optional[$key]
    }
}

$csv = Join-Path (Get-Location).Path ('VectorPower-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '.csv')
if (!$Snapshot) {
    Write-Host "Recording for $Seconds seconds to $csv"
    Write-Host 'Note the local time of FPS drops. This script does not measure FPS.'
}
$timer = [Diagnostics.Stopwatch]::StartNew()
$rows = 0
do {
    $start = $timer.ElapsedMilliseconds
    $lines = @(& $smi ("--query-gpu=" + ($fields -join ',')) '--format=csv,noheader,nounits')
    if ($LASTEXITCODE -ne 0 -or !$lines.Count) { throw 'GPU query failed. Check nvidia-smi.exe.' }
    $powerSource = [System.Windows.Forms.SystemInformation]::PowerStatus.PowerLineStatus.ToString()
    foreach ($line in $lines) {
        $row = ConvertFrom-VectorSample $line $columns $powerSource
        if ($Snapshot) { $row; continue }
        if ($rows -eq 0) {
            $row | Export-Csv -LiteralPath $csv -Encoding UTF8 -NoTypeInformation -NoClobber
        } else {
            $row | Export-Csv -LiteralPath $csv -Encoding UTF8 -NoTypeInformation -Append
        }
        $rows++
    }
    if ($Snapshot) { return }
    $delay = 1000 - ($timer.ElapsedMilliseconds - $start)
    if ($delay -gt 0) { Start-Sleep -Milliseconds $delay }
} while ($timer.Elapsed.TotalSeconds -lt $Seconds)
Write-Host "Recorded $rows rows in $csv"
