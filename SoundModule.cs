// SoundModule.cs - BatteryDock sound module: taskbar media player (GSMTC), volume + per-app mixer
// (Core Audio), output-device priority (IPolicyConfig), taskbar widget, popup panel, shared UI helpers.
// Original code written for BatteryDock. C# 5 / .NET Framework 4.x, no third-party dependencies.
//
// Entry point: BDSound.SoundModule  (Init / GetPanelControl / GetPages / ShowPanel / Dispose).
// Extra csc references needed by the WinRT media API (all ship with Windows / .NET Framework):
//   %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.dll
//   %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.InteropServices.WindowsRuntime.dll
//   %WINDIR%\System32\WinMetadata\Windows.Foundation.winmd, Windows.Media.winmd, Windows.Storage.winmd,
//   Windows.Devices.winmd (device list for the Bluetooth audio receiver)
// System.Runtime.WindowsRuntime.dll is deliberately NOT used (it needs the old union Windows.winmd);
// WinRT async calls are completed through IAsyncOperation.Completed instead (see WinRt below).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using GsmtcManager = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using GsmtcSession = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using GsmtcStatus = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;
using GsmtcProps = global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties;
using ApcConnection = global::Windows.Media.Audio.AudioPlaybackConnection;
using ApcState = global::Windows.Media.Audio.AudioPlaybackConnectionState;
using ApcOpenResult = global::Windows.Media.Audio.AudioPlaybackConnectionOpenResult;
using ApcOpenStatus = global::Windows.Media.Audio.AudioPlaybackConnectionOpenResultStatus;
using DevInfo = global::Windows.Devices.Enumeration.DeviceInformation;
using DevInfoCollection = global::Windows.Devices.Enumeration.DeviceInformationCollection;

namespace BDSound
{
    // =====================================================================================
    //  Public entry point
    // =====================================================================================
    public static class SoundModule
    {
        static Form host;
        static SoundIni ini;
        static bool initialized;
        static TaskbarWidget widget;
        static SoundPopup popup;
        static SoundPanel panel;
        static SoundPage[] pages;
        static WheelHook wheel;
        static VolumeOsd osd;
        static System.Windows.Forms.Timer saveTimer;
        static System.Windows.Forms.Timer priorityTimer;
        static int wheelAccum;
        static string status = "";
        static readonly List<string> log = new List<string>();

        public static SoundSettings Settings { get; private set; }
        public static AudioManager Audio { get; private set; }
        public static MediaHub Media { get; private set; }
        internal static ShellWatcher Shell { get; private set; }

        /// <summary>Test switch: when true nothing is ever written to the system (volume, default device,
        /// media commands, APO config outside an override folder, mic levels, Run key).</summary>
        public static bool SafeMode;
        /// <summary>Optional: host-provided exit action (adds "Exit" to the widget menu).</summary>
        public static Action ExitRequested;
        /// <summary>Optional: host shows the sound pages itself (shared panel). Receives the page name.</summary>
        public static Action<string> PanelRequestHandler;
        /// <summary>Optional shared "start with Windows" implementation supplied by the host.</summary>
        public static Func<bool> StartupGetter;
        public static Action<bool> StartupSetter;
        public static string RunValueName = "BatteryDock";
        /// <summary>Optional: the host decides when a fullscreen game hides the strip (row mode). When null the
        /// module's own ABN_FULLSCREENAPP state is used.</summary>
        public static Func<bool> FullscreenProvider;
        /// <summary>Optional: the host's language setting (0 automatic, 1 English, 2 Arabic), shown in General.</summary>
        public static Func<int> LanguageModeGetter;
        public static Action<int> LanguageModeSetter;

        public static event EventHandler SettingsChanged;
        public static event EventHandler StatusChanged;

        // ---- Taskbar strip placement API (shared taskbar row with the BatteryDock battery capsule) ----
        // Pick ONE of: (1) default - the strip anchors left of Start and the host docks its capsule to
        // WidgetBounds.Left on WidgetBoundsChanged; (2) WidgetLeftNeighbor - the strip sits right of the
        // host capsule; (3) WidgetPlacer - the host decides the rectangle itself.

        /// <summary>Screen rect of the taskbar media strip (physical px), Rectangle.Empty while hidden.</summary>
        public static Rectangle WidgetBounds { get { return widget == null ? Rectangle.Empty : widget.CurrentBounds; } }
        /// <summary>Raised on the UI thread whenever the strip moves, resizes, shows or hides.</summary>
        public static event EventHandler WidgetBoundsChanged;
        /// <summary>Host placement: gets the preferred strip size (with title when enabled), returns the granted
        /// screen rect. If the granted width is smaller, the compact strip (icon + buttons) is used.</summary>
        public static Func<Size, Rectangle> WidgetPlacer;
        /// <summary>Screen rect of the host's battery capsule; when set, the strip sits right of it.</summary>
        public static Rectangle WidgetLeftNeighbor;
        /// <summary>Gap between capsule / strip / Start in logical px at a 48 px taskbar (scaled with the taskbar).</summary>
        public static int WidgetGap = 6;
        /// <summary>Logical px the host keeps left of the strip (capsule + gap) - used to decide if the title fits.</summary>
        public static int WidgetReservedLeft;

        /// <summary>Preferred strip size in physical px (compact or with inline title).</summary>
        public static Size GetWidgetPreferredSize(bool withTitle)
        {
            if (widget == null) return Size.Empty;
            using (Bitmap b = widget.RenderBitmap(withTitle)) return b.Size;
        }

        // Called by the standalone --taskbar-preview process, without creating an audio session.
        internal static Bitmap PreviewDockPlayer(MediaItem item, int height, bool dark)
        {
            SoundSettings previous = Settings;
            int limit = DockLimit;
            bool priorDark = DockDark;
            try
            {
                Settings = new SoundSettings { HideWhenIdle = 0, IconKind = "Art", TitleWidth = 112, IconSize = 28 };
                DockDark = dark;
                DockLimit = int.MaxValue;
                TaskbarWidget.PreviewItem = item;
                using (var player = new TaskbarWidget())
                {
                    player.MeasureForRow(height);
                    return player.RenderBitmap(true);
                }
            }
            finally
            {
                TaskbarWidget.PreviewItem = null;
                Settings = previous;
                DockLimit = limit;
                DockDark = priorDark;
            }
        }

        /// <summary>Re-run placement (call after the host moved its capsule or changed WidgetLeftNeighbor).</summary>
        public static void RelayoutWidget() { if (widget != null) widget.Relocate(false); }

        // ---- Row mode: the host lays out one taskbar row [battery pill][gap][media strip] (BatteryDock) ----
        /// <summary>Row mode: the host's battery pill bounds (used to decide if the inline title still fits).</summary>
        public static Rectangle RowPillBounds;

        // A custom taskbar grants a centered slot. No reference to the host assembly is needed.
        internal static int DockLimit = -1;
        internal static bool DockDark;
        internal static void SetDockLayout(int limit, bool dark)
        {
            bool dock = limit >= 0;
            if (dock != (DockLimit >= 0) && ini != null && Settings != null)
            {
                // Only switch untouched defaults. Explicit choices in Sound > General take priority.
                const string section = SoundSettings.Section;
                if (ini.Get(section, "HideWhenIdle", null) == null && Settings.HideWhenIdle == (dock ? 1 : 0))
                    Settings.HideWhenIdle = dock ? 0 : 1;
                if (ini.Get(section, "IconKind", null) == null && Settings.IconKind == (dock ? "App" : "Art"))
                    Settings.IconKind = dock ? "Art" : "App";
                if (ini.Get(section, "TitleWidth", null) == null && Settings.TitleWidth == (dock ? 150 : 112))
                    Settings.TitleWidth = dock ? 112 : 150;
                if (ini.Get(section, "IconSize", null) == null && Settings.IconSize == (dock ? 24 : 28))
                    Settings.IconSize = dock ? 28 : 24;
            }
            DockLimit = limit;
            DockDark = dark;
        }
        /// <summary>Row mode: called when the strip's wanted width changed (host should re-measure).</summary>
        public static Action RowLayoutRequested;
        /// <summary>Row mode: wanted width in physical px for a row of this height (0 = hide, no slot).</summary>
        public static int MeasureRowWidth(int rowHeight) { return widget == null ? 0 : widget.MeasureForRow(rowHeight); }
        /// <summary>Row mode: host show/hide (e.g. hidden while a fullscreen game runs).</summary>
        public static void SetWidgetHostVisible(bool visible)
        {
            if (widget != null) widget.SetHostVisible(visible);
            if (initialized) UpdateWheelHook(); // the host's fullscreen state may have changed
        }
        /// <summary>Row mode: re-assert HWND_TOPMOST without activation.</summary>
        public static void BringWidgetToFront() { if (widget != null) widget.AssertTopmost(); }
        internal static void RequestRowLayout() { if (RowLayoutRequested != null) RowLayoutRequested(); }

        public static string IniPath { get { return ini == null ? null : ini.FilePath; } }
        internal static SoundIni Ini { get { return ini; } }
        internal static Control Sync { get { return host; } }
        public static string LastStatus { get { return status; } }
        public static bool FullscreenActive
        {
            get
            {
                Func<bool> p = FullscreenProvider;
                if (p != null) { try { return p(); } catch (Exception) { return false; } }
                return Shell != null && Shell.Fullscreen;
            }
        }
        public static bool IsInitialized { get { return initialized; } }

        public static void Init(Form hostForm, string iniPath) { Init(hostForm, iniPath, true); }

        /// <summary>Call once on the UI thread after the host form exists (it may stay hidden).</summary>
        public static void Init(Form hostForm, string iniPath, bool createWidget)
        {
            if (initialized) return;
            if (hostForm == null) throw new ArgumentNullException("hostForm");
            host = hostForm;
            GC.KeepAlive(host.Handle); // BeginInvoke target must have a handle
            try { using (Process p = Process.GetCurrentProcess()) p.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception ex) { Log("priority: " + ex.Message); }

            ini = new SoundIni(string.IsNullOrEmpty(iniPath) ? DefaultIniPath() : iniPath);
            Settings = new SoundSettings();
            Settings.Load(ini);

            Audio = new AudioManager(host);
            Audio.DevicesChanged += OnDevicesChanged;
            Media = new MediaHub(host);
            Media.PinnedAppId = Settings.PinnedApp;
            Media.Start();

            Shell = new ShellWatcher();
            Shell.FullscreenChanged += OnFullscreenChanged;
            Shell.ThemeChanged += delegate { ApplyTheme(); };

            MicBoost.Load(ini);
            MicBoost.RecoverOnStart(Audio); // restores a driver level left boosted by a crash, re-applies "boost on"
            EqModule.Init(host, ini, Shell);

            osd = new VolumeOsd();
            if (createWidget)
            {
                widget = new TaskbarWidget();
                widget.BoundsChanged += delegate { if (WidgetBoundsChanged != null) WidgetBoundsChanged(null, EventArgs.Empty); };
                Media.Changed += delegate { if (widget != null) widget.UpdateState(); };
                Shell.TaskbarChanged += delegate { if (widget != null) widget.Relocate(true); };
                Shell.WindowCreated += delegate { if (widget != null) widget.TaskbarMayHaveChanged(); };
                Shell.WindowDestroyed += delegate { if (widget != null) widget.TaskbarMayHaveChanged(); };
                widget.Relocate(true);
                widget.UpdateState();
            }
            UpdateWheelHook();
            initialized = true;
            Log("SoundModule initialized (ini: " + ini.FilePath + ")");
            BtReceiver.AutoStart(); // only when "reconnect automatically" is on (off by default)
        }

        public static string DefaultIniPath()
        {
            string dir = Path.GetDirectoryName(Application.ExecutablePath);
            return Path.Combine(dir, "BatteryDock.ini");
        }

        /// <summary>Handles helper command lines (elevated APO setup). Returns true if the process should exit.</summary>
        public static bool HandleCommandLine(string[] args, out int exitCode)
        {
            exitCode = 0;
            if (args != null && args.Length >= 1 && string.Equals(args[0], ApoConfig.SetupSwitch, StringComparison.OrdinalIgnoreCase))
            {
                exitCode = ApoConfig.RunElevatedSetup(args);
                return true;
            }
            return false;
        }

        /// <summary>The complete tabbed sound panel (Playing, Volume, Priority, Equalizer, Mic, General).</summary>
        public static Control GetPanelControl()
        {
            EnsurePanel();
            return panel;
        }

        /// <summary>The individual pages, for hosts that put them into their own tab strip.
        /// Use either this or GetPanelControl, not both.</summary>
        public static KeyValuePair<string, Control>[] GetPages()
        {
            EnsurePages();
            var list = new KeyValuePair<string, Control>[pages.Length];
            for (int i = 0; i < pages.Length; i++) list[i] = new KeyValuePair<string, Control>(pages[i].Text, pages[i]);
            return list;
        }

        static void EnsurePages()
        {
            if (pages != null) return;
            pages = new SoundPage[] { new PlayingPage(), new VolumePage(), new PriorityPage(), new EqPage(), new MicPage(), new ReceiverPage(), new GeneralPage() };
            SoundTheme t = SoundTheme.ForPanel(Settings);
            foreach (SoundPage p in pages) p.ApplyTheme(t);
        }

        static void EnsurePanel()
        {
            if (panel != null) return;
            EnsurePages();
            panel = new SoundPanel(pages);
            panel.ApplyTheme(SoundTheme.ForPanel(Settings));
        }

        public static void TogglePanel()
        {
            if (popup != null && popup.Visible) { popup.Hide(); return; }
            ShowPanel(null);
        }

        public static void ShowPanel(string page)
        {
            if (!initialized) return;
            if (PanelRequestHandler != null) { PanelRequestHandler(page); return; }
            EnsurePanel();
            if (popup == null) popup = new SoundPopup();
            popup.Attach(panel);
            if (page != null) panel.SelectPage(page);
            Rectangle anchor = widget != null && widget.Visible ? widget.Bounds : Rectangle.Empty;
            if (host != null && host.IsHandleCreated) Native.SetForegroundWindow(host.Handle);
            popup.ShowNear(anchor);
        }

        public static void HidePanel() { if (popup != null) popup.Hide(); }

        public static bool IsSystemMicMuted()
        {
            return Audio != null && Audio.IsCaptureMuted();
        }

        public sealed class MicAppInfo
        {
            public uint Pid;
            public string Name;
            public string ExePath;
            public bool Muted;
            public bool Active;
        }

        public static List<MicAppInfo> GetMicApps()
        {
            var result = new List<MicAppInfo>();
            if (Audio == null) return result;
            List<AppSession> sessions = Audio.GetCaptureSessions();
            var byPid = new Dictionary<uint, MicAppInfo>();
            try
            {
                foreach (AppSession s in sessions)
                {
                    if (s == null || s.IsSystem || s.Pid == 0 || s.Volume == null) continue;
                    bool muted = s.GetMute();
                    bool active = s.State == 1;
                    MicAppInfo info;
                    if (!byPid.TryGetValue(s.Pid, out info))
                    {
                        info = new MicAppInfo();
                        info.Pid = s.Pid;
                        info.Name = string.IsNullOrEmpty(s.DisplayName) ? s.ProcessName : s.DisplayName;
                        info.ExePath = s.ExePath;
                        info.Muted = muted;
                        info.Active = active;
                        byPid[s.Pid] = info;
                        result.Add(info);
                    }
                    else
                    {
                        info.Muted = info.Muted && muted;
                        info.Active = info.Active || active;
                        if (string.IsNullOrEmpty(info.ExePath) && !string.IsNullOrEmpty(s.ExePath)) info.ExePath = s.ExePath;
                    }
                }
            }
            finally
            {
                foreach (AppSession s in sessions) if (s != null) s.Dispose();
            }
            result.Sort(delegate(MicAppInfo a, MicAppInfo b)
            {
                if (a.Active != b.Active) return a.Active ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return result;
        }

        public static void SetMicAppMute(uint pid, bool mute)
        {
            if (Audio == null || pid == 0) return;
            List<AppSession> sessions = Audio.GetCaptureSessions();
            try
            {
                foreach (AppSession s in sessions)
                    if (s != null && s.Pid == pid && s.Volume != null)
                        s.SetMute(mute);
            }
            finally
            {
                foreach (AppSession s in sessions) if (s != null) s.Dispose();
            }
        }

        public static bool ToggleSystemMicMute()
        {
            if (Audio == null) return false;
            bool next = !Audio.IsCaptureMuted();
            Audio.SetAllCaptureMute(next);
            return next;
        }

        /// <summary>UI language: "ar" = Arabic (right-to-left), anything else English. Pages are rebuilt.</summary>
        public static void SetLanguage(string code)
        {
            bool ar = string.Equals(code, "ar", StringComparison.OrdinalIgnoreCase);
            if (ar == L.Arabic) return;
            L.Arabic = ar;
            if (initialized) Post(ResetUi); // after the current event: the request may come from a control on a page
        }

        /// <summary>Drops the cached panel and pages so they are rebuilt in the current language (reopens the
        /// panel on the same page if it was open).</summary>
        internal static void ResetUi()
        {
            string page = null;
            bool open = popup != null && popup.Visible;
            if (open && panel != null) page = panel.CurrentPageName;
            if (popup != null) { popup.Hide(); popup.Controls.Clear(); popup.Dispose(); popup = null; }
            if (panel != null) { panel.Dispose(); panel = null; }
            if (pages != null) { foreach (SoundPage p in pages) if (!p.IsDisposed) p.Dispose(); pages = null; }
            if (widget != null) widget.UpdateState();
            if (open) ShowPanel(page);
        }

        /// <summary>Small on-screen confirmation (EQ hotkey). Shown without activation, hides after ~1.6 s.</summary>
        internal static void ShowToast(Glyph glyph, string text)
        {
            if (osd != null && !osd.IsDisposed) osd.ShowText(glyph, text);
        }

        /// <summary>Text for BatteryDock's "Copy diagnostics".</summary>
        public static string Diagnostics()
        {
            var sb = new StringBuilder();
            sb.AppendLine("== Sound module ==");
            if (!initialized) { sb.AppendLine("not initialized"); return sb.ToString(); }
            sb.AppendLine("safe mode " + SafeMode + ", language " + (L.Arabic ? "ar" : "en") + ", wheel hook " + WheelHookActive + ", fullscreen (as seen by the strip) " + FullscreenActive);
            ApoStatus st = ApoConfig.Inspect();
            sb.AppendLine("Equalizer APO: installed " + st.Installed + ", config " + (st.ConfigDir ?? "-") + " exists " + st.DirExists + ", include line " + st.IncludePresent + (st.Error != null ? ", error: " + st.Error : ""));
            AudioDevice def = Audio == null ? null : Audio.GetDefault(false);
            if (def != null) sb.AppendLine("default output " + def.Name + ", APO registered " + ApoConfig.IsRegisteredOn(def));
            sb.AppendLine("EQ enabled " + EqModule.Enabled + ", profile " + EqModule.Active + ", auto Games " + EqModule.AutoGames + ", scope " + EqModule.Scope + ", last write: " + EqModule.LastResult + " " + EqModule.LastStatus);
            sb.AppendLine("EQ hotkey: " + EqModule.HotkeyStatusText(false));
            sb.AppendLine(BtReceiver.Describe());
            sb.AppendLine("mic: APO preamp " + MicBoost.ApoEnabled + " " + MicBoost.ApoPreampDb.ToString("0.#", CultureInfo.InvariantCulture) + " dB, driver boost " + (MicBoost.DriverBoostOn ? "on " + MicBoost.DriverBoostDb.ToString("0.#", CultureInfo.InvariantCulture) + " dB" : "off") +
                          ", pending original levels " + MicBoost.PendingOriginals);
            foreach (MicBoost.Original o in MicBoost.Originals)
                sb.AppendLine("  original " + o.Db.ToString("0.##", CultureInfo.InvariantCulture) + " dB for " + o.Device + " / " + o.Part);
            string[] lines = GetLog();
            sb.AppendLine("recent log:");
            for (int i = Math.Max(0, lines.Length - 20); i < lines.Length; i++) sb.AppendLine("  " + lines[i]);
            return sb.ToString();
        }

        /// <summary>Re-applies all settings (theme, widget, hooks) and schedules an INI save.</summary>
        public static void ApplySettings()
        {
            if (!initialized) return;
            Media.PinnedAppId = Settings.PinnedApp;
            ApplyTheme();
            if (widget != null) { widget.Relocate(true); widget.UpdateState(); }
            UpdateWheelHook();
            ScheduleSave();
            if (SettingsChanged != null) SettingsChanged(null, EventArgs.Empty);
        }

        static void ApplyTheme()
        {
            SoundTheme t = SoundTheme.ForPanel(Settings);
            if (panel != null) panel.ApplyTheme(t);
            else if (pages != null) foreach (SoundPage p in pages) p.ApplyTheme(t);
            if (popup != null) popup.BackColor = t.Border;
            if (widget != null) widget.UpdateState();
        }

        public static void ScheduleSave()
        {
            if (host == null) return;
            if (saveTimer == null)
            {
                saveTimer = new System.Windows.Forms.Timer();
                saveTimer.Interval = 900;
                saveTimer.Tick += delegate { saveTimer.Stop(); SaveNow(); };
            }
            saveTimer.Stop();
            saveTimer.Start();
        }

        public static void SaveNow()
        {
            if (ini == null || Settings == null) return;
            try
            {
                Settings.Save(ini);
                EqModule.Save(ini);
                MicBoost.Save(ini);
                ini.Save();
            }
            catch (Exception ex) { SetStatus("Could not save settings: " + ex.Message); }
        }

        internal static void SetStatus(string s)
        {
            status = s ?? "";
            Log(status);
            if (StatusChanged != null) StatusChanged(null, EventArgs.Empty);
        }

        internal static void Log(string s)
        {
            lock (log)
            {
                log.Add(DateTime.Now.ToString("HH:mm:ss ", CultureInfo.InvariantCulture) + s);
                if (log.Count > 60) log.RemoveAt(0);
            }
            Debug.WriteLine("[BDSound] " + s);
        }

        public static string[] GetLog() { lock (log) return log.ToArray(); }

        internal static void Post(Action a)
        {
            Control c = host;
            if (c == null || a == null) return;
            try { if (c.IsHandleCreated && !c.IsDisposed) c.BeginInvoke(a); }
            catch (InvalidOperationException) { } // includes ObjectDisposedException
        }

        // ---------------------------------------------------------------- wheel / OSD
        internal static void UpdateWheelHook()
        {
            bool want = Settings != null && Settings.WheelVolume && !SafeMode && !(FullscreenActive && !Settings.WheelInFullscreen);
            if (want && wheel == null)
            {
                wheel = new WheelHook();
                wheel.Start(widget != null ? widget.Handle : IntPtr.Zero);
            }
            else if (!want && wheel != null)
            {
                wheel.Dispose();
                wheel = null;
            }
        }

        internal static bool WheelHookActive { get { return wheel != null; } }

        internal static void OnWheel(int delta)
        {
            if (Audio == null || Settings == null) return;
            wheelAccum += delta;
            int steps = wheelAccum / 120;
            if (steps == 0) return;
            wheelAccum -= steps * 120;
            float v = Audio.GetMasterVolume();
            if (v < 0) return;
            bool muted = Audio.GetMasterMute();
            float nv = (float)Math.Round(v * 100f + steps * Settings.WheelStep) / 100f;
            nv = Math.Max(0f, Math.Min(1f, nv));
            if (!SafeMode)
            {
                Audio.SetMasterVolume(nv);
                if (muted && steps > 0) { Audio.SetMasterMute(false); muted = false; }
            }
            else nv = v;
            if (Settings.ShowOsd && osd != null) osd.ShowLevel(nv, muted);
        }

        static void OnFullscreenChanged(object sender, EventArgs e)
        {
            if (widget != null) widget.UpdateState();
            UpdateWheelHook();
        }

        // ---------------------------------------------------------------- priority / auto switch
        static void OnDevicesChanged(object sender, EventArgs e)
        {
            MicBoost.RetryPending(Audio); // a mic whose original level could not be restored may be back
            MergePriority();
            if (!Settings.AutoSwitch) return;
            if (priorityTimer == null)
            {
                priorityTimer = new System.Windows.Forms.Timer();
                priorityTimer.Interval = 1200; // let the new device finish arriving
                priorityTimer.Tick += delegate { priorityTimer.Stop(); EnforcePriority(); };
            }
            priorityTimer.Stop();
            priorityTimer.Start();
        }

        /// <summary>Adds newly seen output devices to the end of the priority list and refreshes names.</summary>
        internal static void MergePriority()
        {
            if (Audio == null) return;
            List<AudioDevice> devs = Audio.GetDevices(false, AudioManager.StateActive | AudioManager.StateUnplugged);
            bool changed = false;
            foreach (AudioDevice d in devs)
            {
                PriorityEntry e = Settings.FindPriority(d.Id);
                if (e == null) { Settings.Priority.Add(new PriorityEntry(d.Id, d.Name)); changed = true; }
                else if (e.Name != d.Name) { e.Name = d.Name; changed = true; }
            }
            if (changed) ScheduleSave();
        }

        /// <summary>Switches the default output to the highest-priority active device (if auto-switch is on).</summary>
        internal static void EnforcePriority()
        {
            if (!Settings.AutoSwitch || Audio == null) return;
            AudioDevice def = Audio.GetDefault(false);
            foreach (PriorityEntry e in Settings.Priority)
            {
                AudioDevice d = Audio.GetDevice(e.Id);
                if (d == null || !d.IsActive) continue;
                if (def != null && def.Id == d.Id) return;
                string err;
                if (Audio.SetDefaultDevice(d.Id, out err)) SetStatus("Auto-switched output to " + d.Name);
                else SetStatus("Auto-switch failed: " + err);
                return;
            }
        }

        // ---------------------------------------------------------------- shell helpers
        public static void OpenVolumeMixer()
        {
            if (!ShellOpen("ms-settings:apps-volume", null)) ShellOpen("sndvol.exe", null);
        }

        public static void OpenSoundPanel(bool recordingTab)
        {
            ShellOpen("control.exe", recordingTab ? "mmsys.cpl,,1" : "mmsys.cpl,,0");
        }

        public static void OpenSoundSettings() { ShellOpen("ms-settings:sound", null); }

        internal static bool ShellOpen(string file, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(file);
                if (args != null) psi.Arguments = args;
                psi.UseShellExecute = true;
                using (Process p = Process.Start(psi)) { }
                return true;
            }
            catch (Exception ex) { Log("open " + file + ": " + ex.Message); return false; }
        }

        public static bool GetStartWithWindows()
        {
            if (StartupGetter != null) return StartupGetter();
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                    return k != null && k.GetValue(RunValueName) != null;
            }
            catch { return false; }
        }

