using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using MHelper.Hardware;

namespace MHelper
{
    // Per-mode settings (fan curve + CPU limits follow the performance mode) and
    // automatic battery / plugged-in switching (performance mode + built-in screen refresh rate).
    public sealed partial class MainForm
    {
        private ShiftMode _lastShift = ShiftMode.Unknown;
        private System.Windows.Forms.Timer _modeWatch;
        private int _lastAc = -1;              // -1 unknown, 0 battery, 1 plugged in
        private int _modeWatchBusy;
        private FanFollowHotter _fanFollow;
        private bool _powerModeDeferred;       // a battery / plugged-in mode was skipped while a game held the settings

        internal const string KeyAutoEnabled = "Auto.Enabled";
        internal const string KeyAutoBatMode = "Auto.BatMode";
        internal const string KeyAutoAcMode = "Auto.AcMode";
        internal const string KeyAutoBatHz = "Auto.BatHz";
        internal const string KeyAutoAcHz = "Auto.AcHz";

        private ShiftMode _gameShiftPick = ShiftMode.Unknown;

        private ShiftMode PowerRuleMode()
        {
            return PowerRuleFor(_settings, SystemInformation.PowerStatus.PowerLineStatus);
        }

        internal static ShiftMode PowerRuleFor(AppSettings settings, PowerLineStatus ac)
        {
            if (!settings.GetExtraBool(KeyAutoEnabled, false) || ac == PowerLineStatus.Unknown) return ShiftMode.Unknown;
            return ParseShift(settings.GetExtra(ac == PowerLineStatus.Online ? KeyAutoAcMode : KeyAutoBatMode, "None"));
        }

        internal static bool RepeatWake(bool sleeping, bool wokeBefore, int now, int previous)
        {
            return !sleeping && wokeBefore && unchecked(now - previous) < SameSleepMs;
        }

        internal static ShiftMode ResumeRule(AppSettings settings, PowerLineStatus before, PowerLineStatus now)
        {
            return before != PowerLineStatus.Unknown && before != now ? PowerRuleFor(settings, now) : ShiftMode.Unknown;
        }

        private void InitPowerFeatures()
        {
            _modeWatch = new System.Windows.Forms.Timer { Interval = 3000 };
            _modeWatch.Tick += delegate { PollShiftMode(); };
            if (_acpi != null) _fanFollow = new FanFollowHotter(_acpi, _settings);
            InitGameMode();
            UpdatePowerFeatures();   // also starts the overlay (if its category is on)

            // Startup: put the laptop in the state chosen for the current power source.
            var t = new System.Windows.Forms.Timer { Interval = 1500 };
            t.Tick += delegate { t.Stop(); t.Dispose(); if (IsDisposed) return; CheckPowerSourceAtStartup(); ApplyGpuTuningAsync(0); };
            t.Start();
        }

        /// <summary>Call after settings change: starts / stops the light mode watcher.</summary>
        private void UpdatePowerFeatures()
        {
            UpdateFanFollow();
            UpdateGameMode();
            if (_modeWatch == null) return;
            UpdateOverlay();
            bool need = _settings.PerModeEnabled && _acpi != null && _acpi.CanWrite;
            if (need && !_modeWatch.Enabled) { _lastShift = ShiftMode.Unknown; PollShiftMode(); _modeWatch.Start(); }
            else if (!need && _modeWatch.Enabled) _modeWatch.Stop();
        }

        private void DisposePowerFeatures()
        {
            EndGameOnExit();
            StopGpuWait();
            if (_modeWatch != null) { _modeWatch.Stop(); _modeWatch.Dispose(); _modeWatch = null; }
            DisposeOverlay();
            if (_fanFollow != null) { try { _fanFollow.Dispose(); } catch { } _fanFollow = null; }
        }

        /// <summary>Starts / stops "both fans follow the hotter chip" to match the settings.</summary>
        private void UpdateFanFollow()
        {
            if (_fanFollow != null) { try { _fanFollow.Update(); } catch { } }
        }

