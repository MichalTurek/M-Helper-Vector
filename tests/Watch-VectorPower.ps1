# Windows PowerShell 5.1. Run during the game. Polling can wake the GPU.
# .\Watch-VectorPower.ps1 -Seconds 90
# .\Watch-VectorPower.ps1 -SelfTest     # synthetic samples only
[CmdletBinding()]
param(
    [ValidateRange(1,1800)][int]$Seconds = 90,
    [switch]$SelfTest,
    [switch]$Snapshot,
    [Diagnostics.Process]$CpuReader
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

function Add-VectorCpuSample($Row, $Cpu) {
    foreach ($field in 'CpuTime','CpuW','CpuMaxMHz','CpuPAvgMHz','CpuLimits','CpuReason','WinSource','WinSelected','WinActive','EnergySaver') {
        $value = if ($null -eq $Cpu) { 'N/A' } else { $Cpu.$field }
        Add-Member -InputObject $Row -MemberType NoteProperty -Name $field -Value $value
    }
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
    Add-VectorCpuSample $row $null
    if ($row.CpuW -ne 'N/A' -or $row.Index -ne '1') { throw 'Missing CPU sample misread' }
    $paired = ConvertFrom-VectorSample '0, P0, 98, 159.57, 2340, 64' @($basic.Keys) Online
    $cpu = [pscustomobject]@{CpuTime='T1';CpuW='28.2';CpuMaxMHz='3900';CpuPAvgMHz='3800';CpuLimits='MSR 45W/90W';CpuReason='PL1';WinSource='AC';WinSelected='Performance';WinActive='Efficiency';EnergySaver='False'}
    Add-VectorCpuSample $paired $cpu
    if ($paired.WinSource -ne 'AC' -or $paired.WinSelected -ne 'Performance' -or
        $paired.WinActive -ne 'Efficiency' -or $paired.EnergySaver -ne 'False') {
        throw 'Power mode sample mismatch'
    }
    if ($paired.CpuReason -ne 'PL1' -or $paired.CpuW -ne '28.2' -or $paired.DrawW -ne '159.57') {
        throw 'Paired CPU and GPU samples were misaligned'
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
$readCpu = $null -ne $CpuReader
do {
    $start = $timer.ElapsedMilliseconds
    $lines = @(& $smi ("--query-gpu=" + ($fields -join ',')) '--format=csv,noheader,nounits')
    if ($LASTEXITCODE -ne 0 -or !$lines.Count) { throw 'GPU query failed. Check nvidia-smi.exe.' }
    $powerSource = [System.Windows.Forms.SystemInformation]::PowerStatus.PowerLineStatus.ToString()
    $cpu = $null
    if ($readCpu) {
        try {
            $CpuReader.StandardInput.WriteLine('sample')
            $CpuReader.StandardInput.Flush()
            $pending = $CpuReader.StandardOutput.ReadLineAsync()
            if (!$pending.Wait(2500) -or !$pending.Result) { throw 'No CPU response' }
            $cpu = $pending.Result | ConvertFrom-Json
        } catch {
            $readCpu = $false
            Write-Warning 'CPU reader unavailable. Continuing GPU trace.'
        }
    }
    foreach ($line in $lines) {
        $row = ConvertFrom-VectorSample $line $columns $powerSource
        if ($Snapshot) { $row; continue }
        if ($null -ne $CpuReader) { Add-VectorCpuSample $row $cpu }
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
