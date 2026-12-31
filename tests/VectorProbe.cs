using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;
using MHelper.Hardware;

namespace MHelper
{
    // Alternative console entry point, excluded from release builds.
    internal static class VectorProbe
    {
        private static readonly List<object> rows = new List<object>();
        private static AppSettings settings;
        private static bool game;

        internal static string Compare(double? target, double? actual, double tolerance)
        {
            if (!actual.HasValue || Double.IsNaN(actual.Value) || Double.IsInfinity(actual.Value)) return "UNKNOWN";
            if (!target.HasValue) return "INFO";
            return Math.Abs(target.Value - actual.Value) <= tolerance ? "MATCH" : "DIFF";
        }

        private static void Add(string name, string saved, string observed, string status, string note)
        {
            rows.Add(new { Check = name, Saved = saved, Observed = observed, Status = status, Note = note });
        }

        private static void Info(string name, object value, string note = "")
        {
            Add(name, null, value == null ? null : value.ToString(), value == null ? "UNKNOWN" : "INFO", note);
        }

        private static void Number(string name, double? target, double? actual, double tolerance, string note)
        {
            Add(name, target.HasValue ? target.Value.ToString("0.##") : null,
                actual.HasValue ? actual.Value.ToString("0.##") : null, Compare(target, actual, tolerance), note);
        }

        private static void Exact(string name, string target, string actual, string note)
        {
            Add(name, target, actual, actual == null ? "UNKNOWN" : target == null ? "INFO" :
                String.Equals(target, actual, StringComparison.OrdinalIgnoreCase) ? "MATCH" : "DIFF", note);
        }

        private static void Section(string name, Action read)
        {
            try { read(); }
            catch (Exception ex) { Info(name, null, ex.GetType().Name); }
        }

