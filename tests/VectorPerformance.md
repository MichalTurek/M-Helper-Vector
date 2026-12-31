# Vector performance tests

Run from the repository root in 64-bit Windows PowerShell 5.1. You can leave M-Helper running. The temporary builds use separate filenames and the current checkout. The tests do not install or launch the desktop app.

```powershell
.\Test-VectorPerformance.ps1
.\Test-VectorPerformance.ps1 -Full
.\Test-VectorPerformance.ps1 -Full -Seconds 180
```

With no switches, the runner executes the profile regression suite, parses synthetic telemetry and runs the real Intel tuning logic against simulated registers. It exercises firmware overrides, ignored writes, BIOS locks, voltage encoding and rollback, fan curves, sleep and power-source decisions, Curve Lab ownership, NVIDIA clock argument generation and P0 buffer layout. No hardware tuning commands run in this mode. GitHub Actions uses this mode. The optional `-Assembly` supplies the main executable to the first suite only.

## Reading the laptop

`-Full` adds a timestamped JSON file to the current directory. It reads the saved M-Helper INI, Windows power policies, Intel sensors, the existing MSI WMI provider, NVIDIA P0 offsets and a short nvidia-smi snapshot. Some readings require an existing PawnIO driver, compatible firmware and elevated access. The script does not install drivers or register WMI classes. It sends Intel OC mailbox read requests for core and cache. No voltage, clock, fan or power target is applied to live hardware. Querying the GPU can wake it.

| Status | Meaning |
| --- | --- |
| MATCH | The observed setting agrees with a saved target within the stated tolerance. |
| DIFF | The reading differs. Check which profile is active and whether auto-apply is enabled. |
| WARN | A possible constraint or conflict, such as a lower MMIO limit or an NVIDIA clock event. |
| INFO | A measurement or policy with no comparable target. |
| UNKNOWN | A missing or unverifiable reading. |

The CPU values in mV are offsets. The P0 deltas are offsets in MHz. Neither measures the entire GPU voltage/frequency curve. The clock ceiling and Dynamic Boost cannot be proven from instantaneous clocks and watts. The saved INI can differ from pending changes in the UI. A difference alone does not establish a fault. Simulated tests throw on failure. Hardware findings are diagnostic and do not determine the script exit code.

## Windows power mode

The highlighted button shows the saved preference for the current power source. If Windows cannot report a preference, the highlight follows the effective mode and the panel flags the missing reading. Refreshing only reads the state. The selector leaves the MSI mode, CPU boost and energy saver alone.

With the charger connected, select Best Performance in the newly built app. Wait for a refresh and compare `Windows preference` with `Power overlay` in the full report. If the first is Performance and the second is Efficiency, check the separate Energy Saver reading below and Windows power policies. A difference alone cannot identify the cause. The timed CSV includes `WinSource`, `WinSelected`, `WinActive` and `EnergySaver` for comparison across focus changes.

The CSV field `EnergySaver` preserves the old battery saver flag from GetSystemPowerStatus. It cannot rule out every energy saving state on AC.

### Optional Energy Saver automation

In Fans + Power, enable the experimental energy saver checkbox on Windows 11 24H2 or newer. While M-Helper runs, it requests Energy Saver on battery and off on AC. It runs once when enabled, on startup and on power source changes including during sleep. Manual changes persist until the next transition or restart. Disabling the checkbox or exiting stops automation and leaves the last Windows setting in place.

This uses an undocumented Windows notification also used by [G-Helper](https://github.com/seerge/g-helper/blob/main/app/Mode/PowerNative.cs). The switch reading is separate from the active overlay. A question mark means no recognized value. Windows may ignore the request. The rule does not edit registry values, change the battery threshold or select MSI profiles.

Test with the charger connected, then unplug and reconnect. Wait a few seconds at each step. Compare the switch in Windows Settings with the M-Helper readout and check that the original AC power mode returns. The test suite simulates these events without sending notifications.

### Standalone Windows check

Run `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Test-VectorWindowsMode.ps1 -Seconds 60` in a normal terminal. This one script needs no other repository files. It samples Windows every half second and prints changes without writing settings or files. Use `-Seconds 0` for one sample. The separate `-SelfTest` uses simulated notifications only.

1. Plug in the charger. Keep the same MSI mode and game state. Start with M-Helper open.
2. Select Best Performance, wait five seconds, then exit M-Helper from the tray. Check that Helper changes to Off. It detects processes named M-Helper or VectorPower.
3. In Windows Settings, select Balanced and then Best Performance for plugged-in operation, allowing five seconds per selection. Leave the base plan alone. Compare Selected and Overlay with and without M-Helper.
4. Optionally repeat during a game and switch focus. Runtime comes from the Windows effective power mode V2 callback, which can report GameMode. Saver uses the separate GUID_ENERGY_SAVER_STATUS notification. A question mark means no usable answer. BatteryFlag is the older battery saver flag. The readings are sequential, so compare stable samples. A mismatch alone does not identify a process or prove throttling.

## Reproducing a drop

Start the game first. Use the same replay section, charger, graphics and frame limit for both runs. Allow each mode to settle before starting a trace. Use separate runs for Balanced and Extreme. Note the local time of the FPS drop, since the logger does not capture FPS.

`-Full -Seconds 180` also saves a CSV with sequential NVIDIA and Intel samples roughly once a second. Time and CpuTime are separate timestamps. CPU package power is an interval average and the first value can be unavailable. CPU MAX and P-AVG use M-Helper's existing clock reader on supported CPUs. Missing sensors stay unavailable. Watch for changes in GPU load, power cap flags, CPU clocks and active limit reasons at the same time. A low GPU draw by itself cannot identify a power cap. The trace requires nvidia-smi. The JSON snapshot is saved first even when tracing is unavailable.
