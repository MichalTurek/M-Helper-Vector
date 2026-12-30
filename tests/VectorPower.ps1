# Build with .\build.ps1 -Out VectorPower.exe first. No hardware access or UI startup.
param([string]$Assembly = '.\VectorPower.exe')
$ErrorActionPreference = 'Stop'
$binary = [Reflection.Assembly]::LoadFile((Resolve-Path -LiteralPath $Assembly).Path)
$baseline = $binary.GetType('MHelper.Hardware.IntelBaseline',$true)
$parse = $baseline.GetMethod('Parse')
$b = $parse.Invoke($null, @(''))
function Assert-Vector([bool]$ok, [string]$case) {
    if (!$ok) { throw "Failed: $case" }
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
# Removing PL1 while keeping PL2 must still count as dropping a limit.
$form = $binary.GetType('MHelper.MainForm',$true)
$drop = $form.GetMethod('LimitDropped', [Reflection.BindingFlags]'Static,NonPublic')
$kind = $drop.GetParameters()[0].ParameterType
$old = [Activator]::CreateInstance($kind)
$new = [Activator]::CreateInstance($kind)
$kind.GetField('Pl2').SetValue($old, $true)
$kind.GetField('Pl2').SetValue($new, $true)
Assert-Vector (!$drop.Invoke($null,@($old,$new))) 'unchanged profile'
$kind.GetField('Pl1').SetValue($old, $true)
Assert-Vector ($drop.Invoke($null,@($old,$new))) 'PL1 dropped while PL2 remains'
Write-Host 'Vector power regression tests passed.'