        public static void SetStartWithWindows(bool on)
        {
            if (SafeMode) { Log("safe mode: start-with-Windows not changed"); return; }
            if (StartupSetter != null) { StartupSetter(on); return; }
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                {
                    if (on) k.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\"");
                    else if (k.GetValue(RunValueName) != null) k.DeleteValue(RunValueName, false);
                }
            }
            catch (Exception ex) { SetStatus("Start with Windows: " + ex.Message); }
        }

        public static void Dispose()
        {
            if (!initialized) return;
            initialized = false;
            if (saveTimer != null && saveTimer.Enabled) { saveTimer.Stop(); SaveNow(); }
            if (saveTimer != null) { saveTimer.Dispose(); saveTimer = null; }
            if (priorityTimer != null) { priorityTimer.Dispose(); priorityTimer = null; }
            if (wheel != null) { wheel.Dispose(); wheel = null; }
            if (popup != null) { popup.Dispose(); popup = null; }
            if (panel != null) { panel.Dispose(); panel = null; }
            if (pages != null) { foreach (SoundPage p in pages) if (!p.IsDisposed) p.Dispose(); pages = null; }
            if (widget != null) { widget.Dispose(); widget = null; }
            if (osd != null) { osd.Dispose(); osd = null; }
            MicBoost.Shutdown(Audio); // puts a boosted driver level back to the remembered original
            BtReceiver.Close();       // releases our own Bluetooth audio connection (never another app's)
            EqModule.Dispose();
            if (Shell != null) { Shell.Dispose(); Shell = null; }
            if (Media != null) { Media.Dispose(); Media = null; }
            if (Audio != null) { Audio.Dispose(); Audio = null; }
            host = null;
        }
    }

    // =====================================================================================
    //  UI language for the sound pages. English strings are the keys; L.Arabic (set by the host through
    //  SoundModule.SetLanguage) switches to the Arabic table at the end of this file and to a
    //  right-to-left layout. This file contains Arabic and is saved as UTF-8 with BOM.
    // =====================================================================================
    internal static partial class L
    {
        public static bool Arabic;
        public static bool Rtl { get { return Arabic; } }
        /// <summary>Keys requested in Arabic that have no translation (checked by the tests).</summary>
        public static readonly HashSet<string> Missing = new HashSet<string>();
        static Dictionary<string, string> ar;

        public static string T(string en)
        {
            if (en == null || !Arabic) return en;
            if (ar == null) Build();
            string v;
            if (ar.TryGetValue(en, out v)) return v;
            lock (Missing) Missing.Add(en);
            return en;
        }

        public static string F(string en, params object[] args) { return string.Format(CultureInfo.InvariantCulture, T(en), args); }

        public static string[] T(string[] en)
        {
            var r = new string[en.Length];
            for (int i = 0; i < en.Length; i++) r[i] = T(en[i]);
            return r;
        }

        /// <summary>Left/Right swapped and RTL reading order when the UI is Arabic.</summary>
        public static TextFormatFlags Flags(TextFormatFlags f)
        {
            if (!Rtl) return f;
            if ((f & TextFormatFlags.HorizontalCenter) == 0) f = (f & TextFormatFlags.Right) != 0 ? f & ~TextFormatFlags.Right : f | TextFormatFlags.Right;
            return f | TextFormatFlags.RightToLeft;
        }

        internal static bool Has(string en) { if (ar == null) Build(); return ar.ContainsKey(en); }
        internal static int Count { get { if (ar == null) Build(); return ar.Count; } }

        static void Build()
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i + 1 < Pairs.Length; i += 2) d[Pairs[i]] = Pairs[i + 1];
            ar = d;
        }
    }

    // =====================================================================================
    //  INI file shared with BatteryDock: same style and mechanism (Win32 profile API, one key at a
    //  time, UTF-16 file), so both modules can write the same BatteryDock.ini without clobbering
    //  each other. Only this module's own sections are ever touched.
    // =====================================================================================
    public sealed class SoundIni
    {
        const string Missing = "\u0001missing\u0001";
        readonly string path;
        readonly Dictionary<string, Dictionary<string, string>> pending = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> cleared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern int GetPrivateProfileString(string section, string key, string def, StringBuilder buf, int size, string file);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool WritePrivateProfileString(string section, string key, string value, string file);

        public SoundIni(string path)
        {
            this.path = path;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                // UTF-16 with BOM makes the profile API store Unicode (same as BatteryDock's own file)
                if (!File.Exists(path)) File.WriteAllText(path, "; BatteryDock settings (delete this file to reset)\r\n", Encoding.Unicode);
            }
            catch (Exception ex) { SoundModule.Log("ini: " + ex.Message); }
        }

        public string FilePath { get { return path; } }

        public string Get(string section, string key, string def)
        {
            Dictionary<string, string> sec;
            string v;
            if (pending.TryGetValue(section, out sec) && sec.TryGetValue(key, out v)) return v;
            if (cleared.Contains(section)) return def;
            var sb = new StringBuilder(4096);
            GetPrivateProfileString(section, key, Missing, sb, sb.Capacity, path);
            string s = sb.ToString();
            return s == Missing ? def : s.Trim();
        }

        public int GetInt(string section, string key, int def)
        {
            int v;
            return int.TryParse(Get(section, key, null), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        public double GetDouble(string section, string key, double def)
        {
            double v;
            return double.TryParse(Get(section, key, null), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        public bool GetBool(string section, string key, bool def)
        {
            string s = Get(section, key, null);
            if (s == null) return def;
            return s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        public void Set(string section, string key, string value)
        {
            Dictionary<string, string> sec;
            if (!pending.TryGetValue(section, out sec)) { sec = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); pending[section] = sec; }
            sec[key] = value ?? "";
        }

        /// <summary>Writes one key to the file at once (crash-safe state such as a remembered original level).
        /// null removes the key.</summary>
        public void SetNow(string section, string key, string value)
        {
            Dictionary<string, string> sec;
            if (pending.TryGetValue(section, out sec)) sec.Remove(key);
            WritePrivateProfileString(section, key, value, path);
        }

        public void SetInt(string section, string key, int v) { Set(section, key, v.ToString(CultureInfo.InvariantCulture)); }
        public void SetDouble(string section, string key, double v) { Set(section, key, v.ToString("0.###", CultureInfo.InvariantCulture)); }
        public void SetBool(string section, string key, bool v) { Set(section, key, v ? "1" : "0"); }

        /// <summary>Removes the whole section on the next Save (used for lists such as the device priority).</summary>
        public void ClearSection(string section)
        {
            cleared.Add(section);
            pending.Remove(section);
        }

        /// <summary>Writes pending keys one by one (other sections and keys are never touched).</summary>
        public void Save()
        {
            foreach (string s in cleared) WritePrivateProfileString(s, null, null, path);
            foreach (KeyValuePair<string, Dictionary<string, string>> sec in pending)
                foreach (KeyValuePair<string, string> kv in sec.Value)
                    WritePrivateProfileString(sec.Key, kv.Key, kv.Value, path);
            cleared.Clear();
            pending.Clear();
        }
    }

    // =====================================================================================
    //  Settings
    // =====================================================================================
    public sealed class PriorityEntry
    {
        public string Id;
        public string Name;
        public PriorityEntry(string id, string name) { Id = id; Name = name; }
    }

    public sealed class SoundSettings
    {
        public const string Section = "Sound";
        public const string PrioritySection = "SoundPriority";
        public static readonly string[] PositionModes = { "Auto", "LeftOfStart", "LeftEdge", "NearTray" };
        public static readonly string[] PositionNames = { "Auto", "Left of Start", "Left edge", "Right, near tray" };
        public static readonly string[] FrameModes = { "Framed", "Frameless", "Capsules", "Neon", "Glass" };
        public static readonly string[] FrameNames = { "Framed", "Frameless", "Capsules", "Neon", "Liquid Glass" };
        public static readonly string[] ThemeModes = { "System", "Dark", "Light" };
        public static readonly string[] ThemeNames = { "Match Windows", "Dark", "Light" };
        public static readonly string[] HideNames = { "Never", "When there is no media session", "When nothing is playing" };
        public static readonly string[] IconKinds = { "App", "Art" };
        public static readonly string[] IconKindNames = { "Icon of the playing app", "Album art" };

        public bool WidgetEnabled = true;
        public string Position = "Auto";
        public int OffsetX = 0;
        public int Monitor = 0;              // 0 = primary, n = Screen.AllScreens[n-1]
        public int HideWhenIdle = 1;         // 0 never, 1 no session, 2 nothing playing
        public bool ExpandOnHover = true;    // hover card with title / artist
        public bool TopmostExceptFullscreen = true;
        public string Theme = "System";
        public string Frame = "Glass";       // Liquid Glass capsule, matching the battery pills
        public string IconKind = "App";
        public int Opacity = 100;            // 30..100 %
        public bool ShowIcon = true, ShowButtons = true, ShowTitle = true;
        public int TitleWidth = 150;         // logical px at a 48 px taskbar
        public int IconSize = 24;
        public bool WheelVolume = true;
        public int WheelStep = 2;            // percent per notch
        public bool WheelInFullscreen = false;
        public bool ShowOsd = true;
        public string PinnedApp = "";
        public bool AutoSwitch = false;
        public List<PriorityEntry> Priority = new List<PriorityEntry>();
        public const string ReceiverSection = "BtReceiver";
        public string ReceiverId = "", ReceiverName = ""; // Bluetooth audio receiver: last chosen device
        public bool ReceiverAuto = false;                 // reconnect automatically (off by default)

        public void Load(SoundIni ini)
        {
            const string s = Section;
            WidgetEnabled = ini.GetBool(s, "WidgetEnabled", WidgetEnabled);
            Position = Pick(ini.Get(s, "Position", Position), PositionModes, "Auto");
            OffsetX = Clamp(ini.GetInt(s, "OffsetX", OffsetX), -800, 800);
            Monitor = Clamp(ini.GetInt(s, "Monitor", Monitor), 0, 16);
            HideWhenIdle = Clamp(ini.GetInt(s, "HideWhenIdle", HideWhenIdle), 0, 2);
            ExpandOnHover = ini.GetBool(s, "ExpandOnHover", ExpandOnHover);
            TopmostExceptFullscreen = ini.GetBool(s, "TopmostExceptFullscreen", TopmostExceptFullscreen);
            Theme = Pick(ini.Get(s, "Theme", Theme), ThemeModes, "System");
            Frame = Pick(ini.Get(s, "Frame", Frame), FrameModes, "Glass");
            IconKind = Pick(ini.Get(s, "IconKind", IconKind), IconKinds, "App");
            Opacity = Clamp(ini.GetInt(s, "Opacity", Opacity), 30, 100);
            ShowIcon = ini.GetBool(s, "ShowIcon", ShowIcon);
            ShowButtons = ini.GetBool(s, "ShowButtons", ShowButtons);
            ShowTitle = ini.GetBool(s, "ShowTitle", ShowTitle);
            TitleWidth = Clamp(ini.GetInt(s, "TitleWidth", TitleWidth), 60, 400);
            IconSize = Clamp(ini.GetInt(s, "IconSize", IconSize), 16, 40);
            WheelVolume = ini.GetBool(s, "WheelVolume", WheelVolume);
            WheelStep = Clamp(ini.GetInt(s, "WheelStep", WheelStep), 1, 10);
            WheelInFullscreen = ini.GetBool(s, "WheelInFullscreen", WheelInFullscreen);
            ShowOsd = ini.GetBool(s, "ShowOsd", ShowOsd);
            PinnedApp = ini.Get(s, "PinnedApp", PinnedApp);
            AutoSwitch = ini.GetBool(PrioritySection, "AutoSwitch", AutoSwitch);
            ReceiverId = ini.Get(ReceiverSection, "DeviceId", ReceiverId) ?? "";
            ReceiverName = ini.Get(ReceiverSection, "DeviceName", ReceiverName) ?? "";
            ReceiverAuto = ini.GetBool(ReceiverSection, "ReconnectAutomatically", ReceiverAuto);
            Priority.Clear();
            int n = ini.GetInt(PrioritySection, "Count", 0);
            for (int i = 1; i <= n && i <= 64; i++)
            {
                string v = ini.Get(PrioritySection, "Device" + i, null);
                if (string.IsNullOrEmpty(v)) continue;
                int bar = v.IndexOf('|');
                string id = bar < 0 ? v : v.Substring(0, bar);
                string name = bar < 0 ? id : v.Substring(bar + 1);
                if (FindPriority(id) == null) Priority.Add(new PriorityEntry(id, name));
            }
        }

        public void Save(SoundIni ini)
        {
            const string s = Section;
            ini.SetBool(s, "WidgetEnabled", WidgetEnabled);
            ini.Set(s, "Position", Position);
            ini.SetInt(s, "OffsetX", OffsetX);
            ini.SetInt(s, "Monitor", Monitor);
            ini.SetInt(s, "HideWhenIdle", HideWhenIdle);
            ini.SetBool(s, "ExpandOnHover", ExpandOnHover);
            ini.SetBool(s, "TopmostExceptFullscreen", TopmostExceptFullscreen);
            ini.Set(s, "Theme", Theme);
            ini.Set(s, "Frame", Frame);
            ini.Set(s, "IconKind", IconKind);
            ini.SetInt(s, "Opacity", Opacity);
            ini.SetBool(s, "ShowIcon", ShowIcon);
            ini.SetBool(s, "ShowButtons", ShowButtons);
            ini.SetBool(s, "ShowTitle", ShowTitle);
            ini.SetInt(s, "TitleWidth", TitleWidth);
            ini.SetInt(s, "IconSize", IconSize);
            ini.SetBool(s, "WheelVolume", WheelVolume);
            ini.SetInt(s, "WheelStep", WheelStep);
            ini.SetBool(s, "WheelInFullscreen", WheelInFullscreen);
            ini.SetBool(s, "ShowOsd", ShowOsd);
            ini.Set(s, "PinnedApp", PinnedApp);
            ini.Set(ReceiverSection, "DeviceId", ReceiverId ?? "");
            ini.Set(ReceiverSection, "DeviceName", (ReceiverName ?? "").Replace("\r", " ").Replace("\n", " "));
            ini.SetBool(ReceiverSection, "ReconnectAutomatically", ReceiverAuto);
            ini.ClearSection(PrioritySection);
            ini.SetBool(PrioritySection, "AutoSwitch", AutoSwitch);
            ini.SetInt(PrioritySection, "Count", Priority.Count);
            for (int i = 0; i < Priority.Count; i++)
                ini.Set(PrioritySection, "Device" + (i + 1), Priority[i].Id + "|" + (Priority[i].Name ?? "").Replace("|", "/"));
        }

        public PriorityEntry FindPriority(string id)
        {
            foreach (PriorityEntry e in Priority) if (string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)) return e;
            return null;
        }

        static string Pick(string v, string[] allowed, string def)
        {
            foreach (string a in allowed) if (string.Equals(a, v, StringComparison.OrdinalIgnoreCase)) return a;
            return def;
        }

        internal static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }
    }

    // =====================================================================================
    //  Native helpers
    // =====================================================================================
#pragma warning disable 0649, 0169
    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; public Rectangle ToRectangle() { return Rectangle.FromLTRB(Left, Top, Right, Bottom); } }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SIZE { public int cx, cy; public SIZE(int x, int y) { cx = x; cy = y; } }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr extra; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NMSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct APPBARDATA { public int cbSize; public IntPtr hWnd; public int uCallbackMessage; public int uEdge; public RECT rc; public IntPtr lParam; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
#pragma warning restore 0649, 0169

    internal delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);
    internal delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    internal static class Native
    {
        public const int WS_POPUP = unchecked((int)0x80000000);
        public const int WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT dst, ref SIZE size, IntPtr hdcSrc, ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, LowLevelHookProc proc, IntPtr hMod, uint thread);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern int GetMessage(out NMSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr hmod, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool RegisterShellHookWindow(IntPtr h);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool DeregisterShellHookWindow(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int RegisterWindowMessage(string name);
        [DllImport("shell32.dll")] public static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);
        [DllImport("shell32.dll")] public static extern int SHQueryUserNotificationState(out int state);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
        [DllImport("dwmapi.dll")] public static extern int DwmFlush();
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
        [DllImport("user32.dll")] public static extern uint GetGuiResources(IntPtr process, uint flags);
        [DllImport("ole32.dll")] public static extern int PropVariantClear(ref PropVariant pv);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, int[] ids, uint count, uint flags);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool DestroyIcon(IntPtr icon);

        public static string ClassOf(IntPtr h)
        {
            var sb = new StringBuilder(64);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        public static bool IsTaskbarClass(string cls) { return cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd"; }

        public static uint ReadDword(RegistryKey root, string sub, string name, uint def)
        {
            try
            {
                using (RegistryKey k = root.OpenSubKey(sub))
                {
                    object o = k == null ? null : k.GetValue(name);
                    if (o is int) return unchecked((uint)(int)o);
                }
            }
            catch { }
            return def;
        }
    }

    /// <summary>Process list via Toolhelp (no process handles are opened - anti-cheat friendly).</summary>
    internal static class ProcessSnapshot
    {
        public static Dictionary<uint, string> Take()
        {
            var map = new Dictionary<uint, string>();
            IntPtr snap = Native.CreateToolhelp32Snapshot(2, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
            try
            {
                var e = new PROCESSENTRY32W();
                e.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                if (Native.Process32First(snap, ref e))
                {
                    do { map[e.th32ProcessID] = e.szExeFile; } while (Native.Process32Next(snap, ref e));
                }
            }
            finally { Native.CloseHandle(snap); }
            return map;
        }

        /// <summary>Returns the PID of the first running process whose exe name matches one of the names, else 0.</summary>
        public static uint FindAny(string[] exeNames)
        {
            foreach (KeyValuePair<uint, string> kv in Take())
                foreach (string n in exeNames)
                    if (string.Equals(kv.Value, n, StringComparison.OrdinalIgnoreCase)) return kv.Key;
            return 0;
        }

        static readonly string[] protectedPrefixes = { "VALORANT", "vgc", "vgtray", "RiotClient" };

        /// <summary>True for processes we never open handles to (anti-cheat protected games and services).</summary>
        public static bool IsProtected(string exe)
        {
            if (string.IsNullOrEmpty(exe)) return false;
            foreach (string p in protectedPrefixes) if (exe.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static string ImagePath(uint pid, string exeName)
        {
            if (pid == 0 || IsProtected(exeName)) return null;
            IntPtr h = Native.OpenProcess(0x1000 /*QUERY_LIMITED_INFORMATION*/, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return Native.QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { Native.CloseHandle(h); }
        }
    }

    internal static class Dpi
    {
        static float scale;
        public static float Scale
        {
            get
            {
                if (scale <= 0) { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f; }
                return scale;
            }
        }
        public static int S(int v) { return (int)Math.Round(v * Scale); }
        public static float Sf(float v) { return v * Scale; }
    }

    // =====================================================================================
    //  Core Audio interop
    // =====================================================================================
    internal enum EDataFlow { Render = 0, Capture = 1, All = 2 }
    internal enum ERole { Console = 0, Multimedia = 1, Communications = 2 }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
        public PROPERTYKEY(string g, uint p) { fmtid = new Guid(g); pid = p; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropVariant
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public IntPtr p1;
        public IntPtr p2;

        public string AsString()
        {
            if (vt == 31 && p1 != IntPtr.Zero) return Marshal.PtrToStringUni(p1); // VT_LPWSTR
            return null;
        }

        public uint AsUInt()
        {
            if (vt == 19 || vt == 3) return (uint)(p1.ToInt64() & 0xFFFFFFFF); // VT_UI4 / VT_I4
            return 0;
        }
    }

    internal static class PKeys
    {
        public static PROPERTYKEY FriendlyName = new PROPERTYKEY("a45c254e-df1c-4efd-8020-67d146a850e0", 14);
        public static PROPERTYKEY DeviceDesc = new PROPERTYKEY("a45c254e-df1c-4efd-8020-67d146a850e0", 2);
        public static PROPERTYKEY InterfaceName = new PROPERTYKEY("026e516e-b814-414b-83cd-856d6fef4822", 2);
        public static PROPERTYKEY FormFactor = new PROPERTYKEY("1da5d803-d492-4edd-8c23-e0c0ffee7f0e", 0);
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumeratorCo { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow flow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow flow, ERole role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PropVariant value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, uint state);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnDefaultDeviceChanged(EDataFlow flow, ERole role, [MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PROPERTYKEY key);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback cb);
        [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback cb);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float db);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint ch, float db, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint ch, out float db);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
        [PreserveSig] int SetMute(int mute, ref Guid ctx);
        [PreserveSig] int GetMute(out int mute);
        [PreserveSig] int GetVolumeStepInfo(out uint step, out uint count);
        [PreserveSig] int VolumeStepUp(ref Guid ctx);
        [PreserveSig] int VolumeStepDown(ref Guid ctx);
        [PreserveSig] int QueryHardwareSupport(out uint mask);
        [PreserveSig] int GetVolumeRange(out float minDb, out float maxDb, out float incDb);
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(IntPtr data);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint flags, out IAudioSessionControl2 ctl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out ISimpleAudioVolume vol);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e);
        [PreserveSig] int RegisterSessionNotification(IAudioSessionNotification n);
        [PreserveSig] int UnregisterSessionNotification(IAudioSessionNotification n);
        [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr n);
        [PreserveSig] int UnregisterDuckNotification(IntPtr n);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string v, ref Guid ctx);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string v, ref Guid ctx);
        [PreserveSig] int GetGroupingParam(out Guid g);
        [PreserveSig] int SetGroupingParam(ref Guid g, ref Guid ctx);
        [PreserveSig] int RegisterAudioSessionNotification(IAudioSessionEvents e);
        [PreserveSig] int UnregisterAudioSessionNotification(IAudioSessionEvents e);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(int optOut);
    }

    // IID verified against AudioSes.dll on this machine (87CE5498-68D6-44E5-9215-6DA47EF883D8).
    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute(int mute, ref Guid ctx);
        [PreserveSig] int GetMute(out int mute);
    }

    [ComImport, Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionNotification
    {
        [PreserveSig] int OnSessionCreated(IAudioSessionControl2 session);
    }

    [ComImport, Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionEvents
    {
        [PreserveSig] int OnDisplayNameChanged([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid ctx);
        [PreserveSig] int OnIconPathChanged([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid ctx);
        [PreserveSig] int OnSimpleVolumeChanged(float level, int mute, ref Guid ctx);
        [PreserveSig] int OnChannelVolumeChanged(uint count, IntPtr levels, uint changed, ref Guid ctx);
        [PreserveSig] int OnGroupingParamChanged(ref Guid g, ref Guid ctx);
        [PreserveSig] int OnStateChanged(int state);
        [PreserveSig] int OnSessionDisconnected(int reason);
    }

    // Undocumented IPolicyConfig (Windows 7 - 11 layout, IID f8679f50...). Only SetDefaultEndpoint and the
    // read-only GetPropertyValue (used to verify the vtable) are ever called; the rest are slot fillers.
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    internal class PolicyConfigClientCo { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int useDefault, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int useDefault, out long defPeriod, out long minPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, ref long period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int fxStore, ref PROPERTYKEY key, out PropVariant value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, int fxStore, ref PROPERTYKEY key, ref PropVariant value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, ERole role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }

    internal static class Com
    {
        public const uint CLSCTX_ALL = 23;
        public static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
        public static readonly Guid IID_IAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        public static readonly Guid IID_IDeviceTopology = new Guid("2A07407E-6497-4A18-9787-32F79BD0D98F");

        public static void Release(object o)
        {
            if (o == null) return;
            try { if (Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); } catch { }
        }

        public static object Activate(IMMDevice dev, Guid iid)
        {
            object o;
            int hr = dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out o);
            if (hr != 0) throw new COMException("IMMDevice.Activate failed", hr);
            return o;
        }

        public static string Hr(int hr) { return "0x" + hr.ToString("X8", CultureInfo.InvariantCulture); }
    }

    // =====================================================================================
    //  Audio devices, endpoint volume, sessions, default device
    // =====================================================================================
    public sealed class AudioDevice
    {
        public string Id;
        public string Name;          // "Speakers (H888 Wireless headset)"
        public string EndpointName;  // "Speakers"
        public string AdapterName;   // "H888 Wireless headset"
        public bool IsCapture;
        public uint State;
        public uint FormFactor;

        public bool IsActive { get { return State == AudioManager.StateActive; } }

        /// <summary>The endpoint GUID part of the id, e.g. {f1ba5201-...}; used for Equalizer APO "Device:" lines.</summary>
        public string EndpointGuid
        {
            get
            {
                if (string.IsNullOrEmpty(Id)) return "";
                int i = Id.LastIndexOf('.');
                return i >= 0 ? Id.Substring(i + 1) : Id;
            }
        }

        public string StateText
        {
            get
            {
                switch (State & 0xF)
                {
                    case 1: return "active";
                    case 2: return "disabled";
                    case 4: return "not present";
                    case 8: return "unplugged";
                    default: return "state " + State;
                }
            }
        }

        public override string ToString() { return Name; }
    }

    public sealed class AudioManager : IDisposable
    {
        public const uint StateActive = 1, StateDisabled = 2, StateNotPresent = 4, StateUnplugged = 8, StateAll = 15;

        IMMDeviceEnumerator en;
        NotificationClient notify;
        readonly Control sync;
        IAudioEndpointVolume ep;
        string epId;
        VolumeCallback volCb;
        bool disposed;

        public event EventHandler DevicesChanged;          // UI thread
        public event EventHandler DefaultDeviceChanged;    // UI thread
        public event EventHandler MasterVolumeChanged;     // UI thread

        public AudioManager(Control sync)
        {
            this.sync = sync;
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
            if (sync != null)
            {
                notify = new NotificationClient(this);
                int hr = en.RegisterEndpointNotificationCallback(notify);
                if (hr != 0) { notify = null; SoundModule.Log("RegisterEndpointNotificationCallback " + Com.Hr(hr)); }
            }
        }

        internal IMMDeviceEnumerator Enumerator { get { return en; } }

        void Post(Action a)
        {
            if (sync == null || disposed) return;
            try { if (sync.IsHandleCreated && !sync.IsDisposed) sync.BeginInvoke(a); }
            catch (InvalidOperationException) { } // includes ObjectDisposedException
        }

        internal void RaiseDevices() { Post(delegate { if (!disposed && DevicesChanged != null) DevicesChanged(this, EventArgs.Empty); }); }

        internal void RaiseDefault(EDataFlow flow, ERole role)
        {
            if (role != ERole.Console) return;
            Post(delegate
            {
                if (disposed) return;
                if (flow == EDataFlow.Render) ReleaseEndpointVolume();
                if (DefaultDeviceChanged != null) DefaultDeviceChanged(this, EventArgs.Empty);
                if (flow == EDataFlow.Render && MasterVolumeChanged != null) MasterVolumeChanged(this, EventArgs.Empty);
            });
        }

        internal void RaiseVolume() { Post(delegate { if (!disposed && MasterVolumeChanged != null) MasterVolumeChanged(this, EventArgs.Empty); }); }

        public List<AudioDevice> GetDevices(bool capture, uint stateMask)
        {
            var list = new List<AudioDevice>();
            IMMDeviceCollection col;
            if (en.EnumAudioEndpoints(capture ? EDataFlow.Capture : EDataFlow.Render, stateMask, out col) != 0 || col == null) return list;
            try
            {
                uint n;
                col.GetCount(out n);
                for (uint i = 0; i < n; i++)
                {
                    IMMDevice d;
                    if (col.Item(i, out d) != 0 || d == null) continue;
                    try { list.Add(Describe(d, capture)); }
                    catch (Exception ex) { SoundModule.Log("describe device: " + ex.Message); }
                    finally { Com.Release(d); }
                }
            }
            finally { Com.Release(col); }
            return list;
        }

        public AudioDevice GetDefault(bool capture)
        {
            IMMDevice d;
            if (en.GetDefaultAudioEndpoint(capture ? EDataFlow.Capture : EDataFlow.Render, ERole.Console, out d) != 0 || d == null) return null;
            try { return Describe(d, capture); }
            finally { Com.Release(d); }
        }

        public AudioDevice GetDevice(string id)
        {
            IMMDevice d = OpenDevice(id);
            if (d == null) return null;
            try
            {
                bool capture = id.StartsWith("{0.0.1.", StringComparison.Ordinal);
                return Describe(d, capture);
            }
            finally { Com.Release(d); }
        }

        /// <summary>Caller must Com.Release the result.</summary>
        internal IMMDevice OpenDevice(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            IMMDevice d;
            return en.GetDevice(id, out d) == 0 ? d : null;
        }

        internal static AudioDevice Describe(IMMDevice d, bool capture)
        {
            var a = new AudioDevice();
            a.IsCapture = capture;
            d.GetId(out a.Id);
            d.GetState(out a.State);
            IPropertyStore ps;
            if (d.OpenPropertyStore(0, out ps) == 0 && ps != null)
            {
                try
                {
                    a.Name = ReadString(ps, PKeys.FriendlyName);
                    a.EndpointName = ReadString(ps, PKeys.DeviceDesc);
                    a.AdapterName = ReadString(ps, PKeys.InterfaceName);
                    a.FormFactor = ReadUInt(ps, PKeys.FormFactor);
                }
                finally { Com.Release(ps); }
            }
            if (string.IsNullOrEmpty(a.Name)) a.Name = a.EndpointName ?? a.Id;
            return a;
        }

        static string ReadString(IPropertyStore ps, PROPERTYKEY key)
        {
            PropVariant pv;
            if (ps.GetValue(ref key, out pv) != 0) return null;
            try { return pv.AsString(); }
            finally { Native.PropVariantClear(ref pv); }
        }

        static uint ReadUInt(IPropertyStore ps, PROPERTYKEY key)
        {
            PropVariant pv;
            if (ps.GetValue(ref key, out pv) != 0) return 0;
            try { return pv.AsUInt(); }
            finally { Native.PropVariantClear(ref pv); }
        }

        // ------------------------------------------------------------ master volume (default output)
        IAudioEndpointVolume EnsureEndpointVolume()
        {
            AudioDevice def = GetDefault(false);
            if (def == null) { ReleaseEndpointVolume(); return null; }
            if (ep != null && epId == def.Id) return ep;
            ReleaseEndpointVolume();
            IMMDevice d = OpenDevice(def.Id);
            if (d == null) return null;
            try
            {
                ep = (IAudioEndpointVolume)Com.Activate(d, Com.IID_IAudioEndpointVolume);
                epId = def.Id;
                if (sync != null)
                {
                    volCb = new VolumeCallback(this);
                    if (ep.RegisterControlChangeNotify(volCb) != 0) volCb = null;
                }
            }
            catch (Exception ex) { SoundModule.Log("endpoint volume: " + ex.Message); ep = null; epId = null; }
            finally { Com.Release(d); }
            return ep;
        }

        void ReleaseEndpointVolume()
        {
            if (ep != null)
            {
                if (volCb != null) { try { ep.UnregisterControlChangeNotify(volCb); } catch { } volCb = null; }
                Com.Release(ep);
            }
            ep = null;
            epId = null;
        }

        /// <summary>0..1, or -1 if there is no output device.</summary>
        public float GetMasterVolume()
        {
            IAudioEndpointVolume v = EnsureEndpointVolume();
            float level;
            return v != null && v.GetMasterVolumeLevelScalar(out level) == 0 ? level : -1f;
        }

        public bool GetMasterMute()
        {
            IAudioEndpointVolume v = EnsureEndpointVolume();
            int m;
            return v != null && v.GetMute(out m) == 0 && m != 0;
        }

        public void SetMasterVolume(float level)
        {
            if (SoundModule.SafeMode) return;
            IAudioEndpointVolume v = EnsureEndpointVolume();
            if (v == null) return;
            Guid ctx = Guid.Empty;
            v.SetMasterVolumeLevelScalar(Math.Max(0f, Math.Min(1f, level)), ref ctx);
        }

        public void SetMasterMute(bool mute)
        {
            if (SoundModule.SafeMode) return;
            IAudioEndpointVolume v = EnsureEndpointVolume();
            if (v == null) return;
            Guid ctx = Guid.Empty;
            v.SetMute(mute ? 1 : 0, ref ctx);
        }

        public bool IsCaptureMuted()
        {
            IMMDevice d = null;
            IAudioEndpointVolume v = null;
            try
            {
                if (en.GetDefaultAudioEndpoint(EDataFlow.Capture, ERole.Console, out d) != 0 || d == null)
                {
                    if (en.GetDefaultAudioEndpoint(EDataFlow.Capture, ERole.Communications, out d) != 0 || d == null) return false;
                }
                v = (IAudioEndpointVolume)Com.Activate(d, Com.IID_IAudioEndpointVolume);
                int m;
                return v != null && v.GetMute(out m) == 0 && m != 0;
            }
            catch { return false; }
            finally { Com.Release(v); Com.Release(d); }
        }

        public void SetAllCaptureMute(bool mute)
        {
            if (SoundModule.SafeMode) return;
            IMMDeviceCollection col = null;
            try
            {
                if (en.EnumAudioEndpoints(EDataFlow.Capture, 1, out col) != 0 || col == null) return;
                uint count;
                if (col.GetCount(out count) != 0) return;
                Guid ctx = Guid.Empty;
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice d = null;
                    IAudioEndpointVolume v = null;
                    try
                    {
                        if (col.Item(i, out d) != 0 || d == null) continue;
                        v = (IAudioEndpointVolume)Com.Activate(d, Com.IID_IAudioEndpointVolume);
                        if (v != null) v.SetMute(mute ? 1 : 0, ref ctx);
                    }
                    catch { }
                    finally { Com.Release(v); Com.Release(d); }
                }
            }
            catch { }
            finally { Com.Release(col); }
        }

        /// <summary>Read-only volume info for any endpoint (used by the test harness / mic page).</summary>
        public bool ReadEndpointVolume(string id, out float scalar, out float db, out float minDb, out float maxDb, out float stepDb, out bool muted, out uint hwMask)
        {
            scalar = db = minDb = maxDb = stepDb = 0; muted = false; hwMask = 0;
            IMMDevice d = OpenDevice(id);
            if (d == null) return false;
            IAudioEndpointVolume v = null;
            try
            {
                v = (IAudioEndpointVolume)Com.Activate(d, Com.IID_IAudioEndpointVolume);
                int m;
                v.GetMasterVolumeLevelScalar(out scalar);
                v.GetMasterVolumeLevel(out db);
                v.GetVolumeRange(out minDb, out maxDb, out stepDb);
                v.GetMute(out m); muted = m != 0;
                v.QueryHardwareSupport(out hwMask);
                return true;
            }
            catch (Exception ex) { SoundModule.Log("read volume: " + ex.Message); return false; }
            finally { Com.Release(v); Com.Release(d); }
        }

        /// <summary>Sets an endpoint's volume scalar (user action only, never during tests).</summary>
        public bool SetEndpointScalar(string id, float scalar)
        {
            if (SoundModule.SafeMode) return false;
            IMMDevice d = OpenDevice(id);
            if (d == null) return false;
            IAudioEndpointVolume v = null;
            try
            {
                v = (IAudioEndpointVolume)Com.Activate(d, Com.IID_IAudioEndpointVolume);
                Guid ctx = Guid.Empty;
                return v.SetMasterVolumeLevelScalar(Math.Max(0f, Math.Min(1f, scalar)), ref ctx) == 0;
            }
            catch { return false; }
            finally { Com.Release(v); Com.Release(d); }
        }

        // ------------------------------------------------------------ sessions
        /// <summary>One-shot read of the default output device's sessions (no notifications).</summary>
        public List<AppSession> GetSessions()
        {
            var result = new List<AppSession>();
            AudioDevice def = GetDefault(false);
            if (def == null) return result;
            IMMDevice d = OpenDevice(def.Id);
            if (d == null) return result;
            IAudioSessionManager2 mgr = null;
            try
            {
                mgr = (IAudioSessionManager2)Com.Activate(d, Com.IID_IAudioSessionManager2);
                result = AppSession.Enumerate(mgr);
            }
            catch (Exception ex) { SoundModule.Log("sessions: " + ex.Message); }
            finally { Com.Release(mgr); Com.Release(d); }
            return result;
        }

        /// <summary>One-shot read of active capture (microphone) sessions across all active capture endpoints.</summary>
        public List<AppSession> GetCaptureSessions()
        {
            var result = new List<AppSession>();
            List<AudioDevice> devs = GetDevices(true, 1);
            foreach (AudioDevice dev in devs)
            {
                IMMDevice d = OpenDevice(dev.Id);
                if (d == null) continue;
                IAudioSessionManager2 mgr = null;
                try
                {
                    mgr = (IAudioSessionManager2)Com.Activate(d, Com.IID_IAudioSessionManager2);
                    List<AppSession> part = AppSession.Enumerate(mgr);
                    foreach (AppSession s in part) result.Add(s);
                }
                catch (Exception ex) { SoundModule.Log("capture sessions: " + ex.Message); }
                finally { Com.Release(mgr); Com.Release(d); }
            }
            return result;
        }

        // ------------------------------------------------------------ default device (IPolicyConfig)
        /// <summary>Makes the device the default for all roles. Falls back to opening the Sound panel.</summary>
        public bool SetDefaultDevice(string id, out string error)
        {
            error = null;
            if (SoundModule.SafeMode) { error = "safe mode"; return false; }
            object co = null;
            try
            {
                co = new PolicyConfigClientCo();
                var pc = co as IPolicyConfig;
                if (pc == null) { error = "IPolicyConfig is not available on this Windows build"; }
                else
                {
                    int hr = pc.SetDefaultEndpoint(id, ERole.Console);
                    if (hr == 0) hr = pc.SetDefaultEndpoint(id, ERole.Multimedia);
                    if (hr == 0) hr = pc.SetDefaultEndpoint(id, ERole.Communications);
                    if (hr == 0) return true;
                    error = "SetDefaultEndpoint " + Com.Hr(hr);
                }
            }
            catch (Exception ex) { error = ex.Message; }
            finally { Com.Release(co); }
            SoundModule.OpenSoundPanel(id != null && id.StartsWith("{0.0.1.", StringComparison.Ordinal));
            return false;
        }

        /// <summary>Read-only feasibility check: instantiates CPolicyConfigClient, QIs IPolicyConfig and calls
        /// the read-only GetPropertyValue (two slots before SetDefaultEndpoint) to verify the vtable.</summary>
        public string ProbePolicyConfig(out bool usable)
        {
            usable = false;
            AudioDevice def = GetDefault(false);
            if (def == null) return "no default output device to probe with";
            object co = null;
            try
            {
                co = new PolicyConfigClientCo();
                var pc = co as IPolicyConfig;
                if (pc == null) return "CPolicyConfigClient created but QueryInterface(IPolicyConfig f8679f50) failed";
                PROPERTYKEY key = PKeys.FriendlyName;
                PropVariant pv;
                int hr = pc.GetPropertyValue(def.Id, 0, ref key, out pv);
                string name = null;
                if (hr == 0) { name = pv.AsString(); Native.PropVariantClear(ref pv); }
                if (hr == 0 && name == def.Name)
                {
                    usable = true;
                    return "IPolicyConfig OK: GetPropertyValue (slot 8) returned \"" + name + "\" = IPropertyStore name; SetDefaultEndpoint (slot 10) follows in the same Win7-11 layout";
                }
                return "IPolicyConfig QI OK but GetPropertyValue returned " + Com.Hr(hr) + (name != null ? " (\"" + name + "\")" : "") + " - treat as unverified, Sound panel fallback";
            }
            catch (Exception ex) { return "CPolicyConfigClient unavailable: " + ex.Message; }
            finally { Com.Release(co); }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            ReleaseEndpointVolume();
            if (notify != null) { try { en.UnregisterEndpointNotificationCallback(notify); } catch { } notify = null; }
            Com.Release(en);
            en = null;
        }

        [ComVisible(true)]
        sealed class NotificationClient : IMMNotificationClient
        {
            readonly AudioManager owner;
            public NotificationClient(AudioManager o) { owner = o; }
            public int OnDeviceStateChanged(string id, uint state) { owner.RaiseDevices(); return 0; }
            public int OnDeviceAdded(string id) { owner.RaiseDevices(); return 0; }
            public int OnDeviceRemoved(string id) { owner.RaiseDevices(); return 0; }
            public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string id) { owner.RaiseDefault(flow, role); return 0; }
            public int OnPropertyValueChanged(string id, PROPERTYKEY key) { return 0; }
        }

        [ComVisible(true)]
        sealed class VolumeCallback : IAudioEndpointVolumeCallback
        {
            readonly AudioManager owner;
            public VolumeCallback(AudioManager o) { owner = o; }
            public int OnNotify(IntPtr data) { owner.RaiseVolume(); return 0; }
        }
    }

    /// <summary>One Core Audio session of the default output device (per-app volume).</summary>
    public sealed class AppSession : IDisposable
    {
        internal IAudioSessionControl2 Control;
        internal ISimpleAudioVolume Volume;
        public uint Pid;
        public string ProcessName = "";
        public string DisplayName = "";
        public string ExePath;
        public bool IsSystem;
        public int State;

        public string GroupKey { get { return IsSystem ? "#system" : (ProcessName ?? "").ToLowerInvariant(); } }
        public bool HasVolumeControl { get { return Volume != null; } }

        public float GetVolume() { float v; return Volume != null && Volume.GetMasterVolume(out v) == 0 ? v : 0f; }
        public bool GetMute() { int m; return Volume != null && Volume.GetMute(out m) == 0 && m != 0; }

        public void SetVolume(float v)
        {
            if (SoundModule.SafeMode || Volume == null) return;
            Guid ctx = Guid.Empty;
            Volume.SetMasterVolume(Math.Max(0f, Math.Min(1f, v)), ref ctx);
        }

        public void SetMute(bool m)
        {
            if (SoundModule.SafeMode || Volume == null) return;
            Guid ctx = Guid.Empty;
            Volume.SetMute(m ? 1 : 0, ref ctx);
        }

        internal static List<AppSession> Enumerate(IAudioSessionManager2 mgr)
        {
            var list = new List<AppSession>();
            IAudioSessionEnumerator e;
            if (mgr.GetSessionEnumerator(out e) != 0 || e == null) return list;
            Dictionary<uint, string> procs = ProcessSnapshot.Take();
            try
            {
                int n;
                e.GetCount(out n);
                for (int i = 0; i < n; i++)
                {
                    IAudioSessionControl2 c;
                    if (e.GetSession(i, out c) != 0 || c == null) continue;
                    var s = new AppSession();
                    s.Control = c;
                    try
                    {
                        c.GetState(out s.State);
                        c.GetProcessId(out s.Pid);
                        s.IsSystem = c.IsSystemSoundsSession() == 0;
                        string dn;
                        if (c.GetDisplayName(out dn) == 0 && !string.IsNullOrEmpty(dn) && !dn.StartsWith("@")) s.DisplayName = dn;
                        string exe;
                        if (!s.IsSystem && (s.Pid == 0 || !procs.TryGetValue(s.Pid, out exe))) { s.Dispose(); continue; } // process gone
                        if (s.State == 2) { s.Dispose(); continue; } // expired
                        if (s.IsSystem) { s.ProcessName = "System sounds"; s.DisplayName = "System sounds"; }
                        else
                        {
                            exe = procs[s.Pid];
                            s.ProcessName = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe.Substring(0, exe.Length - 4) : exe;
                            s.ExePath = ProcessSnapshot.ImagePath(s.Pid, exe);
                            if (string.IsNullOrEmpty(s.DisplayName)) s.DisplayName = FriendlyProcessName(s.ProcessName, s.ExePath);
                        }
                        s.Volume = c as ISimpleAudioVolume;
                        list.Add(s);
                    }
                    catch (Exception ex) { SoundModule.Log("session: " + ex.Message); s.Dispose(); }
                }
            }
            finally { Com.Release(e); }
            return list;
        }

        internal static string FriendlyProcessName(string proc, string exePath)
        {
            switch ((proc ?? "").ToLowerInvariant())
            {
                case "msedge": return "Microsoft Edge";
                case "chrome": return "Google Chrome";
                case "firefox": return "Firefox";
                case "spotify": return "Spotify";
                case "discord": return "Discord";
                case "steamwebhelper": return "Steam";
            }
            if (!string.IsNullOrEmpty(exePath))
            {
                try
                {
                    string d = FileVersionInfo.GetVersionInfo(exePath).FileDescription;
                    if (!string.IsNullOrEmpty(d) && d.Trim().Length > 1) return d.Trim();
                }
                catch { }
            }
            if (string.IsNullOrEmpty(proc)) return "App";
            return char.ToUpperInvariant(proc[0]) + proc.Substring(1);
        }

        public void Dispose()
        {
            Com.Release(Control);
            Control = null;
            Volume = null; // same COM object as Control
        }
    }

    /// <summary>Live per-app session list of the default output device (only alive while the Volume page is shown).</summary>
    internal sealed class SessionWatcher : IDisposable
    {
        IAudioSessionManager2 mgr;
        IMMDevice dev;
        SessionNotify notify;
        readonly List<EventSink> sinks = new List<EventSink>();
        bool disposed;
        public List<AppSession> Sessions = new List<AppSession>();
        public event EventHandler ListChanged;      // UI thread
        public event EventHandler VolumesChanged;   // UI thread

        public void Start(AudioManager am)
        {
            AudioDevice def = am.GetDefault(false);
            if (def == null) return;
            dev = am.OpenDevice(def.Id);
            if (dev == null) return;
            // Everything stays on the UI thread: these RCWs cannot be marshalled to another apartment
            // (verified: an MTA hop fails with "Unable to cast COM object"). Callbacks arrive on audio
            // worker threads through our free-threaded CCWs and are posted back to the UI thread.
            mgr = (IAudioSessionManager2)Com.Activate(dev, Com.IID_IAudioSessionManager2);
            IAudioSessionEnumerator first;
            if (mgr.GetSessionEnumerator(out first) == 0) Com.Release(first); // required before notifications start
            notify = new SessionNotify(this);
            if (mgr.RegisterSessionNotification(notify) != 0) notify = null;
            Reload();
        }

        public void Reload()
        {
            if (disposed || mgr == null) return;
            ClearSessions();
            Sessions = AppSession.Enumerate(mgr);
            foreach (AppSession s in Sessions)
            {
                var sink = new EventSink(this, s);
                if (s.Control.RegisterAudioSessionNotification(sink) == 0) sinks.Add(sink);
            }
            if (ListChanged != null) ListChanged(this, EventArgs.Empty);
        }

        void ClearSessions()
        {
            foreach (EventSink k in sinks) { try { if (k.Session.Control != null) k.Session.Control.UnregisterAudioSessionNotification(k); } catch { } }
            sinks.Clear();
            foreach (AppSession s in Sessions) s.Dispose();
            Sessions = new List<AppSession>();
        }

        void PostReload() { SoundModule.Post(delegate { if (!disposed) Reload(); }); }
        void PostVolumes() { SoundModule.Post(delegate { if (!disposed && VolumesChanged != null) VolumesChanged(this, EventArgs.Empty); }); }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            ClearSessions();
            if (mgr != null && notify != null)
            {
                try { mgr.UnregisterSessionNotification(notify); } catch { }
            }
            notify = null;
            Com.Release(mgr); mgr = null;
            Com.Release(dev); dev = null;
        }

        [ComVisible(true)]
        sealed class SessionNotify : IAudioSessionNotification
        {
            readonly SessionWatcher owner;
            public SessionNotify(SessionWatcher o) { owner = o; }
            public int OnSessionCreated(IAudioSessionControl2 session) { Com.Release(session); owner.PostReload(); return 0; }
        }

        [ComVisible(true)]
        sealed class EventSink : IAudioSessionEvents
        {
            readonly SessionWatcher owner;
            public readonly AppSession Session;
            public EventSink(SessionWatcher o, AppSession s) { owner = o; Session = s; }
            public int OnDisplayNameChanged(string name, ref Guid ctx) { return 0; }
            public int OnIconPathChanged(string path, ref Guid ctx) { return 0; }
            public int OnSimpleVolumeChanged(float level, int mute, ref Guid ctx) { owner.PostVolumes(); return 0; }
            public int OnChannelVolumeChanged(uint count, IntPtr levels, uint changed, ref Guid ctx) { return 0; }
            public int OnGroupingParamChanged(ref Guid g, ref Guid ctx) { return 0; }
            public int OnStateChanged(int state) { if (state == 2) owner.PostReload(); return 0; }
            public int OnSessionDisconnected(int reason) { owner.PostReload(); return 0; }
        }
    }

    // =====================================================================================
    //  WinRT media sessions (Windows.Media.Control / GSMTC)
    // =====================================================================================
    internal static class WinRt
    {
        /// <summary>Completes a WinRT async operation via its Completed callback (thread-pool thread).</summary>
        public static void Then<T>(global::Windows.Foundation.IAsyncOperation<T> op, Action<T> ok, Action<Exception> fail)
        {
            op.Completed = delegate(global::Windows.Foundation.IAsyncOperation<T> info, global::Windows.Foundation.AsyncStatus st)
            {
                try
                {
                    if (st == global::Windows.Foundation.AsyncStatus.Completed)
                    {
                        T r = info.GetResults();
                        if (ok != null) ok(r);
                    }
                    else if (fail != null) fail(info.ErrorCode ?? new OperationCanceledException(st.ToString()));
                }
                catch (Exception ex) { if (fail != null) fail(ex); }
            };
        }

        /// <summary>Completes a WinRT async action via its Completed callback (thread-pool thread).</summary>
        public static void ThenAction(global::Windows.Foundation.IAsyncAction op, Action ok, Action<Exception> fail)
        {
            op.Completed = delegate(global::Windows.Foundation.IAsyncAction info, global::Windows.Foundation.AsyncStatus st)
            {
                try
                {
                    if (st == global::Windows.Foundation.AsyncStatus.Completed) { info.GetResults(); if (ok != null) ok(); }
                    else if (fail != null) fail(info.ErrorCode ?? new OperationCanceledException(st.ToString()));
                }
                catch (Exception ex) { if (fail != null) fail(ex); }
            };
        }

        /// <summary>Blocking wait (test harness / background threads only - never on the UI thread).</summary>
        public static T Wait<T>(global::Windows.Foundation.IAsyncOperation<T> op, int timeoutMs)
        {
            using (var done = new ManualResetEvent(false))
            {
                op.Completed = delegate { try { done.Set(); } catch (ObjectDisposedException) { } };
                if (!done.WaitOne(timeoutMs)) { try { op.Cancel(); } catch { } throw new TimeoutException("WinRT call timed out"); }
            }
            if (op.Status != global::Windows.Foundation.AsyncStatus.Completed)
                throw op.ErrorCode ?? new OperationCanceledException(op.Status.ToString());
            return op.GetResults();
        }
    }

    // =====================================================================================
    //  Bluetooth audio receiver: a paired phone plays its sound through this PC (the PC is the
    //  Bluetooth speaker, A2DP sink) via Windows.Media.Audio.AudioPlaybackConnection (Windows 10 2004+).
    //  Event driven: StateChanged + async completions, no polling, no timer. Only BatteryDock's own
    //  connection object is ever closed (Dispose); a connection another app holds (e.g. the Store app
    //  "Bluetooth Audio Receiver") is never touched. Released on Close, on exit and when the phone leaves
    //  (unless "reconnect automatically" keeps it ready for the phone to come back).
    // =====================================================================================
    internal static class BtReceiver
    {
        public sealed class Device
        {
            public string Id, Name;
            public Device(string id, string name) { Id = id; Name = string.IsNullOrEmpty(name) ? "Bluetooth device" : name; }
        }

        public enum Phase { Idle, Connecting, Connected, Waiting, Failed }

        static ApcConnection conn;
        static global::Windows.Foundation.TypedEventHandler<ApcConnection, object> stateHandler;
        static string connName = "";
        static Phase phase = Phase.Idle;
        static string error = "";
        static int generation; // a late completion of an older attempt is ignored

        /// <summary>UI thread: the state or the last error changed.</summary>
        public static event EventHandler Changed;

        public static Phase State { get { return phase; } }
        public static string DeviceName { get { return connName; } }
        public static string LastError { get { return error; } }
        public static string ActiveId { get { ApcConnection c = conn; try { return c == null ? null : c.DeviceId; } catch (Exception) { return null; } } }

        /// <summary>False on Windows versions without AudioPlaybackConnection (before 10 2004).</summary>
        public static bool Supported
        {
            get
            {
                try { return !string.IsNullOrEmpty(ApcConnection.GetDeviceSelector()); }
                catch (Exception) { return false; }
            }
        }

        /// <summary>Paired devices that can send audio to this PC (one asynchronous query; result on the UI thread).</summary>
        public static void ListDevices(Action<List<Device>, string> done)
        {
            string sel;
            try { sel = ApcConnection.GetDeviceSelector(); }
            catch (Exception ex) { done(new List<Device>(), ex.Message); return; }
            try
            {
                WinRt.Then(DevInfo.FindAllAsync(sel),
                    delegate(DevInfoCollection all)
                    {
                        var list = new List<Device>();
                        foreach (DevInfo d in all) list.Add(new Device(d.Id, d.Name));
                        SoundModule.Post(delegate { done(list, null); });
                    },
                    delegate(Exception ex) { SoundModule.Post(delegate { done(new List<Device>(), ex.Message); }); });
            }
            catch (Exception ex) { done(new List<Device>(), ex.Message); }
        }

        /// <summary>Blocking variant for the test harness (never on the UI thread of the app).</summary>
        internal static List<Device> ListDevicesForTest(int timeoutMs)
        {
            var list = new List<Device>();
            foreach (DevInfo d in WinRt.Wait(DevInfo.FindAllAsync(ApcConnection.GetDeviceSelector()), timeoutMs)) list.Add(new Device(d.Id, d.Name));
            return list;
        }

        /// <summary>True when TryCreateFromId gives an object for this id (it is disposed at once; nothing is started or opened).</summary>
        internal static bool CanCreateForTest(string id)
        {
            ApcConnection c = null;
            try { c = ApcConnection.TryCreateFromId(id); return c != null; }
            catch (Exception) { return false; }
            finally { if (c != null) { try { c.Dispose(); } catch (Exception) { } } }
        }

        /// <summary>User action (UI thread): enable the device and open the connection.</summary>
        public static void Open(string id, string name)
        {
            Close();
            if (string.IsNullOrEmpty(id)) return;
            connName = name ?? "";
            if (SoundModule.SafeMode) { SetPhase(Phase.Failed, "safe mode"); return; }
            ApcConnection c;
            try { c = ApcConnection.TryCreateFromId(id); }
            catch (Exception ex) { SetPhase(Phase.Failed, ex.Message); return; }
            if (c == null) { SetPhase(Phase.Failed, L.T("this device cannot send audio to the PC")); return; }
            int gen = ++generation;
            conn = c;
            stateHandler = delegate(ApcConnection sender, object args) { SoundModule.Post(delegate { OnStateChanged(sender, gen); }); };
            c.StateChanged += stateHandler;
            SetPhase(Phase.Connecting, "");
            try
            {
                // StartAsync makes the PC available to the phone; OpenAsync then connects to it.
                WinRt.ThenAction(c.StartAsync(),
                    delegate { SoundModule.Post(delegate { if (gen == generation && conn == c) OpenStarted(c, gen); }); },
                    delegate(Exception ex) { SoundModule.Post(delegate { if (gen == generation) Failed(ex.Message, true); }); });
            }
            catch (Exception ex) { Failed(ex.Message, true); }
        }

        static void OpenStarted(ApcConnection c, int gen)
        {
            try
            {
                WinRt.Then(c.OpenAsync(),
                    delegate(ApcOpenResult r)
                    {
                        ApcOpenStatus st = r.Status;
                        string err = r.ExtendedError == null ? "" : r.ExtendedError.Message;
                        SoundModule.Post(delegate
                        {
                            if (gen != generation || conn != c) return;
                            if (st == ApcOpenStatus.Success) { SetPhase(Phase.Connected, ""); return; }
                            string why = st == ApcOpenStatus.RequestTimedOut ? L.T("the phone did not answer - is Bluetooth on and the phone nearby?")
                                : st == ApcOpenStatus.DeniedBySystem ? L.T("Windows refused the connection") : (err.Length > 0 ? err : L.T("unknown error"));
                            Failed(why, st == ApcOpenStatus.DeniedBySystem);
                        });
                    },
                    delegate(Exception ex) { SoundModule.Post(delegate { if (gen == generation) Failed(ex.Message, true); }); });
            }
            catch (Exception ex) { Failed(ex.Message, true); }
        }

        // Open failed: with "reconnect automatically" the started connection stays ready, so the phone can
        // connect by itself later (Windows raises StateChanged); otherwise it is released at once.
        static void Failed(string why, bool hard)
        {
            if (!hard && SoundModule.Settings != null && SoundModule.Settings.ReceiverAuto && conn != null) { SetPhase(Phase.Waiting, why); return; }
            ReleaseOwn();
            SetPhase(Phase.Failed, why);
        }

        static void OnStateChanged(ApcConnection sender, int gen)
        {
            if (gen != generation || sender != conn) return;
            ApcState st;
            try { st = sender.State; } catch (Exception) { return; }
            if (st == ApcState.Opened) { SetPhase(Phase.Connected, ""); return; }
            // closed: the phone disconnected or went out of range
            if (phase == Phase.Connecting) return; // OpenAsync still decides
            if (SoundModule.Settings != null && SoundModule.Settings.ReceiverAuto) SetPhase(Phase.Waiting, "");
            else { ReleaseOwn(); SetPhase(Phase.Idle, ""); }
        }

        /// <summary>User action / exit: releases BatteryDock's own connection only.</summary>
        public static void Close()
        {
            bool had = conn != null;
            ReleaseOwn();
            if (had || phase != Phase.Idle) SetPhase(Phase.Idle, "");
        }

        static void ReleaseOwn()
        {
            ApcConnection c = conn;
            conn = null;
            generation++;
            if (c == null) return;
            try { if (stateHandler != null) c.StateChanged -= stateHandler; } catch (Exception) { }
            stateHandler = null;
            try { c.Dispose(); } catch (Exception) { }
        }

        static void SetPhase(Phase p, string err)
        {
            phase = p; error = err ?? "";
            SoundModule.Log("bt receiver: " + p + (error.Length > 0 ? " (" + error + ")" : "") + (connName.Length > 0 ? " - " + connName : ""));
            if (Changed != null) Changed(null, EventArgs.Empty);
        }

        /// <summary>Start-up: "reconnect automatically" re-enables the saved device (UI thread).</summary>
        internal static void AutoStart()
        {
            SoundSettings s = SoundModule.Settings;
            if (s == null || !s.ReceiverAuto || string.IsNullOrEmpty(s.ReceiverId) || SoundModule.SafeMode || !Supported) return;
            Open(s.ReceiverId, s.ReceiverName);
        }

        public static string StatusText()
        {
            switch (phase)
            {
                case Phase.Connecting: return L.F("Connecting to {0}...", connName);
                case Phase.Connected: return L.F("Connected to {0}", connName);
                case Phase.Waiting: return L.F("Ready - {0} can connect to this PC", connName);
                case Phase.Failed: return L.F("Could not connect: {0}", error);
                default: return L.T("Not connected");
            }
        }

        public static string Describe()
        {
            return "bt receiver: supported " + Supported + ", state " + phase + (connName.Length > 0 ? ", device '" + connName + "'" : "") +
                   ", reconnect automatically " + (SoundModule.Settings != null && SoundModule.Settings.ReceiverAuto) + (error.Length > 0 ? ", last error: " + error : "");
        }
    }

    public sealed class MediaItem
    {
        internal GsmtcSession Session;
        internal global::Windows.Foundation.TypedEventHandler<GsmtcSession, global::Windows.Media.Control.MediaPropertiesChangedEventArgs> hProps;
        internal global::Windows.Foundation.TypedEventHandler<GsmtcSession, global::Windows.Media.Control.PlaybackInfoChangedEventArgs> hPlay;
        internal global::Windows.Foundation.TypedEventHandler<GsmtcSession, global::Windows.Media.Control.TimelinePropertiesChangedEventArgs> hTime;
        internal string ArtKey;

        public string AppId = "";
        public string AppName = "";
        public string Title = "";
        public string Artist = "";
        public string Album = "";
        public GsmtcStatus Status = GsmtcStatus.Closed;
        public bool CanPlay, CanPause, CanToggle, CanNext, CanPrev, CanSeek;
        public TimeSpan Position, StartTime, EndTime;
        public DateTimeOffset Updated;
        public Bitmap Art;
        /// <summary>Icon of the app that owns the session (shared cache bitmap - do not dispose).</summary>
        public Bitmap AppIcon;

        public bool IsPlaying { get { return Status == GsmtcStatus.Playing; } }
        public TimeSpan Duration { get { return EndTime - StartTime; } }

        /// <summary>Position extrapolated from the last timeline update while playing.</summary>
        public TimeSpan LivePosition
        {
            get
            {
                TimeSpan p = Position - StartTime;
                if (IsPlaying && Updated.Year > 2000) p += DateTimeOffset.Now - Updated;
                if (p < TimeSpan.Zero) p = TimeSpan.Zero;
                if (Duration > TimeSpan.Zero && p > Duration) p = Duration;
                return p;
            }
        }

        public string Display { get { return string.IsNullOrEmpty(Artist) ? Title : Title + " - " + Artist; } }

        internal void ReadPlayback()
        {
            try
            {
                var pi = Session.GetPlaybackInfo();
                Status = pi.PlaybackStatus;
                var c = pi.Controls;
                CanPlay = c.IsPlayEnabled; CanPause = c.IsPauseEnabled; CanToggle = c.IsPlayPauseToggleEnabled;
                CanNext = c.IsNextEnabled; CanPrev = c.IsPreviousEnabled; CanSeek = c.IsPlaybackPositionEnabled;
            }
            catch (Exception ex) { SoundModule.Log("playback info: " + ex.Message); }
        }

        internal void ReadTimeline()
        {
            try
            {
                var t = Session.GetTimelineProperties();
                Position = t.Position; StartTime = t.StartTime; EndTime = t.EndTime; Updated = t.LastUpdatedTime;
            }
            catch (Exception ex) { SoundModule.Log("timeline: " + ex.Message); }
        }

        internal void SetArt(Bitmap b)
        {
            if (Art != null && !ReferenceEquals(Art, b)) Art.Dispose();
            Art = b;
        }

        public static string FriendlyApp(string aumid)
        {
            if (string.IsNullOrEmpty(aumid)) return "Media";
            string a = aumid.ToLowerInvariant();
            if (a.Contains("spotify")) return "Spotify";
            if (a.Contains("zunemusic")) return "Media Player";
            if (a.Contains("zunevideo")) return "Movies & TV";
            if (a.StartsWith("msedge") || a.Contains("microsoftedge")) return "Microsoft Edge";
            if (a.StartsWith("chrome")) return "Google Chrome";
            if (a.StartsWith("firefox") || a == "308046b0af4a39cb") return "Firefox";
            if (a.StartsWith("discord")) return "Discord";
            if (a.StartsWith("vlc")) return "VLC";
            string s = aumid;
            int bang = s.IndexOf('!');
            if (bang > 0) s = s.Substring(0, bang);
            int us = s.IndexOf('_');
            if (us > 0) s = s.Substring(0, us);
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4);
            int dot = s.LastIndexOf('.');
            if (dot >= 0 && dot < s.Length - 1) s = s.Substring(dot + 1);
            return s.Length == 0 ? "Media" : char.ToUpperInvariant(s[0]) + s.Substring(1);
        }
    }

    /// <summary>App icons for media sessions: AUMID -> exe -> running process path (Toolhelp, no handle for
    /// protected games) -> PrivateExtractIcons at the wanted size. Cached per AUMID, UI thread only.</summary>
    internal static class AppIcons
    {
        static readonly Dictionary<string, Bitmap> cache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        public const int Size = 64;

        public static Bitmap Get(string aumid)
        {
            if (string.IsNullOrEmpty(aumid)) return null;
            Bitmap b;
            if (cache.TryGetValue(aumid, out b)) return b;
            b = null;
            try
            {
                string exe = ExeFromAumid(aumid);
                if (exe != null)
                    foreach (KeyValuePair<uint, string> kv in ProcessSnapshot.Take())
                    {
                        if (!string.Equals(kv.Value, exe, StringComparison.OrdinalIgnoreCase)) continue;
                        string path = ProcessSnapshot.ImagePath(kv.Key, kv.Value);
                        if (path == null) continue;
                        b = Extract(path, Size);
                        if (b != null) break;
                    }
            }
            catch (Exception ex) { SoundModule.Log("app icon: " + ex.Message); }
            cache[aumid] = b; // also caches "no icon" (null) so we do not retry on every event
            return b;
        }

        internal static string ExeFromAumid(string aumid)
        {
            string a = aumid.Trim();
            if (a.IndexOf('!') >= 0) return null; // packaged (Store) app - no exe lookup, album art is used
            int slash = a.LastIndexOfAny(new[] { '\\', '/' });
            if (slash >= 0) a = a.Substring(slash + 1);
            switch (a.ToLowerInvariant())
            {
                case "chrome": return "chrome.exe";
                case "msedge": return "msedge.exe";
                case "308046b0af4a39cb": case "firefox": return "firefox.exe";
                case "brave": return "brave.exe";
                case "opera": return "opera.exe";
            }
            return a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? a : a + ".exe";
        }

        internal static Bitmap Extract(string path, int size)
        {
            var handles = new IntPtr[1];
            var ids = new int[1];
            uint got = Native.PrivateExtractIcons(path, 0, size, size, handles, ids, 1, 0);
            if (got == 0 || got == 0xFFFFFFFF || handles[0] == IntPtr.Zero) return Draw.IconBitmap(path, size);
            try
            {
                using (Icon ic = Icon.FromHandle(handles[0]))
                using (Bitmap raw = ic.ToBitmap())
                {
                    var b = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
                    using (Graphics g = Graphics.FromImage(b)) g.DrawImage(raw, 0, 0, size, size);
                    return b;
                }
            }
            finally { Native.DestroyIcon(handles[0]); }
        }

        public static void Clear()
        {
            foreach (Bitmap b in cache.Values) if (b != null) b.Dispose();
            cache.Clear();
        }
    }

    /// <summary>Global media sessions (Spotify, browsers, ...). Fully event driven; all members on the UI thread.</summary>
    public sealed class MediaHub : IDisposable
    {
        readonly Control sync;
        GsmtcManager mgr;
        global::Windows.Foundation.TypedEventHandler<GsmtcManager, global::Windows.Media.Control.SessionsChangedEventArgs> hSessions;
        global::Windows.Foundation.TypedEventHandler<GsmtcManager, global::Windows.Media.Control.CurrentSessionChangedEventArgs> hCurrent;
        List<MediaItem> items = new List<MediaItem>();
        bool disposed;
        public string PinnedAppId = "";
        public string Error;
        public event EventHandler Changed;

        public MediaHub(Control sync) { this.sync = sync; }

        public IList<MediaItem> Items { get { return items.AsReadOnly(); } }
        public bool Ready { get { return mgr != null; } }

        void Post(Action a)
        {
            if (disposed || sync == null) return;
            try { if (sync.IsHandleCreated && !sync.IsDisposed) sync.BeginInvoke(a); }
            catch (InvalidOperationException) { } // includes ObjectDisposedException
        }

        void Raise() { if (!disposed && Changed != null) Changed(this, EventArgs.Empty); }

        public void Start()
        {
            try
            {
                WinRt.Then(GsmtcManager.RequestAsync(),
                    delegate(GsmtcManager m) { Post(delegate { OnManager(m); }); },
                    delegate(Exception ex) { Post(delegate { Error = ex.Message; Raise(); }); });
            }
            catch (Exception ex) { Error = "Media sessions unavailable: " + ex.Message; SoundModule.Log(Error); }
        }

        void OnManager(GsmtcManager m)
        {
            if (disposed) return;
            mgr = m;
            hSessions = delegate { Post(Rebuild); };
            hCurrent = delegate { Post(Raise); };
            mgr.SessionsChanged += hSessions;
            mgr.CurrentSessionChanged += hCurrent;
            Rebuild();
        }

        void Rebuild()
        {
            if (disposed || mgr == null) return;
            var next = new List<MediaItem>();
            try
            {
                foreach (GsmtcSession s in mgr.GetSessions())
                {
                    MediaItem it = null;
                    foreach (MediaItem old in items) if (ReferenceEquals(old.Session, s)) { it = old; break; }
                    if (it == null)
                    {
                        it = new MediaItem();
                        it.Session = s;
                        it.AppId = s.SourceAppUserModelId ?? "";
                        it.AppName = MediaItem.FriendlyApp(it.AppId);
                        it.AppIcon = AppIcons.Get(it.AppId);
                        Subscribe(it);
                        RefreshProps(it);
                    }
                    it.ReadPlayback();
                    it.ReadTimeline();
                    next.Add(it);
                }
            }
            catch (Exception ex) { SoundModule.Log("media sessions: " + ex.Message); }
            foreach (MediaItem old in items) if (!next.Contains(old)) { Unsubscribe(old); old.SetArt(null); }
            items = next;
            Raise();
        }

        void Subscribe(MediaItem it)
        {
            it.hProps = delegate { Post(delegate { if (items.Contains(it)) RefreshProps(it); }); };
            it.hPlay = delegate { Post(delegate { it.ReadPlayback(); it.ReadTimeline(); Raise(); }); };
            it.hTime = delegate { Post(delegate { it.ReadTimeline(); Raise(); }); };
            try
            {
                it.Session.MediaPropertiesChanged += it.hProps;
                it.Session.PlaybackInfoChanged += it.hPlay;
                it.Session.TimelinePropertiesChanged += it.hTime;
            }
            catch (Exception ex) { SoundModule.Log("media subscribe: " + ex.Message); }
        }

        void Unsubscribe(MediaItem it)
        {
            try
            {
                if (it.hProps != null) it.Session.MediaPropertiesChanged -= it.hProps;
                if (it.hPlay != null) it.Session.PlaybackInfoChanged -= it.hPlay;
                if (it.hTime != null) it.Session.TimelinePropertiesChanged -= it.hTime;
            }
            catch { }
            it.hProps = null; it.hPlay = null; it.hTime = null;
        }

        void RefreshProps(MediaItem it)
        {
            try
            {
                WinRt.Then(it.Session.TryGetMediaPropertiesAsync(),
                    delegate(GsmtcProps p) { Post(delegate { ApplyProps(it, p); }); },
                    null);
            }
            catch (Exception ex) { SoundModule.Log("media props: " + ex.Message); }
        }

        void ApplyProps(MediaItem it, GsmtcProps p)
        {
            if (disposed || p == null) return;
            it.Title = p.Title ?? "";
            it.Artist = p.Artist ?? "";
            it.Album = p.AlbumTitle ?? "";
            string key = it.Title + "\n" + it.Artist + "\n" + it.Album;
            if (key != it.ArtKey)
            {
                it.ArtKey = key;
                LoadArt(it, p.Thumbnail, key);
            }
            Raise();
        }

        void LoadArt(MediaItem it, global::Windows.Storage.Streams.IRandomAccessStreamReference thumb, string key)
        {
            if (thumb == null) { it.SetArt(null); return; }
            try
            {
                WinRt.Then(thumb.OpenReadAsync(), delegate(global::Windows.Storage.Streams.IRandomAccessStreamWithContentType stream)
                {
                    byte[] bytes = ReadAll(stream);
                    Bitmap bmp = DecodeScaled(bytes, 128);
                    Post(delegate
                    {
                        if (!disposed && it.ArtKey == key && items.Contains(it)) { it.SetArt(bmp); Raise(); }
                        else if (bmp != null) bmp.Dispose();
                    });
                }, null);
            }
            catch (Exception ex) { SoundModule.Log("album art: " + ex.Message); }
        }

        /// <summary>Reads a WinRT stream fully (runs on a thread-pool thread).</summary>
        internal static byte[] ReadAll(global::Windows.Storage.Streams.IRandomAccessStreamWithContentType stream)
        {
            if (stream == null) return null;
            try
            {
                ulong size = stream.Size;
                if (size == 0 || size > 16 * 1024 * 1024) return null;
                using (var reader = new global::Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
                {
                    uint n = WinRt.Wait(reader.LoadAsync((uint)size), 5000);
                    var bytes = new byte[n];
                    reader.ReadBytes(bytes);
                    return bytes;
                }
            }
            catch (Exception ex) { SoundModule.Log("read art: " + ex.Message); return null; }
            finally { try { stream.Dispose(); } catch { } }
        }

        internal static Bitmap DecodeScaled(byte[] bytes, int max)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                using (var ms = new MemoryStream(bytes))
                using (Image src = Image.FromStream(ms))
                {
                    float k = Math.Min(1f, (float)max / Math.Max(src.Width, src.Height));
                    int w = Math.Max(1, (int)(src.Width * k)), h = Math.Max(1, (int)(src.Height * k));
                    var b = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                    using (Graphics g = Graphics.FromImage(b))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(src, 0, 0, w, h);
                    }
                    return b;
                }
            }
            catch { return null; }
        }

        /// <summary>Pinned app &gt; a playing session (GSMTC current preferred) &gt; GSMTC current &gt; first.</summary>
        public MediaItem Current
        {
            get
            {
                if (items.Count == 0) return null;
                if (!string.IsNullOrEmpty(PinnedAppId))
                    foreach (MediaItem it in items) if (it.AppId == PinnedAppId) return it;
                MediaItem cur = null;
                try
                {
                    GsmtcSession cs = mgr == null ? null : mgr.GetCurrentSession();
                    if (cs != null) foreach (MediaItem it in items) if (ReferenceEquals(it.Session, cs)) { cur = it; break; }
                }
                catch { }
                if (cur != null && cur.IsPlaying) return cur;
                foreach (MediaItem it in items) if (it.IsPlaying) return it;
                return cur ?? items[0];
            }
        }

        public bool AnyPlaying { get { foreach (MediaItem it in items) if (it.IsPlaying) return true; return false; } }

        static void Fire(global::Windows.Foundation.IAsyncOperation<bool> op)
        {
            WinRt.Then(op, null, delegate(Exception ex) { SoundModule.Log("media command: " + ex.Message); });
        }

        public void PlayPause(MediaItem it)
        {
            if (SoundModule.SafeMode || it == null) return;
            try { Fire(it.Session.TryTogglePlayPauseAsync()); } catch (Exception ex) { SoundModule.Log(ex.Message); }
        }

        public void Next(MediaItem it)
        {
            if (SoundModule.SafeMode || it == null) return;
            try { Fire(it.Session.TrySkipNextAsync()); } catch (Exception ex) { SoundModule.Log(ex.Message); }
        }

        public void Previous(MediaItem it)
        {
            if (SoundModule.SafeMode || it == null) return;
            try { Fire(it.Session.TrySkipPreviousAsync()); } catch (Exception ex) { SoundModule.Log(ex.Message); }
        }

        public void Seek(MediaItem it, TimeSpan pos)
        {
            if (SoundModule.SafeMode || it == null || !it.CanSeek) return;
            try { Fire(it.Session.TryChangePlaybackPositionAsync((it.StartTime + pos).Ticks)); } catch (Exception ex) { SoundModule.Log(ex.Message); }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (MediaItem it in items) { Unsubscribe(it); it.SetArt(null); it.AppIcon = null; }
            items.Clear();
            AppIcons.Clear();
            if (mgr != null)
            {
                try { if (hSessions != null) mgr.SessionsChanged -= hSessions; if (hCurrent != null) mgr.CurrentSessionChanged -= hCurrent; } catch { }
                mgr = null;
            }
        }
    }

    // =====================================================================================
    //  System watcher: shell hook (window create/destroy), appbar fullscreen notifications,
    //  taskbar restarts, theme changes. One hidden top-level window, purely event driven.
    // =====================================================================================
    internal sealed class ShellWatcher : NativeWindow, IDisposable
    {
        readonly int shellMsg, taskbarCreatedMsg, appbarMsg;
        bool appbar, shellHook;
        public bool Fullscreen { get; private set; }
        public event Action<IntPtr> WindowCreated, WindowDestroyed;
        public event EventHandler TaskbarChanged, ThemeChanged, FullscreenChanged;

        public ShellWatcher()
        {
            var cp = new CreateParams();
            cp.Caption = "BDSoundShellWatcher";
            cp.Style = Native.WS_POPUP;
            cp.ExStyle = Native.WS_EX_TOOLWINDOW;
            cp.X = -32000; cp.Y = -32000; cp.Width = 1; cp.Height = 1;
            CreateHandle(cp);
            shellMsg = Native.RegisterWindowMessage("SHELLHOOK");
            taskbarCreatedMsg = Native.RegisterWindowMessage("TaskbarCreated");
            appbarMsg = Native.RegisterWindowMessage("BDSoundAppBarNotify");
            shellHook = Native.RegisterShellHookWindow(Handle);
            RegisterAppBar();
            int state;
            if (Native.SHQueryUserNotificationState(out state) == 0) Fullscreen = state == 2 || state == 3; // BUSY / D3D full screen
        }

        public bool ShellHookActive { get { return shellHook; } }

        void RegisterAppBar()
        {
            var abd = new APPBARDATA();
            abd.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
            abd.hWnd = Handle;
            abd.uCallbackMessage = appbarMsg;
            appbar = Native.SHAppBarMessage(0 /*ABM_NEW*/, ref abd) != IntPtr.Zero; // notification only, no ABM_SETPOS
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == shellMsg && shellMsg != 0)
            {
                int code = (int)(m.WParam.ToInt64() & 0x7FFF);
                if (code == 1 && WindowCreated != null) WindowCreated(m.LParam);
                else if (code == 2 && WindowDestroyed != null) WindowDestroyed(m.LParam);
            }
            else if (m.Msg == appbarMsg && appbarMsg != 0)
            {
                int n = (int)m.WParam.ToInt64();
                if (n == 2) // ABN_FULLSCREENAPP
                {
                    bool f = m.LParam != IntPtr.Zero;
                    if (f != Fullscreen) { Fullscreen = f; if (FullscreenChanged != null) FullscreenChanged(this, EventArgs.Empty); }
                }
                else if (n == 0 || n == 1) { if (TaskbarChanged != null) TaskbarChanged(this, EventArgs.Empty); } // STATECHANGE / POSCHANGED
            }
            else if (m.Msg == taskbarCreatedMsg && taskbarCreatedMsg != 0)
            {
                RegisterAppBar();
                if (TaskbarChanged != null) TaskbarChanged(this, EventArgs.Empty);
            }
            else if (m.Msg == 0x001A) // WM_SETTINGCHANGE
            {
                string area = m.LParam != IntPtr.Zero ? Marshal.PtrToStringUni(m.LParam) : null;
                if (area == "ImmersiveColorSet" && ThemeChanged != null) ThemeChanged(this, EventArgs.Empty);
                if ((area == "TraySettings" || area == null) && TaskbarChanged != null) TaskbarChanged(this, EventArgs.Empty);
            }
            else if (m.Msg == 0x007E) // WM_DISPLAYCHANGE
            {
                if (TaskbarChanged != null) TaskbarChanged(this, EventArgs.Empty);
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle == IntPtr.Zero) return;
            if (appbar)
            {
                var abd = new APPBARDATA();
                abd.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
                abd.hWnd = Handle;
                Native.SHAppBarMessage(1 /*ABM_REMOVE*/, ref abd);
                appbar = false;
            }
            if (shellHook) { Native.DeregisterShellHookWindow(Handle); shellHook = false; }
            DestroyHandle();
        }
    }

    /// <summary>Low-level mouse hook on its own high-priority thread: wheel over the taskbar = volume.
    /// The callback does nothing but a class-name check for wheel messages, so input never lags.</summary>
    internal sealed class WheelHook : IDisposable
    {
        Thread thread;
        uint threadId;
        IntPtr hook;
        LowLevelHookProc proc;
        IntPtr widgetHwnd;
        IntPtr lastRoot;
        bool lastWasTaskbar;
        readonly ManualResetEvent started = new ManualResetEvent(false);

        public void Start(IntPtr widget)
        {
            widgetHwnd = widget;
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.Highest;
            thread.Name = "BDSound wheel hook";
            thread.Start();
            started.WaitOne(2000);
        }

        void Run()
        {
            threadId = Native.GetCurrentThreadId();
            proc = Callback;
            hook = Native.SetWindowsHookEx(14 /*WH_MOUSE_LL*/, proc, Native.GetModuleHandle(null), 0);
            started.Set();
            if (hook == IntPtr.Zero) { SoundModule.Log("wheel hook failed: " + Marshal.GetLastWin32Error()); return; }
            NMSG msg;
            while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0) { }
            Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }

        IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && wParam.ToInt64() == 0x020A /*WM_MOUSEWHEEL*/)
            {
                var info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                IntPtr root = Native.GetAncestor(Native.WindowFromPoint(info.pt), 2 /*GA_ROOT*/);
                bool hit;
                if (root == lastRoot) hit = lastWasTaskbar;
                else
                {
                    hit = root == widgetHwnd || Native.IsTaskbarClass(Native.ClassOf(root));
                    lastRoot = root;
                    lastWasTaskbar = hit;
                }
                if (hit && root != IntPtr.Zero)
                {
                    int delta = (short)((info.mouseData >> 16) & 0xFFFF);
                    SoundModule.Post(delegate { SoundModule.OnWheel(delta); });
                    return new IntPtr(1);
                }
            }
            return Native.CallNextHookEx(hook, code, wParam, lParam);
        }

        public void Dispose()
        {
            if (thread == null) return;
            if (threadId != 0) Native.PostThreadMessage(threadId, 0x0012 /*WM_QUIT*/, IntPtr.Zero, IntPtr.Zero);
            thread.Join(1500);
            thread = null;
            started.Close();
        }
    }

    // =====================================================================================
    //  Taskbar geometry (Win32 + a tiny UI Automation client for the Start button)
    // =====================================================================================
    [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
    internal class CUIAutomationCo { }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationCondition { }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationElement
    {
        void SetFocus_();
        void GetRuntimeId_();
        [PreserveSig] int FindFirst(int scope, IUIAutomationCondition condition, out IUIAutomationElement found);
        void FindAll_();
        void FindFirstBuildCache_();
        void FindAllBuildCache_();
        void BuildUpdatedCache_();
        [PreserveSig] int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object value);
    }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomation
    {
        void CompareElements_();
        void CompareRuntimeIds_();
        void GetRootElement_();
        [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement element);
        void ElementFromPoint_();
        void GetFocusedElement_();
        void GetRootElementBuildCache_();
        void ElementFromHandleBuildCache_();
        void ElementFromPointBuildCache_();
        void GetFocusedElementBuildCache_();
        void CreateTreeWalker_();
        void get_ControlViewWalker_();
        void get_ContentViewWalker_();
        void get_RawViewWalker_();
        void get_RawViewCondition_();
        void get_ControlViewCondition_();
        void get_ContentViewCondition_();
        void CreateCacheRequest_();
        void CreateTrueCondition_();
        void CreateFalseCondition_();
        [PreserveSig] int CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, out IUIAutomationCondition condition);
    }

    /// <summary>Taskbar geometry shared with the host (battery capsule): taskbar per monitor, alignment,
    /// tray area and the Start / Widgets buttons (UI Automation, read-only).</summary>
    public static class TaskbarLayout
    {
        public static IntPtr FindTaskbar(int monitorSetting)
        {
            IntPtr primary = Native.FindWindow("Shell_TrayWnd", null);
            Screen[] all = Screen.AllScreens;
            if (monitorSetting <= 0 || monitorSetting > all.Length || all[monitorSetting - 1].Primary) return primary;
            Screen want = all[monitorSetting - 1];
            IntPtr h = IntPtr.Zero;
            while ((h = Native.FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
                if (Screen.FromHandle(h).DeviceName == want.DeviceName) return h;
            return primary;
        }

        /// <summary>Taskbar of the monitor that contains the point.</summary>
        public static IntPtr FindTaskbarAt(Point p)
        {
            Screen want = Screen.FromPoint(p);
            if (want.Primary) return Native.FindWindow("Shell_TrayWnd", null);
            IntPtr h = IntPtr.Zero;
            while ((h = Native.FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
                if (Screen.FromHandle(h).DeviceName == want.DeviceName) return h;
            return Native.FindWindow("Shell_TrayWnd", null);
        }

        public static Rectangle RectOf(IntPtr h)
        {
            RECT r;
            return h != IntPtr.Zero && Native.GetWindowRect(h, out r) ? r.ToRectangle() : Rectangle.Empty;
        }

        public static bool CenterAligned()
        {
            return Native.ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAl", 1) != 0;
        }

        public static Rectangle TrayRect(IntPtr taskbar)
        {
            IntPtr t = Native.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            Rectangle r = RectOf(t);
            return r.Width > 0 ? r : Rectangle.Empty;
        }

        static IUIAutomation uia;
        static readonly object uiaLock = new object();

        /// <summary>Screen rect of the Start button (AutomationId "StartButton"); Rectangle.Empty if not found.
        /// Call on a background thread (it is a cross-process UI Automation query, ~10-30 ms).</summary>
        public static Rectangle FindStartButton(IntPtr taskbar)
        {
            Rectangle start, widgets;
            FindButtons(taskbar, out start, out widgets);
            return start;
        }

        /// <summary>Start and Widgets button rects in one UI Automation session (read-only).</summary>
        public static void FindButtons(IntPtr taskbar, out Rectangle start, out Rectangle widgets)
        {
            start = Rectangle.Empty;
            widgets = Rectangle.Empty;
            if (taskbar == IntPtr.Zero) return;
            lock (uiaLock)
            {
                IUIAutomationElement root = null;
                try
                {
                    if (uia == null) uia = (IUIAutomation)new CUIAutomationCo();
                    if (uia.ElementFromHandle(taskbar, out root) != 0 || root == null) return;
                    start = FindById(root, "StartButton");
                    widgets = FindById(root, "WidgetsButton");
                }
                catch (Exception ex) { SoundModule.Log("UIA taskbar buttons: " + ex.Message); }
                finally { Com.Release(root); }
            }
        }

        static Rectangle FindById(IUIAutomationElement root, string automationId)
        {
            IUIAutomationElement found = null;
            IUIAutomationCondition cond = null;
            try
            {
                if (uia.CreatePropertyCondition(30011 /*AutomationId*/, automationId, out cond) != 0 || cond == null) return Rectangle.Empty;
                if (root.FindFirst(4 /*TreeScope_Descendants*/, cond, out found) != 0 || found == null) return Rectangle.Empty;
                object v;
                if (found.GetCurrentPropertyValue(30001 /*BoundingRectangle*/, out v) != 0) return Rectangle.Empty;
                var d = v as double[];
                if (d == null || d.Length < 4 || d[2] <= 0) return Rectangle.Empty;
                return new Rectangle((int)d[0], (int)d[1], (int)d[2], (int)d[3]);
            }
            finally { Com.Release(found); Com.Release(cond); }
        }
    }

    // =====================================================================================
    //  Theme + drawing helpers
    // =====================================================================================
    public sealed class SoundTheme
    {
        public bool Dark;
        public Color Back, Card, Fore, Sub, Accent, Border, Hover, Track;

        public static SoundTheme ForPanel(SoundSettings s) { return Create(s == null ? "System" : s.Theme, false); }
        public static SoundTheme ForTaskbar(SoundSettings s) { return Create(s == null ? "System" : s.Theme, true); }

        public static SoundTheme Create(string mode, bool taskbar)
        {
            bool dark;
            if (mode == "Dark") dark = true;
            else if (mode == "Light") dark = false;
            else dark = Native.ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                taskbar ? "SystemUsesLightTheme" : "AppsUseLightTheme", 1) == 0;
            var t = new SoundTheme();
            t.Dark = dark;
            t.Accent = AccentColor();
            if (dark)
            {
                t.Back = Color.FromArgb(32, 32, 32); t.Card = Color.FromArgb(43, 43, 43); t.Fore = Color.FromArgb(243, 243, 243);
                t.Sub = Color.FromArgb(170, 170, 170); t.Border = Color.FromArgb(60, 60, 60); t.Hover = Color.FromArgb(58, 58, 58);
                t.Track = Color.FromArgb(80, 80, 80);
            }
            else
            {
                t.Back = Color.FromArgb(243, 243, 243); t.Card = Color.FromArgb(255, 255, 255); t.Fore = Color.FromArgb(27, 27, 27);
                t.Sub = Color.FromArgb(96, 96, 96); t.Border = Color.FromArgb(214, 214, 214); t.Hover = Color.FromArgb(229, 229, 229);
                t.Track = Color.FromArgb(196, 196, 196);
            }
            return t;
        }

        public static Color AccentColor()
        {
            uint v = Native.ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\DWM", "AccentColor", 0);
            if (v == 0) return Color.FromArgb(0, 120, 212);
            return Color.FromArgb(255, (int)(v & 0xFF), (int)((v >> 8) & 0xFF), (int)((v >> 16) & 0xFF));
        }
    }

    public enum Glyph { None, Play, Pause, Prev, Next, Speaker, Muted, Pin, Pinned, Up, Down, Mic, Music, Mixer, Gear, Folder, Refresh, Check }

    internal static class Draw
    {
        public static GraphicsPath Round(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0.5f) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static Color ArtGlowColor(Bitmap art, Color fallback)
        {
            if (art == null || art.Width <= 0 || art.Height <= 0) return fallback;
            try
            {
                long r = 0, gr = 0, b = 0, count = 0;
                int stepX = Math.Max(1, art.Width / 8), stepY = Math.Max(1, art.Height / 8);
                for (int y = 0; y < art.Height; y += stepY)
                    for (int x = 0; x < art.Width; x += stepX)
                    {
                        Color px = art.GetPixel(x, y);
                        int w = 1 + (Math.Max(px.R, Math.Max(px.G, px.B)) - Math.Min(px.R, Math.Min(px.G, px.B))) / 16;
                        r += px.R * w; gr += px.G * w; b += px.B * w; count += w;
                    }
                if (count <= 0) return fallback;
                return Color.FromArgb(255, (int)(r / count), (int)(gr / count), (int)(b / count));
            }
            catch (Exception) { return fallback; }
        }

        public static Bitmap CaptureBackdrop(Rectangle screenRect, float scale, int blurRadius, bool dark, IntPtr hideHwnd)
        {
            if (screenRect.Width <= 0 || screenRect.Height <= 0) return null;
            Bitmap bmp = null;
            bool hid = false;
            try
            {
                if (hideHwnd != IntPtr.Zero && Native.IsWindowVisible(hideHwnd))
                {
                    Native.ShowWindow(hideHwnd, 0);
                    hid = true;
                    Native.DwmFlush();
                }
                bmp = new Bitmap(screenRect.Width, screenRect.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(screenRect.Left, screenRect.Top, 0, 0, screenRect.Size, CopyPixelOperation.SourceCopy);
                int r = (int)Math.Round(blurRadius * scale);
                if (r > 0) Blur(bmp, r, 2);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    var full = new RectangleF(0, 0, bmp.Width, bmp.Height);
                    using (var tint = new LinearGradientBrush(GPad(full),
                        dark ? GC(68, 24, 30, 42) : GC(135, 244, 247, 252),
                        dark ? GC(92, 14, 18, 28) : GC(160, 226, 234, 246), LinearGradientMode.Vertical))
                        g.FillRectangle(tint, full);
                    using (LinearGradientBrush sheen = GVertical(full,
                        dark ? new[] { GW(42), GW(14), GW(4), GW(20) } : new[] { GW(95), GW(25), GW(5), GW(42) },
                        new[] { 0f, 0.35f, 0.72f, 1f }))
                        g.FillRectangle(sheen, full);
                }
                Bitmap result = bmp;
                bmp = null;
                return result;
            }
            catch (Exception) { return null; }
            finally
            {
                if (bmp != null) bmp.Dispose();
                if (hid) Native.ShowWindow(hideHwnd, 4);
            }
        }

        public static void Blur(Bitmap bitmap, int radius, int passes)
        {
            if (bitmap == null || radius <= 0 || passes <= 0) return;
            var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            BitmapData data = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int stride = data.Stride, bytes = Math.Abs(stride) * bitmap.Height;
                var pixels = new byte[bytes];
                var temp = new byte[bytes];
                Marshal.Copy(data.Scan0, pixels, 0, bytes);
                for (int i = 0; i < passes; i++)
                {
                    BlurLine(pixels, temp, bitmap.Width, bitmap.Height, stride, radius, true);
                    BlurLine(temp, pixels, bitmap.Width, bitmap.Height, stride, radius, false);
                }
                Marshal.Copy(pixels, 0, data.Scan0, bytes);
            }
            finally { bitmap.UnlockBits(data); }
        }

        static void BlurLine(byte[] src, byte[] dst, int width, int height, int stride, int radius, bool horizontal)
        {
            int span = radius * 2 + 1;
            int outer = horizontal ? height : width;
            int inner = horizontal ? width : height;
            for (int o = 0; o < outer; o++)
            {
                int sumB = 0, sumG = 0, sumR = 0, sumA = 0;
                for (int k = -radius; k <= radius; k++)
                {
                    int idx = Math.Max(0, Math.Min(inner - 1, k));
                    int p = horizontal ? o * stride + idx * 4 : idx * stride + o * 4;
                    sumB += src[p]; sumG += src[p + 1]; sumR += src[p + 2]; sumA += src[p + 3];
                }
                for (int i = 0; i < inner; i++)
                {
                    int p = horizontal ? o * stride + i * 4 : i * stride + o * 4;
                    dst[p] = (byte)(sumB / span); dst[p + 1] = (byte)(sumG / span);
                    dst[p + 2] = (byte)(sumR / span); dst[p + 3] = (byte)(sumA / span);
                    int add = Math.Min(inner - 1, i + radius + 1);
                    int sub = Math.Max(0, i - radius);
                    int pa = horizontal ? o * stride + add * 4 : add * stride + o * 4;
                    int ps = horizontal ? o * stride + sub * 4 : sub * stride + o * 4;
                    sumB += src[pa] - src[ps]; sumG += src[pa + 1] - src[ps + 1];
                    sumR += src[pa + 2] - src[ps + 2]; sumA += src[pa + 3] - src[ps + 3];
                }
            }
        }

        public static Point OffsetInOwner(Control ctrl, Control owner)
        {
            if (ctrl == null || owner == null || ctrl == owner) return Point.Empty;
            if (ctrl.IsHandleCreated && owner.IsHandleCreated)
                return owner.PointToClient(ctrl.PointToScreen(Point.Empty));
            int x = 0, y = 0;
            Control c = ctrl;
            while (c != null && c != owner) { x += c.Left; y += c.Top; c = c.Parent; }
            return new Point(x, y);
        }

        public static void PaintControlBackdrop(Graphics g, Control ctrl, SoundTheme t)
        {
            if (ctrl == null || ctrl.Width <= 0 || ctrl.Height <= 0) return;
            SoundPopup popup = ctrl.FindForm() as SoundPopup;
            bool dark = t != null && t.Dark;
            if (popup != null && popup.Backdrop != null)
            {
                Point off = OffsetInOwner(ctrl, popup);
                g.DrawImage(popup.Backdrop, new Rectangle(0, 0, ctrl.Width, ctrl.Height),
                    new Rectangle(off.X, off.Y, ctrl.Width, ctrl.Height), GraphicsUnit.Pixel);
            }
            else
            {
                var r = new RectangleF(0, 0, ctrl.Width, ctrl.Height);
                using (var lb = new LinearGradientBrush(GPad(r),
                    dark ? GC(255, 28, 32, 42) : GC(255, 236, 240, 248),
                    dark ? GC(255, 16, 19, 26) : GC(255, 218, 224, 235), LinearGradientMode.Vertical))
                    g.FillRectangle(lb, r);
            }
            Control p = ctrl;
            SoundPage page = ctrl as SoundPage;
            while (page == null && p != null) { p = p.Parent; page = p as SoundPage; }
            if (page != null)
            {
                Point offInPage = ctrl == page ? Point.Empty : OffsetInOwner(ctrl, page);
                page.PaintPageAccent(g, offInPage);
            }
        }

        public static void GlassCard(Graphics g, RectangleF r, float rad, bool dark, float s, bool hover)
        {
            if (r.Width < 3 || r.Height < 3) return;
            rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2f);
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int topA = dark ? (hover ? 44 : 26) : (hover ? 195 : 155);
            int botA = dark ? (hover ? 24 : 12) : (hover ? 165 : 125);
            using (GraphicsPath p = Round(r, rad))
            {
                using (var b = new LinearGradientBrush(GPad(r),
                    dark ? GW(topA) : GC(topA, 255, 255, 255),
                    dark ? GW(botA) : GC(botA, 238, 242, 248), LinearGradientMode.Vertical))
                    g.FillPath(b, p);
                using (LinearGradientBrush rim = GVertical(r,
                    dark ? new[] { GW(hover ? 105 : 78), GW(20), GW(38) } : new[] { GW(235), GW(95), GW(155) },
                    new[] { 0f, 0.55f, 1f }))
                using (var pen = new Pen(rim, Math.Max(1f, s * 0.9f)))
                    g.DrawPath(pen, p);
            }
            g.SmoothingMode = sm;
        }

        public static void GlassPillTrack(Graphics g, RectangleF r, bool dark, float s)
        {
            if (r.Width < 4 || r.Height < 4) return;
            float rad = r.Height / 2f;
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Round(r, rad))
            {
                using (var b = new SolidBrush(dark ? GW(18) : GC(110, 210, 218, 230))) g.FillPath(b, p);
                using (LinearGradientBrush rim = GVertical(r,
                    dark ? new[] { GW(46), GW(16), GW(30) } : new[] { GW(190), GW(75), GW(130) },
                    new[] { 0f, 0.5f, 1f }))
                using (var pen = new Pen(rim, Math.Max(1f, s * 0.85f)))
                    g.DrawPath(pen, p);
            }
            g.SmoothingMode = sm;
        }

        public static void FillRound(Graphics g, Color c, RectangleF r, float radius)
        {
            using (GraphicsPath p = Round(r, radius)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        public static void StrokeRound(Graphics g, Color c, float width, RectangleF r, float radius)
        {
            using (GraphicsPath p = Round(r, radius)) using (var pen = new Pen(c, width)) g.DrawPath(pen, p);
        }

        // ---- Liquid Glass (same recipe as BatteryDock.cs Glass.Paint, duplicated because this module also builds
        // alone): static alpha gradients only - soft shadow kept out from under the body, tinted body, sheen +
        // light pooled at the lower rim, a specular lens under the top edge, inner rim light, thin outer edge.
        // No blur, no screen capture, no animation.
        static Color GW(int a) { return Color.FromArgb(Math.Max(0, Math.Min(255, a)), 255, 255, 255); }
        static Color GC(int a, int r, int g, int b) { return Color.FromArgb(Math.Max(0, Math.Min(255, a)), r, g, b); }
        static RectangleF GPad(RectangleF r) { return RectangleF.Inflate(r, 0, 1f); }

        static LinearGradientBrush GVertical(RectangleF r, Color[] colors, float[] stops)
        {
            var b = new LinearGradientBrush(GPad(r), colors[0], colors[colors.Length - 1], LinearGradientMode.Vertical);
            var cb = new ColorBlend(colors.Length);
            cb.Colors = colors; cb.Positions = stops;
            b.InterpolationColors = cb;
            return b;
        }

        /// <summary>tint 0.2..2: strength of the body tint (strip ~1, cards ~1.85).</summary>
        public static void Glass(Graphics g, RectangleF r, float rad, bool dark, float s, float tint, bool shadow)
        {
            if (r.Width < 3 || r.Height < 3) return;
            tint = Math.Max(0.2f, Math.Min(2.2f, tint));
            rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2f);
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (shadow) GlassShadow(g, r, rad, dark, s);
            using (GraphicsPath body = Round(r, rad))
            {
                using (var b = new LinearGradientBrush(GPad(r),
                    dark ? GC((int)(96 * tint), 40, 44, 52) : GC((int)(150 * tint), 255, 255, 255),
                    dark ? GC((int)(132 * tint), 16, 18, 22) : GC((int)(118 * tint), 230, 234, 241), LinearGradientMode.Vertical))
                    g.FillPath(b, body);
                using (LinearGradientBrush b = GVertical(r,
                    dark ? new[] { GW(40), GW(7), GW(0), GW(20) } : new[] { GW(125), GW(28), GW(0), GW(62) },
                    new[] { 0f, 0.48f, 0.70f, 1f }))
                    g.FillPath(b, body);
                float lensW = r.Width * (r.Width > r.Height * 3f ? 0.70f : 0.80f);
                var lens = new RectangleF(r.X + (r.Width - lensW) / 2f, r.Y + Math.Max(1f, 1.2f * s), lensW, r.Height * 0.55f);
                if (lens.Width > 2 && lens.Height > 2)
                    using (var lp = new GraphicsPath())
                    {
                        lp.AddEllipse(lens);
                        using (var pb = new PathGradientBrush(lp))
                        {
                            pb.CenterPoint = new PointF(lens.X + lens.Width / 2f, lens.Y + lens.Height * 0.18f);
                            pb.CenterColor = GW(dark ? 58 : 165);
                            pb.SurroundColors = new[] { GW(0) };
                            pb.FocusScales = new PointF(0.55f, 0.25f); // broad bright core along the top
                            g.FillPath(pb, lp);
                        }
                    }
            }
            float lw = Math.Max(1f, (float)Math.Round(s));
            RectangleF rimR = RectangleF.Inflate(r, -lw * 1.5f, -lw * 1.5f);
            if (rimR.Width > 2 && rimR.Height > 2)
                using (GraphicsPath rim = Round(rimR, Math.Max(0.5f, rad - lw * 1.5f)))
                using (LinearGradientBrush b = GVertical(rimR, dark ? new[] { GW(115), GW(14), GW(48) } : new[] { GW(235), GW(70), GW(160) }, new[] { 0f, 0.55f, 1f }))
                using (var pen = new Pen(b, lw))
                    g.DrawPath(pen, rim);
            RectangleF edgeR = RectangleF.Inflate(r, -lw * 0.5f, -lw * 0.5f);
            using (GraphicsPath edge = Round(edgeR, Math.Max(0.5f, rad - lw * 0.5f)))
            using (LinearGradientBrush b = GVertical(edgeR, dark ? new[] { GC(70, 0, 0, 0), GC(105, 0, 0, 0) } : new[] { GC(38, 0, 0, 0), GC(72, 0, 0, 0) }, new[] { 0f, 1f }))
            using (var pen = new Pen(b, lw))
                g.DrawPath(pen, edge);
            g.SmoothingMode = sm;
        }

        public static void GlassShadow(Graphics g, RectangleF r, float rad, bool dark, float s)
        {
            Region old = g.Clip;
            using (GraphicsPath hole = Round(RectangleF.Inflate(r, -1f, -1f), Math.Max(0.5f, rad - 1f)))
            {
                g.SetClip(hole, CombineMode.Exclude);
                int[] a = dark ? new[] { 26, 15, 8 } : new[] { 20, 11, 6 };
                for (int i = 0; i < 3; i++)
                {
                    float grow = (i + 1) * 0.9f * s;
                    RectangleF sr = RectangleF.Inflate(r, grow, grow);
                    sr.Offset(0, (0.9f + 0.45f * i) * s);
                    using (GraphicsPath p = Round(sr, rad + grow))
                    using (var b = new SolidBrush(GC(a[i], 0, 0, 0))) g.FillPath(b, p);
                }
            }
            g.Clip = old;
            old.Dispose();
        }

        public static Color GlassInk(bool dark) { return dark ? Color.FromArgb(247, 248, 250) : Color.FromArgb(20, 22, 26); }
        public static Color GlassSub(bool dark) { return dark ? Color.FromArgb(196, 200, 208) : Color.FromArgb(70, 74, 84); }

        public static void Glyph(Graphics g, Glyph k, RectangleF r, Color c)
        {
            SmoothingMode old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = Math.Min(r.Width, r.Height), u = s / 16f;
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
            using (var b = new SolidBrush(c))
            using (var p = new Pen(c, Math.Max(1f, 1.5f * u)))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                switch (k)
                {
                    case BDSound.Glyph.Play:
                        g.FillPolygon(b, new[] { new PointF(cx - 4 * u, cy - 6 * u), new PointF(cx + 6 * u, cy), new PointF(cx - 4 * u, cy + 6 * u) });
                        break;
                    case BDSound.Glyph.Pause:
                        g.FillRectangle(b, Snap(g, cx - 5 * u, cy - 6 * u, 3.4f * u, 12 * u));
                        g.FillRectangle(b, Snap(g, cx + 1.6f * u, cy - 6 * u, 3.4f * u, 12 * u));
                        break;
                    case BDSound.Glyph.Prev:
                        g.FillRectangle(b, Snap(g, cx - 6 * u, cy - 5.5f * u, 2 * u, 11 * u));
                        g.FillPolygon(b, new[] { new PointF(cx + 5.5f * u, cy - 5.5f * u), new PointF(cx - 3.5f * u, cy), new PointF(cx + 5.5f * u, cy + 5.5f * u) });
                        break;
                    case BDSound.Glyph.Next:
                        g.FillRectangle(b, Snap(g, cx + 4 * u, cy - 5.5f * u, 2 * u, 11 * u));
                        g.FillPolygon(b, new[] { new PointF(cx - 5.5f * u, cy - 5.5f * u), new PointF(cx + 3.5f * u, cy), new PointF(cx - 5.5f * u, cy + 5.5f * u) });
                        break;
                    case BDSound.Glyph.Speaker:
                    case BDSound.Glyph.Muted:
                        g.FillPolygon(b, new[] { new PointF(cx - 7 * u, cy - 2.5f * u), new PointF(cx - 4 * u, cy - 2.5f * u), new PointF(cx, cy - 6 * u),
                            new PointF(cx, cy + 6 * u), new PointF(cx - 4 * u, cy + 2.5f * u), new PointF(cx - 7 * u, cy + 2.5f * u) });
                        if (k == BDSound.Glyph.Speaker)
                        {
                            g.DrawArc(p, cx - 1 * u, cy - 3 * u, 5 * u, 6 * u, -60, 120);
                            g.DrawArc(p, cx - 2.5f * u, cy - 6 * u, 9.5f * u, 12 * u, -60, 120);
                        }
                        else
                        {
                            g.DrawLine(p, cx + 2.5f * u, cy - 3 * u, cx + 7.5f * u, cy + 3 * u);
                            g.DrawLine(p, cx + 7.5f * u, cy - 3 * u, cx + 2.5f * u, cy + 3 * u);
                        }
                        break;
                    case BDSound.Glyph.Pin:
                    case BDSound.Glyph.Pinned:
                        {
                            var head = new RectangleF(cx - 3.5f * u, cy - 7 * u, 7 * u, 7 * u);
                            if (k == BDSound.Glyph.Pinned) g.FillEllipse(b, head); else g.DrawEllipse(p, head);
                            g.DrawLine(p, cx - 5.5f * u, cy + 0.5f * u, cx + 5.5f * u, cy + 0.5f * u);
                            g.DrawLine(p, cx, cy + 0.5f * u, cx, cy + 7 * u);
                        }
                        break;
                    case BDSound.Glyph.Up:
                        g.DrawLines(p, new[] { new PointF(cx - 5 * u, cy + 2.5f * u), new PointF(cx, cy - 2.5f * u), new PointF(cx + 5 * u, cy + 2.5f * u) });
                        break;
                    case BDSound.Glyph.Down:
                        g.DrawLines(p, new[] { new PointF(cx - 5 * u, cy - 2.5f * u), new PointF(cx, cy + 2.5f * u), new PointF(cx + 5 * u, cy - 2.5f * u) });
                        break;
                    case BDSound.Glyph.Mic:
                        using (GraphicsPath cap = Round(new RectangleF(cx - 2.5f * u, cy - 7 * u, 5 * u, 9 * u), 2.5f * u)) g.FillPath(b, cap);
                        g.DrawArc(p, cx - 5 * u, cy - 3 * u, 10 * u, 8 * u, 0, 180);
                        g.DrawLine(p, cx, cy + 5 * u, cx, cy + 7 * u);
                        break;
                    case BDSound.Glyph.Music:
                        g.FillEllipse(b, cx - 6 * u, cy + 2 * u, 5 * u, 4 * u);
                        g.FillEllipse(b, cx + 1.5f * u, cy + 0.5f * u, 5 * u, 4 * u);
                        g.DrawLine(p, cx - 1.6f * u, cy + 4 * u, cx - 1.6f * u, cy - 6 * u);
                        g.DrawLine(p, cx + 5.9f * u, cy + 2.5f * u, cx + 5.9f * u, cy - 7 * u);
                        g.DrawLine(p, cx - 1.6f * u, cy - 6 * u, cx + 5.9f * u, cy - 7.5f * u);
                        break;
                    case BDSound.Glyph.Mixer:
                        for (int i = -1; i <= 1; i++)
                        {
                            float x = cx + i * 5 * u;
                            g.DrawLine(p, x, cy - 7 * u, x, cy + 7 * u);
                            float ky = cy + (i == 0 ? -3 : 2.5f) * u;
                            g.FillEllipse(b, x - 2 * u, ky - 2 * u, 4 * u, 4 * u);
                        }
                        break;
                    case BDSound.Glyph.Gear:
                        g.DrawEllipse(p, cx - 6 * u, cy - 6 * u, 12 * u, 12 * u);
                        g.FillEllipse(b, cx - 2.5f * u, cy - 2.5f * u, 5 * u, 5 * u);
                        break;
                    case BDSound.Glyph.Folder:
                        g.DrawPolygon(p, new[] { new PointF(cx - 7 * u, cy - 5 * u), new PointF(cx - 2 * u, cy - 5 * u), new PointF(cx, cy - 3 * u),
                            new PointF(cx + 7 * u, cy - 3 * u), new PointF(cx + 7 * u, cy + 5.5f * u), new PointF(cx - 7 * u, cy + 5.5f * u) });
                        break;
                    case BDSound.Glyph.Refresh:
                        g.DrawArc(p, cx - 6 * u, cy - 6 * u, 12 * u, 12 * u, 30, 290);
                        g.FillPolygon(b, new[] { new PointF(cx + 6.5f * u, cy - 6 * u), new PointF(cx + 6.5f * u, cy + 0.5f * u), new PointF(cx + 0.5f * u, cy - 2 * u) });
                        break;
                    case BDSound.Glyph.Check:
                        g.DrawLines(p, new[] { new PointF(cx - 6 * u, cy), new PointF(cx - 2 * u, cy + 4 * u), new PointF(cx + 6 * u, cy - 4 * u) });
                        break;
                }
            }
            g.SmoothingMode = old;
        }

        /// <summary>Rounds a bar to whole device pixels so anti-aliasing does not smear its edges over two pixels.</summary>
        static RectangleF Snap(Graphics g, float x, float y, float w, float h)
        {
            float off = g.PixelOffsetMode == PixelOffsetMode.Half || g.PixelOffsetMode == PixelOffsetMode.HighQuality ? 0f : 0.5f;
            float l = (float)Math.Round(x + off) - off, t = (float)Math.Round(y + off) - off;
            float r = Math.Max(l + 1, (float)Math.Round(x + w + off) - off), b = Math.Max(t + 1, (float)Math.Round(y + h + off) - off);
            return new RectangleF(l, t, r - l, b - t);
        }

        /// <summary>High-quality resample of an image to size x size (optionally with anti-aliased rounded corners).</summary>
        public static Bitmap Thumb(Image src, int size, float radius)
        {
            var scaled = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(scaled))
            using (var ia = new ImageAttributes())
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                ia.SetWrapMode(WrapMode.TileFlipXY); // no dark fringe at the borders
                g.DrawImage(src, new Rectangle(0, 0, size, size), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
            }
            if (radius <= 0) return scaled;
            var outB = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(outB))
            using (var tb = new TextureBrush(scaled))
            using (GraphicsPath p = Round(new RectangleF(0, 0, size, size), radius))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;      // a clip region would give hard, stair-stepped corners
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.FillPath(tb, p);
            }
            scaled.Dispose();
            return outB;
        }

        public static string Time(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            return t.TotalHours >= 1
                ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
                : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", (int)t.TotalMinutes, t.Seconds);
        }

        public static Bitmap IconBitmap(string exePath, int size)
        {
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return null;
            try
            {
                using (Icon ic = Icon.ExtractAssociatedIcon(exePath))
                {
                    if (ic == null) return null;
                    var b = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
                    using (Graphics g = Graphics.FromImage(b))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawIcon(ic, new Rectangle(0, 0, size, size));
                    }
                    return b;
                }
            }
            catch { return null; }
        }
    }

    /// <summary>Presents a 32bpp ARGB bitmap on a WS_EX_LAYERED window (per-pixel alpha).</summary>
    internal static class Layered
    {
        public static void Present(Form f, Bitmap bmp, int x, int y, byte alpha)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            IntPtr mem = Native.CreateCompatibleDC(screen);
            IntPtr hbmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hbmp = bmp.GetHbitmap(Color.FromArgb(0));
                old = Native.SelectObject(mem, hbmp);
                var size = new SIZE(bmp.Width, bmp.Height);
                var src = new POINT(0, 0);
                var dst = new POINT(x, y);
                var blend = new BLENDFUNCTION();
                blend.BlendOp = 0; blend.BlendFlags = 0; blend.SourceConstantAlpha = alpha; blend.AlphaFormat = 1; // AC_SRC_ALPHA
                Native.UpdateLayeredWindow(f.Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2 /*ULW_ALPHA*/);
            }
            finally
            {
                if (old != IntPtr.Zero) Native.SelectObject(mem, old);
                if (hbmp != IntPtr.Zero) Native.DeleteObject(hbmp);
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    // =====================================================================================
    //  Small owner-drawn controls (themeable, no dependencies)
    // =====================================================================================
    public class FlatSlider : Control
    {
        float min = 0, max = 100, val = 0;
        public float Step = 1;
        public bool Vertical;
        public bool CenterZero;
        public bool Thin;
        bool dragging, hover;
        public Color TrackColor = Color.Gray, FillColor = Color.DodgerBlue, ThumbColor = Color.White;
        public event EventHandler ValueChanged;   // user changes only
        public event EventHandler DragEnded;

        public FlatSlider()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.SupportsTransparentBackColor, true);
            TabStop = true;
        }

        public float Minimum { get { return min; } set { min = value; if (max < min) max = min; val = Clamp(val); Invalidate(); } }
        public float Maximum { get { return max; } set { max = value; if (min > max) min = max; val = Clamp(val); Invalidate(); } }
        public float Value { get { return val; } set { float v = Clamp(value); if (v != val) { val = v; Invalidate(); } } }
        public bool IsDragging { get { return dragging; } }

        public void SetTheme(SoundTheme t) { TrackColor = t.Track; FillColor = t.Accent; ThumbColor = t.Dark ? Color.FromArgb(240, 240, 240) : Color.White; BackColor = Color.Transparent; Invalidate(); }

        float Clamp(float v) { return v < min ? min : (v > max ? max : v); }

        float Snap(float v)
        {
            if (Step > 0) v = (float)(Math.Round((v - min) / Step) * Step + min);
            return Clamp(v);
        }

        void SetFromUser(float v)
        {
            v = Snap(v);
            if (Math.Abs(v - val) < 0.0001f) return;
            val = v;
            Invalidate();
            if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }

        float Pad { get { return Dpi.Sf(Thin ? 6 : 8); } }

        float FromPoint(Point p)
        {
            float pad = Pad;
            float frac = Vertical ? 1f - (p.Y - pad) / Math.Max(1f, Height - 2 * pad) : (p.X - pad) / Math.Max(1f, Width - 2 * pad);
            frac = Math.Max(0f, Math.Min(1f, frac));
            return min + frac * (max - min);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !Enabled) return;
            Focus();
            dragging = true;
            Capture = true;
            SetFromUser(FromPoint(e.Location));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging) SetFromUser(FromPoint(e.Location));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging) return;
            dragging = false;
            Capture = false;
            if (DragEnded != null) DragEnded(this, EventArgs.Empty);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!Enabled) return;
            SetFromUser(val + Math.Sign(e.Delta) * (Step > 0 ? Step : (max - min) / 50f));
            var h = e as HandledMouseEventArgs;
            if (h != null) h.Handled = true;
            if (DragEnded != null) DragEnded(this, EventArgs.Empty);
        }

        protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            float s = Step > 0 ? Step : (max - min) / 50f;
            if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up) SetFromUser(val + s);
            else if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down) SetFromUser(val - s);
            else if (e.KeyCode == Keys.Home) SetFromUser(min);
            else if (e.KeyCode == Keys.End) SetFromUser(max);
            else return;
            if (DragEnded != null) DragEnded(this, EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float pad = Pad, thick = Dpi.Sf(Thin ? 3.5f : 4.5f), r = Dpi.Sf(Thin ? (hover || dragging ? 6 : 4.5f) : 7);
            float range = Math.Max(0.0001f, max - min);
            float frac = (val - min) / range;
            float zeroFrac = CenterZero ? Math.Max(0f, Math.Min(1f, (0 - min) / range)) : 0f;
            Color fill = Enabled ? FillColor : TrackColor;
            if (!Vertical)
            {
                float len = Width - 2 * pad, cy = Height / 2f;
                Draw.FillRound(g, TrackColor, new RectangleF(pad, cy - thick / 2, len, thick), thick / 2);
                float a = pad + len * Math.Min(zeroFrac, frac), b = pad + len * Math.Max(zeroFrac, frac);
                if (b - a > 0.5f) Draw.FillRound(g, fill, new RectangleF(a, cy - thick / 2, b - a, thick), thick / 2);
                if (r > 0) DrawThumb(g, pad + len * frac, cy, r, fill);
            }
            else
            {
                float len = Height - 2 * pad, cx = Width / 2f;
                Draw.FillRound(g, TrackColor, new RectangleF(cx - thick / 2, pad, thick, len), thick / 2);
                float a = pad + len * (1 - Math.Max(zeroFrac, frac)), b = pad + len * (1 - Math.Min(zeroFrac, frac));
                if (b - a > 0.5f) Draw.FillRound(g, fill, new RectangleF(cx - thick / 2, a, thick, b - a), thick / 2);
                if (CenterZero)
                    using (var p = new Pen(Color.FromArgb(120, TrackColor), 1f)) g.DrawLine(p, cx - Dpi.Sf(6), pad + len * (1 - zeroFrac), cx + Dpi.Sf(6), pad + len * (1 - zeroFrac));
                if (r > 0) DrawVerticalPillThumb(g, cx, pad + len * (1 - frac), fill);
            }
            if (Focused && ShowFocusCues)
                using (var p = new Pen(Color.FromArgb(90, FillColor))) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Draw.PaintControlBackdrop(e.Graphics, this, SoundTheme.ForPanel(SoundModule.Settings));
        }

        void DrawVerticalPillThumb(Graphics g, float x, float y, Color fill)
        {
            float pw = Dpi.Sf(14), ph = Dpi.Sf(20);
            var pr = new RectangleF(x - pw / 2f, y - ph / 2f, pw, ph);
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(RectangleF.Inflate(pr, Dpi.Sf(5), Dpi.Sf(5)));
                using (var pb = new PathGradientBrush(gp))
                {
                    pb.CenterColor = Color.FromArgb(hover || dragging ? 130 : 85, 130, 225, 255);
                    pb.SurroundColors = new[] { Color.FromArgb(0, 130, 225, 255) };
                    g.FillPath(pb, gp);
                }
            }
            using (GraphicsPath p = Draw.Round(pr, pw / 2f))
            {
                using (var b = new LinearGradientBrush(RectangleF.Inflate(pr, 0, 1),
                    Color.FromArgb(235, 245, 252, 255), Color.FromArgb(185, 195, 230, 245), LinearGradientMode.Vertical))
                    g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(220, 255, 255, 255), 1f)) g.DrawPath(pen, p);
            }
        }

        void DrawThumb(Graphics g, float x, float y, float r, Color fill)
        {
            using (var gb = new SolidBrush(Color.FromArgb(80, fill)))
                g.FillEllipse(gb, x - r * 1.6f, y - r * 1.6f, 3.2f * r, 3.2f * r);
            using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, x - r, y - r, 2 * r, 2 * r);
            float ir = r * (dragging ? 0.45f : (hover ? 0.6f : 0.5f));
            using (var b = new SolidBrush(fill)) g.FillEllipse(b, x - ir, y - ir, 2 * ir, 2 * ir);
            using (var p = new Pen(Color.FromArgb(65, 255, 255, 255))) g.DrawEllipse(p, x - r, y - r, 2 * r, 2 * r);
        }
    }

    public class ToggleSwitch : Control
    {
        bool on, hover;
        public Color OnColor = Color.DodgerBlue, OffColor = Color.Gray, KnobColor = Color.White;
        public event EventHandler CheckedChanged; // user changes only

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.SupportsTransparentBackColor, true);
            TabStop = true;
            Cursor = Cursors.Hand;
        }

        public bool Checked { get { return on; } set { if (on != value) { on = value; Invalidate(); } } }

        public void SetTheme(SoundTheme t) { OnColor = t.Accent; OffColor = t.Sub; KnobColor = t.Dark ? Color.FromArgb(32, 32, 32) : Color.White; ForeColor = t.Fore; BackColor = Color.Transparent; Invalidate(); }

        void Toggle()
        {
            if (!Enabled) return;
            on = !on;
            Invalidate();
            if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
        }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Focus(); Toggle(); }
        protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.KeyCode == Keys.Space) Toggle(); }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Draw.PaintControlBackdrop(e.Graphics, this, SoundTheme.ForPanel(SoundModule.Settings));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool rtl = L.Rtl; // right-to-left: switch on the right, text to its left, "on" knob on the left
            float h = Dpi.Sf(20), w = Dpi.Sf(40), y = (Height - h) / 2f, x = rtl ? Width - w - 1 : 1;
            var r = new RectangleF(x, y, w, h);
            Color baseC = Enabled ? (on ? OnColor : OffColor) : Color.FromArgb(120, OffColor);
            if (on) Draw.FillRound(g, baseC, r, h / 2);
            else Draw.StrokeRound(g, baseC, Dpi.Sf(1.2f), r, h / 2);
            float kr = h / 2 - Dpi.Sf(hover ? 3.5f : 4.5f);
            float kx = (on != rtl) ? r.Right - h / 2 : r.X + h / 2;
            using (var b = new SolidBrush(on ? KnobColor : baseC)) g.FillEllipse(b, kx - kr, y + h / 2 - kr, 2 * kr, 2 * kr);
            if (!string.IsNullOrEmpty(Text))
            {
                var tr = new RectangleF(rtl ? 0 : w + Dpi.Sf(10), 0, Width - w - Dpi.Sf(10), Height);
                TextRenderer.DrawText(g, Text, Font, Rectangle.Round(tr), Enabled ? ForeColor : Color.Gray,
                    L.Flags(TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix));
            }
            if (Focused && ShowFocusCues) Draw.StrokeRound(g, Color.FromArgb(120, OnColor), 1f, new RectangleF(x - 1, y - 2, w + 2, h + 4), h / 2 + 2);
        }
    }

    public class GlyphButton : Control
    {
        bool hover, down;
        public Glyph Glyph;
        public bool Selected;
        public bool Round = true;
        public float GlyphScale = 0.55f;
        public Color HoverBack = Color.FromArgb(40, 128, 128, 128), AccentBack = Color.DodgerBlue, AccentFore = Color.White;

        public GlyphButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.SupportsTransparentBackColor, true);
            TabStop = true;
            Cursor = Cursors.Hand;
        }

        public void SetTheme(SoundTheme t) { ForeColor = t.Fore; HoverBack = t.Hover; AccentBack = t.Accent; AccentFore = Color.White; BackColor = Color.Transparent; Invalidate(); }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; down = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); down = true; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); down = false; Invalidate(); }
        protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) OnClick(EventArgs.Empty); }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Draw.PaintControlBackdrop(e.Graphics, this, SoundTheme.ForPanel(SoundModule.Settings));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            float radius = Round && string.IsNullOrEmpty(Text) ? Math.Min(Width, Height) / 2f : Dpi.Sf(9);
            bool dark = ForeColor.GetBrightness() > 0.5f;
            Color fg = Enabled ? ForeColor : Color.FromArgb(110, ForeColor);
            if (Selected)
            {
                using (GraphicsPath sp = Draw.Round(r, radius))
                {
                    using (var sb = new LinearGradientBrush(RectangleF.Inflate(r, 0, 1),
                        Color.FromArgb(dark ? (down ? 95 : 76) : 230, 255, 255, 255),
                        Color.FromArgb(dark ? (down ? 45 : 32) : 185, 255, 255, 255), LinearGradientMode.Vertical))
                        g.FillPath(sb, sp);
                    using (var pen = new Pen(Color.FromArgb(dark ? 140 : 245, 255, 255, 255), Math.Max(1f, Dpi.Scale)))
                        g.DrawPath(pen, sp);
                }
                fg = AccentFore;
            }
            else if ((hover || Focused) && Enabled)
            {
                Draw.GlassCard(g, r, radius, dark, Dpi.Scale, true);
            }
            else if (!string.IsNullOrEmpty(Text) || (Round && string.IsNullOrEmpty(Text)))
            {
                Draw.GlassCard(g, r, radius, dark, Dpi.Scale, false);
            }
            if (string.IsNullOrEmpty(Text))
            {
                float s = Math.Min(Width, Height) * GlyphScale;
                Draw.Glyph(g, Glyph, new RectangleF((Width - s) / 2f, (Height - s) / 2f, s, s), fg);
            }
            else
            {
                int gx = 0;
                bool rtl = L.Rtl; // right-to-left: glyph on the right side
                if (Glyph != BDSound.Glyph.None)
                {
                    float s = Height * 0.5f;
                    Draw.Glyph(g, Glyph, new RectangleF(rtl ? Width - Dpi.Sf(8) - s : Dpi.Sf(8), (Height - s) / 2f, s, s), fg);
                    gx = (int)(s + Dpi.Sf(8));
                }
                TextRenderer.DrawText(g, Text, Font, new Rectangle(rtl ? 0 : gx, 0, Width - gx, Height), fg,
                    L.Flags(TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix));
            }
        }
    }

    /// <summary>Owner-drawn drop-down list so the closed box and the list follow the dark/light theme.</summary>
    public class ThemedCombo : ComboBox
    {
        public Color Highlight = Color.FromArgb(58, 58, 58);

        public ThemedCombo()
        {
            DrawMode = DrawMode.OwnerDrawFixed;
            DropDownStyle = ComboBoxStyle.DropDownList;
            FlatStyle = FlatStyle.Flat;
            ItemHeight = Dpi.S(18);
        }

        public void SetTheme(SoundTheme t) { BackColor = t.Card; ForeColor = t.Fore; Highlight = t.Hover; Invalidate(); }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            bool edit = (e.State & DrawItemState.ComboBoxEdit) != 0;
            bool sel = !edit && (e.State & DrawItemState.Selected) != 0;
            using (var b = new SolidBrush(sel ? Highlight : BackColor)) e.Graphics.FillRectangle(b, e.Bounds);
            if (e.Index >= 0 && e.Index < Items.Count)
            {
                Rectangle r = new Rectangle(e.Bounds.X + Dpi.S(4), e.Bounds.Y, e.Bounds.Width - Dpi.S(8), e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, r, Enabled ? ForeColor : Color.Gray,
                    L.Flags(TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix));
            }
        }
    }

    public class ThemedLabel : Label
    {
        public bool Sub;
        public bool Accent;
        SoundTheme theme;
        public ThemedLabel() { AutoEllipsis = true; UseMnemonic = false; BackColor = Color.Transparent; }
        public void SetTheme(SoundTheme t) { theme = t; ForeColor = Accent ? t.Accent : (Sub ? t.Sub : t.Fore); BackColor = Color.Transparent; Invalidate(); }
        protected override void OnPaintBackground(PaintEventArgs e) { Draw.PaintControlBackdrop(e.Graphics, this, theme); }
    }

    /// <summary>Amber card with a warning sign, a bold title, step-by-step text and an optional action button
    /// (used when Equalizer APO is missing instead of silently doing nothing). Height follows the text.</summary>
    public class WarningCard : Control
    {
        string title = "", body = "";
        readonly GlyphButton action;
        Action onAction;
        Font bold, regular;
        SoundTheme theme = SoundTheme.Create("System", false);

        public WarningCard()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            regular = new Font("Segoe UI", 8.75f);
            Font = regular;
            bold = new Font("Segoe UI Semibold", 9.5f);
            action = new GlyphButton();
            action.Glyph = Glyph.Gear;
            action.Visible = false;
            action.Click += delegate { if (onAction != null) onAction(); };
            Controls.Add(action);
            Visible = false;
        }

        public string Title { get { return title; } }
        public string Body { get { return body; } }
        public string ActionText { get { return action.Visible ? action.Text : null; } }

        public void SetTheme(SoundTheme t) { theme = t; action.SetTheme(t); Invalidate(); }

        int Pad { get { return Dpi.S(10); } }
        int IconW { get { return Dpi.S(26); } }
        // TextBoxControl: long words such as folder paths are broken like in a multi-line text box
        static TextFormatFlags Wrap { get { return L.Flags(TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix | TextFormatFlags.Left); } }

        /// <summary>Sets the content and resizes the card to fit its current width.</summary>
        public void SetContent(string title, string body, string actionText, Action act)
        {
            this.title = title ?? ""; this.body = body ?? ""; onAction = act;
            action.Text = actionText ?? "";
            action.Visible = !string.IsNullOrEmpty(actionText) && act != null;
            int textW = Math.Max(Dpi.S(80), Width - Pad * 2 - IconW);
            TextFormatFlags wrap = Wrap;
            int th = TextRenderer.MeasureText(this.title, bold, new Size(textW, 0), wrap).Height;
            int bh = TextRenderer.MeasureText(this.body, Font, new Size(textW, 0), wrap).Height;
            int h = Pad + th + Dpi.S(4) + bh + Pad + (action.Visible ? Dpi.S(34) : 0);
            Height = h;
            if (action.Visible)
            {
                int bw = Math.Min(Width - Pad * 2 - IconW, TextRenderer.MeasureText(action.Text, action.Font).Width + Dpi.S(46));
                action.SetBounds(L.Rtl ? Width - Pad - IconW - bw : Pad + IconW, h - Pad - Dpi.S(28), bw, Dpi.S(28));
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool rtl = L.Rtl;
            Color amber = theme.Dark ? Color.FromArgb(255, 196, 92) : Color.FromArgb(157, 93, 0);
            Color back = theme.Dark ? Color.FromArgb(52, 44, 30) : Color.FromArgb(255, 244, 222);
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            Draw.FillRound(g, back, r, Dpi.Sf(6));
            Draw.StrokeRound(g, Color.FromArgb(170, amber), 1f, r, Dpi.Sf(6));
            float s = Dpi.Sf(18), ix = rtl ? Width - Pad - s : Pad, iy = Pad + Dpi.Sf(1);
            using (var b = new SolidBrush(amber))
            using (var p = new GraphicsPath())
            {
                p.AddPolygon(new[] { new PointF(ix + s / 2, iy), new PointF(ix + s, iy + s * 0.9f), new PointF(ix, iy + s * 0.9f) });
                g.FillPath(b, p);
            }
            using (var b = new SolidBrush(back))
            {
                g.FillRectangle(b, ix + s / 2 - Dpi.Sf(1), iy + s * 0.3f, Dpi.Sf(2), s * 0.32f);
                g.FillEllipse(b, ix + s / 2 - Dpi.Sf(1.2f), iy + s * 0.68f, Dpi.Sf(2.4f), Dpi.Sf(2.4f));
            }
            int tx = rtl ? Pad : Pad + IconW, tw = Width - Pad * 2 - IconW;
            TextFormatFlags wrap = Wrap;
            int th = TextRenderer.MeasureText(title, bold, new Size(tw, 0), wrap).Height;
            TextRenderer.DrawText(g, title, bold, new Rectangle(tx, Pad, tw, th), theme.Fore, wrap);
            int by = Pad + th + Dpi.S(4);
            TextRenderer.DrawText(g, body, Font, new Rectangle(tx, by, tw, Height - by - Pad - (action.Visible ? Dpi.S(34) : 0)), theme.Fore, wrap);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && bold != null) { bold.Dispose(); bold = null; }
            if (disposing && regular != null) { regular.Dispose(); regular = null; }
        }
    }

    // =====================================================================================
    //  Pages
    // =====================================================================================
    /// <summary>Base for every tab page: starts/stops its listeners when it becomes (in)visible,
    /// so nothing runs while the panel is closed.</summary>
    public class SoundPage : UserControl
    {
        bool active;
        protected SoundTheme Theme = SoundTheme.Create("System", false);
        public const int PageWidth = 376;

        public SoundPage()
        {
            AutoScroll = true;
            Font = new Font("Segoe UI", 9f);
            DoubleBuffered = true;
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            bool v = Visible && !IsDisposed;
            if (v == active) return;
            active = v;
            try { if (v) Activated(); else Deactivated(); }
            catch (Exception ex) { SoundModule.Log(Text + " page: " + ex.Message); }
        }

        public bool IsActive { get { return active; } }
        protected virtual void Activated() { }
        protected virtual void Deactivated() { }
        internal virtual void PaintPageAccent(Graphics g, Point offsetInPage) { }
        protected override void OnPaintBackground(PaintEventArgs e) { Draw.PaintControlBackdrop(e.Graphics, this, Theme); }

        /// <summary>Fills the page once without the visible lifecycle (test harness rendering).</summary>
        internal virtual void RefreshForTest() { }

        public virtual void ApplyTheme(SoundTheme t)
        {
            Theme = t;
            BackColor = t.Back;
            ForeColor = t.Fore;
            ThemeTree(this, t);
        }

        internal static void ThemeTree(Control parent, SoundTheme t)
        {
            foreach (Control c in parent.Controls)
            {
                if (c is FlatSlider) ((FlatSlider)c).SetTheme(t);
                else if (c is ToggleSwitch) ((ToggleSwitch)c).SetTheme(t);
                else if (c is GlyphButton) ((GlyphButton)c).SetTheme(t);
                else if (c is ThemedLabel) ((ThemedLabel)c).SetTheme(t);
                else if (c is ThemedCombo) ((ThemedCombo)c).SetTheme(t);
                else if (c is WarningCard) ((WarningCard)c).SetTheme(t);
                else if (c is ComboBox || c is ListBox || c is TextBox) { c.BackColor = t.Card; c.ForeColor = t.Fore; }
                else if (c is Panel)
                {
                    c.BackColor = Color.Transparent;
                    c.ForeColor = t.Fore;
                    bool isCard = "card".Equals(c.Tag);
                    if (!"glass_hooked".Equals(c.AccessibleDescription))
                    {
                        c.AccessibleDescription = "glass_hooked";
                        c.Paint += delegate(object ps, PaintEventArgs pe)
                        {
                            var pnl = ps as Panel;
                            if (pnl == null) return;
                            SoundTheme pt = SoundTheme.ForPanel(SoundModule.Settings);
                            Draw.PaintControlBackdrop(pe.Graphics, pnl, pt);
                            if (isCard) Draw.GlassCard(pe.Graphics, new RectangleF(0.5f, 0.5f, pnl.Width - 1f, pnl.Height - 1f), Dpi.Sf(12), pt.Dark, Dpi.Scale, false);
                        };
                    }
                    c.Invalidate();
                }
                ThemeTree(c, t);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && active) { active = false; try { Deactivated(); } catch { } }
            base.Dispose(disposing);
        }

        // -------- layout helpers (logical 96-dpi coordinates)
        /// <summary>While true, Add() keeps the left-to-right position even in Arabic (e.g. the EQ frequency axis).</summary>
        protected bool NoMirror;

        protected T Add<T>(T c, int x, int y, int w, int h) where T : Control
        {
            if (L.Rtl && !NoMirror) x = PageWidth - x - w; // right-to-left: mirror around the page centre
            c.SetBounds(Dpi.S(x), Dpi.S(y), Dpi.S(w), Dpi.S(h));
            if (!NoMirror) ApplyRtl(c);
            Controls.Add(c);
            return c;
        }

        /// <summary>Keeps a numeric value label ("+10 dB", "45%") in left-to-right order in Arabic.</summary>
        protected static T Ltr<T>(T c) where T : Control { c.RightToLeft = RightToLeft.No; return c; }

        /// <summary>Right-to-left reading order for the standard controls (labels, lists, combos).</summary>
        internal static void ApplyRtl(Control c)
        {
            if (!L.Rtl) return;
            if (c is Label || c is ComboBox || c is ListBox) c.RightToLeft = RightToLeft.Yes;
        }

        /// <summary>Mirrors the children of a row panel built with absolute positions (Arabic only).</summary>
        internal static void MirrorChildren(Control row)
        {
            if (!L.Rtl) return;
            foreach (Control c in row.Controls)
            {
                c.Left = row.Width - c.Left - c.Width;
                ApplyRtl(c);
            }
        }

        readonly Dictionary<Control, int> cardShift = new Dictionary<Control, int>();

        /// <summary>Shows or hides a warning card in place: everything at or below the card moves down by
        /// its height while it is visible (and back up when it hides).</summary>
        protected void ShowCard(WarningCard card, bool show) { ShowCard(card, show, 0); }

        /// <summary>replaces = logical height of a control the card stands in for while visible (it is hidden by the caller).</summary>
        protected void ShowCard(WarningCard card, bool show, int replaces)
        {
            int want = show ? Math.Max(0, card.Height + Dpi.S(8) - Dpi.S(replaces)) : 0, have;
            cardShift.TryGetValue(card, out have);
            card.Visible = show;
            if (want == have) return;
            int delta = want - have;
            SuspendLayout();
            foreach (Control c in Controls)
                if (c != card && c.Top >= card.Top) c.Top += delta;
            ResumeLayout();
            cardShift[card] = want;
        }

        protected ThemedLabel AddLabel(string text, int x, int y, int w, bool sub, bool bold)
        {
            var l = new ThemedLabel();
            l.Text = text;
            l.Sub = sub;
            if (bold) l.Font = new Font("Segoe UI Semibold", 9.5f);
            Add(l, x, y, w, bold ? 22 : 20);
            return l;
        }

        protected ToggleSwitch AddToggle(string text, int x, int y, int w, bool value, Action<bool> changed)
        {
            var t = new ToggleSwitch();
            t.Text = text;
            t.Checked = value;
            if (changed != null) t.CheckedChanged += delegate { changed(t.Checked); };
            Add(t, x, y, w, 26);
            return t;
        }

        protected FlatSlider AddSlider(int x, int y, int w, int h, float min, float max, float step, float value, Action<float> changed)
        {
            var s = new FlatSlider();
            s.Minimum = min; s.Maximum = max; s.Step = step; s.Value = value;
            if (changed != null) s.ValueChanged += delegate { changed(s.Value); };
            Add(s, x, y, w, h);
            return s;
        }

        protected ComboBox AddCombo(int x, int y, int w, string[] items, int selected, Action<int> changed)
        {
            var c = new ThemedCombo();
            c.Items.AddRange(items);
            if (selected >= 0 && selected < items.Length) c.SelectedIndex = selected;
            if (changed != null) c.SelectionChangeCommitted += delegate { changed(c.SelectedIndex); };
            Add(c, x, y, w, 24);
            return c;
        }

        protected GlyphButton AddButton(string text, Glyph glyph, int x, int y, int w, int h, Action click)
        {
            var b = new GlyphButton();
            b.Text = text ?? "";
            b.Glyph = glyph;
            if (click != null) b.Click += delegate { click(); };
            Add(b, x, y, w, h);
            return b;
        }
    }

    internal sealed class ArtBox : Control
    {
        public Bitmap Image;
        public SoundTheme Theme = SoundTheme.Create("System", false);
        public ArtBox() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true); BackColor = Color.Transparent; }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            Draw.PaintControlBackdrop(g, this, Theme);
            var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            using (GraphicsPath p = Draw.Round(r, Dpi.Sf(14)))
            {
                if (Image != null)
                {
                    GraphicsState st = g.Save();
                    g.SetClip(p);
                    g.DrawImage(Image, new Rectangle(0, 0, Width, Height));
                    g.Restore(st);
                }
                else
                {
                    Draw.GlassCard(g, r, Dpi.Sf(14), Theme.Dark, Dpi.Scale, false);
                    float s = Width * 0.42f;
                    Draw.Glyph(g, Glyph.Music, new RectangleF((Width - s) / 2, (Height - s) / 2, s, s), Theme.Sub);
                }
                using (var pen = new Pen(Color.FromArgb(Theme.Dark ? 85 : 210, 255, 255, 255), 1f)) g.DrawPath(pen, p);
            }
        }
    }

    // --------------------------------------------------------------------------- Playing
    internal sealed class PlayingPage : SoundPage
    {
        readonly ArtBox art;
        readonly ThemedLabel title, artist, app, tPos, tLen, empty;
        readonly FlatSlider seek;
        readonly GlyphButton prev, play, next;
        readonly Panel others;
        readonly System.Windows.Forms.Timer tick;
        string othersSig = "";

        public PlayingPage()
        {
            Text = "Playing";
            art = Add(new ArtBox(), 14, 14, 96, 96);
            title = AddLabel(L.T("Nothing playing"), 122, 18, 240, false, true);
            artist = AddLabel("", 122, 42, 240, false, false);
            app = AddLabel("", 122, 64, 240, true, false);
            seek = AddSlider(10, 118, 356, 18, 0, 1, 0, 0, null);
            seek.Thin = true;
            seek.DragEnded += delegate { MediaItem c = Cur; if (c != null) SoundModule.Media.Seek(c, TimeSpan.FromSeconds(seek.Value)); };
            tPos = AddLabel("0:00", 14, 136, 80, true, false);
            tLen = AddLabel("0:00", 282, 136, 80, true, false);
            tLen.TextAlign = ContentAlignment.TopRight;
            prev = AddButton(null, Glyph.Prev, 128, 158, 38, 38, delegate { SoundModule.Media.Previous(Cur); });
            play = AddButton(null, Glyph.Play, 169, 154, 46, 46, delegate { SoundModule.Media.PlayPause(Cur); });
            next = AddButton(null, Glyph.Next, 218, 158, 38, 38, delegate { SoundModule.Media.Next(Cur); });
            AddLabel(L.T("Media sessions"), 14, 212, 200, false, true);
            empty = AddLabel(L.T("No other apps are playing media."), 14, 238, 340, true, false);
            others = Add(new Panel(), 10, 236, 356, 190);
            others.AutoScroll = true;
            tick = new System.Windows.Forms.Timer();
            tick.Interval = 500;
            tick.Tick += delegate { UpdatePosition(); };
        }

        static MediaItem Cur { get { return SoundModule.Media == null ? null : SoundModule.Media.Current; } }

        internal override void PaintPageAccent(Graphics g, Point offsetInPage)
        {
            MediaItem c = Cur;
            if (c == null || c.Art == null) return;
            Color glow = Draw.ArtGlowColor(c.Art, Theme.Accent);
            if (glow.A == 0) return;
            var gr = new RectangleF(-Dpi.Sf(20) - offsetInPage.X, -Dpi.Sf(20) - offsetInPage.Y, Dpi.Sf(280), Dpi.Sf(220));
            using (var gp = new GraphicsPath())
            {
                gp.AddEllipse(gr);
                using (var pb = new PathGradientBrush(gp))
                {
                    pb.CenterPoint = new PointF(Dpi.Sf(62) - offsetInPage.X, Dpi.Sf(62) - offsetInPage.Y);
                    pb.CenterColor = Color.FromArgb(Theme.Dark ? 85 : 55, glow);
                    pb.SurroundColors = new[] { Color.FromArgb(0, glow) };
                    g.FillPath(pb, gp);
                }
            }
        }

        /// <summary>"playing" / "paused" / ... in the UI language.</summary>
        internal static string StatusName(MediaItem c)
        {
            if (c.IsPlaying) return L.T("playing");
            string s = c.Status.ToString().ToLowerInvariant();
            switch (s)
            {
                case "paused": return L.T("paused");
                case "stopped": return L.T("stopped");
                case "closed": return L.T("closed");
                case "opened": return L.T("opened");
                case "changing": return L.T("changing");
                default: return s;
            }
        }

        protected override void Activated()
        {
            if (SoundModule.Media != null) SoundModule.Media.Changed += OnMedia;
            othersSig = "";
            RefreshAll();
        }

        protected override void Deactivated()
        {
            if (SoundModule.Media != null) SoundModule.Media.Changed -= OnMedia;
            tick.Stop();
        }

        internal override void RefreshForTest() { othersSig = ""; RefreshAll(); tick.Stop(); }

        void OnMedia(object sender, EventArgs e) { RefreshAll(); }

        void RefreshAll()
        {
            MediaItem c = Cur;
            art.Theme = Theme;
            art.Image = c == null ? null : c.Art;
            art.Invalidate();
            Invalidate(true);
            if (c == null)
            {
                title.Text = L.T(SoundModule.Media != null && SoundModule.Media.Error != null ? "Media sessions unavailable" : "Nothing playing");
                artist.Text = ""; app.Text = "";
            }
            else
            {
                title.Text = c.Title.Length > 0 ? c.Title : L.T("(no title)");
                artist.Text = c.Artist;
                app.Text = c.AppName + "  -  " + StatusName(c);
            }
            play.Glyph = c != null && c.IsPlaying ? Glyph.Pause : Glyph.Play;
            play.Selected = true;
            prev.Enabled = c != null && c.CanPrev;
            next.Enabled = c != null && c.CanNext;
            play.Enabled = c != null && (c.CanToggle || c.CanPlay || c.CanPause);
            play.Invalidate();
            seek.Enabled = c != null && c.CanSeek && c.Duration > TimeSpan.Zero;
            UpdatePosition();
            tick.Enabled = IsActive && c != null && c.IsPlaying && c.Duration > TimeSpan.Zero; // animates only while visible + playing
            RebuildOthers();
        }

        void UpdatePosition()
        {
            MediaItem c = Cur;
            if (c == null || c.Duration <= TimeSpan.Zero)
            {
                seek.Maximum = 1; seek.Value = 0; tPos.Text = ""; tLen.Text = "";
                return;
            }
            TimeSpan p = c.LivePosition;
            seek.Maximum = (float)Math.Max(1, c.Duration.TotalSeconds);
            if (!seek.IsDragging) seek.Value = (float)p.TotalSeconds;
            tPos.Text = Draw.Time(p);
            tLen.Text = Draw.Time(c.Duration);
        }

        void RebuildOthers()
        {
            MediaHub hub = SoundModule.Media;
            var items = hub == null ? new List<MediaItem>() : new List<MediaItem>(hub.Items);
            var sb = new StringBuilder();
            foreach (MediaItem it in items) sb.Append(it.AppId).Append('|').Append(it.Display).Append('|').Append(it.IsPlaying).Append(';');
            sb.Append(hub == null ? "" : hub.PinnedAppId);
            string sig = sb.ToString();
            if (sig == othersSig) return;
            othersSig = sig;
            others.SuspendLayout();
            while (others.Controls.Count > 0) others.Controls[0].Dispose();
            int y = 0;
            MediaItem cur = Cur;
            foreach (MediaItem it in items)
            {
                MediaItem item = it;
                var row = new Panel();
                row.Tag = "card";
                row.SetBounds(0, y, others.Width - SystemInformation.VerticalScrollBarWidth - Dpi.S(2), Dpi.S(40));
                var name = new ThemedLabel();
                name.Text = it.AppName + (ReferenceEquals(it, cur) ? "  " + L.T("(shown)") : "");
                name.Font = new Font("Segoe UI Semibold", 8.5f);
                name.SetBounds(Dpi.S(8), Dpi.S(3), row.Width - Dpi.S(90), Dpi.S(17));
                var t = new ThemedLabel();
                t.Sub = true;
                t.Text = it.Display.Length > 0 ? it.Display : StatusName(it);
                t.SetBounds(Dpi.S(8), Dpi.S(19), row.Width - Dpi.S(90), Dpi.S(18));
                var pp = new GlyphButton();
                pp.Glyph = it.IsPlaying ? Glyph.Pause : Glyph.Play;
                pp.SetBounds(row.Width - Dpi.S(76), Dpi.S(5), Dpi.S(30), Dpi.S(30));
                pp.Click += delegate { SoundModule.Media.PlayPause(item); };
                bool pinned = hub != null && hub.PinnedAppId == it.AppId;
                var pin = new GlyphButton();
                pin.Glyph = pinned ? Glyph.Pinned : Glyph.Pin;
                pin.Selected = pinned;
                pin.SetBounds(row.Width - Dpi.S(40), Dpi.S(5), Dpi.S(30), Dpi.S(30));
                pin.Click += delegate
                {
                    SoundModule.Settings.PinnedApp = pinned ? "" : item.AppId;
                    SoundModule.ApplySettings();
                    othersSig = "";
                    RefreshAll();
                };
                row.Controls.Add(name); row.Controls.Add(t); row.Controls.Add(pp); row.Controls.Add(pin);
                MirrorChildren(row);
                others.Controls.Add(row);
                y += Dpi.S(44);
            }
            empty.Visible = items.Count == 0;
            others.Visible = items.Count > 0;
            ThemeTree(others, Theme);
            others.ResumeLayout();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tick.Dispose();
            base.Dispose(disposing);
        }
    }

    // --------------------------------------------------------------------------- Volume
    internal sealed class VolumePage : SoundPage
    {
        readonly ComboBox device;
        readonly GlyphButton muteBtn;
        readonly FlatSlider master;
        readonly ThemedLabel pct, msg, noApps;
        readonly Panel apps;
        readonly ToggleSwitch wheel, wheelFs, osd;
        readonly FlatSlider step;
        readonly ThemedLabel stepLbl;
        List<AudioDevice> devices = new List<AudioDevice>();
        SessionWatcher watcher;
        readonly List<AppRow> rows = new List<AppRow>();

        sealed class AppRow
        {
            public List<AppSession> Sessions = new List<AppSession>();
            public FlatSlider Slider;
            public GlyphButton Mute;
            public ThemedLabel Pct;
            public Bitmap Icon;
        }

        public VolumePage()
        {
            Text = "Volume";
            SoundSettings s = SoundModule.Settings ?? new SoundSettings();
            var outCard = Add(new Panel(), 10, 6, 356, 110);
            outCard.Tag = "card";
            outCard.SendToBack();
            AddLabel(L.T("Output device"), 18, 12, 200, false, true);
            device = AddCombo(14, 34, 348, new string[0], -1, OnDevicePicked);
            muteBtn = AddButton(null, Glyph.Speaker, 10, 66, 34, 34, ToggleMute);
            master = AddSlider(48, 70, 270, 26, 0, 100, 1, 0, delegate(float v) { if (SoundModule.Audio != null) SoundModule.Audio.SetMasterVolume(v / 100f); pct.Text = ((int)v) + "%"; });
            pct = Ltr(AddLabel("", 320, 74, 46, false, false));
            msg = AddLabel("", 14, 102, 348, true, false);
            AddLabel(L.T("Apps"), 14, 122, 200, false, true);
            noApps = AddLabel(L.T("No app is using the output device."), 18, 148, 336, true, false);
            apps = Add(new Panel(), 10, 146, 356, 170);
            apps.Tag = "card";
            apps.AutoScroll = true;
            AddButton(L.T("Volume mixer"), Glyph.Mixer, 14, 324, 112, 30, SoundModule.OpenVolumeMixer);
            AddButton(L.T("Sound panel"), Glyph.Speaker, 132, 324, 112, 30, delegate { SoundModule.OpenSoundPanel(false); });
            AddButton(L.T("Settings"), Glyph.Gear, 250, 324, 112, 30, SoundModule.OpenSoundSettings);
            AddLabel(L.T("Mouse wheel"), 14, 362, 200, false, true);
            var wheelCard = Add(new Panel(), 10, 384, 356, 118);
            wheelCard.Tag = "card";
            wheelCard.SendToBack();
            wheel = AddToggle(L.T("Wheel over the taskbar changes volume"), 14, 388, 348, s.WheelVolume, delegate(bool v) { SoundModule.Settings.WheelVolume = v; SoundModule.ApplySettings(); });
            stepLbl = AddLabel(L.F("Step: {0}%", s.WheelStep), 14, 418, 90, false, false);
            step = AddSlider(104, 414, 258, 26, 1, 10, 1, s.WheelStep, delegate(float v) { SoundModule.Settings.WheelStep = (int)v; stepLbl.Text = L.F("Step: {0}%", (int)v); SoundModule.ApplySettings(); });
            wheelFs = AddToggle(L.T("Also while a fullscreen app or game runs"), 14, 444, 348, s.WheelInFullscreen, delegate(bool v) { SoundModule.Settings.WheelInFullscreen = v; SoundModule.ApplySettings(); });
            osd = AddToggle(L.T("Show the on-screen volume indicator"), 14, 472, 348, s.ShowOsd, delegate(bool v) { SoundModule.Settings.ShowOsd = v; SoundModule.ApplySettings(); });
        }

        protected override void Activated()
        {
            AudioManager a = SoundModule.Audio;
            if (a == null) return;
            a.MasterVolumeChanged += OnVolume;
            a.DevicesChanged += OnDevices;
            a.DefaultDeviceChanged += OnDefault;
            LoadDevices();
            LoadMaster();
            StartSessions();
        }

        protected override void Deactivated()
        {
            AudioManager a = SoundModule.Audio;
            if (a != null)
            {
                a.MasterVolumeChanged -= OnVolume;
                a.DevicesChanged -= OnDevices;
                a.DefaultDeviceChanged -= OnDefault;
            }
            StopSessions();
        }

        internal override void RefreshForTest()
        {
            LoadDevices();
            LoadMaster();
            StopSessions();
            if (SoundModule.Audio == null) return;
            watcher = null;
            List<AppSession> list = SoundModule.Audio.GetSessions();
            BuildRows(list);
            foreach (AppSession x in list) x.Dispose();
            foreach (AppRow r in rows) r.Sessions.Clear();
        }

        void OnVolume(object sender, EventArgs e) { LoadMaster(); }
        void OnDevices(object sender, EventArgs e) { LoadDevices(); }
        void OnDefault(object sender, EventArgs e) { LoadDevices(); LoadMaster(); StopSessions(); StartSessions(); }

        void LoadDevices()
        {
            AudioManager a = SoundModule.Audio;
            if (a == null) return;
            devices = a.GetDevices(false, AudioManager.StateActive);
            AudioDevice def = a.GetDefault(false);
            device.BeginUpdate();
            device.Items.Clear();
            int sel = -1;
            for (int i = 0; i < devices.Count; i++)
            {
                device.Items.Add(devices[i].Name);
                if (def != null && devices[i].Id == def.Id) sel = i;
            }
            device.SelectedIndex = sel;
            device.EndUpdate();
        }

        void OnDevicePicked(int index)
        {
            if (index < 0 || index >= devices.Count || SoundModule.Audio == null) return;
            string err;
            if (SoundModule.Audio.SetDefaultDevice(devices[index].Id, out err)) msg.Text = L.F("Output switched to {0}", devices[index].Name);
            else msg.Text = L.F("Could not switch automatically ({0}). The Sound panel was opened instead.", err);
        }

        void LoadMaster()
        {
            AudioManager a = SoundModule.Audio;
            if (a == null) return;
            float v = a.GetMasterVolume();
            bool m = a.GetMasterMute();
            master.Enabled = v >= 0;
            if (!master.IsDragging) master.Value = v < 0 ? 0 : (float)Math.Round(v * 100);
            pct.Text = v < 0 ? "-" : ((int)Math.Round(v * 100)) + "%";
            muteBtn.Glyph = m ? Glyph.Muted : Glyph.Speaker;
            muteBtn.Invalidate();
        }

        void ToggleMute()
        {
            AudioManager a = SoundModule.Audio;
            if (a == null) return;
            a.SetMasterMute(!a.GetMasterMute());
            LoadMaster();
        }

        void StartSessions()
        {
            if (SoundModule.Audio == null || watcher != null) return;
            watcher = new SessionWatcher();
            watcher.ListChanged += delegate { BuildRows(watcher.Sessions); };
            watcher.VolumesChanged += delegate { UpdateRows(); };
            try { watcher.Start(SoundModule.Audio); }
            catch (Exception ex) { msg.Text = L.F("Per-app volume unavailable: {0}", ex.Message); }
        }

        void StopSessions()
        {
            ClearRows();
            if (watcher != null) { watcher.Dispose(); watcher = null; }
        }

        void ClearRows()
        {
            foreach (AppRow r in rows) if (r.Icon != null) r.Icon.Dispose();
            rows.Clear();
            while (apps.Controls.Count > 0) apps.Controls[0].Dispose();
        }

        void BuildRows(List<AppSession> sessions)
        {
            apps.SuspendLayout();
            ClearRows();
            var groups = new Dictionary<string, AppRow>();
            var order = new List<AppRow>();
            foreach (AppSession s in sessions)
            {
                AppRow r;
                if (!groups.TryGetValue(s.GroupKey, out r)) { r = new AppRow(); groups[s.GroupKey] = r; order.Add(r); }
                r.Sessions.Add(s);
            }
            int y = 0;
            foreach (AppRow r in order)
            {
                AppRow row = r;
                AppSession first = r.Sessions[0];
                var p = new Panel();
                p.Tag = "card";
                p.SetBounds(0, y, apps.Width - SystemInformation.VerticalScrollBarWidth - Dpi.S(2), Dpi.S(48));
                var icon = new ArtBox();
                icon.Theme = Theme;
                r.Icon = Draw.IconBitmap(first.ExePath, Dpi.S(24));
                icon.Image = r.Icon;
                icon.SetBounds(Dpi.S(8), Dpi.S(12), Dpi.S(24), Dpi.S(24));
                var name = new ThemedLabel();
                name.Text = first.DisplayName;
                name.SetBounds(Dpi.S(40), Dpi.S(2), p.Width - Dpi.S(90), Dpi.S(18));
                r.Mute = new GlyphButton();
                r.Mute.SetBounds(Dpi.S(36), Dpi.S(20), Dpi.S(24), Dpi.S(24));
                r.Mute.Click += delegate { bool m = !row.Sessions[0].GetMute(); foreach (AppSession x in row.Sessions) x.SetMute(m); UpdateRows(); };
                r.Slider = new FlatSlider();
                r.Slider.Minimum = 0; r.Slider.Maximum = 100; r.Slider.Step = 1;
                r.Slider.SetBounds(Dpi.S(62), Dpi.S(20), p.Width - Dpi.S(110), Dpi.S(24));
                r.Slider.ValueChanged += delegate
                {
                    foreach (AppSession x in row.Sessions) x.SetVolume(row.Slider.Value / 100f);
                    row.Pct.Text = ((int)row.Slider.Value) + "%";
                };
                r.Pct = new ThemedLabel();
                r.Pct.Sub = true;
                r.Pct.SetBounds(p.Width - Dpi.S(46), Dpi.S(22), Dpi.S(44), Dpi.S(18));
                p.Controls.Add(icon); p.Controls.Add(name); p.Controls.Add(r.Mute); p.Controls.Add(r.Slider); p.Controls.Add(r.Pct);
                MirrorChildren(p);
                apps.Controls.Add(p);
                rows.Add(r);
                y += Dpi.S(52);
            }
            noApps.Visible = rows.Count == 0;
            apps.Visible = rows.Count > 0;
            ThemeTree(apps, Theme);
            UpdateRows();
            apps.ResumeLayout();
        }

        void UpdateRows()
        {
            foreach (AppRow r in rows)
            {
                if (r.Sessions.Count == 0) continue;
                AppSession s = r.Sessions[0];
                float v = s.GetVolume();
                bool m = s.GetMute();
                if (!r.Slider.IsDragging) r.Slider.Value = (float)Math.Round(v * 100);
                r.Pct.Text = ((int)Math.Round(v * 100)) + "%";
                r.Mute.Glyph = m ? Glyph.Muted : Glyph.Speaker;
                r.Mute.Invalidate();
            }
        }

        internal int AppRowCount { get { return rows.Count; } }
    }

    // --------------------------------------------------------------------------- Priority
    internal sealed class PriorityPage : SoundPage
    {
        readonly ListBox list;
        readonly ToggleSwitch auto;
        readonly ThemedLabel status;
        string defaultId;
        readonly Dictionary<string, AudioDevice> known = new Dictionary<string, AudioDevice>(StringComparer.OrdinalIgnoreCase);
        static string policyText;
        static bool policyOk;

        public PriorityPage()
        {
            Text = "Priority";
            SoundSettings s = SoundModule.Settings ?? new SoundSettings();
            AddLabel(L.T("Output priority"), 14, 10, 300, false, true);
            var hint = AddLabel(L.T("Top = preferred. When auto-switch is on, the highest available device becomes the default output whenever devices are plugged in or removed."), 14, 32, 348, true, false);
            hint.Height = Dpi.S(48);
            var autoCard = Add(new Panel(), 10, 362, 356, 40);
            autoCard.Tag = "card";
            var listCard = Add(new Panel(), 10, 78, 356, 244);
            listCard.Tag = "card";
            listCard.SendToBack();
            autoCard.SendToBack();
            list = Add(new ListBox(), 16, 84, 294, 232);
            list.DrawMode = DrawMode.OwnerDrawFixed;
            list.ItemHeight = Dpi.S(48);
            list.BorderStyle = BorderStyle.None;
            list.IntegralHeight = false;
            list.DrawItem += DrawItem;
            AddButton(null, Glyph.Up, 322, 84, 40, 36, delegate { MoveEntry(-1); });
            AddButton(null, Glyph.Down, 322, 124, 40, 36, delegate { MoveEntry(1); });
            AddButton(L.T("Use now"), Glyph.Check, 14, 328, 110, 30, UseNow);
            AddButton(L.T("Forget"), Glyph.None, 130, 328, 90, 30, Forget);
            AddButton(L.T("Sound panel"), Glyph.Speaker, 226, 328, 136, 30, delegate { SoundModule.OpenSoundPanel(false); });
            auto = AddToggle(L.T("Auto-switch to the highest available device"), 18, 368, 340, s.AutoSwitch, delegate(bool v)
            {
                SoundModule.Settings.AutoSwitch = v;
                SoundModule.ApplySettings();
                if (v) SoundModule.EnforcePriority();
            });
            status = AddLabel("", 14, 398, 348, true, false);
            status.Height = Dpi.S(54);
        }

        protected override void Activated()
        {
            if (SoundModule.Audio == null) return;
            SoundModule.Audio.DevicesChanged += OnChanged;
            SoundModule.Audio.DefaultDeviceChanged += OnChanged;
            Reload();
        }

        protected override void Deactivated()
        {
            if (SoundModule.Audio == null) return;
            SoundModule.Audio.DevicesChanged -= OnChanged;
            SoundModule.Audio.DefaultDeviceChanged -= OnChanged;
        }

        internal override void RefreshForTest() { Reload(); }

        void OnChanged(object sender, EventArgs e) { Reload(); }

        void Reload()
        {
            AudioManager a = SoundModule.Audio;
            if (a == null) return;
            SoundModule.MergePriority();
            known.Clear();
            foreach (AudioDevice d in a.GetDevices(false, AudioManager.StateAll)) known[d.Id] = d;
            AudioDevice def = a.GetDefault(false);
            defaultId = def == null ? null : def.Id;
            object sel = list.SelectedItem;
            list.BeginUpdate();
            list.Items.Clear();
            foreach (PriorityEntry e in SoundModule.Settings.Priority) list.Items.Add(e);
            if (sel != null && list.Items.Contains(sel)) list.SelectedItem = sel;
            list.EndUpdate();
            if (policyText == null) policyText = a.ProbePolicyConfig(out policyOk);
            status.Text = policyOk
                ? L.T("Switching uses Windows' internal policy interface (verified read-only on this PC).")
                : L.F("Automatic switching is unavailable here; the Sound panel opens instead. ({0})", policyText);
        }

        void DrawItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var entry = (PriorityEntry)list.Items[e.Index];
            AudioDevice d;
            known.TryGetValue(entry.Id, out d);
            bool sel = (e.State & DrawItemState.Selected) != 0;
            bool isDef = entry.Id == defaultId;
            bool rtl = L.Rtl;
            // Paint blurred backdrop behind item so ListBox isn't solid gray
            using (var bg = new SolidBrush(Theme.Dark ? Color.FromArgb(255, 22, 27, 36) : Color.FromArgb(255, 228, 234, 244)))
                g.FillRectangle(bg, e.Bounds);
            SoundPopup pop = list.FindForm() as SoundPopup;
            if (pop != null && pop.Backdrop != null)
            {
                Point off = Draw.OffsetInOwner(list, pop);
                g.DrawImage(pop.Backdrop, e.Bounds, new Rectangle(off.X + e.Bounds.X, off.Y + e.Bounds.Y, e.Bounds.Width, e.Bounds.Height), GraphicsUnit.Pixel);
            }
            var cardR = new RectangleF(e.Bounds.X + Dpi.Sf(2), e.Bounds.Y + Dpi.Sf(2), e.Bounds.Width - Dpi.Sf(4), e.Bounds.Height - Dpi.Sf(4));
            Draw.GlassCard(g, cardR, Dpi.Sf(10), Theme.Dark, Dpi.Scale, sel);
            int bw = Dpi.S(28), bh = Dpi.S(30);
            var badge = new RectangleF(rtl ? cardR.Right - bw - Dpi.Sf(6) : cardR.X + Dpi.Sf(6), cardR.Y + (cardR.Height - bh) / 2f, bw, bh);
            using (GraphicsPath bp = Draw.Round(badge, Dpi.Sf(7)))
            {
                using (var bb = new SolidBrush(Color.FromArgb(isDef ? 205 : (Theme.Dark ? 34 : 140), isDef ? Color.White : (Theme.Dark ? Color.White : Color.Black))))
                    g.FillPath(bb, bp);
                if (isDef) using (var pen = new Pen(Color.FromArgb(220, Color.White), 1f)) g.DrawPath(pen, bp);
            }
            TextRenderer.DrawText(g, "#" + (e.Index + 1), list.Font, Rectangle.Round(badge),
                isDef ? Color.FromArgb(255, 20, 24, 32) : Draw.GlassInk(Theme.Dark),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            int tx = rtl ? (int)cardR.X + Dpi.S(6) : (int)badge.Right + Dpi.S(8);
            int tw = Math.Max(10, (int)cardR.Width - bw - Dpi.S(20));
            var r1 = new Rectangle(tx, (int)cardR.Y + Dpi.S(4), tw, Dpi.S(18));
            var r2 = new Rectangle(tx, r1.Bottom, tw, Dpi.S(16));
            Color ink = Draw.GlassInk(Theme.Dark);
            Color sub = Draw.GlassSub(Theme.Dark);
            using (var f = new Font(list.Font, isDef ? FontStyle.Bold : FontStyle.Regular))
                TextRenderer.DrawText(g, entry.Name, f, r1, d != null && d.IsActive ? ink : sub, L.Flags(TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix));
            string state = d == null ? L.T("Not connected") : (d.IsActive ? L.T("Connected") : L.T(d.StateText));
            if (isDef)
            {
                int dot = Dpi.S(6);
                using (var db = new SolidBrush(Color.FromArgb(255, 52, 211, 153)))
                    g.FillEllipse(db, rtl ? r2.Right - dot : r2.X, r2.Y + (r2.Height - dot) / 2, dot, dot);
                var r2t = new Rectangle(rtl ? r2.X : r2.X + dot + Dpi.S(5), r2.Y, r2.Width - dot - Dpi.S(5), r2.Height);
                TextRenderer.DrawText(g, L.T("In use"), list.Font, r2t, Color.FromArgb(255, 110, 231, 183), L.Flags(TextFormatFlags.Left | TextFormatFlags.EndEllipsis));
            }
            else
                TextRenderer.DrawText(g, state, list.Font, r2, sub, L.Flags(TextFormatFlags.Left | TextFormatFlags.EndEllipsis));
        }

        void MoveEntry(int dir)
        {
            int i = list.SelectedIndex;
            List<PriorityEntry> p = SoundModule.Settings.Priority;
            int j = i + dir;
            if (i < 0 || j < 0 || j >= p.Count) return;
            PriorityEntry t = p[i]; p[i] = p[j]; p[j] = t;
            SoundModule.ApplySettings();
            Reload();
            list.SelectedIndex = j;
            if (SoundModule.Settings.AutoSwitch) SoundModule.EnforcePriority();
        }

        void UseNow()
        {
            var e = list.SelectedItem as PriorityEntry;
            if (e == null || SoundModule.Audio == null) return;
            string err;
            if (!SoundModule.Audio.SetDefaultDevice(e.Id, out err)) status.Text = L.F("Could not switch ({0}); the Sound panel was opened.", err);
        }

        void Forget()
        {
            var e = list.SelectedItem as PriorityEntry;
            if (e == null) return;
            AudioDevice d;
            if (known.TryGetValue(e.Id, out d) && d.IsActive) { status.Text = L.T("Only disconnected devices can be forgotten."); return; }
            SoundModule.Settings.Priority.Remove(e);
            SoundModule.ApplySettings();
            Reload();
        }
    }

    // --------------------------------------------------------------------------- General / Design
    // --------------------------------------------------------------------------- Bluetooth audio receiver
    internal sealed class ReceiverPage : SoundPage
    {
        readonly ComboBox devices;
        readonly GlyphButton openBtn, closeBtn, refreshBtn;
        readonly ThemedLabel status, listInfo;
        readonly ToggleSwitch auto;
        List<BtReceiver.Device> found = new List<BtReceiver.Device>();
        bool listing;
        readonly EventHandler onChanged;

        public ReceiverPage()
        {
            Text = "Receiver";
            bool ok = BtReceiver.Supported;
            AddLabel(L.T("Bluetooth audio receiver"), 14, 10, 348, false, true);
            AddLabel(L.T("Plays a paired phone's sound through this PC: the PC becomes its Bluetooth speaker."), 14, 34, 348, true, false).Height = Dpi.S(34);
            AddLabel(L.T("Device"), 14, 80, 80, false, false);
            devices = AddCombo(96, 76, 220, new string[0], -1, null);
            refreshBtn = AddButton("", Glyph.Refresh, 324, 75, 38, 26, RefreshList);
            listInfo = AddLabel("", 14, 104, 348, true, false);
            openBtn = AddButton(L.T("Open connection"), Glyph.Play, 14, 128, 170, 30, OpenSelected);
            closeBtn = AddButton(L.T("Close connection"), Glyph.None, 192, 128, 170, 30, delegate { BtReceiver.Close(); });
            status = AddLabel("", 14, 168, 348, false, true);
            auto = AddToggle(L.T("Reconnect automatically"), 14, 200, 348, SoundModule.Settings != null && SoundModule.Settings.ReceiverAuto, delegate(bool v)
            {
                if (SoundModule.Settings == null) return;
                SoundModule.Settings.ReceiverAuto = v;
                SoundModule.ScheduleSave();
            });
            AddLabel(L.T("On: the connection is opened when BatteryDock starts and stays ready, so the phone can connect again by itself."), 14, 230, 348, true, false).Height = Dpi.S(34);
            AddLabel(L.T("On the phone the PC then shows up as an audio device. Close connection releases only BatteryDock's own connection; one held by another app (for example the Store app) is left alone."), 14, 270, 348, true, false).Height = Dpi.S(52);
            if (!ok)
            {
                AddLabel(L.T("Needs Windows 10 version 2004 or later."), 14, 330, 348, true, false);
                devices.Enabled = false; refreshBtn.Enabled = false; openBtn.Enabled = false; closeBtn.Enabled = false; auto.Enabled = false;
            }
            onChanged = delegate { if (!IsDisposed) UpdateUi(); };
            BtReceiver.Changed += onChanged;
            UpdateUi();
        }

        protected override void Activated() { RefreshList(); } // one device query each time the page is shown

        void RefreshList()
        {
            if (listing || !BtReceiver.Supported) return;
            listing = true;
            listInfo.Text = L.T("Looking for paired devices...");
            BtReceiver.ListDevices(delegate(List<BtReceiver.Device> list, string err)
            {
                listing = false;
                if (IsDisposed) return;
                found = list;
                devices.Items.Clear();
                foreach (BtReceiver.Device d in list) devices.Items.Add(d.Name);
                string want = SoundModule.Settings == null ? "" : SoundModule.Settings.ReceiverId;
                int sel = -1;
                for (int i = 0; i < list.Count; i++) if (string.Equals(list[i].Id, want, StringComparison.OrdinalIgnoreCase)) sel = i;
                if (sel < 0 && list.Count > 0) sel = 0;
                devices.SelectedIndex = sel;
                listInfo.Text = err != null ? L.F("Could not list the devices: {0}", err)
                    : list.Count == 0 ? L.T("No paired device can send audio to this PC. Pair the phone in Settings > Bluetooth & devices first.") : "";
                UpdateUi();
            });
        }

        void OpenSelected()
        {
            int i = devices.SelectedIndex;
            if (i < 0 || i >= found.Count) return;
            BtReceiver.Device d = found[i];
            if (SoundModule.Settings != null) { SoundModule.Settings.ReceiverId = d.Id; SoundModule.Settings.ReceiverName = d.Name; SoundModule.ScheduleSave(); }
            BtReceiver.Open(d.Id, d.Name);
        }

        void UpdateUi()
        {
            BtReceiver.Phase p = BtReceiver.State;
            status.Text = BtReceiver.StatusText();
            bool ok = BtReceiver.Supported;
            openBtn.Enabled = ok && p != BtReceiver.Phase.Connecting && p != BtReceiver.Phase.Connected && found.Count > 0;
            closeBtn.Enabled = ok && p != BtReceiver.Phase.Idle && p != BtReceiver.Phase.Failed;
        }

        internal override void RefreshForTest()
        {
            if (BtReceiver.Supported && found.Count == 0)
                try { found = BtReceiver.ListDevicesForTest(5000); devices.Items.Clear(); foreach (BtReceiver.Device d in found) devices.Items.Add(d.Name); if (found.Count > 0) devices.SelectedIndex = 0; }
                catch (Exception) { }
            listInfo.Text = found.Count == 0 ? L.T("No paired device can send audio to this PC. Pair the phone in Settings > Bluetooth & devices first.") : "";
            UpdateUi();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) BtReceiver.Changed -= onChanged;
            base.Dispose(disposing);
        }
    }

    internal sealed class GeneralPage : SoundPage
    {
        bool loading;
        readonly ComboBox monitor;

        public GeneralPage()
        {
            Text = "General";
            SoundSettings s = SoundModule.Settings ?? new SoundSettings();
            loading = true;
            AddLabel(L.T("Taskbar widget"), 14, 10, 200, false, true);
            AddToggle(L.T("Show the media widget on the taskbar"), 14, 34, 348, s.WidgetEnabled, delegate(bool v) { S.WidgetEnabled = v; Apply(); });
            AddLabel(L.T("Position"), 14, 68, 110, false, false);
            AddCombo(130, 64, 232, L.T(SoundSettings.PositionNames), Array.IndexOf(SoundSettings.PositionModes, s.Position), delegate(int i) { S.Position = SoundSettings.PositionModes[Math.Max(0, i)]; Apply(); });
            AddLabel(L.T("Fine offset"), 14, 98, 110, false, false);
            AddSlider(130, 94, 232, 26, -300, 300, 2, s.OffsetX, delegate(float v) { S.OffsetX = (int)v; Apply(); });
            AddLabel(L.T("Monitor"), 14, 128, 110, false, false);
            monitor = AddCombo(130, 124, 232, MonitorNames(), Math.Min(s.Monitor, Screen.AllScreens.Length), delegate(int i) { S.Monitor = Math.Max(0, i); Apply(); });
            AddLabel(L.T("Hide widget"), 14, 158, 110, false, false);
            AddCombo(130, 154, 232, L.T(SoundSettings.HideNames), s.HideWhenIdle, delegate(int i) { S.HideWhenIdle = Math.Max(0, i); Apply(); });
            AddToggle(L.T("Expand on hover"), 14, 186, 348, s.ExpandOnHover, delegate(bool v) { S.ExpandOnHover = v; Apply(); });
            if (SoundModule.FullscreenProvider != null) // row mode: BatteryDock's "Hide in fullscreen" rule decides
                AddLabel(L.T("Fullscreen: follows BatteryDock > General > Hide in fullscreen."), 14, 218, 348, true, false);
            else
                AddToggle(L.T("Always on top, except fullscreen apps and games"), 14, 214, 348, s.TopmostExceptFullscreen, delegate(bool v) { S.TopmostExceptFullscreen = v; Apply(); });

            AddLabel(L.T("Design"), 14, 250, 200, false, true);
            AddLabel(L.T("Theme"), 14, 278, 110, false, false);
            AddCombo(130, 274, 232, L.T(SoundSettings.ThemeNames), Array.IndexOf(SoundSettings.ThemeModes, s.Theme), delegate(int i) { S.Theme = SoundSettings.ThemeModes[Math.Max(0, i)]; Apply(); });
            AddLabel(L.T("Frame"), 14, 308, 110, false, false);
            AddCombo(130, 304, 232, L.T(SoundSettings.FrameNames), Array.IndexOf(SoundSettings.FrameModes, s.Frame), delegate(int i) { S.Frame = SoundSettings.FrameModes[Math.Max(0, i)]; Apply(); });
            ThemedLabel op = AddLabel(L.F("Opacity {0}%", s.Opacity), 14, 338, 110, false, false);
            AddSlider(130, 334, 232, 26, 30, 100, 5, s.Opacity, delegate(float v) { S.Opacity = (int)v; op.Text = L.F("Opacity {0}%", (int)v); Apply(); });
            AddLabel(L.T("Show (the title only when it fits)"), 14, 368, 348, false, false);
            AddToggle(L.T("Icon"), 14, 390, 110, s.ShowIcon, delegate(bool v) { S.ShowIcon = v; Apply(); });
            AddToggle(L.T("Buttons"), 128, 390, 120, s.ShowButtons, delegate(bool v) { S.ShowButtons = v; Apply(); });
            AddToggle(L.T("Title"), 252, 390, 116, s.ShowTitle, delegate(bool v) { S.ShowTitle = v; Apply(); });
            ThemedLabel tw = AddLabel(L.F("Title width {0}", s.TitleWidth), 14, 424, 116, false, false);
            AddSlider(130, 420, 232, 26, 60, 400, 10, s.TitleWidth, delegate(float v) { S.TitleWidth = (int)v; tw.Text = L.F("Title width {0}", (int)v); Apply(); });
            ThemedLabel isz = AddLabel(L.F("Icon size {0}", s.IconSize), 14, 454, 116, false, false);
            AddSlider(130, 450, 232, 26, 16, 40, 1, s.IconSize, delegate(float v) { S.IconSize = (int)v; isz.Text = L.F("Icon size {0}", (int)v); Apply(); });
            AddLabel(L.T("Strip icon"), 14, 484, 110, false, false);
            AddCombo(130, 480, 232, L.T(SoundSettings.IconKindNames), Array.IndexOf(SoundSettings.IconKinds, s.IconKind), delegate(int i) { S.IconKind = SoundSettings.IconKinds[Math.Max(0, i)]; Apply(); });

            AddLabel(L.T("Startup"), 14, 520, 200, false, true);
            AddToggle(L.T("Start with Windows (shared BatteryDock setting)"), 14, 544, 348, SoundModule.GetStartWithWindows(), delegate(bool v) { SoundModule.SetStartWithWindows(v); });
            AddLabel(L.T("Moved the exe? Turn this off and on again so the entry points to the new location."), 14, 572, 348, true, false).Height = Dpi.S(34);

            if (SoundModule.LanguageModeGetter != null && SoundModule.LanguageModeSetter != null)
            {
                AddLabel(L.T("Language"), 14, 614, 200, false, true);
                AddLabel(L.T("Interface language"), 14, 642, 110, false, false);
                AddCombo(130, 638, 232, new[] { L.T("Automatic"), "English", "العربية" }, Math.Max(0, Math.Min(2, SoundModule.LanguageModeGetter())),
                    delegate(int i) { if (!loading) SoundModule.LanguageModeSetter(Math.Max(0, i)); });
            }
            loading = false;
        }

        static SoundSettings S { get { return SoundModule.Settings; } }

        void Apply() { if (!loading) SoundModule.ApplySettings(); }

        static string[] MonitorNames()
        {
            Screen[] all = Screen.AllScreens;
            var names = new string[all.Length + 1];
            names[0] = L.T("Primary monitor");
            for (int i = 0; i < all.Length; i++)
                names[i + 1] = L.F(all[i].Primary ? "Monitor {0} ({1}x{2}, primary)" : "Monitor {0} ({1}x{2})", i + 1, all[i].Bounds.Width, all[i].Bounds.Height);
            return names;
        }

        internal override void RefreshForTest() { GC.KeepAlive(monitor); }
    }

    // =====================================================================================
    //  Tabbed panel + popup window
    // =====================================================================================
    public sealed class SoundPanel : UserControl
    {
        readonly SoundPage[] pages;
        readonly HeaderBar header;
        readonly TabStrip strip;
        readonly Panel body;
        int current = -1;

        internal SoundPanel(SoundPage[] pages)
        {
            this.pages = pages;
            Font = new Font("Segoe UI", 9f);
            Size = new Size(Dpi.S(SoundPage.PageWidth + 24), Dpi.S(612));
            header = new HeaderBar();
            header.Dock = DockStyle.Top;
            header.Height = Dpi.S(52);
            header.CloseClicked += delegate { Form f = FindForm(); if (f != null) f.Hide(); };
            strip = new TabStrip();
            strip.Dock = DockStyle.Top;
            strip.Height = Dpi.S(40);
            foreach (SoundPage p in pages) strip.Items.Add(p.Text == "Equalizer" ? "EQ" : p.Text); // keys; drawn translated
            strip.SelectedChanged += delegate { Show(strip.Selected); };
            body = new Panel(); body.Paint += delegate(object bs, PaintEventArgs be) { Draw.PaintControlBackdrop(be.Graphics, body, SoundTheme.ForPanel(SoundModule.Settings)); };
            body.Dock = DockStyle.Fill;
            foreach (SoundPage p in pages) { p.Visible = false; p.Dock = DockStyle.Fill; body.Controls.Add(p); }
            Controls.Add(body);
            Controls.Add(strip);
            Controls.Add(header);
            Show(0);
        }

        internal sealed class HeaderBar : Control
        {
            public SoundTheme Theme = SoundTheme.Create("System", false);
            public event EventHandler CloseClicked;
            bool hoverClose;
            readonly Font fTitle, fSub;

            public HeaderBar()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                fTitle = new Font("Segoe UI Semibold", Dpi.Sf(14), GraphicsUnit.Pixel);
                fSub = new Font("Segoe UI", Dpi.Sf(11.5f), GraphicsUnit.Pixel);
            }

            Rectangle CloseRect() { return new Rectangle(L.Rtl ? Dpi.S(12) : Width - Dpi.S(42), Dpi.S(11), Dpi.S(30), Dpi.S(30)); }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                bool hc = CloseRect().Contains(e.Location);
                if (hc != hoverClose) { hoverClose = hc; Invalidate(); }
                Cursor = hc ? Cursors.Hand : Cursors.Default;
            }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hoverClose = false; Invalidate(); }
            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (e.Button == MouseButtons.Left && CloseRect().Contains(e.Location) && CloseClicked != null) CloseClicked(this, EventArgs.Empty);
            }
            protected override void OnPaintBackground(PaintEventArgs e) { Draw.PaintControlBackdrop(e.Graphics, this, Theme); }
            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                bool rtl = L.Rtl;
                Color ink = Draw.GlassInk(Theme.Dark);
                Color sub = Draw.GlassSub(Theme.Dark);
                var iconR = new RectangleF(rtl ? Width - Dpi.S(46) : Dpi.S(14), Dpi.S(10), Dpi.S(32), Dpi.S(32));
                using (var gp = new GraphicsPath())
                {
                    gp.AddEllipse(RectangleF.Inflate(iconR, Dpi.Sf(5), Dpi.Sf(5)));
                    using (var pb = new PathGradientBrush(gp))
                    {
                        pb.CenterColor = Color.FromArgb(Theme.Dark ? 85 : 50, 120, 210, 255);
                        pb.SurroundColors = new[] { Color.FromArgb(0, 120, 210, 255) };
                        g.FillPath(pb, gp);
                    }
                }
                Draw.GlassCard(g, iconR, Dpi.Sf(10), Theme.Dark, Dpi.Scale, true);
                Draw.Glyph(g, Glyph.Speaker, RectangleF.Inflate(iconR, -Dpi.Sf(7), -Dpi.Sf(7)), ink);
                MediaItem cur = SoundModule.Media == null ? null : SoundModule.Media.Current;
                string subText = cur != null ? L.F("Playing in {0}", cur.AppName) : L.T("Audio & Media");
                int tx = rtl ? Dpi.S(50) : Dpi.S(56);
                int tw = Width - Dpi.S(106);
                TextRenderer.DrawText(g, "BatteryDock Sound", fTitle, new Rectangle(tx, Dpi.S(8), tw, Dpi.S(20)), ink,
                    L.Flags(TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis));
                TextRenderer.DrawText(g, subText, fSub, new Rectangle(tx, Dpi.S(27), tw, Dpi.S(16)), sub,
                    L.Flags(TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis));
                Rectangle cr = CloseRect();
                Draw.GlassCard(g, new RectangleF(cr.X + 0.5f, cr.Y + 0.5f, cr.Width - 1f, cr.Height - 1f), cr.Height / 2f, Theme.Dark, Dpi.Scale, hoverClose);
                using (var pen = new Pen(hoverClose ? ink : sub, Math.Max(1.2f, 1.3f * Dpi.Scale)))
                {
                    int m = Dpi.S(10);
                    g.DrawLine(pen, cr.Left + m, cr.Top + m, cr.Right - m, cr.Bottom - m);
                    g.DrawLine(pen, cr.Right - m, cr.Top + m, cr.Left + m, cr.Bottom - m);
                }
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing) { fTitle.Dispose(); fSub.Dispose(); }
                base.Dispose(disposing);
            }
        }

        public string[] PageNames { get { var n = new string[pages.Length]; for (int i = 0; i < n.Length; i++) n[i] = pages[i].Text; return n; } }
        internal SoundPage[] Pages { get { return pages; } }
        public string CurrentPageName { get { return current >= 0 && current < pages.Length ? pages[current].Text : null; } }

        public void SelectPage(string name)
        {
            for (int i = 0; i < pages.Length; i++)
                if (string.Equals(pages[i].Text, name, StringComparison.OrdinalIgnoreCase) || string.Equals(strip.Items[i], name, StringComparison.OrdinalIgnoreCase)) { Show(i); return; }
        }

        void Show(int i)
        {
            if (i < 0 || i >= pages.Length || i == current) return;
            if (current >= 0) pages[current].Visible = false;
            current = i;
            strip.Selected = i;
            pages[i].Visible = true;
        }

        public void ApplyTheme(SoundTheme t)
        {
            BackColor = t.Back;
            body.BackColor = t.Back;
            header.Theme = t;
            header.Invalidate();
            strip.Theme = t;
            strip.Invalidate();
            foreach (SoundPage p in pages) p.ApplyTheme(t);
        }

        internal sealed class TabStrip : Control
        {
            public readonly List<string> Items = new List<string>();
            int selected, hover = -1;
            public SoundTheme Theme = SoundTheme.Create("System", false);
            public event EventHandler SelectedChanged;

            public TabStrip()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Font = new Font("Segoe UI Semibold", 9f);
            }

            public int Selected { get { return selected; } set { selected = value; Invalidate(); } }

            Rectangle ItemRect(int i)
            {
                int n = Math.Max(1, Items.Count);
                // label width + padding, the spare room shared equally (so a long label is not cut off)
                var tw = new int[n]; int sum = 0;
                for (int k = 0; k < Items.Count; k++) { tw[k] = TextRenderer.MeasureText(L.T(Items[k]), Font).Width + Dpi.S(8); sum += tw[k]; }
                int spare = Math.Max(0, Width - sum), x = 0;
                for (int s = 0; s < n; s++)
                {
                    int k = L.Rtl ? n - 1 - s : s; // item in this slot (right-to-left: first tab on the right)
                    int w = tw[k] + spare / n + (s == n - 1 ? spare % n : 0);
                    if (k == i) return new Rectangle(x, 0, w, Height);
                    x += w;
                }
                return Rectangle.Empty;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                int h = -1;
                for (int i = 0; i < Items.Count; i++) if (ItemRect(i).Contains(e.Location)) h = i;
                if (h != hover) { hover = h; Invalidate(); }
            }

            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = -1; Invalidate(); }

            protected override void OnMouseClick(MouseEventArgs e)
            {
                base.OnMouseClick(e);
                for (int i = 0; i < Items.Count; i++)
                    if (ItemRect(i).Contains(e.Location) && i != selected) { selected = i; Invalidate(); if (SelectedChanged != null) SelectedChanged(this, EventArgs.Empty); }
            }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                Draw.PaintControlBackdrop(e.Graphics, this, Theme);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var track = new RectangleF(Dpi.Sf(8), Dpi.Sf(5), Width - Dpi.Sf(16), Height - Dpi.Sf(10));
                Draw.GlassPillTrack(g, track, Theme.Dark, Dpi.Scale);
                Color ink = Draw.GlassInk(Theme.Dark);
                Color subInk = Draw.GlassSub(Theme.Dark);
                for (int i = 0; i < Items.Count; i++)
                {
                    Rectangle r = ItemRect(i);
                    var pill = new RectangleF(r.X + Dpi.Sf(3), Dpi.Sf(7), r.Width - Dpi.Sf(6), Height - Dpi.Sf(14));
                    if (i == selected)
                    {
                        using (GraphicsPath sp = Draw.Round(pill, pill.Height / 2f))
                        {
                            using (var sb = new LinearGradientBrush(RectangleF.Inflate(pill, 0, 1),
                                Color.FromArgb(Theme.Dark ? 68 : 225, 255, 255, 255),
                                Color.FromArgb(Theme.Dark ? 28 : 175, 255, 255, 255), LinearGradientMode.Vertical))
                                g.FillPath(sb, sp);
                            using (var pen = new Pen(Color.FromArgb(Theme.Dark ? 125 : 240, 255, 255, 255), Math.Max(1f, Dpi.Scale * 0.9f)))
                                g.DrawPath(pen, sp);
                        }
                    }
                    else if (i == hover) Draw.FillRound(g, Color.FromArgb(Theme.Dark ? 24 : 90, 255, 255, 255), pill, pill.Height / 2f);
                    TextRenderer.DrawText(g, L.T(Items[i]), Font, r, i == selected ? ink : subInk,
                        L.Flags(TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis));
                }
            }
        }
    }

    internal sealed class SoundPopup : Form
    {
        internal Bitmap Backdrop;

        public SoundPopup()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            KeyPreview = true;
            Text = "BatteryDock Sound";
            Padding = new Padding(1);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = SoundTheme.ForPanel(SoundModule.Settings).Border;
        }

        internal void RefreshBackdrop()
        {
            if (Backdrop != null) { Backdrop.Dispose(); Backdrop = null; }
            if (Width <= 0 || Height <= 0) return;
            SoundTheme t = SoundTheme.ForPanel(SoundModule.Settings);
            Backdrop = Draw.CaptureBackdrop(new Rectangle(Location, Size), Dpi.Scale, 22, t.Dark, Visible ? Handle : IntPtr.Zero);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Draw.PaintControlBackdrop(e.Graphics, this, SoundTheme.ForPanel(SoundModule.Settings));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            SoundTheme t = SoundTheme.ForPanel(SoundModule.Settings);
            using (GraphicsPath p = Draw.Round(new RectangleF(0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f), Dpi.Sf(12)))
            using (var pen = new Pen(Color.FromArgb(t.Dark ? 65 : 195, 255, 255, 255), 1f))
                e.Graphics.DrawPath(pen, p);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Backdrop != null) { Backdrop.Dispose(); Backdrop = null; }
            base.Dispose(disposing);
        }

        public void Attach(SoundPanel panel)
        {
            if (panel.Parent == this) return;
            ClientSize = new Size(panel.Width + 2, panel.Height + 2);
            panel.Dock = DockStyle.Fill;
            Controls.Add(panel);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2; // DWMWCP_ROUND (Windows 11)
            try { Native.DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
        }

        public void ShowNear(Rectangle anchor)
        {
            Screen sc = anchor.Width > 0 ? Screen.FromRectangle(anchor) : Screen.FromPoint(Cursor.Position);
            Rectangle wa = sc.WorkingArea;
            int gap = Dpi.S(8);
            int x, y;
            if (anchor.Width > 0) { x = anchor.Right - Width; y = Math.Min(anchor.Top, wa.Bottom) - Height - gap; }
            else { Point c = Cursor.Position; x = c.X - Width / 2; y = wa.Bottom - Height - gap; }
            x = Math.Max(wa.Left + gap, Math.Min(x, wa.Right - Width - gap));
            y = Math.Max(wa.Top + gap, Math.Min(y, wa.Bottom - Height - gap));
            Location = new Point(x, y);
            RefreshBackdrop();
            Invalidate(true);
            if (!Visible) Show();
            Activate();
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Hide(); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Hide();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            base.OnFormClosing(e);
        }
    }

    // =====================================================================================
    //  Taskbar media strip (layered, per-pixel alpha, owner drawn, no timers while idle).
    //  Default look (user reference): frameless floating strip in the taskbar row:
    //  [app icon of the playing app] [prev] [play/pause] [next]  - docked right of the BatteryDock
    //  battery capsule, left of Start. The title is drawn inline only when it fits; otherwise a
    //  small hover card shows title/artist ("expand on hover"). The host can place it (see SoundModule
    //  WidgetPlacer / WidgetLeftNeighbor / WidgetBoundsChanged).
    // =====================================================================================
    internal sealed class TaskbarWidget : Form
    {
        enum Part { Art, Prev, Play, Next, Title }
        struct Hit { public Part Part; public Rectangle Rect; public Hit(Part p, Rectangle r) { Part = p; Rect = r; } }

        readonly List<Hit> hits = new List<Hit>();
        readonly System.Windows.Forms.Timer hoverTimer, relocateTimer, idleHideTimer;
        readonly ContextMenuStrip menu;
        readonly WinEventProc fgProc;
        readonly HoverCard card;
        IntPtr fgHook;
        bool shown, titleInline, idleHideExpired;
        int hot = -1;
        IntPtr taskbar;
        Rectangle tbRect, startRect, widgetsRect;
        bool startLookupBusy;
        Rectangle current;
        bool hostVisible = true;   // row mode: the host's SetVisible
        int rowHeight;             // row mode: height of the host's taskbar row
        int lastMeasured = -1;     // row mode: width last reported to the host

        public event EventHandler BoundsChanged;
        static SoundSettings S { get { return SoundModule.Settings; } }
        /// <summary>Previews / tests only: drawn instead of the live media session when set.</summary>
        internal static MediaItem PreviewItem { get; set; }

        public TaskbarWidget()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "BatteryDock media";
            Bounds = new Rectangle(-32000, -32000, 10, 10);
            card = new HoverCard();
            hoverTimer = new System.Windows.Forms.Timer();
            hoverTimer.Interval = 380;
            hoverTimer.Tick += delegate { hoverTimer.Stop(); ShowCard(); };
            relocateTimer = new System.Windows.Forms.Timer();
            relocateTimer.Interval = 700;
            relocateTimer.Tick += delegate { relocateTimer.Stop(); Relocate(true); };
            idleHideTimer = new System.Windows.Forms.Timer();
            idleHideTimer.Interval = 3000;
            idleHideTimer.Tick += delegate { idleHideTimer.Stop(); idleHideExpired = true; UpdateState(); };
            menu = BuildMenu();
            fgProc = OnForeground;
            fgHook = Native.SetWinEventHook(3, 3, IntPtr.Zero, fgProc, 0, 0, 0 /*EVENT_SYSTEM_FOREGROUND, OUTOFCONTEXT*/);
            GC.KeepAlive(Handle);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style = Native.WS_POPUP;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        /// <summary>Current on-screen rectangle, Rectangle.Empty while hidden.</summary>
        public Rectangle CurrentBounds { get { return current; } }
        internal Rectangle StartRect { get { return startRect; } }
        internal Rectangle WidgetsRect { get { return widgetsRect; } }
        internal Rectangle TaskbarRect { get { return tbRect; } }
        internal bool TitleInline { get { return titleInline; } }

        ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            ToolStripItem open = m.Items.Add("", null, delegate { SoundModule.ShowPanel("Playing"); });
            ToolStripItem vol = m.Items.Add("", null, delegate { SoundModule.ShowPanel("Volume"); });
            ToolStripItem eqPage = m.Items.Add("", null, delegate { SoundModule.ShowPanel("Equalizer"); });
            m.Items.Add(new ToolStripSeparator());
            var eq = new ToolStripMenuItem("");
            eq.Click += delegate { EqModule.SetEnabled(!EqModule.Enabled); };
            var games = new ToolStripMenuItem("");
            games.Click += delegate { EqModule.SetActive(EqModule.GamesName, true); };
            var music = new ToolStripMenuItem("");
            music.Click += delegate { EqModule.SetActive(EqModule.MusicName, true); };
            m.Items.Add(eq); m.Items.Add(games); m.Items.Add(music);
            m.Items.Add(new ToolStripSeparator());
            ToolStripItem settings = m.Items.Add("", null, delegate { SoundModule.ShowPanel("General"); });
            ToolStripItem hide = m.Items.Add("", null, delegate { S.WidgetEnabled = false; SoundModule.ApplySettings(); });
            var exit = new ToolStripMenuItem("");
            exit.Click += delegate { if (SoundModule.ExitRequested != null) SoundModule.ExitRequested(); };
            m.Items.Add(exit);
            m.Opening += delegate
            {
                // texts are set on every opening so a language change applies without rebuilding the menu
                m.RightToLeft = L.Rtl ? RightToLeft.Yes : RightToLeft.No;
                open.Text = L.T("Open sound panel");
                vol.Text = L.T("Volume && apps");
                eqPage.Text = L.T("Equalizer");
                eq.Text = L.T("Equalizer on");
                games.Text = L.T("EQ profile: Games");
                music.Text = L.T("EQ profile: Music");
                settings.Text = L.T("Widget settings");
                hide.Text = L.T("Hide widget");
                exit.Text = L.T("Exit");
                eq.Checked = EqModule.Enabled;
                games.Checked = EqModule.Active == EqModule.GamesName;
                music.Checked = EqModule.Active == EqModule.MusicName;
                exit.Visible = SoundModule.ExitRequested != null;
            };
            return m;
        }

        void OnForeground(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            // Re-assert z-order after the taskbar (or anything) was activated. Event driven, no polling.
            if (shown && IsHandleCreated)
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }

        /// <summary>Called on window create/destroy shell events: the centered Start button may have moved.</summary>
        public void TaskbarMayHaveChanged()
        {
            if (!shown || !NeedsStart()) return;
            relocateTimer.Stop();
            relocateTimer.Start(); // one-shot, debounced
        }

        public void Relocate(bool lookupStart)
        {
            taskbar = TaskbarLayout.FindTaskbar(S.Monitor);
            tbRect = TaskbarLayout.RectOf(taskbar);
            if (lookupStart && !startLookupBusy && NeedsStart())
            {
                startLookupBusy = true;
                IntPtr tb = taskbar;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Rectangle st, wd;
                    TaskbarLayout.FindButtons(tb, out st, out wd);
                    SoundModule.Post(delegate { startLookupBusy = false; startRect = st; widgetsRect = wd; UpdateState(); });
                });
            }
            UpdateState();
        }

        bool NeedsStart()
        {
            if (Docked) return false;
            if (SoundModule.WidgetPlacer != null) return S.ShowTitle; // row mode: only the Widgets button rect (title fit test)
            if (SoundModule.WidgetLeftNeighbor.Width > 0) return false;
            return S.Position == "LeftOfStart" || (S.Position == "Auto" && TaskbarLayout.CenterAligned());
        }

        static bool RowMode { get { return SoundModule.WidgetPlacer != null; } }
        static bool Docked { get { return SoundModule.DockLimit >= 0; } }
        static bool DockGlass { get { return Docked && GlassFrame; } }

        /// <summary>Keep a visible strip through brief session / playback gaps between tracks.</summary>
        bool HasContent()
        {
            if (!S.WidgetEnabled) { idleHideTimer.Stop(); return false; }
            MediaHub m = SoundModule.Media;
            bool idle = (S.HideWhenIdle == 1 && (m == null || m.Items.Count == 0)) ||
                        (S.HideWhenIdle == 2 && (m == null || !m.AnyPlaying));
            if (!idle)
            {
                idleHideTimer.Stop();
                idleHideExpired = false;
                return true;
            }
            if (!shown || idleHideExpired) return false;
            // One-shot grace period, never restarted by timeline events; no idle polling.
            if (!idleHideTimer.Enabled) idleHideTimer.Start();
            return true;
        }

        bool ShouldShow()
        {
            if (!HasContent()) return false;
            if (RowMode) return hostVisible; // the host hides the whole row for fullscreen games (its "Hide in fullscreen" rule)
            if (S.TopmostExceptFullscreen && SoundModule.FullscreenActive) return false;
            return tbRect.Width > 0;
        }

        float K
        {
            get
            {
                int h = RowMode && rowHeight > 0 ? rowHeight : (tbRect.Height > 0 ? tbRect.Height : Dpi.S(48));
                return Math.Max(1, h) / 48f;
            }
        }
        int Gap { get { return (int)Math.Round(SoundModule.WidgetGap * K); } }

        // ------------------------------------------------------------ row mode (BatteryDock taskbar row)
        /// <summary>Width (physical px) for the host's row; 0 = no slot. Title inline only when it fits.</summary>
        internal int MeasureForRow(int height)
        {
            if (height > 0) rowHeight = height;
            lastMeasured = RowWidth();
            return lastMeasured;
        }

        int RowWidth()
        {
            if (!HasContent()) return 0;
            int compact = Measure(false).Width;
            if (Docked)
            {
                if (compact > SoundModule.DockLimit) return 0;
                if (S.ShowTitle)
                {
                    int titled = Measure(true).Width;
                    if (titled <= SoundModule.DockLimit) return titled;
                    Measure(false); // keep the hit boxes in sync with the compact bitmap
                }
                return compact;
            }
            if (!S.ShowTitle) return compact;
            int full = Measure(true).Width;
            // free room left of the row (pill) with hysteresis: the current layout already contains the
            // title when lastMeasured > compact, so it only needs to keep a margin then.
            Rectangle pill = SoundModule.RowPillBounds;
            if (pill.Width <= 0) return compact;
            IntPtr tb = TaskbarLayout.FindTaskbarAt(new Point(pill.Left + pill.Width / 2, pill.Top + pill.Height / 2));
            Rectangle tr = TaskbarLayout.RectOf(tb);
            int left = tr.Width > 0 ? tr.Left : pill.Left;
            if (widgetsRect.Width > 0 && widgetsRect.Right < pill.Left && widgetsRect.Left < tr.Left + tr.Width / 3) left = widgetsRect.Right;
            int free = pill.Left - left, margin = 4 * Gap;
            bool titleNow = lastMeasured > compact;
            bool fits = titleNow ? free >= margin : free >= (full - compact) + margin;
            return fits ? full : compact;
        }

        internal void SetHostVisible(bool v)
        {
            if (hostVisible == v) return;
            hostVisible = v;
            if (!v) hoverTimer.Stop();
            UpdateState();
        }

        internal void AssertTopmost()
        {
            if (shown && IsHandleCreated)
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }

        public void UpdateState()
        {
            if (IsDisposed) return;
            if (RowMode && RowWidth() != lastMeasured) SoundModule.RequestRowLayout(); // host re-measures, then calls Place
            if (!ShouldShow())
            {
                idleHideTimer.Stop();
                if (shown) { Hide(); shown = false; }
                card.Hide();
                SetCurrent(Rectangle.Empty);
                return;
            }
            Size compact = Measure(false), full = Measure(true);
            bool withTitle;
            Rectangle r;
            if (SoundModule.WidgetPlacer != null)
            {
                Rectangle granted = SoundModule.WidgetPlacer(S.ShowTitle ? full : compact);
                if (granted.Width <= 0 || granted.Height <= 0)
                {
                    idleHideTimer.Stop();
                    if (shown) { Hide(); shown = false; }
                    card.Hide();
                    SetCurrent(Rectangle.Empty);
                    return;
                }
                withTitle = S.ShowTitle && granted.Width >= full.Width;
                Size sz = withTitle ? full : compact;
                r = new Rectangle(granted.X, granted.Y + (granted.Height - sz.Height) / 2, sz.Width, sz.Height);
            }
            else
            {
                withTitle = S.ShowTitle && Fits(Place(full));
                r = Place(withTitle ? full : compact);
            }
            titleInline = withTitle;
            // Media.Changed also fires for timeline ticks (several per second while a track plays), which the
            // strip does not show: repaint only when something drawn changed.
            string key = RenderKey(withTitle, r);
            if (shown && key == presentedKey)
            {
                if (!withTitle) LayoutParts(false);
                SetCurrent(r);
                if (card.Visible) ShowCard();
                return;
            }
            Bitmap bmp = RenderBitmap(withTitle);
            try
            {
                if (!shown) { Show(); shown = true; }
                Layered.Present(this, bmp, r.X, r.Y, (byte)(S.Opacity * 255 / 100));
                presentedKey = key;
            }
            finally { bmp.Dispose(); }
            SetCurrent(r);
            if (card.Visible) ShowCard();
        }

        string presentedKey;

        /// <summary>Everything the strip bitmap depends on (not the timeline position, which it does not draw).</summary>
        string RenderKey(bool withTitle, Rectangle r)
        {
            SoundTheme t = SoundTheme.ForTaskbar(S);
            MediaItem cur = PreviewItem ?? (SoundModule.Media == null ? null : SoundModule.Media.Current);
            var sb = new StringBuilder(160);
            sb.Append(r.ToString()).Append('|').Append(withTitle).Append('|').Append(hot).Append('|').Append(rowHeight).Append('|')
              .Append(S.Frame).Append('|').Append(S.Opacity).Append('|').Append(S.IconKind).Append('|').Append(S.ShowIcon).Append(S.ShowButtons).Append(S.ShowTitle).Append('|')
              .Append(S.TitleWidth).Append('|').Append(S.IconSize).Append('|').Append(t.Dark).Append('|').Append(t.Accent.ToArgb()).Append('|').Append(L.Arabic);
            sb.Append('|').Append(Docked).Append('|').Append(SoundModule.DockDark);
            if (cur != null)
                sb.Append('|').Append(cur.Title).Append('\u0001').Append(cur.Artist).Append('\u0001').Append(cur.AppName).Append('|').Append(cur.IsPlaying)
                  .Append(cur.CanPrev).Append(cur.CanNext).Append('|').Append(cur.Art == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(cur.Art))
                  .Append('|').Append(cur.AppIcon == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(cur.AppIcon));
            return sb.ToString();
        }

        void SetCurrent(Rectangle r)
        {
            if (r == current) return;
            current = r;
            if (BoundsChanged != null) BoundsChanged(this, EventArgs.Empty);
        }

        /// <summary>Does the strip (with title) fit between its left limit and its right anchor?</summary>
        bool Fits(Rectangle r)
        {
            int gap = Gap;
            Rectangle nb = SoundModule.WidgetLeftNeighbor;
            if (nb.Width > 0) // docked right of the host capsule: must stay left of Start (when known)
                return startRect.Width <= 0 || r.Right + gap <= startRect.Left;
            string mode = ResolvedMode();
            if (mode == "LeftOfStart")
            {
                int left = tbRect.Left;
                if (widgetsRect.Width > 0 && widgetsRect.Right < r.Right) left = widgetsRect.Right;
                return r.Left - (int)(SoundModule.WidgetReservedLeft * K) - gap >= left;
            }
            if (mode == "LeftEdge") return startRect.Width <= 0 ? r.Right < tbRect.Left + tbRect.Width / 3 : r.Right + gap <= startRect.Left;
            return r.Left >= tbRect.Left + tbRect.Width / 2; // near tray: assume icons stay in the left half
        }

        string ResolvedMode()
        {
            string mode = S.Position;
            if (mode == "Auto") mode = TaskbarLayout.CenterAligned() ? (startRect.Width > 0 ? "LeftOfStart" : "LeftEdge") : "NearTray";
            if (mode == "LeftOfStart" && startRect.Width <= 0) mode = "LeftEdge";
            return mode;
        }

        Rectangle Place(Size size)
        {
            float k = K;
            int y = tbRect.Top + (tbRect.Height - size.Height) / 2;
            int gap = Gap;
            int x;
            Rectangle nb = SoundModule.WidgetLeftNeighbor;
            if (nb.Width > 0) x = nb.Right + gap;
            else
            {
                string mode = ResolvedMode();
                if (mode == "LeftOfStart") x = startRect.Left - gap - size.Width;
                else if (mode == "NearTray")
                {
                    Rectangle tray = TaskbarLayout.TrayRect(taskbar);
                    int right = tray.Width > 0 ? tray.Left : tbRect.Right - (int)(300 * k);
                    x = right - gap - size.Width;
                }
                else x = (widgetsRect.Width > 0 && widgetsRect.Left < tbRect.Left + tbRect.Width / 3 ? widgetsRect.Right : tbRect.Left) + gap;
                x += (int)(S.OffsetX * k);
            }
            x = Math.Max(tbRect.Left, Math.Min(x, tbRect.Right - size.Width));
            return new Rectangle(x, y, size.Width, size.Height);
        }

        /// <summary>Lays out the parts (fills 'hits') and returns the strip size.</summary>
        static bool GlassFrame { get { return S.Frame == "Glass"; } }

        /// <summary>Liquid Glass: margin around the capsule body for its soft shadow (3 px at a 48 px taskbar).</summary>
        int GlassMargin { get { return GlassFrame ? (int)Math.Round((DockGlass ? 2 : 3) * K) : 0; } }

        Size LayoutParts(bool withTitle)
        {
            float k = K;
            bool glass = GlassFrame;
            // Glass: 38 px row = 32 px capsule body (the battery pills' glass body height) + 3 px shadow room
            int h = (int)Math.Round((DockGlass ? 36 : glass ? 38 : 34) * k);
            int m = GlassMargin, bodyH = h - 2 * m;
            int icon = Math.Min(h - (int)(6 * k), (int)(S.IconSize * k));
            if (glass) icon = Math.Min(icon, bodyH - (int)Math.Round(8 * k));
            if (DockGlass) icon = Math.Min(bodyH - (int)Math.Round(4 * k), (int)Math.Round(S.IconSize * k));
            int btn = (int)Math.Round((DockGlass ? 30 : 28) * k);
            int pad = (int)(5 * k);
            int titleW = (int)Math.Round(S.TitleWidth * k);
            bool showIcon = S.ShowIcon || !S.ShowButtons;
            hits.Clear();
            int x = RowMode ? (int)Math.Round(1 * k) : pad; // row mode: flush with the slot -> exactly the host's gap to the pill
            if (glass) x = m + (showIcon ? Math.Max((int)Math.Round(4 * k), (bodyH - icon) / 2) : (int)Math.Round(6 * k)); // icon concentric with the round end
            if (DockGlass && showIcon) x = m + (bodyH - icon) / 2;
            if (showIcon) { hits.Add(new Hit(Part.Art, new Rectangle(x, (h - icon) / 2, icon, icon))); x += icon + pad; }
            if (S.ShowButtons)
            {
                hits.Add(new Hit(Part.Prev, new Rectangle(x, (h - btn) / 2, btn, btn))); x += btn;
                hits.Add(new Hit(Part.Play, new Rectangle(x, (h - btn) / 2, btn, btn))); x += btn;
                hits.Add(new Hit(Part.Next, new Rectangle(x, (h - btn) / 2, btn, btn))); x += btn;
                x += pad;
            }
            if (withTitle) { hits.Add(new Hit(Part.Title, new Rectangle(x, m, titleW, h - 2 * m))); x += titleW + pad; } // glass: the two lines sit inside the body
            if (glass) x += (int)Math.Round(5 * k) + m; // room before the round end + shadow
            return new Size(Math.Max(x, h), h);
        }

        Size Measure(bool withTitle) { return LayoutParts(withTitle); }

        /// <summary>Draws the strip into a new 32bpp bitmap (also used by the test harness).</summary>
        internal Bitmap RenderBitmap(bool withTitle)
        {
            Size size = LayoutParts(withTitle);
            int w = size.Width, h = size.Height;
            float k = K;
            SoundTheme t = SoundTheme.ForTaskbar(S);
            MediaItem cur = PreviewItem ?? (SoundModule.Media == null ? null : SoundModule.Media.Current);
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality; // pixel edges on whole coordinates: the 0.5-offset frames and snapped bars stay crisp
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAlias; // unhinted grayscale: smooth glyphs on the per-pixel-alpha surface (ClearType cannot be used there)
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                // nearly invisible but hit-testable (glass: alpha 1, so no faint box shows around the capsule on a see-through taskbar)
                g.Clear(S.Frame == "Glass" ? Color.FromArgb(1, 0, 0, 0) : Color.FromArgb(8, t.Back));
                var all = new RectangleF(0.5f, 0.5f, w - 1, h - 1);
                float rad = h / 2f;
                if (DockGlass)
                {
                    int inset = GlassMargin;
                    var body = new RectangleF(inset, inset, w - 2 * inset, h - 2 * inset);
                    bool dark = SoundModule.DockDark;
                    Draw.FillRound(g, dark ? Color.FromArgb(26, Color.White) : Color.FromArgb(116, Color.White), body, body.Height / 2);
                    Draw.StrokeRound(g, dark ? Color.FromArgb(84, 229, 241, 250) : Color.FromArgb(56, 43, 65, 85),
                        Math.Max(1f, k), body, body.Height / 2);
                }
                else switch (S.Frame)
                {
                    case "Framed":
                        Draw.FillRound(g, Color.FromArgb(225, t.Card), all, rad);
                        Draw.StrokeRound(g, Color.FromArgb(200, t.Border), 1f, all, rad);
                        break;
                    case "Capsules":
                        foreach (Rectangle gr in Groups()) Draw.FillRound(g, Color.FromArgb(215, t.Card), new RectangleF(gr.X + 0.5f, 1.5f * k, gr.Width - 1, h - 3 * k), (h - 3 * k) / 2);
                        break;
                    case "Neon":
                        Draw.FillRound(g, Color.FromArgb(200, 12, 12, 16), all, rad);
                        for (int i = 4; i >= 1; i--) Draw.StrokeRound(g, Color.FromArgb(24 + (4 - i) * 12, t.Accent), i * 2f * k, new RectangleF(2 * k, 2 * k, w - 4 * k, h - 4 * k), rad - 2 * k);
                        Draw.StrokeRound(g, Color.FromArgb(240, ControlPaint.Light(t.Accent, 0.4f)), 1.2f * k, new RectangleF(2 * k, 2 * k, w - 4 * k, h - 4 * k), rad - 2 * k);
                        break;
                    case "Glass": // frosted Liquid Glass capsule with album-art ambient glow & progress line
                        {
                            int m = GlassMargin;
                            var body = new RectangleF(m, m, w - 2 * m, h - 2 * m);
                            Draw.Glass(g, body, body.Height / 2f, t.Dark, k, 0.95f, true);
                            if (cur != null)
                            {
                                Color glow = ArtGlowColor(cur, t.Accent);
                                using (GraphicsPath gp = Draw.Round(body, body.Height / 2f))
                                {
                                    GraphicsState prevState = g.Save();
                                    g.SetClip(gp, CombineMode.Intersect);
                                    var aura = new RectangleF(body.X - body.Height * 0.4f, body.Y - body.Height * 0.1f, body.Width * 0.72f, body.Height * 1.4f);
                                    using (var ap = new GraphicsPath())
                                    {
                                        ap.AddEllipse(aura);
                                        using (var pb = new PathGradientBrush(ap))
                                        {
                                            pb.CenterPoint = new PointF(body.X + body.Height * 0.7f, body.Y + body.Height * 0.65f);
                                            pb.CenterColor = Color.FromArgb(t.Dark ? 72 : 48, glow);
                                            pb.SurroundColors = new[] { Color.FromArgb(0, glow) };
                                            g.FillPath(pb, ap);
                                        }
                                    }
                                    g.Restore(prevState);
                                }
                                double dur = cur.Duration.TotalSeconds;
                                float frac = dur > 1.0 ? Math.Max(0.02f, Math.Min(1f, (float)(cur.LivePosition.TotalSeconds / dur))) : (cur.IsPlaying ? 0.55f : 0f);
                                if (frac > 0f)
                                {
                                    float padX = body.Height * 0.42f;
                                    float lx = body.X + padX, lw = Math.Max(8f, body.Width - 2f * padX), ly = body.Bottom - 2.1f * k;
                                    using (var track = new Pen(Color.FromArgb(t.Dark ? 36 : 28, 255, 255, 255), Math.Max(1f, 1.2f * k)))
                                        g.DrawLine(track, lx, ly, lx + lw, ly);
                                    float px = lx + lw * frac;
                                    using (var prog = new Pen(Color.FromArgb(220, glow), Math.Max(1f, 1.5f * k)))
                                        g.DrawLine(prog, lx, ly, px, ly);
                                    float ds = Math.Max(3f, 3.6f * k);
                                    using (var halo = new SolidBrush(Color.FromArgb(95, glow)))
                                        g.FillEllipse(halo, px - ds, ly - ds, ds * 2f, ds * 2f);
                                    using (var dot = new SolidBrush(Color.FromArgb(245, 255, 240, 230)))
                                        g.FillEllipse(dot, px - ds * 0.5f, ly - ds * 0.5f, ds, ds);
                                }
                            }
                            break;
                        }
                    default: // Frameless (floating): nothing behind the content except the hover highlight
                        break;
                }
                bool glass = S.Frame == "Glass";
                Color fg = glass ? Draw.GlassInk(t.Dark) : (S.Frame == "Neon" || (S.Frame == "Frameless" && t.Dark) ? Color.White : t.Fore);
                Color sub = glass ? Draw.GlassSub(t.Dark) : (S.Frame == "Neon" ? Color.FromArgb(200, 200, 210) : t.Sub);
                if (DockGlass)
                {
                    fg = SoundModule.DockDark ? Color.White : Color.FromArgb(19, 33, 48);
                    sub = SoundModule.DockDark ? Color.FromArgb(222, 230, 239) : Color.FromArgb(66, 79, 99);
                }
                for (int i = 0; i < hits.Count; i++)
                {
                    Hit hit = hits[i];
                    Rectangle r = hit.Rect;
                    if (i == hot && hit.Part != Part.Title && glass)
                    {
                        // soft round "press" spot inside the glass instead of a square
                        float d = Math.Min(r.Width, h - 2 * GlassMargin - 6 * k);
                        var spot = new RectangleF(r.X + (r.Width - d) / 2f, r.Y + (r.Height - d) / 2f, d, d);
                        Draw.FillRound(g, t.Dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0), spot, d / 2f);
                    }
                    else if (i == hot && hit.Part != Part.Title)
                        using (var hb = new SolidBrush(Color.FromArgb(48, fg))) Draw.FillRound(g, hb.Color, new RectangleF(r.X - 1 * k, r.Y + 1 * k, r.Width + 2 * k, r.Height - 2 * k), 4 * k);
                    switch (hit.Part)
                    {
                        case Part.Art: DrawIcon(g, cur, r, t, k); break;
                        case Part.Prev: DrawBtn(g, Glyph.Prev, r, fg, cur != null && cur.CanPrev); break;
                        case Part.Next: DrawBtn(g, Glyph.Next, r, fg, cur != null && cur.CanNext); break;
                        case Part.Play: DrawBtn(g, cur != null && cur.IsPlaying ? Glyph.Pause : Glyph.Play, r, fg, cur != null); break;
                        case Part.Title: DrawTitle(g, cur, r, fg, sub, k); break;
                    }
                }
            }
            return bmp;
        }

        IEnumerable<Rectangle> Groups()
        {
            int pad = (int)(5 * K);
            Rectangle buttons = Rectangle.Empty;
            foreach (Hit h in hits)
            {
                if (h.Part == Part.Prev || h.Part == Part.Play || h.Part == Part.Next)
                    buttons = buttons.IsEmpty ? h.Rect : Rectangle.Union(buttons, h.Rect);
                else
                {
                    Rectangle r = h.Rect;
                    yield return new Rectangle(r.X - pad / 2, 0, r.Width + pad, r.Height);
                }
            }
            if (!buttons.IsEmpty) yield return new Rectangle(buttons.X - pad / 2, 0, buttons.Width + pad, buttons.Height);
        }

        // Pre-resampled copy of the icon / album art at the strip's size: rebuilt only when the source or size
        // changes, so every repaint is a 1:1 copy instead of a 64px -> 24px bicubic pass.
        Image glowSrc; Color glowColor;
        Color ArtGlowColor(MediaItem cur, Color fallback)
        {
            if (cur == null || cur.Art == null) return fallback;
            if (ReferenceEquals(cur.Art, glowSrc)) return glowColor;
            glowSrc = cur.Art;
            try
            {
                Bitmap b = cur.Art;
                long sr = 0, sg = 0, sb = 0; int n = 0;
                int stepX = Math.Max(1, b.Width / 6), stepY = Math.Max(1, b.Height / 6);
                for (int x = stepX / 2; x < b.Width; x += stepX)
                    for (int y = stepY / 2; y < b.Height; y += stepY)
                    {
                        Color c = b.GetPixel(x, y);
                        if (c.A < 40) continue;
                        int max = Math.Max(c.R, Math.Max(c.G, c.B));
                        int min = Math.Min(c.R, Math.Min(c.G, c.B));
                        int w = 1 + (max - min) / 32;
                        sr += c.R * w; sg += c.G * w; sb += c.B * w; n += w;
                    }
                if (n > 0)
                {
                    int r = (int)Math.Min(255, sr / n + 25), gr = (int)Math.Min(255, sg / n + 15), bl = (int)Math.Min(255, sb / n + 10);
                    glowColor = Color.FromArgb(r, gr, bl);
                    return glowColor;
                }
            }
            catch { }
            glowColor = fallback;
            return glowColor;
        }

                Image thumbSrc; int thumbSize; bool thumbRound; float thumbRadius; Bitmap thumb;

        Bitmap Thumb(Image src, int size, bool round, float k)
        {
            float radius = round ? (DockGlass ? size / 2f : GlassFrame ? 6 * k : 4 * k) : 0; // album art: softer corners inside the glass capsule
            if (thumb == null || !ReferenceEquals(src, thumbSrc) || thumbSize != size || thumbRound != round || thumbRadius != radius)
            {
                if (thumb != null) thumb.Dispose();
                thumb = null; thumbSrc = src; thumbSize = size; thumbRound = round; thumbRadius = radius;
                try { thumb = Draw.Thumb(src, size, radius); } catch { }
            }
            return thumb;
        }

        void DrawIcon(Graphics g, MediaItem cur, Rectangle r, SoundTheme t, float k)
        {
            Bitmap appIcon = cur == null ? null : cur.AppIcon;
            if (S.IconKind == "App" && appIcon != null) { DrawThumb(g, appIcon, r, false, k); return; }
            using (GraphicsPath p = Draw.Round(r, DockGlass ? r.Width / 2f : 4 * k))
            {
                if (cur != null && cur.Art != null) { DrawThumb(g, cur.Art, r, true, k); return; }
                if (appIcon != null) { DrawThumb(g, appIcon, r, false, k); return; }
                if (DockGlass)
                {
                    using (var tint = new LinearGradientBrush(r, Color.FromArgb(79, 126, 165), Color.FromArgb(24, 40, 76), LinearGradientMode.ForwardDiagonal))
                        g.FillPath(tint, p);
                }
                else using (var b = new SolidBrush(t.Accent)) g.FillPath(b, p);
                float s = r.Width * 0.6f;
                Draw.Glyph(g, Glyph.Music, new RectangleF(r.X + (r.Width - s) / 2, r.Y + (r.Height - s) / 2, s, s), Color.White);
            }
        }

        static void DrawTitle(Graphics g, MediaItem cur, Rectangle r, Color fg, Color sub, float k)
        {
            string l1 = cur == null ? L.T("Nothing playing") : (cur.Title.Length > 0 ? cur.Title : cur.AppName);
            string l2 = cur == null ? "" : (cur.Artist.Length > 0 ? cur.Artist : cur.AppName);
            using (var f1 = new Font("Segoe UI Semibold", (DockGlass ? 12.5f : 11.5f) * k, GraphicsUnit.Pixel))
            using (var f2 = new Font("Segoe UI", (DockGlass ? 11.5f : 10.5f) * k, GraphicsUnit.Pixel))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap))
            using (var b1 = new SolidBrush(fg))
            using (var b2 = new SolidBrush(sub))
            {
                sf.Trimming = StringTrimming.EllipsisCharacter;
                sf.LineAlignment = StringAlignment.Center;
                if (DockGlass && l1.Length > 0 && l1[0] >= 0x0600 && l1[0] <= 0x06FF)
                    sf.FormatFlags |= StringFormatFlags.DirectionRightToLeft;
                if (l2.Length > 0)
                {
                    g.DrawString(l1, f1, b1, new RectangleF(r.X, r.Y + 1 * k, r.Width, r.Height / 2f - 1 * k), sf);
                    g.DrawString(l2, f2, b2, new RectangleF(r.X, r.Y + r.Height / 2f - 1 * k, r.Width, r.Height / 2f - 1 * k), sf);
                }
                else g.DrawString(l1, f1, b1, new RectangleF(r.X, r.Y, r.Width, r.Height), sf);
            }
        }

        void DrawThumb(Graphics g, Image src, Rectangle r, bool round, float k)
        {
            Bitmap b = Thumb(src, Math.Min(r.Width, r.Height), round, k);
            if (b != null) g.DrawImageUnscaled(b, r.X, r.Y);
            else g.DrawImage(src, r);
        }

        static void DrawBtn(Graphics g, Glyph glyph, Rectangle r, Color fg, bool enabled)
        {
            int s = (int)Math.Round(r.Width * 0.42f);
            if (s % 2 != 0) s++; // even box -> the glyph's centre lies on a pixel edge, so the snapped bars stay symmetric
            Draw.Glyph(g, glyph, new RectangleF(r.X + (r.Width - s) / 2, r.Y + (r.Height - s) / 2, s, s), enabled ? fg : Color.FromArgb(110, fg));
        }

        int HitTest(Point p)
        {
            for (int i = 0; i < hits.Count; i++) if (hits[i].Rect.Contains(p)) return i;
            return -1;
        }

        void ShowCard()
        {
            MediaItem cur = SoundModule.Media == null ? null : SoundModule.Media.Current;
            if (!S.ExpandOnHover || cur == null || current.Width <= 0 || !ClientRectangle.Contains(PointToClient(Cursor.Position))) { card.Hide(); return; }
            card.ShowFor(cur, current);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitTest(e.Location);
            if (h != hot) { hot = h; UpdateState(); }
            if (S.ExpandOnHover && !card.Visible && !hoverTimer.Enabled) hoverTimer.Start(); // one-shot
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverTimer.Stop();
            card.Hide();
            if (hot != -1) { hot = -1; UpdateState(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            hoverTimer.Stop();
            card.Hide();
            if (e.Button == MouseButtons.Right)
            {
                if (SoundModule.Sync != null) Native.SetForegroundWindow(SoundModule.Sync.Handle);
                menu.Show(Cursor.Position);
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            int i = HitTest(e.Location);
            MediaItem cur = SoundModule.Media == null ? null : SoundModule.Media.Current;
            if (i < 0 || (Docked && cur == null)) { SoundModule.TogglePanel(); return; }
            switch (hits[i].Part)
            {
                case Part.Prev: SoundModule.Media.Previous(cur); break;
                case Part.Next: SoundModule.Media.Next(cur); break;
                case Part.Play: SoundModule.Media.PlayPause(cur); break;
                default: SoundModule.TogglePanel(); break;
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!SoundModule.WheelHookActive) SoundModule.OnWheel(e.Delta);
        }

        /// <summary>Test hook: compute geometry without showing anything.</summary>
        internal void PrepareForTest()
        {
            taskbar = TaskbarLayout.FindTaskbar(S.Monitor);
            tbRect = TaskbarLayout.RectOf(taskbar);
            TaskbarLayout.FindButtons(taskbar, out startRect, out widgetsRect);
        }

        internal Rectangle PlannedBounds(out bool withTitle)
        {
            Size full = Measure(true);
            withTitle = S.ShowTitle && Fits(Place(full));
            return Place(withTitle ? full : Measure(false));
        }

        internal Bitmap RenderCardForTest(MediaItem cur) { return HoverCard.Render(cur); }

        protected override void Dispose(bool disposing)
        {
            if (fgHook != IntPtr.Zero) { Native.UnhookWinEvent(fgHook); fgHook = IntPtr.Zero; }
            if (disposing)
            {
                hoverTimer.Dispose();
                relocateTimer.Dispose();
                idleHideTimer.Dispose();
                menu.Dispose();
                card.Dispose();
                if (thumb != null) { thumb.Dispose(); thumb = null; }
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Hover card above the strip (title / artist / app), same idea as the battery capsule's card.</summary>
    internal sealed class HoverCard : Form
    {
        public HoverCard()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-32000, -32000, 10, 10);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style = Native.WS_POPUP;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST | 0x20 /*TRANSPARENT*/;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        /// <summary>Liquid Glass: transparent margin around the card for its soft shadow (0 for the other frames).</summary>
        internal static int CardMargin { get { return SoundModule.Settings != null && SoundModule.Settings.Frame == "Glass" ? Dpi.S(8) : 0; } }

        public void ShowFor(MediaItem cur, Rectangle anchor)
        {
            Bitmap bmp = Render(cur);
            int m = CardMargin;
            try
            {
                Rectangle wa = Screen.FromRectangle(anchor).Bounds;
                int cw = bmp.Width - 2 * m, chh = bmp.Height - 2 * m;
                int x = Math.Max(wa.Left + 4, Math.Min(anchor.Left, wa.Right - cw - 4)) - m;
                int y = anchor.Top - chh - Dpi.S(6) - m;
                if (!Visible) Show();
                Layered.Present(this, bmp, x, y, 255);
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
            finally { bmp.Dispose(); }
        }

        internal static Bitmap Render(MediaItem cur)
        {
            SoundTheme t = SoundTheme.ForTaskbar(SoundModule.Settings);
            bool glass = SoundModule.Settings != null && SoundModule.Settings.Frame == "Glass";
            string l1 = cur == null ? L.T("Nothing playing") : (cur.Title.Length > 0 ? cur.Title : cur.AppName);
            string l2 = cur == null ? "" : ((cur.Artist.Length > 0 ? cur.Artist + "  ·  " : "") + cur.AppName + (cur.IsPlaying ? "" : "  ·  " + L.T("paused")));
            using (var f1 = new Font("Segoe UI Semibold", Dpi.Sf(13), GraphicsUnit.Pixel))
            using (var f2 = new Font("Segoe UI", Dpi.Sf(11.5f), GraphicsUnit.Pixel))
            {
                int textW;
                using (var probe = new Bitmap(1, 1))
                using (Graphics pg = Graphics.FromImage(probe))
                    textW = (int)Math.Ceiling(Math.Max(pg.MeasureString(l1, f1).Width, pg.MeasureString(l2, f2).Width));
                int icon = Dpi.S(30), pad = Dpi.S(11);
                int w = Math.Min(Dpi.S(340), Math.Max(Dpi.S(160), pad + icon + pad + textW + pad));
                int h = Dpi.S(52), m = CardMargin;
                var bmp = new Bitmap(w + 2 * m, h + 2 * m, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.TranslateTransform(m, m);
                    var all = new RectangleF(0.5f, 0.5f, w - 1, h - 1);
                    if (glass) Draw.Glass(g, new RectangleF(0, 0, w, h), Dpi.Sf(14), t.Dark, Dpi.Scale, 1.85f, true);
                    else
                    {
                        Draw.FillRound(g, Color.FromArgb(245, t.Card), all, Dpi.Sf(10));
                        Draw.StrokeRound(g, t.Border, 1f, all, Dpi.Sf(10));
                    }
                    var ir = new Rectangle(pad, (h - icon) / 2, icon, icon);
                    Bitmap pic = cur == null ? null : (cur.Art ?? cur.AppIcon);
                    if (pic != null)
                        using (Bitmap th = Draw.Thumb(pic, icon, Dpi.Sf(6))) // resampled once, anti-aliased rounded corners
                            g.DrawImageUnscaled(th, ir.X, ir.Y);
                    else Draw.Glyph(g, Glyph.Music, ir, glass ? Draw.GlassSub(t.Dark) : t.Sub);
                    int tx = ir.Right + pad;
                    Color green = t.Dark ? Color.FromArgb(120, 214, 146) : Color.FromArgb(14, 120, 30);
                    using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                    using (var b1 = new SolidBrush(glass ? Draw.GlassInk(t.Dark) : t.Fore))
                    using (var b2 = new SolidBrush(cur != null && cur.IsPlaying ? green : (glass ? Draw.GlassSub(t.Dark) : t.Sub)))
                    {
                        sf.Trimming = StringTrimming.EllipsisCharacter;
                        g.DrawString(l1, f1, b1, new RectangleF(tx, Dpi.Sf(8), w - tx - pad, Dpi.Sf(19)), sf);
                        g.DrawString(l2, f2, b2, new RectangleF(tx, Dpi.Sf(27), w - tx - pad, Dpi.Sf(17)), sf);
                    }
                }
                return bmp;
            }
        }
    }

    /// <summary>Small on-screen volume indicator (timer runs only while it is visible).</summary>
    internal sealed class VolumeOsd : Form
    {
        readonly System.Windows.Forms.Timer hide;

        public VolumeOsd()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(-32000, -32000, 10, 10);
            hide = new System.Windows.Forms.Timer();
            hide.Interval = 1300;
            hide.Tick += delegate { hide.Stop(); Hide(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style = Native.WS_POPUP;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST | 0x20 /*TRANSPARENT*/;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        public void ShowLevel(float level, bool muted)
        {
            Present(Render(level, muted), 1300);
        }

        /// <summary>One-line toast (e.g. "Equalizer: Games" after the hotkey); same window, ~1.6 s.</summary>
        public void ShowText(Glyph glyph, string text)
        {
            Present(RenderText(glyph, text), 1600);
        }

        internal string LastText { get; private set; }

        void Present(Bitmap bmp, int ms)
        {
            try
            {
                Screen sc = Screen.FromPoint(Cursor.Position);
                Rectangle wa = sc.WorkingArea;
                int x = wa.Left + (wa.Width - bmp.Width) / 2;
                int y = wa.Bottom - bmp.Height - Dpi.S(24);
                if (!Visible) Show();
                Layered.Present(this, bmp, x, y, 255);
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
            finally { bmp.Dispose(); }
            hide.Stop();
            hide.Interval = ms;
            hide.Start(); // one-shot: the timer only runs while the indicator is visible
        }

        internal Bitmap RenderText(Glyph glyph, string text)
        {
            LastText = text;
            SoundTheme t = SoundTheme.ForTaskbar(SoundModule.Settings);
            using (var f = new Font("Segoe UI Semibold", Dpi.Sf(12.5f), GraphicsUnit.Pixel))
            {
                int tw;
                using (var probe = new Bitmap(1, 1))
                using (Graphics pg = Graphics.FromImage(probe))
                    tw = (int)Math.Ceiling(pg.MeasureString(text, f).Width);
                int h = Dpi.S(44), w = Math.Max(Dpi.S(160), Math.Min(Dpi.S(420), tw + Dpi.S(64))), m = OsdMargin;
                var bmp = new Bitmap(w + 2 * m, h + 2 * m, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.TranslateTransform(m, m);
                    Surface(g, t, w, h);
                    float gs = Dpi.Sf(18);
                    bool rtl = L.Rtl;
                    Draw.Glyph(g, glyph, new RectangleF(rtl ? w - Dpi.Sf(16) - gs : Dpi.Sf(16), (h - gs) / 2, gs, gs), t.Accent);
                    using (var b = new SolidBrush(m > 0 ? Draw.GlassInk(t.Dark) : t.Fore))
                    using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                    {
                        if (rtl) sf.FormatFlags |= StringFormatFlags.DirectionRightToLeft;
                        sf.LineAlignment = StringAlignment.Center;
                        sf.Trimming = StringTrimming.EllipsisCharacter;
                        g.DrawString(text, f, b, new RectangleF(rtl ? Dpi.Sf(14) : Dpi.Sf(44), 0, w - Dpi.Sf(58), h), sf);
                    }
                }
                return bmp;
            }
        }

        /// <summary>Liquid Glass: margin for the shadow around the capsule (0 for the other frames).</summary>
        static int OsdMargin { get { return SoundModule.Settings != null && SoundModule.Settings.Frame == "Glass" ? Dpi.S(6) : 0; } }

        static void Surface(Graphics g, SoundTheme t, int w, int h)
        {
            if (OsdMargin > 0) { Draw.Glass(g, new RectangleF(0, 0, w, h), h / 2f, t.Dark, Dpi.Scale, 1.85f, true); return; }
            var all = new RectangleF(0.5f, 0.5f, w - 1, h - 1);
            Draw.FillRound(g, Color.FromArgb(240, t.Card), all, h / 2f);
            Draw.StrokeRound(g, t.Border, 1f, all, h / 2f);
        }

        internal static Bitmap Render(float level, bool muted)
        {
            SoundTheme t = SoundTheme.ForTaskbar(SoundModule.Settings);
            int w = Dpi.S(220), h = Dpi.S(44), m = OsdMargin;
            var bmp = new Bitmap(w + 2 * m, h + 2 * m, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.TranslateTransform(m, m);
                Surface(g, t, w, h);
                Color fore = m > 0 ? Draw.GlassInk(t.Dark) : t.Fore;
                float gs = Dpi.Sf(20);
                Draw.Glyph(g, muted ? Glyph.Muted : Glyph.Speaker, new RectangleF(Dpi.Sf(14), (h - gs) / 2, gs, gs), fore);
                float bx = Dpi.Sf(44), bw = w - Dpi.Sf(98), bh = Dpi.Sf(4), by = (h - bh) / 2;
                Draw.FillRound(g, m > 0 ? Color.FromArgb(t.Dark ? 60 : 40, t.Dark ? 255 : 0, t.Dark ? 255 : 0, t.Dark ? 255 : 0) : t.Track, new RectangleF(bx, by, bw, bh), bh / 2);
                if (level > 0) Draw.FillRound(g, muted ? t.Sub : t.Accent, new RectangleF(bx, by, Math.Max(bh, bw * level), bh), bh / 2);
                using (var f = new Font("Segoe UI Semibold", Dpi.Sf(12), GraphicsUnit.Pixel))
                using (var b = new SolidBrush(fore))
                using (var sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Far; sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(((int)Math.Round(level * 100)).ToString(CultureInfo.InvariantCulture), f, b, new RectangleF(0, 0, w - Dpi.Sf(16), h), sf);
                }
            }
            return bmp;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) hide.Dispose();
            base.Dispose(disposing);
        }
    }

    // =====================================================================================
    //  Arabic table for the sound pages (keys = the English strings used in the code)
    // =====================================================================================
    internal static partial class L
    {
        static readonly string[] Pairs =
        {
            // tabs
            "Playing", "التشغيل",
            "Volume", "الصوت",
            "Priority", "الأولوية",
            "EQ", "المعادل",
            "Mic", "الميكروفون",
            "General", "عام",
            // playing
            "Nothing playing", "لا شيء قيد التشغيل",
            "Media sessions", "جلسات الوسائط",
            "No other apps are playing media.", "لا توجد تطبيقات أخرى تشغّل وسائط.",
            "Media sessions unavailable", "جلسات الوسائط غير متاحة",
            "(no title)", "(بلا عنوان)",
            "(shown)", "(معروض)",
            "playing", "قيد التشغيل",
            "paused", "متوقف مؤقتًا",
            "stopped", "متوقف",
            "closed", "مغلق",
            "opened", "مفتوح",
            "changing", "يتغيّر",
            // volume
            "Output device", "جهاز الإخراج",
            "Apps", "التطبيقات",
            "No app is using the output device.", "لا يوجد تطبيق يستخدم جهاز الإخراج.",
            "Volume mixer", "خالط الصوت",
            "Sound panel", "لوحة الصوت",
            "Settings", "الإعدادات",
            "Mouse wheel", "عجلة الماوس",
            "Wheel over the taskbar changes volume", "العجلة فوق شريط المهام تغيّر مستوى الصوت",
            "Step: {0}%", "الخطوة: {0}%",
            "Also while a fullscreen app or game runs", "حتى أثناء تشغيل تطبيق أو لعبة بملء الشاشة",
            "Show the on-screen volume indicator", "إظهار مؤشر مستوى الصوت على الشاشة",
            "Output switched to {0}", "تم تحويل الإخراج إلى {0}",
            "Could not switch automatically ({0}). The Sound panel was opened instead.", "تعذّر التحويل تلقائيًا ({0}). فُتحت لوحة الصوت بدلًا من ذلك.",
            "Per-app volume unavailable: {0}", "مستوى صوت كل تطبيق غير متاح: {0}",
            // priority
            "Output priority", "أولوية الإخراج",
            "Top = preferred. When auto-switch is on, the highest available device becomes the default output whenever devices are plugged in or removed.", "الأعلى = المفضَّل. عند تفعيل التبديل التلقائي يصبح أعلى جهاز متاح هو الإخراج الافتراضي كلما وُصِّلت أجهزة أو أُزيلت.",
            "Use now", "استخدام الآن",
            "Forget", "نسيان",
            "Auto-switch to the highest available device", "التبديل تلقائيًا إلى أعلى جهاز متاح",
            "Switching uses Windows' internal policy interface (verified read-only on this PC).", "يستخدم التبديل واجهة السياسات الداخلية في ويندوز (تم التحقق منها للقراءة فقط على هذا الكمبيوتر).",
            "Automatic switching is unavailable here; the Sound panel opens instead. ({0})", "التبديل التلقائي غير متاح هنا؛ ستُفتح لوحة الصوت بدلًا منه. ({0})",
            "Could not switch ({0}); the Sound panel was opened.", "تعذّر التبديل ({0})؛ فُتحت لوحة الصوت.",
            "Only disconnected devices can be forgotten.", "يمكن نسيان الأجهزة غير المتصلة فقط.",
            "not connected (remembered)", "غير متصل (محفوظ)",
            "available", "متاح",
            "default output - ", "الإخراج الافتراضي - ",
            "active", "نشط",
            "disabled", "معطَّل",
            "not present", "غير موجود",
            "unplugged", "مفصول",
            // general
            "Taskbar widget", "أداة شريط المهام",
            "Show the media widget on the taskbar", "إظهار أداة الوسائط على شريط المهام",
            "Position", "الموضع",
            "Fine offset", "إزاحة دقيقة",
            "Monitor", "الشاشة",
            "Hide widget", "إخفاء الأداة",
            "Expand on hover", "التوسيع عند المرور",
            "Fullscreen: follows BatteryDock > General > Hide in fullscreen.", "ملء الشاشة: يتبع BatteryDock > عام > الإخفاء في وضع ملء الشاشة.",
            "Always on top, except fullscreen apps and games", "دائمًا في المقدمة، عدا التطبيقات والألعاب بملء الشاشة",
            "Design", "التصميم",
            "Theme", "السمة",
            "Frame", "الإطار",
            "Opacity {0}%", "العتامة {0}%",
            "Show (the title only when it fits)", "الإظهار (العنوان فقط عندما يتسع)",
            "Icon", "الأيقونة",
            "Buttons", "الأزرار",
            "Title", "العنوان",
            "Title width {0}", "عرض العنوان {0}",
            "Icon size {0}", "حجم الأيقونة {0}",
            "Strip icon", "أيقونة الشريط",
            "Startup", "بدء التشغيل",
            "Start with Windows (shared BatteryDock setting)", "التشغيل مع بدء ويندوز (إعداد مشترك مع BatteryDock)",
            "Moved the exe? Turn this off and on again so the entry points to the new location.", "هل نقلت الملف؟ أوقف هذا الخيار ثم شغّله مجددًا ليشير الإدخال إلى الموقع الجديد.",
            "Language", "اللغة",
            "Interface language", "لغة الواجهة",
            "Automatic", "تلقائي",
            "Primary monitor", "الشاشة الرئيسية",
            "Monitor {0} ({1}x{2})", "الشاشة {0} ({1}x{2})",
            "Monitor {0} ({1}x{2}, primary)", "الشاشة {0} ({1}x{2}، الرئيسية)",
            "Auto", "تلقائي",
            "Left of Start", "يسار زر ابدأ",
            "Left edge", "الحافة اليسرى",
            "Right, near tray", "يمينًا، بجوار منطقة الإعلام",
            "Match Windows", "مطابقة ويندوز",
            "Dark", "داكن",
            "Light", "فاتح",
            "Never", "أبدًا",
            "When there is no media session", "عند عدم وجود جلسة وسائط",
            "When nothing is playing", "عندما لا يُشغَّل شيء",
            "Framed", "بإطار",
            "Frameless", "بلا إطار",
            "Capsules", "كبسولات",
            "Neon", "نيون",
            "Liquid Glass", "زجاج سائل",
            "Icon of the playing app", "أيقونة التطبيق المشغِّل",
            "Album art", "غلاف الألبوم",
            // Bluetooth audio receiver
            "Receiver", "المستقبِل",
            "Bluetooth audio receiver", "مستقبِل صوت البلوتوث",
            "Plays a paired phone's sound through this PC: the PC becomes its Bluetooth speaker.", "يشغّل صوت هاتف مقترن عبر هذا الكمبيوتر: يصبح الكمبيوتر سماعة البلوتوث الخاصة به.",
            "Device", "الجهاز",
            "Open connection", "فتح الاتصال",
            "Close connection", "إغلاق الاتصال",
            "Reconnect automatically", "إعادة الاتصال تلقائيًا",
            "On: the connection is opened when BatteryDock starts and stays ready, so the phone can connect again by itself.", "عند التفعيل: يُفتح الاتصال عند بدء BatteryDock ويبقى جاهزًا، فيستطيع الهاتف أن يتصل من جديد وحده.",
            "On the phone the PC then shows up as an audio device. Close connection releases only BatteryDock's own connection; one held by another app (for example the Store app) is left alone.", "يظهر الكمبيوتر بعدها على الهاتف كجهاز صوت. «إغلاق الاتصال» يحرر اتصال BatteryDock فقط، أما الاتصال الذي يملكه تطبيق آخر (مثل تطبيق المتجر) فلا يُمَسّ.",
            "Needs Windows 10 version 2004 or later.", "يتطلب Windows 10 الإصدار 2004 أو أحدث.",
            "Looking for paired devices...", "جارٍ البحث عن الأجهزة المقترنة...",
            "Could not list the devices: {0}", "تعذّر عرض الأجهزة: {0}",
            "No paired device can send audio to this PC. Pair the phone in Settings > Bluetooth & devices first.", "لا يوجد جهاز مقترن يستطيع إرسال الصوت إلى هذا الكمبيوتر. اقرن الهاتف أولًا من الإعدادات > Bluetooth والأجهزة.",
            "Connecting to {0}...", "جارٍ الاتصال بـ {0}...",
            "Connected to {0}", "متصل بـ {0}",
            "Ready - {0} can connect to this PC", "جاهز - يستطيع {0} الاتصال بهذا الكمبيوتر",
            "Could not connect: {0}", "تعذّر الاتصال: {0}",
            "Not connected", "غير متصل",
            "this device cannot send audio to the PC", "هذا الجهاز لا يستطيع إرسال الصوت إلى الكمبيوتر",
            "the phone did not answer - is Bluetooth on and the phone nearby?", "لم يستجب الهاتف - هل البلوتوث يعمل والهاتف قريب؟",
            "Windows refused the connection", "رفض ويندوز الاتصال",
            "unknown error", "خطأ غير معروف",
            // strip menu
            "Open sound panel", "فتح لوحة الصوت",
            "Volume && apps", "الصوت والتطبيقات",
            "Equalizer", "المعادل الصوتي",
            "Equalizer on", "تشغيل المعادل الصوتي",
            "EQ profile: Games", "ملف المعادل: ألعاب",
            "EQ profile: Music", "ملف المعادل: موسيقى",
            "Widget settings", "إعدادات الأداة",
            "Exit", "خروج",
            // equalizer
            "Games", "ألعاب",
            "Music", "موسيقى",
            "Switch to Games while VALORANT runs", "التبديل إلى «ألعاب» أثناء تشغيل VALORANT",
            "Pre", "مسبق",
            "Reset flat", "تصفير",
            "Auto preamp", "تضخيم تلقائي",
            "Defaults", "الافتراضي",
            "Apply to", "تطبيق على",
            "Apply now", "تطبيق الآن",
            "APO folder", "مجلد APO",
            "Fix permissions", "إصلاح الأذونات",
            "config.txt also includes APO's demo example.txt (+4 dB bass boost) which stacks with these profiles.", "يتضمن config.txt أيضًا ملف المثال example.txt من APO (تعزيز للجهير بمقدار 4 ديسيبل) ويتراكم مع هذه الملفات.",
            "Disable example.txt", "تعطيل example.txt",
            "Hotkey {0}: switch Games / Music", "مفتاح الاختصار {0}: التبديل بين ألعاب / موسيقى",
            "VALORANT is running - Games profile active.", "VALORANT قيد التشغيل - ملف «ألعاب» نشط.",
            "VALORANT not running.", "VALORANT غير مشغّل.",
            "Automatic switching is off.", "التبديل التلقائي متوقف.",
            "Peak {0} dB, headroom {1} dB", "الذروة {0} ديسيبل، الهامش {1} ديسيبل",
            "APO config: {0}", "إعدادات APO: {0}",
            "(missing)", "(غير موجود)",
            "Equalizer is off.", "المعادل الصوتي متوقف.",
            "Open Device Selector", "فتح Device Selector",
            "Device Selector could not be started.", "تعذّر تشغيل Device Selector.",
            "Equalizer APO is not installed", "Equalizer APO غير مثبّت",
            "The equalizer only works through the free Equalizer APO audio driver add-on; until it is installed nothing is applied.", "يعمل المعادل الصوتي فقط عبر إضافة برنامج تشغيل الصوت المجانية Equalizer APO؛ ولن يُطبَّق شيء حتى تثبيتها.",
            "1. Install Equalizer APO (equalizerapo.com).", "1. ثبّت Equalizer APO (equalizerapo.com).",
            "2. Open Equalizer APO Device Selector, tick your output device, click OK.", "2. افتح Equalizer APO Device Selector، وحدّد جهاز الإخراج، ثم انقر OK.",
            "3. Restart Windows, then press Apply now.", "3. أعد تشغيل ويندوز، ثم اضغط «تطبيق الآن».",
            "Equalizer APO's config folder is missing", "مجلد إعدادات Equalizer APO غير موجود",
            "1. Open Equalizer APO Device Selector, tick your output device, click OK (or reinstall Equalizer APO).", "1. افتح Equalizer APO Device Selector، وحدّد جهاز الإخراج، ثم انقر OK (أو أعد تثبيت Equalizer APO).",
            "2. Restart Windows, then press Apply now.", "2. أعد تشغيل ويندوز، ثم اضغط «تطبيق الآن».",
            "Equalizer APO is not installed on {0}", "Equalizer APO غير مثبّت على «{0}»",
            "The EQ has no effect on this output device yet.", "لا تأثير للمعادل على جهاز الإخراج هذا بعد.",
            "1. Open Equalizer APO Device Selector, tick \"{0}\" under Playback devices, click OK.", "1. افتح Equalizer APO Device Selector، وحدّد «{0}» ضمن Playback devices، ثم انقر OK.",
            "Folder not found: {0}", "المجلد غير موجود: {0}",
            "Hotkey off", "مفتاح الاختصار متوقف",
            "{0} switches Games / Music", "{0} يبدّل بين ألعاب / موسيقى",
            "{0} is already used by another app - hotkey not active.", "{0} مستخدَم من تطبيق آخر - مفتاح الاختصار غير نشط.",
            "Could not register {0} (error {1}).", "تعذّر تسجيل {0} (الخطأ {1}).",
            "Equalizer: {0}", "المعادل الصوتي: {0}",
            "equalizer is off", "المعادل متوقف",
            "Playback devices with Equalizer APO", "أجهزة التشغيل التي عليها Equalizer APO",
            "Current default output only", "الإخراج الافتراضي الحالي فقط",
            "Every APO device (no Device: line)", "كل أجهزة APO (بلا سطر Device:)",
            // Equalizer APO config messages
            "Equalizer APO is not installed (HKLM\\SOFTWARE\\EqualizerAPO is missing).", "Equalizer APO غير مثبّت (المفتاح HKLM\\SOFTWARE\\EqualizerAPO غير موجود).",
            "Equalizer APO's registry value ConfigPath is empty.", "قيمة السجل ConfigPath الخاصة بـ Equalizer APO فارغة.",
            "Cannot read the Equalizer APO registry key: {0}", "تعذّرت قراءة مفتاح سجل Equalizer APO: {0}",
            "Config folder does not exist: {0}", "مجلد الإعدادات غير موجود: {0}",
            "Safe mode: nothing was written.", "الوضع الآمن: لم يُكتب أي شيء.",
            "Equalizer APO config folder not found: {0}. If Equalizer APO was just installed, finish its setup and reboot, then press Apply.", "مجلد إعدادات Equalizer APO غير موجود: {0}. إذا ثبّتَّ Equalizer APO للتو فأكمل إعداده وأعد التشغيل، ثم اضغط «تطبيق».",
            "config.txt has the BatteryDock Include line commented out - the equalizer stays inactive until you re-enable it.", "سطر Include الخاص بـ BatteryDock معلَّق في config.txt - سيبقى المعادل غير نشط حتى تعيد تفعيله.",
            "Up to date: {0}", "محدَّث: {0}",
            "Written: {0}", "تمت الكتابة: {0}",
            "(Include line added to config.txt)", "(أُضيف سطر Include إلى config.txt)",
            "No write permission in {0}. Use \"Fix permissions\" (one administrator prompt) to allow BatteryDock to update its own EQ file.", "لا توجد صلاحية كتابة في {0}. استخدم «إصلاح الأذونات» (مطالبة مسؤول واحدة) للسماح لـ BatteryDock بتحديث ملف المعادل الخاص به.",
            "Could not write the Equalizer APO config: {0}", "تعذّرت كتابة إعدادات Equalizer APO: {0}",
            "config.txt does not include example.txt.", "لا يتضمن config.txt الملف example.txt.",
            "APO's demo bass boost (Include: example.txt) is now commented out.", "تم تعليق تعزيز الجهير التجريبي في APO (Include: example.txt).",
            "Could not edit config.txt: {0}", "تعذّر تعديل config.txt: {0}",
            "Permissions fixed - BatteryDock can now update its EQ file without admin rights.", "تم إصلاح الأذونات - يمكن لـ BatteryDock الآن تحديث ملف المعادل دون صلاحيات المسؤول.",
            "The elevated setup did not complete.", "لم يكتمل الإعداد بصلاحيات مرتفعة.",
            "Administrator prompt was cancelled.", "أُلغيت مطالبة المسؤول.",
            // microphone
            "Microphone", "الميكروفون",
            "Set 100%", "ضبط 100%",
            "(b) Driver boost", "(ب) تعزيز برنامج التشغيل",
            "On", "تشغيل",
            "Apply", "تطبيق",
            "Driver automatic gain control (AGC)", "التحكم التلقائي في الكسب في برنامج التشغيل (AGC)",
            "Could not change AGC: {0}", "تعذّر تغيير AGC: {0}",
            "(a) Equalizer APO preamp", "(أ) تضخيم مسبق عبر Equalizer APO",
            "Add an APO preamp for this microphone", "إضافة تضخيم مسبق عبر APO لهذا الميكروفون",
            "Verdict", "الخلاصة",
            "Probe again", "فحص مجددًا",
            "Recording devices", "أجهزة التسجيل",
            "No active microphone.", "لا يوجد ميكروفون نشط.",
            "Windows level {0:0}%  ({1:0.#} dB, range {2:0.#}..{3:0.#} dB)", "مستوى ويندوز {0:0}%  ({1:0.#} ديسيبل، النطاق من {2:0.#} إلى {3:0.#} ديسيبل)",
            "Level unavailable", "المستوى غير متاح",
            "\"{0}\": {1} to +{2} dB. Changes apply immediately in the driver.", "«{0}»: من {1} إلى +{2} ديسيبل. تُطبَّق التغييرات فورًا في برنامج التشغيل.",
            "Original level {0} dB is remembered and restored when the boost is turned off or BatteryDock exits.", "المستوى الأصلي {0} ديسيبل محفوظ، ويُستعاد عند إيقاف التعزيز أو إغلاق BatteryDock.",
            "This driver exposes no separate boost/gain control (see verdict).", "لا يوفّر برنامج التشغيل هذا عنصر تعزيز/كسب منفصلًا (راجع الخلاصة).",
            "Driver automatic gain control (\"{0}\")", "التحكم التلقائي في الكسب في برنامج التشغيل («{0}»)",
            "Driver automatic gain control: not available", "التحكم التلقائي في الكسب في برنامج التشغيل: غير متاح",
            "Equalizer APO is not installed on this microphone", "Equalizer APO غير مثبّت على هذا الميكروفون",
            "The APO preamp has no effect until Equalizer APO runs on this microphone:", "لن يكون للتضخيم المسبق عبر APO أي تأثير حتى يعمل Equalizer APO على هذا الميكروفون:",
            "{0}. Open Equalizer APO Device Selector, tick \"{1}\" under Capture devices, click OK.", "{0}. افتح Equalizer APO Device Selector، وحدّد «{1}» ضمن Capture devices، ثم انقر OK.",
            "{0}. Restart Windows.", "{0}. أعد تشغيل ويندوز.",
            "APO is registered on this mic, but its installer reported a failure; the preamp only works if APO is active after the reboot.", "APO مسجَّل على هذا الميكروفون، لكن مثبّته أبلغ عن فشل؛ لا يعمل التضخيم المسبق إلا إذا كان APO نشطًا بعد إعادة التشغيل.",
            "Could not set the boost level: {0}", "تعذّر ضبط مستوى التعزيز: {0}",
            "Boost {0} dB active; the original {1} dB comes back when you turn it off or exit.", "التعزيز {0} ديسيبل نشط؛ يعود المستوى الأصلي {1} ديسيبل عند إيقافه أو الخروج.",
            "Boost off - the original driver level is back.", "التعزيز متوقف - عاد مستوى برنامج التشغيل الأصلي.",
            "Could not restore the original level yet: {0}", "تعذّرت استعادة المستوى الأصلي حتى الآن: {0}",
            "The original driver level was restored after an unexpected exit.", "استُعيد مستوى برنامج التشغيل الأصلي بعد خروج غير متوقع.",
            "(b) POSSIBLE: driver part \"{0}\" offers {1:0.##}..{2:0.##} dB (step {3:0.##}), now {4:0.##} dB.", "(ب) ممكن: الجزء «{0}» في برنامج التشغيل يوفّر من {1:0.##} إلى {2:0.##} ديسيبل (الخطوة {3:0.##})، والآن {4:0.##} ديسيبل.",
            "(b) NOT POSSIBLE: {0}.", "(ب) غير ممكن: {0}.",
            "(b) NOT POSSIBLE: only the main level \"{0}\" ({1:0.##}..{2:0.##} dB) is exposed - Windows 100 % already maps to its maximum; no separate boost part.", "(ب) غير ممكن: لا يتوفر إلا المستوى الرئيسي «{0}» (من {1:0.##} إلى {2:0.##} ديسيبل) - و100% في ويندوز تساوي أقصاه بالفعل؛ لا يوجد جزء تعزيز منفصل.",
            "(b) NOT POSSIBLE: the driver exposes no level/boost control in the capture path.", "(ب) غير ممكن: لا يوفّر برنامج التشغيل أي تحكم في المستوى/التعزيز في مسار الالتقاط.",
            "Windows level {0:0}% = {1:0.##} dB of {2:0.##}..{3:0.##} dB.", "مستوى ويندوز {0:0}% = {1:0.##} ديسيبل ضمن النطاق من {2:0.##} إلى {3:0.##} ديسيبل.",
            "The driver has an automatic gain control (\"{0}\", currently {1}) - it can lift quiet speech but is not a fixed boost.", "لدى برنامج التشغيل تحكم تلقائي في الكسب («{0}»، حاليًا {1}) - قد يرفع الكلام الهادئ لكنه ليس تعزيزًا ثابتًا.",
            "(a) Equalizer APO is registered in this endpoint's FxProperties - a Preamp works only if the audio engine really loads APO after the pending reboot.", "(أ) Equalizer APO مسجَّل في FxProperties لهذا الجهاز - لا يعمل التضخيم المسبق إلا إذا حمّل محرك الصوت APO فعلًا بعد إعادة التشغيل المعلّقة.",
            "(a) Equalizer APO is not registered on this endpoint - APO preamp impossible until it is installed there.", "(أ) Equalizer APO غير مسجَّل على هذا الجهاز - التضخيم المسبق عبر APO غير ممكن حتى يُثبَّت عليه.",
            "no boost part", "لا يوجد جزء تعزيز",
            "The original level could not be saved to the settings file, so the driver level was not changed.", "تعذّر حفظ المستوى الأصلي في ملف الإعدادات، لذلك لم يُغيَّر مستوى برنامج التشغيل.",
            "Another microphone's original level is still pending (not connected); it is restored when it is plugged in, at exit or at the next start.", "ما زال المستوى الأصلي لميكروفون آخر معلّقًا (غير متصل)؛ سيُستعاد عند توصيله أو عند الخروج أو عند التشغيل التالي.",
            "{0} microphone level(s) could not be restored yet (device not connected?)", "تعذّرت استعادة {0} من مستويات الميكروفون حتى الآن (هل الجهاز غير متصل؟)",
            "on", "مفعَّل",
            "off", "معطَّل",
        };
    }
}