        private static int Main(string[] args)
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                if (args.Length == 1 && args[0] == "--test") { VectorChecks.Run(); return 0; }
                if (args.Length == 1 && args[0] == "--stream") { StreamSamples(true); return 0; }
                if (args.Length == 1 && args[0] == "--offline-stream") { StreamSamples(false); return 0; }
                if (args.Length != 2 || args[0] != "--report") return 2;
                using (var saved = AppSettings.LoadReadOnly())
                {
                    settings = saved;
                    bool ok = settings.LoadedForProbe;
                    Info("M-Helper INI", ok ? "Loaded" : null, ok ? "Disk snapshot, not unsaved changes" : "Missing or unreadable. No targets inferred.");
                    game = ok && settings.GetExtraBool("Game.Active", false);
                    if (ok)
                    {
                        Info("Game profile", game);
                        Info("CPU hold", settings.CpuTuneHeld);
                        Info("Intel auto apply", settings.GetIntelSnapshot().AutoApplyOnStartup);
                    }
                    Section("Administrator access", Access);
                    Section("Power policy", WindowsPolicy);
                    Section("Intel", Intel);
                    Section("NVIDIA", Nvidia);
                    Section("MSI EC", Cooling);
                }
                using (var stream = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream)) writer.Write(new JavaScriptSerializer().Serialize(rows));
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }

        [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(IntPtr root, IntPtr scheme, ref Guid group, ref Guid key, out uint value);
        [DllImport("powrprof.dll")] private static extern uint PowerReadDCValueIndex(IntPtr root, IntPtr scheme, ref Guid group, ref Guid key, out uint value);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr p);

        private static void PlanValue(IntPtr scheme, string name, string guid)
        {
            Guid sub = new Guid("54533251-82be-4824-96c1-47b60b740d00"), key = new Guid(guid);
            uint v;
            Info(name + " AC", PowerReadACValueIndex(IntPtr.Zero, scheme, ref sub, ref key, out v) == 0 ? v.ToString() : null, "Base plan index");
            Info(name + " DC", PowerReadDCValueIndex(IntPtr.Zero, scheme, ref sub, ref key, out v) == 0 ? v.ToString() : null, "Base plan index");
        }

        private static void Access()
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                bool admin = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                Info("Administrator access", admin, admin ? "Probe process" : "Some CPU and MSI EC readings may require an elevated shell");
            }
        }

        private static void WindowsPolicy()
        {
            var state = SystemTuning.ReadWindowsPower();
            PowerLineStatus ac = !state.OnAc.HasValue ? PowerLineStatus.Unknown :
                state.OnAc.Value ? PowerLineStatus.Online : PowerLineStatus.Offline;
            Info("Power source", ac == PowerLineStatus.Unknown ? null : ac.ToString());
            if (settings.LoadedForProbe) Info("AC/DC rule", MainForm.PowerRuleFor(settings, ac), "Configured rule only. See MSI mode for actual EC state");
            IntPtr scheme;
            if (PowerGetActiveScheme(IntPtr.Zero, out scheme) == 0 && scheme != IntPtr.Zero)
            {
                try
                {
                    PlanValue(scheme, "Boost", "be337238-0d82-4146-a960-4f3749d470c7");
                    PlanValue(scheme, "EPP", "36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
                    PlanValue(scheme, "Max CPU %", "bc5038f7-23e0-4960-96da-33abaf5935ec");
                }
                finally { LocalFree(scheme); }
            }
            else Info("Power plan", null);
            Info("Windows preference", ModeName(state.Configured), "Saved for the current power source");
            Info("Power overlay", ModeName(state.Effective), state.Different ?
                "Windows is using a different mode from the saved preference" : "Effective Windows mode");
            Info("Saver automation", settings.LoadedForProbe ? (bool?)settings.GetExtraBool(WindowsSaver.Key, false) : null, "Saved opt-in");
            Info("Energy saver switch", WindowsSaver.ReadSwitch(), "EnergySaverState, separate from battery flag");
            Info("Battery saver flag", state.EnergySaver, "Legacy SystemStatusFlag. Use Test-VectorWindowsMode.ps1 for Energy Saver status");
        }

        private static string ModeName(WindowsPowerMode mode)
        {
            switch (mode)
            {
                case WindowsPowerMode.BestPowerEfficiency: return "Efficiency";
                case WindowsPowerMode.Balanced: return "Balanced";
                case WindowsPowerMode.BestPerformance: return "Performance";
                default: return null;
            }
        }

        private static void Limit(string name, int? target, double watts, bool enabled)
        {
            if (!enabled) Exact(name, target.HasValue ? target.ToString() : null, "Disabled", "MSR enable bit clear");
            else Number(name, target, watts, 1.5, "MSR, tolerance 1.5 W");
        }

        // One CPU sample per request from the NVIDIA logger. EOF closes all driver handles.
        private static void StreamSamples(bool live)
        {
            var json = new JavaScriptSerializer();
            using (var cpu = live ? new IntelMsrController() : null)
            {
                double watts;
                uint bits;
                bool available = live && cpu.ReadDiagnostics().Ok;
                if (available) cpu.TryReadLivePower(out watts, out bits);
                while (Console.ReadLine() == "sample")
                {
                    int max = 0, avg = 0;
                    string limits = null, reason = null, power = null;
                    if (available)
                    {
                        if (cpu.TryReadLivePower(out watts, out bits)) power = watts.ToString("0.0");
                        cpu.TryReadOverlayClocks(true, out max, out avg, out limits, out reason);
                    }
                    var state = live ? SystemTuning.ReadWindowsPower() : new WindowsPowerReading();
                    Console.WriteLine(json.Serialize(new {
                        WinSource = !state.OnAc.HasValue ? "N/A" : state.OnAc.Value ? "AC" : "DC",
                        WinSelected = ModeName(state.Configured) ?? "N/A",
                        WinActive = ModeName(state.Effective) ?? "N/A",
                        EnergySaver = state.EnergySaver.HasValue ? state.EnergySaver.Value.ToString() : "N/A",
                        CpuTime = DateTimeOffset.Now.ToString("o"),
                        CpuW = power ?? "N/A", CpuMaxMHz = max > 0 ? max.ToString() : "N/A",
                        CpuPAvgMHz = avg > 0 ? avg.ToString() : "N/A",
                        CpuLimits = limits ?? "N/A", CpuReason = reason ?? "N/A"
                    }));
                }
            }
        }

        private static void Intel()
        {
            var pref = settings.GetIntelSnapshot();
            bool compare = settings.LoadedForProbe && !settings.CpuTuneHeld;
            int? pl1 = compare && pref.Pl1Enabled ? (int?)pref.Pl1Watts : null;
            int? pl2 = compare && pref.Pl2Enabled ? (int?)pref.Pl2Watts : null;
            using (var cpu = new IntelMsrController())
            {
                var d = cpu.ReadDiagnostics();
                if (!d.Ok)
                {
                    Info("Intel MSR", null, d.Error);
                    const string unavailable = "Read-back unavailable";
                    Number("PL1 W", pl1, null, 1.5, unavailable);
                    Number("PL2 W", pl2, null, 1.5, unavailable);
                    Number("CPU limit C", compare && pref.TempEnabled ? (double?)pref.TempLimitC : null, null, 0, unavailable);
                    Number("Core offset mV", compare && pref.UvEnabled ? (double?)pref.UvMv : null, null, 2, unavailable);
                    Number("Cache offset mV", compare && pref.UvEnabled ? (double?)pref.UvCacheMv : null, null, 2, unavailable);
                    Info("MMIO and CPU clocks", null, unavailable);
                    return;
                }
                if (pl2.HasValue && (pl1.HasValue || d.Pl1Enabled))
                {
                    int floor = pl1 ?? (int)Math.Round(d.Pl1Watts);
                    if (pl2.Value < floor)
                    {
                        Info("PL2 requested W", pl2, "Raised to active PL1 up to the application limit");
                        pl2 = Math.Min(floor, IntelMsrController.MaxPl2W);
                    }
                }
                Limit("PL1 W", pl1, d.Pl1Watts, d.Pl1Enabled);
                Limit("PL2 W", pl2, d.Pl2Watts, d.Pl2Enabled);
                Info("MSR power lock", d.PowerLimitLocked);
                Info("TCC lock", d.TccOffsetLocked);
                bool validTj = d.TjMaxC >= 70 && d.TjMaxC <= 120;
                Number("CPU limit C", compare && pref.TempEnabled && validTj ? (double?)Math.Min(pref.TempLimitC, d.TjMaxC) : null,
                    validTj ? (double?)d.EffectiveTempLimitC : null, 0, "TjMax minus TCC offset");
                string error;
                double a, b;
                bool first, second;
                ulong raw;
                if (cpu.TryReadMmioPowerLimits(out a, out first, out b, out second, out raw, out error))
                {
                    Mmio("PL1", first, a, d.Pl1Enabled, d.Pl1Watts);
                    Mmio("PL2", second, b, d.Pl2Enabled, d.Pl2Watts);
                }
                else Info("MMIO PL1/PL2", null, error);
                int core, cache;
                bool uv = cpu.TryReadVoltageOffsets(out core, out cache, out error);
                Number("Core offset mV", compare && pref.UvEnabled ? (double?)pref.UvMv : null, uv ? (double?)core : null, 2, uv ? "OC mailbox" : error);
                Number("Cache offset mV", compare && pref.UvEnabled ? (double?)pref.UvCacheMv : null, uv ? (double?)cache : null, 2, uv ? "OC mailbox" : error);
                double watts;
                uint bits;
                cpu.TryReadLivePower(out watts, out bits);
                Thread.Sleep(320);
                bool havePower = cpu.TryReadLivePower(out watts, out bits);
                Info("CPU package W", havePower ? watts.ToString("0.0") : null, "Short sample");
                int max, avg;
                string limits, reason;
                cpu.TryReadOverlayClocks(true, out max, out avg, out limits, out reason);
                Info("CPU MAX MHz", max > 0 ? max.ToString() : null);
                Info("CPU P-AVG MHz", avg > 0 ? avg.ToString() : null);
                Info("CPU limit reason", reason);
            }
        }

        private static void Mmio(string name, bool on, double limit, bool msrOn, double msr)
        {
            bool lower = on && limit > 0 && msrOn && limit + 1.5 < msr;
            Add("MMIO " + name + " W", null, on ? limit.ToString("0.#") : "Disabled",
                lower ? "WARN" : "INFO", lower ? "Lower than the MSR limit" : "Independent firmware limit");
        }

        internal static bool CompareGpuOffsets(bool enabled, bool curveLab)
        {
            return enabled && !curveLab;
        }

        private static void Nvidia()
        {
            string detail, err;
            bool lab = GpuTuning.CurveLabInUse(out detail);
            bool enabled = settings.LoadedForProbe && settings.GetExtraBool(MainForm.KeyCatGpu, true) &&
                settings.GetExtraBool(GpuTuning.KeyEnabled, false);
            if (settings.LoadedForProbe) Info("GPU tuning enabled", enabled, "Saved category and tuning flags");
            Add("Curve Lab", null, lab ? "Reserved" : "No marker", lab && enabled ? "WARN" : "INFO",
                lab ? "Curve Lab takes precedence. Live V/F curve unverified." : "Marker only");
            var gpu = GpuTuning.Read(false, out err);
            bool ok = gpu != null && gpu.Awake && String.IsNullOrEmpty(err);
            if (!ok) Info("NVAPI P0", null, err ?? "GPU sleeping or unavailable");
            bool compare = CompareGpuOffsets(enabled, lab);
            int core = settings.GetExtraInt(GpuTuning.KeyCore, 0), mem = settings.GetExtraInt(GpuTuning.KeyMem, 0);
            Number("GPU core delta MHz", compare ? (double?)core : null,
                ok && gpu.HasCoreOffset ? (double?)gpu.CoreMhz : null, 5, "P0 offset, tolerance 5 MHz");
            Number("VRAM delta MHz", compare ? (double?)mem : null,
                ok && gpu.HasMemoryOffset ? (double?)gpu.MemMhz : null, 5, "P0 offset, tolerance 5 MHz");
            int cap = settings.GetExtraInt(GpuTuning.KeyLimit, 0);
            Add("GPU clock cap MHz", enabled && cap > 0 ? cap.ToString() : null, null, "UNKNOWN",
                settings.GetExtraBool(GpuTuning.KeyLimitActive, false) && cap <= 0 ? "Pending reset marker" : "Current clock cannot prove a cap");
            Info("Dynamic Boost", null, "Power draw alone cannot identify Dynamic Boost");
        }

        private static void Cooling()
        {
            string err;
            using (var ec = MsiAcpi.TryOpen(out err))
            {
                if (ec == null || !ec.CanWrite)
                {
                    Info("MSI EC", null, err ?? "Unsupported firmware or unavailable WMI");
                    Info("MSI mode", null, "No verified EC read-back");
                    Info("Cooler Boost and fans", null, "No verified EC read-back");
                    return;
                }
                byte? shift = ec.ReadEc(MsiAcpi.RegShiftMode), cb = ec.ReadEc(MsiAcpi.RegCoolerBoost);
                string mode = shift.HasValue && Enum.IsDefined(typeof(ShiftMode), (int)shift.Value) ? ((ShiftMode)shift.Value).ToString() : null;
                string target = game ? settings.GetExtra("Game.Profile.Shift") : null;
                Exact("MSI mode", target == "Extreme" || target == "Balanced" || target == "Eco" ? target : null, mode, "EC read-back");
                Exact("Cooler Boost", game ? settings.GetExtra("Game.Profile.CoolerBoost") : null,
                    cb.HasValue ? ((cb.Value & 128) != 0).ToString() : null, "EC bit 7");
                int cpu, gpu, duty;
                FanMode fm;
                bool boost;
                bool live = ec.TryReadFanLiveState(out cpu, out gpu, out duty, out fm, out boost);
                Info("CPU fan RPM", live ? cpu.ToString() : null);
                Info("GPU fan RPM", live ? gpu.ToString() : null);
                var fan = settings.GetCustomFanSettings();
                bool custom = settings.LoadedForProbe && fan.Enabled && cb.HasValue && (cb.Value & 128) == 0;
                Exact("Fan mode", custom ? "Advanced" : null, live && fm != FanMode.Unknown ? fm.ToString() : null, "EC read-back");
                FanTables table;
                bool have = ec.TryReadFanTables(out table);
                Exact("CPU fan table", custom ? String.Join(",", ec.FanSpeedsAsWritten(fan.CpuSpeeds)) : null,
                    have ? String.Join(",", table.CpuSpeeds) : null, "Seven EC slots");
                Exact("GPU fan table", custom ? String.Join(",", ec.FanSpeedsAsWritten(fan.GpuSpeeds)) : null,
                    have ? String.Join(",", table.GpuSpeeds) : null, "Seven EC slots");
            }
        }
    }
}
