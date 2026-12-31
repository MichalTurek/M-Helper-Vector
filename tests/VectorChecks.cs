using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MHelper.Hardware;

namespace MHelper.Hardware
{
    // In-memory transport for the real IntelMsrController. Unknown requests fail closed.
    internal sealed class VectorRegisters
    {
        internal ulong Limits = 0x002483C000558168UL; // PL2 120 W, PL1 45 W, 1/8 W units
        internal ulong Thermal = 0x00640041UL; // TjMax 100
        internal bool IgnorePower, RejectCache, RejectThermal;
        internal int PowerWrites;
        internal readonly uint[] Offset = new uint[3];
        private ulong response;

        internal bool Read(uint address, out ulong value)
        {
            switch (address)
            {
                case 0x606: value = 3; return true;
                case 0x610: value = Limits; return true;
                case 0x1a2: value = Thermal; return true;
                case 0x150: value = response; return true;
                default: value = 0; return false;
            }
        }

        internal bool Write(uint address, ulong value)
        {
            if (address == 0x610)
            {
                PowerWrites++;
                if ((Limits >> 63) != 0 || (value >> 63) != 0) return false;
                if (!IgnorePower) Limits = value;
                return true;
            }
            if (address == 0x1a2)
            {
                if (RejectThermal) return false;
                Thermal = value;
                return true;
            }
            if (address != 0x150 || (value >> 63) == 0) return false;
            int plane = (int)((value >> 40) & 255);
            int op = (int)((value >> 32) & 255);
            if ((plane != 0 && plane != 2) || (op != 16 && op != 17)) return false;
            if (op == 17)
            {
                if (plane == 2 && RejectCache) return false;
                Offset[plane] = (uint)((value >> 21) & 2047);
            }
            response = (ulong)Offset[plane] << 21;
            return true;
        }
    }
}

namespace MHelper
{
    internal static class VectorChecks
    {
        private static int count;
        private static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("Failed: " + name);
            count++;
        }

        private static void WindowsModes()
        {
            var modes = new[] { WindowsPowerMode.BestPowerEfficiency, WindowsPowerMode.Balanced, WindowsPowerMode.BestPerformance };
            var ids = new[] { new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"), Guid.Empty,
                new Guid("ded574b5-45a0-4f42-8737-46345c09c238") };
            var state = new WindowsPowerReading { OnAc = true };
            Check(state.Highlight == WindowsPowerMode.Unknown, "no invented balanced reading");
            Check(!state.Confirmed(WindowsPowerMode.Unknown, true), "unknown is never confirmed");
            Check(SystemTuning.DecodeWindowsMode(new Guid("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")) == WindowsPowerMode.Unknown, "custom mode");

            int ac = 0, dc = 0, legacy = 0;
            Guid written = Guid.Empty;
            SystemTuning.ModeWriter plug = delegate(ref Guid g) { ac++; written = g; return 0; };
            SystemTuning.ModeWriter battery = delegate(ref Guid g) { dc++; written = g; return 0; };
            Func<Guid, uint> fallback = delegate(Guid g) { legacy++; written = g; return 0; };
            for (int i = 0; i < modes.Length; i++)
            {
                Check(SystemTuning.DecodeWindowsMode(ids[i]) == modes[i], "Windows mode mapping");
                Check(SystemTuning.WritePowerPreference(modes[i], true, plug, battery, fallback) == 0 &&
                    ac == i + 1 && dc == i && written == ids[i], "AC only");
                Check(SystemTuning.WritePowerPreference(modes[i], false, plug, battery, fallback) == 0 &&
                    ac == i + 1 && dc == i + 1 && written == ids[i], "DC only");
                state.Configured = WindowsPowerMode.Unknown;
                state.Effective = modes[i];
                Check(state.Highlight == modes[i] && !state.Confirmed(modes[i], true), "effective only");
                state.Configured = modes[i];
                state.Effective = WindowsPowerMode.Unknown;
                Check(state.Highlight == modes[i] && !state.Confirmed(modes[i], true), "preference only");
                foreach (var active in modes)
                {
                    state.Effective = active;
                    Check(state.Highlight == modes[i] && state.Different == (active != modes[i]), "selection vs effective");
                    Check(state.Confirmed(modes[i], true) == (active == modes[i]), "read-back required");
                    Check(!state.Confirmed(modes[i], false), "source changed during write");
                }
            }

            var perf = WindowsPowerMode.BestPerformance;
            Check(!state.Confirmed(WindowsPowerMode.Balanced, true), "unchanged after request");
            Check(SystemTuning.WritePowerPreference(perf, null, plug, battery, fallback) != 0, "source unknown");
            Check(SystemTuning.WritePowerPreference(WindowsPowerMode.Unknown, true, plug, battery, fallback) != 0, "invalid mode");
            Check(ac == 3 && dc == 3 && legacy == 0, "invalid input never writes");
            SystemTuning.ModeWriter denied = delegate(ref Guid g) { return 5; };
            Check(SystemTuning.WritePowerPreference(perf, true, denied, battery, fallback) == 5 && legacy == 0, "preserve OS error");
            SystemTuning.ModeWriter missing = delegate(ref Guid g) { throw new EntryPointNotFoundException(); };
            Check(SystemTuning.WritePowerPreference(modes[0], false, plug, missing, fallback) == 0 &&
                legacy == 1 && written == ids[0], "legacy only for missing API");
        }

