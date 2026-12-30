# Windows PowerShell 5.1. From a checkout run .\tests\VectorPower.ps1
# Standalone use: .\VectorPower.ps1 -Assembly C:\path\to\VectorPower.exe
# Use only a trusted build. We load its managed code without starting the app.
[CmdletBinding()]
param([string]$Assembly)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

if (!$Assembly) {
    $build = Join-Path (Split-Path -Parent $PSScriptRoot) 'build.ps1'
    if (!(Test-Path -LiteralPath $build -PathType Leaf)) {
        throw 'Pass -Assembly with the path to your built VectorPower.exe or M-Helper.exe.'
    }
    # Never overwrite the installed executable or the release archive.
    $work = Join-Path ([IO.Path]::GetTempPath()) ('vector-test-' + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $work
    try {
        $Assembly = Join-Path $work 'VectorPower.exe'
        & $build -Out $Assembly
        $bytes = [IO.File]::ReadAllBytes($Assembly)
    } finally {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
} else {
    $bytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Assembly).ProviderPath)
}
Write-Host "Testing $Assembly"
$binary = [Reflection.Assembly]::Load($bytes)
$script:checks = 0
$baseline = $binary.GetType('MHelper.Hardware.IntelBaseline',$true)
$parse = $baseline.GetMethod('Parse')
$b = $parse.Invoke($null, @(''))
function Assert-Vector([bool]$ok, [string]$case) {
    if (!$ok) { throw "Failed: $case" }
    $script:checks++
}
function Test-Restore($state, [int]$index, [long]$current, [long]$expected) {
    $values = [object[]]@($index, $current, [long]0)
    $yes = $baseline.GetMethod('CanRestore').Invoke($state, $values)
    return ($yes -and ($values[2] -eq $expected))
}
$pl1 = 0
$pl2 = 1
# A repeated apply must not turn a tuned value into the firmware baseline.
$b.BeforeWrite($pl1, 0x128200, 0x8100)
$b.Wrote($pl1, 0x8100)
$b.BeforeWrite($pl1, 0x8100, 0x8180)
$b.Wrote($pl1, 0x8180)
$b = $parse.Invoke($null, @($b.ToString()))
Assert-Vector (Test-Restore $b $pl1 0x8180 0x128200) 'PL1 survives profile reapply and save/load'
Assert-Vector (!$b.HasOurs($pl2)) 'PL1 alone leaves PL2 untouched'
$probe = [object[]]@($pl1, [long]0x8280, [long]0)
Assert-Vector (!$baseline.GetMethod('CanRestore').Invoke($b,$probe)) 'respect firmware changes'
$b.BeforeWrite($pl2, 0x200, 0x8300)
$b.Wrote($pl2, 0x8300)
$b.Forget($pl1)
Assert-Vector (Test-Restore $b $pl2 0x8300 0x200) 'restore disabled PL2 independently'
Assert-Vector (!$parse.Invoke($null,@('bad')).AnyOurs) 'ignore malformed state'

# A firmware override must become the next baseline. Ignore changes to
# the time window when identifying our write, but preserve it on restore.
$b = $parse.Invoke($null,@(''))
$b.BeforeWrite(0,0x128200,0x8100)
$b.Wrote(0,0x8100)
Assert-Vector (Test-Restore $b 0 0x338100 0x128200) 'ignore time-window drift'
$b.BeforeWrite(0,0x448240,0x8180)
$b.Wrote(0,0x8180)
Assert-Vector (Test-Restore $b 0 0x8180 0x448240) 'adopt newer firmware PL1'
$b.Wrote(0,0x8240)
Assert-Vector (!$b.AnyOurs) 'returning to stock clears ownership'
foreach ($i in 0,1,2) {
    $b = $parse.Invoke($null,@(''))
    $b.BeforeWrite($i,12,12)
    $b.Wrote($i,12)
    Assert-Vector (!$b.KnowsStock($i) -and !$b.HasOurs($i)) "unknown baseline $i"
}
$b = $parse.Invoke($null,@(''))
$b.BeforeWrite(2,7,20)
$b.Wrote(2,20)
foreach ($i in 3,4) {
    $b.BeforeWrite($i,-55,-55)
    $b.Wrote($i,-55)
    Assert-Vector (Test-Restore $b $i -55 0) "recover old undervolt $i"
}
$b = $parse.Invoke($null,@($b.ToString()))
Assert-Vector (Test-Restore $b 2 20 7) 'temperature survives serialization'
$b = $parse.Invoke($null,@('16777216:1,-1:2,64:3,-301:-4,1:-5'))
foreach ($i in 0..4) {
    Assert-Vector (!$b.KnowsStock($i)) "reject out-of-range baseline $i"
}
Write-Host "PASS Intel baseline ($script:checks checks)"

