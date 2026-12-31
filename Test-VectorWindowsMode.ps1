# Windows PowerShell 5.1. Read-only, standalone, no admin or M-Helper required.
[CmdletBinding()]
param(
    [ValidateRange(0,1800)][int]$Seconds = 60,
    [switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
if (-not ('VectorModeMonitor' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class VectorModeMonitor
{
    // Keep callbacks rooted for their entire native lifetime. No PowerShell on callback threads.
    private delegate void ModeHandler(int mode, IntPtr context);
    private delegate uint SettingHandler(IntPtr context, uint kind, IntPtr setting);
    private static readonly ModeHandler OnMode = delegate(int n, IntPtr ctx) { runtime = n; };
    private static readonly SettingHandler OnSetting = ReadSetting;
    private static readonly Guid SaverId = new Guid("550e8400-e29b-41d4-a716-446655440000");
    private static readonly Guid Perf = new Guid("ded574b5-45a0-4f42-8737-46345c09c238");
    private static readonly Guid Eff = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static volatile int runtime = -1, saver = -1;
    private static IntPtr modeHandle, saverHandle;

    [StructLayout(LayoutKind.Sequential)]
    private struct Recipient { public IntPtr Callback, Context; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Status { public byte Source, Flag, Level, BatterySaver; public uint Life, Full; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out Status status);
    [DllImport("powrprof.dll")] private static extern uint PowerGetUserConfiguredACPowerMode(out Guid value);
    [DllImport("powrprof.dll")] private static extern uint PowerGetUserConfiguredDCPowerMode(out Guid value);
    [DllImport("powrprof.dll")] private static extern uint PowerGetEffectiveOverlayScheme(out Guid value);
    [DllImport("powrprof.dll")] private static extern int PowerRegisterForEffectivePowerModeNotifications(
        uint version, ModeHandler callback, IntPtr context, out IntPtr handle);
    [DllImport("powrprof.dll")] private static extern int PowerUnregisterFromEffectivePowerModeNotifications(IntPtr handle);
    [DllImport("powrprof.dll")] private static extern uint PowerSettingRegisterNotification(
        ref Guid id, uint flags, ref Recipient sub, out IntPtr handle);
    [DllImport("powrprof.dll")] private static extern uint PowerSettingUnregisterNotification(IntPtr handle);
    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr key, out IntPtr plan);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    private static uint ReadSetting(IntPtr context, uint kind, IntPtr p)
    {
        // PBT_POWERSETTINGCHANGE: GUID, DWORD length, then a DWORD ENERGY_SAVER_STATUS.
        if (kind == 0x8013 && p != IntPtr.Zero && Marshal.ReadInt32(p, 16) == 4 &&
            (Guid)Marshal.PtrToStructure(p, typeof(Guid)) == SaverId)
            saver = Marshal.ReadInt32(p, 20);
        return 0;
    }

    public static void Start()
    {
        if (modeHandle != IntPtr.Zero || saverHandle != IntPtr.Zero)
            throw new InvalidOperationException("Monitor already registered");
        runtime = saver = -1;
        IntPtr h;
        try {
            if (PowerRegisterForEffectivePowerModeNotifications(2, OnMode, IntPtr.Zero, out h) == 0)
                modeHandle = h;
        } catch (EntryPointNotFoundException) { }
        try {
            Guid id = SaverId;
            Recipient sub = new Recipient { Callback = Marshal.GetFunctionPointerForDelegate(OnSetting), Context = IntPtr.Zero };
            if (PowerSettingRegisterNotification(ref id, 2, ref sub, out h) == 0) saverHandle = h;
        } catch (EntryPointNotFoundException) { }
    }

    public static void Stop()
    {
        if (modeHandle != IntPtr.Zero && PowerUnregisterFromEffectivePowerModeNotifications(modeHandle) == 0)
            modeHandle = IntPtr.Zero;
        if (saverHandle != IntPtr.Zero && PowerSettingUnregisterNotification(saverHandle) == 0)
            saverHandle = IntPtr.Zero;
    }

    private static string Plan()
    {
        IntPtr p;
        if (PowerGetActiveScheme(IntPtr.Zero, out p) != 0 || p == IntPtr.Zero) return "?";
        try {
            string id = ((Guid)Marshal.PtrToStructure(p, typeof(Guid))).ToString();
            switch (id) {
                case "381b4222-f694-41f0-9685-ff5bb260df2e": return "Balanced";
                case "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c": return "HighPerformance";
                case "a1841308-3541-4fab-bc81-f71556f20b4a": return "PowerSaver";
                default: return id;
            }
        } finally { LocalFree(p); }
    }

    private static string Name(Guid id)
    {
        if (id == Perf) return "Performance";
        if (id == Eff) return "Efficiency";
        return id == Guid.Empty ? "Balanced" : id.ToString();
    }

    private static string RuntimeName(int value)
    {
        string[] names = { "BatterySaver", "BetterBattery", "Balanced", "HighPerformance",
                           "MaxPerformance", "GameMode", "MixedReality" };
        return value >= 0 && value < names.Length ? names[value] : "?";
    }

    private static string SaverName(int value)
    {
        return value == 0 ? "Off" : value == 1 ? "Standard" : value == 2 ? "High" : "?";
    }

    public static string Sample()
    {
        Status status;
        bool ok = GetSystemPowerStatus(out status);
        string source = !ok || status.Source > 1 ? "?" : status.Source == 1 ? "AC" : "DC";
        string selected = "?", overlay = "?";
        Guid g;
        try {
            if (source == "AC" && PowerGetUserConfiguredACPowerMode(out g) == 0) selected = Name(g);
            if (source == "DC" && PowerGetUserConfiguredDCPowerMode(out g) == 0) selected = Name(g);
        } catch (EntryPointNotFoundException) { }
        try {
            if (PowerGetEffectiveOverlayScheme(out g) == 0) overlay = Name(g);
        } catch (EntryPointNotFoundException) { }
        return source + " Plan=" + Plan() + " Selected=" + selected + " Overlay=" + overlay +
            " Runtime=" + RuntimeName(runtime) + " Saver=" + SaverName(saver) +
            " BatteryFlag=" + (!ok || status.BatterySaver > 1 ? "?" : status.BatterySaver.ToString());
    }

    public static void SelfTest()
    {
        if (Name(Perf) != "Performance" || Name(Eff) != "Efficiency" || Name(Guid.Empty) != "Balanced" ||
            RuntimeName(1) != "BetterBattery" || RuntimeName(4) != "MaxPerformance" ||
            RuntimeName(5) != "GameMode" || RuntimeName(-1) != "?" || SaverName(-1) != "?" ||
            SaverName(0) != "Off" || SaverName(2) != "High" || Marshal.SizeOf(typeof(Status)) != 12)
            throw new InvalidOperationException("Mode decoder failed");
        IntPtr p = Marshal.AllocHGlobal(24);
        try {
            Marshal.StructureToPtr(SaverId, p, false);
            Marshal.WriteInt32(p, 16, 4);
            Marshal.WriteInt32(p, 20, 1);
            OnSetting(IntPtr.Zero, 0x8013, p);
            Marshal.WriteInt32(p, 16, 2);
            Marshal.WriteInt32(p, 20, 0);
            OnSetting(IntPtr.Zero, 0x8013, p);
            if (SaverName(saver) != "Standard") throw new InvalidOperationException("Saver payload failed");
        } finally { saver = -1; Marshal.FreeHGlobal(p); }
    }
}
'@
}
if ($SelfTest) {
    [VectorModeMonitor]::SelfTest()
    Write-Host 'PASS Windows runtime modes and energy saver notifications (simulated)'
    return
}

Write-Host "Read-only. Monitoring for $Seconds s. Only changes and the last sample are shown. ? = unavailable."
& "$env:SystemRoot\System32\powercfg.exe" /getactivescheme
$last = $null
try {
    [VectorModeMonitor]::Start()
    Start-Sleep -Milliseconds 400
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $helper = if (Get-Process -Name 'M-Helper','VectorPower' -ErrorAction SilentlyContinue) { 'On' } else { 'Off' }
        $line = "Helper=$helper " + [VectorModeMonitor]::Sample()
        $done = $clock.Elapsed.TotalSeconds -ge $Seconds
        if ($line -ne $last -or $done) { Write-Output ("{0:HH:mm:ss.fff} {1}" -f (Get-Date), $line) }
        $last = $line
        if (!$done) { Start-Sleep -Milliseconds 500 }
    } while (!$done)
} finally {
    [VectorModeMonitor]::Stop()
}