        internal static void Run()
        {
            WindowsModes();
            bool? previous = null;
            int sent = 0, calls = 0;
            Func<int, int> send = delegate(int code) { sent = code; calls++; return code == 2 ? 0 : 5; };
            WindowsSaver.Transition(false, true, ref previous, send);
            WindowsSaver.Transition(true, null, ref previous, send);
            Check(calls == 0 && !previous.HasValue, "disabled or unknown source");
            Check(WindowsSaver.Transition(true, true, ref previous, send) == 0 && sent == 2 && calls == 1, "AC disables saver");
            WindowsSaver.Transition(true, true, ref previous, send);
            WindowsSaver.Transition(true, null, ref previous, send);
            Check(calls == 1 && previous == true, "same source keeps manual override");
            Check(WindowsSaver.Transition(true, false, ref previous, send) == 5 && sent == 1 && calls == 2, "DC enables saver and surfaces error");
            WindowsSaver.Transition(true, false, ref previous, send);
            Check(calls == 2, "no write loop after error");
            WindowsSaver.Transition(true, true, ref previous, send);
            Check(calls == 3 && sent == 2, "charger restored");
            WindowsSaver.Transition(false, true, ref previous, send);
            WindowsSaver.Transition(true, true, ref previous, send);
            Check(calls == 4 && sent == 2, "opt in again");
            Check(WindowsSaver.Decode(1) == true && WindowsSaver.Decode(2) == false &&
                WindowsSaver.Decode(0) == null && WindowsSaver.Decode(3) == null, "saver switch readback");
            Console.WriteLine("PASS Windows energy saver source transitions (simulated)");
            Console.WriteLine("PASS Windows AC/DC selection, effective mode and overrides");
            Intel();
            Console.WriteLine("PASS Intel simulated writes, read-back, locks and rollback");
            Profiles();
            Console.WriteLine("PASS fan curves, undervolt profiles, AC/DC and resume rules");
            Graphics();
            Console.WriteLine("PASS GPU buffer, bounds, clock commands and wake timing");
            Check(VectorProbe.Compare(45, 45.5, 1.5) == "MATCH", "rounding");
            Check(VectorProbe.Compare(75, 45, 1.5) == "DIFF", "limit mismatch");
            Check(VectorProbe.Compare(null, 45, 0) == "INFO", "no requested target");
            Check(VectorProbe.Compare(45, null, 0) == "UNKNOWN", "missing read-back");
            Check(VectorProbe.Compare(0, null, 0) == "UNKNOWN", "unavailable is not zero");
            Console.WriteLine("PASS Vector performance ({0} additional checks)", count);
        }