        // One EC register read every 3 s, only while per-mode settings are on (no GPU access).
        private void PollShiftMode()
        {
            if (_acpi == null || Interlocked.CompareExchange(ref _modeWatchBusy, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    byte? raw = _acpi.ReadEc(MsiAcpi.RegShiftMode);
                    ShiftMode m = ShiftModeFromByte(raw);
                    if (m != ShiftMode.Unknown && !IsDisposed && IsHandleCreated)
                    {
                        try { BeginInvoke((Action)(() => NoteShiftMode(m))); } catch { }
                    }
                }
                catch { }
                finally { Interlocked.Exchange(ref _modeWatchBusy, 0); }
            });
        }

        private static ShiftMode ShiftModeFromByte(byte? raw)
        {
            if (!raw.HasValue) return ShiftMode.Unknown;
            switch (raw.Value)
            {
                case (byte)ShiftMode.Eco: return ShiftMode.Eco;
                case (byte)ShiftMode.Balanced: return ShiftMode.Balanced;
                case (byte)ShiftMode.Extreme: return ShiftMode.Extreme;
                case (byte)ShiftMode.Sport: return ShiftMode.Sport;
                default: return ShiftMode.Unknown;
            }
        }

        /// <summary>Seen the current performance mode (UI thread). On a change, swaps the per-mode settings.</summary>
        private void NoteShiftMode(ShiftMode now)
        {
            // Only real modes: a skipped / failed read can arrive as 0 or Unknown and would swap profiles back and forth.
            if (now != ShiftMode.Eco && now != ShiftMode.Balanced && now != ShiftMode.Sport && now != ShiftMode.Extreme) return;
            // A mode round trip to undo a power limit (MsiAcpi.CyclePerformanceMode) is not a real switch.
            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref MsiAcpi.ModeCycleQuietUntil)) return;
            ShiftMode old = _lastShift;
            _lastShift = now;
            if (old == ShiftMode.Unknown || old == now) return;
            // Switched outside M-Helper (MSI key, another app): the firmware's limits for the new mode apply now, so the
            // old limit watch stops. Not during a Game mode switch: that one stops it itself and starts the profile's.
            if (_smu != null && Volatile.Read(ref _switchPending) == 0) _smu.StopLimitWatch("stopped: performance mode changed");
            ApplyGpuTuningAsync(2000);
            if (!_settings.PerModeEnabled || GameHoldsSettings) return;   // a game profile owns the settings right now

            bool fanWasOn = _settings.GetCustomFanSettings().Enabled;
            RyzenSnapshotSettings was = _settings.GetSnapshot();
            _settings.CaptureModeProfile(old.ToString());
            bool had = _settings.RestoreModeProfile(now.ToString());
            if (!had) _settings.CaptureModeProfile(now.ToString());   // first visit: starts as a copy
            string err;
            _settings.Save(out err);
            ApplyModeProfileAsync(fanWasOn, was);
            // A sub-window showing the old values is now stale: close it so it reopens with this mode's values.
            if (_activeModal is FansPowerForm) { try { _activeModal.Close(); } catch { } }
        }

        // Applies the (just restored) fan curve + CPU limits after the firmware has settled into the new mode.
        // was: the CPU settings of the mode just left. The mode switch itself resets the power limit; CO and the
        // temperature limit stay, so a box on there and off here sends the normal value.
        private void ApplyModeProfileAsync(bool fanWasOn, RyzenSnapshotSettings was)
        {
            UiCategorySettings cats = _settings.GetCategories();
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Thread.Sleep(1500);
                    if (IsDisposed) return;

                    if (_acpi != null && _acpi.CanWrite)
                    {
                        CustomFanSettings fs = _settings.GetCustomFanSettings();
                        if (fs.Enabled && cats.ShowCustomFanCurves && fs.CpuSpeeds != null && fs.GpuSpeeds != null)
                            _acpi.ApplyCustomFanSpeeds(fs.CpuSpeeds, fs.GpuSpeeds);
                        else if (fanWasOn)
                            _acpi.RestoreAutoFanMode(FanMode.Auto);
                    }

                    if (cats.ShowRyzenTuning && RyzenSmuController.IsPawnIoInstalled())
                    {
                        if (_intel != null && _intel.IsCpuSupported)
                        {
                            _settings.ApplyIntelSettings(_intel, true);
                        }
                        else if (_smu != null && _smu.IsCpuSupported)
                        {
                            RyzenSnapshotSettings r = _settings.GetSnapshot();
                            if (_settings.CpuTuneHeld) r.CoEnabled = r.TdpEnabled = r.TempEnabled = false;
                            bool undoCo = was != null && was.CoEnabled && !r.CoEnabled;
                            bool undoTemp = was != null && was.TempEnabled && !r.TempEnabled;
                            if (r.CoEnabled || r.TdpEnabled || r.TempEnabled || undoCo || undoTemp)
                                _settings.ApplyWithCrashGuard(_smu,
                                    r.CoEnabled ? (int?)r.CoAllCore : (undoCo ? (int?)0 : null),
                                    r.TdpEnabled ? (int?)r.TdpWatts : null,
                                    r.TempEnabled ? (int?)r.TempLimitC : (undoTemp ? (int?)_smu.StockTempC : null));
                        }
                    }

                    if (!IsDisposed && IsHandleCreated)
                    {
                        try { BeginInvoke((Action)(() => { RefreshHardwareStateAsync(false); UpdateFanFollow(); })); } catch { }
                    }
                }
                catch { }
            });
        }

        // ---- Battery / plugged in ----

        /// <summary>
        /// Reapply settings if the startup power rule causes a firmware mode change.
        /// </summary>
        private void CheckPowerSourceAtStartup()
        {
            ShiftMode want = GameHoldsSettings ? ShiftMode.Unknown : PowerRuleMode();
            bool switches = want != ShiftMode.Unknown && _acpi != null && _acpi.CanWrite && ReadShiftNow() != want;
            CheckPowerSource(true);
            if (switches) ScheduleAutoApplies(2000);
        }

        // ---- Sleep and wake-up ----

        // SystemEvents.PowerModeChanged stays silent on a laptop with Modern Standby (S0): seen on an i5-1035G1, where nothing
        // was sent again after a real sleep. Windows reports that kind of sleep only to programs that register for it. Both
        // stay on, because either one may be the only one that arrives; the second notice of the same sleep is ignored.
        private const uint DeviceNotifyCallback = 2;
        private const uint PbtSuspend = 0x04, PbtResumeSuspend = 0x07, PbtResumeAutomatic = 0x12;
        private const int SameSleepMs = 10000;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint SleepNoticeCallback(IntPtr context, uint type, IntPtr setting);

        [StructLayout(LayoutKind.Sequential)]
        private struct SleepNoticeParams
        {
            public SleepNoticeCallback Callback;
            public IntPtr Context;
        }

        [DllImport("powrprof.dll")]
        private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref SleepNoticeParams recipient, out IntPtr handle);
        [DllImport("powrprof.dll")]
        private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr handle);

        private SleepNoticeCallback _sleepNotice;   // kept referenced: Windows calls it
        private IntPtr _sleepNoticeHandle;
        private readonly object _sleepGate = new object();
        private bool _sleeping, _wokeBefore;
        private int _sleptAt, _wokeAt;              // Environment.TickCount

        private void RegisterSleepNotice()
        {
            try
            {
                _sleepNotice = OnSleepNotice;
                var p = new SleepNoticeParams { Callback = _sleepNotice };
                if (PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, ref p, out _sleepNoticeHandle) != 0) _sleepNoticeHandle = IntPtr.Zero;
            }
            catch { _sleepNoticeHandle = IntPtr.Zero; }   // SystemEvents still works on S3 laptops
        }

        private void UnregisterSleepNotice()
        {
            if (_sleepNoticeHandle == IntPtr.Zero) return;
            try { PowerUnregisterSuspendResumeNotification(_sleepNoticeHandle); } catch { }
            _sleepNoticeHandle = IntPtr.Zero;
        }

        // On a Windows thread: an exception here would end the program.
        private uint OnSleepNotice(IntPtr context, uint type, IntPtr setting)
        {
            try
            {
                if (type == PbtSuspend) OnGoingToSleep();
                else if (type == PbtResumeSuspend || type == PbtResumeAutomatic) OnWokeUp();
            }
            catch { }
            return 0;
        }

        private void OnGoingToSleep()
        {
            lock (_sleepGate)
            {
                int now = Environment.TickCount;
                if (_sleeping && unchecked(now - _sleptAt) < SameSleepMs) return;
                _sleeping = true;
                _sleptAt = now;
                // The firmware puts its own limits back across sleep; auto-apply on resume starts a new watch if wanted.
                if (_smu != null) _smu.StopLimitWatch("stopped: sleep");
                NoteModeBeforeSleep();
            }
        }

        private void OnWokeUp()
        {
            lock (_sleepGate)
            {
                int now = Environment.TickCount;
                bool same = RepeatWake(_sleeping, _wokeBefore, now, _wokeAt);
                _sleeping = false;
                if (same) return;
                _wokeBefore = true;
                _wokeAt = now;
                RestoreAfterSleep();   // the mode, then the CPU limits and the fan curve
            }
            try { BeginInvoke((Action)OnResumeGame); } catch { }
            ScheduleReapplyFnWinSwap(2500);
            ScheduleReapplyKeyboardRgb(2500);
            ApplyGpuTuningAsync(2500);   // skipped while the GPU sleeps or GPU Curve Lab owns the clocks
        }

        // ---- Performance mode across sleep / hibernate ----

        private const int ResumeEcMs = 1500;                     // the EC needs a moment after waking up
        private ShiftMode _shiftAtSleep = ShiftMode.Unknown;     // written and read under _sleepGate
        private PowerLineStatus _acAtSleep = PowerLineStatus.Unknown;

        private void NoteModeBeforeSleep()
        {
            // During a game the game profile is re-applied instead (OnResumeGame).
            bool can = !GameHoldsSettings && _acpi != null && _acpi.CanWrite && _settings.GetCategories().ShowPerformanceModes;
            _shiftAtSleep = can ? ReadShiftNow() : ShiftMode.Unknown;
            _acAtSleep = SystemInformation.PowerStatus.PowerLineStatus;
        }

        /// <summary>
        /// Some firmware wakes up in its own mode. Puts the one from before the sleep back (the battery / plugged-in rule's if
        /// the charger was connected or removed meanwhile), then the auto-applied CPU limits and fan curve: a mode switch would reset those.
        /// </summary>
        private void RestoreAfterSleep()
        {
            ShiftMode want = _shiftAtSleep;
            _shiftAtSleep = ShiftMode.Unknown;
            PowerLineStatus acBefore = _acAtSleep;
            // Keeps the per-mode watcher from taking the firmware's mode for a switch by the user.
            if (want != ShiftMode.Unknown) Interlocked.Exchange(ref MsiAcpi.ModeCycleQuietUntil, DateTime.UtcNow.AddMilliseconds(ResumeEcMs + 3000).Ticks);
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool switched = false;
                try
                {
                    Thread.Sleep(ResumeEcMs);
                    if (IsDisposed) return;
                    // A charger change while asleep may not raise StatusChange.
                    if (IsHandleCreated) BeginInvoke((Action)(() => { if (!IsDisposed) WindowsSaver.Sync(_settings); }));
                    // Same power source: a mode picked by hand stays, as it does without a sleep.
                    ShiftMode rule = ResumeRule(_settings, acBefore, SystemInformation.PowerStatus.PowerLineStatus);
                    if (rule != ShiftMode.Unknown) want = rule;
                    else if (SystemTuning.IsMsiHotkeyServiceRunning()) want = ShiftMode.Unknown;   // MSI Center sets its own mode
                    if (want != ShiftMode.Unknown && !GameHoldsSettings && _acpi != null && _acpi.CanWrite)
                    {
                        ShiftMode now = ReadShiftNow();
                        if (now != ShiftMode.Unknown && now != want)
                        {
                            switched = _acpi.SetShiftMode(want);
                            if (!switched) { Thread.Sleep(200); switched = _acpi.SetShiftMode(want); }
                            if (IsHandleCreated) BeginInvoke((Action)(() => { RefreshHardwareStateAsync(false); if (switched) ApplyGpuTuningAsync(2000); }));
                        }
                    }
                }
                catch { }
                if (!IsDisposed) ScheduleAutoApplies(switched ? 2000 : 1000);
            });
        }

        private void CheckPowerSource(bool force)
        {
            WindowsSaver.Sync(_settings);
            PowerLineStatus pls = SystemInformation.PowerStatus.PowerLineStatus;
            if (pls == PowerLineStatus.Unknown) return;
            int ac = pls == PowerLineStatus.Online ? 1 : 0;
            if (!force && ac == _lastAc) return;
            _lastAc = ac;
            ApplyPowerSource(ac == 1, !force);
        }

        /// <summary>Game profile released: apply the battery / plugged-in mode only if one was skipped meanwhile
        /// (else a mode the user picked by hand before the game would be overridden).</summary>
        private void CatchUpPowerSource()
        {
            if (!_powerModeDeferred) return;
            _powerModeDeferred = false;
            CheckPowerSource(true);
        }

        // Display name of a performance mode on the battery / plugged-in OSD (English = the enum name).
        private static string PowerSourceModeName(ShiftMode m)
        {
            switch (m)
            {
                case ShiftMode.Eco: return L.T("Eco");
                case ShiftMode.Balanced: return L.T("Balanced");
                case ShiftMode.Extreme: return L.T("Extreme");
                default: return m.ToString();
            }
        }

        private void ApplyPowerSource(bool pluggedIn, bool announce)
        {
            if (!_settings.GetExtraBool(KeyAutoEnabled, false)) return;
            string modeName = _settings.GetExtra(pluggedIn ? KeyAutoAcMode : KeyAutoBatMode, "None");
            int hz = _settings.GetExtraInt(pluggedIn ? KeyAutoAcHz : KeyAutoBatHz, 0);

            ShiftMode mode = ShiftMode.Unknown;
            if (modeName == "Eco") mode = ShiftMode.Eco;
            else if (modeName == "Balanced") mode = ShiftMode.Balanced;
            else if (modeName == "Extreme") mode = ShiftMode.Extreme;
            if (GameHoldsSettings && mode != ShiftMode.Unknown)
            {
                mode = ShiftMode.Unknown;   // the game profile's mode wins until the game closes
                _powerModeDeferred = true;  // caught up when the game ends (CatchUpPowerSource)
            }
            if (mode != ShiftMode.Unknown && _acpi != null && _acpi.CanWrite) ApplyShiftMode(mode);

            bool osd = announce && _settings.GetHotkeySettings().ShowOsd;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string hzText = null;
                try
                {
                    string r;
                    if (hz != 0 && DisplayRefresh.SetInternal(hz, out r)) hzText = r;
                }
                catch { }
                if (!osd || IsDisposed || !IsHandleCreated) return;
                string modeText = mode != ShiftMode.Unknown ? PowerSourceModeName(mode) : null;
                string text;
                if (modeText != null && hzText != null)
                    text = pluggedIn ? L.F("Plugged in: {0}, {1}", modeText, hzText) : L.F("On battery: {0}, {1}", modeText, hzText);
                else if (modeText != null || hzText != null)
                    text = pluggedIn ? L.F("Plugged in: {0}", modeText ?? hzText) : L.F("On battery: {0}", modeText ?? hzText);
                else
                    text = pluggedIn ? L.T("Plugged in") : L.T("On battery");
                try { BeginInvoke((Action)(() => ShowOsd(true, text, pluggedIn ? AccentBlue : AccentGreen))); } catch { }
            });
        }
    }
}