# Exhaust every transition between the 16 subsets of resettable limits.
$form = $binary.GetType('MHelper.MainForm',$true)
$privateStatic = [Reflection.BindingFlags]'Static,NonPublic'
$drop = $form.GetMethod('LimitDropped',$privateStatic)
$kind = $drop.GetParameters()[0].ParameterType
$fields = 'Pl1','Pl2','IntelTemp','Tdp'
$states = New-Object 'object[]' 16
foreach ($mask in 0..15) {
    $state = [Activator]::CreateInstance($kind)
    for ($bit = 0; $bit -lt $fields.Count; $bit++) {
        $kind.GetField($fields[$bit]).SetValue($state,[bool]($mask -band (1 -shl $bit)))
    }
    $states[$mask] = $state
}
foreach ($before in 0..15) {
    foreach ($after in 0..15) {
        $expected = ($before -band (-bnot $after)) -ne 0
        $actual = $drop.Invoke($null,@($states[$before],$states[$after]))
        Assert-Vector ($expected -eq $actual) "limit mask $before -> $after expected $expected"
    }
}
Write-Host 'PASS 256 limit transitions'
foreach ($name in 'Uv','Co','RyzenTemp') {
    $state = [Activator]::CreateInstance($kind)
    $kind.GetField($name).SetValue($state,$true)
    Assert-Vector (!$drop.Invoke($null,@($state,$states[0]))) "no mode reset for $name alone"
}
$shift = $form.GetMethod('ParseShift',$privateStatic)
foreach ($name in 'Eco','Balanced','Extreme','invalid') {
    $expected = if ($name -eq 'invalid') { 'Unknown' } else { $name }
    Assert-Vector ($shift.Invoke($null,@($name)).ToString() -ceq $expected) "mode $name"
}