        private static void Intel()
        {
            var hw = new VectorRegisters();
            ulong original = hw.Limits, thermal = hw.Thermal;
            using (var cpu = new IntelMsrController(hw))
            {
                var before = cpu.ReadDiagnostics();
                Check(before.Ok && before.Pl1Watts == 45 && before.Pl2Watts == 120, "RAPL units");
                Check(cpu.ApplyTuning(75, 140, 87, -80, -50).Ok, "combined settings");
                var d = cpu.ReadDiagnostics();
                Check(d.Pl1Enabled && d.Pl1Watts == 75 && d.Pl2Enabled && d.Pl2Watts == 140, "combined limits");
                Check((hw.Limits & 0xFFFF0000FFFF0000UL) == (original & 0xFFFF0000FFFF0000UL), "preserve windows");
                Check(d.EffectiveTempLimitC == 87 && hw.Thermal == (thermal | (13UL << 24)), "TCC field isolation");
                Check(hw.Offset[0] == 1966 && hw.Offset[2] == 1997, "signed core/cache packing");
                Check(cpu.ApplyTuning(null, 150, null).Ok, "drop PL1, temp and UV while keeping PL2");
                d = cpu.ReadDiagnostics();
                Check(d.Pl1Watts == 45 && d.Pl2Watts == 150 && hw.Thermal == thermal, "partial restore");
                Check(hw.Offset[0] == 0 && hw.Offset[2] == 0, "UV restore");
                Check(cpu.ApplyTuning(null, null, null).Ok && hw.Limits == original, "exact full restore");

                Check(cpu.ApplyTuning(150, 90, 110).EffectivePl2W == 150, "PL2 raised to PL1");
                Check(cpu.ReadDiagnostics().EffectiveTempLimitC == 100, "cap at TjMax");
                Check(cpu.ApplyTuning(1, 999, 25).Ok, "clamp requests");
                d = cpu.ReadDiagnostics();
                Check(d.Pl1Watts == 15 && d.Pl2Watts == 200 && d.EffectiveTempLimitC == 65, "lower/upper bounds");
                Check(cpu.ApplyTuning(null, null, null).Ok, "clear limits");
            }
            hw = new VectorRegisters();
            hw.Limits &= ~(1UL << 47);
            using (var cpu = new IntelMsrController(hw))
            {
                Check(cpu.ApplyTuning(160, null, null).Ok && !cpu.ReadDiagnostics().Pl2Enabled, "disabled PL2 stays off");
                hw.Limits = (hw.Limits & ~65535UL) | 0x81E0UL;
                int writes = hw.PowerWrites;
                Check(cpu.ApplyTuning(null, null, null).Ok && hw.PowerWrites == writes && cpu.ReadDiagnostics().Pl1Watts == 60, "firmware override wins");
            }
            hw = new VectorRegisters();
            hw.Limits |= 1UL << 63;
            using (var cpu = new IntelMsrController(hw))
                Check(!cpu.ApplyTuning(80, 120, null).Ok && hw.PowerWrites == 0, "locked power register");
            hw = new VectorRegisters { IgnorePower = true };
            using (var cpu = new IntelMsrController(hw))
                Check(!cpu.ApplyTuning(80, 140, null).Ok && hw.Limits == original, "firmware ignores write");
            hw = new VectorRegisters { RejectThermal = true };
            using (var cpu = new IntelMsrController(hw))
            {
                var result = cpu.ApplyTuning(80, null, 85);
                Check(!result.Ok && result.PartlyApplied && result.TempBlocked && hw.Thermal == thermal, "partial BIOS refusal");
            }
            hw = new VectorRegisters { RejectCache = true };
            using (var cpu = new IntelMsrController(hw))
            {
                var result = cpu.ApplyTuning(null, null, null, -80, -40);
                Check(result.UndervoltBlocked && hw.Offset[0] == 0 && hw.Offset[2] == 0, "failed cache reverts core");
            }
            hw = new VectorRegisters();
            using (var cpu = new IntelMsrController(hw))
            {
                for (int mv = -125; mv <= 0; mv++)
                {
                    int core, cache;
                    string err;
                    Check(cpu.ApplyTuning(null, null, null, mv, -125 - mv).Ok, "offset apply " + mv);
                    Check(cpu.TryReadVoltageOffsets(out core, out cache, out err) && core == mv && cache == -125 - mv, "offset round trip " + mv);
                }
            }
        }

