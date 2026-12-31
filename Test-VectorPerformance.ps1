# Windows PowerShell 5.1 x64. No switches = isolated tests only.
# -Full also reads the current machine. -Seconds N adds a timed NVIDIA trace.
[CmdletBinding()]
param(
    [switch]$Full,
    [ValidateRange(0,1800)][int]$Seconds = 0,
    [string]$Assembly
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
if (!$Full -and $Seconds) { throw 'Use -Full to opt into hardware sampling.' }
if (![Environment]::Is64BitProcess) { throw 'Run 64-bit Windows PowerShell.' }
$watch = Join-Path $PSScriptRoot 'tests\Watch-VectorPower.ps1'
$regression = Join-Path $PSScriptRoot 'tests\VectorPower.ps1'
if ($Assembly) { & $regression -Assembly $Assembly } else { & $regression }
& $watch -SelfTest
& (Join-Path $PSScriptRoot 'Test-VectorWindowsMode.ps1') -SelfTest

$dir = Join-Path ([IO.Path]::GetTempPath()) ('vector-probe-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $dir
try {
    $exe = Join-Path $dir 'VectorProbe.exe'
    & (Join-Path $PSScriptRoot 'build.ps1') -VectorProbe -Out $exe
    & $exe --test
    if ($LASTEXITCODE -ne 0) { throw "Vector probe tests failed ($LASTEXITCODE)" }
    $missing = 'sample' | & $exe --offline-stream | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $missing.CpuW -ne 'N/A' -or $missing.CpuLimits -ne 'N/A' -or
        $missing.WinSource -ne 'N/A' -or $missing.WinSelected -ne 'N/A' -or
        $missing.WinActive -ne 'N/A' -or $missing.EnergySaver -ne 'N/A') {
        throw 'Missing sensors must remain unavailable'
    }
    if (!$Full) { return }

    # The controller validates the bundled modules before using an existing driver.
    foreach ($module in 'IntelMSR.bin','IntelMCHBAR.bin') {
        $path = Join-Path $PSScriptRoot $module
        if (Test-Path -LiteralPath $path -PathType Leaf) { Copy-Item -LiteralPath $path -Destination $dir }
    }
    $stamp = [DateTimeOffset]::Now
    $raw = Join-Path $dir 'snapshot.json'
    Write-Host 'Reading current hardware. NVIDIA queries may wake the GPU.'
    & $exe --report $raw
    if ($LASTEXITCODE -ne 0) { throw "Hardware snapshot failed ($LASTEXITCODE)" }
    $rows = @(Get-Content -LiteralPath $raw -Raw -Encoding UTF8 | ConvertFrom-Json | ForEach-Object { $_ })
    $samples = @()
    try {
        $samples = @(& $watch -Snapshot)
    } catch {
        Write-Warning 'NVIDIA telemetry unavailable. Other checks remain valid.'
    }
    if (!$samples.Count) {
        $rows += [pscustomobject]@{ Check='NVIDIA telemetry'; Saved=$null; Observed=$null; Status='UNKNOWN'; Note='nvidia-smi unavailable' }
    }
    foreach ($sample in $samples) {
        foreach ($name in 'BusyPct','DrawW','EnforcedLimitW','ClockMHz','MemoryMHz','TempC','PowerCap','ThermalSW','ThermalHW','PowerBrake') {
            $value = [string]$sample.$name
            $state = if ($value -match 'N/A|Not Supported|Unknown|Error' -or !$value) { 'UNKNOWN' }
                     elseif ($value -eq 'Active') { 'WARN' } else { 'INFO' }
            $rows += [pscustomobject]@{ Check="GPU $($sample.Index) $name"; Saved=$null; Observed=$value; Status=$state; Note='nvidia-smi snapshot' }
        }
    }
    $out = Join-Path (Get-Location).Path ('VectorPerformance-' + $stamp.ToString('yyyyMMdd-HHmmss-fff') + '.json')
    $comparisons = @($rows | Where-Object { $_.Status -in 'MATCH','DIFF' }).Count
    $report = [ordered]@{
        ComparedSettings = $comparisons
        Captured = $stamp.ToString('o')
        Checks = $rows
        Nvidia = $samples
    }
    $report | ConvertTo-Json -Depth 6 | Out-File -LiteralPath $out -NoClobber -Encoding utf8
    $rows | Format-Table Status,Check,Saved,Observed,Note -AutoSize -Wrap | Out-String -Width 160 | Write-Host
    $rows | Group-Object Status | ForEach-Object { Write-Host "$($_.Name) $($_.Count)" }
    Write-Host "Report saved to $out"
    Write-Host "Hardware settings compared: $comparisons"
    if (!$comparisons) {
        Write-Warning 'No saved setting could be compared to hardware. Passing simulations do not verify live settings.'
    }
    if (($rows | Where-Object { $_.Check -eq 'Administrator access' -and $_.Observed -eq 'False' }) -and
        ($rows | Where-Object { $_.Status -eq 'UNKNOWN' -and $_.Check -in 'Intel MSR','MSI EC' })) {
        Write-Warning 'CPU or EC readings missing. Retry -Full from an administrator PowerShell window.'
    }
    Write-Host 'DIFF is a difference from saved settings. UNKNOWN is an unverified reading.'
    if ($Seconds) {
        $start = New-Object System.Diagnostics.ProcessStartInfo
        $start.FileName = $exe
        $start.Arguments = '--stream'
        $start.UseShellExecute = $false
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.CreateNoWindow = $true
        $reader = [Diagnostics.Process]::Start($start)
        try {
            & $watch -Seconds $Seconds -CpuReader $reader
        } finally {
            $reader.StandardInput.Close()
            if (!$reader.WaitForExit(3000)) { $reader.Kill(); $reader.WaitForExit() }
            $reader.Dispose()
        }
    }
} finally {
    Remove-Item -LiteralPath $dir -Recurse -Force
}