# Use a fresh settings object, never Load(), Save(), EC, MSR or NVAPI.
$type = $binary.GetType('MHelper.Hardware.AppSettings',$true)
# In Windows PowerShell, Join-Path can leave a PSObject inside the object[]
# passed to ConstructorInfo.Invoke. Bind the public string constructor directly.
$ini = [IO.Path]::Combine([IO.Path]::GetTempPath(), [guid]::NewGuid().ToString('N') + '.ini')
$prefs = $type::new([string]$ini)
function Assert-Everyday([string]$case) {
    $cpu = $prefs.GetIntelSnapshot()
    Assert-Vector ($cpu.Pl1Enabled -and $cpu.Pl1Watts -eq 45 -and !$cpu.Pl2Enabled -and !$cpu.TempEnabled) $case
}
try {
    $privateInstance = [Reflection.BindingFlags]'Instance,NonPublic'
    $actualPath = $type.GetField('_settingsPath',$privateInstance).GetValue($prefs)
    Assert-Vector ($actualPath -ceq $ini) 'isolated settings path'
    Write-Host 'PASS mode parsing and isolated settings constructor'
    $prefs.SetExtra('Cpu.TuneHeld',$true)
    Assert-Vector ($prefs.CpuTuneHeld) 'hold before explicit edit'
    $prefs.UpdateIntelPreferences($false,$true,45,$false,80,$false,85)
    Assert-Vector (!$prefs.CpuTuneHeld) 'explicit edit clears hold'
    $prefs.CaptureModeProfile('Balanced')
    Assert-Vector (!$prefs.RestoreModeProfile('Extreme')) 'missing profile'
    Assert-Everyday 'missing profile leaves settings alone'
    $prefs.UpdateIntelPreferences($false,$false,60,$true,110,$true,90)
    $prefs.CaptureModeProfile('Extreme')
    $prefs.CaptureGameKeys('Game.Profile.')
    Assert-Vector ($prefs.RestoreModeProfile('Balanced')) 'restore Balanced'
    Assert-Everyday 'Balanced settings'
    $prefs.CaptureGameKeys('Game.Saved.')
    Assert-Vector ($prefs.RestoreGameKeys('Game.Profile.')) 'enter game'
    $cpu = $prefs.GetIntelSnapshot()
    Assert-Vector (!$cpu.Pl1Enabled -and $cpu.Pl2Enabled -and $cpu.Pl2Watts -eq 110 -and $cpu.TempEnabled -and $cpu.TempLimitC -eq 90) 'game limits'
    Assert-Vector ($prefs.RestoreGameKeys('Game.Saved.')) 'leave game'
    Assert-Everyday 'return from game'
    Assert-Vector ($prefs.RestoreModeProfile('Extreme')) 'restore Extreme'
    Assert-Vector ($prefs.GetIntelSnapshot().Pl2Enabled) 'Extreme still has PL2'

    # Simulate interruption during the game's CPU tuning guard.
    $prefs.SetExtra('Game.Active',$true)
    $pending = $type.GetField('_intelApplyPending',$privateInstance)
    $pending.SetValue($prefs,$true)
    $recover = $type.GetMethod('RecoverFromGameLocked',$privateInstance)
    $recover.Invoke($prefs,$null)
    Assert-Everyday 'crash restores everyday settings'
    Assert-Vector (!$pending.GetValue($prefs)) 'clear pending game write'
    Assert-Vector (!$prefs.GetExtraBool('Game.Active',$true)) 'clear game active'
    Assert-Vector ($prefs.GetExtraBool('Game.Recovered',$false)) 'request mode recovery'
    Assert-Vector ($prefs.GetExtraBool('Game.CpuCrash',$false)) 'flag game tuning crash'
    Assert-Vector (!$prefs.GetExtraBool('Game.Profile.IntelPl2Enabled',$true)) 'disable suspect PL2'
    $recover.Invoke($prefs,$null)
    Assert-Everyday 'recovery is idempotent'
    Write-Host 'PASS mode, Game Mode and crash recovery'

    $gpu = $binary.GetType('MHelper.GpuTuning',$true).GetMethod('HasSavedWork')
    $gpuArgs = [object[]]@($prefs.PSObject.BaseObject)
    Assert-Vector (!$gpu.Invoke($null,$gpuArgs)) 'nothing pending on fresh GPU settings'
    $prefs.SetExtra('Gpu.Enabled',$true)
    Assert-Vector ($gpu.Invoke($null,$gpuArgs)) 'enabled GPU tuning'
    $prefs.SetExtra('Gpu.Enabled',$false)
    $prefs.SetExtra('Gpu.LimitActive',$true)
    $prefs.SetExtra('Gpu.LimitMhz',2400)
    Assert-Vector (!$gpu.Invoke($null,$gpuArgs)) 'disabled tuning with saved clock'
    $prefs.SetExtra('Gpu.LimitMhz',0)
    Assert-Vector ($gpu.Invoke($null,$gpuArgs)) 'retain deferred GPU reset'
    $prefs.SetExtra('Gpu.LimitActive',$false)
    Assert-Vector (!$gpu.Invoke($null,$gpuArgs)) 'no retry after reset'
    Write-Host 'PASS deferred GPU settings'
} finally {
    $prefs.Dispose()
}
Assert-Vector (!(Test-Path -LiteralPath $ini)) 'no settings written'
Write-Host "PASS Vector power regression tests ($script:checks checks)"
