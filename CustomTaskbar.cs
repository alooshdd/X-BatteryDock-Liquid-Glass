// Optional shell taskbar replacement. C# 5, WinForms; no polling timers or external dependencies.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using UIA = System.Windows.Automation;
using Radios = Windows.Devices.Radios;
using Microsoft.Win32;
using WinTimer = System.Windows.Forms.Timer;
namespace BatteryDock
{
    internal sealed class CustomTaskbar : ITaskbarRowModule
    {
        readonly Widget host;
        Bar bar;
        EventWaitHandle release;
        Process guard;
        Rectangle nativeBounds;
        IntPtr nativeBar;
        bool disposed, ownsShell;
        string excluded = "", monitorName = "";
        public CustomTaskbar()
        {
            host = TaskbarRow.HostForm as Widget;
            if (host == null) return;
            TaskbarRow.CustomBarApply = Apply;
            TaskbarRow.CustomBarTick = delegate { if (bar != null && bar.Visible) { bar.RefreshTrayState(); bar.Invalidate(); } };
            TaskbarRow.CustomBarBounds = delegate { return bar == null ? Rectangle.Empty : bar.RailBounds; };
            TaskbarRow.CustomRowPlace = PlaceRow;
            TaskbarRow.CustomRowCapacity = delegate { return bar == null ? 0 : bar.RowCapacity; };
            TaskbarRow.CustomModuleReady = delegate { return bar != null && bar.MediaReady; };
            TaskbarRow.LanguageChanged += OnLanguage;
            SystemEvents.DisplaySettingsChanged += OnDisplay;
            Apply();
        }
        // A small floating dock. Only move our window, preserving Explorer's reserved work area.
        internal static Rectangle FloatingBounds(Rectangle native, float scale)
        {
            int width = Math.Max(1, Math.Min((int)Math.Round(1040 * scale), (int)Math.Round(native.Width * .82)));
            int lift = (int)Math.Round(10 * scale);
            return new Rectangle(native.Left + (native.Width - width) / 2, native.Top - lift, width, native.Height);
        }
        internal static string T(string en, string ar) { return Lang.Arabic ? ar : en; }
        internal static bool OpenNativeStart(IntPtr shellTaskbar)
        {
            // WM_SYSCOMMAND / SC_TASKLIST activates the real Windows Start menu.
            // Null must not become a thread request while Explorer is restarting.
            return shellTaskbar != IntPtr.Zero && Native.PostMessage(shellTaskbar, 0x0112, new IntPtr(0xF130), IntPtr.Zero);
        }
        Point PlaceRow(int width, int height, int modules)
        {
            if (bar == null) return Point.Empty;
            bar.SetRowContent(width, modules, Environment.TickCount);
            TaskbarRow.CustomModuleLeft = bar.Left + bar.MediaX;
            return new Point(bar.Left + bar.BatteryX, bar.RailBounds.Top + (bar.RailBounds.Height - height) / 2);
        }
        void OnLanguage(object sender, EventArgs e) { if (bar != null) { bar.Invalidate(); host.ApplySettings(false); } }
        void OnDisplay(object sender, EventArgs e)
        {
            if (!host.IsDisposed && host.IsHandleCreated)
                try { host.BeginInvoke((Action)delegate { Stop(); Apply(); host.ApplySettings(true); }); } catch (InvalidOperationException) { }
        }
        void Apply()
        {
            if (disposed || host.IsDisposed) return;
            if (!host.Cfg.CustomTaskbar) { Stop(); return; }
            if (bar != null)
            {
                if (monitorName == (host.Cfg.MonitorName ?? "")) { bar.Invalidate(); return; }
                Stop();
            }
            try
            {
                TaskbarInfo info = Taskbar.Get(host.Cfg.MonitorName);
                nativeBar = info.Hwnd; nativeBounds = info.Rect;
                monitorName = host.Cfg.MonitorName ?? "";
                var state = new Native.APPBARDATA(); state.cbSize = Marshal.SizeOf(typeof(Native.APPBARDATA)); state.hWnd = nativeBar;
                bool autoHide = (Native.SHAppBarMessage(4, ref state).ToInt64() & 1) != 0;
                // Retain Explorer's work-area reservation instead of changing system settings.
                if (autoHide || nativeBar == IntPtr.Zero || !info.Horizontal || info.Top || !Api.IsWindowVisible(nativeBar) || info.Rect.Height < 40 * Taskbar.Scale(info.Monitor))
                    throw new InvalidOperationException(T("A visible bottom Windows taskbar is required. Turn off auto-hide first.", "لازم شريط ويندوز يكون ظاهر أسفل الشاشة. اقفل الإخفاء التلقائي الأول."));
                var hidden = new List<string>();
                foreach (IntPtr h in Api.ShellBars()) if (!Api.IsWindowVisible(h)) hidden.Add(h.ToInt64().ToString(CultureInfo.InvariantCulture));
                excluded = string.Join(",", hidden.ToArray());
                StartGuard(); // acknowledge recovery readiness BEFORE hiding Explorer
                ownsShell = true;
                bar = new Bar(this, Taskbar.Scale(info.Monitor)); bar.SetAdaptiveRail(FloatingBounds(nativeBounds, Taskbar.Scale(info.Monitor)));
                // Cache Explorer's accessible chevron before hiding it. On click, never
                // reveal Explorer's bar to rediscover the provider.
                bar.PrepareTrayTrigger(Native.FindWindow("Shell_TrayWnd", null));
                bar.RefreshApps(); bar.RefreshTrayState(); bar.Show(); Api.ShowWindow(nativeBar, 0); bar.StartWatching(); BringToFront();
            }
            catch (Exception ex)
            {
                Stop(); host.Cfg.CustomTaskbar = false; host.Cfg.Save();
                MessageBox.Show(host, ex.Message, "BatteryDock", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        void StartGuard()
        {
            string name = @"Local\BatteryDock.Taskbar." + Guid.NewGuid().ToString("N");
            release = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".release");
            using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".ready"))
            using (Process me = Process.GetCurrentProcess())
            {
                var start = new ProcessStartInfo(Application.ExecutablePath);
                start.UseShellExecute = false; start.CreateNoWindow = true;
                start.Arguments = "--taskbar-guard " + me.Id + " " + me.StartTime.ToUniversalTime().Ticks + " " + name + " " + nativeBar.ToInt64() + " " +
                    nativeBounds.Left + " " + nativeBounds.Top + " " + nativeBounds.Width + " " + nativeBounds.Height + " " + (excluded.Length == 0 ? "-" : excluded);
                guard = Process.Start(start);
                if (guard == null || !ready.WaitOne(5000)) throw new InvalidOperationException(T("Taskbar recovery could not start. Windows taskbar was kept.", "تعذر تشغيل حماية الشريط. شريط ويندوز لسه موجود."));
            }
        }
        void Stop()
        {

            if (bar != null) { bar.Dispose(); bar = null; }
            if (ownsShell) Restore(nativeBar, nativeBounds, excluded);
            ownsShell = false;
            nativeBar = IntPtr.Zero;
            if (release != null) { release.Set(); release.Dispose(); release = null; }
            if (guard != null) { guard.WaitForExit(2000); guard.Dispose(); guard = null; }
        }
        void RestoreNative() { host.Cfg.CustomTaskbar = false; host.Cfg.Save(); host.ApplySettings(true); }
        internal void HideNative()
        {
            if (bar == null || !host.Cfg.CustomTaskbar) return;
            foreach (IntPtr h in Api.ShellBars())
            {
                Native.RECT r;
                if (Native.GetWindowRect(h, out r) && r.ToRect().IntersectsWith(nativeBounds) && !Excluded(h, excluded)) Api.ShowWindow(h, 0);
            }
        }
        static bool Excluded(IntPtr h, string list)
        {
            foreach (string s in list.Split(',')) if (s == h.ToInt64().ToString(CultureInfo.InvariantCulture)) return true;
            return false;
        }
        static void Restore(IntPtr original, Rectangle area, string excluded)
        {
            foreach (IntPtr h in Api.ShellBars())
            {
                Native.RECT r;
                if (!Excluded(h, excluded) && (h == original || (Native.GetWindowRect(h, out r) && r.ToRect().IntersectsWith(area)))) Api.ShowWindow(h, 4);
            }
        }
        // Runs before the normal single-instance mutex. Waits on process-exit/release events, never polls.
        public static int RunGuard(string[] args)
        {
            if (args.Length != 10) return 2;
            int pid, x, y, w, h; long ticks, hwnd;
            if (!int.TryParse(args[1], out pid) || !long.TryParse(args[2], out ticks) || !long.TryParse(args[4], out hwnd) ||
                !int.TryParse(args[5], out x) || !int.TryParse(args[6], out y) || !int.TryParse(args[7], out w) || !int.TryParse(args[8], out h)) return 2;
            string excluded = args[9] == "-" ? "" : args[9];
            try
            {
                using (var ready = EventWaitHandle.OpenExisting(args[3] + ".ready"))
                using (var stop = EventWaitHandle.OpenExisting(args[3] + ".release"))
                using (var done = new ManualResetEvent(false))
                {
                    Process parent = null;
                    try { parent = Process.GetProcessById(pid); } catch (ArgumentException) { }
                    if (parent == null) { Restore(new IntPtr(hwnd), new Rectangle(x, y, w, h), excluded); return 0; }
                    using (parent)
                    {
                        if (parent.StartTime.ToUniversalTime().Ticks != ticks || !string.Equals(parent.MainModule.FileName, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase)) return 2;
                        EventHandler exited = delegate { try { done.Set(); } catch (ObjectDisposedException) { } };
                        parent.Exited += exited; parent.EnableRaisingEvents = true; ready.Set();
                        if (!parent.HasExited) WaitHandle.WaitAny(new WaitHandle[] { stop, done });
                        parent.Exited -= exited;
                    }
                    Restore(new IntPtr(hwnd), new Rectangle(x, y, w, h), excluded);
                }
                return 0;
            }
            catch (Exception) { Restore(new IntPtr(hwnd), new Rectangle(x, y, w, h), excluded); return 1; }
        }
        public int MeasureWidth(int height, float scale) { return 0; }
        public void Place(Rectangle slot, bool dark, float scale) { }
        public void SetVisible(bool visible)
        {
            if (bar == null) return;
            if (TaskbarRow.FullscreenActive) { bar.Hide(); }
            else { if (!bar.Visible) { bar.RefreshTrayState(); bar.Show(); } BringToFront(); }
        }
        public void BringToFront()
        {
            // Background behind the separate battery/media windows, never over them.
            if (bar != null && bar.Visible && host.IsHandleCreated)
                Native.SetWindowPos(bar.Handle, host.Handle, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }
        public void Shutdown()
        {
            if (disposed) return; disposed = true;
            SystemEvents.DisplaySettingsChanged -= OnDisplay; TaskbarRow.LanguageChanged -= OnLanguage;
            TaskbarRow.CustomBarApply = null; TaskbarRow.CustomBarTick = null; TaskbarRow.CustomBarBounds = null; TaskbarRow.CustomRowPlace = null; TaskbarRow.CustomRowCapacity = null; TaskbarRow.CustomModuleReady = null; Stop();
        }
        internal sealed class AppItem : IDisposable
        {
            internal IntPtr Window; internal string Title; internal Bitmap Icon;
            internal float Hover, Velocity;
            internal string FilePath, Name, ShortcutPath, AppId;
            internal string ExecutablePath { get { return FilePath; } set { FilePath = value; } }
            internal readonly List<IntPtr> Windows = new List<IntPtr>();
            internal bool Pinned { get { return !string.IsNullOrEmpty(ShortcutPath); } }
            internal bool Active(IntPtr w) { return w != IntPtr.Zero && (Window == w || Windows.Contains(w)); }
            internal string Key
            {
                get
                {
                    string key = !string.IsNullOrEmpty(AppId) ? AppId : FilePath;
                    return (key ?? ShortcutPath ?? Name ?? ("window" + Window)).ToLowerInvariant();
                }
            }
            internal float Shift;
            internal uint Pid;
            internal bool Step(float target, float ms)
            {
                // Slightly underdamped lift, critically damped landing. Split slow frames for stability.
                while (ms > 0)
                {
                    float dt = Math.Min(4f, ms) / 1000f;
                    Velocity += ((target - Hover) * 810f - Velocity * (target > .5f ? 33f : 53f)) * dt;
                    Hover = Math.Max(0, Hover + Velocity * dt);
                    ms -= 4f;
                }
                if (Math.Abs(target - Hover) > .002f || Math.Abs(Velocity) > .03f) return true;
                Hover = target; Velocity = 0; return false;
            }
            public void Dispose() { if (Icon != null) { Icon.Dispose(); Icon = null; } }
        }
        internal static List<AppItem> BuildAppList(IEnumerable<AppItem> pins, IEnumerable<AppItem> running,
            IEnumerable<AppItem> prior, IntPtr foreground)
        {
            var merged = new List<AppItem>(pins);
            foreach (var pin in merged)
            {
                pin.Window = IntPtr.Zero; pin.Pid = 0; pin.Windows.Clear();
            }
            var extra = new List<AppItem>();
            foreach (var app in running)
            {
                AppItem match = null;
                if (!string.IsNullOrEmpty(app.AppId))
                    match = merged.Find(p => string.Equals(p.AppId, app.AppId, StringComparison.OrdinalIgnoreCase));
                if (match == null && !string.IsNullOrEmpty(app.FilePath))
                {
                    foreach (var pin in merged)
                    {
                        if (!string.Equals(pin.FilePath, app.FilePath, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.IsNullOrEmpty(app.AppId) && !string.IsNullOrEmpty(pin.AppId)) continue;
                        if (match != null) { match = null; break; }
                        match = pin;
                    }
                }
                if (match == null) { extra.Add(app); continue; }
                match.Windows.Add(app.Window);
                if (match.Window == IntPtr.Zero || app.Window == foreground)
                { match.Window = app.Window; match.Pid = app.Pid; }
            }
            foreach (var app in prior) if (extra.Remove(app)) merged.Add(app);
            merged.AddRange(extra);
            return merged;
        }

        internal static class PinCatalog
        {
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
            static extern int GetApplicationUserModelId(IntPtr process, ref uint size, StringBuilder id);
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            struct Info
            {
                public IntPtr icon; public int index; public uint attributes;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst=260)] public string display;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst=80)] public string type;
            }
            [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
            static extern IntPtr SHGetFileInfo(string file, uint attributes, out Info info, uint size, uint flags);
            internal static string Identity(Process process)
            {
                try
                {
                    uint n = 512;
                    var text = new StringBuilder((int)n);
                    if (GetApplicationUserModelId(process.Handle, ref n, text) == 0) return text.ToString();
                }
                catch (Exception) { }
                return null;
            }
            static Bitmap IconFor(string launch, string exe)
            {
                try
                {
                    if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                    {
                        var large = Api.LargeIcon(exe);
                        if (large != null) return large;
                    }
                    Info info;
                    string source = string.Equals(Path.GetFileName(exe),"explorer.exe",StringComparison.OrdinalIgnoreCase) ? exe : launch;
                    if (SHGetFileInfo(source, 0, out info, (uint)Marshal.SizeOf(typeof(Info)), 0x100) != IntPtr.Zero && info.icon != IntPtr.Zero)
                    {
                        try { using (Icon borrowed = Icon.FromHandle(info.icon)) return borrowed.ToBitmap(); }
                        finally { Api.DestroyIcon(info.icon); }
                    }
                }
                catch (Exception) { }
                return SystemIcons.Application.ToBitmap();
            }
            static object Call(object obj, string member, params object[] args)
            {
                return obj.GetType().InvokeMember(member, BindingFlags.InvokeMethod | BindingFlags.GetProperty, null, obj, args);
            }
            static void Release(object obj) { if (obj != null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }
            internal static List<AppItem> Read(string folder)
            {
                var pins = new List<AppItem>();
                object shell = null, dir = null;
                try
                {
                    if (!Directory.Exists(folder)) return pins;
                    shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                    dir = Call(shell, "NameSpace", folder);
                    string[] files = Directory.GetFiles(folder, "*.lnk");
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    foreach (string file in files)
                    {
                        object item = null, link = null;
                        try
                        {
                            item = Call(dir, "ParseName", Path.GetFileName(file));
                            string id = Call(item,"ExtendedProperty","System.AppUserModel.ID") as string;
                            link = Call(item,"GetLink");
                            string exe = Call(link,"Path") as string;
                            if (string.Equals(id, "Microsoft.Windows.Explorer", StringComparison.OrdinalIgnoreCase))
                                exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                            if (string.IsNullOrWhiteSpace(exe) && string.IsNullOrWhiteSpace(id)) continue;
                            string name = (Call(item,"Name") as string) ?? Path.GetFileNameWithoutExtension(file);
                            pins.Add(new AppItem { Title = name, Name = name, FilePath = exe, AppId = id,
                                ShortcutPath = file, Icon = IconFor(file, exe) });
                        }
                        catch (Exception) { }
                        finally { Release(link); Release(item); }
                    }
                }
                catch (Exception) { }
                finally { Release(dir); Release(shell); }
                return pins;
            }
            internal static AppItem Local(string target)
            {
                string exe = target;
                string id = null;
                int split = target.IndexOf('|');
                if (split >= 0) { exe = target.Substring(0,split); id = target.Substring(split+1); }
                if (string.IsNullOrEmpty(exe) || !Path.IsPathRooted(exe) || !exe.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) ||
                    exe.StartsWith(@"\\") || !File.Exists(exe)) return null;
                string name = Path.GetFileNameWithoutExtension(exe);
                try { name = FileVersionInfo.GetVersionInfo(exe).ProductName ?? name; } catch (Exception) { }
                return new AppItem { Title = name, Name = name, FilePath = exe, AppId = id, ShortcutPath = exe, Icon = IconFor(exe,exe) };
            }
        }
        internal sealed class Bar : Form
        {
            // All horizontal geometry is physical LTR, including when the menus are Arabic.
            int headroom;
            internal Rectangle RailBounds { get { return new Rectangle(Left, Top + headroom, Width, Height - headroom); } }
            internal void SetRailBounds(Rectangle rail)
            {
                headroom = Unit(34);
                Bounds = new Rectangle(rail.Left, rail.Top - headroom, rail.Width, rail.Height + headroom);
            }
            int TrayWidth { get { return Unit(268); } }
            // Measure against the maximum, not the current animated width: an idle rail
            // must still be able to discover and make room for a new media session.
            internal int RowCapacity { get { return Math.Max(0, (maximumRail.IsEmpty ? Width : maximumRail.Width) - TrayWidth - Unit(148)); } }
            internal int MediaWidth;
            internal int BatteryX { get { return Width - TrayWidth - Reserved; } }
            internal int MediaX { get { return maximumRail.IsEmpty
                ? Math.Min((Width - MediaWidth) / 2, BatteryX - Unit(16) - MediaWidth)
                : BatteryX - Unit(17) - MediaWidth; } }
            internal bool MediaReady { get { return MediaWidth > 0 && (maximumRail.IsEmpty || Width >= railTarget); } }