        private static void Profiles()
        {
            using (var s = new AppSettings(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".ini")))
            {
                s.UpdateIntelUndervolt(true, -200, 15, false);
                var a = s.GetIntelSnapshot();
                Check(a.UvMv == -125 && a.UvCacheMv == 0 && !a.UvLinked, "independent UV bounds");
                s.UpdateIntelUndervolt(true, -65, -5, true);
                Check(s.GetIntelSnapshot().UvCacheMv == -65, "linked UV");
                int[] raw = { -5, 15, 5, 70, 40, 100, 999 };
                int[] gpu = { 0, 0, 0, 0, 0, 0, 0 };
                s.UpdateCustomFanSettings(true, raw, gpu);
                var fan = s.GetCustomFanSettings();
                Check(fan.Enabled && String.Join(",", fan.CpuSpeeds) == "0,15,20,70,70,100,150", "fan monotonicity and ceiling");
                Check(String.Join(",", fan.GpuSpeeds) == "0,0,20,30,40,50,60", "fan minimums");
                fan.CpuSpeeds[0] = 90;
                Check(s.GetCustomFanSettings().CpuSpeeds[0] == 0, "snapshot isolation");
                s.CaptureGameKeys(AppSettings.GameSavedPrefix);
                s.UpdateIntelUndervolt(true, -90, -40, false);
                s.UpdateCustomFanSettings(true, gpu, raw);
                s.CaptureGameKeys(AppSettings.GameProfilePrefix);
                Check(s.RestoreGameKeys(AppSettings.GameSavedPrefix) && s.GetIntelSnapshot().UvLinked &&
                      s.GetCustomFanSettings().CpuSpeeds[3] == 70, "exit game restores UV and fans");
                Check(s.RestoreGameKeys(AppSettings.GameProfilePrefix) && s.GetIntelSnapshot().UvCacheMv == -40 &&
                      s.GetCustomFanSettings().GpuSpeeds[3] == 70, "reenter game restores UV and fans");
                s.SetExtra(MainForm.KeyAutoAcMode, "Extreme");
                s.SetExtra(MainForm.KeyAutoBatMode, "Eco");
                const PowerLineStatus ac = PowerLineStatus.Online, dc = PowerLineStatus.Offline, missing = PowerLineStatus.Unknown;
                Check(MainForm.PowerRuleFor(s, ac) == ShiftMode.Unknown, "automation disabled");
                s.SetExtra(MainForm.KeyAutoEnabled, true);
                Check(MainForm.ResumeRule(s, ac, dc) == ShiftMode.Eco, "unplug during sleep");
                Check(MainForm.ResumeRule(s, dc, ac) == ShiftMode.Extreme, "plug during sleep");
                Check(MainForm.ResumeRule(s, ac, ac) == ShiftMode.Unknown, "keep manual profile");
                Check(MainForm.ResumeRule(s, missing, ac) == ShiftMode.Unknown && MainForm.ResumeRule(s, dc, missing) == ShiftMode.Unknown, "missing source");
                Check(MainForm.RepeatWake(false, true, 9999, 0) && !MainForm.RepeatWake(false, true, 10000, 0), "duplicate resume threshold");
                Check(!MainForm.RepeatWake(true, true, 1, 0) && !MainForm.RepeatWake(false, false, 1, 0), "real sleep and first wake");
                Check(MainForm.RepeatWake(false, true, int.MinValue, int.MaxValue), "tick counter wraps");
            }
        }

        private static void Graphics()
        {
            int mv, mhz;
            Check(GpuTuning.TryCurveMarker("mhz=2500\r\nmv=870", out mv, out mhz) && mv == 870 && mhz == 2500, "Curve Lab reserves clocks");
            Check(!GpuTuning.TryCurveMarker("mhz=2500\nmv=0", out mv, out mhz), "Curve Lab reset");
            Check(!GpuTuning.TryCurveMarker("mv=invalid", out mv, out mhz), "malformed curve marker");
            Check(!VectorProbe.CompareGpuOffsets(true, true) && VectorProbe.CompareGpuOffsets(true, false)
                && !VectorProbe.CompareGpuOffsets(false, false), "respect Curve Lab ownership");
            var info = GpuTuning.DefaultInfo("NVIDIA GeForce RTX 5080 Laptop GPU");
            int core = 9999, memory = -9999;
            GpuTuning.ClampOffsets(info, ref core, ref memory);
            Check(core == 400 && memory == -500, "5080 defaults");
            info.CoreMin = -100; info.MemMax = 750;
            core = -500; memory = 9999;
            GpuTuning.ClampOffsets(info, ref core, ref memory);
            Check(core == -100 && memory == 750, "narrower driver limits");
            IntPtr buf = Marshal.AllocHGlobal(88);
            try
            {
                GpuTuning.WriteClock(buf, 0, 0, core);
                GpuTuning.WriteClock(buf, 44, 4, memory);
                Check(Marshal.ReadInt32(buf, 0) == 0 && Marshal.ReadInt32(buf, 12) == -100000, "core delta kHz");
                Check(Marshal.ReadInt32(buf, 44) == 4 && Marshal.ReadInt32(buf, 56) == 750000, "memory delta kHz");
            }
            finally { Marshal.FreeHGlobal(buf); }
            bool set;
            Check(GpuTuning.ClockArguments(null, out set) == "-rgc" && !set, "clear clock");
            Check(GpuTuning.ClockArguments(0, out set) == "-rgc" && !set, "zero resets");
            Check(GpuTuning.ClockArguments(10, out set) == "-lgc 0,500" && set, "lower bound");
            Check(GpuTuning.ClockArguments(2500, out set) == "-lgc 0,2500" && set, "clock command");
            Check(GpuTuning.ClockArguments(9999, out set) == "-lgc 0,3200" && set, "upper bound");
            int polls = 0;
            Check(!MainForm.CountGpuWake(ref polls, 1) && !MainForm.CountGpuWake(ref polls, 1), "short wake");
            Check(!MainForm.CountGpuWake(ref polls, 0) && polls == 0, "sleep resets wake count");
            Check(!MainForm.CountGpuWake(ref polls, 1) && !MainForm.CountGpuWake(ref polls, 1) && MainForm.CountGpuWake(ref polls, 1), "sustained wake");
        }
    }
}