            Rectangle maximumRail;
            int railFrom, railTarget, railStartTick;
            bool railMeasured, railSizing;
            Bitmap railOptics;
            const int RailMotionMs = 240;
            internal void SetAdaptiveRail(Rectangle rail)
            {
                maximumRail = rail;
                railMeasured = false;
                railTarget = rail.Width;
                if (railOptics != null) { railOptics.Dispose(); railOptics = null; }
                if (owner != null && !Sample)
                {
                    // Sample the nearby desktop once before showing the bar. Sampling
                    // above the rail avoids a feedback image or the Windows rail behind it.
                    Rectangle scene = new Rectangle(rail.Left,rail.Top-rail.Height-Unit(5),rail.Width,rail.Height);
                    if (Screen.FromRectangle(rail).Bounds.Contains(scene))
                        railOptics=Glass.CaptureBackdrop(scene,scale,5,UiTheme.BarDark(owner.host.Cfg),IntPtr.Zero);
                }
                SetRailBounds(rail);
            }
            internal void SetRowContent(int battery, int media, int now)
            {
                bool changed = Reserved != battery || MediaWidth != media;
                Reserved = battery;
                MediaWidth = media;
                if (changed) Invalidate();
                if (maximumRail.IsEmpty) return;
                // The last button ends at 108 + 54*(n-1); keep padding after it.
                int appsWidth = apps.Count == 0 ? Unit(72) : Unit(68) + Unit(40) + Unit(54) * (apps.Count - 1) + Unit(14);
                int wanted = Math.Min(maximumRail.Width, appsWidth + Reserved + TrayWidth + (media > 0 ? media + Unit(17) : 0));
                if (railMeasured && wanted == railTarget) return;
                bool first = !railMeasured;
                railMeasured = true;
                railFrom = Width;
                railTarget = wanted;
                railStartTick = now;
                if (first || !SystemInformation.IsMenuAnimationEnabled) ApplyRailWidth(wanted);
                else if (railFrom != railTarget) EnsureAnim();
            }
            void ApplyRailWidth(int width)
            {
                if (width == Width) return;
                var rail = new Rectangle(maximumRail.Left + (maximumRail.Width - width) / 2, maximumRail.Top, width, maximumRail.Height);
                railSizing = true;
                try { SetRailBounds(rail); }
                finally { railSizing = false; }
                if (owner != null) TaskbarRow.RequestLayout();
            }
            internal bool AdvanceRail(int now)
            {
                if (!railMeasured || Width == railTarget) return false;
                double t = Math.Min(1.0, Math.Max(0, unchecked(now - railStartTick)) / (double)RailMotionMs);
                double remaining = 1 - t;
                double eased = 1 - remaining * remaining * remaining;
                ApplyRailWidth((int)Math.Round(railFrom + (railTarget - railFrom) * eased));
                return Width != railTarget;
            }
            readonly CustomTaskbar owner;
            readonly float scale;
            readonly ToolTip tip = new ToolTip();
            readonly LayeredSurface surface = new LayeredSurface();
            readonly Font clockFont, dateFont, langFont;
            readonly List<AppItem> apps = new List<AppItem>();
            readonly List<AppItem> running = new List<AppItem>();
            List<AppItem> pins = new List<AppItem>();
            readonly List<string> order = new List<string>(), localPins = new List<string>(), hiddenPins = new List<string>();
            FileSystemWatcher pinWatcher;
            string pinFolder;
            internal string LayoutFile;
            int pinVersion;
            bool dragging, pendingMerge, pendingPins;
            AppItem held;
            Point pressPoint;
            int dragX;
            readonly List<AppItem> beforeDrag = new List<AppItem>();
            readonly List<Rectangle> appRects = new List<Rectangle>();
            readonly ContextMenuStrip menu = new ContextMenuStrip();
            readonly WinTimer animTimer = new WinTimer(), trayTimer = new WinTimer(); int lastMinute = -1;
            readonly Dictionary<int, float> btnHover = new Dictionary<int, float>();
            Rectangle startRect, soundRect, clockRect, moreRect, trayRect, micRect, langRect, netRect;
            int shellMessage, taskbarMessage, hot = -10, pressed = -10;
            bool queued, micMuted, netOnline = true, netWifi;
            string inputLang = "ENG";
            float activeIndX = -1f, micPulse, lightX = -1, lightAlpha;
            int lastFrameTick;
            float lightTarget = -1;
            IntPtr showHook, fgHook, focusHook;
            Native.WinEventProc showProc, fgProc;
            internal int Reserved;
            internal bool Sample, PreviewLight;
            internal Bar(CustomTaskbar owner, float scale)
            {
                this.owner = owner; this.scale = scale;
                LayoutFile = owner == null ? null : owner.host.Cfg.File;
                Text = "BatteryDock Custom Taskbar"; FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                clockFont = new Font("Segoe UI Semibold", 13.5f * scale, GraphicsUnit.Pixel);
                dateFont = new Font("Segoe UI", 10.5f * scale, GraphicsUnit.Pixel);
                langFont = new Font("Segoe UI Semibold", 11 * scale, GraphicsUnit.Pixel);
                animTimer.Interval = 12;
                animTimer.Tick += OnAnimTick;
                trayTimer.Interval = 450;
                trayTimer.Tick += OnTrayTick;
                menu.Opening += delegate { BuildMenu(); };
                AccessibleName = "BatteryDock taskbar";
            }
            internal int Unit(int v) { return (int)Math.Round(v * scale); }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams
            {
                get { var cp = base.CreateParams; cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE; if (!Sample) cp.ExStyle |= Native.WS_EX_LAYERED; return cp; }
            }
            internal void RefreshTrayState()
            {
                if (Sample) { inputLang = Lang.Arabic ? "\u0639" : "ENG"; netOnline = true; netWifi = false; micMuted = false; return; }
                try { micMuted = BDSound.SoundModule.IsSystemMicMuted(); } catch (Exception) { }
                inputLang = ReadInputLang();
                ReadNetworkState();
            }
            string ReadInputLang()
            {
                try
                {
                    var gui = new Api.GUITHREADINFO();
                    gui.cbSize = Marshal.SizeOf(typeof(Api.GUITHREADINFO));
                    IntPtr fg = Native.GetForegroundWindow();
                    IntPtr target = fg;
                    if (Api.GetGUIThreadInfo(0, ref gui) && gui.hwndFocus != IntPtr.Zero && gui.hwndFocus != Handle) target = gui.hwndFocus;
                    if (target != IntPtr.Zero)
                    {
                        IntPtr core = Api.FindChild(target, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
                        if (core != IntPtr.Zero) target = core;
                    }
                    uint pid;
                    uint tid = target != IntPtr.Zero ? Native.GetWindowThreadProcessId(target, out pid) : 0;
                    long raw = tid != 0 ? Api.GetKeyboardLayout(tid).ToInt64() : 0;
                    int langId = (int)(raw & 0xFFFF);
                    if (langId == 0 && fg != IntPtr.Zero)
                    {
                        tid = Native.GetWindowThreadProcessId(fg, out pid);
                        raw = tid != 0 ? Api.GetKeyboardLayout(tid).ToInt64() : 0;
                        langId = (int)(raw & 0xFFFF);
                    }
                    if (langId == 0) langId = (int)(Api.GetKeyboardLayout(0).ToInt64() & 0xFFFF);
                    if (langId == 0) return "ENG";
                    int primary = langId & 0x3FF;
                    if (primary == 0x01) return "\u0639";
                    if (primary == 0x09) return "ENG";
                    var ci = new CultureInfo(langId);
                    string iso = ci.TwoLetterISOLanguageName;
                    if (string.Equals(iso, "ar", StringComparison.OrdinalIgnoreCase)) return "\u0639";
                    if (string.Equals(iso, "en", StringComparison.OrdinalIgnoreCase)) return "ENG";
                    return iso.ToUpperInvariant();
                }
                catch (Exception) { return inputLang ?? "ENG"; }
            }
            void ReadNetworkState()
            {
                try
                {
                    netOnline = NetworkInterface.GetIsNetworkAvailable();
                    netWifi = false;
                    if (!netOnline) return;
                    foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up) continue;
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) { netWifi = true; break; }
                    }
                }
                catch (Exception) { netOnline = true; }
            }
            WinTapHook startKey;
            bool startKeyPosted;
            bool CanRouteStartKey()
            {
                return owner != null && !IsDisposed && IsHandleCreated && Visible && !TaskbarRow.FullscreenActive;
            }
            void QueueKeyboardStart()
            {
                if (startKeyPosted || !CanRouteStartKey()) return;
                startKeyPosted = true;
                try
                {
                    BeginInvoke((Action)delegate {
                        startKeyPosted = false;
                        if (CanRouteStartKey()) ShowStartLauncher();
                    });
                }
                catch (InvalidOperationException) { startKeyPosted = false; }
            }
            internal void StartWatching()
            {
                if (!Sample && owner != null && startKey == null)
                    startKey = new WinTapHook(CanRouteStartKey, QueueKeyboardStart);
                StartPinnedWatching(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"));
                shellMessage = Native.RegisterWindowMessage("SHELLHOOK"); taskbarMessage = Native.RegisterWindowMessage("TaskbarCreated");
                Native.RegisterShellHookWindow(Handle);
                showProc = delegate(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time)
                { if (obj == 0 && Api.IsShellBar(hwnd) && owner != null) owner.HideNative(); };
                showHook = Native.SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, showProc, 0, 0, 2);
                fgProc = delegate(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time)
                {
                    if (IsDisposed || !IsHandleCreated || hwnd == Handle) return;
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            if (IsDisposed) return;
                            string nextLang = ReadInputLang();
                            if (nextLang != inputLang) { inputLang = nextLang; Invalidate(); }
                        });
                    }
                    catch (InvalidOperationException) { }
                };
                fgHook = Native.SetWinEventHook(0x0003, 0x0003, IntPtr.Zero, fgProc, 0, 0, 2);
                if (!Sample && !trayTimer.Enabled) trayTimer.Start();
                focusHook = Native.SetWinEventHook(0x8005, 0x8005, IntPtr.Zero, fgProc, 0, 0, 2);
            }
            void OnTrayTick(object sender, EventArgs e)
            {
                if (Sample || IsDisposed || !Visible) { trayTimer.Stop(); return; }
                bool dirty = false;
                string nl = ReadInputLang();
                if (nl != inputLang) { inputLang = nl; dirty = true; }
                int min = DateTime.Now.Minute;
                if (min != lastMinute) { lastMinute = min; dirty = true; }
                if (dirty) { Invalidate(); if (!Sample && IsHandleCreated && Visible) PresentFrame(); }
            }
            void EnsureAnim()
            {
                if (!Sample && !IsDisposed && !animTimer.Enabled)
                {
                    lastFrameTick = Environment.TickCount;
                    animTimer.Start();
                }
            }
            void OnAnimTick(object sender, EventArgs e)
            {
                if (Sample || IsDisposed || !Visible) { animTimer.Stop(); return; }
                bool any = false;
                // Time-based easing stays consistent when Windows coalesces paint events.
                int now = Environment.TickCount;
                if (AdvanceRail(now)) any = true;
                float dt = Math.Min(65, Math.Max(1, unchecked(now - lastFrameTick)));
                lastFrameTick = now;
                float speed = 1f - (float)Math.Exp(-dt / 61f);
                float targetLight = lightTarget < 0 ? 0 : 1;
                if (Math.Abs(lightAlpha - targetLight) > .01f)
                {
                    lightAlpha += (targetLight - lightAlpha) * speed;
                    any = true;
                }
                else lightAlpha = targetLight;
                if (lightTarget >= 0 && Math.Abs(lightX - lightTarget) > .4f)
                {
                    lightX += (lightTarget - lightX) * (1f - (float)Math.Exp(-dt / 43f));
                    any = true;
                }
                for (int i = 0; i < apps.Count; i++)
                {
                    float target = pressed == i ? .6f : hot == i ? 1f :
                        (hot >= 0 && Math.Abs(hot - i) == 1 ? .24f : 0f);
                    if (dragging) target = apps[i] == held ? .65f : 0;
                    if (apps[i].Step(target, dt)) any = true;
                    if (Math.Abs(apps[i].Shift) > .35f)
                    { apps[i].Shift *= (float)Math.Exp(-dt / 62f); any = true; }
                    else apps[i].Shift = 0f;
                }
                int[] keys = new int[] { -1, -2, -3, -4, -5, -6, -7, -8 };
                for (int k = 0; k < keys.Length; k++)
                {
                    int key = keys[k];
                    float target = (hot == key || pressed == key) ? 1f : 0f;
                    float cur = btnHover.ContainsKey(key) ? btnHover[key] : 0f;
                    if (Math.Abs(target - cur) > 0.01f) { btnHover[key] = cur + (target - cur) * speed; any = true; }
                    else btnHover[key] = target;
                }
                if (micPulse > 0.01f) { micPulse *= 0.84f; any = true; } else micPulse = 0f;
                Geometry();
                IntPtr active = Native.GetForegroundWindow();
                float targetIndX = -1f;
                for (int i = 0; i < appRects.Count; i++)
                {
                    if (apps[i].Active(active))
                    {
                        targetIndX = appRects[i].X + (appRects[i].Width - Unit(16)) / 2f;
                        break;
                    }
                }
                if (targetIndX >= 0f)
                {
                    if (activeIndX < 0f) { activeIndX = targetIndX; }
                    else if (Math.Abs(targetIndX - activeIndX) > 0.4f) { activeIndX += (targetIndX - activeIndX) * speed; any = true; }
                    else { activeIndX = targetIndX; }
                }
                else { activeIndX = -1f; }
                // A layered window has no backing paint region on some desktop compositors.
                // Submit the frame on the animation tick, including the final resting position.
                if (IsHandleCreated) PresentFrame();
                if (!any) animTimer.Stop();
            }
            float HoverOf(int key)
            {
                if (Sample) return (hot == key || pressed == key) ? 1f : 0f;
                if (key >= 0 && key < apps.Count) return apps[key].Hover;
                float v;
                return btnHover.TryGetValue(key, out v) ? v : 0f;
            }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x21) { m.Result = new IntPtr(3); return; }
                if (shellMessage != 0 && m.Msg == shellMessage)
                {
                    if (m.WParam.ToInt32() == 8) { string nl = ReadInputLang(); if (nl != inputLang) { inputLang = nl; Invalidate(); } }
                    QueueRefresh();
                }
                if (taskbarMessage != 0 && m.Msg == taskbarMessage && owner != null) { owner.HideNative(); QueueRefresh(); }
                if (m.Msg == 0x1E) Invalidate(); // WM_TIMECHANGE
                if (m.Msg == 0x0051) { inputLang = ReadInputLang(); Invalidate(); } // WM_INPUTLANGCHANGE
                base.WndProc(ref m);
            }
            void QueueRefresh()
            {
                if (queued || IsDisposed || !IsHandleCreated) return; queued = true;
                try { BeginInvoke((Action)delegate { queued = false; if (!IsDisposed) RefreshApps(); }); } catch (InvalidOperationException) { queued = false; }
            }
            internal void RefreshApps()
            {
                if (Sample) { Invalidate(); return; }
                var next = new List<AppItem>();
                Api.EnumWindows(delegate(IntPtr hwnd, IntPtr unused)
                {
                    if (!Api.IsAppWindow(hwnd)) return true;
                    var text = new StringBuilder(512); Api.GetWindowText(hwnd, text, text.Capacity);
                    if (text.Length == 0) return true;
                    AppItem item = running.Find(delegate(AppItem old) { return old.Window == hwnd; });
                    if (item == null)
                    {
                        item = new AppItem { Window = hwnd, Icon = Api.WindowIcon(hwnd) };
                        Native.GetWindowThreadProcessId(hwnd, out item.Pid);
                        LoadAppDetails(item);
                    }
                    item.Title = text.ToString(); next.Add(item); return next.Count < 128;
                }, IntPtr.Zero);
                // Keep existing task order when activation changes EnumWindows' Z order.
                foreach (AppItem old in running) if (!next.Contains(old)) old.Dispose();
                running.Clear(); running.AddRange(next);
                MergeApps();
            }
            void MergeApps()
            {
                if (held != null) { pendingMerge = true; return; }
                pendingMerge = false;
                var list = BuildAppList(pins, running, apps, Native.GetForegroundWindow());
                // Stable insertion sort. Unknown programs keep their activation-independent order.
                for (int i = 1; i < list.Count; i++)
                {
                    var item = list[i];
                    int rank = order.IndexOf(item.Key);
                    if (rank < 0) continue;
                    int j = i;
                    while (j > 0)
                    {
                        int prev = order.IndexOf(list[j-1].Key);
                        if (prev >= 0 && prev <= rank) break;
                        list[j] = list[j-1]; j--;
                    }
                    list[j] = item;
                }
                if (hot >= 0 && (hot >= apps.Count || hot >= list.Count || apps[hot] != list[hot])) hot = -10;
                bool countChanged = apps.Count != list.Count;
                apps.Clear(); apps.AddRange(list);
                if (countChanged && !maximumRail.IsEmpty)
                    SetRowContent(Reserved, MediaWidth, Environment.TickCount);
                EnsureAnim(); Invalidate();
            }
            void ReadList(string key, List<string> dest)
            {
                dest.Clear();
                if (string.IsNullOrEmpty(LayoutFile)) return;
                var buf = new StringBuilder(32000);
                Native.GetPrivateProfileString("DockApps", key, "", buf, buf.Capacity, LayoutFile);
                foreach (string v in buf.ToString().Split(';'))
                    if (v.Length != 0) try { dest.Add(Encoding.UTF8.GetString(Convert.FromBase64String(v))); } catch (FormatException) { }
            }
            void WriteList(string key, List<string> source)
            {
                if (string.IsNullOrEmpty(LayoutFile)) return;
                string data = string.Join(";", source.ConvertAll(v => Convert.ToBase64String(Encoding.UTF8.GetBytes(v))).ToArray());
                if (data.Length >= 32000 || !Native.WritePrivateProfileString("DockApps", key, data, LayoutFile))
                    MessageBox.Show(T("Could not save dock settings.", "تعذر حفظ إعدادات الشريط."), "BatteryDock");
            }
            internal void StartPinnedWatching(string path)
            {
                pinFolder = path;
                ReadList("Order", order); ReadList("Pinned", localPins); ReadList("Hidden", hiddenPins);
                try
                {
                    pinWatcher = new FileSystemWatcher(path,"*.lnk");
                    pinWatcher.SynchronizingObject = this;
                    pinWatcher.Created += PinChanged; pinWatcher.Deleted += PinChanged;
                    pinWatcher.Changed += PinChanged; pinWatcher.Renamed += PinChanged;
                    pinWatcher.EnableRaisingEvents = true;
                }
                catch (Exception) { }
                ReloadPins();
            }
            void PinChanged(object sender, FileSystemEventArgs e) { ReloadPins(); }
            void ReloadPins()
            {
                if (IsDisposed || !IsHandleCreated) return;
                int version = ++pinVersion;
                string folder = pinFolder;
                var saved = localPins.ToArray();
                var hidden = hiddenPins.ToArray();
                var worker = new Thread(delegate()
                {
                    var next = PinCatalog.Read(folder);
                    foreach (var p in next.ToArray()) if (Array.IndexOf(hidden,p.Key)>=0) { next.Remove(p); p.Dispose(); }
                    foreach (var entry in saved)
                    {
                        try
                        {
                            var item = PinCatalog.Local(entry);
                            if (item == null) continue;
                            if (next.Exists(p => p.Key == item.Key)) item.Dispose(); else next.Add(item);
                        }
                        catch (Exception) { }
                    }
                    try
                    {
                        BeginInvoke((Action)delegate {
                            if (IsDisposed || version != pinVersion || held != null)
                            {
                                if (held != null) pendingPins = true;
                                foreach (var item in next) item.Dispose();
                                return;
                            }
                            foreach (var pin in pins) pin.Dispose();
                            pins = next; MergeApps();
                        });
                    }
                    catch (InvalidOperationException) { foreach (var item in next) item.Dispose(); }
                });
                worker.IsBackground = true;
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
            }
            internal void TogglePin(AppItem app)
            {
                string entry = app.FilePath + "|" + (app.AppId ?? "");
                if (app.Pinned)
                {
                    localPins.RemoveAll(p => string.Equals(p,entry,StringComparison.OrdinalIgnoreCase));
                    if (!hiddenPins.Contains(app.Key)) hiddenPins.Add(app.Key);
                }
                else
                {
                    hiddenPins.Remove(app.Key);
                    if (!localPins.Contains(entry)) localPins.Add(entry);
                }
                WriteList("Pinned",localPins); WriteList("Hidden",hiddenPins);
                SaveOrder(); ReloadPins();
            }
            void LoadAppDetails(AppItem item)
            {
                // Shell resources can take time to load. Never stall hover animation or shell events.
                ThreadPool.QueueUserWorkItem(delegate
                {
                    Bitmap large = null;
                    string path = null, name = null, appId = null;
                    try
                    {
                        using (Process p = Process.GetProcessById((int)item.Pid))
                        {
                            name = p.ProcessName;
                            path = p.MainModule.FileName;
                            appId = PinCatalog.Identity(p);
                            if (string.Equals(name,"explorer",StringComparison.OrdinalIgnoreCase)) appId = "Microsoft.Windows.Explorer";
                        }
                        string product = FileVersionInfo.GetVersionInfo(path).ProductName;
                        if (!string.IsNullOrWhiteSpace(product)) name = product;
                        large = Api.LargeIcon(path);
                    }
                    catch (Exception) { }
                    try
                    {
                        BeginInvoke((Action)delegate {
                            if (!IsDisposed && running.Contains(item))
                            {
                                item.FilePath = path; item.Name = name; item.AppId = appId;
                                if (large != null && (item.Icon == null || item.Icon.Width < large.Width))
                                {
                                    if (item.Icon != null) item.Icon.Dispose();
                                    item.Icon = large; large = null; Invalidate();
                                }
                                MergeApps();
                            }
                            if (large != null) large.Dispose();
                        });
                    }
                    catch (InvalidOperationException) { if (large != null) large.Dispose(); }
                });
            }
            void Geometry()
            {
                int button = Unit(40), y = headroom + (Height - headroom - button) / 2;
                startRect = new Rectangle(Unit(14), y, button, button);
                clockRect = new Rectangle(Width - Unit(97), y, Unit(84), button);
                soundRect = new Rectangle(Width - Unit(137), y, button, button);
                netRect = new Rectangle(Width - Unit(170), y, Unit(33), button);
                langRect = new Rectangle(Width - Unit(203), y, Unit(33), button);
                micRect = new Rectangle(Width - Unit(236), y, Unit(33), button);
                trayRect = new Rectangle(Width - Unit(264), y, Unit(28), button);
                appRects.Clear(); moreRect = Rectangle.Empty;
                int end = (MediaReady ? MediaX : BatteryX) - Unit(12);
                int first = Unit(68);
                int pitch = Unit(54);
                int room = end - first - button;
                // Compress the spacing first, then reserve an accessible overflow button.
                if (apps.Count > 1 && room > 0)
                    pitch = Math.Max(Unit(44), Math.Min(pitch, room / (apps.Count - 1)));
                int available = room < 0 ? 0 : 1 + room / Math.Max(1, pitch);
                int count = apps.Count > available ? Math.Max(0, available - 1) : apps.Count;
                for (int i = 0; i < count; i++) appRects.Add(new Rectangle(first + pitch * i, y, button, button));
                if (count < apps.Count && available > 0) moreRect = new Rectangle(first + pitch * count, y, button, button);
            }
            void FillGlassCapsule(Graphics g, Rectangle r, float alpha, bool dark, Color tint, int radius)
            {
                if (alpha <= 0.01f) return;
                int a = Math.Min(255, Math.Max(0, (int)Math.Round(alpha)));
                using (GraphicsPath path = Art.Round(r, radius))
                {
                    using (var fill = new LinearGradientBrush(r,
                        Color.FromArgb(a, tint),
                        Color.FromArgb(Math.Max(0, a / 2), tint),
                        LinearGradientMode.Vertical))
                        g.FillPath(fill, path);
                    int rimA = Math.Min(255, (int)Math.Round(a * (dark ? 1.5f : 1.8f)));
                    using (var rim = new Pen(Color.FromArgb(rimA, 255, 255, 255), Math.Max(1f, scale)))
                        g.DrawPath(rim, path);
                }
            }
            void FillHoverBubble(Graphics g, Rectangle r, float progress, bool dark)
            {
                if (progress <= 0.01f) return;
                int rad = Math.Min(r.Width, r.Height) / 2;
                Color baseTint = dark ? Color.FromArgb(220, 235, 255) : Color.FromArgb(255, 255, 255);
                Rectangle bubble = Rectangle.Inflate(r, -Unit(3), -Unit(3));
                FillGlassCapsule(g, bubble, progress * (dark ? 24f : 100f), dark, baseTint, Math.Min(rad, bubble.Height / 2));
            }
            void TextInk(Graphics g, string text, Font font, Rectangle r, Color color)
            {
                using (var brush = new SolidBrush(color))
                using (var format = new StringFormat(StringFormatFlags.NoWrap))
                {
                    format.Alignment = StringAlignment.Center; format.LineAlignment = StringAlignment.Center;
                    format.Trimming = StringTrimming.EllipsisCharacter;
                    g.DrawString(text, font, brush, r, format);
                }
            }
            Rectangle IconRect(Rectangle target, int size, int key)
            {
                float h = HoverOf(key);
                if (key >= 0)
                {
                    int side = Math.Max(1, (int)Math.Round(Unit(size) * (1f + .64f * h)));
                    return new Rectangle(target.X + (target.Width - side) / 2,
                        target.Y + (target.Height - side) / 2 - (int)Math.Round(Unit(22) * h), side, side);
                }
                bool app = key == -1;
                float factor = pressed == key ? 0.94f : (1f + (app ? .12f : .06f) * h);
                int edge = Math.Max(1, (int)Math.Round(Unit(size) * factor));
                return new Rectangle(target.X + (target.Width - edge) / 2, target.Y + (target.Height - edge) / 2 - (app ? (int)Math.Round(2 * scale * h) : 0), edge, edge);
            }
            protected override void OnPaintBackground(PaintEventArgs e) { }
            protected override void OnShown(EventArgs e)
            {
                base.OnShown(e);
                if (!Sample) PresentFrame();
            }
            protected override void OnVisibleChanged(EventArgs e)
            {
                base.OnVisibleChanged(e);
                if (!Visible && volumePopup != null && !volumePopup.IsDisposed) volumePopup.Close();
                if (!Visible && quickSettings != null && !quickSettings.IsDisposed) quickSettings.Close();
                if (!Visible && startLauncher != null && !startLauncher.IsDisposed) startLauncher.Hide();
                if (!Sample && !IsDisposed && Visible && !trayTimer.Enabled) trayTimer.Start();
            }
            protected override void OnSizeChanged(EventArgs e)
            {
                base.OnSizeChanged(e);
                if (!railSizing && !Sample && IsHandleCreated && Visible) PresentFrame();
                else if (railSizing) Invalidate();
            }
            // Render directly into an alpha bitmap; DrawToBitmap uses a GDI HDC that loses transparent corners.
            internal Bitmap RenderFrame()
            {
                var frame = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try { using (Graphics g = Graphics.FromImage(frame)) DrawBar(g); return frame; }
                catch { frame.Dispose(); throw; }
            }
            void PresentFrame()
            {
                if (IsDisposed || !IsHandleCreated || Width <= 0 || Height <= 0 || !surface.Ensure(Width, Height)) return;
                using (Graphics g = Graphics.FromImage(surface.Bitmap)) DrawBar(g);
                surface.Push(Handle, Left, Top, 255);
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                if (Sample) DrawBar(e.Graphics); else PresentFrame();
                base.OnPaint(e);
            }
            // Feathered reflections, clipped to the curved rim. The hover light only runs on pointer movement.
            static void Reflection(Graphics g, RectangleF r, Color color)
            {
                using (var lens = new GraphicsPath())
                {
                    lens.AddEllipse(r);
                    using (var glow = new PathGradientBrush(lens))
                    {
                        glow.CenterColor = color;
                        glow.SurroundColors = new[] { Color.FromArgb(0, color) };
                        g.FillPath(glow, lens);
                    }
                }
            }
            void PaintRail(Graphics g, bool dark)
            {
                float inset = 4f * scale;
                var body = new RectangleF(inset, inset, Width - 2 * inset, Height - headroom - 2 * inset);
                float rad = body.Height / 2f;
                Glass.Shadow(g, body, rad, dark, scale);
                using (GraphicsPath path = Art.Round(body, rad))
                using (var fill = new LinearGradientBrush(RectangleF.Inflate(body, 0, 1), Color.Black, Color.Black, LinearGradientMode.Vertical))
                using (var rim = new LinearGradientBrush(body, Color.White, Color.Transparent, 18f))
                {
                    fill.InterpolationColors = new ColorBlend {
                        Positions = new[] { 0f, .18f, .53f, .87f, 1f },
                        Colors = dark
                            ? new[] { Color.FromArgb(175, 86, 96, 122), Color.FromArgb(161, 53, 61, 80), Color.FromArgb(158, 34, 40, 57), Color.FromArgb(164, 40, 47, 66), Color.FromArgb(170, 76, 88, 106) }
                            : new[] { Color.FromArgb(213, Color.White), Color.FromArgb(204, 239, 244, 255), Color.FromArgb(190, 216, 231, 247), Color.FromArgb(204, 228, 239, 251), Color.FromArgb(230, Color.White) }
                    };
                    GraphicsState saved = g.Save();
                    g.SetClip(path);
                    if (railOptics != null)
                    {
                        float sampleWidth=Math.Min(body.Width,railOptics.Width);
                        var focus=new RectangleF((railOptics.Width-sampleWidth)/2,0,sampleWidth,railOptics.Height);
                        g.DrawImage(railOptics,body,focus,GraphicsUnit.Pixel);
                    }
                    g.FillPath(fill, path);
                    float h = body.Height, w = body.Width;
                    Reflection(g, new RectangleF(-w * .10f, -h * .76f, w * .55f, h * 1.6f), Color.FromArgb(dark ? 29 : 88, 181, 218, 255));
                    Reflection(g, new RectangleF(w * .39f, h * .28f, w * .55f, h * 1.75f), Color.FromArgb(dark ? 23 : 32, 157, 142, 245));
                    if (lightAlpha > 0)
                        Reflection(g, new RectangleF(lightX - h*2, -h*.62f, h*4, h*2.1f), Color.FromArgb((int)(54*lightAlpha), 171, 223, 255));
                    g.Restore(saved);
                    rim.InterpolationColors = new ColorBlend {
                        Positions = new[] { 0f, .24f, .51f, .8f, 1f },
                        Colors = new[] { Color.FromArgb(184, Color.White), Color.FromArgb(54, 217, 234, 255), Color.FromArgb(91, 214, 228, 255), Color.FromArgb(42, 200, 216, 242), Color.FromArgb(170, Color.White) }
                    };
                    using (var edge = new Pen(rim, Math.Max(1f, scale))) g.DrawPath(edge, path);
                    RectangleF inner = RectangleF.Inflate(body, -1.15f * scale, -1.15f * scale);
                    using (var innerPath = Art.Round(inner, inner.Height / 2))
                    using (var light = new LinearGradientBrush(inner, Color.FromArgb(52, Color.White), Color.FromArgb(7, Color.White), LinearGradientMode.Vertical))
                    using (var edge = new Pen(light, Math.Max(1f, scale))) g.DrawPath(edge, innerPath);
                }
            }
            void Divider(Graphics g, float x, bool dark)
            {
                int mid = headroom + (Height - headroom) / 2;
                float h = Unit(13);
                Color tone = dark ? Color.White : Color.FromArgb(26, 45, 67);
                using (var fade = new LinearGradientBrush(new PointF(x, mid - h), new PointF(x, mid + h), tone, tone))
                {
                    fade.InterpolationColors = new ColorBlend {
                        Positions = new[] { 0f, .45f, .7f, 1f },
                        Colors = new[] { Color.FromArgb(0,tone), Color.FromArgb(59,tone), Color.FromArgb(49,tone), Color.FromArgb(0,tone) }
                    };
                    g.FillRectangle(fade, (float)Math.Round(x), mid - h, Math.Max(1, Unit(1)), h * 2);
                }
            }
            void DrawBar(Graphics g)
            {
                Geometry(); g.Clear(Color.Transparent); g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                bool dark = Sample ? !PreviewLight : owner == null || UiTheme.BarDark(owner.host.Cfg);
                Color fg = dark ? Color.FromArgb(246, 250, 255) : Color.FromArgb(22, 30, 44);
                Color sub = dark ? Color.FromArgb(221, 230, 239) : Color.FromArgb(66, 79, 99);
                Color mint = dark ? Color.FromArgb(144, 233, 212) : Color.FromArgb(16, 120, 108);
                Color coral = Color.FromArgb(248, 92, 104);
                GraphicsState railState = g.Save();
                g.TranslateTransform(0, headroom);
                PaintRail(g, dark);
                g.Restore(railState);
                Divider(g, Unit(61), dark);
                if (MediaReady) Divider(g, MediaX - Unit(9), dark);
                FillHoverBubble(g, startRect, HoverOf(-1), dark);
                Rectangle logo = IconRect(startRect, 24, -1);
                using (var ink = new LinearGradientBrush(logo, Color.FromArgb(104, 221, 255), Color.FromArgb(10, 132, 231), LinearGradientMode.ForwardDiagonal))
                {
                    int gap = Math.Max(1, (int)Math.Round(1.5f * scale));
                    int tile = (logo.Width - gap) / 2;
                    for (int r = 0; r < 2; r++) for (int c = 0; c < 2; c++)
                        g.FillRectangle(ink, logo.X + c * (tile + gap), logo.Y + r * (tile + gap), tile, tile);
                }
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                IntPtr active = Native.GetForegroundWindow();
                int activeIdx = -1;
                for (int i = 0; i < appRects.Count; i++)
                {
                    Rectangle r = appRects[i];
                    if (dragging && apps[i] == held) continue;
                    r.Offset((int)Math.Round(apps[i].Shift), 0);
                    bool selected = Sample ? i == 1 : apps[i].Active(active);
                    if (selected) activeIdx = i;
                    Rectangle icon = IconRect(r, 27, i);
                    float lift = HoverOf(i);
                    if (selected)
                    {
                        var spot = Rectangle.Inflate(r, -Unit(2), -Unit(2));
                        FillGlassCapsule(g, spot, (dark ? 40 : 118) * Math.Max(0, 1f - lift), dark, Color.White, spot.Height / 2);
                    }
                    if (lift > .005f)
                    {
                        float cx = r.Left + r.Width / 2f;
                        Reflection(g, new RectangleF(cx - Unit(24), r.Bottom - Unit(21), Unit(48), Unit(20)),
                            Color.FromArgb((int)(105 * lift), 6, 10, 20));
                        Reflection(g, RectangleF.Inflate(icon, Unit(6), Unit(6)), Color.FromArgb((int)(88 * lift), 147, 200, 255));
                        // Bridge the lifted icon to its original hit target using a nearly transparent pixel.
                        using (var bridge = new SolidBrush(Color.FromArgb(1, Color.Black)))
                            g.FillRectangle(bridge, r.X, icon.Top, r.Width, Math.Max(1, r.Bottom - icon.Top));
                    }
                    if (apps[i].Icon != null)
                    {
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(apps[i].Icon, icon);
                        g.PixelOffsetMode = PixelOffsetMode.Default;
                    }
                    else
                    {
                        // Windows without an icon get a neutral window glyph, never a stray title character.
                        var outline = Rectangle.Inflate(icon, -Unit(4), -Unit(6));
                        using (var frame = Art.Round(outline, Unit(4)))
                        using (var pen = new Pen(sub, 1.5f * scale))
                        {
                            g.DrawPath(pen, frame);
                            g.DrawLine(pen, outline.Left, outline.Top + Unit(6), outline.Right, outline.Top + Unit(6));
                        }
                    }
                    if (!selected && (!apps[i].Pinned || apps[i].Window != IntPtr.Zero))
                    {
                        int dSize = Math.Max(2, Unit(3));
                        using (var ink = new SolidBrush(Color.FromArgb(165, fg)))
                            g.FillEllipse(ink, r.X + (r.Width - dSize) / 2f, Height - Unit(8), dSize, dSize);
                    }
                }
                if (dragging && held != null && held.Icon != null)
                {
                    int d = Unit(37);
                    var floating = new Rectangle(dragX - d/2, headroom + (Height-headroom-d)/2 - Unit(12), d, d);
                    Reflection(g, RectangleF.Inflate(floating,Unit(8),Unit(8)), Color.FromArgb(110,164,212,250));
                    g.DrawImage(held.Icon,floating);
                    int slot = apps.IndexOf(held);
                    if (slot >= 0 && slot < appRects.Count)
                    {
                        Rectangle r = appRects[slot];
                        using (var pen = new Pen(mint, Math.Max(2,Unit(2))))
                            g.DrawLine(pen,r.Left+Unit(12),r.Bottom-Unit(5),r.Right-Unit(12),r.Bottom-Unit(5));
                    }
                }
                if (activeIdx >= 0)
                {
                    Rectangle ar = appRects[activeIdx];
                    float indW = Math.Max(3, Unit(4));
                    float indX = (!Sample && activeIndX >= 0f) ? (activeIndX + (Unit(16) - indW) / 2f) : (ar.X + (ar.Width - indW) / 2f);
                    using (var ink = new SolidBrush(mint))
                        g.FillEllipse(ink, indX, Height - Unit(9), indW, indW);
                }
                if (!moreRect.IsEmpty) { FillHoverBubble(g, moreRect, HoverOf(-4), dark); TextInk(g, "...", clockFont, moreRect, fg); }

                // System Tray Overflow chevron (^)
                FillHoverBubble(g, trayRect, HoverOf(-5), dark);
                using (var p = new Pen(sub, 1.5f * scale))
                {
                    p.LineJoin = LineJoin.Round; p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                    float cx = trayRect.X + trayRect.Width / 2f, cy = trayRect.Y + trayRect.Height / 2f;
                    g.DrawLines(p, new PointF[] { new PointF(cx - Unit(4), cy + Unit(2)), new PointF(cx, cy - Unit(2)), new PointF(cx + Unit(4), cy + Unit(2)) });
                }

                // Microphone Mute button
                if (micMuted)
                {
                    Rectangle badge = new Rectangle(micRect.X + Unit(2), micRect.Y + Unit(4), micRect.Width - Unit(4), micRect.Height - Unit(8));
                    FillGlassCapsule(g, badge, (dark ? 54f : 72f) + micPulse * 40f, dark, coral, badge.Height / 2);
                }
                FillHoverBubble(g, micRect, HoverOf(-6), dark);
                DrawMicIcon(g, IconRect(micRect, 19, -6), micMuted ? coral : fg, micMuted);

                // Keyboard Language indicator (ع / ENG)
                FillHoverBubble(g, langRect, HoverOf(-7), dark);
                TextInk(g, inputLang, langFont, langRect, fg);

                // Network Status icon
                FillHoverBubble(g, netRect, HoverOf(-8), dark);
                DrawNetworkIcon(g, IconRect(netRect, 19, -8), netOnline ? fg : sub, netOnline, netWifi);

                // Sound / Volume icon
                FillHoverBubble(g, soundRect, HoverOf(-2), dark);
                using (var p = new Pen(fg, 1.45f * scale))
                {
                    p.LineJoin = LineJoin.Round; p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                    Rectangle sr = IconRect(soundRect, 20, -2);
                    float x = sr.Left + scale, cy = sr.Top + sr.Height / 2f, z = sr.Width / 23f;
                    g.DrawPolygon(p, new PointF[] {
                        new PointF(x, cy - 3*z), new PointF(x + 4*z, cy - 3*z), new PointF(x + 9*z, cy - 7*z),
                        new PointF(x + 9*z, cy + 7*z), new PointF(x + 4*z, cy + 3*z), new PointF(x, cy + 3*z) });
                    for (int i = 0; i < 3; i++)
                    {
                        float rad = (5 + i * 3.6f) * z;
                        g.DrawArc(p, x + 8*z - rad, cy - rad, 2*rad, 2*rad, -39, 78);
                    }
                }

                FillHoverBubble(g, clockRect, HoverOf(-3), dark);
                DateTime now = Sample ? new DateTime(2026, 12, 14, 0, 32, 0) : DateTime.Now;
                int mid = headroom + (Height - headroom) / 2;
                TextInk(g, now.ToString("h:mm tt", CultureInfo.InvariantCulture), clockFont,
                    new Rectangle(clockRect.X, mid - Unit(17), clockRect.Width, Unit(18)), fg);
                TextInk(g, now.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture), dateFont,
                    new Rectangle(clockRect.X, mid + Unit(1), clockRect.Width, Unit(14)), sub);
            }
            void DrawMicIcon(Graphics g, Rectangle r, Color c, bool muted)
            {
                using (var p = new Pen(c, 1.5f * scale))
                {
                    p.LineJoin = LineJoin.Round; p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                    float cx = r.X + r.Width / 2f;
                    float capW = r.Width * 0.34f, capH = r.Height * 0.50f;
                    var cap = new RectangleF(cx - capW / 2f, r.Y + r.Height * 0.12f, capW, capH);
                    using (GraphicsPath gp = Art.Round(Rectangle.Round(cap), Math.Max(2, (int)Math.Round(capW / 2f))))
                        g.DrawPath(p, gp);
                    float arcW = r.Width * 0.62f, arcH = r.Height * 0.44f;
                    g.DrawArc(p, cx - arcW / 2f, r.Y + r.Height * 0.30f, arcW, arcH, 0, 180);
                    float stemTop = r.Y + r.Height * 0.74f, stemBot = r.Y + r.Height * 0.88f;
                    g.DrawLine(p, cx, stemTop, cx, stemBot);
                    g.DrawLine(p, cx - r.Width * 0.22f, stemBot, cx + r.Width * 0.22f, stemBot);
                    if (muted) g.DrawLine(p, r.X + r.Width * 0.14f, r.Y + r.Height * 0.14f, r.Right - r.Width * 0.14f, r.Bottom - r.Height * 0.14f);
                }
            }
            void DrawNetworkIcon(Graphics g, Rectangle r, Color c, bool online, bool wifi)
            {
                using (var p = new Pen(c, 1.4f * scale))
                {
                    p.LineJoin = LineJoin.Round; p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                    if (wifi && online)
                    {
                        float cx = r.X + r.Width / 2f, cy = r.Y + r.Height * 0.76f;
                        g.DrawArc(p, cx - r.Width * 0.44f, cy - r.Height * 0.56f, r.Width * 0.88f, r.Height * 0.88f, -135, 90);
                        g.DrawArc(p, cx - r.Width * 0.26f, cy - r.Height * 0.34f, r.Width * 0.52f, r.Height * 0.52f, -135, 90);
                        using (var dot = new SolidBrush(c)) g.FillEllipse(dot, cx - 1.5f * scale, cy - 1.5f * scale, 3f * scale, 3f * scale);
                    }
                    else
                    {
                        // Ethernet monitor + cable icon matching Windows 11 tray
                        var mon = new RectangleF(r.X + r.Width * 0.10f, r.Y + r.Height * 0.22f, r.Width * 0.56f, r.Height * 0.42f);
                        g.DrawRectangle(p, mon.X, mon.Y, mon.Width, mon.Height);
                        float mx = mon.X + mon.Width / 2f;
                        g.DrawLine(p, mx, mon.Bottom, mx, mon.Bottom + r.Height * 0.14f);
                        g.DrawLine(p, mx - r.Width * 0.16f, mon.Bottom + r.Height * 0.14f, mx + r.Width * 0.16f, mon.Bottom + r.Height * 0.14f);
                        float plugX = r.X + r.Width * 0.76f;
                        g.DrawRectangle(p, plugX - r.Width * 0.08f, r.Y + r.Height * 0.16f, r.Width * 0.16f, r.Height * 0.24f);
                        g.DrawLine(p, plugX, r.Y + r.Height * 0.40f, plugX, r.Y + r.Height * 0.80f);
                        if (!online) g.DrawLine(p, r.X + r.Width * 0.14f, r.Y + r.Height * 0.14f, r.Right - r.Width * 0.14f, r.Bottom - r.Height * 0.14f);
                    }
                }
            }
            int Hit(Point p)
            {
                Geometry();
                for (int i = 0; i < appRects.Count; i++)
                    if (apps[i].Hover > .01f && IconRect(appRects[i], 27, i).Contains(p)) return i;
                if (startRect.Contains(p)) return -1;
                if (soundRect.Contains(p)) return -2;
                if (clockRect.Contains(p)) return -3;
                if (moreRect.Contains(p)) return -4;
                if (trayRect.Contains(p)) return -5;
                if (micRect.Contains(p)) return -6;
                if (langRect.Contains(p)) return -7;
                if (netRect.Contains(p)) return -8;
                for (int i = 0; i < appRects.Count; i++) if (appRects[i].Contains(p) || (apps[i].Hover > .01f &&
                    p.X >= appRects[i].Left && p.X < appRects[i].Right && p.Y < appRects[i].Top &&
                    p.Y >= IconRect(appRects[i], 27, i).Top)) return i;
                return -10;
            }
            void SaveOrder()
            {
                var visible = new List<string>();
                foreach (var item in apps) if (!visible.Contains(item.Key)) visible.Add(item.Key);
                var updated = new List<string>();
                int index = 0;
                foreach (string key in order)
                    updated.Add(visible.Contains(key) ? visible[index++] : key);
                while (index < visible.Count) updated.Add(visible[index++]);
                order.Clear(); order.AddRange(updated);
                WriteList("Order", order);
            }
            void MoveItem(int from, int to)
            {
                if (from < 0 || to < 0 || from == to || from >= apps.Count || to >= apps.Count) return;
                var moved = apps[from];
                apps.RemoveAt(from); apps.Insert(to,moved);
                if (from < appRects.Count && to < appRects.Count)
                {
                    int step = from < to ? 1 : -1;
                    for (int i=from; i!=to; i+=step)
                        apps[i].Shift += appRects[i+step].X - appRects[i].X;
                }
                EnsureAnim(); Invalidate();
            }
            void DragTo(int x)
            {
                Geometry();
                if (appRects.Count == 0) return;
                int from = apps.IndexOf(held);
                if (from < 0) return;
                dragX = Math.Max(appRects[0].Left, Math.Min(appRects[appRects.Count-1].Right,x));
                int nearest = 0;
                for (int i=1;i<appRects.Count;i++)
                    if (dragX >= (appRects[i-1].Right + appRects[i].Left)/2) nearest=i;
                MoveItem(from,nearest);
                hot = pressed = nearest;
                EnsureAnim();
            }
            void EndDrag(bool commit)
            {
                if (dragging)
                {
                    if (commit) SaveOrder();
                    else { apps.Clear(); apps.AddRange(beforeDrag); }
                    foreach(var item in apps) item.Shift = 0;
                }
                held = null; dragging = false; beforeDrag.Clear();
                pressed = -10; Cursor = Cursors.Default;
                if (pendingPins) { pendingPins = false; ReloadPins(); }
                if (pendingMerge) MergeApps();
                EnsureAnim(); Invalidate();
            }
            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (held != null && Capture && (e.Button & MouseButtons.Left) != 0)
                {
                    if (!dragging && Math.Abs(e.X-pressPoint.X) >= Math.Max(Unit(5),SystemInformation.DragSize.Width))
                    {
                        dragging=true; beforeDrag.AddRange(apps);
                        tip.Hide(this); tip.SetToolTip(this,""); Cursor=Cursors.SizeWE;
                    }
                    if (dragging) { DragTo(e.X); return; }
                }
                if (lightAlpha <= .01f) lightX = e.X;
                lightTarget = e.X;
                EnsureAnim();
                int hit = Hit(e.Location); if (hit == hot) return; hot = hit;
                string text = hit >= 0 ? apps[hit].Title
                    : hit == -1 ? T("Start", "ابدأ")
                    : hit == -2 ? T("Volume and apps", "الصوت والبرامج")
                    : hit == -3 ? DateTime.Now.ToLongDateString()
                    : hit == -4 ? T("More apps", "برامج أخرى")
                    : hit == -5 ? T("Show hidden icons", "إظهار الأيقونات المخفية")
                    : hit == -6 ? (micMuted ? T("Unmute microphone", "إلغاء كتم الميكروفون") : T("Mute microphone", "كتم الميكروفون"))
                    : hit == -7 ? T("Switch input language", "تغيير لغة الكتابة")
                    : hit == -8 ? (netOnline ? T("Network & Internet", "الشبكة والإنترنت") : T("No internet connection", "لا يوجد اتصال بالإنترنت"))
                    : "";
                tip.SetToolTip(this, text); EnsureAnim(); Invalidate();
            }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); lightTarget = -1; hot = -10; EnsureAnim(); Invalidate(); }
            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button == MouseButtons.Left)
                {
                    pressed=Hit(e.Location); pressPoint=e.Location;
                    if (pressed == -1 && owner != null)
                    {
                        // Toggle before focus transfers to a text box in the new menu.
                        pressed = -10;
                        ShowStartLauncher();
                        return;
                    }
                    held=pressed>=0 ? apps[pressed] : null;
                    Capture=true; EnsureAnim(); Invalidate();
                }
            }
            protected override void OnMouseCaptureChanged(EventArgs e)
            {
                base.OnMouseCaptureChanged(e);
                if (!Capture && (held != null || pressed != -10)) EndDrag(false);
            }
            protected override void OnMouseUp(MouseEventArgs e)
            {
                int down = pressed; bool moved = dragging;
                var original = held;
                if (moved && e.Button == MouseButtons.Left) DragTo(e.X);
                EndDrag(e.Button == MouseButtons.Left);
                Capture = false;
                if (moved) { hot = -10; return; }
                if (down >= 0 && (down >= apps.Count || apps[down] != original)) return;
                base.OnMouseUp(e); if (owner == null) return;
                if (e.Button == MouseButtons.Right)
                {
                    int rhit = Hit(e.Location);
                    if (rhit >= 0) { ShowApplicationMenu(apps[rhit], appRects[rhit]); return; }
                    if (rhit == -6) { ShowMicAppsPopup(); return; }
                    if (rhit == -2) { ShowVolumePopup(); return; }
                    if (rhit == -8) { ShowQuickSettings(); return; }
                    if (rhit == -1) { OpenNativeStart(Native.FindWindow("Shell_TrayWnd", null)); return; }
                    menu.Show(Cursor.Position);
                    return;
                }
                if (e.Button != MouseButtons.Left) return;
                int hit = Hit(e.Location);
                if (hit != down) return;
                if (hit >= 0) ActivateApp(apps[hit]);

                else if (hit == -2) ShowVolumePopup();
                else if (hit == -4)
                {
                    var overflow = new ContextMenuStrip(); if (Lang.Rtl) overflow.RightToLeft = RightToLeft.Yes;
                    foreach (AppItem item in apps)
                    {
                        AppItem target = item;
                        var entry = overflow.Items.Add((target.Title ?? target.Name ?? "").Replace("&","&&"));
                        entry.MouseDown += delegate(object s, MouseEventArgs mouse) {
                            if (mouse.Button == MouseButtons.Right)
                            {
                                overflow.Close();
                                BeginInvoke((Action)delegate { if (apps.Contains(target)) ShowApplicationMenu(target, moreRect); });
                            }
                        };
                        entry.Click += delegate { if ((Control.MouseButtons & MouseButtons.Right) == 0 && apps.Contains(target)) ActivateApp(target); };
                    }
                    overflow.Closed += delegate { if (!IsDisposed) BeginInvoke((Action)overflow.Dispose); else overflow.Dispose(); }; overflow.Show(Cursor.Position);
                }
                else if (hit == -5) OpenNativeTrayOverflow();
                else if (hit == -6)
                {
                    micMuted = BDSound.SoundModule.ToggleSystemMicMute();
                    micPulse = 1f;
                    tip.SetToolTip(this, micMuted ? T("Unmute microphone", "إلغاء كتم الميكروفون") : T("Mute microphone", "كتم الميكروفون"));
                    EnsureAnim();
                    Invalidate();
                }
                else if (hit == -7) CycleInputLanguage();
                else if (hit == -8) ShowQuickSettings();
            }
            TrayGlassPopup glassTray;
            readonly object trayWork = new object();
            bool trayReading;
            volatile Action cachedTrayTrigger;
            internal void PrepareTrayTrigger(IntPtr shell)
            {
                if (shell == IntPtr.Zero || !Api.IsWindowVisible(shell)) return;
                var prepare = new Thread(delegate() { cachedTrayTrigger = FindShellTrayTrigger(shell); });
                prepare.IsBackground = true;
                prepare.SetApartmentState(ApartmentState.MTA);
                prepare.Start();
                prepare.Join(300); // bounded startup wait; no UIA on the dock's UI thread
            }
            internal static bool TrayChevronMatches(string id, string name)
            {
                if (id == "NotificationChevron" || id == "ChevronIcon" || id == "NotificationChevronButton") return true;
                if (string.IsNullOrEmpty(name)) return false;
                string[] labels = {
                    "show hidden icons", "hide hidden icons",
                    "\u0627\u0644\u0623\u064a\u0642\u0648\u0646\u0627\u062a \u0627\u0644\u0645\u062e\u0641\u064a\u0629",
                    "ausgeblendete symbole", "ic\u00f4nes masqu\u00e9es", "iconos ocultos", "\u00edcones ocultos"
                };
                foreach (string label in labels)
                    if (name.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                return false;
            }
            static IntPtr NativeOverflow(IntPtr shell, bool visibleOnly)
            {
                uint shellPid;
                Native.GetWindowThreadProcessId(shell, out shellPid);
                if (shellPid == 0) return IntPtr.Zero;
                IntPtr found = IntPtr.Zero;
                Api.EnumWindows(delegate(IntPtr hwnd, IntPtr unused)
                {
                    if (visibleOnly && !Api.IsWindowVisible(hwnd)) return true;
                    var cls = new StringBuilder(128);
                    Native.GetClassName(hwnd, cls, cls.Capacity);
                    string value = cls.ToString();
                    if (value != "TopLevelWindowForOverflowXamlIsland" && value != "NotifyIconOverflowWindow") return true;
                    uint popupPid;
                    Native.GetWindowThreadProcessId(hwnd, out popupPid);
                    if (popupPid != shellPid) return true;
                    found = hwnd;
                    return false;
                }, IntPtr.Zero);
                return found;
            }
            static Action FindShellTrayTrigger(IntPtr shell)
            {
                try
                {
                    var root = UIA.AutomationElement.FromHandle(shell);
                    if (root != null)
                    {
                        var buttons = root.FindAll(UIA.TreeScope.Descendants,
                            new UIA.PropertyCondition(UIA.AutomationElement.ControlTypeProperty, UIA.ControlType.Button));
                        foreach (UIA.AutomationElement button in buttons)
                        {
                            var current = button.Current;
                            if (!TrayChevronMatches(current.AutomationId, current.Name)) continue;
                            object pattern;
                            if (button.TryGetCurrentPattern(UIA.InvokePattern.Pattern, out pattern))
                            {
                                var invoke = (UIA.InvokePattern)pattern;
                                return delegate { invoke.Invoke(); };
                            }
                            if (button.TryGetCurrentPattern(UIA.TogglePattern.Pattern, out pattern))
                            {
                                var toggle = (UIA.TogglePattern)pattern;
                                return delegate { toggle.Toggle(); };
                            }
                        }
                    }
                }
                catch (Exception) { }
                // Earlier Explorer builds expose a real Win32 button instead of XAML.
                IntPtr tray = Api.FindChild(shell, IntPtr.Zero, "TrayNotifyWnd", null);
                IntPtr btn = tray == IntPtr.Zero ? IntPtr.Zero : Api.FindChild(tray, IntPtr.Zero, "Button", null);
                if (btn == IntPtr.Zero || Api.FindChild(tray, btn, "Button", null) != IntPtr.Zero) return null;
                uint shellPid; Native.GetWindowThreadProcessId(shell, out shellPid);
                return delegate {
                    uint btnPid; Native.GetWindowThreadProcessId(btn, out btnPid);
                    if (btnPid != 0 && btnPid == shellPid)
                        Native.PostMessage(btn, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                };
            }
            internal static Point TrayPopupPosition(Rectangle arrow, Size popup, Rectangle monitor, int gap)
            {
                int centered = arrow.Left + (arrow.Width - popup.Width) / 2;
                return new Point(Math.Max(monitor.Left, Math.Min(monitor.Right - popup.Width, centered)),
                    Math.Max(monitor.Top, Math.Min(monitor.Bottom - popup.Height, arrow.Top - popup.Height - gap)));
            }
            void PositionTrayPopup(IntPtr popup)
            {
                Native.RECT r;
                if (!Native.GetWindowRect(popup, out r) || r.Right <= r.Left || r.Bottom <= r.Top) return;
                Rectangle anchor = new Rectangle(Left + trayRect.Left, RailBounds.Top, trayRect.Width, RailBounds.Height);
                Point p = TrayPopupPosition(anchor, new Size(r.Right-r.Left,r.Bottom-r.Top), Screen.FromRectangle(anchor).Bounds, Unit(6));
                Native.SetWindowPos(popup, IntPtr.Zero, p.X, p.Y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            }
            Rectangle TrayAnchor()
            {
                Geometry();
                return new Rectangle(Left + trayRect.Left, RailBounds.Top, trayRect.Width, RailBounds.Height);
            }
            void OpenNativeTrayOverflow()
            {
                if (owner == null) return;
                if (startLauncher != null && startLauncher.Visible) startLauncher.Hide();
                if (quickSettings != null && !quickSettings.IsDisposed) quickSettings.Close();
                if (volumePopup != null && !volumePopup.IsDisposed) volumePopup.Close();
                if (glassTray != null && glassTray.Visible)
                {
                    glassTray.Hide();
                    return;
                }
                IntPtr shell = Native.FindWindow("Shell_TrayWnd", null);
                if (shell == IntPtr.Zero) return;
                IntPtr nativeOpen = NativeOverflow(shell, true);
                if (nativeOpen != IntPtr.Zero && !trayReading)
                {
                    Native.PostMessage(nativeOpen, 0x001F, IntPtr.Zero, IntPtr.Zero);
                    Api.ShowWindow(nativeOpen, 0);
                    return;
                }
                if (glassTray == null || glassTray.IsDisposed)
                    glassTray = new TrayGlassPopup(scale, UiTheme.BarDark(owner.host.Cfg), ActivateGlassIcon, ShowNativeTrayOptions);
                glassTray.ShowAbove(TrayAnchor());
                if (trayReading) return;
                trayReading = true;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    List<TrayEntry> entries = new List<TrayEntry>();
                    bool ok = false;
                    try
                    {
                        lock (trayWork)
                        {
                            ok = WithTrayIcons(shell, delegate(UIA.AutomationElementCollection nodes)
                            {
                                foreach (UIA.AutomationElement node in nodes)
                                {
                                    string name = node.Current.Name;
                                    if (string.IsNullOrWhiteSpace(name)) continue;
                                    entries.Add(new TrayEntry { Name = name });
                                    if (entries.Count == 50) break;
                                }
                            });
                        }
                        PopulateTrayIcons(entries);
                    }
                    catch (Exception) { }
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            trayReading = false;
                            if (glassTray != null && !glassTray.IsDisposed) glassTray.SetEntries(entries, ok);
                            else DisposeTrayEntries(entries);
                        });
                    }
                    catch (InvalidOperationException) { DisposeTrayEntries(entries); }
                });
            }
            static void DisposeTrayEntries(List<TrayEntry> list)
            {
                foreach (TrayEntry entry in list) if (entry.Icon != null) entry.Icon.Dispose();
            }
            bool WithTrayIcons(IntPtr shell, Action<UIA.AutomationElementCollection> read)
            {
                if (shell != Native.FindWindow("Shell_TrayWnd", null)) return false;
                IntPtr popup = NativeOverflow(shell, false);
                if (popup == IntPtr.Zero)
                {
                    var invoke = cachedTrayTrigger ?? FindShellTrayTrigger(shell);
                    if (invoke != null) invoke(); // The original taskbar remains hidden.
                    for (int i = 0; i < 12 && popup == IntPtr.Zero; i++)
                    {
                        Thread.Sleep(24);
                        popup = NativeOverflow(shell, false);
                    }
                }
                Native.RECT r;
                if (popup == IntPtr.Zero || !Native.GetWindowRect(popup, out r)) return false;
                Rectangle original = r.ToRect(), desktop = SystemInformation.VirtualScreen;
                if (original.Width < 1 || original.Height < 1) return false;
                int hiddenX = desktop.Left - original.Width - 128;
                const uint placement = Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE;
                try
                {
                    if (!Native.SetWindowPos(popup, IntPtr.Zero, hiddenX, desktop.Top, 0, 0, placement)) return false;
                    Api.ShowWindow(popup, 4);
                    for (int i = 0; i < 8; i++)
                    {
                        if (NativeOverflow(shell, false) != popup || !Native.GetWindowRect(popup, out r) || r.Right > desktop.Left)
                            return false; // Never stage the native palette onscreen.
                        var root = UIA.AutomationElement.FromHandle(popup);
                        if (root != null)
                        {
                            var nodes = root.FindAll(UIA.TreeScope.Descendants,
                                new UIA.PropertyCondition(UIA.AutomationElement.AutomationIdProperty, "NotifyItemIcon"));
                            if (nodes.Count > 0) { read(nodes); return true; }
                        }
                        Thread.Sleep(32);
                    }
                    return true;
                }
                finally
                {
                    Api.ShowWindow(popup, 0);
                    Native.SetWindowPos(popup, IntPtr.Zero, original.X, original.Y, 0, 0, placement);
                }
            }
            void ActivateGlassIcon(TrayEntry entry)
            {
                if (glassTray != null) glassTray.Hide();
                string name = entry.Name;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        lock (trayWork)
                        {
                            IntPtr shell = Native.FindWindow("Shell_TrayWnd", null);
                            WithTrayIcons(shell, delegate(UIA.AutomationElementCollection nodes)
                            {
                                UIA.AutomationElement target = null;
                                foreach (UIA.AutomationElement node in nodes)
                                {
                                    if (!string.Equals(node.Current.Name, name, StringComparison.Ordinal)) continue;
                                    if (target != null) return; // ambiguity: never activate a different tray app
                                    target = node;
                                }
                                object pattern;
                                if (target != null && target.TryGetCurrentPattern(UIA.InvokePattern.Pattern, out pattern))
                                    ((UIA.InvokePattern)pattern).Invoke();
                            });
                        }
                    }
                    catch (Exception) { }
                });
            }
            void ShowNativeTrayOptions()
            {
                if (trayReading) return;
                if (glassTray != null) glassTray.Hide();
                IntPtr shell = Native.FindWindow("Shell_TrayWnd", null);
                IntPtr popup = NativeOverflow(shell, false);
                if (popup == IntPtr.Zero) return;
                PositionTrayPopup(popup);
                Api.ShowWindow(popup, 4);
                Api.SetForegroundWindow(popup);
                PositionTrayPopup(popup);
            }
            static string IconKey(string value)
            {
                if (string.IsNullOrEmpty(value)) return "";
                var text = new StringBuilder();
                bool space = false;
                foreach (char c in value)
                {
                    if (char.GetUnicodeCategory(c) == UnicodeCategory.Format) continue;
                    if (char.IsLetterOrDigit(c))
                    {
                        if (space && text.Length != 0) text.Append(' ');
                        text.Append(char.ToLowerInvariant(c));
                        space = false;
                    }
                    else space = true;
                }
                return text.ToString();
            }
            static bool SameIconPrefix(string name, string prefix)
            {
                return prefix.Length >= 4 && (name == prefix || name.StartsWith(prefix + " ", StringComparison.Ordinal));
            }
            internal static int CachedTrayIconScore(string rawName, string rawTooltip, string executable)
            {
                string name = IconKey(TrayEntry.ShortName(rawName));
                string tip = IconKey(TrayEntry.ShortName(rawTooltip));
                string stem;
                try { stem = IconKey(Path.GetFileNameWithoutExtension(executable ?? "")); }
                catch (ArgumentException) { stem = ""; }
                if (name.Length == 0) return 0;
                if (tip.Length >= 3 && name == tip) return 1100;
                if (SameIconPrefix(name, tip)) return 1040 + Math.Min(tip.Length, 45);
                if (stem.Length >= 3 && name == stem) return 980;
                if (SameIconPrefix(name, stem)) return 900 + Math.Min(stem.Length, 45);
                // A few well-known Explorer/System hosts do not use their EXE name as a tooltip.
                if (stem == "securityhealthsystray" && (SameIconPrefix(name, "windows security") ||
                    SameIconPrefix(name, "\u0623\u0645\u0646 windows"))) return 880;
                return 0;
            }
            static int PngField(byte[] bytes, int i)
            {
                return (bytes[i] << 24) | (bytes[i+1] << 16) | (bytes[i+2] << 8) | bytes[i+3];
            }
            static int SnapshotQuality(byte[] png)
            {
                if (png == null || png.Length < 33 || png.Length > 256 * 1024 ||
                    PngField(png,0) != unchecked((int)0x89504E47) || PngField(png,4) != 0x0D0A1A0A ||
                    PngField(png,8) != 13 || PngField(png,12) != 0x49484452) return 0;
                int w = PngField(png,16), h = PngField(png,20);
                return w > 3 && w <= 256 && h > 3 && h <= 256 ? Math.Min(w,h) : 0;
            }
            internal static Bitmap DecodeTraySnapshot(byte[] png)
            {
                if (SnapshotQuality(png) == 0) return null;
                try { using (var data = new MemoryStream(png, false))
                      using (var image = Image.FromStream(data, false, true)) return new Bitmap(image); }
                catch (Exception) { return null; }
            }
            static void PopulateTrayIcons(List<TrayEntry> entries)
            {
                if (entries.Count == 0) return;
                var scores = new int[entries.Count];
                var best = new byte[entries.Count][];
                // Explorer stores the actual notification graphics here (per app and often per status).
                // Read only matching bounded PNGs; never execute or open a path from the registry.
                try
                {
                    using (RegistryKey root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", false))
                    {
                        if (root != null)
                        foreach (string id in root.GetSubKeyNames())
                        {
                            using (RegistryKey row = root.OpenSubKey(id, false))
                            {
                                if (row == null) continue;
                                string tip = row.GetValue("InitialTooltip", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                                string exe = row.GetValue("ExecutablePath", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                                byte[] png = null;
                                int quality = -1;
                                for (int i = 0; i < entries.Count; i++)
                                {
                                    int score = CachedTrayIconScore(entries[i].Name, tip, exe);
                                    if (score == 0 || score < scores[i]) continue;
                                    if (quality < 0)
                                    {
                                        png = row.GetValue("IconSnapshot", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as byte[];
                                        quality = SnapshotQuality(png);
                                    }
                                    if (quality == 0 || (score == scores[i] && quality <= SnapshotQuality(best[i]))) continue;
                                    scores[i] = score;
                                    best[i] = png;
                                }
                            }
                        }
                    }
                }
                catch (Exception) { }
                for (int i = 0; i < entries.Count; i++)
                {
                    entries[i].Icon = DecodeTraySnapshot(best[i]);
                    entries[i].FromTrayCache = entries[i].Icon != null;
                    if (entries[i].Icon == null) entries[i].Icon = TrayApplicationIcon(entries[i].Name);
                }
            }
            static Bitmap TrayApplicationIcon(string name)
            {
                string title = TrayEntry.ShortName(name);
                if (title.StartsWith("BatteryDock", StringComparison.OrdinalIgnoreCase))
                    try { using (Icon ico = Icon.ExtractAssociatedIcon(Application.ExecutablePath)) return ico == null ? null : ico.ToBitmap(); }
                    catch (Exception) { return null; }
                foreach (Process process in Process.GetProcesses())
                {
                    using (process)
                    {
                        try
                        {
                            string candidate = process.ProcessName;
                            if (candidate.Length < 4 || (!title.Equals(candidate, StringComparison.OrdinalIgnoreCase) &&
                                !title.StartsWith(candidate + " ", StringComparison.OrdinalIgnoreCase))) continue;
                            using (Icon ico = Icon.ExtractAssociatedIcon(process.MainModule.FileName))
                                if (ico != null) return ico.ToBitmap();
                        }
                        catch (Exception) { }
                    }
                }
                return null;
            }
            sealed class TrayEntry
            {
                internal string Name;
                internal Bitmap Icon;
                internal bool FromTrayCache;
                internal static string ShortName(string value)
                {
                    if (string.IsNullOrWhiteSpace(value)) return "";
                    int next = value.IndexOfAny(new char[] { '\r', '\n' });
                    return (next < 0 ? value : value.Substring(0, next)).Trim();
                }
            }
            sealed class TrayGlassPopup : Form
            {
                readonly float scale;
                readonly bool dark;
                readonly Action<TrayEntry> activate;
                readonly Action nativeOptions;
                readonly Font heading, caption;
                readonly Bitmap noAppIcon = SystemIcons.Application.ToBitmap();
                readonly ToolTip tip = new ToolTip();
                readonly WinTimer motion = new WinTimer { Interval = 15 };
                readonly WinTimer leave = new WinTimer { Interval = 40 };
                readonly ContextMenuStrip menu = new ContextMenuStrip();
                readonly Stopwatch stopwatch = new Stopwatch();
                List<TrayEntry> entries = new List<TrayEntry>();
                Rectangle anchor;
                Point resting;
                Bitmap backdrop;
                bool loaded, available, showing;
                int active = -1;
                int D(int x) { return (int)Math.Round(x * scale); }
                internal TrayGlassPopup(float sc, bool isDark, Action<TrayEntry> click, Action options)
                {
                    scale = sc; dark = isDark; activate = click; nativeOptions = options;
                    Text = "BatteryDock Glass Tray"; AccessibleName = Text;
                    FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual;
                    ShowInTaskbar = false; TopMost = true; KeyPreview = true; AutoScaleMode = AutoScaleMode.None;
                    SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
                    Color fg = dark ? Color.WhiteSmoke : Color.FromArgb(23, 36, 55);
                    ForeColor = fg; BackColor = dark ? Color.FromArgb(24, 31, 46) : Color.FromArgb(229, 239, 253);
                    heading = new Font("Segoe UI Semibold", 15 * scale, GraphicsUnit.Pixel);
                    caption = new Font("Segoe UI", 11 * scale, GraphicsUnit.Pixel);

                    motion.Tick += delegate { AnimateFrame(); };
                    leave.Tick += delegate {
                        if (!Visible || menu.Visible) return;
                        short b = ReadMouseButton(1);
                        if ((b & 0x8000) != 0 && !Bounds.Contains(Cursor.Position) && !anchor.Contains(Cursor.Position)) Hide();
                    };
                    menu.RightToLeft = Lang.Rtl ? RightToLeft.Yes : RightToLeft.No;
                    menu.Items.Add(T("Windows tray options", "\u062e\u064a\u0627\u0631\u0627\u062a \u0623\u064a\u0642\u0648\u0646\u0627\u062a \u0648\u064a\u0646\u062f\u0648\u0632"), null, delegate { nativeOptions(); });
                }
                [DllImport("user32.dll", EntryPoint="GetAsyncKeyState")] static extern short ReadMouseButton(int key);
                internal void ShowAbove(Rectangle target)
                {
                    anchor = target; active = -1;
                    showing = true; LayoutPanel(true);
                    Opacity = SystemInformation.IsMenuAnimationEnabled ? .12 : 1;
                    Show();
                    Activate();
                    showing = false;
                    stopwatch.Restart();
                    if (SystemInformation.IsMenuAnimationEnabled) motion.Start();
                    leave.Start();
                }
                internal void SetEntries(List<TrayEntry> replacement, bool ok)
                {
                    List<TrayEntry> old = entries;
                    if (ok || entries.Count == 0) entries = replacement;
                    else DisposeTrayEntries(replacement);
                    if (old != entries) DisposeTrayEntries(old);
                    loaded = true; available = ok;
                    AccessibleDescription = entries.Count.ToString(CultureInfo.InvariantCulture) + " tray icons";
                    AccessibleName = T("Background apps", "\u062a\u0637\u0628\u064a\u0642\u0627\u062a \u0627\u0644\u062e\u0644\u0641\u064a\u0629");
                    int genuine = entries.FindAll(delegate(TrayEntry row) { return row.FromTrayCache; }).Count;
                    int graphical = entries.FindAll(delegate(TrayEntry row) { return row.Icon != null; }).Count;
                    Text = "BatteryDock Glass Tray [" + entries.Count.ToString(CultureInfo.InvariantCulture) + "/" +
                        genuine.ToString(CultureInfo.InvariantCulture) + "/" + graphical.ToString(CultureInfo.InvariantCulture) + "]";
                    if (Visible) LayoutPanel(false);
                    Invalidate();
                }
                void LayoutPanel(bool start)
                {
                    int rows = Math.Max(1, (Math.Min(entries.Count,24) + 5) / 6);
                    Size wanted = new Size(D(316), D(91 + rows * 46));
                    bool resize = ClientSize != wanted;
                    var b = Screen.FromRectangle(anchor).WorkingArea;
                    resting = TrayPopupPosition(anchor, wanted, b, D(7));
                    if (start || resize)
                    {
                        ClientSize = wanted;
                        using (GraphicsPath clip = Art.Round(ClientRectangle, D(20)))
                        {
                            Region old = Region;
                            Region = new Region(clip);
                            if (old != null) old.Dispose();
                        }
                        if (backdrop != null) backdrop.Dispose();
                        // Capture only before we are visible, so a resize never captures itself.
                        backdrop = start ? Glass.CaptureBackdrop(new Rectangle(resting, Size), scale, 13, dark, IntPtr.Zero) : null;
                    }
                    if (start && SystemInformation.IsMenuAnimationEnabled) Location = new Point(resting.X, resting.Y + D(10));
                    else if (!motion.Enabled) Location = resting;
                }
                void AnimateFrame()
                {
                    double t = Math.Min(1, stopwatch.ElapsedMilliseconds / 185.0);
                    double k = 1 - Math.Pow(1 - t, 3);
                    Location = new Point(resting.X, resting.Y + (int)Math.Round(D(10) * (1 - k)));
                    Opacity = .12 + .88 * k;
                    if (t >= 1) motion.Stop();
                }
                protected override void OnVisibleChanged(EventArgs e)
                {
                    base.OnVisibleChanged(e);
                    if (!Visible) { motion.Stop(); leave.Stop(); tip.Hide(this); }
                }
                protected override void OnDeactivate(EventArgs e)
                {
                    base.OnDeactivate(e);
                    if (!showing && Visible && !menu.Visible && !anchor.Contains(Cursor.Position)) Hide();
                }
                Rectangle Cell(int i)
                {
                    int col = i % 6;
                    if (Lang.Rtl) col = 5 - col;
                    return new Rectangle(D(17 + col * 47), D(47 + i / 6 * 46), D(43), D(40));
                }
                int HitCell(Point pt)
                {
                    for (int i = 0; i < entries.Count && i < 24; i++) if (Cell(i).Contains(pt)) return i;
                    return -1;
                }
                protected override void OnMouseMove(MouseEventArgs e)
                {
                    base.OnMouseMove(e);
                    int next = HitCell(e.Location);
                    if (active == next) return;
                    active = next;
                    Cursor = active < 0 ? Cursors.Default : Cursors.Hand;
                    tip.SetToolTip(this, active < 0 ? "" : TrayEntry.ShortName(entries[active].Name));
                    Invalidate();
                }
                protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); active = -1; Invalidate(); }
                protected override void OnMouseUp(MouseEventArgs e)
                {
                    base.OnMouseUp(e);
                    int hit = HitCell(e.Location);
                    if (e.Button == MouseButtons.Right) { menu.Show(this, e.Location); return; }
                    if (e.Button != MouseButtons.Left) return;
                    if (hit >= 0) activate(entries[hit]);
                    else if (e.Y >= Height - D(30)) nativeOptions();
                }
                protected override bool ProcessCmdKey(ref Message msg, Keys data)
                {
                    if (data == Keys.Escape) { Hide(); return true; }
                    int n = Math.Min(24, entries.Count);
                    if (n > 0)
                    {
                        if (data == Keys.Enter && active >= 0 && active < n) { activate(entries[active]); return true; }
                        int dir = data == Keys.Right ? 1 : data == Keys.Left ? -1 : data == Keys.Down ? 6 : data == Keys.Up ? -6 : 0;
                        if (dir != 0) { active = active < 0 ? 0 : (active + n + dir % n) % n; Invalidate(); return true; }
                    }
                    return base.ProcessCmdKey(ref msg, data);
                }
                protected override void OnPaint(PaintEventArgs e)
                {
                    Graphics g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    Rectangle inset = Rectangle.Inflate(ClientRectangle, -1, -1);
                    if (backdrop != null) g.DrawImage(backdrop, ClientRectangle);
                    using (GraphicsPath edge = Art.Round(inset, D(19)))
                    using (var fill = new LinearGradientBrush(inset, dark ? Color.FromArgb(backdrop==null?220:128, 33, 43, 62) : Color.FromArgb(backdrop==null?215:124, 248, 252, 255),
                        dark ? Color.FromArgb(backdrop==null?237:174, 11, 17, 29) : Color.FromArgb(backdrop==null?230:154, 193, 214, 238), LinearGradientMode.Vertical))
                    using (var rim = new Pen(Color.FromArgb(dark ? 105 : 190, 236, 248, 255), 1))
                    { g.FillPath(fill, edge); g.DrawPath(rim, edge); }
                    Color faded = dark ? Color.FromArgb(179, 201, 223) : Color.FromArgb(62, 88, 113);
                    TextFormatFlags lift = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
                    TextFormatFlags align = Lang.Rtl ? TextFormatFlags.Right | TextFormatFlags.RightToLeft : TextFormatFlags.Left;
                    TextRenderer.DrawText(g, T("Background apps", "\u062a\u0637\u0628\u064a\u0642\u0627\u062a \u0627\u0644\u062e\u0644\u0641\u064a\u0629"), heading,
                        new Rectangle(D(17),D(12),Width-D(34),D(26)), ForeColor, lift | align);
                    using (var p = new Pen(Color.FromArgb(58,236,249,255))) g.DrawLine(p,D(17),D(41),Width-D(17),D(41));
                    int badgeX = Lang.Rtl ? D(17) : Width-D(52);
                    var badge = new Rectangle(badgeX,D(15),D(34),D(20));
                    using (GraphicsPath outline = Art.Round(badge,D(10)))
                    using (var badgeTint = new SolidBrush(Color.FromArgb(dark ? 56 : 98,113,177,255)))
                    using (var badgeRim = new Pen(Color.FromArgb(78,190,225,255),1))
                    { g.FillPath(badgeTint,outline); g.DrawPath(badgeRim,outline); }
                    if (loaded) TextRenderer.DrawText(g,entries.Count.ToString(CultureInfo.InvariantCulture),caption,badge,ForeColor,
                        TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPadding);
                    using (GraphicsPath glassArc = new GraphicsPath())
                    using (var gleam = new Pen(Color.FromArgb(dark ? 87 : 142, 234, 249, 255),1))
                    {
                        glassArc.AddBezier(new Point(D(7),D(16)),new Point(D(10),D(3)),new Point(D(21),D(2)),new Point(Width-D(24),D(2)));
                        g.DrawPath(gleam,glassArc);
                    }
                    if (entries.Count == 0)
                        TextRenderer.DrawText(g, !loaded ? T("Loading icons...", "\u062c\u0627\u0631\u064d \u062a\u062d\u0645\u064a\u0644 \u0627\u0644\u0623\u064a\u0642\u0648\u0646\u0627\u062a")
                            : available ? T("No hidden icons", "\u0644\u0627 \u062a\u0648\u062c\u062f \u0623\u064a\u0642\u0648\u0646\u0627\u062a \u0645\u062e\u0641\u064a\u0629")
                            : T("Icons unavailable; reopen to retry", "\u062a\u0639\u0630\u0651\u0631 \u062c\u0644\u0628 \u0627\u0644\u0623\u064a\u0642\u0648\u0646\u0627\u062a"),
                            caption,new Rectangle(D(17),D(48),Width-D(34),D(35)),faded,lift | align);
                    for (int i = 0; i < entries.Count && i < 24; i++)
                    {
                        Rectangle cell = Cell(i);
                        using (GraphicsPath pix = Art.Round(cell, D(12)))
                        using (var tint = new SolidBrush(Color.FromArgb(active == i ? 82 : 24, 161, 209, 249)))
                            g.FillPath(tint, pix);
                        Rectangle mark = new Rectangle(cell.Left+(cell.Width-D(22))/2,cell.Top+(cell.Height-D(22))/2,D(22),D(22));
                        g.DrawImage(entries[i].Icon ?? noAppIcon, mark);
                    }
                    string footer = active >= 0 && active < entries.Count ? TrayEntry.ShortName(entries[active].Name)
                        : T("Windows tray options  \u203a", "\u062e\u064a\u0627\u0631\u0627\u062a \u0623\u064a\u0642\u0648\u0646\u0627\u062a \u0648\u064a\u0646\u062f\u0648\u0632");
                    TextRenderer.DrawText(g,footer,caption,new Rectangle(D(17),Height-D(33),Width-D(34),D(23)),faded,lift | align);
                }
                protected override void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        motion.Dispose(); leave.Dispose(); tip.Dispose(); menu.Dispose();
                        heading.Dispose(); caption.Dispose(); noAppIcon.Dispose();
                        if (backdrop != null) backdrop.Dispose();
                        DisposeTrayEntries(entries);
                    }
                    base.Dispose(disposing);
                }
            }
            StartLauncher startLauncher;
            void ShowStartLauncher()
            {
                if (startLauncher != null && startLauncher.Visible) { startLauncher.Hide(); return; }
                if (quickSettings != null && !quickSettings.IsDisposed) quickSettings.Close();
                if (volumePopup != null && !volumePopup.IsDisposed) volumePopup.Close();
                if (micPopup != null && !micPopup.IsDisposed) micPopup.Close();
                if (glassTray != null && glassTray.Visible) glassTray.Hide();
                if (startLauncher == null || startLauncher.IsDisposed)
                    startLauncher = new StartLauncher(scale, owner == null || UiTheme.BarDark(owner.host.Cfg));
                var preferred = new List<string>();
                foreach (AppItem app in apps)
                    if (app.Pinned) { if (!string.IsNullOrEmpty(app.AppId)) preferred.Add(app.AppId); if(!string.IsNullOrEmpty(app.Title)) preferred.Add(app.Title); }
                var open = new List<StartLauncher.Entry>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (AppItem app in running)
                {
                    if (open.Count >= 8) break;
                    if (!Current(app) || !seen.Add(app.Key)) continue;
                    string label = string.IsNullOrWhiteSpace(app.Name) ? app.Title : app.Name;
                    if (string.IsNullOrWhiteSpace(label)) continue;
                    open.Add(new StartLauncher.Entry("open:"+app.Key,label){Window=app.Window,Pid=app.Pid,Preview=app.Icon==null?null:new Bitmap(app.Icon)});
                }
                startLauncher.ShowAbove(RailBounds,new Rectangle(Left+startRect.Left,RailBounds.Top,startRect.Width,RailBounds.Height),preferred,open);
            }
            QuickSettingsPopup quickSettings;
            void ShowQuickSettings()
            {
                if (startLauncher != null && startLauncher.Visible) startLauncher.Hide();
                if (quickSettings != null && !quickSettings.IsDisposed) { quickSettings.Close(); return; }
                if (volumePopup != null && !volumePopup.IsDisposed) volumePopup.Close();
                if (micPopup != null && !micPopup.IsDisposed) micPopup.Close();
                if (glassTray != null && glassTray.Visible) glassTray.Hide();
                ReadNetworkState();
                quickSettings = new QuickSettingsPopup(scale, owner == null || UiTheme.BarDark(owner.host.Cfg),netOnline);
                quickSettings.ShowAbove(new Rectangle(Left + netRect.Left,RailBounds.Top,netRect.Width,RailBounds.Height));
            }
            VolumePopup volumePopup;
            void ShowVolumePopup()
            {
                if (startLauncher != null && startLauncher.Visible) startLauncher.Hide();
                if (quickSettings != null && !quickSettings.IsDisposed) quickSettings.Close();
                if (volumePopup != null && !volumePopup.IsDisposed)
                {
                    volumePopup.Close();
                    return;
                }
                if (glassTray != null && glassTray.Visible) glassTray.Hide();
                if (micPopup != null && !micPopup.IsDisposed) micPopup.Close();
                volumePopup = new VolumePopup(scale, owner == null || UiTheme.BarDark(owner.host.Cfg));
                volumePopup.ShowAbove(new Rectangle(Left + soundRect.Left, RailBounds.Top, soundRect.Width, RailBounds.Height));
            }
            MicAppsPopup micPopup;
            void ShowMicAppsPopup()
            {
                if (startLauncher != null && startLauncher.Visible) startLauncher.Hide();
                if (quickSettings != null && !quickSettings.IsDisposed) quickSettings.Close();
                if (volumePopup != null && !volumePopup.IsDisposed) volumePopup.Close();
                if (micPopup != null && !micPopup.IsDisposed)
                {
                    if (micPopup.Visible) { micPopup.Close(); return; }
                    micPopup.Dispose();
                }
                Rectangle anchor = new Rectangle(Left + micRect.Left, Top + micRect.Top, micRect.Width, micRect.Height);
                micPopup = new MicAppsPopup(scale, owner == null || UiTheme.BarDark(owner.host.Cfg), delegate
                {
                    micMuted = BDSound.SoundModule.IsSystemMicMuted();
                    tip.SetToolTip(this, micMuted ? T("Unmute microphone", "إلغاء كتم الميكروفون") : T("Mute microphone", "كتم الميكروفون"));
                    Invalidate();
                });
                micPopup.ShowAbove(anchor);
            }
            void CycleInputLanguage()
            {
                Api.keybd_event(0x5B, 0, 0, UIntPtr.Zero);
                Api.keybd_event(0x20, 0, 0, UIntPtr.Zero);
                Api.keybd_event(0x20, 0, 2, UIntPtr.Zero);
                Api.keybd_event(0x5B, 0, 2, UIntPtr.Zero);
                var refresh = new WinTimer();
                refresh.Interval = 160;
                refresh.Tick += delegate
                {
                    refresh.Stop();
                    refresh.Dispose();
                    if (!IsDisposed) { inputLang = ReadInputLang(); Invalidate(); }
                };
                refresh.Start();
            }
            sealed class AppRenderer : ToolStripProfessionalRenderer
            {
                readonly bool dark;
                internal AppRenderer(bool dark) { this.dark = dark; RoundedEdges = false; }
                protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) { e.Graphics.Clear(e.ToolStrip.BackColor); }
                protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
                protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }
                protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
                {
                    using (var p = new Pen(Color.FromArgb(42, dark ? Color.White : Color.Black)))
                        e.Graphics.DrawLine(p, 9, 3, e.Item.Width - 9, 3);
                }
                protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
                {
                    if (!e.Item.Selected) return;
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var p = Art.Round(new Rectangle(4, 1, e.Item.Width-8, e.Item.Height-2), 6))
                    using (var b = new SolidBrush(Color.FromArgb(28, dark ? Color.White : Color.Black))) e.Graphics.FillPath(b, p);
                }
            }
            [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
            static extern bool SHObjectProperties(IntPtr parent, uint type, string path, string page);
            [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hwnd);
            static bool Current(AppItem app)
            {
                uint pid;
                return Api.IsWindow(app.Window) && Native.GetWindowThreadProcessId(app.Window, out pid) != 0 && pid == app.Pid;
            }
            void ShowApplicationMenu(AppItem app, Rectangle anchor)
            {
                bool open = Current(app);
                if (!open && !app.Pinned) { QueueRefresh(); return; }
                tip.Hide(this);
                bool dark = owner == null || UiTheme.BarDark(owner.host.Cfg);
                var popup = new ContextMenuStrip();
                popup.RightToLeft = Lang.Rtl ? RightToLeft.Yes : RightToLeft.No;
                popup.Renderer = new AppRenderer(dark);
                popup.BackColor = dark ? Color.FromArgb(31, 35, 45) : Color.FromArgb(248, 250, 255);
                popup.ForeColor = dark ? Color.WhiteSmoke : Color.FromArgb(26,32,42);
                popup.Padding = new Padding(3, 5, 3, 5);
                popup.ImageScalingSize = new Size(Unit(20), Unit(20));
                Action<string, Action> add = delegate(string text, Action action)
                {
                    ToolStripItem option = popup.Items.Add(text, null, delegate { if (apps.Contains(app) && (app.Pinned || Current(app))) action(); });
                    option.Padding = new Padding(Unit(12), Unit(6), Unit(12), Unit(6));
                };
                string label = string.IsNullOrWhiteSpace(app.Name) ? app.Title : app.Name;
                if (label.Length > 34) label = label.Substring(0, 33) + "…";
                add(label.Replace("&","&&"), delegate {
                    if (!Current(app)) { Launch(app); return; }
                    if (Api.IsIconic(app.Window)) Api.ShowWindow(app.Window, 9);
                    Api.SetForegroundWindow(app.Window);
                });
                Bitmap icon = app.Icon == null ? null : new Bitmap(app.Icon);
                popup.Items[0].Image = icon;
                popup.Items.Add(new ToolStripSeparator());
                if (apps.IndexOf(app) > 0)
                    add(T("Move to first position", "نقل إلى البداية"), delegate { MoveItem(apps.IndexOf(app),0); SaveOrder(); });
                if (app.Pinned || (!string.IsNullOrEmpty(app.FilePath) && app.FilePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                    add(app.Pinned ? T("Unpin from dock", "إلغاء التثبيت من الشريط") : T("Pin to dock", "تثبيت على الشريط"), delegate { TogglePin(app); });
                if (app.Windows.Count > 1)
                {
                    foreach (IntPtr window in app.Windows)
                    {
                        IntPtr target = window;
                        var title = new StringBuilder(96); Api.GetWindowText(target,title,title.Capacity);
                        string caption = title.ToString().Replace("&","&&");
                        if (caption.Length > 36) caption=caption.Substring(0,35)+"…";
                        add(caption,delegate {
                            if (!app.Windows.Contains(target) || !Api.IsWindow(target)) return;
                            if (Api.IsIconic(target)) Api.ShowWindow(target,9);
                            Api.SetForegroundWindow(target);
                        });
                    }
                }
                Action<int> command = delegate(int value) { if (Current(app)) Native.PostMessage(app.Window, 0x0112, new IntPtr(value), IntPtr.Zero); };
                if (open)
                {
                if (Api.IsIconic(app.Window) || IsZoomed(app.Window))
                    add(T("Restore", "استعادة النافذة"), delegate { command(0xF120); });
                if (!Api.IsIconic(app.Window)) add(T("Minimize", "تصغير"), delegate { command(0xF020); });
                if (!IsZoomed(app.Window)) add(T("Maximize", "تكبير"), delegate { command(0xF030); });
                add(T("Window menu", "قائمة النافذة"), delegate {
                    if (Api.IsIconic(app.Window)) Api.ShowWindow(app.Window, 9);
                    Api.SetForegroundWindow(app.Window);
                    Native.PostMessage(app.Window, 0x0112, new IntPtr(0xF100), new IntPtr(32));
                });
                }
                if (System.IO.File.Exists(app.FilePath))
                {
                    popup.Items.Add(new ToolStripSeparator());
                    add(T("Open file location", "فتح موقع الملف"), delegate {
                        try { Process.Start(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                            "/select," + (char)34 + app.FilePath + (char)34); } catch (Exception) { }
                    });
                    add(T("App properties", "خصائص التطبيق"), delegate { SHObjectProperties(IntPtr.Zero, 2, app.FilePath, null); });
                }
                if (open)
                {
                popup.Items.Add(new ToolStripSeparator());
                add(T("Close window", "إغلاق النافذة"), delegate { command(0xF060); });
                popup.Items[popup.Items.Count-1].ForeColor = dark ? Color.FromArgb(255, 159, 156) : Color.Firebrick;
                }
                popup.Opened += delegate { Native.RoundCorners(popup.Handle); };
                popup.Closed += delegate {
                    Action cleanup = delegate { popup.Dispose(); if (icon != null) icon.Dispose(); };
                    if (IsHandleCreated && !IsDisposed) BeginInvoke(cleanup); else cleanup();
                };
                Size wanted = popup.GetPreferredSize(Size.Empty);
                int x = Left + anchor.Left + anchor.Width/2 - wanted.Width/2;
                int y = RailBounds.Top - wanted.Height - Unit(7);
                popup.Show(new Point(x,y));
            }
            void Launch(AppItem item)
            {
                if (!item.Pinned) return;
                try
                {
                    string file = item.ShortcutPath;
                    if (file.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(item.AppId) && item.AppId.Contains("!"))
                    {
                        Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"),
                            "shell:AppsFolder" + (char)92 + item.AppId);
                    }
                    else Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                }
                catch (Exception ex) { MessageBox.Show(ex.Message,"BatteryDock"); ReloadPins(); }
            }
            void ActivateApp(AppItem item)
            {
                if (!Current(item) && item.Pinned) { Launch(item); return; }
                if (!Current(item)) { RefreshApps(); return; }
                if (Native.GetForegroundWindow() == item.Window) Api.ShowWindow(item.Window, 6);
                else { if (Api.IsIconic(item.Window)) Api.ShowWindow(item.Window, 9); Api.SetForegroundWindow(item.Window); }
            }
            void BuildMenu()
            {
                while (menu.Items.Count > 0) { ToolStripItem old = menu.Items[0]; menu.Items.RemoveAt(0); old.Dispose(); }
                menu.RightToLeft = Lang.Rtl ? RightToLeft.Yes : RightToLeft.No;
                if (owner == null) return;
                menu.Items.Add(T("BatteryDock settings", "إعدادات BatteryDock"), null, delegate { owner.host.ShowPanel(); });
                menu.Items.Add(T("Restore Windows taskbar", "رجّع شريط ويندوز"), null, delegate { BeginInvoke((Action)owner.RestoreNative); });
                menu.Items.Add(T("Exit BatteryDock", "اقفل BatteryDock"), null, delegate { owner.host.BeginInvoke((Action)owner.host.Close); });
            }
            protected override void Dispose(bool disposing)
            {
                if (showHook != IntPtr.Zero) { Native.UnhookWinEvent(showHook); showHook = IntPtr.Zero; }
                if (fgHook != IntPtr.Zero) { Native.UnhookWinEvent(fgHook); fgHook = IntPtr.Zero; } if (focusHook != IntPtr.Zero) { Native.UnhookWinEvent(focusHook); focusHook = IntPtr.Zero; }
                if (IsHandleCreated) Native.DeregisterShellHookWindow(Handle);
                if (disposing) { if (startKey != null) { startKey.Dispose(); startKey = null; } if (railOptics != null) railOptics.Dispose(); if (startLauncher != null) startLauncher.Dispose(); if (quickSettings != null) quickSettings.Dispose(); if (volumePopup != null) volumePopup.Dispose(); if (glassTray != null) glassTray.Dispose(); animTimer.Stop(); animTimer.Dispose(); trayTimer.Stop(); trayTimer.Dispose(); if (pinWatcher != null) pinWatcher.Dispose(); foreach (AppItem a in running) a.Dispose(); foreach (AppItem a in pins) a.Dispose(); if (Sample) foreach (AppItem a in apps) a.Dispose(); apps.Clear(); if (micPopup != null && !micPopup.IsDisposed) micPopup.Dispose(); menu.Dispose(); tip.Dispose(); surface.Dispose(); clockFont.Dispose(); dateFont.Dispose(); langFont.Dispose(); }
                base.Dispose(disposing);
            }
            internal void AddSample(string title, Bitmap icon) { apps.Add(new AppItem { Title = title, Icon = icon }); }
        }
        // Tracks only the two logo keys and whether another key participated. Never
        // stores other keys or typed data, and never consumes a shortcut chord.
        internal sealed class WinTapGesture
        {
            int held;
            bool chord;
            internal static bool IsLogo(int vk) { return vk==0x5B||vk==0x5C; }
            internal bool Feed(int vk,bool up,bool modifierAlreadyHeld)
            {
                int bit=vk==0x5B?1:vk==0x5C?2:0;
                if(bit==0){if(held!=0)chord=true;return false;}
                if(!up)
                {
                    if((held&bit)!=0)return false;
                    chord=held!=0||modifierAlreadyHeld;
                    held|=bit;
                    return false;
                }
                if((held&bit)==0)return false;
                bool bare=held==bit&&!chord;
                held&=~bit;
                if(held==0)chord=false;
                return bare;
            }
        }
        sealed class WinTapHook : IDisposable
        {
            delegate IntPtr Hook(int code,IntPtr message,IntPtr data);
            [StructLayout(LayoutKind.Sequential)]struct Event
            {
                public uint Key,Scan,Flags,Time;
                public UIntPtr Mark;
            }
            [StructLayout(LayoutKind.Sequential)]struct KeyInput
            {
                public ushort Key,Scan;
                public uint Flags,Time;
                public UIntPtr Mark;
            }
            [StructLayout(LayoutKind.Sequential)]struct MouseSize
            {
                public int X,Y;
                public uint Data,Flags,Time;
                public UIntPtr Mark;
            }
            [StructLayout(LayoutKind.Explicit)]struct InputUnion
            {
                [FieldOffset(0)]public KeyInput Keyboard;
                [FieldOffset(0)]public MouseSize Alignment;
            }
            [StructLayout(LayoutKind.Sequential)]struct Input
            {
                public uint Type;
                public InputUnion Data;
            }
            [DllImport("user32.dll",EntryPoint="SetWindowsHookExW",SetLastError=true)]static extern IntPtr Install(int id,Hook callback,IntPtr module,uint thread);
            [DllImport("user32.dll",EntryPoint="CallNextHookEx")]static extern IntPtr Next(IntPtr hook,int code,IntPtr w,IntPtr l);
            [DllImport("user32.dll",EntryPoint="UnhookWindowsHookEx")]static extern bool Uninstall(IntPtr hook);
            [DllImport("kernel32.dll",EntryPoint="GetModuleHandleW",CharSet=CharSet.Unicode)]static extern IntPtr Module(string name);
            [DllImport("user32.dll",EntryPoint="GetAsyncKeyState")]static extern short State(int key);
            [DllImport("user32.dll",EntryPoint="SendInput",SetLastError=true)]static extern uint InputKeys(uint count,Input[] values,int size);

            static readonly UIntPtr OwnMarker=new UIntPtr(0x42444B31u);
            readonly WinTapGesture gesture=new WinTapGesture();
            readonly Func<bool> canRoute;
            readonly Action post;
            readonly Hook callback;
            IntPtr hook;
            internal WinTapHook(Func<bool> available,Action show)
            {
                canRoute=available;post=show;callback=OnInput;
                try{hook=Install(13,callback,Module(null),0);}catch(Exception){}
            }
            static bool Pressed(int k){return (State(k)&0x8000)!=0;}
            static Input Make(ushort key,uint flags)
            {
                return new Input{Type=1,Data=new InputUnion{Keyboard=new KeyInput{Key=key,Flags=flags,Mark=OwnMarker}}};
            }
            static bool ReleaseWithoutNativeStart(int key)
            {
                // Record a neutral chord for Explorer, then send the real logo-key release.
                // Other shortcuts have already gone through untouched; never leave Win down.
                var inputs=new[]{Make(0xE8,0),Make(0xE8,2),Make((ushort)key,3)};
                uint count=InputKeys((uint)inputs.Length,inputs,Marshal.SizeOf(typeof(Input)));
                if(count==inputs.Length)return true;
                if(count==1)InputKeys(1,new[]{Make(0xE8,2)},Marshal.SizeOf(typeof(Input)));
                // If Windows rejected injection, pass the original release normally.
                return false;
            }
            IntPtr OnInput(int code,IntPtr w,IntPtr l)
            {
                if(code!=0||l==IntPtr.Zero)return Next(hook,code,w,l);
                try
                {
                    int kind=w.ToInt32();
                    if(kind!=0x100&&kind!=0x101&&kind!=0x104&&kind!=0x105)return Next(hook,code,w,l);
                    var k=(Event)Marshal.PtrToStructure(l,typeof(Event));
                    if((k.Flags&2)!=0||((k.Flags&16)!=0&&k.Mark==OwnMarker))return Next(hook,code,w,l);
                    int vk=(int)k.Key;
                    bool up=kind==0x101||kind==0x105;
                    bool modifiers=!up&&WinTapGesture.IsLogo(vk)&&(Pressed(0x10)||Pressed(0x11)||Pressed(0x12));
                    if(gesture.Feed(vk,up,modifiers)&&!Pressed(1)&&!Pressed(2)&&canRoute()&&ReleaseWithoutNativeStart(vk))
                    {
                        post();return new IntPtr(1);
                    }
                }
                catch(Exception){}
                return Next(hook,code,w,l);
            }
            public void Dispose()
            {
                if(hook!=IntPtr.Zero){Uninstall(hook);hook=IntPtr.Zero;}
                GC.KeepAlive(callback);
            }
        }
        internal sealed class StartLauncher : Form
        {
            internal sealed class Entry
            {
                internal string Id, Caption, File, Hint;
                internal IntPtr Window;
                internal uint Pid;
                internal Bitmap Preview;
                internal Entry(string id,string label){Id=id;Caption=label;}
            }
            sealed class Tile
            {
                internal Rectangle Bounds;
                internal Entry App;
                internal bool Rec;
                internal Tile(Rectangle r,Entry e,bool rec){Bounds=r;App=e;Rec=rec;}
            }
            sealed class Group
            {
                internal string Caption;
                internal List<Entry> Apps=new List<Entry>();
            }
            sealed class CategoryCard
            {
                internal int Index;
                internal Rectangle Bounds;
            }
            readonly float scale;
            readonly bool dark;
            readonly Color ink,sub,accent,box;
            readonly Font title,font,small,clockFont;
            readonly WinTimer glance = new WinTimer{Interval=15000};
            readonly List<Entry> openApps = new List<Entry>();
            readonly List<Entry> usedApps = new List<Entry>();
            readonly Dictionary<string,int> appUses = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
            readonly Rectangle[] quick = new Rectangle[4];
            Rectangle weatherCard, widgetCard, railCard, appsCard, appsDivider;
            bool weatherBusy;
            DateTime weatherTried, weatherUpdated;
            int weatherCode=-1, weatherDay;
            double temperature;
            const string WeatherHost="api.open-meteo.com";
            const string WeatherPath="/v1/forecast?latitude=33.3152&longitude=44.3661&current=temperature_2m,weather_code,is_day&forecast_days=1";
            readonly TextBox search=new TextBox();
            readonly ToolTip tip=new ToolTip();
            readonly WinTimer motion=new WinTimer{Interval=14}, outside=new WinTimer{Interval=35};
            readonly Stopwatch lift=new Stopwatch();
            readonly List<Entry> catalog=new List<Entry>(), shortcuts=new List<Entry>(), matched=new List<Entry>(), recent=new List<Entry>(), suggested=new List<Entry>();
            readonly List<Group> categories=new List<Group>();
            readonly List<CategoryCard> cards=new List<CategoryCard>();
            readonly ContextMenuStrip powerMenu=new ContextMenuStrip();
            readonly List<Tile> tiles=new List<Tile>();
            readonly List<string> dockPins=new List<string>();
            readonly Dictionary<string,Bitmap> icons=new Dictionary<string,Bitmap>(StringComparer.OrdinalIgnoreCase);
            readonly HashSet<string> attempted=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            readonly Bitmap appFallback=SystemIcons.Application.ToBitmap();
            Bitmap backdrop;
            Rectangle toggleHit, powerLink, accountLink, prev, next, displayLink, moreLink;
            Point rest;
            bool reading,loaded,iconBusy,disposed;
            int selected=-1,down=-1,page,cols=6,loadedAt,mode,scroll,maxScroll,groupIndex;
            string errorText="";
            int D(int i){return (int)Math.Round(i*scale);}
            internal StartLauncher(float s,bool night)
            {
                scale=s;dark=night;
                Text="BatteryDock Glass Start [0/0]";
                AccessibleName=T("Start menu","\u0642\u0627\u0626\u0645\u0629 \u0627\u0628\u062f\u0623");
                FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;TopMost=true;
                StartPosition=FormStartPosition.Manual;AutoScaleMode=AutoScaleMode.None;KeyPreview=true;
                SetStyle(ControlStyles.AllPaintingInWmPaint|ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer,true);
                ink=dark?Color.FromArgb(243,249,255):Color.FromArgb(19,35,57);
                sub=dark?Color.FromArgb(168,190,214):Color.FromArgb(63,85,113);
                accent=dark?Color.FromArgb(143,211,255):Color.FromArgb(39,107,196);
                box=dark?Color.FromArgb(30,45,64):Color.FromArgb(223,237,251);
                BackColor=dark?Color.FromArgb(15,25,42):Color.FromArgb(235,245,254);
                title=new Font("Segoe UI Semibold",D(21),GraphicsUnit.Pixel);
                font=new Font("Segoe UI Semibold",D(12),GraphicsUnit.Pixel);
                small=new Font("Segoe UI",D(11),GraphicsUnit.Pixel);
                clockFont=new Font("Segoe UI Light",D(53),GraphicsUnit.Pixel);
                glance.Tick+=delegate{if(Visible&&HomeView){FetchWeather();Invalidate(weatherCard);Invalidate(widgetCard);}};
                search.BorderStyle=BorderStyle.None;search.MaxLength=128;search.Name="GlassStartSearch";
                search.AccessibleName=T("Search apps, settings and recent documents","\u0627\u0628\u062d\u062b \u0639\u0646 \u0627\u0644\u062a\u0637\u0628\u064a\u0642\u0627\u062a \u0648\u0627\u0644\u0625\u0639\u062f\u0627\u062f\u0627\u062a \u0648\u0627\u0644\u0645\u0633\u062a\u0646\u062f\u0627\u062a");
                powerMenu.RightToLeft=Lang.Rtl?RightToLeft.Yes:RightToLeft.No;
                powerMenu.Items.Add(T("Power settings","\u0625\u0639\u062f\u0627\u062f\u0627\u062a \u0627\u0644\u0637\u0627\u0642\u0629"),null,delegate{OpenSetting("ms-settings:powersleep");});
                powerMenu.Items.Add(T("Windows Start","\u0642\u0627\u0626\u0645\u0629 \u0648\u064a\u0646\u062f\u0648\u0632"),null,delegate{Hide();OpenNativeStart(Native.FindWindow("Shell_TrayWnd",null));});
                search.Font=font;search.BackColor=box;search.ForeColor=ink;search.RightToLeft=Lang.Rtl?RightToLeft.Yes:RightToLeft.No;
                search.TextChanged+=delegate{page=0;scroll=0;selected=-1;errorText="";Filter();};
                search.HandleCreated+=delegate{Cue(search.Handle,0x1501,new IntPtr(1),search.AccessibleName);};
                Controls.Add(search);
                motion.Tick+=delegate
                {
                    double t=Math.Min(1,lift.ElapsedMilliseconds/215.0);
                    double k=1-Math.Pow(1-t,3);
                    Location=new Point(rest.X,rest.Y+(int)Math.Round(D(14)*(1-k)));
                    Opacity=.16+.84*k;
                    if(t>=1)motion.Stop();
                };
                outside.Tick+=delegate
                {
                    if(!Visible||powerMenu.Visible)return;
                    short pressed=(short)(MouseState(1)|MouseState(2));
                    Point cursor=Cursor.Position;
                    if((pressed&0x8000)!=0&&!Bounds.Contains(cursor)&&!toggleHit.Contains(cursor))Hide();
                };
            }
            [DllImport("user32.dll",EntryPoint="SendMessageW",CharSet=CharSet.Unicode)] static extern IntPtr Cue(IntPtr h,uint m,IntPtr w,string s);
            [DllImport("user32.dll",EntryPoint="GetAsyncKeyState")] static extern short MouseState(int k);
            [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
            struct ShellFileInfo
            {
                internal IntPtr Icon; internal int IconIndex; internal uint Attributes;
                [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)]internal string Display;
                [MarshalAs(UnmanagedType.ByValTStr,SizeConst=80)]internal string Type;
            }
            [DllImport("shell32.dll",CharSet=CharSet.Unicode)] static extern int SHParseDisplayName(string path,IntPtr context,out IntPtr pidl,uint mask,out uint attrs);
            [DllImport("shell32.dll",EntryPoint="SHGetFileInfoW",CharSet=CharSet.Unicode)]
            static extern IntPtr SHGetFileInfo(IntPtr pidl,uint attributes,out ShellFileInfo info,uint size,uint flags);
            [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
            static string Fold(string value)
            {
                if(string.IsNullOrWhiteSpace(value))return "";
                return value.Trim().Replace("\u200f","").Replace("\u200e","").Replace("\u0640","").Normalize(NormalizationForm.FormKC);
            }
            internal static bool MatchesApp(Entry e,string filter)
            {
                string q=Fold(filter);
                if(q.Length==0)return true;
                foreach(string part in q.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries))
                    if(Fold(e.Caption).IndexOf(part,StringComparison.CurrentCultureIgnoreCase)<0 &&
                       Fold(e.Id).IndexOf(part,StringComparison.OrdinalIgnoreCase)<0)return false;
                return true;
            }
            static object Method(object com,string name,params object[] args)
            {return com.GetType().InvokeMember(name,BindingFlags.InvokeMethod,null,com,args,CultureInfo.InvariantCulture);}
            static object Property(object com,string name)
            {return com.GetType().InvokeMember(name,BindingFlags.GetProperty,null,com,null,CultureInfo.InvariantCulture);}
            static void Release(object com){if(com!=null&&Marshal.IsComObject(com))Marshal.ReleaseComObject(com);}
            static bool IsId(string id)
            {
                if(string.IsNullOrWhiteSpace(id)||id.Length>512)return false;
                foreach(char x in id)if(char.IsControl(x)||x=='"')return false;
                return true;
            }
            internal static List<Entry> EnumerateApps()
            {
                var result=new List<Entry>();
                var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                object shell=null,folder=null,items=null;
                try
                {
                    var type=Type.GetTypeFromProgID("Shell.Application");if(type==null)return result;
                    shell=Activator.CreateInstance(type);folder=Method(shell,"NameSpace","shell:AppsFolder");
                    if(folder==null)return result;
                    items=Method(folder,"Items");if(items==null)return result;
                    int n=Math.Min(1800,Convert.ToInt32(Property(items,"Count"),CultureInfo.InvariantCulture));
                    for(int i=0;i<n;i++)
                    {
                        object item=null;
                        try
                        {
                            item=Method(items,"Item",i);if(item==null)continue;
                            string id=Property(item,"Path") as string;
                            string name=Fold(Property(item,"Name") as string);
                            if(IsId(id)&&name.Length>0&&seen.Add(id))result.Add(new Entry(id,name));
                        }
                        catch(Exception){}
                        finally{Release(item);}
                    }
                }
                catch(Exception){}
                finally{Release(items);Release(folder);Release(shell);}
                result.Sort(delegate(Entry a,Entry b){return StringComparer.CurrentCultureIgnoreCase.Compare(a.Caption,b.Caption);});
                return result;
            }
            internal static bool ResolveApp(string id,bool launch)
            {
                if(!IsId(id))return false;
                object shell=null,folder=null,item=null;
                try
                {
                    var type=Type.GetTypeFromProgID("Shell.Application");if(type==null)return false;
                    shell=Activator.CreateInstance(type);
                    folder=Method(shell,"NameSpace","shell:AppsFolder");if(folder==null)return false;
                    item=Method(folder,"ParseName",id);if(item==null)return false;
                    if(launch)Method(item,"InvokeVerb",Type.Missing);
                    return true;
                }
                catch(Exception){return false;}
                finally{Release(item);Release(folder);Release(shell);}
            }
            [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern int GetPackagesByPackageFamily(string family,ref uint count,[Out] IntPtr[] fullNames,ref uint length,IntPtr buffer);
            [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern int GetPackagePathByFullName(string name,ref uint length,StringBuilder path);

            static string IconProperty(object item,string key)
            {
                try{return Method(item,"ExtendedProperty",key) as string;}catch(Exception){return null;}
            }
            static string PackageRoot(string family)
            {
                if(string.IsNullOrWhiteSpace(family)||family.Length>200)return null;
                uint count=0,n=0;
                if(GetPackagesByPackageFamily(family,ref count,null,ref n,IntPtr.Zero)!=122||count==0||count>32||n>32000)return null;
                IntPtr buffer=Marshal.AllocHGlobal((int)n*2);
                try
                {
                    var names=new IntPtr[count];
                    if(GetPackagesByPackageFamily(family,ref count,names,ref n,buffer)!=0)return null;
                    for(int i=0;i<(int)count&&i<names.Length;i++)
                    {
                        string full=Marshal.PtrToStringUni(names[i]);uint len=0;
                        if(string.IsNullOrEmpty(full)||GetPackagePathByFullName(full,ref len,null)!=122||len==0||len>2048)continue;
                        var path=new StringBuilder((int)len);
                        if(GetPackagePathByFullName(full,ref len,path)==0&&Directory.Exists(path.ToString()))return path.ToString();
                    }
                }
                finally{Marshal.FreeHGlobal(buffer);}
                return null;
            }
            static Bitmap ReadLocalLogo(string root,string asset)
            {
                if(string.IsNullOrWhiteSpace(root)||string.IsNullOrWhiteSpace(asset)||Path.IsPathRooted(asset)||
                    !asset.EndsWith(".png",StringComparison.OrdinalIgnoreCase))return null;
                string prefix=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
                string path=Path.GetFullPath(Path.Combine(prefix,asset));
                if(!path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))return null;
                string folder=Path.GetDirectoryName(path);
                if(!Directory.Exists(folder))return null;
                string name=Path.GetFileNameWithoutExtension(path);
                var options=new List<string>(Directory.GetFiles(folder,name+"*.png"));
                options.Sort(delegate(string l,string r){
                    Func<string,int> score=delegate(string f){
                        string s=Path.GetFileName(f).ToLowerInvariant();
                        return (s.Contains("altform-unplated")?60:0)+(s.Contains("targetsize-32")?36:s.Contains("targetsize-48")?28:s.Contains("scale-100")?22:string.Equals(f,path,StringComparison.OrdinalIgnoreCase)?18:0);
                    };
                    return score(r).CompareTo(score(l));
                });
                foreach(string image in options)
                {
                    if(!image.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)||new FileInfo(image).Length>512*1024)continue;
                    try
                    {
                        using(var stream=File.OpenRead(image))
                        {
                            var head=new byte[24];if(stream.Read(head,0,head.Length)!=head.Length||head[0]!=137||head[1]!=80||head[12]!=(byte)'I')continue;
                            int w=(head[16]<<24)|(head[17]<<16)|(head[18]<<8)|head[19],h=(head[20]<<24)|(head[21]<<16)|(head[22]<<8)|head[23];
                            if(w<1||h<1||w>512||h>512)continue;
                            stream.Position=0;
                            using(var src=Image.FromStream(stream,false,true))return new Bitmap(src);
                        }
                    }
                    catch(Exception){}
                }
                return null;
            }
            static Bitmap ExeIcon(string path)
            {
                if(string.IsNullOrWhiteSpace(path)||!Path.IsPathRooted(path)||path.StartsWith(@"\\",StringComparison.Ordinal)||
                    !path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)||!File.Exists(path))return null;
                try { using(Icon i=Icon.ExtractAssociatedIcon(path))return i==null?null:i.ToBitmap(); }
                catch(Exception){return null;}
            }
            internal static Bitmap ShellIcon(string id,object folder)
            {
                object item=null;
                if(folder!=null && !id.StartsWith("recent:",StringComparison.Ordinal))
                {
                    try
                    {
                        item=Method(folder,"ParseName",id);
                        if(item!=null)
                        {
                            string family=IconProperty(item,"System.AppUserModel.PackageFamilyName");
                            if(!string.IsNullOrEmpty(family))
                            {
                                string root=PackageRoot(family);
                                Bitmap logo=ReadLocalLogo(root,IconProperty(item,"System.Tile.SmallLogoPath"));
                                if(logo==null)logo=ReadLocalLogo(root,IconProperty(item,"System.Tile.Square150x150LogoPath"));
                                if(logo!=null)return logo;
                            }
                            Bitmap classic=ExeIcon(IconProperty(item,"System.Link.TargetParsingPath"));
                            if(classic!=null)return classic;
                        }
                    }
                    catch(Exception){}
                    finally{Release(item);}
                }
                string windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if(id=="Microsoft.Windows.Explorer")return ExeIcon(Path.Combine(windows,"explorer.exe"));
                if(id.IndexOf("immersivecontrolpanel",StringComparison.OrdinalIgnoreCase)>=0)
                    return ExeIcon(Path.Combine(windows,@"ImmersiveControlPanel\SystemSettings.exe"));
                IntPtr pidl=IntPtr.Zero;ShellFileInfo info=new ShellFileInfo();uint attrs;
                try
                {
                    string path=id.StartsWith("recent:",StringComparison.Ordinal)?id.Substring(7):"shell:AppsFolder\\"+id;
                    if(id.StartsWith("recent:",StringComparison.Ordinal)&&!AllowedRecent(path))return null;
                    if(SHParseDisplayName(path,IntPtr.Zero,out pidl,0,out attrs)<0||pidl==IntPtr.Zero)return null;
                    if(SHGetFileInfo(pidl,0,out info,(uint)Marshal.SizeOf(typeof(ShellFileInfo)),0x108)==IntPtr.Zero||info.Icon==IntPtr.Zero)return null;
                    using(Icon copy=(Icon)Icon.FromHandle(info.Icon).Clone())return copy.ToBitmap();
                }
                catch(Exception){return null;}
                finally{if(info.Icon!=IntPtr.Zero)DestroyIcon(info.Icon);if(pidl!=IntPtr.Zero)Marshal.FreeCoTaskMem(pidl);}
            }
            static void StartSta(Action action)
            {
                var t=new Thread(delegate(){action();});t.IsBackground=true;t.SetApartmentState(ApartmentState.STA);t.Start();
            }
            internal void ShowAbove(Rectangle rail,Rectangle toggle,List<string> preferred,List<Entry> open)
            {
                toggleHit=toggle;dockPins.Clear();dockPins.AddRange(preferred);
                foreach(Entry e in openApps)if(e.Preview!=null)e.Preview.Dispose();
                openApps.Clear();openApps.AddRange(open);
                Rectangle w=Screen.FromRectangle(rail).WorkingArea;
                int width=Math.Min(D(822),w.Width-D(28)),height=Math.Min(D(675),w.Height-D(65));
                ClientSize=new Size(Math.Max(200,width),Math.Max(220,height));
                cols=Math.Max(3,Math.Min(7,(Width-D(70))/Math.Max(1,D(88))));
                rest=Bar.TrayPopupPosition(rail,Size,w,D(11));
                using(var shape=Art.Round(ClientRectangle,D(24)))
                {Region old=Region;Region=new Region(shape);if(old!=null)old.Dispose();}
                if(backdrop!=null)backdrop.Dispose();
                backdrop=Glass.CaptureBackdrop(new Rectangle(rest,Size),scale,14,dark,IntPtr.Zero);
                search.SetBounds(D(Lang.Rtl?54:66),D(27),Width-D(122),D(21));
                errorText="";search.Text="";page=0;scroll=0;mode=0;selected=-1;Filter();
                bool animate=SystemInformation.IsMenuAnimationEnabled;
                Location=new Point(rest.X,rest.Y+(animate?D(14):0));Opacity=animate?.16:1;
                Show();Activate();search.Focus();
                if(animate){lift.Restart();motion.Start();}
                outside.Start();glance.Start();FetchWeather();
                if(!reading&&(!loaded||unchecked(Environment.TickCount-loadedAt)>120000))LoadApps();
            }
            void LoadApps()
            {
                reading=true;
                StartSta(delegate
                {
                    var found=EnumerateApps(); var files=RecentItems();
                    try{BeginInvoke((Action)delegate
                    {
                        if(disposed)return;
                        catalog.Clear();catalog.AddRange(found);recent.Clear();recent.AddRange(files);loaded=true;reading=false;loadedAt=Environment.TickCount;
                        Filter();
                    });}
                    catch(InvalidOperationException){}
                });
            }
            static List<Entry> RecentItems()
            {
                var result=new List<Entry>();
                var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                object shell=null;
                try
                {
                    string folder=Environment.GetFolderPath(Environment.SpecialFolder.Recent);
                    if(!Directory.Exists(folder))return result;
                    var files=new List<FileInfo>(new DirectoryInfo(folder).GetFiles("*.lnk"));
                    files.Sort(delegate(FileInfo x,FileInfo y){return y.LastWriteTimeUtc.CompareTo(x.LastWriteTimeUtc);});
                    Type type=Type.GetTypeFromProgID("WScript.Shell");
                    if(type==null)return result;
                    shell=Activator.CreateInstance(type);
                    for(int i=0;i<files.Count&&i<35&&result.Count<12;i++)
                    {
                        object shortCut=null;
                        try
                        {
                            shortCut=Method(shell,"CreateShortcut",files[i].FullName);
                            string path=Property(shortCut,"TargetPath") as string;
                            if(!AllowedRecent(path)||!File.Exists(path)||!seen.Add(path))continue;
                            string hint=T("Recent file","\u0645\u0644\u0641 \u0623\u062e\u064a\u0631");
                            TimeSpan age=DateTime.UtcNow-files[i].LastWriteTimeUtc;
                            if(age.TotalMinutes>=0&&age.TotalMinutes<60)
                                hint=T("Recently opened","\u0641\u064f\u062a\u062d \u0645\u0624\u062e\u0631\u0627\u064b");
                            result.Add(new Entry("recent:"+path,Path.GetFileName(path)){File=path,Hint=hint});
                        }
                        catch(Exception){}
                        finally{Release(shortCut);}
                    }
                }
                catch(Exception){}
                finally{Release(shell);}
                return result;
            }
            static bool AllowedRecent(string path)
            {
                if(string.IsNullOrEmpty(path)||path.Length>480||path.StartsWith(@"\\",StringComparison.Ordinal)||!Path.IsPathRooted(path))return false;
                string ext=Path.GetExtension(path).ToLowerInvariant();
                return ext==".pdf"||ext==".txt"||ext==".md"||ext==".png"||ext==".jpg"||ext==".jpeg"||ext==".webp"||
                    ext==".docx"||ext==".xlsx"||ext==".pptx"||ext==".csv"||ext==".zip"||ext==".mp4"||ext==".mp3";
            }
            Entry ByID(string id,string name)
            {
                return catalog.Find(x=>x.Id.Equals(id,StringComparison.OrdinalIgnoreCase))??
                    catalog.Find(x=>x.Caption.Equals(name,StringComparison.CurrentCultureIgnoreCase))??
                    catalog.Find(x=>x.Id.StartsWith(id,StringComparison.OrdinalIgnoreCase)&&id.Contains("immersivecontrolpanel"));
            }
            static bool Word(string s,params string[] words)
            {
                foreach(string w in words)if(s.IndexOf(w,StringComparison.Ordinal)>=0)return true;
                return false;
            }
            void BuildGroups()
            {
                categories.Clear();
                foreach(string caption in new[]{
                    T("Other","\u063a\u064a\u0631 \u0630\u0644\u0643"),T("Tools and utilities","\u0627\u0644\u0623\u062f\u0648\u0627\u062a \u0648\u0627\u0644\u0623\u062f\u0648\u0627\u062a \u0627\u0644\u0645\u0633\u0627\u0639\u062f\u0629"),
                    T("Productivity","\u0627\u0644\u0625\u0646\u062a\u0627\u062c\u064a\u0629"),T("Developer tools","\u0623\u062f\u0648\u0627\u062a \u0627\u0644\u0645\u0637\u0648\u0651\u0631"),
                    T("Games","\u0627\u0644\u0623\u0644\u0639\u0627\u0628"),T("Music and video","\u0627\u0644\u0645\u0648\u0633\u064a\u0642\u0649 \u0648\u0627\u0644\u0641\u064a\u062f\u064a\u0648"),
                    T("Photos and design","\u0627\u0644\u0635\u0648\u0631 \u0648\u0627\u0644\u062a\u0635\u0645\u064a\u0645"),T("Entertainment","\u0627\u0644\u062a\u0631\u0641\u064a\u0647")})
                    categories.Add(new Group{Caption=caption});
                foreach(Entry app in catalog)
                {
                    string n=(app.Id+" "+app.Caption).ToLowerInvariant();
                    int i=Word(n,"netflix","disney","twitch","prime video")?7:
                          Word(n,"roblox","minecraft","steam","xbox","epic games","valorant","overwolf","riot client","ubisoft","rockstar","battle.net","curseforge")?4:
                          Word(n,"spotify","media player","vlc","mpv","itunes","obs studio","music")?5:
                          Word(n,"blender","photos","paint","photoshop","krita","illustrator","capcut","clipchamp","imagemagick")?6:
                          Word(n,"visualstudio","visual studio"," vscode","codex","jetbrains","arduino","git","windows terminal","antigravity","developer","vscode","node.js","android studio")?3:
                          Word(n,"office","notepad","onenote","word","powerpoint","teams","explorer","excel","outlook","onedrive")?2:
                          Word(n,"windows.system","immersivecontrolpanel","security","calculator","nvidia","driver","accessibility","taskmgr","snipping","device manager","command prompt","powershell","microsoft.windowscalculator")?1:0;
                    categories[i].Apps.Add(app);
                }
            }
            bool Searching {get{return search.Text.Trim().Length!=0;}}
            bool HomeView {get{return mode==0&&!Searching;}}
            Rectangle ContentClip {get{return new Rectangle(0,D(64),Width,Math.Max(1,Height-D(126)));}}
            internal static int VisibleRows(int height,int top,int tile,int stride,int footer)
            {
                int space=height-top-tile-footer-1;
                return space<0?0:1+space/Math.Max(1,stride);
            }
            int PageSize {get{return Math.Max(1,cols*VisibleRows(Height,D(125),D(69),D(78),D(62)));}}
            int LastPage {get{return HomeView?0:Math.Max(0,(matched.Count-1)/Math.Max(1,PageSize));}}
            void Filter()
            {
                matched.Clear();shortcuts.Clear();suggested.Clear();
                foreach(var a in new[]{ByID("MSEdge","Microsoft Edge"),ByID("windows.immersivecontrolpanel","Settings"),
                    ByID("Microsoft.Windows.Explorer","File Explorer"),ByID("4DF9E0F8.Netflix_mcm4njnhss8!Netflix.App","Netflix"),
                    ByID("Epic Games Launcher","Epic Games Launcher")})
                    if(a!=null&&!shortcuts.Contains(a))shortcuts.Add(a);
                foreach(string id in dockPins)
                {
                    if(shortcuts.Count>=5)break;
                    var item=ByID(id,id);if(item!=null&&!shortcuts.Contains(item))shortcuts.Add(item);
                }
                foreach(var a in recent)if(!suggested.Contains(a))suggested.Add(a);
                BuildGroups();
                IEnumerable<Entry> list = Searching ? (IEnumerable<Entry>)catalog : mode==1&&groupIndex>=0&&groupIndex<categories.Count ? categories[groupIndex].Apps :
                    mode==3 ? suggested : (IEnumerable<Entry>)catalog;
                foreach(Entry app in list)if(MatchesApp(app,search.Text))matched.Add(app);
                if(Searching)foreach(Entry file in recent)if(MatchesApp(file,search.Text))matched.Add(file);
                BuildTiles();
            }
            void SetMode(int nextMode,int group)
            {
                mode=nextMode;groupIndex=group;scroll=0;page=0;selected=-1;down=-1;
                errorText="";if(search.TextLength!=0)search.Text="";
                Filter();
            }
            void BuildTiles()
            {
                tiles.Clear();cards.Clear();
                page=Math.Max(0,Math.Min(page,LastPage));
                int side=Math.Max(D(18),Math.Min(D(34),(Width-D(420))/5));
                int inner=Math.Max(D(210),Width-2*side);
                int foot=Height-D(60);
                powerLink=new Rectangle(Lang.Rtl?side-D(4):Width-side-D(45),foot+D(9),D(48),D(42));
                accountLink=new Rectangle(Lang.Rtl?Width-side-D(180):side,foot+D(9),D(180),D(42));
                prev=new Rectangle(Width/2-D(53),foot+D(14),D(34),D(32));
                next=new Rectangle(Width/2+D(20),foot+D(14),D(34),D(32));
                displayLink=Rectangle.Empty; moreLink=Rectangle.Empty;
                if(HomeView)
                {
                    int gap=D(14), right=Math.Max(D(138),inner*29/100);
                    int left=Math.Max(D(1),inner-right-gap), rx=side+left+gap;
                    int start=D(76);
                    int cardH=Math.Max(D(106),Math.Min(D(147),(left-gap)*32/100));
                    int cardsY=D(349), stride=cardH+D(13);
                    maxScroll=Math.Max(0,Math.Max(cardsY+((categories.Count+1)/2)*stride,D(541))-(foot-D(10)));
                    scroll=Math.Min(maxScroll,Math.Max(0,scroll));
                    weatherCard=new Rectangle(side,start-scroll,left,D(170));
                    widgetCard=new Rectangle(rx,start-scroll,right,D(170));
                    appsCard=new Rectangle(side,D(278)-scroll,left,D(57));
                    int appSize=Math.Min(D(54),left/Math.Max(1,Math.Min(7,(left-D(19))/D(47))));
                    int count=Math.Max(1,Math.Min(7,(left-D(18))/Math.Max(1,appSize)));
                    int openCount=Math.Min(openApps.Count,usedApps.Count>0&&count>4?count-2:count);
                    int tx=appsCard.Left+D(9);appsDivider=Rectangle.Empty;
                    for(int i=0;i<openCount;i++)
                    {
                        tiles.Add(new Tile(new Rectangle(tx,appsCard.Top+D(6),appSize-D(4),D(45)),openApps[i],false));
                        tx+=appSize;
                    }
                    if(openCount<count&&openCount>0){appsDivider=new Rectangle(tx-D(1),appsCard.Top+D(17),1,D(23));tx+=D(6);}
                    var frequent=new List<Entry>(usedApps);
                    frequent.Sort(delegate(Entry a,Entry b){return appUses[b.Id].CompareTo(appUses[a.Id]);});
                    foreach(Entry entry in shortcuts)if(!frequent.Exists(e=>e.Id.Equals(entry.Id,StringComparison.OrdinalIgnoreCase)))frequent.Add(entry);
                    foreach(Entry entry in frequent)
                    {
                        if(tiles.Count>=count||tx+appSize>appsCard.Right-D(4))break;
                        if(openApps.Exists(e=>e.Id.Equals("open:"+entry.Id,StringComparison.OrdinalIgnoreCase)||e.Caption.Equals(entry.Caption,StringComparison.CurrentCultureIgnoreCase)))continue;
                        tiles.Add(new Tile(new Rectangle(tx,appsCard.Top+D(6),appSize-D(4),D(45)),entry,false));
                        tx+=appSize;
                    }
                    int cw=(left-gap)/2;
                    for(int i=0;i<categories.Count;i++)
                        cards.Add(new CategoryCard{Index=i,Bounds=new Rectangle(side+(Lang.Rtl?1-i%2:i%2)*(cw+gap),cardsY+(i/2)*stride-scroll,cw,cardH)});
                    railCard=new Rectangle(rx,D(259)-scroll,right,D(270));
                    for(int i=0;i<quick.Length;i++)
                        quick[i]=new Rectangle(rx+D(10),railCard.Top+D(45+52*i),right-D(20),D(44));
                }
                else
                {
                    int cw=inner/Math.Max(1,cols);
                    int from=page*PageSize;
                    for(int i=from;i<matched.Count&&i<from+PageSize;i++)
                    {
                        int j=i-from,col=Lang.Rtl?cols-1-j%cols:j%cols;
                        tiles.Add(new Tile(new Rectangle(side+col*cw,D(125+78*(j/cols)),cw-D(6),D(69)),matched[i],false));
                    }
                    if(!Searching)displayLink=new Rectangle(Lang.Rtl?side:Width-side-D(112),D(80),D(112),D(32));
                }
                if(selected>=tiles.Count)selected=-1;
                UpdateTitle();Invalidate();LoadVisibleIcons();
            }
            List<Entry> VisibleEntries()
            {
                var result=new List<Entry>();var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Rectangle clip=ContentClip;
                foreach(Tile tile in tiles)if(tile.App.Window==IntPtr.Zero&&clip.IntersectsWith(tile.Bounds)&&seen.Add(tile.App.Id))result.Add(tile.App);
                foreach(CategoryCard card in cards)
                {
                    if(!clip.IntersectsWith(card.Bounds))continue;
                    var apps=categories[card.Index].Apps;
                    for(int i=0;i<apps.Count&&i<7;i++)if(seen.Add(apps[i].Id))result.Add(apps[i]);
                }
                return result;
            }
            void UpdateTitle()
            {
                int loadedIcons=VisibleEntries().FindAll(x=>icons.ContainsKey(x.Id)).Count;
                Text="BatteryDock Glass Start ["+catalog.Count.ToString(CultureInfo.InvariantCulture)+"/"+matched.Count.ToString(CultureInfo.InvariantCulture)+"/"+loadedIcons.ToString(CultureInfo.InvariantCulture)+"]";
            }
            void LoadVisibleIcons()
            {
                if(iconBusy||!Visible||disposed)return;
                var pending=new List<string>();
                foreach(Entry entry in VisibleEntries())if(attempted.Add(entry.Id))pending.Add(entry.Id);
                if(pending.Count==0)return;
                iconBusy=true;
                StartSta(delegate
                {
                    var images=new Dictionary<string,Bitmap>();object shell=null,folder=null;
                    try
                    {
                        var type=Type.GetTypeFromProgID("Shell.Application");
                        if(type!=null){shell=Activator.CreateInstance(type);folder=Method(shell,"NameSpace","shell:AppsFolder");}
                        foreach(string id in pending){Bitmap b=ShellIcon(id,folder);if(b!=null)images.Add(id,b);}
                    }
                    catch(Exception){}
                    finally{Release(folder);Release(shell);}
                    try{BeginInvoke((Action)delegate
                    {
                        iconBusy=false;
                        if(disposed){foreach(Bitmap b in images.Values)b.Dispose();return;}
                        foreach(var img in images)icons[img.Key]=img.Value;
                        UpdateTitle();Invalidate();LoadVisibleIcons();
                    });}
                    catch(InvalidOperationException){foreach(Bitmap b in images.Values)b.Dispose();}
                });
            }
            void Launch(Entry app)
            {
                if(app.Window!=IntPtr.Zero)
                {
                    uint pid;
                    if(Api.IsWindow(app.Window)&&Native.GetWindowThreadProcessId(app.Window,out pid)!=0&&pid==app.Pid)
                    {
                        Hide();
                        if(Api.IsIconic(app.Window))Api.ShowWindow(app.Window,9);
                        Api.SetForegroundWindow(app.Window);
                    }
                    else
                    {
                        openApps.Remove(app);if(app.Preview!=null)app.Preview.Dispose();BuildTiles();
                    }
                    return;
                }
                Hide();
                StartSta(delegate
                {
                    bool ok=false;
                    if(app.File==null)ok=ResolveApp(app.Id,true);
                    else if(AllowedRecent(app.File)&&File.Exists(app.File))
                        try{using(Process file=Process.Start(new ProcessStartInfo(app.File){UseShellExecute=true})){}ok=true;}catch(Exception){}
                    if(ok)
                    {
                        if(app.File==null)try{BeginInvoke((Action)delegate
                        {
                            if(disposed)return;
                            int hits;appUses.TryGetValue(app.Id,out hits);
                            if(hits==0)usedApps.Add(app);
                            appUses[app.Id]=Math.Min(10000,hits+1);
                        });}catch(InvalidOperationException){}
                        return;
                    }
                    try{BeginInvoke((Action)delegate
                    {
                        if(!disposed){errorText=T("Could not open this item","\u062a\u0639\u0630\u0651\u0631 \u0641\u062a\u062d \u0627\u0644\u0639\u0646\u0635\u0631");Show();Invalidate();}
                    });}
                    catch(InvalidOperationException){}
                });
            }
            void OpenSetting(string uri)
            {try{using(Process p=Process.Start(new ProcessStartInfo(uri){UseShellExecute=true})){}Hide();}catch(Exception){}}
            int Hit(Point p)
            {
                if(powerLink.Contains(p))return -2;if(accountLink.Contains(p))return -3;
                if(!HomeView&&prev.Contains(p)&&page>0)return -4;if(!HomeView&&next.Contains(p)&&page<LastPage)return -5;
                if(!ContentClip.Contains(p))return -1;
                if(displayLink.Contains(p))return -6;if(moreLink.Contains(p))return -7;
                if(HomeView)
                    for(int j=0;j<quick.Length;j++)if(quick[j].Contains(p))return -10-j;
                for(int i=0;i<tiles.Count;i++)if(tiles[i].Bounds.Contains(p))return i;
                foreach(CategoryCard card in cards)if(card.Bounds.Contains(p))return -100-card.Index;
                return -1;
            }
            void DoHit(int hit)
            {
                if(hit>=0&&hit<tiles.Count){Launch(tiles[hit].App);return;}
                if(hit<=-100){SetMode(1,-100-hit);return;}
                if(hit==-2)powerMenu.Show(this,new Point(powerLink.Left,powerLink.Top));
                else if(hit==-3)OpenSetting("ms-settings:yourinfo");
                else if(hit==-4||hit==-5){page+=hit==-4?-1:1;selected=-1;BuildTiles();}
                else if(hit==-6)SetMode(HomeView?2:0,0);
                else if(hit==-7||hit==-11)SetMode(3,0);
                else if(hit==-10)SetMode(2,0);
                else if(hit==-12)OpenSetting("ms-settings:");
                else if(hit==-13)powerMenu.Show(this,new Point(quick[3].Left,quick[3].Top));
            }
            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);int i=Hit(e.Location);if(i==selected)return;selected=i;
                Cursor=i==-1?Cursors.Default:Cursors.Hand;
                tip.SetToolTip(this,i>=0&&i<tiles.Count?tiles[i].App.Caption:i<=-100?categories[-100-i].Caption:i<=-10&&i>=-13?QuickLabel(-10-i):"");Invalidate();
            }
            protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);selected=-1;Invalidate();}
            protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);down=e.Button==MouseButtons.Left?Hit(e.Location):-1;}
            protected override void OnMouseUp(MouseEventArgs e){base.OnMouseUp(e);int i=Hit(e.Location);if(e.Button==MouseButtons.Left&&i==down)DoHit(i);down=-1;}
            protected override void OnMouseWheel(MouseEventArgs e)
            {
                base.OnMouseWheel(e);
                if(HomeView){scroll=Math.Max(0,Math.Min(maxScroll,scroll-Math.Sign(e.Delta)*D(78)));selected=-1;BuildTiles();return;}
                int n=Math.Max(0,Math.Min(LastPage,page-Math.Sign(e.Delta)));if(n!=page){page=n;selected=-1;BuildTiles();}
            }
            protected override bool ProcessCmdKey(ref Message m,Keys k)
            {
                if(k==Keys.Escape){if(Searching){search.Clear();return true;}if(mode!=0){SetMode(0,0);return true;}Hide();return true;}
                if(k==Keys.Enter)
                {
                    if(selected!=-1)DoHit(selected);
                    else if(Searching&&matched.Count>0)Launch(matched[0]);
                    return true;
                }
                if(k==Keys.Down||k==Keys.Up||k==Keys.Tab||k==(Keys.Shift|Keys.Tab))
                {
                    var visible=new List<int>();
                    for(int i=0;i<tiles.Count;i++)if(ContentClip.IntersectsWith(tiles[i].Bounds))visible.Add(i);
                    if(k==Keys.Tab||k==(Keys.Shift|Keys.Tab))
                    {
                        foreach(CategoryCard c in cards)if(ContentClip.IntersectsWith(c.Bounds))visible.Add(-100-c.Index);
                        if(HomeView)for(int i=0;i<quick.Length;i++)if(ContentClip.IntersectsWith(quick[i]))visible.Add(-10-i);
                        if(!displayLink.IsEmpty)visible.Add(-6);
                        if(!HomeView&&page>0)visible.Add(-4);
                        if(!HomeView&&page<LastPage)visible.Add(-5);
                        visible.Add(-3);visible.Add(-2);
                    }
                    int n=visible.Count;
                    if(n>0){int step=k==Keys.Down?cols:k==Keys.Up?-cols:k==Keys.Tab?1:-1;int old=visible.IndexOf(selected);selected=visible[old<0?0:(old+n+step%n)%n];Invalidate();}
                    return true;
                }
                if(k==Keys.PageDown||k==Keys.PageUp)
                {
                    if(HomeView){scroll=Math.Max(0,Math.Min(maxScroll,scroll+(k==Keys.PageDown?D(140):-D(140))));BuildTiles();}
                    else if(k==Keys.PageDown?page<LastPage:page>0)DoHit(k==Keys.PageDown?-5:-4);
                    return true;
                }
                return base.ProcessCmdKey(ref m,k);
            }
            protected override void OnVisibleChanged(EventArgs e)
            {
                base.OnVisibleChanged(e);
                if(Visible)LoadVisibleIcons();
                else{motion.Stop();outside.Stop();glance.Stop();tip.Hide(this);}
            }
            protected override void OnPaintBackground(PaintEventArgs e)
            {
                Graphics g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
                if(backdrop!=null)g.DrawImage(backdrop,ClientRectangle);else g.Clear(BackColor);
                Rectangle full=Rectangle.Inflate(ClientRectangle,-1,-1);
                if(full.Width<1||full.Height<1)return;
                using(var edge=Art.Round(full,D(23)))
                using(var b=new LinearGradientBrush(full,dark?Color.FromArgb(backdrop==null?222:150,31,48,72):Color.FromArgb(177,242,251,255),
                    dark?Color.FromArgb(backdrop==null?247:210,9,17,33):Color.FromArgb(207,204,223,247),LinearGradientMode.Vertical))
                using(var line=new Pen(Color.FromArgb(129,218,241,255),1)){g.FillPath(b,edge);g.DrawPath(line,edge);}
            }
            void Ink(Graphics g,string s,Font f,Rectangle r,Color color,bool center)
            {
                TextFormatFlags flags=TextFormatFlags.VerticalCenter|TextFormatFlags.NoPrefix|TextFormatFlags.EndEllipsis|TextFormatFlags.SingleLine|TextFormatFlags.PreserveGraphicsClipping;
                flags|=center?TextFormatFlags.HorizontalCenter:Lang.Rtl?TextFormatFlags.Right|TextFormatFlags.RightToLeft:TextFormatFlags.Left;
                TextRenderer.DrawText(g,s,f,r,color,flags);
            }
            void Chip(Graphics g,Rectangle r,bool selectedChip)
            {
                using(var surface=Art.Round(r,D(11)))
                using(var b=new SolidBrush(Color.FromArgb(selectedChip?72:28,150,202,255)))
                using(var p=new Pen(Color.FromArgb(selectedChip?128:47,196,226,252),1))
                {g.FillPath(b,surface);g.DrawPath(p,surface);}
            }
            void GlyphPower(Graphics g,Rectangle r)
            {
                float cx=r.Left+r.Width/2f,cy=r.Top+r.Height/2f;float rad=D(7);
                using(var p=new Pen(ink,Math.Max(1.2f,1.5f*scale)){StartCap=LineCap.Round,EndCap=LineCap.Round})
                {
                    g.DrawArc(p,cx-rad,cy-rad,2*rad,2*rad,-55,290);
                    g.DrawLine(p,cx,cy-rad-D(3),cx,cy-D(1));
                }
            }

            static string QuickLabel(int i)
            {
                switch(i)
                {
                    case 0:return T("All apps","كل التطبيقات");
                    case 1:return T("Recent files","الملفات الأخيرة");
                    case 2:return T("Settings","الإعدادات");
                    default:return T("Power","الطاقة");
                }
            }
            internal static bool ReadConditions(string json,out double value,out int code,out int day)
            {
                value=0;code=-1;day=0;
                if(string.IsNullOrEmpty(json)||json.Length>12288)return false;
                var m=System.Text.RegularExpressions.Regex.Match(json,"\"current\"\\s*:\\s*\\{([^{}]{1,4096})\\}");
                if(!m.Success)return false;
                var t=System.Text.RegularExpressions.Regex.Match(m.Groups[1].Value,"\"temperature_2m\"\\s*:\\s*(-?\\d{1,3}(?:\\.\\d+)?)\\s*(?:[,}]|$)");
                var c=System.Text.RegularExpressions.Regex.Match(m.Groups[1].Value,"\"weather_code\"\\s*:\\s*(\\d{1,2})\\s*(?:[,}]|$)");
                var d=System.Text.RegularExpressions.Regex.Match(m.Groups[1].Value,"\"is_day\"\\s*:\\s*([01])\\s*(?:[,}]|$)");
                return t.Success&&c.Success&&d.Success&&double.TryParse(t.Groups[1].Value,NumberStyles.Float,CultureInfo.InvariantCulture,out value)&&
                    value>=-90&&value<=65&&int.TryParse(c.Groups[1].Value,out code)&&
                    int.TryParse(d.Groups[1].Value,out day);
            }
            [DllImport("winhttp.dll",CharSet=CharSet.Unicode)] static extern IntPtr WinHttpOpen(string agent,uint access,string proxy,string bypass,uint flags);
            [DllImport("winhttp.dll",CharSet=CharSet.Unicode)] static extern IntPtr WinHttpConnect(IntPtr session,string host,ushort port,uint reserved);
            [DllImport("winhttp.dll",CharSet=CharSet.Unicode)] static extern IntPtr WinHttpOpenRequest(IntPtr connect,string verb,string path,string version,string referrer,IntPtr types,uint flags);
            [DllImport("winhttp.dll")] static extern bool WinHttpSetTimeouts(IntPtr h,int resolve,int connect,int send,int receive);
            [DllImport("winhttp.dll")] static extern bool WinHttpSetOption(IntPtr h,uint option,ref uint value,uint length);
            [DllImport("winhttp.dll",CharSet=CharSet.Unicode)] static extern bool WinHttpSendRequest(IntPtr h,string headers,uint length,IntPtr body,uint bytes,uint total,IntPtr ctx);
            [DllImport("winhttp.dll")] static extern bool WinHttpReceiveResponse(IntPtr h,IntPtr reserved);
            [DllImport("winhttp.dll",CharSet=CharSet.Unicode)] static extern bool WinHttpQueryHeaders(IntPtr h,uint level,string name,out uint value,ref uint length,IntPtr index);
            [DllImport("winhttp.dll")] static extern bool WinHttpReadData(IntPtr h,[Out] byte[] bytes,uint size,out uint count);
            [DllImport("winhttp.dll")] static extern bool WinHttpCloseHandle(IntPtr h);

            internal static string DownloadConditions()
            {
                IntPtr session=IntPtr.Zero,connect=IntPtr.Zero,request=IntPtr.Zero;
                try
                {
                    session=WinHttpOpen("BatteryDock Weather/1.0",4,null,null,0);
                    if(session==IntPtr.Zero||!WinHttpSetTimeouts(session,3000,3500,3500,4500))return null;
                    connect=WinHttpConnect(session,WeatherHost,443,0);
                    if(connect==IntPtr.Zero)return null;
                    request=WinHttpOpenRequest(connect,"GET",WeatherPath,null,null,IntPtr.Zero,0x00800000);
                    if(request==IntPtr.Zero)return null;
                    uint protocols=0x0800,redirect=0; // TLS 1.2 minimum; same fixed HTTPS origin only.
                    if(!WinHttpSetOption(session,84,ref protocols,4)||!WinHttpSetOption(request,88,ref redirect,4))return null;
                    if(!WinHttpSendRequest(request,null,0,IntPtr.Zero,0,0,IntPtr.Zero)||!WinHttpReceiveResponse(request,IntPtr.Zero))return null;
                    uint status,len=4;
                    if(!WinHttpQueryHeaders(request,0x20000013,null,out status,ref len,IntPtr.Zero)||status!=200)return null;
                    using(var output=new MemoryStream())
                    {
                        var buffer=new byte[4096];var time=Stopwatch.StartNew();
                        uint got;
                        while(time.ElapsedMilliseconds<9000&&WinHttpReadData(request,buffer,(uint)buffer.Length,out got))
                        {
                            if(got==0)return Encoding.UTF8.GetString(output.ToArray());
                            if(output.Length+got>12288)return null;
                            output.Write(buffer,0,(int)got);
                        }
                    }
                    return null;
                }
                finally
                {
                    if(request!=IntPtr.Zero)WinHttpCloseHandle(request);
                    if(connect!=IntPtr.Zero)WinHttpCloseHandle(connect);
                    if(session!=IntPtr.Zero)WinHttpCloseHandle(session);
                }
            }
            void FetchWeather()
            {
                DateTime now=DateTime.UtcNow;
                if(weatherBusy||now-weatherTried<TimeSpan.FromMinutes(weatherUpdated>=weatherTried?20:5))return;
                weatherBusy=true;weatherTried=now;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    double temp=0;int code=-1,day=0;bool ok=false;
                    try
                    {
                        ok=ReadConditions(DownloadConditions(),out temp,out code,out day);
                    }
                    catch(Exception){}
                    try{BeginInvoke((Action)delegate
                    {
                        if(disposed)return;
                        weatherBusy=false;if(ok){temperature=temp;weatherCode=code;weatherDay=day;weatherUpdated=DateTime.UtcNow;}
                        if(Visible&&HomeView)Invalidate(weatherCard);
                    });}catch(InvalidOperationException){}
                });
            }
            void PanelGlass(Graphics g,Rectangle r,bool highlight)
            {
                if(r.Width<2||r.Height<2)return;
                using(var path=Art.Round(r,D(19)))
                using(var layer=new LinearGradientBrush(r, dark?Color.FromArgb(highlight?100:73,112,163,206):Color.FromArgb(160,255,255,255),
                    dark?Color.FromArgb(79,17,35,62):Color.FromArgb(108,196,222,245),LinearGradientMode.Vertical))
                using(var edge=new Pen(dark?Color.FromArgb(highlight?160:75,207,235,255):Color.FromArgb(115,255,255,255)))
                {
                    g.FillPath(layer,path);g.DrawPath(edge,path);
                    using(var shine=new Pen(Color.FromArgb(highlight?90:46,239,248,255)))
                        g.DrawLine(shine,r.Left+D(21),r.Top+1,r.Right-D(21),r.Top+1);
                }
            }
            void LeftText(Graphics g,string s,Font f,Rectangle r,Color c)
            {
                TextRenderer.DrawText(g,s,f,r,c,TextFormatFlags.VerticalCenter|TextFormatFlags.Left|TextFormatFlags.SingleLine|
                    TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix|TextFormatFlags.PreserveGraphicsClipping);
            }
            string Conditions()
            {
                if(weatherCode==0)return weatherDay==1?T("Clear skies","صحو"):T("Clear night","ليلة صافية");
                if(weatherCode<=3)return T("Cloudy","غائم");
                if(weatherCode<=48)return T("Fog","ضباب");
                if(weatherCode>=95)return T("Thunderstorms","عواصف رعدية");
                if(weatherCode>=71&&weatherCode<=77||weatherCode==85||weatherCode==86)return T("Snow","ثلج");
                return T("Rain","أمطار");
            }
            void WeatherGlyph(Graphics g,int x,int y,bool has)
            {
                var state=g.Save();g.TranslateTransform(x,y);g.ScaleTransform(scale,scale);
                using(var p=new Pen(accent,1.55f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round})
                {
                    if(has&&weatherCode==0)
                    {
                        if(weatherDay==1)
                        {
                            g.DrawEllipse(p,7,7,12,12);
                            for(int i=0;i<8;i++)
                            {
                                double a=i*Math.PI/4;float dx=(float)Math.Cos(a),dy=(float)Math.Sin(a);
                                g.DrawLine(p,13+dx*9,13+dy*9,13+dx*12,13+dy*12);
                            }
                        }
                        else
                        {
                            using(var moon=new GraphicsPath())
                            {
                                moon.StartFigure();moon.AddBezier(17,3,4,1,1,14,7,21);
                                moon.AddBezier(7,21,14,27,23,22,24,15);
                                moon.AddBezier(24,15,16,20,10,12,17,3);g.DrawPath(p,moon);
                            }
                        }
                    }
                    else
                    {
                        using(var cloud=new GraphicsPath())
                        {
                            cloud.AddBezier(6,19,-1,18,1,9,8,10);
                            cloud.AddBezier(8,10,10,1,22,4,22,11);
                            cloud.AddBezier(22,11,29,10,30,19,23,19);
                            cloud.CloseFigure();g.DrawPath(p,cloud);
                        }
                        if(has&&weatherCode>=50)for(int i=0;i<3;i++)g.DrawLine(p,8+i*6,22,7+i*6,25);
                    }
                }
                g.Restore(state);
            }
            void PaintWeather(Graphics g,DateTime now,CultureInfo culture)
            {
                Rectangle r=weatherCard;PanelGlass(g,r,true);
                int pad=D(16),wx=r.Right-D(104);
                LeftText(g,T("LOCAL TIME","الوقت المحلي"),small,new Rectangle(r.X+pad,r.Y+D(12),r.Width-2*pad,D(20)),accent);
                LeftText(g,now.ToString("HH:mm",CultureInfo.InvariantCulture),clockFont,
                    new Rectangle(r.X+pad-D(2),r.Y+D(32),Math.Max(1,wx-r.X-pad+D(5)),D(70)),ink);
                LeftText(g,now.ToString("dddd، d MMMM",culture).Replace("،",Lang.Rtl?"،":","),font,
                    new Rectangle(r.X+pad,r.Y+D(101),r.Width-2*pad,D(20)),sub);
                bool has=weatherCode>=0&&DateTime.UtcNow-weatherUpdated<TimeSpan.FromMinutes(60);
                if(r.Width>=D(225))
                {
                    WeatherGlyph(g,wx+D(39),r.Top+D(24),has);
                    Ink(g,has?Math.Round(temperature).ToString(CultureInfo.InvariantCulture)+"°C":"—",title,
                        new Rectangle(wx,r.Top+D(50),D(83),D(29)),ink,true);
                    Ink(g,T("Baghdad","بغداد"),small,new Rectangle(wx,r.Top+D(80),D(83),D(20)),sub,true);
                }
                else if(has)LeftText(g,Math.Round(temperature).ToString(CultureInfo.InvariantCulture)+"°C",font,
                    new Rectangle(r.Right-D(51),r.Y+D(72),D(45),D(20)),accent);
                string status=T("Baghdad","بغداد")+"  ·  "+(has?Conditions():weatherBusy?T("Updating weather","جارٍ تحديث الطقس"):T("Weather unavailable","الطقس غير متاح"));
                LeftText(g,status,small,new Rectangle(r.X+pad,r.Y+D(126),r.Width-2*pad,D(18)),sub);
                LeftText(g,"Open-Meteo",small,new Rectangle(r.X+pad,r.Y+D(146),D(82),D(17)),sub);
            }
            internal static int CalendarOffset(DateTime today,bool rtl)
            {
                int first=(int)new DateTime(today.Year,today.Month,1).DayOfWeek;
                return (first+(rtl?1:6))%7; // Saturday for Arabic, Monday for English.
            }
            void PaintCalendar(Graphics g,DateTime now,CultureInfo culture)
            {
                Rectangle r=widgetCard;PanelGlass(g,r,false);
                string month=now.ToString("MMMM yyyy",culture);
                Ink(g,T("CALENDAR","التقويم"),small,new Rectangle(r.X+D(13),r.Y+D(8),r.Width-D(26),D(18)),accent,false);
                Ink(g,month,font,new Rectangle(r.X+D(13),r.Y+D(26),r.Width-D(26),D(20)),ink,false);
                int span=(r.Width-D(16))/7,off=CalendarOffset(now,Lang.Rtl);
                string[] days=Lang.Rtl?new[]{"س","ح","ن","ث","ر","خ","ج"}:new[]{"M","T","W","T","F","S","S"};
                for(int i=0;i<7;i++)
                {
                    int x=r.Left+D(8)+(Lang.Rtl?6-i:i)*span;
                    Ink(g,days[i],small,new Rectangle(x,r.Top+D(49),span,D(15)),sub,true);
                }
                for(int day=1;day<=DateTime.DaysInMonth(now.Year,now.Month);day++)
                {
                    int slot=off+day-1,col=slot%7;
                    var cell=new Rectangle(r.Left+D(8)+(Lang.Rtl?6-col:col)*span,r.Top+D(68+15*(slot/7)),span,D(15));
                    if(day==now.Day)
                        using(var b=new SolidBrush(accent))g.FillEllipse(b,cell.Left+(span-D(16))/2,cell.Top,D(16),D(16));
                    Ink(g,day.ToString(CultureInfo.InvariantCulture),small,cell,day==now.Day?(dark?BackColor:Color.White):ink,true);
                }
            }
            void QuickGlyph(Graphics g,int index,Rectangle r)
            {
                if(index==3){GlyphPower(g,r);return;}
                var state=g.Save();g.TranslateTransform(r.Left+r.Width/2f,r.Top+r.Height/2f);g.ScaleTransform(scale,scale);
                using(var p=new Pen(accent,1.5f){StartCap=LineCap.Round,EndCap=LineCap.Round})
                {
                    if(index==0)
                        for(int i=0;i<4;i++)g.DrawRectangle(p,-7+i%2*8,-7+i/2*8,5,5);
                    else if(index==1)
                    {
                        g.DrawEllipse(p,-8,-8,16,16);g.DrawLine(p,0,-4,0,0);g.DrawLine(p,0,0,4,2);
                    }
                    else
                    {
                        for(int i=0;i<3;i++){int y=-6+i*6;g.DrawLine(p,-8,y,8,y);g.DrawEllipse(p,i==1?2:-4,y-1.5f,3,3);}
                    }
                }
                g.Restore(state);
            }
            void PaintDashboard(Graphics g)
            {
                var now=DateTime.Now;var culture=CultureInfo.GetCultureInfo(Lang.Rtl?"ar-IQ":"en-US");
                if(ContentClip.IntersectsWith(weatherCard))PaintWeather(g,now,culture);
                if(ContentClip.IntersectsWith(widgetCard))PaintCalendar(g,now,culture);
                if(ContentClip.IntersectsWith(appsCard))
                {
                    Ink(g,T("Open & frequently used","المفتوحة والأكثر استخداماً"),font,
                        new Rectangle(appsCard.X,appsCard.Top-D(18),appsCard.Width,D(18)),ink,false);
                    PanelGlass(g,appsCard,false);
                    if(!appsDivider.IsEmpty)
                        using(var p=new Pen(Color.FromArgb(90,186,217,245)))g.DrawLine(p,appsDivider.X,appsDivider.Top,appsDivider.X,appsDivider.Bottom);
                    if(tiles.Count==0)Ink(g,loaded?T("No open apps","لا توجد تطبيقات مفتوحة"):T("Loading apps…","جارٍ تحميل التطبيقات…"),small,appsCard,sub,true);
                }
                if(ContentClip.IntersectsWith(railCard))
                {
                    PanelGlass(g,railCard,false);
                    Ink(g,T("QUICK ACCESS","وصول سريع"),small,new Rectangle(railCard.X+D(14),railCard.Y+D(12),railCard.Width-D(28),D(23)),accent,false);
                    for(int i=0;i<quick.Length;i++)
                    {
                        Rectangle r=quick[i];Chip(g,r,selected==-10-i);
                        QuickGlyph(g,i,new Rectangle(Lang.Rtl?r.Right-D(30):r.Left+D(4),r.Y,D(26),r.Height));
                        Ink(g,QuickLabel(i),font,new Rectangle(r.X+D(Lang.Rtl?10:35),r.Y,r.Width-D(45),r.Height),ink,false);
                    }
                }
                foreach(CategoryCard card in cards)if(ContentClip.IntersectsWith(card.Bounds))PaintCategory(g,card);
            }

            void PaintCategory(Graphics g,CategoryCard card)
            {
                Rectangle r=card.Bounds;Group group=categories[card.Index];
                Rectangle body=new Rectangle(r.X,r.Y,r.Width,r.Height-D(27));
                using(var shape=Art.Round(body,D(12)))
                using(var tint=new LinearGradientBrush(body,Color.FromArgb(selected==-100-card.Index?93:40,155,205,255),
                    Color.FromArgb(selected==-100-card.Index?61:23,100,150,213),LinearGradientMode.Vertical))
                using(var p=new Pen(Color.FromArgb(selected==-100-card.Index?125:48,209,236,255),1))
                {g.FillPath(tint,shape);g.DrawPath(p,shape);}
                for(int i=0;i<Math.Min(4,group.Apps.Count);i++)
                {
                    int col=Lang.Rtl?1-i%2:i%2,row=i/2;
                    int cx=body.Left+(2*col+1)*body.Width/4,cy=body.Top+(2*row+1)*body.Height/4;
                    if(i==3&&group.Apps.Count>4)
                    {
                        for(int j=0;j<4&&j+3<group.Apps.Count;j++)
                        {
                            Bitmap mini;
                            if(!icons.TryGetValue(group.Apps[j+3].Id,out mini))mini=appFallback;
                            int x=cx-D(19)+(j%2)*D(20),y=cy-D(19)+(j/2)*D(20);
                            g.DrawImage(mini,new Rectangle(x,y,D(17),D(17)));
                        }
                    }
                    else
                    {
                        Bitmap icon;if(!icons.TryGetValue(group.Apps[i].Id,out icon))icon=appFallback;
                        g.DrawImage(icon,new Rectangle(cx-D(18),cy-D(18),D(36),D(36)));
                    }
                }
                Ink(g,group.Caption,small,new Rectangle(r.X,body.Bottom+D(4),r.Width,D(22)),ink,true);
            }
            void PaintItem(Graphics g,Tile tile,int index)
            {
                Rectangle b=tile.Bounds;
                if(selected==index)Chip(g,b,true);
                Bitmap icon;if(tile.App.Preview!=null)icon=tile.App.Preview;
                else if(!icons.TryGetValue(tile.App.Id,out icon))icon=appFallback;
                if(HomeView)
                {
                    int size=D(27),cx=b.Left+b.Width/2;
                    g.DrawImage(icon,new Rectangle(cx-size/2,b.Top+D(4),size,size));
                    if(tile.App.Window!=IntPtr.Zero)
                        using(var dot=new SolidBrush(accent))g.FillEllipse(dot,cx-D(2),b.Bottom-D(7),D(4),D(4));
                    return;
                }
                if(tile.Rec)
                {
                    int ix=Lang.Rtl?b.Right-D(41):b.Left+D(5);
                    g.DrawImage(icon,new Rectangle(ix,b.Top+D(8),D(32),D(32)));
                    int tx=Lang.Rtl?b.Left+D(3):b.Left+D(45),tw=b.Width-D(48);
                    Ink(g,tile.App.Caption,font,new Rectangle(tx,b.Top+D(3),tw,D(22)),ink,false);
                    Ink(g,tile.App.Hint??T("Suggested app","\u062a\u0637\u0628\u064a\u0642 \u0645\u0642\u062a\u0631\u062d"),small,
                        new Rectangle(tx,b.Top+D(25),tw,D(18)),sub,false);
                }
                else
                {
                    int sz=HomeView?D(34):D(28);
                    g.DrawImage(icon,new Rectangle(b.Left+(b.Width-sz)/2,b.Top+D(HomeView?12:6),sz,sz));
                    Ink(g,tile.App.Caption,small,new Rectangle(b.Left+D(3),b.Top+D(HomeView?47:39),b.Width-D(6),D(24)),ink,true);
                }
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);Graphics g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;g.InterpolationMode=InterpolationMode.HighQualityBicubic;
                Rectangle searchBox=new Rectangle(D(30),D(16),Width-D(60),D(42));
                using(var shape=Art.Round(searchBox,D(20)))using(var b=new SolidBrush(box))using(var p=new Pen(Color.FromArgb(80,169,219,255),1))
                {g.FillPath(b,shape);g.DrawPath(p,shape);}
                int searchX=Lang.Rtl?Width-D(53):D(43);
                using(var p=new Pen(accent,Math.Max(1f,1.6f*scale)))
                {g.DrawEllipse(p,searchX,D(29),D(12),D(12));g.DrawLine(p,searchX+D(9),D(39),searchX+D(15),D(45));}
                int side=Math.Max(D(27),Math.Min(D(62),(Width-D(440))/4)),inner=Width-2*side;
                GraphicsState clip=g.Save();
                g.SetClip(ContentClip);
                if(HomeView)
                {
                    PaintDashboard(g);
                }
                else
                {
                    string section=Searching?T("Search results","\u0646\u062a\u0627\u0626\u062c \u0627\u0644\u0628\u062d\u062b"):
                        mode==1&&groupIndex>=0&&groupIndex<categories.Count?categories[groupIndex].Caption:
                        mode==3?T("Recent files","الملفات الأخيرة"):T("All apps","\u0643\u0644 \u0627\u0644\u062a\u0637\u0628\u064a\u0642\u0627\u062a");
                    Ink(g,section,font,new Rectangle(side,D(82),inner,D(35)),ink,false);
                    if(!Searching){Chip(g,displayLink,selected==-6);Ink(g,T("Back","\u0631\u062c\u0648\u0639"),small,displayLink,sub,true);}
                }
                for(int i=0;i<tiles.Count;i++)if(ContentClip.IntersectsWith(tiles[i].Bounds))PaintItem(g,tiles[i],i);
                if(!HomeView&&tiles.Count==0)
                    Ink(g,!loaded?T("Loading apps...","\u062c\u0627\u0631\u064d \u062a\u062d\u0645\u064a\u0644 \u0627\u0644\u062a\u0637\u0628\u064a\u0642\u0627\u062a"):
                        T("No matching items","\u0644\u0627 \u062a\u0648\u062c\u062f \u0646\u062a\u0627\u0626\u062c"),font,new Rectangle(side,D(145),inner,D(40)),sub,true);
                g.Restore(clip);
                int footerTop=Height-D(60);
                using(var tint=new LinearGradientBrush(new Rectangle(0,footerTop,Width,D(60)),Color.FromArgb(92,99,148,198),Color.FromArgb(150,14,25,42),LinearGradientMode.Vertical))
                    g.FillRectangle(tint,0,footerTop,Width,D(60));
                using(var p=new Pen(Color.FromArgb(53,212,235,255)))g.DrawLine(p,D(5),footerTop,Width-D(5),footerTop);
                if(selected==-2)Chip(g,powerLink,true);
                if(selected==-3)Chip(g,accountLink,true);
                GlyphPower(g,powerLink);
                int circle=Lang.Rtl?accountLink.Right-D(33):accountLink.Left+D(4);
                var avatar=new Rectangle(circle,accountLink.Top+D(6),D(32),D(32));
                using(var b=new SolidBrush(Color.FromArgb(105,203,232,255)))g.FillEllipse(b,avatar);
                using(var b=new SolidBrush(ink)){g.FillEllipse(b,circle+D(12),avatar.Top+D(6),D(8),D(8));g.FillEllipse(b,circle+D(8),avatar.Top+D(16),D(16),D(10));}
                Rectangle who=Lang.Rtl?new Rectangle(accountLink.Left,accountLink.Y,accountLink.Width-D(42),accountLink.Height):
                    new Rectangle(accountLink.Left+D(42),accountLink.Y,accountLink.Width-D(42),accountLink.Height);
                Ink(g,T("Windows account","\u062d\u0633\u0627\u0628 \u0648\u064a\u0646\u062f\u0648\u0632"),small,who,ink,false);
                if(!HomeView&&LastPage>0)
                {
                    if(page>0)Chip(g,prev,selected==-4);
                    if(page<LastPage)Chip(g,next,selected==-5);
                    Ink(g,"\u2039",font,prev,page>0?accent:sub,true);
                    Ink(g,"\u203a",font,next,page<LastPage?accent:sub,true);
                    Ink(g,(page+1)+"/"+(LastPage+1),small,new Rectangle(prev.Right,prev.Top,next.Left-prev.Right,prev.Height),sub,true);
                }
                if(HomeView&&maxScroll>0)
                {
                    int x=Lang.Rtl?D(7):Width-D(8),y=D(69);
                    int travel=Math.Max(1,footerTop-y-D(50));int pos=y+(int)(travel*(scroll/(double)maxScroll));
                    using(var p=new Pen(Color.FromArgb(115,213,238,255),D(2)){StartCap=LineCap.Round,EndCap=LineCap.Round})g.DrawLine(p,x,pos,x,pos+D(40));
                }
                if(errorText.Length>0)Ink(g,errorText,small,new Rectangle(D(22),Height-D(84),Width-D(44),D(20)),accent,true);
            }
            protected override void Dispose(bool disposing)
            {
                if(disposing&&!disposed)
                {
                    disposed=true;motion.Dispose();outside.Dispose();glance.Dispose();tip.Dispose();powerMenu.Dispose();title.Dispose();font.Dispose();small.Dispose();clockFont.Dispose();
                    foreach(Entry e in openApps)if(e.Preview!=null)e.Preview.Dispose();
                    openApps.Clear();
                    if(backdrop!=null)backdrop.Dispose();appFallback.Dispose();
                    foreach(Bitmap b in icons.Values)b.Dispose();icons.Clear();
                }
                base.Dispose(disposing);
            }
        }
        internal sealed class QuickSettingsPopup : Form
        {
            readonly float scale;
            readonly bool dark, online;
            readonly Font h, label, small;
            readonly Color ink, secondary, accent;
            readonly WinTimer motion = new WinTimer { Interval = 15 };
            readonly Stopwatch clock = new Stopwatch();
            readonly WinTimer outside = new WinTimer { Interval = 40 };
            readonly List<SettingTile> tiles = new List<SettingTile>();
            readonly ToolTip tip = new ToolTip();
            SettingTile footer, bluetooth;
            Radios.Radio radio;
            Bitmap backdrop;
            Point rest;
            Rectangle anchor;
            bool accessPage, busy;
            int hotTile=-1, downTile=-1;
            int D(int px) { return (int)Math.Round(px * scale); }

            internal static string SettingsUri(int id, bool battery)
            {
                switch (id)
                {
                    case 0: return "ms-settings:bluetooth";
                    case 1: return "ms-settings:network-airplanemode";
                    case 2: return "ms-settings:easeofaccess-display";
                    case 3: return battery ? "ms-settings:batterysaver" : "ms-settings:powersleep";
                    case 5: return "ms-settings:nightlight";
                    case 6: return "ms-settings:network-status";
                    case 8: return "ms-settings:easeofaccess-closedcaptioning";
                    default: return null;
                }
            }
            public QuickSettingsPopup(float s, bool d, bool n)
            {
                scale=s; dark=d; online=n;
                FormBorderStyle=FormBorderStyle.None; ShowInTaskbar=false; StartPosition=FormStartPosition.Manual;
                TopMost=true; KeyPreview=true; AutoScaleMode=AutoScaleMode.None;
                SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer,true);
                Text="BatteryDock Quick Settings [6]"; AccessibleName=T("Quick settings","\u0627\u0644\u0625\u0639\u062f\u0627\u062f\u0627\u062a \u0627\u0644\u0633\u0631\u064a\u0639\u0629");
                ink=dark?Color.FromArgb(239,248,255):Color.FromArgb(18,37,61);
                secondary=dark?Color.FromArgb(161,188,217):Color.FromArgb(66,91,119);
                accent=dark?Color.FromArgb(132,206,255):Color.FromArgb(38,108,198);
                BackColor=dark?Color.FromArgb(19,30,49):Color.FromArgb(227,241,255);
                h=new Font("Segoe UI Semibold",D(18),GraphicsUnit.Pixel);
                label=new Font("Segoe UI Semibold",D(12),GraphicsUnit.Pixel);
                small=new Font("Segoe UI",D(10),GraphicsUnit.Pixel);
                ClientSize=new Size(D(420),D(272));
                using(var path=Art.Round(ClientRectangle,D(22))) Region=new Region(path);
                BuildTiles();
                outside.Tick+=delegate
                {
                    if(!Visible||busy)return;
                    short buttons=(short)(QuickMouseState(1)|QuickMouseState(2));
                    if((buttons&0x8000)!=0&&!Bounds.Contains(Cursor.Position)&&!anchor.Contains(Cursor.Position))Close();
                };
                motion.Tick+=delegate
                {
                    double t=Math.Min(1,clock.ElapsedMilliseconds/195.0);
                    double eased=1-Math.Pow(1-t,3);
                    Location=new Point(rest.X,rest.Y+(int)Math.Round(D(10)*(1-eased)));
                    Opacity=.12+.88*eased;
                    if(t>=1)motion.Stop();
                };
            }
            void AddTile(int icon,string name,string detail,Action action)
            {
                int i=tiles.Count, col=Lang.Rtl?2-(i%3):i%3;
                var b=new SettingTile(this,icon,name,detail,false);
                b.SetBounds(D(16+col*131),D(57+i/3*83),D(125),D(77));
                b.Click+=delegate{action();};
                tiles.Add(b);
                if(icon==0) bluetooth=b;
            }
            void BuildTiles()
            {
                tiles.Clear(); bluetooth=null; footer=null; hotTile=-1; downTile=-1;
                if(!accessPage)
                {
                    string setting=T("Settings \u2197","\u0625\u0639\u062f\u0627\u062f\u0627\u062a \u2197");
                    AddTile(0,T("Bluetooth","\u0628\u0644\u0648\u062a\u0648\u062b"),setting,ToggleBluetooth);
                    AddTile(1,T("Airplane mode","\u0648\u0636\u0639 \u0627\u0644\u0637\u064a\u0631\u0627\u0646"),setting,delegate{OpenSettings(1);});
                    AddTile(2,T("Accessibility","\u0625\u0645\u0643\u0627\u0646\u064a\u0629 \u0627\u0644\u0648\u0635\u0648\u0644"),T("Open tools","\u0641\u062a\u062d \u0627\u0644\u0623\u062f\u0648\u0627\u062a"),delegate{SetAccess(true);});
                    AddTile(3,T("Energy saver","\u062a\u0648\u0641\u064a\u0631 \u0627\u0644\u0637\u0627\u0642\u0629"),setting,delegate{OpenSettings(3);});
                    AddTile(4,T("Live captions","\u0627\u0644\u062a\u0633\u0645\u064a\u0627\u062a \u0627\u0644\u0645\u0628\u0627\u0634\u0631\u0629"),T("Launch","\u062a\u0634\u063a\u064a\u0644"),delegate{LaunchUtility("LiveCaptions.exe",8);});
                    AddTile(5,T("Night light","\u0627\u0644\u0625\u0636\u0627\u0621\u0629 \u0627\u0644\u0644\u064a\u0644\u064a\u0629"),setting,delegate{OpenSettings(5);});
                    footer=new SettingTile(this,6,T("Network settings","\u0625\u0639\u062f\u0627\u062f\u0627\u062a \u0627\u0644\u0634\u0628\u0643\u0629"),"",true);
                    footer.Click+=delegate{OpenSettings(6);};
                }
                else
                {
                    AddTile(9,T("Magnifier","\u0627\u0644\u0645\u0643\u0628\u0651\u0631\u0629"),T("Launch","\u062a\u0634\u063a\u064a\u0644"),delegate{LaunchUtility("Magnify.exe",2);});
                    AddTile(10,T("On-screen keyboard","\u0644\u0648\u062d\u0629 \u0645\u0641\u0627\u062a\u064a\u062d \u0627\u0644\u0634\u0627\u0634\u0629"),T("Launch","\u062a\u0634\u063a\u064a\u0644"),delegate{LaunchUtility("osk.exe",2);});
                    AddTile(4,T("Live captions","\u0627\u0644\u062a\u0633\u0645\u064a\u0627\u062a \u0627\u0644\u0645\u0628\u0627\u0634\u0631\u0629"),T("Launch","\u062a\u0634\u063a\u064a\u0644"),delegate{LaunchUtility("LiveCaptions.exe",8);});
                    footer=new SettingTile(this,2,T("Accessibility settings","\u0625\u0639\u062f\u0627\u062f\u0627\u062a \u0625\u0645\u0643\u0627\u0646\u064a\u0629 \u0627\u0644\u0648\u0635\u0648\u0644"),"",true);
                    footer.Click+=delegate{OpenSettings(2);};
                    var back=new SettingTile(this,7,T("Back","\u0631\u062c\u0648\u0639"),T("Quick settings","\u0627\u0644\u0625\u0639\u062f\u0627\u062f\u0627\u062a \u0627\u0644\u0633\u0631\u064a\u0639\u0629"),false);
                    back.SetBounds(D(Lang.Rtl?278:16),D(140),D(125),D(77)); back.Click+=delegate{SetAccess(false);};
                    tiles.Add(back);
                }
                footer.SetBounds(D(15),D(231),Width-D(30),D(29));
                Text=accessPage?"BatteryDock Quick Settings [access]":"BatteryDock Quick Settings [6]";
                RefreshBluetooth();
                Invalidate();
            }
            void SetAccess(bool yes)
            {
                accessPage=yes;
                SuspendLayout();
                try { BuildTiles(); if (tiles.Count > 0)hotTile=0; }
                finally { ResumeLayout(); }
            }
            internal void ShowAbove(Rectangle target)
            {
                anchor=target;
                rest=Bar.TrayPopupPosition(anchor,Size,Screen.FromRectangle(anchor).WorkingArea,D(7));
                if(backdrop!=null)backdrop.Dispose();
                backdrop=Glass.CaptureBackdrop(new Rectangle(rest,Size),scale,14,dark,IntPtr.Zero);
                bool animate=SystemInformation.IsMenuAnimationEnabled;
                Location=new Point(rest.X,rest.Y+(animate?D(10):0));
                Opacity=animate?.12:1;
                Show();Activate();outside.Start();
                if(animate){clock.Restart();motion.Start();}
                ReadBluetooth();
            }
            void ReadBluetooth()
            {
                try
                {
                    BDSound.WinRt.Then(Radios.Radio.GetRadiosAsync(), found => BDSound.SoundModule.Post(delegate
                    {
                        if(IsDisposed)return;
                        if(radio!=null)radio.StateChanged-=BluetoothChanged;
                        radio=null;
                        foreach(var item in found) if(item.Kind==Radios.RadioKind.Bluetooth){radio=item;break;}
                        if(radio!=null)radio.StateChanged+=BluetoothChanged;
                        RefreshBluetooth();
                    }), null);
                }
                catch(Exception){}
            }
            void BluetoothChanged(Radios.Radio sender,object args)
            {
                try { if(!IsDisposed && IsHandleCreated)BeginInvoke((Action)RefreshBluetooth); }
                catch(InvalidOperationException){}
            }
            void RefreshBluetooth()
            {
                if(bluetooth==null)return;
                string message=T("Settings \u2197","\u0625\u0639\u062f\u0627\u062f\u0627\u062a \u2197");
                bool enabled=false;
                try
                {
                    if(radio!=null)
                    {
                        enabled=radio.State==Radios.RadioState.On;
                        if(enabled)message=T("On \u00b7 toggle","\u0634\u063a\u0651\u0627\u0644 \u00b7 \u062a\u0628\u062f\u064a\u0644");
                        else if(radio.State==Radios.RadioState.Off)message=T("Off \u00b7 toggle","\u0645\u0637\u0641\u0623 \u00b7 \u062a\u0628\u062f\u064a\u0644");
                    }
                }
                catch(Exception){}
                if(busy)message=T("Changing...","\u062c\u0627\u0631\u064d \u0627\u0644\u062a\u0628\u062f\u064a\u0644...");
                bluetooth.SetState(message,enabled);
                Invalidate(bluetooth.Bounds);
            }
            void ToggleBluetooth()
            {
                if(busy)return;
                if(radio==null){OpenSettings(0);return;}
                var selected=radio;
                busy=true;RefreshBluetooth();
                try
                {
                    BDSound.WinRt.Then(Radios.Radio.RequestAccessAsync(), permission => BDSound.SoundModule.Post(delegate
                    {
                        if(IsDisposed)return;
                        if(permission!=Radios.RadioAccessStatus.Allowed ||
                           (selected.State!=Radios.RadioState.On && selected.State!=Radios.RadioState.Off))
                        { FinishBluetooth(false);return; }
                        try
                        {
                            var want=selected.State==Radios.RadioState.On?Radios.RadioState.Off:Radios.RadioState.On;
                            BDSound.WinRt.Then(selected.SetStateAsync(want),
                                result=>BDSound.SoundModule.Post(delegate{FinishBluetooth(result==Radios.RadioAccessStatus.Allowed);}),
                                error=>BDSound.SoundModule.Post(delegate{FinishBluetooth(false);}));
                        }
                        catch(Exception){FinishBluetooth(false);}
                    }), error=>BDSound.SoundModule.Post(delegate{FinishBluetooth(false);}));
                }
                catch(Exception){FinishBluetooth(false);}
            }
            void FinishBluetooth(bool applied)
            {
                busy=false;
                if(IsDisposed)return;
                RefreshBluetooth();
                if(!applied)OpenSettings(0);
            }
            void OpenSettings(int id)
            {
                bool battery=(SystemInformation.PowerStatus.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery)==0;
                string path=SettingsUri(id,battery);
                if(path==null)return;
                try{using(Process launch=Process.Start(new ProcessStartInfo(path){UseShellExecute=true})){}Close();}
                catch(Exception){tip.Show(T("Settings are unavailable","\u062a\u0639\u0630\u0651\u0631 \u0641\u062a\u062d \u0627\u0644\u0625\u0639\u062f\u0627\u062f\u0627\u062a"),this,D(20),D(232),2300);}
            }
            void LaunchUtility(string file,int fallback)
            {
                try
                {
                    string path=Path.Combine(Environment.SystemDirectory,file);
                    if(File.Exists(path))
                    {
                        using(Process launched=Process.Start(new ProcessStartInfo(path){UseShellExecute=true})){}
                        Close();return;
                    }
                }
                catch(Exception){}
                OpenSettings(fallback);
            }
            [DllImport("user32.dll",EntryPoint="GetAsyncKeyState")] static extern short QuickMouseState(int key);
            int ChoiceCount { get { return tiles.Count+(footer==null?0:1); } }
            SettingTile Choice(int i) { return i<0||i>=ChoiceCount?null:i<tiles.Count?tiles[i]:footer; }
            int HitChoice(Point p)
            {
                for(int i=0;i<ChoiceCount;i++)if(Choice(i).Bounds.Contains(p))return i;
                return -1;
            }
            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                int i=HitChoice(e.Location);
                if(i==hotTile)return;
                hotTile=i;Cursor=i<0?Cursors.Default:Cursors.Hand;
                tip.SetToolTip(this,i<0?"":Choice(i).AccessibleName);
                Invalidate();
            }
            protected override void OnMouseLeave(EventArgs e){base.OnMouseLeave(e);hotTile=-1;Invalidate();}
            protected override void OnMouseDown(MouseEventArgs e){base.OnMouseDown(e);if(e.Button==MouseButtons.Left)downTile=HitChoice(e.Location);}
            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                int i=HitChoice(e.Location), was=downTile;downTile=-1;
                if(e.Button==MouseButtons.Left && i>=0 && i==was)Choice(i).Act();
            }
            protected override bool ProcessCmdKey(ref Message m,Keys k)
            {
                if(k==Keys.Escape){if(accessPage)SetAccess(false);else Close();return true;}
                int n=ChoiceCount;
                if(n>0)
                {
                    if((k==Keys.Enter||k==Keys.Space)&&hotTile>=0&&hotTile<n){Choice(hotTile).Act();return true;}
                    int shift=k==Keys.Tab||k==Keys.Right?1:k==(Keys.Shift|Keys.Tab)||k==Keys.Left?-1:k==Keys.Down?3:k==Keys.Up?-3:0;
                    if(shift!=0){hotTile=hotTile<0?0:(hotTile+n+shift%n)%n;Invalidate();return true;}
                }
                return base.ProcessCmdKey(ref m,k);
            }
            protected override AccessibleObject CreateAccessibilityInstance(){return new QuickAccessible(this);}
            sealed class QuickAccessible : Control.ControlAccessibleObject
            {
                readonly QuickSettingsPopup popup;
                internal QuickAccessible(QuickSettingsPopup p):base(p){popup=p;}
                public override int GetChildCount(){return popup.ChoiceCount;}
                public override AccessibleObject GetChild(int index)
                {
                    var tile=popup.Choice(index);return tile==null?null:new TileAccessible(this,popup,tile);
                }
            }
            sealed class TileAccessible : AccessibleObject
            {
                readonly AccessibleObject root;
                readonly QuickSettingsPopup popup;
                readonly SettingTile tile;
                internal TileAccessible(AccessibleObject a,QuickSettingsPopup p,SettingTile t){root=a;popup=p;tile=t;}
                public override AccessibleObject Parent {get{return root;}}
                public override AccessibleRole Role {get{return AccessibleRole.PushButton;}}
                public override AccessibleStates State {get{return AccessibleStates.Focusable|AccessibleStates.Selectable;}}
                public override string Name {get{return tile.AccessibleName;}set{}}
                public override string DefaultAction {get{return "Press";}}
                public override Rectangle Bounds {get{return popup.RectangleToScreen(tile.Bounds);}}
                public override void DoDefaultAction()
                {
                    if(popup.IsDisposed||!popup.Visible)return;
                    if(popup.InvokeRequired)popup.BeginInvoke((Action)tile.Act);
                    else tile.Act();
                }
            }
            protected override void OnPaintBackground(PaintEventArgs e)
            {
                var g=e.Graphics;g.SmoothingMode=SmoothingMode.AntiAlias;
                if(backdrop!=null)g.DrawImage(backdrop,ClientRectangle);else g.Clear(BackColor);
                Rectangle rim=Rectangle.Inflate(ClientRectangle,-1,-1);
                using(var path=Art.Round(rim,D(21)))
                using(var tint=new LinearGradientBrush(rim,dark?Color.FromArgb(backdrop==null?207:122,36,54,82):Color.FromArgb(backdrop==null?220:118,247,253,255),
                    dark?Color.FromArgb(backdrop==null?236:166,11,20,36):Color.FromArgb(backdrop==null?234:156,194,217,242),LinearGradientMode.Vertical))
                using(var edge=new Pen(Color.FromArgb(dark?108:180,227,246,255),1))
                {g.FillPath(tint,path);g.DrawPath(edge,path);}
                using(var p=new Pen(Color.FromArgb(54,211,241,255),1))g.DrawLine(p,D(17),D(225),Width-D(17),D(225));
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                var f=TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix|TextFormatFlags.VerticalCenter|
                    (Lang.Rtl?TextFormatFlags.Right|TextFormatFlags.RightToLeft:TextFormatFlags.Left);
                string name=accessPage?T("Accessibility","\u0625\u0645\u0643\u0627\u0646\u064a\u0629 \u0627\u0644\u0648\u0635\u0648\u0644"):AccessibleName;
                TextRenderer.DrawText(e.Graphics,name,h,new Rectangle(D(17),D(13),Width-D(34),D(30)),ink,f);
                if(!accessPage)
                {
                    string state=online?T("Network available","\u0627\u0644\u0634\u0628\u0643\u0629 \u0645\u062a\u0627\u062d\u0629"):T("Network unavailable","\u0627\u0644\u0634\u0628\u0643\u0629 \u063a\u064a\u0631 \u0645\u062a\u0627\u062d\u0629");
                    TextRenderer.DrawText(e.Graphics,state,small,new Rectangle(D(19),D(39),Width-D(38),D(14)),secondary,f);
                }
                for(int i=0;i<ChoiceCount;i++)Choice(i).Paint(e.Graphics,i==hotTile);
            }
            protected override void Dispose(bool disposing)
            {
                if(disposing)
                {
                    if(radio!=null)radio.StateChanged-=BluetoothChanged;
                    outside.Dispose();motion.Dispose();tip.Dispose();h.Dispose();label.Dispose();small.Dispose();
                    if(backdrop!=null)backdrop.Dispose();
                }
                base.Dispose(disposing);
            }
            sealed class SettingTile
            {
                readonly QuickSettingsPopup host;
                readonly int icon;
                readonly bool slim;
                readonly string title;
                string detail;
                bool lit;
                internal Rectangle Bounds;
                internal EventHandler Click;
                internal string AccessibleName {get{return title+" "+detail;}}
                internal SettingTile(QuickSettingsPopup p,int i,string t,string d,bool shortTile)
                {host=p;icon=i;title=t;detail=d;slim=shortTile;}
                internal void SetBounds(int x,int y,int w,int h){Bounds=new Rectangle(x,y,w,h);}
                internal void SetState(string status,bool on){detail=status;lit=on;}
                internal void Act(){if(Click!=null)Click(this,EventArgs.Empty);}
                internal void Paint(Graphics g,bool over)
                {
                    g.SmoothingMode=SmoothingMode.AntiAlias;
                    Rectangle r=Rectangle.Inflate(Bounds,-1,-1);
                    int alpha=lit?104:over?79:host.dark?40:100;
                    using(var p=Art.Round(r,host.D(slim?10:14)))
                    using(var b=new LinearGradientBrush(r,Color.FromArgb(alpha,lit?81:144,lit?164:183,249),
                        Color.FromArgb(alpha/2,92,142,221),LinearGradientMode.Vertical))
                    using(var pen=new Pen(Color.FromArgb(lit?145:over?104:55,197,233,255),1))
                    {g.FillPath(b,p);g.DrawPath(pen,p);}
                    var f=TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix|TextFormatFlags.VerticalCenter|
                        (Lang.Rtl?TextFormatFlags.Right|TextFormatFlags.RightToLeft:TextFormatFlags.Left);
                    if(slim)
                    {
                        TextRenderer.DrawText(g,title,host.label,new Rectangle(Bounds.Left+host.D(10),Bounds.Top,Bounds.Width-host.D(20),Bounds.Height),host.ink,
                            TextFormatFlags.NoPrefix|TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
                        return;
                    }
                    int gx=Bounds.Left+(Lang.Rtl?Bounds.Width-host.D(34):host.D(13));
                    DrawIcon(g,icon,new Point(gx,Bounds.Top+host.D(11)),host.scale,lit||over?host.accent:host.ink);
                    TextRenderer.DrawText(g,title,host.label,new Rectangle(Bounds.Left+host.D(10),Bounds.Top+host.D(38),Bounds.Width-host.D(20),host.D(20)),host.ink,f);
                    TextRenderer.DrawText(g,detail,host.small,new Rectangle(Bounds.Left+host.D(10),Bounds.Top+host.D(57),Bounds.Width-host.D(20),host.D(14)),host.secondary,f);
                }
                static void DrawIcon(Graphics g,int id,Point at,float sc,Color color)
                {
                    GraphicsState gs=g.Save();
                    try
                    {
                        g.TranslateTransform(at.X,at.Y);g.ScaleTransform(sc,sc);
                        using(var p=new Pen(color,1.55f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round})
                        using(var b=new SolidBrush(color))
                        {
                            switch(id)
                            {
                                case 0: g.DrawLines(p,new[]{new PointF(10,1),new PointF(16,5),new PointF(5,15)});g.DrawLines(p,new[]{new PointF(5,5),new PointF(16,15),new PointF(10,19),new PointF(10,1)});break;
                                case 1: g.DrawLines(p,new[]{new PointF(10,2),new PointF(10,18)});g.DrawLines(p,new[]{new PointF(2,12),new PointF(10,7),new PointF(18,12)});g.DrawLines(p,new[]{new PointF(6,18),new PointF(10,15),new PointF(14,18)});break;
                                case 2: g.FillEllipse(b,8,1,4,4);g.DrawLine(p,3,7,17,7);g.DrawLine(p,10,7,10,12);g.DrawLines(p,new[]{new PointF(6,19),new PointF(10,12),new PointF(14,19)});break;
                                case 3: g.DrawRectangle(p,2,5,14,10);g.DrawLine(p,19,8,19,12);g.DrawLines(p,new[]{new PointF(9,6),new PointF(7,11),new PointF(12,10),new PointF(10,14)});break;
                                case 4: g.DrawRectangle(p,2,3,17,14);g.DrawArc(p,5,7,4,5,45,270);g.DrawArc(p,11,7,4,5,45,270);break;
                                case 5: g.DrawEllipse(p,6,6,8,8);for(int i=0;i<8;i++){double a=i*Math.PI/4;g.DrawLine(p,10+(float)Math.Cos(a)*6.7f,10+(float)Math.Sin(a)*6.7f,10+(float)Math.Cos(a)*9.4f,10+(float)Math.Sin(a)*9.4f);}break;
                                case 7: g.DrawLines(p,new[]{new PointF(10,4),new PointF(4,10),new PointF(10,16)});g.DrawLine(p,4,10,17,10);break;
                                case 9: g.DrawEllipse(p,2,2,11,11);g.DrawLine(p,11,11,18,18);g.DrawLine(p,5,7,10,7);g.DrawLine(p,7.5f,4.5f,7.5f,9.5f);break;
                                default: g.DrawRectangle(p,2,5,17,11);g.DrawLine(p,5,9,16,9);g.DrawLine(p,6,13,15,13);break;
                            }
                        }
                    }
                    finally{g.Restore(gs);}
                }
            }
        }
        sealed class VolumePopup : Form
        {
            readonly float scale;
            readonly bool dark;
            readonly BDSound.AudioManager audio;
            readonly Font titleFont, bodyFont, smallFont;
            readonly Color ink, faded, accent, track;
            readonly Panel appPane = new Panel();
            readonly Label outputLabel, masterPercent, empty;
            readonly PopupSlider master;
            readonly MuteControl masterMute;
            readonly Button advanced;
            readonly Dictionary<string, VolumeRow> rows = new Dictionary<string, VolumeRow>();
            readonly List<string> rowOrder = new List<string>();
            readonly Stopwatch entrance = new Stopwatch();
            readonly WinTimer motion = new WinTimer { Interval = 14 };
            readonly ToolTip hints = new ToolTip();
            BDSound.SessionWatcher watcher;
            Bitmap background;
            Rectangle anchor, workArea;
            Point rest;
            int totalRows;
            bool wired, startShow, rebuildPending, hasOutput;
            int D(int px) { return (int)Math.Round(px * scale); }
            sealed class VolumeRow
            {
                internal Panel Panel;
                internal PopupSlider Slider;
                internal Label Percent;
                internal MuteControl Mute;
                internal Bitmap Art;
            }
            static bool PaintAudioSurfaceBehind(Control child, PaintEventArgs e,
                Action<Control,PaintEventArgs> paintBackground, Action<Control,PaintEventArgs> paint)
            {
                Control parent = child.Parent;
                if (parent == null) return false;
                Rectangle clip = e.ClipRectangle; clip.Offset(child.Left, child.Top);
                GraphicsState state = e.Graphics.Save();
                try
                {
                    e.Graphics.TranslateTransform(-child.Left, -child.Top);
                    var parentArgs = new PaintEventArgs(e.Graphics, clip);
                    paintBackground(parent, parentArgs);
                    paint(parent, parentArgs);
                }
                finally { e.Graphics.Restore(state); }
                return true;
            }
            sealed class PopupSlider : BDSound.FlatSlider
            {
                protected override void OnPaintBackground(PaintEventArgs e)
                {
                    if (!PaintAudioSurfaceBehind(this,e,InvokePaintBackground,InvokePaint)) base.OnPaintBackground(e);
                }
                protected override void OnMouseCaptureChanged(EventArgs e)
                {
                    base.OnMouseCaptureChanged(e);
                    if (!Capture && IsDragging) base.OnMouseUp(new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0));
                }
            }
            sealed class MuteControl : Button
            {
                internal bool Muted;
                public MuteControl()
                {
                    FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
                    BackColor = Color.Transparent; Cursor = Cursors.Hand;
                    SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint |
                        ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
                }
                protected override void OnPaintBackground(PaintEventArgs e)
                {
                    if (!PaintAudioSurfaceBehind(this,e,InvokePaintBackground,InvokePaint)) base.OnPaintBackground(e);
                }
                protected override void OnPaint(PaintEventArgs e)
                {
                    Graphics g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    Rectangle frame = Rectangle.Inflate(ClientRectangle, -1, -1);
                    using (GraphicsPath path = Art.Round(frame, frame.Height / 2))
                    using (var b = new SolidBrush(Color.FromArgb(Focused || ClientRectangle.Contains(PointToClient(Cursor.Position)) ? 73 : 30, 118, 184, 255)))
                    using (var p = new Pen(Color.FromArgb(52, 188, 222, 255), 1))
                    { g.FillPath(b, path); g.DrawPath(p, path); }
                    var mark = new RectangleF(Width*0.24f,Height*0.24f,Width*0.52f,Height*0.52f);
                    BDSound.Draw.Glyph(g, Muted ? BDSound.Glyph.Muted : BDSound.Glyph.Speaker, mark,
                        !Enabled ? Color.FromArgb(95, ForeColor) : Muted ? Color.FromArgb(246, 110, 131) : ForeColor);
                }
                protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Invalidate(); }
                protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Invalidate(); }
            }
            internal VolumePopup(float s, bool d)
            {
                scale = s; dark = d; audio = BDSound.SoundModule.Audio;
                Text = "BatteryDock Quick Volume"; AccessibleName = T("Quick volume", "\u0627\u0644\u0635\u0648\u062a");
                FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false;
                TopMost = true; StartPosition = FormStartPosition.Manual; KeyPreview = true; AutoScaleMode = AutoScaleMode.None;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
                ink = dark ? Color.FromArgb(239,248,255) : Color.FromArgb(22,39,63);
                faded = dark ? Color.FromArgb(158,185,212) : Color.FromArgb(67,95,123);
                accent = dark ? Color.FromArgb(105,190,255) : Color.FromArgb(34,104,203);
                track = dark ? Color.FromArgb(67,88,113) : Color.FromArgb(161,183,207);
                BackColor = dark ? Color.FromArgb(19,29,47) : Color.FromArgb(234,244,254);
                titleFont = new Font("Segoe UI Semibold", D(17), GraphicsUnit.Pixel);
                bodyFont = new Font("Segoe UI Semibold", D(12), GraphicsUnit.Pixel);
                smallFont = new Font("Segoe UI", D(11), GraphicsUnit.Pixel);
                outputLabel = MakeLabel("", smallFont, faded, true);
                masterPercent = MakeLabel("-", bodyFont, ink, false);
                empty = MakeLabel("", smallFont, faded, true);
                master = MakeSlider();
                master.AccessibleName = T("Master volume", "\u0645\u0633\u062a\u0648\u0649 \u0635\u0648\u062a \u0627\u0644\u062c\u0647\u0627\u0632");
                master.ValueChanged += delegate { if (hasOutput && audio != null) { audio.SetMasterVolume(master.Value / 100f); masterPercent.Text = Math.Round(master.Value) + "%"; } };
                masterMute = MakeMute();
                masterMute.Click += delegate { if (hasOutput && audio != null) { audio.SetMasterMute(!audio.GetMasterMute()); RefreshMaster(false); } };
                advanced = new Button { Text = T("More audio settings  \u203a", "\u0625\u0639\u062f\u0627\u062f\u0627\u062a \u0627\u0644\u0635\u0648\u062a \u0627\u0644\u0645\u062a\u0642\u062f\u0645\u0629"), FlatStyle = FlatStyle.Flat,
                    Font = smallFont, ForeColor = faded, BackColor = Color.Transparent, Cursor = Cursors.Hand, TabStop = true };
                advanced.FlatAppearance.BorderSize = 0;
                advanced.FlatAppearance.MouseOverBackColor = Color.FromArgb(42,118,184,255);
                advanced.Click += delegate { Close(); BDSound.SoundModule.ShowPanel("Volume"); };
                appPane.AutoScroll = true; appPane.BackColor = Color.Transparent;
                Controls.AddRange(new Control[] { outputLabel, masterPercent, master, masterMute, appPane, empty, advanced });
                motion.Tick += delegate
                {
                    double t = Math.Min(1, entrance.ElapsedMilliseconds / 180.0);
                    double k = 1 - Math.Pow(1 - t, 3);
                    Location = new Point(rest.X, rest.Y + (int)Math.Round(D(9) * (1-k)));
                    Opacity = .12 + .88*k;
                    if (t >= 1) motion.Stop();
                };
            }
            Label MakeLabel(string text, Font f, Color color, bool logical)
            {
                return new Label { Text = text, Font = f, ForeColor = color, BackColor = Color.Transparent,
                    AutoEllipsis = true, AutoSize = false, UseMnemonic = false,
                    TextAlign = logical && Lang.Rtl ? ContentAlignment.MiddleRight : logical ? ContentAlignment.MiddleLeft : ContentAlignment.MiddleCenter };
            }
            PopupSlider MakeSlider()
            {
                return new PopupSlider { TrackColor = track, FillColor = accent, ThumbColor = dark ? Color.WhiteSmoke : Color.White,
                    BackColor = Color.Transparent, Step = 1, Thin = true, AccessibleRole = AccessibleRole.Slider };
            }
            MuteControl MakeMute()
            {
                var b = new MuteControl { ForeColor = ink };
                SetMuteState(b, false);
                return b;
            }
            void SetMuteState(MuteControl button, bool muted)
            {
                button.Muted = muted;
                button.AccessibleName = muted ? T("Unmute", "\u0625\u0644\u063a\u0627\u0621 \u0627\u0644\u0643\u062a\u0645") : T("Mute", "\u0643\u062a\u0645");
                hints.SetToolTip(button, button.AccessibleName);
                button.Invalidate();
            }
            internal void ShowAbove(Rectangle near)
            {
                anchor = near; workArea = Screen.FromRectangle(anchor).WorkingArea;
                startShow = true;
                if (audio != null)
                {
                    audio.MasterVolumeChanged += AudioLevelChanged;
                    audio.DefaultDeviceChanged += AudioDeviceChanged;
                    audio.DevicesChanged += AudioDevicesChanged;
                    wired = true;
                }
                RefreshMaster(true);
                StartSessions();
                Compose(true);
                Opacity = SystemInformation.IsMenuAnimationEnabled ? .12 : 1;
                Show();
                Activate();
                startShow = false;
                if (SystemInformation.IsMenuAnimationEnabled)
                {
                    entrance.Restart();
                    motion.Start();
                }
            }
            void Compose(bool capture)
            {
                if (workArea.IsEmpty) return;
                int maxRows = Math.Max(1, Math.Min(4, (workArea.Height - D(205)) / Math.Max(1,D(53))));
                int shown = Math.Min(maxRows,totalRows);
                int width = D(360);
                int listHeight = shown == 0 ? D(44) : D(53) * shown;
                int height = D(160) + listHeight + D(37);
                bool sizeChanged = ClientSize.Width != width || ClientSize.Height != height;
                ClientSize = new Size(width,height);
                rest = Bar.TrayPopupPosition(anchor,Size,workArea,D(7));
                if (!motion.Enabled) Location = new Point(rest.X, rest.Y + (capture && SystemInformation.IsMenuAnimationEnabled ? D(9) : 0));
                if (sizeChanged || capture)
                {
                    using (var corner = Art.Round(ClientRectangle,D(21)))
                    {
                        Region old = Region; Region = new Region(corner); if (old != null) old.Dispose();
                    }
                    if (background != null) { background.Dispose(); background = null; }
                    if (capture) background = Glass.CaptureBackdrop(new Rectangle(rest,Size),scale,13,dark,IntPtr.Zero);
                }
                outputLabel.SetBounds(D(23),D(67),width-D(46),D(18));
                masterMute.SetBounds(Lang.Rtl ? width-D(52) : D(22),D(89),D(29),D(29));
                master.SetBounds(D(55),D(94),width-D(111),D(22));
                masterPercent.SetBounds(Lang.Rtl ? D(15) : width-D(56),D(91),D(42),D(26));
                appPane.SetBounds(D(15),D(155),width-D(30),listHeight);
                empty.SetBounds(D(23),D(155),width-D(46),D(38));
                advanced.SetBounds(D(14),height-D(35),width-D(28),D(26));
                appPane.Visible = shown != 0;
                empty.Visible = shown == 0;
                empty.Text = T("No apps on this output", "\u0644\u0627 \u062a\u0648\u062c\u062f \u062a\u0637\u0628\u064a\u0642\u0627\u062a \u0635\u0648\u062a\u064a\u0629 \u0646\u0634\u0637\u0629");
                Invalidate();
            }
            void RefreshMaster(bool device)
            {
                float v = audio == null ? -1 : audio.GetMasterVolume();
                hasOutput = v >= 0;
                master.Enabled = masterMute.Enabled = hasOutput;
                if (!master.IsDragging) master.Value = hasOutput ? (float)Math.Round(v*100) : 0;
                if (!master.IsDragging) masterPercent.Text = hasOutput ? Math.Round(v*100) + "%" : "-";
                SetMuteState(masterMute, audio != null && hasOutput && audio.GetMasterMute());
                if (device)
                {
                    var current = audio == null ? null : audio.GetDefault(false);
                    outputLabel.Text = current == null ? T("No output device", "\u0644\u0627 \u064a\u0648\u062c\u062f \u062c\u0647\u0627\u0632 \u0625\u062e\u0631\u0627\u062c") : current.Name;
                    hints.SetToolTip(outputLabel, outputLabel.Text);
                }
            }
            void AudioLevelChanged(object sender, EventArgs e) { if (!IsDisposed) RefreshMaster(false); }
            void AudioDevicesChanged(object sender, EventArgs e) { if (!IsDisposed) RefreshMaster(true); }
            void AudioDeviceChanged(object sender, EventArgs e)
            {
                if (IsDisposed) return;
                RefreshMaster(true);
                if (watcher != null) { watcher.Dispose(); watcher = null; }
                StartSessions();
            }
            void StartSessions()
            {
                if (audio == null) return;
                watcher = new BDSound.SessionWatcher();
                watcher.ListChanged += delegate { UpdateSessionList(); };
                watcher.VolumesChanged += delegate { RefreshRows(); };
                try { watcher.Start(audio); }
                catch (Exception) { watcher.Dispose(); watcher = null; }
                UpdateSessionList();
            }
            static string KeyOf(BDSound.AppSession a)
            {
                return !string.IsNullOrWhiteSpace(a.GroupKey) ? a.GroupKey : "#" + a.Pid.ToString(CultureInfo.InvariantCulture);
            }
            List<BDSound.AppSession> FindGroup(string key)
            {
                var result = new List<BDSound.AppSession>();
                if (watcher != null)
                    foreach (var a in watcher.Sessions) if (a.HasVolumeControl && KeyOf(a) == key) result.Add(a);
                return result;
            }
            void UpdateSessionList()
            {
                if (IsDisposed) return;
                if (rows.Count > 0)
                    foreach (var row in rows.Values)
                        if (row.Slider.IsDragging) { rebuildPending = true; return; }
                rebuildPending = false;
                var groups = new Dictionary<string,BDSound.AppSession>();
                var fresh = new List<string>();
                if (watcher != null)
                    foreach (var a in watcher.Sessions)
                    {
                        if (!a.HasVolumeControl || a.State == 2) continue;
                        string key = KeyOf(a);
                        if (groups.ContainsKey(key)) continue;
                        groups.Add(key,a); fresh.Add(key);
                    }
                if (fresh.Count == rowOrder.Count && string.Join("|",fresh.ToArray()) == string.Join("|",rowOrder.ToArray()))
                { RefreshRows(); return; }
                appPane.SuspendLayout();
                try
                {
                    ClearRows();
                    totalRows = fresh.Count;
                    int w = D(330) - SystemInformation.VerticalScrollBarWidth - D(3);
                    for (int i = 0; i < fresh.Count; i++)
                    {
                        string key = fresh[i];
                        var a = groups[key];
                        var row = new VolumeRow();
                        row.Panel = new Panel { BackColor = Color.Transparent };
                        row.Panel.SetBounds(0,i*D(53),w,D(49));
                        row.Panel.Paint += delegate(object sender, PaintEventArgs e)
                        {
                            Rectangle frame = Rectangle.Inflate(row.Panel.ClientRectangle,-1,-1);
                            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                            using (var path = Art.Round(frame,D(11)))
                            using (var b = new SolidBrush(Color.FromArgb(dark ? 33 : 140,155,194,237))) e.Graphics.FillPath(b,path);
                        };
                        string label = a.IsSystem ? T("System sounds", "\u0623\u0635\u0648\u0627\u062a \u0627\u0644\u0646\u0638\u0627\u0645") : a.DisplayName;
                        if (string.IsNullOrWhiteSpace(label)) label = a.ProcessName;
                        var name = MakeLabel(label,bodyFont,ink,true);
                        name.SetBounds(D(42),D(2),w-D(84),D(19));
                        row.Art = BDSound.Draw.IconBitmap(a.ExePath,D(24));
                        if (row.Art == null) row.Art = SystemIcons.Application.ToBitmap();
                        var picture = new PictureBox { Image = row.Art, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
                        picture.SetBounds(Lang.Rtl ? w-D(35) : D(9),D(11),D(24),D(24));
                        row.Percent = MakeLabel("",smallFont,faded,false);
                        row.Percent.SetBounds(Lang.Rtl ? D(4) : w-D(44),D(23),D(40),D(22));
                        row.Mute = MakeMute();
                        row.Mute.SetBounds(Lang.Rtl ? w-D(66) : D(41),D(21),D(25),D(25));
                        row.Mute.Click += delegate
                        {
                            var group = FindGroup(key);
                            if (group.Count == 0) return;
                            bool mute = !group[0].GetMute();
                            foreach (var session in group) session.SetMute(mute);
                            RefreshRows();
                        };
                        row.Slider = MakeSlider();
                        row.Slider.AccessibleName = label;
                        row.Slider.SetBounds(Lang.Rtl ? D(46) : D(68),D(24),w-D(113),D(20));
                        row.Slider.ValueChanged += delegate
                        {
                            foreach (var session in FindGroup(key)) session.SetVolume(row.Slider.Value / 100f);
                            row.Percent.Text = Math.Round(row.Slider.Value) + "%";
                        };
                        row.Slider.DragEnded += delegate { if (rebuildPending && IsHandleCreated) BeginInvoke((Action)UpdateSessionList); };
                        row.Panel.Controls.AddRange(new Control[] { picture, name, row.Mute, row.Slider, row.Percent });
                        appPane.Controls.Add(row.Panel);
                        rows.Add(key,row); rowOrder.Add(key);
                    }
                    appPane.AutoScrollMinSize = new Size(0,totalRows*D(53));
                }
                finally { appPane.ResumeLayout(); }
                Text = "BatteryDock Quick Volume [" + totalRows.ToString(CultureInfo.InvariantCulture) + "]";
                Compose(false);
                RefreshRows();
            }
            void RefreshRows()
            {
                if (IsDisposed) return;
                foreach (string key in rowOrder)
                {
                    VolumeRow r = rows[key]; var group = FindGroup(key);
                    if (group.Count == 0) continue;
                    if (!r.Slider.IsDragging)
                    {
                        r.Slider.Value = (float)Math.Round(group[0].GetVolume()*100);
                        r.Percent.Text = Math.Round(r.Slider.Value) + "%";
                    }
                    SetMuteState(r.Mute,group[0].GetMute());
                }
            }
            void ClearRows()
            {
                foreach (var row in rows.Values)
                {
                    row.Panel.Dispose();
                    if (row.Art != null) row.Art.Dispose();
                }
                rows.Clear(); rowOrder.Clear();
            }
            protected override void OnPaintBackground(PaintEventArgs e)
            {
                Graphics g=e.Graphics; g.SmoothingMode=SmoothingMode.AntiAlias;
                if (background != null) g.DrawImage(background,ClientRectangle);
                else g.Clear(BackColor);
                Rectangle rim=Rectangle.Inflate(ClientRectangle,-1,-1);
                if(rim.Width<2||rim.Height<2)return;
                using(var glass=Art.Round(rim,D(20)))
                using(var tint=new LinearGradientBrush(rim,dark?Color.FromArgb(background==null?201:129,34,51,78):Color.FromArgb(background==null?220:120,251,253,255),
                    dark?Color.FromArgb(background==null?232:177,12,21,38):Color.FromArgb(background==null?236:161,201,223,248),LinearGradientMode.Vertical))
                using(var wire=new Pen(Color.FromArgb(dark?108:181,225,245,255),1))
                {g.FillPath(tint,glass);g.DrawPath(wire,glass);}
                var card=new Rectangle(D(14),D(49),Width-D(28),D(77));
                using(var bowl=Art.Round(card,D(14)))
                using(var fill=new LinearGradientBrush(card,Color.FromArgb(dark?58:127,137,196,255),Color.FromArgb(dark?18:44,150,198,249),LinearGradientMode.Vertical))
                using(var edge=new Pen(Color.FromArgb(65,176,221,255),1))
                {g.FillPath(fill,bowl);g.DrawPath(edge,bowl);}
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                TextFormatFlags flow = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                    (Lang.Rtl ? TextFormatFlags.Right | TextFormatFlags.RightToLeft : TextFormatFlags.Left);
                TextRenderer.DrawText(e.Graphics,T("Quick volume", "\u0627\u0644\u0635\u0648\u062a"),titleFont,new Rectangle(D(19),D(10),Width-D(38),D(30)),ink,flow);
                TextRenderer.DrawText(e.Graphics,T("Output device", "\u062c\u0647\u0627\u0632 \u0627\u0644\u0625\u062e\u0631\u0627\u062c"),smallFont,new Rectangle(D(23),D(53),Width-D(46),D(16)),accent,flow);
                TextRenderer.DrawText(e.Graphics,T("App volume", "\u0635\u0648\u062a \u0627\u0644\u062a\u0637\u0628\u064a\u0642\u0627\u062a"),bodyFont,new Rectangle(D(19),D(130),Width-D(38),D(22)),ink,flow);
            }
            protected override void OnDeactivate(EventArgs e)
            {
                base.OnDeactivate(e);
                if (!startShow && Visible && !anchor.Contains(Cursor.Position)) Close();
            }
            protected override bool ProcessCmdKey(ref Message m,Keys k)
            {
                if (k==Keys.Escape){Close();return true;}
                return base.ProcessCmdKey(ref m,k);
            }
            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    if (wired && audio != null)
                    {
                        audio.MasterVolumeChanged -= AudioLevelChanged;
                        audio.DefaultDeviceChanged -= AudioDeviceChanged;
                        audio.DevicesChanged -= AudioDevicesChanged;
                        wired = false;
                    }
                    if (watcher != null) { watcher.Dispose(); watcher=null; }
                    motion.Dispose(); hints.Dispose(); ClearRows();
                    if(background!=null){background.Dispose();background=null;}
                    titleFont.Dispose(); bodyFont.Dispose(); smallFont.Dispose();
                }
                base.Dispose(disposing);
            }
        }
        sealed class MicAppsPopup : Form
        {
            readonly float sc;
            readonly bool dark;
            readonly Action onChanged;
            readonly Font fTitle, fText, fSmall;
            readonly List<BDSound.SoundModule.MicAppInfo> apps;
            readonly List<Bitmap> icons = new List<Bitmap>();
            Bitmap backdrop;
            int hoverIdx = -1; // -2 = mute-all pill, 0..n-1 = app rows
            bool sysMuted;

            public MicAppsPopup(float scale, bool dark, Action onChanged)
            {
                this.sc = scale; this.dark = dark; this.onChanged = onChanged;
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                TopMost = true;
                KeyPreview = true;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                fTitle = new Font("Segoe UI Semibold", 13f * sc, GraphicsUnit.Pixel);
                fText = new Font("Segoe UI Semibold", 12.5f * sc, GraphicsUnit.Pixel);
                fSmall = new Font("Segoe UI", 11f * sc, GraphicsUnit.Pixel);
                apps = BDSound.SoundModule.GetMicApps();
                sysMuted = BDSound.SoundModule.IsSystemMicMuted();
                foreach (BDSound.SoundModule.MicAppInfo a in apps)
                {
                    Bitmap bmp = null;
                    if (!string.IsNullOrEmpty(a.ExePath) && System.IO.File.Exists(a.ExePath))
                    {
                        try { using (Icon ic = Icon.ExtractAssociatedIcon(a.ExePath)) if (ic != null) bmp = ic.ToBitmap(); }
                        catch (Exception) { }
                    }
                    icons.Add(bmp);
                }
                int rowH = D(48), headH = D(44), pad = D(10);
                int h = headH + (apps.Count == 0 ? D(48) : apps.Count * (rowH + D(4))) + pad;
                ClientSize = new Size(D(296), Math.Min(D(420), h));
            }

            int D(float v) { return (int)Math.Round(v * sc); }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.ClassStyle |= 0x20000;
                    cp.ExStyle |= Native.WS_EX_TOOLWINDOW;
                    return cp;
                }
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                Native.RoundCorners(Handle);
            }

            public void ShowAbove(Rectangle anchor)
            {
                Rectangle wa = Screen.FromRectangle(anchor).WorkingArea;
                int m = D(8);
                int x = anchor.Left + anchor.Width / 2 - Width / 2;
                int y = anchor.Top - Height - D(10);
                if (y < wa.Top + m) y = anchor.Bottom + D(10);
                x = Math.Max(wa.Left + m, Math.Min(wa.Right - Width - m, x));
                y = Math.Max(wa.Top + m, Math.Min(wa.Bottom - Height - m, y));
                Location = new Point(x, y);
                if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
                backdrop = Glass.CaptureBackdrop(new Rectangle(Location, Size), sc, 22, dark, IntPtr.Zero);
                Show();
                Activate();
            }

            Rectangle MuteAllRect() { return new Rectangle(Lang.Rtl ? D(12) : Width - D(96), D(10), D(84), D(24)); }
            Rectangle RowRect(int i) { return new Rectangle(D(10), D(44) + i * (D(48) + D(4)), Width - D(20), D(48)); }

            int HitTest(Point pt)
            {
                if (MuteAllRect().Contains(pt)) return -2;
                for (int i = 0; i < apps.Count; i++) if (RowRect(i).Contains(pt)) return i;
                return -1;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                int h = HitTest(e.Location);
                if (h != hoverIdx) { hoverIdx = h; Invalidate(); }
                Cursor = h != -1 ? Cursors.Hand : Cursors.Default;
            }

            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hoverIdx = -1; Invalidate(); }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (e.Button != MouseButtons.Left) return;
                int h = HitTest(e.Location);
                if (h == -2)
                {
                    sysMuted = BDSound.SoundModule.ToggleSystemMicMute();
                    if (onChanged != null) onChanged();
                    Invalidate();
                }
                else if (h >= 0 && h < apps.Count)
                {
                    BDSound.SoundModule.MicAppInfo a = apps[h];
                    a.Muted = !a.Muted;
                    BDSound.SoundModule.SetMicAppMute(a.Pid, a.Muted);
                    Invalidate();
                }
            }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                Glass.PaintControlBackdrop(e.Graphics, this, backdrop, this, dark);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                bool rtl = Lang.Rtl;
                Color ink = Glass.Ink(dark);
                Color sub = dark ? Color.FromArgb(185, 225, 232, 242) : Color.FromArgb(185, 50, 56, 68);
                using (GraphicsPath op = Art.Round(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), D(12)))
                using (var pen = new Pen(Color.FromArgb(dark ? 70 : 200, 255, 255, 255), 1f))
                    g.DrawPath(pen, op);
                string title = CustomTaskbar.T("Microphone apps", "تطبيقات الميكروفون");
                TextRenderer.DrawText(g, title, fTitle, new Rectangle(rtl ? D(104) : D(14), D(8), Width - D(118), D(28)), ink,
                    TextFormatFlags.VerticalCenter | (rtl ? TextFormatFlags.Right : TextFormatFlags.Left) | TextFormatFlags.NoPrefix);
                Rectangle mar = MuteAllRect();
                using (GraphicsPath mp = Art.Round(mar, mar.Height / 2f))
                {
                    Color fill = sysMuted ? Color.FromArgb(180, 239, 68, 68) : Color.FromArgb(dark ? (hoverIdx == -2 ? 55 : 28) : (hoverIdx == -2 ? 195 : 145), 255, 255, 255);
                    using (var b = new SolidBrush(fill)) g.FillPath(b, mp);
                    using (var pen = new Pen(Color.FromArgb(sysMuted ? 170 : (dark ? 75 : 210), 255, 255, 255), 1f)) g.DrawPath(pen, mp);
                }
                TextRenderer.DrawText(g, sysMuted ? CustomTaskbar.T("Unmute all", "إلغاء الكتم") : CustomTaskbar.T("Mute all", "كتم الكل"), fSmall, mar,
                    sysMuted ? Color.White : ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

                if (apps.Count == 0)
                {
                    TextRenderer.DrawText(g, CustomTaskbar.T("No apps using the microphone", "لا توجد برامج تستخدم الميكروفون"), fSmall,
                        new Rectangle(D(14), D(44), Width - D(28), D(42)), sub,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    return;
                }
                for (int i = 0; i < apps.Count; i++)
                {
                    BDSound.SoundModule.MicAppInfo a = apps[i];
                    Rectangle rr = RowRect(i);
                    Glass.PaintCard(g, new RectangleF(rr.X + 0.5f, rr.Y + 0.5f, rr.Width - 1f, rr.Height - 1f), D(12), dark, sc, hoverIdx == i, false);
                    int ix = rtl ? rr.Right - D(36) : rr.Left + D(10);
                    var ir = new Rectangle(ix, rr.Top + D(11), D(26), D(26));
                    if (icons[i] != null) g.DrawImage(icons[i], ir);
                    else using (var pen = new Pen(sub, 1.4f * sc)) g.DrawEllipse(pen, ir);
                    int pillW = D(68);
                    var badge = new Rectangle(rtl ? rr.Left + D(10) : rr.Right - pillW - D(10), rr.Top + D(12), pillW, D(24));
                    using (GraphicsPath bp = Art.Round(badge, badge.Height / 2f))
                    {
                        Color bc = a.Muted ? Color.FromArgb(185, 239, 68, 68) : Color.FromArgb(165, 34, 197, 94);
                        using (var b = new SolidBrush(bc)) g.FillPath(b, bp);
                        using (var pen = new Pen(Color.FromArgb(155, Color.White), 1f)) g.DrawPath(pen, bp);
                    }
                    TextRenderer.DrawText(g, a.Muted ? CustomTaskbar.T("Muted", "مكتوم") : CustomTaskbar.T("Active", "نشط"), fSmall, badge, Color.White,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    int tx = rtl ? badge.Right + D(8) : ir.Right + D(10);
                    int tw = rtl ? ir.Left - D(8) - tx : badge.Left - D(8) - tx;
                    TextRenderer.DrawText(g, a.Name ?? "App", fText, new Rectangle(tx, rr.Top + D(7), Math.Max(10, tw), D(20)), ink,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | (rtl ? TextFormatFlags.Right : TextFormatFlags.Left));
                    TextRenderer.DrawText(g, a.Active ? CustomTaskbar.T("Using mic", "يستخدم المايك") : CustomTaskbar.T("Idle", "متاح"), fSmall,
                        new Rectangle(tx, rr.Top + D(26), Math.Max(10, tw), D(16)), sub,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | (rtl ? TextFormatFlags.Right : TextFormatFlags.Left));
                }
            }

            protected override void OnDeactivate(EventArgs e)
            {
                base.OnDeactivate(e);
                if (!IsDisposed) BeginInvoke((Action)delegate { if (!IsDisposed) Close(); });
            }

            protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
            {
                if (keyData == Keys.Escape) { Close(); return true; }
                return base.ProcessCmdKey(ref msg, keyData);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
                    foreach (Bitmap b in icons) if (b != null) b.Dispose();
                    icons.Clear();
                    fTitle.Dispose(); fText.Dispose(); fSmall.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        internal static class Api
        {
            internal delegate bool EnumProc(IntPtr w, IntPtr l);
            [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumProc proc, IntPtr data);
            [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr w);
            [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr w);
            [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr w);
            [DllImport("user32.dll")] internal static extern bool ShowWindow(IntPtr w, int cmd);
            [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr w);
            [StructLayout(LayoutKind.Sequential)]
            internal struct GUITHREADINFO { public int cbSize, flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public Native.RECT rcCaret; }
            [DllImport("user32.dll")] internal static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);
            [DllImport("user32.dll")] internal static extern IntPtr GetKeyboardLayout(uint idThread);
            [DllImport("user32.dll")] internal static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
            [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode)] internal static extern IntPtr FindChild(IntPtr parent, IntPtr after, string cls, string win);
            [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr w, uint cmd);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetWindowText(IntPtr w, StringBuilder text, int max);
            [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] static extern IntPtr ClassIcon64(IntPtr w, int index);
            [DllImport("user32.dll", EntryPoint = "GetClassLongW")] static extern uint ClassIcon32(IntPtr w, int index);
            [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr w, int attr, out int value, int size);
            internal static bool IsShellBar(IntPtr w) { string c = Native.ClassName(w); return c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd"; }
            internal static List<IntPtr> ShellBars() { var result = new List<IntPtr>(); EnumWindows(delegate(IntPtr w, IntPtr l) { if (IsShellBar(w)) result.Add(w); return true; }, IntPtr.Zero); return result; }
            internal static bool IsAppWindow(IntPtr w)
            {
                if (!IsWindowVisible(w) || IsShellBar(w)) return false;
                uint pid; Native.GetWindowThreadProcessId(w, out pid); if (pid == Native.GetCurrentProcessId()) return false;
                int ex = Native.GetWindowLong(w, Native.GWL_EXSTYLE);
                if ((ex & Native.WS_EX_TOOLWINDOW) != 0 || (GetWindow(w, 4) != IntPtr.Zero && (ex & 0x40000) == 0)) return false;
                int cloaked; if (DwmGetWindowAttribute(w, 14, out cloaked, 4) == 0 && cloaked != 0) return false;
                string cls = Native.ClassName(w); return cls != "Progman" && cls != "WorkerW";
            }
            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, out IntPtr icon, out uint id, uint count, uint flags);
            [DllImport("user32.dll")] internal static extern bool DestroyIcon(IntPtr icon);
            internal static Bitmap LargeIcon(string path)
            {
                string file = System.IO.Path.GetFileName(path).ToLowerInvariant();
                if (file == "codex.exe" || file == "applicationframehost.exe" || file == "explorer.exe" || file == "rundll32.exe") return null;
                IntPtr icon; uint id;
                if (PrivateExtractIcons(path, 0, 128, 128, out icon, out id, 1, 0) != 1 || icon == IntPtr.Zero) return null;
                try { using (Icon borrowed = Icon.FromHandle(icon)) return borrowed.ToBitmap(); }
                finally { DestroyIcon(icon); }
            }
            internal static Bitmap WindowIcon(IntPtr hwnd)
            {
                IntPtr icon;
                Native.SendMessageTimeout(hwnd, 0x7F, new IntPtr(1), IntPtr.Zero, 2, 80, out icon);
                if (icon == IntPtr.Zero) icon = IntPtr.Size == 8 ? ClassIcon64(hwnd, -14) : new IntPtr(unchecked((int)ClassIcon32(hwnd, -14)));
                if (icon == IntPtr.Zero)
                {
                    Native.SendMessageTimeout(hwnd, 0x7F, new IntPtr(2), IntPtr.Zero, 2, 80, out icon);
                    if (icon == IntPtr.Zero) icon = IntPtr.Size == 8 ? ClassIcon64(hwnd, -34) : new IntPtr(unchecked((int)ClassIcon32(hwnd, -34)));
                }
                if (icon == IntPtr.Zero)
                {
                    // Some packaged and Chromium windows only expose the executable's icon.
                    try
                    {
                        uint pid;
                        Native.GetWindowThreadProcessId(hwnd, out pid);
                        using (Process app = Process.GetProcessById((int)pid))
                        using (Icon fileIcon = Icon.ExtractAssociatedIcon(app.MainModule.FileName))
                            return fileIcon == null ? null : fileIcon.ToBitmap();
                    }
                    catch (Exception) { return null; }
                }
                try { using (Icon borrowed = Icon.FromHandle(icon)) return borrowed.ToBitmap(); } catch (Exception) { return null; }
            }
        }
        public static int Preview(string path)
        {
            int old = Lang.Mode;
            try
            {
                var devices = new List<Dev> {
                    new Dev { Key = "phone", Kind = Kind.Phone, Level = 45, Connected = true },
                    new Dev { Key = "mouse", Kind = Kind.Mouse, Level = 100, Connected = true }
                };
                var track = new BDSound.MediaItem { Title = "Sienna", Artist = "The Marías", CanNext = true, CanPrev = true,
                    Status = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing };
                using (var output = new Bitmap(1100, 288))
                using (Graphics g = Graphics.FromImage(output))
                {
                    g.Clear(Color.FromArgb(12, 21, 31));
                    for (int i = 0; i < 4; i++)
                    {
                        bool dark = i < 2;
                        Lang.Mode = i % 2 == 0 ? 1 : 2;
                        BDSound.L.Arabic = Lang.Arabic;
                        var settings = new Settings { CustomTaskbar = true, Theme = dark ? 1 : 2 };
                        using (var preview = new Bar(null, 1))
                        using (Bitmap battery = Widget.RenderPill(settings, devices, 1, 48))
                        using (Bitmap player = BDSound.SoundModule.PreviewDockPlayer(i % 2 == 0 ? track : null, 48, dark))
                        {
                            preview.Sample = true;
                            preview.PreviewLight = !dark;
                            // The preview is a close-up of a centered dock on a 2560 px display.
                            preview.Bounds = FloatingBounds(new Rectangle((output.Width - 2560) / 2, 22 + i * 72, 2560, 48), 1);
                            preview.RefreshTrayState();
                            preview.AddSample("Browser", SystemIcons.Application.ToBitmap());
                            preview.AddSample("Files", SystemIcons.WinLogo.ToBitmap());
                            preview.AddSample("Editor", SystemIcons.Information.ToBitmap());
                            preview.Reserved = battery.Width;
                            preview.MediaWidth = player.Width;
                            using (var image = preview.RenderFrame()) g.DrawImageUnscaled(image, preview.Left, preview.Top);
                            g.DrawImageUnscaled(battery, preview.Left + preview.BatteryX, preview.Top + (preview.Height - battery.Height) / 2);
                            g.DrawImageUnscaled(player, preview.Left + preview.MediaX, preview.Top + (preview.Height - player.Height) / 2);
                        }
                    }
                    output.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                }
                return 0;
            }
            finally { Lang.Mode = old; BDSound.L.Arabic = Lang.Arabic; }
        }
    }
}