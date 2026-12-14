// ============================================================================
// BatteryDock.cs - ultra-light taskbar battery widget for Windows 10/11
//
// Original implementation, single source file, no dependencies beyond the
// .NET Framework 4.x that ships with Windows. Build with build.bat.
//
// Runtime design:
//  * Event driven. One 60 s poll timer; extra scans are triggered (debounced)
//    by WM_DEVICECHANGE, Bluetooth radio events and power events.
//  * Scans run on a thread-pool thread, the UI thread only renders.
//  * Attack Shark X3: one background thread per receiver status collection
//    waits on a pending overlapped ReadFile (no polling) and asks for a
//    rescan only when the level or the asleep state changes (X3Monitor).
//  * Rendering = one 32-bit DIB pushed with UpdateLayeredWindow, only when
//    something changed. Blink/effect timers run only while active.
//  * BelowNormal priority + EcoQoS; Idle priority while a fullscreen game runs.
//  * Hidden and non-topmost while a fullscreen game is active ("Games only":
//    Direct3D exclusive / presentation mode, or a fullscreen window whose
//    process is not on the non-game list; also "Any app" / "Never").
//  * Working set trimmed after every scan.
//  * UI in English or Arabic (RTL); this file is saved as UTF-8 with BOM.
//  * Hardware access is read-only: SetupAPI property reads, HID caps, plain
//    GET of standard battery usages, passive input-report reads (GENERIC_READ).
//    Nothing is ever written to a device (no output or feature reports).
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using WinTimer = System.Windows.Forms.Timer;

[assembly: AssemblyTitle("BatteryDock")]
[assembly: AssemblyDescription("BatteryDock - taskbar battery widget")]
[assembly: AssemblyProduct("BatteryDock")]
[assembly: AssemblyCopyright("BatteryDock")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace BatteryDock
{
    // ------------------------------------------------------------------------
    // Program entry
    // ------------------------------------------------------------------------
    internal static class Program
    {
        public const string Version = "1.0";
        const string MutexName = @"Local\BatteryDock.SingleInstance.5E1A9C";

        [STAThread]
        static int Main(string[] args)
        {
            string a0 = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            SetDpiAwareness();
            for (int i = 0; i < args.Length; i++) // test switch: simulated foreground process name for the fullscreen classifier
            {
                string a = args[i];
                if (a.StartsWith("--fs-sim=", StringComparison.OrdinalIgnoreCase)) Fullscreen.SimulatedProcess = a.Substring(9);
                else if (string.Equals(a, "--fs-sim", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) Fullscreen.SimulatedProcess = args[++i];
            }

            if (a0 == "--diag" || a0 == "/diag")
            {
                bool noInstance = Array.IndexOf(args, "--no-instance") > 0;
                string outPath = args.Length > 1 && args[1] != "--no-instance" ? args[1] : Path.Combine(AppDir(), "BatteryDock-diag.txt");
                return Diag.Run(outPath, !noInstance);
            }
            if (a0 == "--preview" || a0 == "/preview")
            {
                string outPath = args.Length > 1 ? args[1] : Path.Combine(AppDir(), "BatteryDock-preview.png");
                return Diag.Preview(outPath);
            }
            if (a0 == "--taskbar-guard" || a0 == "--taskbar-preview")
            {
                Type custom = typeof(Program).Assembly.GetType("BatteryDock.CustomTaskbar");
                MethodInfo method = custom == null ? null : custom.GetMethod(a0 == "--taskbar-guard" ? "RunGuard" : "Preview", BindingFlags.Static | BindingFlags.Public);
                if (method == null) return 2;
                object argument = a0 == "--taskbar-guard" ? (object)args : (object)(args.Length > 1 ? args[1] : Path.Combine(AppDir(), "taskbar-preview.png"));
                return (int)method.Invoke(null, new object[] { argument });
            }
            if (a0 == "--island-preview") // collapsed + expanded Island to a PNG (combined build only)
            {
                Type island = typeof(Program).Assembly.GetType("BatteryDock.Island");
                MethodInfo mi = island == null ? null : island.GetMethod("Preview", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (mi == null) return 2;
                string outPath = args.Length > 1 ? args[1] : Path.Combine(AppDir(), "Island-preview.png");
                return (int)mi.Invoke(null, new object[] { outPath });
            }

            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    // Already running: forward the request and leave.
                    IntPtr h = Native.FindWindow(null, Widget.WindowTitle);
                    if (h != IntPtr.Zero)
                    {
                        uint pid;
                        Native.GetWindowThreadProcessId(h, out pid);
                        Native.AllowSetForegroundWindow(pid); // lets the running instance bring its panel to the front
                        Native.PostMessage(h, a0 == "--exit" ? Widget.WM_APP_EXIT : Widget.WM_APP_SHOWPANEL, IntPtr.Zero, IntPtr.Zero);
                    }
                    return 0;
                }
                if (a0 == "--exit") return 0;

                Native.SetPriority(ProcessPriorityClass.BelowNormal);
                Native.SetEcoQoS(true);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                Settings s = Settings.Load();
                if (Array.IndexOf(args, "--custom-taskbar") >= 0) { s.CustomTaskbar = true; s.Save(); }
                Lang.Mode = s.Language;
                using (var w = new Widget(s, a0 == "--panel"))
                    Application.Run(w);
                s.Save();
                GC.KeepAlive(mutex);
            }
            return 0;
        }

        public static string AppDir()
        {
            return Path.GetDirectoryName(Application.ExecutablePath);
        }

        static void SetDpiAwareness()
        {
            try { if (Native.SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } // per-monitor v2
            catch (EntryPointNotFoundException) { }
            try { Native.SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        }
    }

    // ------------------------------------------------------------------------
    // Win32 interop (window, GDI, shell, power)
    // ------------------------------------------------------------------------
    internal static class Native
    {
        public const int WS_POPUP = unchecked((int)0x80000000);
        public const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80,
                         WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
        public const int GWL_EXSTYLE = -20;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1), HWND_NOTOPMOST = new IntPtr(-2);
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int CX, CY; public SIZE(int x, int y) { CX = x; CY = y; } }
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left, Top, Right, Bottom;
            public Rectangle ToRect() { return Rectangle.FromLTRB(Left, Top, Right, Bottom); }
            public static RECT From(Rectangle r) { var x = new RECT(); x.Left = r.Left; x.Top = r.Top; x.Right = r.Right; x.Bottom = r.Bottom; return x; }
        }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight; public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }
        [StructLayout(LayoutKind.Sequential)] public struct APPBARDATA { public int cbSize; public IntPtr hWnd; public int uCallbackMessage, uEdge; public RECT rc; public IntPtr lParam; }
        [StructLayout(LayoutKind.Sequential)] public struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
        [StructLayout(LayoutKind.Sequential)] public struct PROCESS_POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }
        [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public int dwFlags; }
        [StructLayout(LayoutKind.Sequential)] public struct DEV_BROADCAST_DEVICEINTERFACE { public int Size, DeviceType, Reserved; public Guid ClassGuid; public short Name; }
        [StructLayout(LayoutKind.Sequential)] public struct DEV_BROADCAST_HANDLE { public int Size, DeviceType, Reserved; public IntPtr Handle, DevNotify; public Guid EventGuid; public int NameOffset; public byte Data; }
        [StructLayout(LayoutKind.Sequential)] public struct BLUETOOTH_FIND_RADIO_PARAMS { public int dwSize; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct PROCESSENTRY32W
        {
            public uint dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int idx);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int idx, int val);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr hdcDst, ref POINT dst, ref SIZE size, IntPtr hdcSrc, ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromRect(ref RECT r, uint flags);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr h);
        [DllImport("user32.dll")] public static extern bool RegisterShellHookWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool DeregisterShellHookWindow(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int RegisterWindowMessage(string s);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern IntPtr SendMessageTimeout(IntPtr h, int msg, IntPtr w, IntPtr l, int flags, int timeoutMs, out IntPtr result);
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(uint pid);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern short GetKeyState(int vk);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll", EntryPoint = "RegisterDeviceNotificationW")] public static extern IntPtr RegisterDeviceNotificationIface(IntPtr h, ref DEV_BROADCAST_DEVICEINTERFACE f, int flags);
        [DllImport("user32.dll", EntryPoint = "RegisterDeviceNotificationW")] public static extern IntPtr RegisterDeviceNotificationHandle(IntPtr h, ref DEV_BROADCAST_HANDLE f, int flags);
        [DllImport("user32.dll")] public static extern bool UnregisterDeviceNotification(IntPtr h);
        [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);
        [DllImport("shell32.dll")] public static extern int SHQueryUserNotificationState(out int state);
        [DllImport("shell32.dll")] public static extern IntPtr SHAppBarMessage(int msg, ref APPBARDATA d);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("kernel32.dll")] public static extern bool SetProcessWorkingSetSize(IntPtr p, IntPtr min, IntPtr max);
        [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);
        [DllImport("kernel32.dll")] public static extern bool SetProcessInformation(IntPtr p, int cls, ref PROCESS_POWER_THROTTLING_STATE info, int size);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentProcessId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetPrivateProfileString(string sec, string key, string def, StringBuilder sb, int n, string file);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int GetPrivateProfileSection(string sec, [In, Out] char[] buf, int n, string file);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool WritePrivateProfileString(string sec, string key, string val, string file);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] public static extern int SetWindowTheme(IntPtr h, string app, string idList);
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] public static extern bool PlaySound(string name, IntPtr mod, uint flags);
        [DllImport("BluetoothApis.dll", SetLastError = true)] public static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS p, out IntPtr radio);
        [DllImport("BluetoothApis.dll")] public static extern bool BluetoothFindRadioClose(IntPtr f);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] public static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] public static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32W e);

        public static void SetPriority(ProcessPriorityClass c)
        {
            try { using (Process p = Process.GetCurrentProcess()) if (p.PriorityClass != c) p.PriorityClass = c; }
            catch (Exception) { }
        }

        // EcoQoS ("efficiency mode"): lets Windows run this process on efficient cores at low clocks.
        public static void SetEcoQoS(bool on)
        {
            try
            {
                var st = new PROCESS_POWER_THROTTLING_STATE();
                st.Version = 1; st.ControlMask = 1; st.StateMask = on ? 1u : 0u;
                SetProcessInformation(GetCurrentProcess(), 4, ref st, Marshal.SizeOf(typeof(PROCESS_POWER_THROTTLING_STATE)));
            }
            catch (EntryPointNotFoundException) { }
        }

        public static void TrimWorkingSet()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }

        public static string ClassName(IntPtr h)
        {
            var sb = new StringBuilder(128);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        public static void RoundCorners(IntPtr h)
        {
            try { int pref = 2; DwmSetWindowAttribute(h, 33, ref pref, 4); } catch (Exception) { }
        }
    }

    // ------------------------------------------------------------------------
    // Settings (INI file next to the exe, %APPDATA%\BatteryDock if not writable)
    // ------------------------------------------------------------------------
    internal sealed class Settings
    {
        const string Sec = "BatteryDock";
        public string File;

        // General
        public int Position;            // 0 next to Start, 1 taskbar left edge, 2 next to tray, 3 custom
        public string MonitorName;      // "" = primary, else Screen.DeviceName
        public int CustomX, CustomY;
        public bool AlwaysOnTop, HideOnHover, Interactive, LockPosition;
        public int Threshold;
        public bool WinNotify, NotifyLow, NotifyConnect, NotifyFull, BlinkLow, ShowDisconnected, TrayIcon;
        public bool LowSound;           // Windows warning sound with the low-battery alert
        public bool HideNoBattery;      // taskbar skips devices without a battery reading
        public int FsMode;              // hide in fullscreen: 0 games only, 1 any fullscreen app, 2 never
        public string NonGame;          // ';' separated process names never treated as games (Games only)
        public int Language;            // 0 automatic, 1 English, 2 Arabic
        public bool CustomTaskbar;
        public bool Island;             // top-centre Island panel (Island.cs, combined build only)
        public int IslandBlur;          // backdrop blur radius, in logical pixels at 96 DPI
        public int IslandOpacity;       // dark glass tint opacity, 0 transparent .. 100 opaque
        // Design
        public int Theme;               // 0 match Windows, 1 dark, 2 light
        public int Style;               // 0 frame, 1 frameless, 2 capsules, 3 neon, 4 liquid glass
        public int Elements;            // 0 both, 1 percent, 2 icon
        public int Layout;              // 0 one row, 1 2x2 grid
        public int Orientation;         // 0 horizontal, 1 vertical
        public int Opacity;             // background opacity 0..100
        public int IconStyle;           // 0 color, 1 mono, 2 outline
        public int IconSize;            // 0 small, 1 medium, 2 large
        public int Effect;              // 0 none, 1 flash, 2 fade
        public bool Sound;
        public Color High, Med, Low;
        public int MediumBelow;
        public string Hidden;           // ';' separated device keys hidden from the widget
        public string Order;            // ';' separated device keys in the user's order (unknown devices go after)
        public Dictionary<string, string> Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Phone battery over the home network (PhoneSync)
        public bool PhoneSyncEnabled;   // off by default: no port is open while off
        public int PhoneSyncPort;
        public string PhoneSyncToken;   // secret; never written to diagnostics
        public string PhoneDeviceName;  // the paired phone's name, its row gets the network reading
        public string PhoneDeviceKey;   // remembered key of that row (e.g. bt:001122334455) for Bluetooth-off times
        public int PhoneLastLevel;      // last network reading, kept across restarts
        public long PhoneLastUtc;

        public Settings() { Defaults(); }

        public void Defaults()
        {
            Position = 0; MonitorName = ""; CustomX = int.MinValue; CustomY = int.MinValue;
            AlwaysOnTop = true; HideOnHover = false; Interactive = true; LockPosition = false;
            TrayIcon = true; Threshold = 20; WinNotify = true; NotifyLow = true; NotifyConnect = true; NotifyFull = false;
            BlinkLow = true; ShowDisconnected = false;
            LowSound = false; HideNoBattery = false; FsMode = 0; NonGame = Fullscreen.DefaultNonGame; Language = 0;
            Island = true; CustomTaskbar = false;
            IslandBlur = 3; IslandOpacity = 50;
            Theme = 0; Style = 4; Elements = 0; Layout = 0; Orientation = 0; Opacity = 82; // Liquid Glass capsules by default
            IconStyle = 0; IconSize = 1; Effect = 2; Sound = false;
            High = Color.FromArgb(0x3C, 0xC8, 0x7A); Med = Color.FromArgb(0xF2, 0xB1, 0x34); Low = Color.FromArgb(0xF0, 0x4E, 0x4E);
            MediumBelow = 50;
            Hidden = "hid:25A7:FA17";
            Order = "";
            PhoneSyncEnabled = false;
            PhoneSyncPort = PhoneSync.DefaultPort;
            PhoneSyncToken = "";
            PhoneDeviceName = "";       // none: matched by key, else a "Phone" row
            PhoneDeviceKey = "";
            PhoneLastLevel = -1;
            PhoneLastUtc = 0;
        }

        // 32 symbols (no 0/o/1/l), so every random byte maps without bias and the token is easy to type on a phone.
        const string TokenAlphabet = "abcdefghijkmnpqrstuvwxyz23456789";

        /// <summary>20 random symbols = 100 bits (RNGCryptoServiceProvider).</summary>
        public static string GeneratePhoneToken()
        {
            byte[] b = new byte[20];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            var sb = new StringBuilder(b.Length);
            foreach (byte x in b) sb.Append(TokenAlphabet[x & 31]);
            return sb.ToString();
        }

        public void EnsurePhoneToken()
        {
            if (PhoneSync.NormalizeToken(PhoneSyncToken).Length < 16) PhoneSyncToken = GeneratePhoneToken();
        }

        /// <summary>The token in groups of four for reading it off the screen ("k7mq x2pa ...").</summary>
        public static string GroupToken(string t)
        {
            string n = PhoneSync.NormalizeToken(t);
            var sb = new StringBuilder();
            for (int i = 0; i < n.Length; i++) { if (i > 0 && i % 4 == 0) sb.Append(' '); sb.Append(n[i]); }
            return sb.ToString();
        }

        public Color LevelColor(int level)
        {
            if (level <= Threshold) return Low;
            if (level < MediumBelow) return Med;
            return High;
        }

        public bool IsHidden(string key)
        {
            return (";" + Hidden + ";").IndexOf(";" + key + ";", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public void SetHidden(string key, bool hide)
        {
            var parts = new List<string>();
            foreach (string p in Hidden.Split(';'))
                if (p.Length > 0 && !string.Equals(p, key, StringComparison.OrdinalIgnoreCase)) parts.Add(p);
            if (hide) parts.Add(key);
            Hidden = string.Join(";", parts.ToArray());
        }

        List<string> OrderKeys()
        {
            var keys = new List<string>();
            foreach (string p in (Order ?? "").Split(';'))
                if (p.Length > 0 && keys.FindIndex(k => string.Equals(k, p, StringComparison.OrdinalIgnoreCase)) < 0) keys.Add(p);
            return keys;
        }

        /// <summary>The devices in the user's order; devices not in it keep their given order, after the ordered ones.</summary>
        public List<Dev> Ordered(List<Dev> list)
        {
            List<string> keys = OrderKeys();
            var idx = new List<KeyValuePair<int, int>>(); // (rank, original index)
            for (int i = 0; i < list.Count; i++)
            {
                string key = list[i].Key;
                int r = keys.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                idx.Add(new KeyValuePair<int, int>(r < 0 ? int.MaxValue : r, i));
            }
            idx.Sort((a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Value.CompareTo(b.Value));
            var res = new List<Dev>();
            foreach (var kv in idx) res.Add(list[kv.Value]);
            return res;
        }

        /// <summary>Swaps a device with its neighbour (delta -1 up, +1 down) in the shown order; keys of absent devices keep their place.</summary>
        public bool Move(string key, int delta, List<Dev> shown)
        {
            List<Dev> cur = Ordered(shown);
            int i = cur.FindIndex(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase)), j = i + delta;
            if (i < 0 || j < 0 || j >= cur.Count) return false;
            List<string> keys = OrderKeys();
            foreach (Dev x in cur)
                if (keys.FindIndex(k => string.Equals(k, x.Key, StringComparison.OrdinalIgnoreCase)) < 0) keys.Add(x.Key);
            int a = keys.FindIndex(k => string.Equals(k, cur[i].Key, StringComparison.OrdinalIgnoreCase));
            int b = keys.FindIndex(k => string.Equals(k, cur[j].Key, StringComparison.OrdinalIgnoreCase));
            string t = keys[a]; keys[a] = keys[b]; keys[b] = t;
            Order = string.Join(";", keys.ToArray());
            return true;
        }

        public static Settings Load()
        {
            var s = new Settings();
            s.File = ResolvePath();
            s.Read();
            return s;
        }

        static string ResolvePath()
        {
            string p = Path.Combine(Program.AppDir(), "BatteryDock.ini");
            if (EnsureFile(p)) return p;
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BatteryDock");
            try { Directory.CreateDirectory(dir); } catch (Exception) { }
            p = Path.Combine(dir, "BatteryDock.ini");
            EnsureFile(p);
            return p;
        }

        static bool EnsureFile(string p)
        {
            try
            {
                if (!System.IO.File.Exists(p))
                    System.IO.File.WriteAllText(p, "; BatteryDock settings (delete this file to reset)\r\n", Encoding.Unicode);
                using (new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) { }
                return true;
            }
            catch (Exception) { return false; }
        }

        string Get(string k)
        {
            var sb = new StringBuilder(2048);
            Native.GetPrivateProfileString(Sec, k, "", sb, sb.Capacity, File);
            return sb.ToString().Trim();
        }
        int GetI(string k, int d, int min, int max)
        {
            int v;
            if (!int.TryParse(Get(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return d;
            return Math.Max(min, Math.Min(max, v));
        }
        bool GetB(string k, bool d) { string v = Get(k); return v == "1" ? true : (v == "0" ? false : d); }
        Color GetC(string k, Color d)
        {
            string v = Get(k).TrimStart('#'); int x;
            if (v.Length == 6 && int.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out x))
                return Color.FromArgb(255, (x >> 16) & 255, (x >> 8) & 255, x & 255);
            return d;
        }

        void Read()
        {
            var d = new Settings();
            Position = GetI("Position", d.Position, 0, 3);
            MonitorName = Get("Monitor");
            CustomX = GetI("CustomX", d.CustomX, int.MinValue, 1000000);
            CustomY = GetI("CustomY", d.CustomY, int.MinValue, 1000000);
            AlwaysOnTop = GetB("AlwaysOnTop", d.AlwaysOnTop);
            HideOnHover = GetB("HideOnHover", d.HideOnHover);
            Interactive = GetB("Interactive", d.Interactive);
            LockPosition = GetB("LockPosition", d.LockPosition);
            Threshold = GetI("AlertThreshold", d.Threshold, 0, 99);
            WinNotify = GetB("WindowsNotifications", d.WinNotify);
            TrayIcon = GetB("TrayIcon", d.TrayIcon);
            NotifyLow = GetB("NotifyLowBattery", d.NotifyLow);
            NotifyConnect = GetB("NotifyConnect", d.NotifyConnect);
            NotifyFull = GetB("NotifyFullyCharged", d.NotifyFull);
            BlinkLow = GetB("BlinkOnLow", d.BlinkLow);
            ShowDisconnected = GetB("ShowDisconnected", d.ShowDisconnected);
            LowSound = GetB("LowBatterySound", d.LowSound);
            HideNoBattery = GetB("HideNoBattery", d.HideNoBattery);
            FsMode = GetI("HideInFullscreen", d.FsMode, 0, 2);
            string ng = Get("NonGameApps");
            NonGame = ng.Length > 0 ? (ng == "-" ? "" : ng) : d.NonGame;
            Language = GetI("Language", d.Language, 0, 2);
            Island = GetB("Island", d.Island);
            IslandBlur = GetI("IslandBlur", d.IslandBlur, 0, 12);
            IslandOpacity = GetI("IslandOpacity", d.IslandOpacity, 0, 100);
            CustomTaskbar = GetB("CustomTaskbar", d.CustomTaskbar);
            Theme = GetI("Theme", d.Theme, 0, 2);
            Style = GetI("Style", d.Style, 0, 4);
            Elements = GetI("Elements", d.Elements, 0, 2);
            Layout = GetI("Layout", d.Layout, 0, 1);
            Orientation = GetI("Orientation", d.Orientation, 0, 1);
            Opacity = GetI("BackgroundOpacity", d.Opacity, 0, 100);
            IconStyle = GetI("IconStyle", d.IconStyle, 0, 2);
            IconSize = GetI("IconSize", d.IconSize, 0, 2);
            Effect = GetI("ConnectEffect", d.Effect, 0, 2);
            Sound = GetB("ConnectSound", d.Sound);
            High = GetC("ColorHigh", d.High);
            Med = GetC("ColorMedium", d.Med);
            Low = GetC("ColorLow", d.Low);
            MediumBelow = GetI("MediumBelow", d.MediumBelow, 1, 100);
            string h = Get("HiddenDevices");
            Hidden = h.Length > 0 ? (h == "-" ? "" : h) : d.Hidden;
            Order = Get("DeviceOrder");
            PhoneSyncEnabled = GetB("PhoneSyncEnabled", d.PhoneSyncEnabled);
            PhoneSyncPort = GetI("PhoneSyncPort", d.PhoneSyncPort, 1024, 65535);
            PhoneSyncToken = Get("PhoneSyncToken");
            string pdn = Get("PhoneDeviceName");
            PhoneDeviceName = pdn.Length > 0 ? (pdn == "-" ? "" : pdn) : d.PhoneDeviceName;
            PhoneDeviceKey = Get("PhoneDeviceKey");
            PhoneLastLevel = GetI("PhoneLastLevel", -1, -1, 100);
            long pUtc;
            if (long.TryParse(Get("PhoneLastUtc"), NumberStyles.Integer, CultureInfo.InvariantCulture, out pUtc) && pUtc > 0)
                PhoneLastUtc = pUtc;
            else
                PhoneLastUtc = 0;
            if (PhoneLastLevel < 0 || PhoneLastUtc <= 0) { PhoneLastLevel = -1; PhoneLastUtc = 0; }

            Names.Clear();
            char[] buf = new char[16384];
            int n = Native.GetPrivateProfileSection("Names", buf, buf.Length, File);
            if (n > 0)
                foreach (string line in new string(buf, 0, n).Split('\0'))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0 && eq < line.Length - 1) Names[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
        }

        // Only values that differ from the defaults are written (a key equal to its default is removed),
        // so the INI stays small and improved defaults still apply to existing installs.
        void Put(string k, string v, string def) { Native.WritePrivateProfileString(Sec, k, v == def ? null : v, File); }
        void Put(string k, int v, int def) { Put(k, v.ToString(CultureInfo.InvariantCulture), def.ToString(CultureInfo.InvariantCulture)); }
        void Put(string k, bool v, bool def) { Put(k, v ? "1" : "0", def ? "1" : "0"); }
        void Put(string k, Color c, Color def) { Put(k, Hex(c), Hex(def)); }
        static string Hex(Color c) { return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2"); }

        public void Save()
        {
            if (File == null) return;
            var d = new Settings();
            try
            {
                Put("Position", Position, d.Position); Put("Monitor", MonitorName ?? "", d.MonitorName);
                // The custom spot is only kept while "Custom" is the position (no stale CustomX/CustomY keys).
                Put("CustomX", Position == 3 ? CustomX : d.CustomX, d.CustomX); Put("CustomY", Position == 3 ? CustomY : d.CustomY, d.CustomY);
                Put("LowBatterySound", LowSound, d.LowSound); Put("HideNoBattery", HideNoBattery, d.HideNoBattery);
                Put("HideInFullscreen", FsMode, d.FsMode);
                Put("NonGameApps", string.IsNullOrEmpty(NonGame) ? "-" : NonGame, d.NonGame);
                Put("Language", Language, d.Language);
                Put("Island", Island, d.Island);
                Put("IslandBlur", IslandBlur, d.IslandBlur); Put("IslandOpacity", IslandOpacity, d.IslandOpacity);
                Put("CustomTaskbar", CustomTaskbar, d.CustomTaskbar);
                Put("AlwaysOnTop", AlwaysOnTop, d.AlwaysOnTop); Put("HideOnHover", HideOnHover, d.HideOnHover); Put("Interactive", Interactive, d.Interactive); Put("LockPosition", LockPosition, d.LockPosition);
                Put("TrayIcon", TrayIcon, d.TrayIcon); Put("AlertThreshold", Threshold, d.Threshold); Put("WindowsNotifications", WinNotify, d.WinNotify);
                Put("NotifyLowBattery", NotifyLow, d.NotifyLow); Put("NotifyConnect", NotifyConnect, d.NotifyConnect); Put("NotifyFullyCharged", NotifyFull, d.NotifyFull);
                Put("BlinkOnLow", BlinkLow, d.BlinkLow); Put("ShowDisconnected", ShowDisconnected, d.ShowDisconnected);
                Native.WritePrivateProfileString(Sec, "Experimental24GHz", null, File); // retired switch: the 2.4 GHz decode is verified and always on
                Put("Theme", Theme, d.Theme); Put("Style", Style, d.Style); Put("Elements", Elements, d.Elements); Put("Layout", Layout, d.Layout);
                Put("Orientation", Orientation, d.Orientation); Put("BackgroundOpacity", Opacity, d.Opacity); Put("IconStyle", IconStyle, d.IconStyle);
                Put("IconSize", IconSize, d.IconSize); Put("ConnectEffect", Effect, d.Effect); Put("ConnectSound", Sound, d.Sound);
                Put("ColorHigh", High, d.High); Put("ColorMedium", Med, d.Med); Put("ColorLow", Low, d.Low); Put("MediumBelow", MediumBelow, d.MediumBelow);
                Put("HiddenDevices", Hidden.Length == 0 ? "-" : Hidden, d.Hidden);
                Put("DeviceOrder", Order ?? "", d.Order);
                Put("PhoneSyncEnabled", PhoneSyncEnabled, d.PhoneSyncEnabled);
                Put("PhoneSyncPort", PhoneSyncPort, d.PhoneSyncPort);
                Put("PhoneSyncToken", PhoneSyncToken ?? "", d.PhoneSyncToken);
                Put("PhoneDeviceName", string.IsNullOrEmpty(PhoneDeviceName) ? "-" : PhoneDeviceName, d.PhoneDeviceName);
                Put("PhoneDeviceKey", PhoneDeviceKey ?? "", d.PhoneDeviceKey);
                Put("PhoneLastLevel", PhoneLastLevel, d.PhoneLastLevel);
                Put("PhoneLastUtc", PhoneLastUtc.ToString(CultureInfo.InvariantCulture), d.PhoneLastUtc.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception) { }
        }

        /// <summary>Only the phone's last network reading (written on every accepted update).</summary>
        public void SavePhoneReading()
        {
            if (File == null) return;
            var d = new Settings();
            try
            {
                Put("PhoneDeviceKey", PhoneDeviceKey ?? "", d.PhoneDeviceKey);
                Put("PhoneLastLevel", PhoneLastLevel, d.PhoneLastLevel);
                Put("PhoneLastUtc", PhoneLastUtc.ToString(CultureInfo.InvariantCulture), d.PhoneLastUtc.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception) { }
        }
    }

    // "Start with Windows": one HKCU Run value that holds the exe's current path (quoted). Turning it on also
    // clears a "disabled" mark Task Manager may have left under StartupApproved\Run for the same name, so the
    // entry really runs; turning it off removes both. Every change is read back and verified.
    internal static class AutoStart
    {
        public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        public const string Name = "BatteryDock";
        public static string LastError = "";

        public static string Command { get { return "\"" + Application.ExecutablePath + "\""; } }

        /// <summary>The Run value as stored (null when absent).</summary>
        public static string Current()
        {
            try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k == null ? null : k.GetValue(Name) as string; }
            catch (Exception) { return null; }
        }

        public static bool Get() { return Current() != null; }

        /// <summary>The path the Run entry points to when it is not this exe (moved or copied exe), else null.</summary>
        public static string Elsewhere()
        {
            string v = Current();
            if (v == null) return null;
            string p = v.Trim();
            if (p.StartsWith("\"")) { int q = p.IndexOf('"', 1); p = q > 0 ? p.Substring(1, q - 1) : p.Trim('"'); }
            return string.Equals(p, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) ? null : p;
        }

        /// <summary>True when Task Manager marked the entry as disabled (first byte of the StartupApproved value is odd).</summary>
        public static bool DisabledInTaskManager()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ApprovedKey))
                {
                    byte[] b = k == null ? null : k.GetValue(Name) as byte[];
                    return b != null && b.Length > 0 && (b[0] & 1) != 0;
                }
            }
            catch (Exception) { return false; }
        }

        public static bool Set(bool on)
        {
            LastError = "";
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(Name, Command, RegistryValueKind.String);
                    else k.DeleteValue(Name, false);
                }
                using (RegistryKey a = Registry.CurrentUser.OpenSubKey(ApprovedKey, true))
                    if (a != null) a.DeleteValue(Name, false); // no value = enabled (Windows default)
            }
            catch (Exception ex) { LastError = ex.Message; }
            bool ok = on ? string.Equals(Current(), Command, StringComparison.OrdinalIgnoreCase) && !DisabledInTaskManager() : Current() == null;
            if (!ok && LastError.Length == 0) LastError = on ? "the Run value could not be verified" : "the Run value is still present";
            return ok;
        }
    }

    // ------------------------------------------------------------------------
    // UI language. English strings are the keys; Arabic comes from the table below and switches the
    // panels to a right-to-left layout. Automatic = Arabic when the Windows display language is Arabic.
    // ------------------------------------------------------------------------
    internal static class Lang
    {
        public static int Mode;   // 0 automatic, 1 English, 2 Arabic
        /// <summary>Keys requested in Arabic that have no translation (checked by the tests).</summary>
        public static readonly HashSet<string> Missing = new HashSet<string>();
        static Dictionary<string, string> ar;

        public static bool Arabic
        {
            get { return Mode == 2 || (Mode == 0 && string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "ar", StringComparison.OrdinalIgnoreCase)); }
        }
        public static bool Rtl { get { return Arabic; } }
        public static string Code { get { return Arabic ? "ar" : "en"; } }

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

        /// <summary>Device names come from Windows untranslated, except BatteryDock's own "This PC".</summary>
        public static string Name(string n) { return n == "This PC" ? T(n) : n; }

        /// <summary>Text flags for the current direction: Left/Right swapped and RTL reading order in Arabic.</summary>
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

        static readonly string[] Pairs =
        {
            // tabs, devices
            "Devices", "الأجهزة",
            "General", "عام",
            "Tray icon", "أيقونة منطقة الإشعارات",
            "Click: panel \u00B7 right-click: menu", "نقرة: اللوحة \u00B7 نقرة يمنى: القائمة",
            "Design", "التصميم",
            "No devices found yet. Pair a Bluetooth device, or plug in a supported 2.4 GHz receiver.", "لم يُعثر على أي جهاز بعد. اقرن جهاز بلوتوث أو صِل مستقبِل ‎2.4 GHz مدعومًا.",
            "Options", "خيارات",
            "Show disconnected devices", "إظهار الأجهزة غير المتصلة",
            "Paired devices that are currently off", "أجهزة مقترنة لكنها مطفأة حاليًا",
            "Hide devices without a battery reading", "إخفاء الأجهزة التي لا تُقرأ بطاريتها",
            "They stay listed here; only the taskbar skips them", "تبقى ظاهرة هنا، لكن شريط المهام لا يعرضها",
            "Refresh now", "تحديث الآن",
            "Updated {0}. Refreshes every 60 s and on device changes. Click a device to show or hide it on the taskbar.", "آخر تحديث {0}. يتم التحديث كل 60 ثانية وعند تغيّر الأجهزة. انقر جهازًا لإظهاره على شريط المهام أو إخفائه.",
            "not yet", "لم يتم بعد",
            "Not connected", "غير متصل",
            "Charging", "قيد الشحن",
            "Connected", "متصل",
            "Asleep · last reading", "في وضع السكون · آخر قراءة",
            "Battery not readable", "البطارية غير قابلة للقراءة",
            "No battery info", "لا توجد معلومات عن البطارية",
            "Connected · no battery info", "متصل · لا توجد معلومات عن البطارية",
            "No battery devices found yet", "لم يُعثر على أجهزة ببطارية بعد",
            "Receiver status report: {0}", "تقرير حالة المستقبِل: {0}",
            "Hidden", "مخفي",
            "Move up", "نقل لأعلى",
            "Move down", "نقل لأسفل",
            "The device is not connected, so its battery cannot be read.", "الجهاز غير متصل، لذلك لا يمكن قراءة بطاريته.",
            "This 2.4 GHz receiver does not report the battery to Windows (vendor protocol). BatteryDock shows no number rather than a guess.", "لا يُبلغ مستقبِل ‎2.4 GHz هذا ويندوز بمستوى البطارية (بروتوكول خاص بالشركة المصنِّعة). لا يعرض BatteryDock رقمًا بدلًا من أن يخمّن.",
            "The receiver has not reported the mouse battery yet. Move the mouse to wake it; while it is on, the receiver sends the level every 2 seconds.", "لم يُبلغ المستقبِل عن بطارية الماوس بعد. حرّك الماوس لإيقاظه؛ فأثناء تشغيله يرسل المستقبِل المستوى كل ثانيتين.",
            "Windows reports no battery level for this Bluetooth device. Many headsets and controllers only report it in the maker's app; BatteryDock never invents a number.", "لا يُبلغ ويندوز عن مستوى بطارية لجهاز البلوتوث هذا. كثير من السماعات ووحدات التحكم لا تعرضه إلا في تطبيق الشركة المصنِّعة، ولا يخترع BatteryDock أي رقم.",
            "This device does not report a standard battery level to Windows; BatteryDock never invents a number.", "لا يُبلغ هذا الجهاز ويندوز بمستوى بطارية قياسي، ولا يخترع BatteryDock أي رقم.",
            "Bluetooth", "بلوتوث",
            "Bluetooth LE", "بلوتوث LE",
            "Device", "جهاز",
            "Internal battery", "بطارية داخلية",
            "2.4 GHz", "‎2.4 GHz",
            "USB / 2.4 GHz", "‎USB / 2.4 GHz",
            "Receiver present · battery not readable (vendor protocol)", "المستقبِل موجود · البطارية غير قابلة للقراءة (بروتوكول خاص)",
            "Receiver present · waiting for the mouse", "المستقبِل موجود · بانتظار الماوس",
            "Battery report unavailable", "تقرير البطارية غير متاح",
            "This PC", "هذا الكمبيوتر",
            // general
            "Widget", "الأداة",
            "Position on the taskbar", "الموضع على شريط المهام",
            "By Start", "بجوار ابدأ",
            "Left edge", "الحافة اليسرى",
            "By tray", "بجوار العلبة",
            "Custom", "مخصص",
            "Primary", "الرئيسية",
            "Display {0}", "الشاشة {0}",
            "Display", "الشاشة",
            "Always on top", "دائمًا في المقدمة",
            "Auto-hides during fullscreen games", "تختفي تلقائيًا أثناء الألعاب بملء الشاشة",
            "Hide when mouse is over it", "إخفاء عند مرور الماوس فوقها",
            "Hold Ctrl while hovering to reveal it", "اضغط Ctrl أثناء المرور لإظهارها",
            "Interactive", "تفاعلية",
            "Lock position", "قفل الموضع",
            "The capsule cannot be dragged", "لا يمكن سحب الكبسولة",
            "Click: panel · right-click: menu · drag: move", "نقرة: اللوحة · نقرة يمنى: القائمة · سحب: تحريك",
            "Fullscreen", "ملء الشاشة",
            "Hide in fullscreen", "الإخفاء في وضع ملء الشاشة",
            "Games only", "الألعاب فقط",
            "Any app", "أي تطبيق",
            "Never", "أبدًا",
            "Not games (process names, separated by ;)", "ليست ألعابًا (أسماء العمليات، مفصولة بـ ;)",
            "Restore the default list", "استعادة القائمة الافتراضية",
            "Games only: hides for exclusive fullscreen (Direct3D), presentation mode, and fullscreen windows whose process is not on the list. Any app: hides for every fullscreen window.", "الألعاب فقط: تختفي في ملء الشاشة الحصري (Direct3D) ووضع العرض التقديمي، ومع نوافذ ملء الشاشة التي ليست عمليتها في القائمة. أي تطبيق: تختفي مع كل نافذة بملء الشاشة.",
            "Status: hidden - {0}.", "الحالة: مخفية - {0}.",
            "Status: waiting for the taskbar to report the Start button position...", "الحالة: بانتظار أن يحدد شريط المهام موضع زر ابدأ...",
            "Status: visible, but no device to show (hidden, disconnected or without a battery reading).", "الحالة: ظاهرة، لكن لا يوجد جهاز لعرضه (مخفي أو غير متصل أو بلا قراءة بطارية).",
            "Status: visible on the taskbar.", "الحالة: ظاهرة على شريط المهام.",
            "Hide in fullscreen is set to Never.", "الإخفاء في ملء الشاشة مضبوط على «أبدًا».",
            "{0} is fullscreen but on the non-game list, so the widget stays visible.", "{0} بملء الشاشة لكنه في قائمة «ليست ألعابًا»، لذا تبقى الأداة ظاهرة.",
            "Last hidden {0}-{1}: {2}.", "آخر إخفاء {0}-{1}: {2}.",
            "exclusive fullscreen (Direct3D)", "ملء شاشة حصري (Direct3D)",
            "presentation mode", "وضع العرض التقديمي",
            "fullscreen app ({0})", "تطبيق بملء الشاشة ({0})",
            "fullscreen game ({0})", "لعبة بملء الشاشة ({0})",
            "Language", "اللغة",
            "Interface language", "لغة الواجهة",
            "Automatic", "تلقائي",
            "Alerts", "التنبيهات",
            "Alert threshold", "حد التنبيه",
            "Windows notifications", "إشعارات ويندوز",
            "Off: use BatteryDock's own popup", "عند الإيقاف: تُستخدم نافذة BatteryDock المنبثقة",
            "Low battery notification", "إشعار انخفاض البطارية",
            "Low battery sound", "صوت انخفاض البطارية",
            "Plays the Windows warning sound with the alert", "يشغّل صوت التحذير في ويندوز مع التنبيه",
            "Connect / disconnect notification", "إشعار التوصيل / الفصل",
            "Battery charged (100%) alert", "تنبيه اكتمال الشحن (100%)",
            "Blink on low battery", "الوميض عند انخفاض البطارية",
            "Blinks for 10 s after each check, then stops", "يومض 10 ثوانٍ بعد كل فحص ثم يتوقف",
            "Send a test notification", "إرسال إشعار تجريبي",
            "Notifications are working.", "الإشعارات تعمل.",
            "System", "النظام",
            "Start with Windows", "التشغيل مع بدء ويندوز",
            "Current user only (HKCU Run key, this exe's path)", "للمستخدم الحالي فقط (مفتاح HKCU Run بمسار هذا الملف)",
            "Could not change the startup entry: {0}", "تعذّر تغيير إدخال بدء التشغيل: {0}",
            "The startup entry points to another file: {0}. Turn the switch off and on to fix it.", "إدخال بدء التشغيل يشير إلى ملف آخر: {0}. أوقف المفتاح ثم شغّله لإصلاح ذلك.",
            "Task Manager has disabled the startup entry. Turn the switch off and on to enable it again.", "عطّل مدير المهام إدخال بدء التشغيل. أوقف المفتاح ثم شغّله لتفعيله من جديد.",
            "The entry stores the current path of this exe. If you move BatteryDock.exe, turn the switch off and on again.", "يحفظ الإدخال المسار الحالي لهذا الملف. إذا نقلت BatteryDock.exe فأوقف المفتاح ثم شغّله مجددًا.",
            "Copy diagnostics", "نسخ معلومات التشخيص",
            "Collecting diagnostics...", "جارٍ جمع معلومات التشخيص...",
            "Diagnostics copied to the clipboard", "نُسخت معلومات التشخيص إلى الحافظة",
            "Could not copy the diagnostics", "تعذّر نسخ معلومات التشخيص",
            "Reset settings", "إعادة تعيين الإعدادات",
            "Reset all BatteryDock settings to their defaults?", "هل تريد إعادة كل إعدادات BatteryDock إلى قيمها الافتراضية؟",
            "BatteryDock {0} · settings file: {1}", "BatteryDock {0} · ملف الإعدادات: {1}",
            // design
            "Appearance", "المظهر",
            "Theme", "السمة",
            "Windows", "ويندوز",
            "Dark", "داكن",
            "Light", "فاتح",
            "Widget style", "نمط الأداة",
            "Frame", "بإطار",
            "Frameless", "بلا إطار",
            "Capsules", "كبسولات",
            "Neon", "نيون",
            "Visible elements", "العناصر الظاهرة",
            "Both", "كلاهما",
            "Percent", "النسبة",
            "Icon", "الأيقونة",
            "Device layout", "ترتيب الأجهزة",
            "1 row", "صف واحد",
            "2 × 2 grid", "شبكة 2 × 2",
            "Battery orientation", "اتجاه البطارية",
            "Horizontal", "أفقي",
            "Vertical", "عمودي",
            "Background opacity", "عتامة الخلفية",
            "Icon style", "نمط الأيقونة",
            "Color", "ملوّن",
            "Mono", "أحادي اللون",
            "Outline", "مخطط",
            "Icon size", "حجم الأيقونة",
            "Small", "صغير",
            "Medium", "متوسط",
            "Large", "كبير",
            "Connect / disconnect", "التوصيل / الفصل",
            "Effect", "التأثير",
            "None", "بلا",
            "Flash", "وميض",
            "Fade", "تلاشٍ",
            "Sound on connect / disconnect", "صوت عند التوصيل / الفصل",
            "Uses the Windows device sounds", "يستخدم أصوات الأجهزة في ويندوز",
            "Battery level colors", "ألوان مستوى البطارية",
            "High", "مرتفع",
            "Low", "منخفض",
            "Medium color below", "اللون المتوسط دون",
            "Low color is used at or below the alert threshold.", "يُستخدم لون الانخفاض عند حد التنبيه أو دونه.",
            // menu, notifications
            "Open BatteryDock", "فتح BatteryDock",
            "Position", "الموضع",
            "Next to Start", "بجوار زر ابدأ",
            "Taskbar left edge", "الحافة اليسرى لشريط المهام",
            "Next to tray", "بجوار منطقة الإعلام",
            "Custom (drag to move)", "مخصص (اسحب للتحريك)",
            "Exit BatteryDock", "إنهاء BatteryDock",
            "Battery charged", "اكتمل الشحن",
            "{0} is fully charged (100%).", "{0} مشحون بالكامل (100%).",
            "Low battery", "البطارية منخفضة",
            "{0} is at {1}%.", "بطارية {0} عند {1}%.",
            "Device connected", "تم توصيل جهاز",
            "Device disconnected", "تم فصل جهاز",
            "{0} connected.", "تم توصيل {0}.",
            "{0} disconnected.", "تم فصل {0}.",
            // phone (home network)
            "Bluetooth · Home network", "بلوتوث · الشبكة المنزلية",
            "Home network", "الشبكة المنزلية",
            "Phone (home network)", "الهاتف (الشبكة المنزلية)",
            "Phone battery over home network", "بطارية الهاتف عبر الشبكة المنزلية",
            "MacroDroid sends it over home Wi-Fi", "يرسلها MacroDroid عبر Wi-Fi المنزل",
            "Device name to match", "اسم الجهاز للمطابقة",
            "Port (1024-65535)", "المنفذ (1024-65535)",
            "Listening on port {0} · PC address {1}", "يستمع على المنفذ {0} · عنوان الكمبيوتر {1}",
            "Port {0} error: {1}", "خطأ في المنفذ {0}: {1}",
            "Last update: {0} ({1}%)", "آخر تحديث: {0} ({1}%)",
            "Waiting for the first update from the phone", "بانتظار أول تحديث من الهاتف",
            "No update from the phone for 24 hours", "لم يصل أي تحديث من الهاتف منذ 24 ساعة",
            "Secret token", "الرمز السري",
            "Show", "إظهار",
            "Hide", "إخفاء",
            "Copy secret token", "نسخ الرمز السري",
            "Copy the MacroDroid address", "نسخ عنوان MacroDroid",
            "Generate new token", "توليد رمز سري جديد",
            "Generate a new secret token? The phone keeps sending the old one until you change it in MacroDroid.", "هل تريد توليد رمز سري جديد؟ سيظل الهاتف يرسل الرمز القديم حتى تغيّره في MacroDroid.",
            "Copied to clipboard", "تم النسخ إلى الحافظة",
            "Windows Firewall: allow BatteryDock on Private networks only, and set this network's profile to Private. Steps: PHONE.txt next to BatteryDock.exe.", "جدار حماية ويندوز: اسمح لـ BatteryDock على الشبكات الخاصة (Private) فقط، واجعل نوع هذه الشبكة «خاصة». الخطوات في PHONE.txt بجوار BatteryDock.exe.",
            "Updated just now", "حُدِّث الآن",
            "Updated {0} min ago", "حُدِّث قبل {0} دقيقة",
            "Updated {0} h ago", "حُدِّث قبل {0} ساعة",
            "Updated {0} days ago", "حُدِّث قبل {0} يوم",
            "The phone sends its level over the home Wi-Fi (MacroDroid). No update has arrived yet - see PHONE.txt next to BatteryDock.exe.", "يرسل الهاتف نسبة البطارية عبر Wi-Fi المنزل (MacroDroid). لم يصل أي تحديث بعد - راجع PHONE.txt بجوار BatteryDock.exe.",
            "No update from the phone for 24 hours, so no level is shown. Check that MacroDroid runs and the phone is on the home Wi-Fi.", "لم يصل تحديث من الهاتف منذ 24 ساعة، لذلك لا تُعرض نسبة. تأكد أن MacroDroid يعمل وأن الهاتف متصل بـ Wi-Fi المنزل.",
            // Liquid Glass
            "Liquid Glass", "زجاج سائل",
            // Island (Island.cs)
            "Island", "الجزيرة",
            "A small tab at the top centre of the screen. Hover it for media, the date and battery levels.", "شريط صغير أعلى منتصف الشاشة. مرّر المؤشر فوقه لعرض الوسائط والتاريخ ومستويات البطارية.",
            "Island glass", "زجاج الجزيرة",
            "Background blur", "تمويه الخلفية",
            "Glass opacity", "عتامة الزجاج",
            "Nothing playing", "لا شيء قيد التشغيل",
            "Custom taskbar", "شريط المهام المخصص",
            "Replaces the Windows taskbar while BatteryDock runs.", "يستبدل شريط ويندوز طول ما BatteryDock شغال.",
        };
    }

    internal static class UiTheme
    {
        static int barDark = -1, appsDark = -1;
        public static void Invalidate() { barDark = -1; appsDark = -1; }
        static bool Light(string value)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue(value);
                    return v is int && (int)v != 0;
                }
            }
            catch (Exception) { return false; }
        }
        public static bool BarDark(Settings s)
        {
            if (s.Theme != 0) return s.Theme == 1;
            if (barDark < 0) barDark = Light("SystemUsesLightTheme") ? 0 : 1;
            return barDark == 1;
        }
        public static bool PanelDark(Settings s)
        {
            if (s.Theme != 0) return s.Theme == 1;
            if (appsDark < 0) appsDark = Light("AppsUseLightTheme") ? 0 : 1;
            return appsDark == 1;
        }
    }

    internal sealed class Palette
    {
        public bool Dark;
        public Color Bg, Card, CardHi, Text, Sub, Accent, AccentText, Border;
        static Color C(int rgb) { return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }
        public static Palette Make(bool dark)
        {
            var p = new Palette();
            p.Dark = dark;
            if (dark)
            {
                p.Bg = C(0x1C1C1F); p.Card = C(0x2A2A2E); p.CardHi = C(0x34343A); p.Text = C(0xF2F2F4);
                p.Sub = C(0xA2A2AA); p.Accent = C(0x5AB0FF); p.AccentText = C(0x0B1726); p.Border = C(0x3B3B41);
            }
            else
            {
                p.Bg = C(0xF4F4F6); p.Card = C(0xFFFFFF); p.CardHi = C(0xEAEAEE); p.Text = C(0x1B1B1F);
                p.Sub = C(0x606068); p.Accent = C(0x1F6FD1); p.AccentText = C(0xFFFFFF); p.Border = C(0xD8D8DE);
            }
            return p;
        }
        public static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb(255, (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }
    }

    // ------------------------------------------------------------------------
    // Device model + scanner (read-only data sources)
    // ------------------------------------------------------------------------
    internal enum Kind { Generic, Mouse, Keyboard, Headset, Phone, Gamepad, Computer, Speaker, Watch }

    internal sealed class Dev
    {
        public string Key, Name, Link, Note, Raw;
        public Kind Kind;
        public bool Connected, Charging;
        public bool Asleep;          // device asleep / no live report: Level is the last reading
        public bool Stale;           // phone network reading: no update for 90 min, drawn dimmed
        public bool Remote;          // Connected only because the phone reported over the home network (no connect/disconnect alerts)
        public DateTime Updated = DateTime.MinValue; // phone network reading: time of the last update (UTC)
        public int Level = -1;
    }

    // ------------------------------------------------------------------------
    // Attack Shark X3 2.4 GHz receiver (VID 1D57). Protocol taken from the vendor app (X3.exe +
    // hiddriver_1.dll, read-only analysis): the receiver pushes an input report on its status
    // collection (usage page 0x000A, usage 0) about every 2 s, without being asked:
    //     03 10 40 SS LL   report id 3, event 0x4010 (little endian) = battery,
    //                      SS = 0 mouse asleep, else awake; LL = level 1..10 (shown as LL*10 %).
    // Other event codes (0x1000, 0x2000, 0x5010, 0x6000, 0x7000, 0x8000) share the collection and are
    // ignored. The vendor app treats 6 s without a battery report as "asleep". BatteryDock only reads
    // (GENERIC_READ, ReadFile); it never sends output or feature reports.
    // ------------------------------------------------------------------------
    internal static class X3Protocol
    {
        public const int Vid = 0x1D57, PidWireless = 0xFA60, PidWired = 0xFA61;
        public const int StatusUsagePage = 0x000A, StatusUsage = 0x0000;
        public const byte ReportId = 0x03;
        public const int BatteryEvent = 0x4010;
        public const int SilenceMs = 6500; // no battery report for this long -> asleep / out of range (vendor app: 6000 ms)

        public static bool IsStatusCaps(int usagePage, int usage, int inputLen)
        {
            return usagePage == StatusUsagePage && usage == StatusUsage && inputLen >= 5;
        }

        /// <summary>True for a battery event report (03 10 40 ..), whatever the level byte holds.</summary>
        public static bool IsBatteryReport(byte[] r, int n)
        {
            return r != null && n >= 5 && r.Length >= 5 && r[0] == ReportId && (r[1] | (r[2] << 8)) == BatteryEvent;
        }

        /// <summary>Battery percentage (10..100) or -1 when the report is not a battery report or its level is out of range.</summary>
        public static int Percent(byte[] r, int n)
        {
            if (!IsBatteryReport(r, n)) return -1;
            int l = r[4];
            return l >= 1 && l <= 10 ? l * 10 : -1;
        }

        public static bool AsleepFlag(byte[] r, int n) { return IsBatteryReport(r, n) && r[3] == 0; }
    }

    /// <summary>What the status reports of one receiver said so far (no I/O; fed by X3Monitor, tested by DockTest).</summary>
    internal sealed class X3State
    {
        public int Percent = -1;            // last valid level, kept while the mouse sleeps or is silent
        public bool AsleepFlag;             // status byte 0 in the last battery report
        public bool Online;                 // a battery report arrived less than SilenceMs ago (and the reader runs)
        public DateTime LastReportUtc = DateTime.MinValue;
        public string LastRaw;
        public long Reports;                // battery reports seen

        public bool Asleep { get { return !Online || AsleepFlag; } }

        /// <summary>Feeds one input report. Returns true when the level or the awake/asleep state changed.</summary>
        public bool Feed(byte[] r, int n, DateTime utc)
        {
            if (!X3Protocol.IsBatteryReport(r, n)) return false;
            Reports++;
            LastReportUtc = utc;
            var sb = new StringBuilder(n * 3);
            for (int i = 0; i < n && i < r.Length; i++) { if (i > 0) sb.Append(' '); sb.Append(r[i].ToString("X2")); }
            LastRaw = sb.ToString();
            bool changed = !Online;
            Online = true;
            bool sleep = r[3] == 0;
            if (sleep != AsleepFlag) { AsleepFlag = sleep; changed = true; }
            int p = X3Protocol.Percent(r, n);
            if (p >= 0 && p != Percent) { Percent = p; changed = true; }
            return changed;
        }

        /// <summary>No report for SilenceMs (or the reader stopped): asleep, the level is kept. True if that is new.</summary>
        public bool Silence()
        {
            if (!Online) return false;
            Online = false;
            return true;
        }

        /// <summary>Copies the state into a device row (only once a level is known).</summary>
        public void ApplyTo(Dev d)
        {
            if (Percent < 0) return;
            d.Level = Percent;
            d.Asleep = Asleep;
            d.Raw = LastRaw;
        }
    }

    /// <summary>One background reader per status collection: a pending overlapped ReadFile and a wait on
    /// {report, stop}. No polling; the only timed wake-up is the single SilenceMs timeout after the last report.
    /// A reader ends when the receiver is unplugged (the read fails); the next scan starts a new one.</summary>
    internal static class X3Monitor
    {
        const uint GENERIC_READ = 0x80000000, FILE_FLAG_OVERLAPPED = 0x40000000;
        const int ERROR_IO_PENDING = 997, HIDP_STATUS_SUCCESS = 0x00110000;

        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
                NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
                NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(SafeFileHandle h, IntPtr buf, int n, IntPtr read, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr ov, out int n, bool wait);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CancelIoEx(SafeFileHandle h, IntPtr ov);
        [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr pp);
        [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr pp);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr pp, out HIDP_CAPS caps);

        sealed class Reader
        {
            public string Path, Key; public SafeFileHandle H; public int Len; public Thread T;
            public readonly ManualResetEvent Stop = new ManualResetEvent(false);
            public volatile bool Alive = true;
            public string Error; public DateTime Started = DateTime.Now;
        }

        static readonly object sync = new object(), ensureLock = new object();
        static readonly Dictionary<string, Reader> readers = new Dictionary<string, Reader>(StringComparer.OrdinalIgnoreCase);   // by path
        static readonly Dictionary<string, X3State> states = new Dictionary<string, X3State>(StringComparer.OrdinalIgnoreCase);  // by "VID:PID"
        static readonly Dictionary<string, string> openErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, DateTime> retryAfter = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        static readonly AutoResetEvent signal = new AutoResetEvent(false);
        static volatile bool stopping;

        /// <summary>Raised on a reader thread when a level or the asleep state changed, or a reader ended.</summary>
        public static event Action Changed;

        static void Raise()
        {
            signal.Set();
            if (stopping) return;
            Action a = Changed;
            if (a != null) { try { a(); } catch (Exception) { } }
        }

        /// <summary>True if the collection is the receiver's status collection (usage page 0x000A, usage 0).</summary>
        public static bool IsStatusCollection(string path, out bool capsRead)
        {
            capsRead = false;
            using (SafeFileHandle h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                IntPtr pp;
                if (!HidD_GetPreparsedData(h, out pp)) return false;
                try
                {
                    HIDP_CAPS c;
                    if (HidP_GetCaps(pp, out c) != HIDP_STATUS_SUCCESS) return false;
                    capsRead = true;
                    return X3Protocol.IsStatusCaps(c.UsagePage, c.Usage, c.InputReportByteLength);
                }
                finally { HidD_FreePreparsedData(pp); }
            }
        }

        /// <summary>Starts a reader for this status collection unless one is running. Called by every scan.</summary>
        public static void Ensure(string path, string key)
        {
            lock (ensureLock) EnsureLocked(path, key);
        }

        static void EnsureLocked(string path, string key)
        {
            lock (sync)
            {
                if (stopping) return;
                Reader old;
                if (readers.TryGetValue(path, out old) && old.Alive) return;
                DateTime after;
                if (retryAfter.TryGetValue(path, out after) && DateTime.Now < after) return;
                retryAfter.Remove(path);
                if (!states.ContainsKey(key)) states[key] = new X3State();
            }
            // GENERIC_READ only, shared with the vendor app (which opens the same collection read/write).
            SafeFileHandle h = CreateFile(path, GENERIC_READ, 3, IntPtr.Zero, 3, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                h.Dispose();
                lock (sync) openErrors[path] = "open failed, error " + err;
                return;
            }
            int len = 0; IntPtr pp;
            if (HidD_GetPreparsedData(h, out pp))
            {
                HIDP_CAPS c;
                if (HidP_GetCaps(pp, out c) == HIDP_STATUS_SUCCESS) len = c.InputReportByteLength;
                HidD_FreePreparsedData(pp);
            }
            var r = new Reader { Path = path, Key = key, H = h, Len = Math.Max(len, 8) };
            r.T = new Thread(() => Run(r));
            r.T.IsBackground = true; r.T.Name = "BatteryDock X3 status reader"; r.T.Priority = ThreadPriority.BelowNormal;
            lock (sync)
            {
                if (stopping) { h.Dispose(); return; }
                readers[path] = r; openErrors.Remove(path);
            }
            r.T.Start();
        }

        static void Run(Reader r)
        {
            X3State st;
            lock (sync) st = states[r.Key];
            IntPtr buf = Marshal.AllocHGlobal(r.Len);
            IntPtr ov = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
            var ev = new ManualResetEvent(false);
            var waits = new WaitHandle[] { ev, r.Stop };
            byte[] rep = new byte[r.Len];
            int empty = 0, got = 0;
            bool pending = false; // a read is in flight: buf / ov must not be freed before it is cancelled and finished
            try
            {
                while (true)
                {
                    ev.Reset();
                    var o = new NativeOverlapped();
                    o.EventHandle = ev.SafeWaitHandle.DangerousGetHandle();
                    Marshal.StructureToPtr(o, ov, false);
                    if (!ReadFile(r.H, buf, r.Len, IntPtr.Zero, ov))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != ERROR_IO_PENDING) { r.Error = "read failed, error " + err; break; }
                        pending = true;
                        bool online;
                        lock (sync) online = st.Online;
                        int w = WaitHandle.WaitAny(waits, online ? X3Protocol.SilenceMs : Timeout.Infinite);
                        if (w == WaitHandle.WaitTimeout)
                        {
                            bool ch;
                            lock (sync) ch = st.Silence();
                            if (ch) Raise();
                            w = WaitHandle.WaitAny(waits); // same pending read, no further timeout
                        }
                        if (w == 1) break; // stop: the finally block cancels the pending read
                    }
                    int n;
                    bool ok = GetOverlappedResult(r.H, ov, out n, true);
                    pending = false;
                    if (!ok)
                    {
                        r.Error = "receiver gone (read error " + Marshal.GetLastWin32Error() + ")";
                        break;
                    }
                    if (n <= 0) { if (++empty > 16) { r.Error = "empty reads"; break; } continue; }
                    empty = 0; got++;
                    int m = Math.Min(n, rep.Length);
                    Marshal.Copy(buf, rep, 0, m);
                    bool changed;
                    lock (sync) changed = st.Feed(rep, m, DateTime.UtcNow);
                    if (changed) Raise();
                }
            }
            catch (Exception ex) { r.Error = ex.GetType().Name + ": " + ex.Message; }
            finally
            {
                if (pending)
                {
                    int dummy;
                    CancelIoEx(r.H, ov);
                    GetOverlappedResult(r.H, ov, out dummy, true); // waits until the cancelled read has really finished
                }
                ev.Close();
                Marshal.FreeHGlobal(ov);
                Marshal.FreeHGlobal(buf);
                r.H.Dispose();
                bool ch;
                lock (sync)
                {
                    ch = st.Silence();
                    // a reader that failed at once (no report at all) is not restarted by the next scans for a while
                    if (!stopping && got == 0 && (DateTime.Now - r.Started).TotalSeconds < 10) retryAfter[r.Path] = DateTime.Now.AddSeconds(30);
                }
                r.Alive = false;
                if (ch) Raise(); else signal.Set(); // the UI only needs a rescan if the mouse was live (removal also sends WM_DEVICECHANGE)
            }
        }

        /// <summary>Copies the newest known level of the given receivers ("VID:PID" keys) into d. Returns false if none is known.</summary>
        public static bool Apply(Dev d, params string[] keys)
        {
            lock (sync)
            {
                X3State best = null;
                foreach (string k in keys)
                {
                    X3State s;
                    if (k != null && states.TryGetValue(k, out s) && s.Percent >= 0 && (best == null || s.LastReportUtc > best.LastReportUtc)) best = s;
                }
                if (best == null) return false;
                best.ApplyTo(d);
                return true;
            }
        }

        /// <summary>--diag only: waits (event, no polling) until one of the receivers delivered a battery report.</summary>
        public static void WaitForReport(int ms, params string[] keys)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                lock (sync)
                    foreach (string k in keys) { X3State s; if (k != null && states.TryGetValue(k, out s) && s.Reports > 0) return; }
                int left = ms - (int)sw.ElapsedMilliseconds;
                if (left <= 0) return;
                signal.WaitOne(left);
            }
        }

        /// <summary>Stops every reader (application exit). Each thread cancels its pending read and closes its handle.</summary>
        public static void StopAll()
        {
            List<Reader> list;
            lock (sync) { stopping = true; list = new List<Reader>(readers.Values); readers.Clear(); }
            foreach (Reader r in list) r.Stop.Set();
            foreach (Reader r in list)
            {
                bool ended = false;
                try { ended = r.T.Join(1500); } catch (Exception) { }
                if (ended) r.Stop.Close(); // a thread still running keeps its event (background thread, ends with the process)
            }
        }

        /// <summary>Diagnostics lines for the readers and what they decoded.</summary>
        public static string Describe()
        {
            var sb = new StringBuilder();
            lock (sync)
            {
                foreach (Reader r in readers.Values)
                {
                    X3State s; states.TryGetValue(r.Key, out s);
                    int k = r.Path.IndexOf("#{", StringComparison.Ordinal);
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "    reader {0} [{1}]: {2}, battery reports {3}, last {4}, level {5}, {6}{7}",
                        k > 0 ? r.Path.Substring(0, k) : r.Path, r.Key, r.Alive ? "running" : "ended",
                        s == null ? 0 : s.Reports,
                        s == null || s.Reports == 0 ? "never" : ((int)(DateTime.UtcNow - s.LastReportUtc).TotalMilliseconds) + " ms ago (" + s.LastRaw + ")",
                        s == null || s.Percent < 0 ? "unknown" : s.Percent + "%",
                        s == null ? "-" : (s.Asleep ? (s.Online ? "asleep (status byte 0)" : "asleep / no report for " + X3Protocol.SilenceMs + " ms") : "awake"),
                        r.Error != null ? ", " + r.Error : ""));
                }
                foreach (KeyValuePair<string, string> e in openErrors)
                    sb.AppendLine("    reader for " + e.Key + ": " + e.Value);
            }
            return sb.ToString();
        }
    }

    // ------------------------------------------------------------------------
    // Phone battery over the home network (Android phone + MacroDroid "HTTP Request" action, see PHONE.txt).
    //  * Off by default; while off no socket is open. On: one TcpListener with an asynchronous accept
    //    (I/O completion, no polling, no timer). Every request gets a hard 3 s deadline and size limits
    //    (2 KB of headers, 256 bytes of body); at most 4 are served at once, extra connections are closed.
    //  * Only local-network peers are served: loopback, or a private (RFC 1918) IPv4 address inside the
    //    subnet of one of this PC's own adapters that has a default gateway (the home LAN). Anything else
    //    is closed without a reply.
    //  * POST /battery only. The secret token travels in the "X-BatteryDock-Token" header (or
    //    "Authorization: Bearer ..."), or in the POST body; a URL with a query string is refused, so the
    //    token is never part of a URL. Constant-time compare. The token is never written to --diag,
    //    "Copy diagnostics" or any status line.
    //  * Body: a plain integer 0..100 ("85"), "level=85[&token=...]" or {"level":85[,"token":"..."]}.
    //    Nothing else is accepted (no sign, no decimals, no other keys).
    //  * Optional charging flag: "X-BatteryDock-Charging: 0|1" header and/or a "charging" field (0 or 1) in the
    //    form / JSON body (both given must agree). 1 shows the charging bolt; 0 or absent clears it. The flag
    //    is only shown while the reading is fresh (dropped once it is stale) and is not saved to the INI.
    //  * The last reading is kept (and saved to the INI), so the phone stays on the taskbar while Bluetooth
    //    is off: dimmed after 90 min without an update, "--" after 24 h. It is merged into the paired
    //    Bluetooth device named in PhoneDeviceName (else it gets its own "Phone" row).
    // ------------------------------------------------------------------------
    internal static class PhoneSync
    {
        public const int DefaultPort = 48251;
        public const string TokenHeader = "X-BatteryDock-Token";
        public const string ChargingHeader = "X-BatteryDock-Charging";
        internal const int MaxHeaderBytes = 2048, MaxBodyBytes = 256, DeadlineMs = 3000, MaxClients = 4;
        public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(90), ExpireAfter = TimeSpan.FromHours(24);
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>Listen address. The tests use IPAddress.Loopback (no firewall prompt for the test exe).</summary>
        internal static IPAddress BindAddress = IPAddress.Any;

        static readonly object sync = new object();
        static TcpListener listener;
        static int port, clients;
        static string token = "", error;
        static int level = -1;
        static bool charging;
        static DateTime updatedUtc = DateTime.MinValue;
        static long okCount, deniedCount, badCount, droppedCount;
        static List<uint[]> nets;
        static DateTime netsAt = DateTime.MinValue;

        /// <summary>Raised on a thread-pool thread after a valid update was stored.</summary>
        public static event Action Changed;

        public static bool Listening { get { lock (sync) return listener != null; } }
        public static int Port { get { lock (sync) return port; } }
        public static string Error { get { lock (sync) return error; } }

        /// <summary>Starts, stops or re-keys the listener. Idempotent: a running listener on the same port is kept.</summary>
        public static void Apply(bool on, int newPort, string newToken)
        {
            TcpListener old = null, started = null;
            lock (sync)
            {
                token = NormalizeToken(newToken);
                bool want = on && token.Length > 0 && newPort >= 1024 && newPort <= 65535;
                if (want && listener != null && port == newPort) return;
                old = listener; listener = null; port = newPort; error = null;
                if (want)
                {
                    var l = new TcpListener(BindAddress, newPort);
                    try
                    {
                        l.ExclusiveAddressUse = true;
                        l.Start(8);
                        listener = l; started = l;
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                        try { l.Stop(); } catch (Exception) { }
                    }
                }
                else if (on && token.Length == 0) error = "no secret token";
            }
            if (old != null) { try { old.Stop(); } catch (Exception) { } }
            if (started != null) Arm(started);
        }

        public static void Stop() { Apply(false, Port, ""); }

        static void Arm(TcpListener l)
        {
            try { l.BeginAcceptTcpClient(OnAccept, l); }
            catch (Exception ex)
            {
                bool mine;
                lock (sync) { mine = listener == l; if (mine) { listener = null; error = ex.Message; } }
                if (mine) { try { l.Stop(); } catch (Exception) { } }
            }
        }

        static void OnAccept(IAsyncResult ar)
        {
            var l = (TcpListener)ar.AsyncState;
            TcpClient c;
            try { c = l.EndAcceptTcpClient(ar); }
            catch (Exception) { c = null; }
            bool current;
            lock (sync) current = listener == l;
            if (!current) { Close(c); return; } // stopped: do not re-arm
            Arm(l);                             // accept the next connection while this one is served
            if (c == null) return;
            if (Interlocked.Increment(ref clients) > MaxClients)
            {
                Interlocked.Decrement(ref clients);
                Interlocked.Increment(ref droppedCount);
                Close(c);
                return;
            }
            try { Serve(c); }
            catch (Exception) { } // never crash on bad input
            finally { Interlocked.Decrement(ref clients); Close(c); }
        }

        static void Close(TcpClient c)
        {
            if (c == null) return;
            try { c.Close(); } catch (Exception) { }
        }

        internal sealed class Head
        {
            public string Method, Target, Token;
            public int ContentLength = -1;
            public int Charging = -1; // X-BatteryDock-Charging: -1 absent, 0 or 1
            public bool ExpectContinue;
        }

        static void Serve(TcpClient c)
        {
            var ep = c.Client.RemoteEndPoint as IPEndPoint;
            if (ep == null || !IsLocalPeer(ep.Address, LocalNets())) { Interlocked.Increment(ref droppedCount); return; } // strangers get no reply
            c.NoDelay = true;
            c.Client.SendTimeout = 1000;
            NetworkStream ns = c.GetStream();
            Stopwatch sw = Stopwatch.StartNew();
            var buf = new byte[MaxHeaderBytes + MaxBodyBytes];
            int len = 0, hdrEnd = -1;
            while (hdrEnd < 0)
            {
                if (len >= MaxHeaderBytes) { Interlocked.Increment(ref badCount); Reply(ns, 431, "headers too large"); return; }
                int n = ReadSome(c, ns, buf, len, MaxHeaderBytes - len, sw);
                if (n <= 0) { if (len > 0 && sw.ElapsedMilliseconds >= DeadlineMs) Reply(ns, 408, "timeout"); return; }
                len += n;
                hdrEnd = HeaderEnd(buf, len);
            }
            Head h;
            int code = ParseHead(buf, hdrEnd, out h);
            if (code != 0) { Interlocked.Increment(ref badCount); Reply(ns, code, Reason(code)); return; }
            int start = hdrEnd + 4, need = start + h.ContentLength;
            if (h.ExpectContinue && len < need) WriteRaw(ns, "HTTP/1.1 100 Continue\r\n\r\n");
            while (len < need)
            {
                int n = ReadSome(c, ns, buf, len, need - len, sw);
                if (n <= 0) { if (sw.ElapsedMilliseconds >= DeadlineMs) Reply(ns, 408, "timeout"); return; }
                len += n;
            }
            string body;
            if (!AsciiText(buf, start, h.ContentLength, out body)) body = null;
            int lvl, bodyChg; string bodyToken;
            bool valid = ParseBody(body, out lvl, out bodyToken, out bodyChg);
            string expected;
            lock (sync) expected = token;
            if (!TokenEquals(h.Token ?? bodyToken, expected)) { Interlocked.Increment(ref deniedCount); Reply(ns, 401, "unauthorized"); return; }
            if (!valid) { Interlocked.Increment(ref badCount); Reply(ns, 400, "body must be an integer 0..100"); return; }
            if (h.Charging >= 0 && bodyChg >= 0 && h.Charging != bodyChg) { Interlocked.Increment(ref badCount); Reply(ns, 400, "charging header and body disagree"); return; }
            bool chg = h.Charging == 1 || bodyChg == 1; // 0 or absent clears it
            lock (sync) { level = lvl; charging = chg; updatedUtc = DateTime.UtcNow; }
            Interlocked.Increment(ref okCount);
            Reply(ns, 200, "ok " + lvl.ToString(CultureInfo.InvariantCulture) + (chg ? " charging" : ""));
            Action cb = Changed;
            if (cb != null) { try { cb(); } catch (Exception) { } }
        }

        static int ReadSome(TcpClient c, NetworkStream ns, byte[] buf, int off, int count, Stopwatch sw)
        {
            int left = DeadlineMs - (int)sw.ElapsedMilliseconds;
            if (left <= 0 || count <= 0) return 0;
            try
            {
                c.Client.ReceiveTimeout = left;
                return ns.Read(buf, off, count);
            }
            catch (IOException) { return 0; }
            catch (SocketException) { return 0; }
            catch (ObjectDisposedException) { return 0; }
        }

        static int HeaderEnd(byte[] b, int len)
        {
            for (int i = 0; i + 3 < len; i++)
                if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i;
            return -1;
        }

        static bool AsciiText(byte[] b, int off, int count, out string s)
        {
            s = null;
            for (int i = off; i < off + count; i++)
            {
                byte x = b[i];
                if (x > 126 || (x < 32 && x != 9 && x != 10 && x != 13)) return false;
            }
            s = Encoding.ASCII.GetString(b, off, count);
            return true;
        }

        static bool Eq(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        static bool AllDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char ch in s) if (ch < '0' || ch > '9') return false;
            return true;
        }

        /// <summary>Request line + headers (ASCII only). Returns 0 when the request may proceed, else the HTTP status.</summary>
        internal static int ParseHead(byte[] buf, int headLen, out Head h)
        {
            h = new Head();
            string text;
            if (headLen <= 0 || !AsciiText(buf, 0, headLen, out text)) return 400;
            string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] rl = lines[0].Split(' ');
            if (rl.Length != 3 || !rl[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return 400;
            h.Method = rl[0]; h.Target = rl[1];
            if (h.Target.IndexOf('?') >= 0 || h.Target.IndexOf('#') >= 0) return 400; // nothing may travel in the URL
            if (h.Method != "POST") return 405;
            if (h.Target != "/battery" && h.Target != "/") return 404;
            for (int i = 1; i < lines.Length; i++)
            {
                string ln = lines[i];
                if (ln.Length == 0) continue;
                int col = ln.IndexOf(':');
                if (col <= 0) return 400;
                string k = ln.Substring(0, col).Trim(), v = ln.Substring(col + 1).Trim();
                if (Eq(k, "Content-Length"))
                {
                    int cl;
                    if (v.Length > 6 || !AllDigits(v) || !int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out cl)) return 400;
                    if (h.ContentLength >= 0 && h.ContentLength != cl) return 400;
                    h.ContentLength = cl;
                }
                else if (Eq(k, "Transfer-Encoding")) return 411; // chunked bodies are not accepted
                else if (Eq(k, "Expect")) { if (!Eq(v, "100-continue")) return 417; h.ExpectContinue = true; }
                else if (Eq(k, TokenHeader)) { if (h.Token != null) return 400; h.Token = v; }
                else if (Eq(k, ChargingHeader)) { if (h.Charging >= 0 || !ParseFlag(v, out h.Charging)) return 400; }
                else if (Eq(k, "Authorization") && v.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && h.Token == null) h.Token = v.Substring(7).Trim();
            }
            if (h.ContentLength < 0) return 411;
            if (h.ContentLength > MaxBodyBytes) return 413;
            return 0;
        }

        static string Reason(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 408: return "Request Timeout";
                case 411: return "Length Required";
                case 413: return "Payload Too Large";
                case 417: return "Expectation Failed";
                case 431: return "Request Header Fields Too Large";
                default: return "Error";
            }
        }

        static void Reply(NetworkStream ns, int code, string text)
        {
            string body = (text ?? "") + "\n";
            WriteRaw(ns, "HTTP/1.1 " + code.ToString(CultureInfo.InvariantCulture) + " " + Reason(code) +
                "\r\nContent-Type: text/plain; charset=us-ascii\r\nContent-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) +
                "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n" + body);
        }

        static void WriteRaw(NetworkStream ns, string s)
        {
            try { byte[] b = Encoding.ASCII.GetBytes(s); ns.Write(b, 0, b.Length); }
            catch (Exception) { }
        }

        // ---- body ----
        /// <summary>"85", "level=85[&amp;token=..]" or {"level":85[,"token":".."]}. Level: digits only, 0..100.</summary>
        internal static bool ParseBody(string body, out int lvl, out string tok)
        {
            int chg;
            return ParseBody(body, out lvl, out tok, out chg);
        }

        /// <summary>As above, plus an optional "charging" field (0 or 1) in the form / JSON body. chg: -1 absent, 0, 1.</summary>
        internal static bool ParseBody(string body, out int lvl, out string tok, out int chg)
        {
            lvl = -1; tok = null; chg = -1;
            if (body == null) return false;
            string s = body.Trim(' ', '\t', '\r', '\n');
            if (s.Length == 0 || s.Length > MaxBodyBytes) return false;
            if (s[0] == '{') return ParseJson(s, out lvl, out tok, out chg);
            if (s.IndexOf('=') >= 0) return ParseForm(s, out lvl, out tok, out chg);
            return ParseLevel(s, out lvl);
        }

        /// <summary>Exactly "0" or "1".</summary>
        internal static bool ParseFlag(string s, out int v)
        {
            v = -1;
            if (s == "0") v = 0; else if (s == "1") v = 1;
            return v >= 0;
        }

        internal static bool ParseLevel(string s, out int lvl)
        {
            lvl = -1;
            if (s == null || s.Length == 0 || s.Length > 3 || !AllDigits(s)) return false;
            int v = int.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture);
            if (v > 100) return false;
            lvl = v;
            return true;
        }

        static bool ParseForm(string s, out int lvl, out string tok, out int chg)
        {
            lvl = -1; tok = null; chg = -1;
            bool gotLevel = false;
            foreach (string pair in s.Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) return false;
                string k = pair.Substring(0, eq), v;
                try { v = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' ')).Trim(); }
                catch (Exception) { return false; }
                if (k == "level") { if (gotLevel || !ParseLevel(v, out lvl)) return false; gotLevel = true; }
                else if (k == "token") { if (tok != null || v.Length == 0) return false; tok = v; }
                else if (k == "charging") { if (chg >= 0 || !ParseFlag(v, out chg)) return false; }
                else return false;
            }
            return gotLevel;
        }

        static bool ParseJson(string s, out int lvl, out string tok, out int chg)
        {
            lvl = -1; tok = null; chg = -1;
            if (s[s.Length - 1] != '}') return false;
            int i = 1, end = s.Length - 1;
            bool gotLevel = false;
            SkipWs(s, ref i, end);
            while (i < end)
            {
                string key;
                if (!JsonString(s, ref i, end, out key)) return false;
                SkipWs(s, ref i, end);
                if (i >= end || s[i] != ':') return false;
                i++;
                SkipWs(s, ref i, end);
                if (key == "level")
                {
                    int st = i;
                    while (i < end && s[i] >= '0' && s[i] <= '9') i++;
                    if (gotLevel || !ParseLevel(s.Substring(st, i - st), out lvl)) return false;
                    gotLevel = true;
                }
                else if (key == "token")
                {
                    string v;
                    if (tok != null || !JsonString(s, ref i, end, out v) || v.Length == 0) return false;
                    tok = v;
                }
                else if (key == "charging")
                {
                    int st = i;
                    while (i < end && s[i] >= '0' && s[i] <= '9') i++;
                    if (chg >= 0 || !ParseFlag(s.Substring(st, i - st), out chg)) return false;
                }
                else return false;
                SkipWs(s, ref i, end);
                if (i >= end) break;
                if (s[i] != ',') return false;
                i++;
                SkipWs(s, ref i, end);
                if (i >= end) return false; // trailing comma
            }
            return gotLevel;
        }

        static void SkipWs(string s, ref int i, int end)
        {
            while (i < end && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
        }

        static bool JsonString(string s, ref int i, int end, out string v)
        {
            v = null;
            if (i >= end || s[i] != '"') return false;
            int st = ++i;
            while (i < end && s[i] != '"')
            {
                if (s[i] == '\\' || s[i] < 32) return false; // no escapes needed for keys / tokens
                i++;
            }
            if (i >= end) return false;
            v = s.Substring(st, i - st);
            i++;
            return true;
        }

        // ---- token ----
        /// <summary>Lower case without spaces / dashes, so "k7mq x2pa ..." typed on the phone also matches.</summary>
        internal static string NormalizeToken(string t)
        {
            if (string.IsNullOrEmpty(t)) return "";
            var sb = new StringBuilder(t.Length);
            foreach (char ch in t)
            {
                if (ch == ' ' || ch == '-' || ch == '\t') continue;
                sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        /// <summary>Constant-time compare (time depends only on the expected token's length).</summary>
        internal static bool TokenEquals(string supplied, string expectedNormalized)
        {
            string a = NormalizeToken(supplied), e = expectedNormalized ?? "";
            if (a.Length == 0 || e.Length == 0 || a.Length > 128) return false;
            int diff = a.Length ^ e.Length;
            for (int i = 0; i < e.Length; i++) diff |= (i < a.Length ? a[i] : 0) ^ e[i];
            return diff == 0;
        }

        // ---- who may talk to us ----
        static uint U(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            return b.Length != 4 ? 0u : ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        internal static bool IsPrivate(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            if (b.Length != 4) return false;
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
        }

        /// <summary>{network, mask} of every up adapter with a default gateway and a private IPv4 address (cached 30 s).</summary>
        internal static List<uint[]> LocalNets()
        {
            lock (sync) { if (nets != null && (DateTime.UtcNow - netsAt).TotalSeconds < 30) return nets; }
            var list = new List<uint[]>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    IPInterfaceProperties p = ni.GetIPProperties();
                    bool gw = false;
                    foreach (GatewayIPAddressInformation g in p.GatewayAddresses)
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) gw = true;
                    if (!gw) continue;
                    foreach (UnicastIPAddressInformation ua in p.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork || !IsPrivate(ua.Address) || ua.IPv4Mask == null) continue;
                        uint m = U(ua.IPv4Mask);
                        if (m == 0 || m == 0xFFFFFFFFu) continue;
                        list.Add(new[] { U(ua.Address) & m, m });
                    }
                }
            }
            catch (Exception) { }
            lock (sync) { nets = list; netsAt = DateTime.UtcNow; }
            return list;
        }

        /// <summary>Loopback, or a private IPv4 address inside one of the given local subnets.</summary>
        internal static bool IsLocalPeer(IPAddress ip, List<uint[]> localNets)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.AddressFamily != AddressFamily.InterNetwork || !IsPrivate(ip) || localNets == null) return false;
            uint a = U(ip);
            foreach (uint[] n in localNets) if ((a & n[1]) == n[0]) return true;
            return false;
        }

        /// <summary>This PC's address on the home LAN (for the panel and PHONE.txt), or null.</summary>
        public static string LanAddress()
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    IPInterfaceProperties p = ni.GetIPProperties();
                    bool gw = false;
                    foreach (GatewayIPAddressInformation g in p.GatewayAddresses)
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) gw = true;
                    if (!gw) continue;
                    foreach (UnicastIPAddressInformation ua in p.UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && IsPrivate(ua.Address)) return ua.Address.ToString();
                }
            }
            catch (Exception) { }
            return null;
        }

        // ---- reading ----
        public static long ToUnix(DateTime utc) { return utc == DateTime.MinValue ? 0 : (long)Math.Floor((utc - Epoch).TotalSeconds); }

        /// <summary>Restores the reading saved in the INI (ignored when invalid).</summary>
        public static void SetReading(int lvl, long unixUtc)
        {
            lock (sync)
            {
                charging = false; // not saved: unknown until the phone reports again
                if (lvl >= 0 && lvl <= 100 && unixUtc > 0 && unixUtc < 32503680000L) { level = lvl; updatedUtc = Epoch.AddSeconds(unixUtc); }
                else { level = -1; updatedUtc = DateTime.MinValue; }
            }
        }

        internal static void SetReadingForTest(int lvl, DateTime utc) { SetReadingForTest(lvl, utc, false); }
        internal static void SetReadingForTest(int lvl, DateTime utc, bool chg) { lock (sync) { level = lvl; updatedUtc = utc; charging = chg; } }

        /// <summary>Last stored reading (also when it is older than 24 h).</summary>
        public static bool GetReading(out int lvl, out DateTime utc)
        {
            lock (sync) { lvl = level; utc = updatedUtc; }
            return lvl >= 0 && utc != DateTime.MinValue;
        }

        /// <summary>The charging flag of the last stored reading (callers check the reading's age).</summary>
        public static bool Charging { get { lock (sync) return charging; } }

        static string NameKey(string n)
        {
            return (n ?? "").Trim().Replace('’', '\'').Replace('‘', '\'').ToLowerInvariant();
        }

        /// <summary>UI thread, after a scan: puts the network reading on the paired phone (matched by its remembered
        /// key, else by name) or, when Bluetooth is off / the phone is not present, on a row with the same key and
        /// name. Never adds a second row. A live Bluetooth level wins over the network one.</summary>
        public static void Merge(List<Dev> list, Settings s, DateTime nowUtc)
        {
            if (list == null || s == null || !s.PhoneSyncEnabled) return;
            int lvl; DateTime upd;
            bool have = GetReading(out lvl, out upd);
            TimeSpan age = have ? nowUtc - upd : TimeSpan.MaxValue;
            if (age < TimeSpan.Zero) age = TimeSpan.Zero; // clock moved back
            bool expired = have && age >= ExpireAfter, stale = have && !expired && age >= StaleAfter;
            bool netCharging = have && !expired && !stale && Charging; // never a stale "charging"

            string want = NameKey(s.PhoneDeviceName);
            Dev m = null;
            if (!string.IsNullOrEmpty(s.PhoneDeviceKey))
                foreach (Dev d in list) if (string.Equals(d.Key, s.PhoneDeviceKey, StringComparison.OrdinalIgnoreCase)) { m = d; break; }
            if (m == null && want.Length > 0)
                foreach (Dev d in list) if (NameKey(d.Name) == want) { m = d; break; }
            if (m == null)
            {
                m = new Dev();
                m.Key = string.IsNullOrEmpty(s.PhoneDeviceKey) ? "net:phone" : s.PhoneDeviceKey;
                string custom;
                m.Name = s.Names.TryGetValue(m.Key, out custom) && custom.Length > 0 ? custom : (string.IsNullOrEmpty(s.PhoneDeviceName) ? "Phone" : s.PhoneDeviceName.Trim());
                m.Kind = Kind.Phone;
                list.Add(m);
            }
            else if (m.Key.StartsWith("bt:", StringComparison.OrdinalIgnoreCase)) s.PhoneDeviceKey = m.Key; // remembered for Bluetooth-off times
            if (m.Kind == Kind.Generic) m.Kind = Kind.Phone;
            m.Updated = upd;
            if (m.Connected && m.Level >= 0) { if (netCharging) m.Charging = true; return; } // live Bluetooth level wins; a fresh network charging flag still applies
            bool bt = m.Connected;
            m.Remote = !bt;      // "connected" only means "the phone reported over the network"
            m.Connected = true;  // keeps the row on the taskbar while Bluetooth is off
            m.Link = bt ? "Bluetooth · Home network" : "Home network";
            m.Charging = netCharging;
            if (have && !expired) { m.Level = lvl; m.Stale = stale; m.Note = null; }
            else { m.Level = -1; m.Stale = false; m.Note = have ? "No update from the phone for 24 hours" : "Waiting for the first update from the phone"; }
        }

        /// <summary>"Updated 5 min ago" etc. (UI language).</summary>
        public static string AgeText(DateTime utc, DateTime nowUtc)
        {
            if (utc == DateTime.MinValue) return Lang.T("not yet");
            TimeSpan a = nowUtc - utc;
            if (a.TotalMinutes < 1) return Lang.T("Updated just now");
            if (a.TotalMinutes < 60) return Lang.F("Updated {0} min ago", (int)a.TotalMinutes);
            if (a.TotalHours < 48) return Lang.F("Updated {0} h ago", (int)a.TotalHours);
            return Lang.F("Updated {0} days ago", (int)a.TotalDays);
        }

        /// <summary>Diagnostics line. Never contains the token.</summary>
        public static string Describe(Settings s)
        {
            int lvl; DateTime upd;
            bool have = GetReading(out lvl, out upd);
            bool on = s != null && s.PhoneSyncEnabled;
            string err = Error;
            return string.Format(CultureInfo.InvariantCulture,
                "phone (home network): enabled={0}, listening={1} on {2}:{3}, token={4}, target='{5}' key={6}, last={7}, requests ok={8} unauthorized={9} bad={10} dropped={11}{12}",
                on, Listening, BindAddress, Port, s != null && !string.IsNullOrEmpty(s.PhoneSyncToken) ? "set (hidden)" : "not set",
                s == null ? "" : s.PhoneDeviceName, s == null || string.IsNullOrEmpty(s.PhoneDeviceKey) ? "-" : s.PhoneDeviceKey,
                have ? lvl.ToString(CultureInfo.InvariantCulture) + "%" + (Charging ? " charging" : "") + " at " + upd.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "none",
                Interlocked.Read(ref okCount), Interlocked.Read(ref deniedCount), Interlocked.Read(ref badCount), Interlocked.Read(ref droppedCount),
                string.IsNullOrEmpty(err) ? "" : ", error=" + err);
        }
    }

    internal static class Scanner
    {
        const int DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4, DIGCF_DEVICEINTERFACE = 0x10;
        const int HIDP_STATUS_SUCCESS = 0x00110000;
        static readonly IntPtr INVALID = new IntPtr(-1);

        static readonly Guid FmtBattery = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5");   // pid 2: battery level (BYTE)
        static readonly Guid FmtConnected = new Guid("83DA6326-97A6-4088-9453-A1923F573B29"); // pid 15: device connected (BOOLEAN)
        static readonly Guid FmtContainer = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"); // pid 2: container id
        static readonly Guid FmtName = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0");      // pid 14 friendly name, pid 2 description
        static readonly Guid FmtBt = new Guid("2BD67D8B-8BEB-48D5-87E0-6CDA3428040A");        // pid 1 address, pid 10 class of device
        static readonly Guid FmtCategory = new Guid("78C34FC8-104A-4ACA-9EA4-524D52996E57");  // pid 90 container category
        static readonly Guid LocalMachine = new Guid("00000000-0000-0000-FFFF-FFFFFFFFFFFF");

        [StructLayout(LayoutKind.Sequential)] struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)] struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)] struct DEVPROPKEY { public Guid fmtid; public uint pid; }
        [StructLayout(LayoutKind.Sequential)]
        struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
                NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
                NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            public int dwSize; public bool fReturnAuthenticated, fReturnRemembered, fReturnUnknown, fReturnConnected, fIssueInquiry;
            public byte cTimeoutMultiplier; public IntPtr hRadio;
        }
        [StructLayout(LayoutKind.Sequential)] struct SYSTEMTIME { public short a, b, c, d, e, f, g, h; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct BLUETOOTH_DEVICE_INFO
        {
            public int dwSize; public ulong Address; public uint ClassOfDevice;
            public bool fConnected, fRemembered, fAuthenticated; public SYSTEMTIME LastSeen, LastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string enumerator, IntPtr parent, int flags);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string enumerator, IntPtr parent, int flags);
        [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInfo(IntPtr set, int idx, ref SP_DEVINFO_DATA d);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA d, StringBuilder id, int size, out int req);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetupDiGetDeviceProperty(IntPtr set, ref SP_DEVINFO_DATA d, ref DEVPROPKEY key, out uint type, byte[] buf, int size, out int req, int flags);
        [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr d, ref Guid g, int idx, ref SP_DEVICE_INTERFACE_DATA did);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA did, IntPtr detail, int size, out int req, IntPtr d);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
        [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
        [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr pp);
        [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr pp);
        [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr pp, out HIDP_CAPS caps);
        [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int type, byte[] caps, ref ushort len, IntPtr pp);
        [DllImport("hid.dll")] static extern int HidP_GetUsageValue(int type, ushort page, ushort link, ushort usage, out uint value, IntPtr pp, byte[] report, int len);
        [DllImport("hid.dll")] static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buf, int len);
        [DllImport("hid.dll")] static extern bool HidD_GetInputReport(SafeFileHandle h, byte[] buf, int len);
        [DllImport("hid.dll", CharSet = CharSet.Unicode)] static extern bool HidD_GetProductString(SafeFileHandle h, StringBuilder sb, int len);
        [DllImport("hid.dll", CharSet = CharSet.Unicode)] static extern bool HidD_GetManufacturerString(SafeFileHandle h, StringBuilder sb, int len);
        [DllImport("BluetoothApis.dll", SetLastError = true)] static extern IntPtr BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS p, ref BLUETOOTH_DEVICE_INFO info);
        [DllImport("BluetoothApis.dll", SetLastError = true)] static extern bool BluetoothFindNextDevice(IntPtr f, ref BLUETOOTH_DEVICE_INFO info);
        [DllImport("BluetoothApis.dll")] static extern bool BluetoothFindDeviceClose(IntPtr f);

        // Known 2.4 GHz receivers. WiredPid = the same mouse on its USB cable (charging). StatusFallback != null marks a
        // receiver that speaks the X3 status protocol (X3Protocol); it is the path part of the status collection, used
        // only when the collection's caps cannot be read (the caps check, usage page 0x000A / usage 0, is the real test).
        sealed class Receiver
        {
            public string Vid, Pid, WiredPid, Name, StatusFallback;
            public Receiver(string v, string p, string wired, string n, string fallback) { Vid = v; Pid = p; WiredPid = wired; Name = n; StatusFallback = fallback; }
        }
        static readonly Receiver[] Receivers =
        {
            new Receiver("1D57", "FA60", "FA61", "Attack Shark X3", "&mi_02&col03"),
            new Receiver("25A7", "FA17", null, "Receiver 25A7:FA17", null),
        };
        static readonly Dictionary<string, bool> statusCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        sealed class HidBatt
        {
            public string Path, Product, Key; public int Type; public byte ReportId;
            public ushort Page, Usage, Link; public int LMin, LMax, ReportLen;
        }
        static Dictionary<string, HidBatt> hidCache = new Dictionary<string, HidBatt>(StringComparer.OrdinalIgnoreCase);
        static readonly byte[] pbuf = new byte[4096];

        /// <summary>One scan of all sources. statusWaitMs > 0 (diagnostics / preview, one-shot processes) waits up to
        /// that long for the first X3 status report; the widget passes 0 and rescans when the reader reports.</summary>
        public static List<Dev> Scan(StringBuilder diag, int statusWaitMs)
        {
            var list = new List<Dev>();
            try { ScanBluetooth(list, diag); }
            catch (Exception ex) { if (diag != null) diag.AppendLine("Bluetooth scan error: " + ex.Message); }
            try { ScanSystemBattery(list, diag); }
            catch (Exception ex) { if (diag != null) diag.AppendLine("System battery error: " + ex.Message); }
            try { ScanHid(list, statusWaitMs, diag); }
            catch (Exception ex) { if (diag != null) diag.AppendLine("HID scan error: " + ex.Message); }
            return list;
        }

        // ---- (1) Bluetooth: PnP battery property + connection state ----
        sealed class BtNode { public string Id, Name, Address; public bool Le; public Guid Container; public uint Cod; public int ConnProp; public string[] Category; }

        static void ScanBluetooth(List<Dev> list, StringBuilder diag)
        {
            var api = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var apiCod = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            ClassicDevices(api, apiCod, diag);

            var batt = new Dictionary<Guid, int>();
            var nodes = new List<BtNode>();
            var loose = new List<Dev>();
            if (diag != null) diag.AppendLine("[1] Bluetooth / PnP battery property {104EA319-6EE2-4701-BD47-8DDBF425BBE5},2");
            IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_PRESENT);
            if (set == INVALID) return;
            int total = 0;
            try
            {
                var d = new SP_DEVINFO_DATA(); d.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                var sb = new StringBuilder(1024);
                for (int i = 0; SetupDiEnumDeviceInfo(set, i, ref d); i++)
                {
                    total++;
                    int req; sb.Length = 0;
                    if (!SetupDiGetDeviceInstanceId(set, ref d, sb, sb.Capacity, out req)) continue;
                    string id = sb.ToString();
                    bool le = id.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase);
                    bool isDev = le || id.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase);
                    int level = PropByte(set, ref d, FmtBattery, 2);
                    if (level < 0 && !isDev) continue;
                    Guid container = PropGuid(set, ref d, FmtContainer, 2);
                    if (level >= 0)
                    {
                        if (level > 100) level = 100;
                        if (diag != null) diag.AppendLine("    battery property " + level + "% on " + id);
                        if (container != Guid.Empty && container != LocalMachine)
                        {
                            if (!batt.ContainsKey(container)) batt[container] = level;
                        }
                        else if (!isDev)
                        {
                            var ld = new Dev();
                            ld.Key = "pnp:" + id; ld.Kind = Kind.Generic; ld.Link = "Device"; ld.Connected = true; ld.Level = level;
                            ld.Name = PropString(set, ref d, FmtName, 14) ?? PropString(set, ref d, FmtName, 2) ?? id;
                            loose.Add(ld);
                        }
                    }
                    if (isDev)
                    {
                        var n = new BtNode();
                        n.Id = id; n.Le = le; n.Container = container;
                        n.Name = PropString(set, ref d, FmtName, 14) ?? PropString(set, ref d, FmtName, 2) ?? "Bluetooth device";
                        n.Address = PropString(set, ref d, FmtBt, 1) ?? AddressFromId(id);
                        n.Cod = PropUInt(set, ref d, FmtBt, 10);
                        n.ConnProp = PropBool(set, ref d, FmtConnected, 15);
                        n.Category = PropStringList(set, ref d, FmtCategory, 90);
                        nodes.Add(n);
                    }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            if (diag != null)
            {
                diag.AppendLine("    present devnodes scanned: " + total + ", devnodes with battery property: " + batt.Count + (loose.Count > 0 ? " (+" + loose.Count + " standalone)" : ""));
                diag.AppendLine("    Bluetooth device nodes: " + nodes.Count);
            }

            var byAddr = new Dictionary<string, Dev>(StringComparer.OrdinalIgnoreCase);
            foreach (BtNode n in nodes)
            {
                string addr = (n.Address ?? "").Replace(":", "").ToUpperInvariant();
                if (addr.Length == 0) addr = n.Id;
                bool apiConn = false;
                bool hasApi = !n.Le && api.TryGetValue(addr, out apiConn);
                bool conn = (hasApi && apiConn) || n.ConnProp == 1;
                int level;
                if (!batt.TryGetValue(n.Container, out level)) level = -1;
                uint cod = n.Cod, c2;
                if (cod == 0 && apiCod.TryGetValue(addr, out c2)) cod = c2;
                Kind k = KindFrom(n.Category, cod, n.Name);
                if (diag != null)
                    diag.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "    BT {0,-7} '{1}' addr={2} cod=0x{3:X6} category={4} kind={5} connected(prop)={6} connected(BluetoothAPIs)={7} battery={8}",
                        n.Le ? "LE" : "classic", n.Name, addr, cod, n.Category == null ? "-" : string.Join(",", n.Category), k,
                        n.ConnProp < 0 ? "n/a" : (n.ConnProp == 1 ? "true" : "false"),
                        hasApi ? (apiConn ? "true" : "false") : "n/a", level < 0 ? "not reported" : level + "%"));
                Dev e;
                if (byAddr.TryGetValue(addr, out e))
                {
                    e.Connected |= conn;
                    if (e.Level < 0) e.Level = level;
                    if (e.Kind == Kind.Generic) e.Kind = k;
                    continue;
                }
                e = new Dev();
                e.Key = "bt:" + addr; e.Name = n.Name; e.Kind = k; e.Link = n.Le ? "Bluetooth LE" : "Bluetooth";
                e.Connected = conn; e.Level = level;
                byAddr[addr] = e;
                list.Add(e);
            }
            list.AddRange(loose);
        }

        static void ClassicDevices(Dictionary<string, bool> api, Dictionary<string, uint> cod, StringBuilder diag)
        {
            try
            {
                var p = new BLUETOOTH_DEVICE_SEARCH_PARAMS();
                p.dwSize = Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_SEARCH_PARAMS));
                p.fReturnAuthenticated = true; p.fReturnRemembered = true; p.fReturnConnected = true;
                var info = new BLUETOOTH_DEVICE_INFO(); info.dwSize = Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_INFO));
                IntPtr f = BluetoothFindFirstDevice(ref p, ref info);
                if (f == IntPtr.Zero)
                {
                    if (diag != null) diag.AppendLine("    BluetoothFindFirstDevice: no devices (error " + Marshal.GetLastWin32Error() + ")");
                    return;
                }
                try
                {
                    do
                    {
                        string a = info.Address.ToString("X12");
                        api[a] = info.fConnected; cod[a] = info.ClassOfDevice;
                        info = new BLUETOOTH_DEVICE_INFO(); info.dwSize = Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_INFO));
                    } while (BluetoothFindNextDevice(f, ref info));
                }
                finally { BluetoothFindDeviceClose(f); }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        static string AddressFromId(string id)
        {
            int i = id.IndexOf("DEV_", StringComparison.OrdinalIgnoreCase);
            if (i >= 0 && id.Length >= i + 16) return id.Substring(i + 4, 12);
            return null;
        }

        static Kind KindFrom(string[] cat, uint cod, string name)
        {
            if (cat != null)
                foreach (string c in cat)
                {
                    string l = c.ToLowerInvariant();
                    if (l.Contains("mouse")) return Kind.Mouse;
                    if (l.Contains("keyboard")) return Kind.Keyboard;
                    if (l.Contains("gaming") || l.Contains("gamepad") || l.Contains("controller")) return Kind.Gamepad;
                    if (l.Contains("phone")) return Kind.Phone;
                    if (l.Contains("headphone") || l.Contains("headset") || l.Contains("earbud")) return Kind.Headset;
                    if (l.Contains("speaker")) return Kind.Speaker;
                    if (l.Contains("watch") || l.Contains("wearable")) return Kind.Watch;
                    if (l.Contains("computer")) return Kind.Computer;
                }
            if (cod != 0)
            {
                uint major = (cod >> 8) & 0x1F, minor = (cod >> 2) & 0x3F;
                switch (major)
                {
                    case 1: return Kind.Computer;
                    case 2: return Kind.Phone;
                    case 4: return (minor == 5 || minor == 7 || minor == 8 || minor == 10) ? Kind.Speaker : Kind.Headset;
                    case 5:
                        {
                            uint low = minor & 0x0F, hi = (minor >> 4) & 0x3;
                            if (low == 1 || low == 2) return Kind.Gamepad;
                            if (hi == 2) return Kind.Mouse;
                            if (hi == 1 || hi == 3) return Kind.Keyboard;
                            break;
                        }
                    case 7: return Kind.Watch;
                }
            }
            string n = (name ?? "").ToLowerInvariant();
            if (n.Contains("mouse")) return Kind.Mouse;
            if (n.Contains("keyboard") || n.Contains("keys")) return Kind.Keyboard;
            if (n.Contains("controller") || n.Contains("gamepad") || n.Contains("xbox") || n.Contains("dualsense") || n.Contains("dualshock")) return Kind.Gamepad;
            if (n.Contains("buds") || n.Contains("pods") || n.Contains("headphone") || n.Contains("headset") || n.Contains("earphone")) return Kind.Headset;
            if (n.Contains("speaker") || n.Contains("soundbar")) return Kind.Speaker;
            if (n.Contains("watch")) return Kind.Watch;
            if (n.Contains("phone") || n.Contains("galaxy") || n.Contains("pixel")) return Kind.Phone;
            return Kind.Generic;
        }

        static int Prop(IntPtr set, ref SP_DEVINFO_DATA d, Guid fmt, uint pid, out uint type)
        {
            var key = new DEVPROPKEY(); key.fmtid = fmt; key.pid = pid;
            int req;
            if (!SetupDiGetDeviceProperty(set, ref d, ref key, out type, pbuf, pbuf.Length, out req, 0)) return -1;
            return req;
        }
        static int PropByte(IntPtr set, ref SP_DEVINFO_DATA d, Guid fmt, uint pid)
        {
            uint t; int n = Prop(set, ref d, fmt, pid, out t);
            return (n >= 1 && (t == 0x3 || t == 0x2)) ? pbuf[0] : -1;
        }
        static int PropBool(IntPtr set, ref SP_DEVINFO_DATA d, Guid fmt, uint pid)
        {
            uint t; int n = Prop(set, ref d, fmt, pid, out t);
            return (n >= 1 && t == 0x11) ? (pbuf[0] != 0 ? 1 : 0) : -1;
        }
        static uint PropUInt(IntPtr set, ref SP_DEVINFO_DATA d, Guid fmt, uint pid)
        {
            uint t; int n = Prop(set, ref d, fmt, pid, out t);
            return (n >= 4 && (t == 0x7 || t == 0x6)) ? BitConverter.ToUInt32(pbuf, 0) : 0;
        }
        static Guid PropGuid(IntPtr set, ref SP_DEVINFO_DATA d, Guid fmt, uint pid)
        {
            uint t; int n = Prop(set, ref d, fmt, pid, out t);
            if (n < 16 || t != 0xD) return Guid.Empty;
            byte[] b = new byte[16]; Array.Copy(pbuf, b, 16);
            return new Guid(b);
        }
        static string PropString(IntPtr set, ref SP_DEVINFO_DATA d, Guid fmt, uint pid)
        {
            uint t; int n = Prop(set, ref d, fmt, pid, out t);
            if (n < 2 || t != 0x12) return null;
            string s = Encoding.Unicode.GetString(pbuf, 0, n).TrimEnd('\0').Trim();
            return s.Length > 0 ? s : null;
        }
        static string[] PropStringList(IntPtr set, ref SP_DEVINFO_DATA d, Guid fmt, uint pid)
        {
            uint t; int n = Prop(set, ref d, fmt, pid, out t);
            if (n < 2 || t != 0x2012) return null;
            return Encoding.Unicode.GetString(pbuf, 0, n).Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        // ---- (2) Internal (laptop) battery ----
        static void ScanSystemBattery(List<Dev> list, StringBuilder diag)
        {
            Native.SYSTEM_POWER_STATUS ps;
            if (!Native.GetSystemPowerStatus(out ps)) return;
            bool present = ps.BatteryFlag != 128 && ps.BatteryFlag != 255 && ps.BatteryLifePercent <= 100;
            if (diag != null)
                diag.AppendLine(string.Format("[2] GetSystemPowerStatus: ACLine={0} BatteryFlag={1} Percent={2} -> {3}",
                    ps.ACLineStatus, ps.BatteryFlag, ps.BatteryLifePercent, present ? "battery present" : "no system battery"));
            if (!present) return;
            var d = new Dev();
            d.Key = "sys:battery"; d.Name = "This PC"; d.Kind = Kind.Computer; d.Link = "Internal battery";
            d.Connected = true; d.Level = ps.BatteryLifePercent; d.Charging = (ps.BatteryFlag & 8) != 0;
            list.Add(d);
        }

        // ---- (3) HID: known 2.4 GHz receivers + standard HID battery usages ----
        static void ScanHid(List<Dev> list, int statusWaitMs, StringBuilder diag)
        {
            Guid g; HidD_GetHidGuid(out g);
            List<string> paths = InterfacePaths(g);
            if (diag != null) diag.AppendLine("[3] HID: " + paths.Count + " HID collections present");

            foreach (Receiver r in Receivers)
            {
                string tag = ("vid_" + r.Vid + "&pid_" + r.Pid).ToLowerInvariant();
                string wtag = r.WiredPid == null ? null : ("vid_" + r.Vid + "&pid_" + r.WiredPid).ToLowerInvariant();
                string rxKey = r.Vid + ":" + r.Pid, wiredKey = r.WiredPid == null ? null : r.Vid + ":" + r.WiredPid;
                int count = 0, wired = 0;
                var status = new List<KeyValuePair<string, string>>(); // path, "VID:PID"
                foreach (string p in paths)
                {
                    string lp = p.ToLowerInvariant();
                    bool rx = lp.Contains(tag), wd = wtag != null && lp.Contains(wtag);
                    if (!rx && !wd) continue;
                    if (rx) count++; else wired++;
                    if (r.StatusFallback != null && IsStatusCollection(p, r.StatusFallback))
                        status.Add(new KeyValuePair<string, string>(p, rx ? rxKey : wiredKey));
                    if (diag != null) DiagCollection(diag, p);
                }
                if (count == 0 && wired == 0)
                {
                    if (diag != null) diag.AppendLine("    receiver " + rxKey + " (" + r.Name + "): not present");
                    continue;
                }
                var d = new Dev();
                d.Key = "hid:" + rxKey; d.Name = r.Name; d.Kind = Kind.Mouse; d.Link = count > 0 ? "2.4 GHz" : "USB / 2.4 GHz";
                d.Connected = true;
                d.Charging = wired > 0; // the mouse on its USB cable appears as the wired PID: it is charging
                if (r.StatusFallback == null) d.Note = "Receiver present \u00B7 battery not readable (vendor protocol)";
                else
                {
                    foreach (KeyValuePair<string, string> s in status) X3Monitor.Ensure(s.Key, s.Value);
                    if (statusWaitMs > 0 && status.Count > 0) X3Monitor.WaitForReport(statusWaitMs, rxKey, wiredKey);
                    if (!X3Monitor.Apply(d, rxKey, wiredKey)) d.Note = "Receiver present \u00B7 waiting for the mouse";
                    if (d.Charging) d.Asleep = false;
                    if (diag != null)
                    {
                        diag.AppendLine("    status collection(s) of " + r.Name + ": " + status.Count + (wired > 0 ? ", wired (charging) PID " + r.WiredPid + " present" : ""));
                        diag.Append(X3Monitor.Describe());
                        diag.AppendLine("    -> " + (d.Level < 0 ? "no battery report yet" : d.Level + "%" + (d.Asleep ? " (asleep, last reading)" : " (awake)")) + (d.Charging ? ", charging" : ""));
                    }
                }
                list.Add(d);
            }

            // Standard HID battery usages (Generic Device Controls 0x06/0x20 Battery Strength,
            // Battery System 0x85/0x64-0x65 state of charge). Read with a plain GET only.
            var fresh = new Dictionary<string, HidBatt>(StringComparer.OrdinalIgnoreCase);
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int stdFound = 0;
            foreach (string p in paths)
            {
                string lp = p.ToLowerInvariant();
                if (lp.Contains("{00001124-") || lp.Contains("{00001812-")) continue; // Bluetooth HID: covered by [1]
                HidBatt hb;
                if (!hidCache.TryGetValue(p, out hb)) hb = ProbeHidBattery(p);
                fresh[p] = hb;
                if (hb == null) continue;
                stdFound++;
                if (!seenKeys.Add(hb.Key)) continue;
                int lvl = ReadHidBattery(hb);
                var d = new Dev();
                d.Key = hb.Key; d.Name = hb.Product; d.Kind = Kind.Generic; d.Link = "USB / 2.4 GHz";
                d.Connected = true; d.Level = lvl; d.Note = lvl < 0 ? "Battery report unavailable" : null;
                list.Add(d);
                if (diag != null) diag.AppendLine("    standard HID battery usage on " + p + " -> " + (lvl < 0 ? "read failed" : lvl + "%"));
            }
            hidCache = fresh;
            if (diag != null && stdFound == 0) diag.AppendLine("    no HID collection declares a standard battery usage (0x06/0x20 or 0x85)");
        }

        static void DiagCollection(StringBuilder diag, string path)
        {
            using (SafeFileHandle h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) { diag.AppendLine("    " + path + " (cannot open)"); return; }
                var sb = new StringBuilder(256);
                string prod = HidD_GetProductString(h, sb, 512) ? sb.ToString() : "?";
                sb.Length = 0;
                string man = HidD_GetManufacturerString(h, sb, 512) ? sb.ToString() : "?";
                IntPtr pp;
                string caps = "";
                if (HidD_GetPreparsedData(h, out pp))
                {
                    HIDP_CAPS c;
                    if (HidP_GetCaps(pp, out c) == HIDP_STATUS_SUCCESS)
                        caps = string.Format("page=0x{0:X4} usage=0x{1:X4} in={2} out={3} feature={4}", c.UsagePage, c.Usage, c.InputReportByteLength, c.OutputReportByteLength, c.FeatureReportByteLength);
                    HidD_FreePreparsedData(pp);
                }
                int k = path.IndexOf("#{", StringComparison.Ordinal);
                diag.AppendLine("    " + (k > 0 ? path.Substring(0, k) : path) + "  '" + prod + "' by '" + man + "'  " + caps);
            }
        }

        static List<string> InterfacePaths(Guid g)
        {
            var res = new List<string>();
            IntPtr set = SetupDiGetClassDevs(ref g, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == INVALID) return res;
            try
            {
                var did = new SP_DEVICE_INTERFACE_DATA(); did.cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
                for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref did); i++)
                {
                    int req;
                    SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    if (req <= 0) continue;
                    IntPtr buf = Marshal.AllocHGlobal(req);
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                        if (SetupDiGetDeviceInterfaceDetail(set, ref did, buf, req, out req, IntPtr.Zero))
                            res.Add(Marshal.PtrToStringUni(IntPtr.Add(buf, 4)));
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return res;
        }

        // Status collection test by caps (cached per path). Falls back to the known path part only when the caps
        // cannot be read; a fallback answer is not cached, so the caps are tried again next scan.
        static bool IsStatusCollection(string path, string fallback)
        {
            bool v;
            lock (statusCache) if (statusCache.TryGetValue(path, out v)) return v;
            bool capsRead;
            v = X3Monitor.IsStatusCollection(path, out capsRead);
            if (!capsRead) return path.IndexOf(fallback, StringComparison.OrdinalIgnoreCase) >= 0;
            lock (statusCache) statusCache[path] = v;
            return v;
        }

        static HidBatt ProbeHidBattery(string path)
        {
            using (SafeFileHandle h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                IntPtr pp;
                if (!HidD_GetPreparsedData(h, out pp)) return null;
                try
                {
                    HIDP_CAPS c;
                    if (HidP_GetCaps(pp, out c) != HIDP_STATUS_SUCCESS) return null;
                    HidBatt r = FindBatteryCap(pp, 2, c.NumberFeatureValueCaps, c.FeatureReportByteLength)
                             ?? FindBatteryCap(pp, 0, c.NumberInputValueCaps, c.InputReportByteLength);
                    if (r == null) return null;
                    r.Path = path;
                    var sb = new StringBuilder(256);
                    string vp = VidPid(path);
                    r.Product = HidD_GetProductString(h, sb, 512) && sb.Length > 0 ? sb.ToString() : "HID device " + vp;
                    r.Key = "hidstd:" + vp;
                    return r;
                }
                finally { HidD_FreePreparsedData(pp); }
            }
        }

        static HidBatt FindBatteryCap(IntPtr pp, int type, int count, int reportLen)
        {
            if (count <= 0 || reportLen <= 0) return null;
            ushort n = (ushort)count;
            byte[] caps = new byte[72 * n];
            if (HidP_GetValueCaps(type, caps, ref n, pp) != HIDP_STATUS_SUCCESS) return null;
            for (int i = 0; i < n; i++)
            {
                int o = i * 72;
                ushort page = BitConverter.ToUInt16(caps, o);
                bool range = caps[o + 12] != 0;
                ushort u1 = BitConverter.ToUInt16(caps, o + 56), u2 = range ? BitConverter.ToUInt16(caps, o + 58) : u1;
                ushort hit = 0;
                if (page == 0x06 && u1 <= 0x20 && 0x20 <= u2) hit = 0x20;
                else if (page == 0x85 && u1 <= 0x65 && 0x65 <= u2) hit = 0x65;
                else if (page == 0x85 && u1 <= 0x64 && 0x64 <= u2) hit = 0x64;
                if (hit == 0) continue;
                var r = new HidBatt();
                r.Type = type; r.ReportId = caps[o + 2]; r.Page = page; r.Usage = hit;
                r.Link = BitConverter.ToUInt16(caps, o + 6);
                r.LMin = BitConverter.ToInt32(caps, o + 40); r.LMax = BitConverter.ToInt32(caps, o + 44);
                r.ReportLen = reportLen;
                return r;
            }
            return null;
        }

        static int ReadHidBattery(HidBatt b)
        {
            using (SafeFileHandle h = CreateFile(b.Path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return -1;
                IntPtr pp;
                if (!HidD_GetPreparsedData(h, out pp)) return -1;
                try
                {
                    byte[] rep = new byte[b.ReportLen];
                    rep[0] = b.ReportId;
                    bool ok = b.Type == 2 ? HidD_GetFeature(h, rep, rep.Length) : HidD_GetInputReport(h, rep, rep.Length);
                    if (!ok) return -1;
                    uint v;
                    if (HidP_GetUsageValue(b.Type, b.Page, b.Link, b.Usage, out v, pp, rep, rep.Length) != HIDP_STATUS_SUCCESS) return -1;
                    int span = b.LMax - b.LMin;
                    int pct = span > 0 ? (int)(((long)v - b.LMin) * 100 / span) : (int)v;
                    return Math.Max(0, Math.Min(100, pct));
                }
                finally { HidD_FreePreparsedData(pp); }
            }
        }

        static string VidPid(string path)
        {
            string lp = path.ToUpperInvariant();
            int v = lp.IndexOf("VID_", StringComparison.Ordinal), p = lp.IndexOf("PID_", StringComparison.Ordinal);
            if (v >= 0 && p >= 0 && lp.Length >= v + 8 && lp.Length >= p + 8) return lp.Substring(v + 4, 4) + ":" + lp.Substring(p + 4, 4);
            return "unknown";
        }
    }

    // ------------------------------------------------------------------------
    // Taskbar geometry, Start button location (UI Automation via COM), fullscreen
    // ------------------------------------------------------------------------
    internal struct TaskbarInfo
    {
        public IntPtr Hwnd, Monitor;
        public Rectangle Rect, Screen;
        public bool Horizontal, Top;
    }

    internal static class Taskbar
    {
        public static TaskbarInfo Get(string monitorName)
        {
            Screen scr = Screen.PrimaryScreen;
            if (!string.IsNullOrEmpty(monitorName))
                foreach (Screen s in Screen.AllScreens)
                    if (string.Equals(s.DeviceName, monitorName, StringComparison.OrdinalIgnoreCase)) { scr = s; break; }
            var t = new TaskbarInfo();
            t.Screen = scr.Bounds;
            Native.RECT r;
            IntPtr h = Native.FindWindow("Shell_TrayWnd", null);
            if (h != IntPtr.Zero && Native.GetWindowRect(h, out r) && scr.Bounds.Contains(Center(r.ToRect())))
            { t.Hwnd = h; t.Rect = r.ToRect(); }
            else
            {
                IntPtr s2 = IntPtr.Zero;
                while ((s2 = Native.FindWindowEx(IntPtr.Zero, s2, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
                    if (Native.GetWindowRect(s2, out r) && scr.Bounds.Contains(Center(r.ToRect()))) { t.Hwnd = s2; t.Rect = r.ToRect(); break; }
            }
            Native.RECT sr = Native.RECT.From(scr.Bounds);
            t.Monitor = Native.MonitorFromRect(ref sr, 2);
            float sc = Scale(t.Monitor);
            Rectangle clip = Rectangle.Intersect(t.Rect, scr.Bounds);
            if (t.Hwnd == IntPtr.Zero || Math.Min(clip.Width, clip.Height) < (int)(24 * sc))
            {
                // No taskbar on this display or it is auto-hidden: use a virtual bar at the bottom.
                int th = (int)(48 * sc);
                clip = new Rectangle(scr.Bounds.Left, scr.Bounds.Bottom - th, scr.Bounds.Width, th);
            }
            t.Rect = clip;
            t.Horizontal = clip.Width >= clip.Height;
            t.Top = t.Horizontal && clip.Top <= scr.Bounds.Top + 2 && clip.Bottom < scr.Bounds.Bottom - 2;
            return t;
        }

        static Point Center(Rectangle r) { return new Point(r.Left + r.Width / 2, r.Top + r.Height / 2); }

        public static float Scale(IntPtr mon)
        {
            try
            {
                uint x, y;
                if (mon != IntPtr.Zero && Native.GetDpiForMonitor(mon, 0, out x, out y) == 0 && x > 0) return x / 96f;
            }
            catch (Exception) { }
            return 1f;
        }

        public static bool Centered()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"))
                {
                    object v = k == null ? null : k.GetValue("TaskbarAl");
                    return !(v is int) || (int)v != 0;
                }
            }
            catch (Exception) { return true; }
        }

        public static Rectangle ChildRect(IntPtr taskbar, string cls)
        {
            if (taskbar == IntPtr.Zero) return Rectangle.Empty;
            IntPtr c = Native.FindWindowEx(taskbar, IntPtr.Zero, cls, null);
            Native.RECT r;
            if (c != IntPtr.Zero && Native.GetWindowRect(c, out r) && r.Right > r.Left) return r.ToRect();
            return Rectangle.Empty;
        }
    }

    internal static class ShellLocator
    {
        [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomation
        {
            void CompareElements(); void CompareRuntimeIds(); void GetRootElement();
            [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement element);
            void ElementFromPoint(); void GetFocusedElement(); void GetRootElementBuildCache(); void ElementFromHandleBuildCache();
            void ElementFromPointBuildCache(); void GetFocusedElementBuildCache(); void CreateTreeWalker(); void ControlViewWalker();
            void ContentViewWalker(); void RawViewWalker(); void RawViewCondition(); void ControlViewCondition(); void ContentViewCondition();
            void CreateCacheRequest(); void CreateTrueCondition(); void CreateFalseCondition();
            [PreserveSig] int CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, out IUIAutomationCondition condition);
        }
        [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationElement
        {
            void SetFocus(); void GetRuntimeId();
            [PreserveSig] int FindFirst(int scope, IUIAutomationCondition condition, out IUIAutomationElement found);
            void FindAll(); void FindFirstBuildCache(); void FindAllBuildCache(); void BuildUpdatedCache();
            [PreserveSig] int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object value);
        }
        [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IUIAutomationCondition { }

        static IUIAutomation uia;
        const int AutomationIdProperty = 30011, BoundingRectangleProperty = 30001, TreeScopeDescendants = 4;

        // Called from a background (MTA) thread: cross-process UIA calls never block the UI thread.
        public static void Find(IntPtr taskbar, out Rectangle start, out Rectangle tray)
        {
            start = Rectangle.Empty; tray = Rectangle.Empty;
            if (taskbar == IntPtr.Zero) return;
            if (uia == null) uia = (IUIAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")));
            IUIAutomationElement root;
            if (uia.ElementFromHandle(taskbar, out root) != 0 || root == null) return;
            try
            {
                start = FindRect(root, "StartButton");
                tray = FindRect(root, "SystemTrayIcon");
            }
            finally { Marshal.ReleaseComObject(root); }
        }

        static Rectangle FindRect(IUIAutomationElement root, string automationId)
        {
            IUIAutomationCondition c;
            if (uia.CreatePropertyCondition(AutomationIdProperty, automationId, out c) != 0 || c == null) return Rectangle.Empty;
            IUIAutomationElement e = null;
            try
            {
                if (root.FindFirst(TreeScopeDescendants, c, out e) != 0 || e == null) return Rectangle.Empty;
                object v;
                if (e.GetCurrentPropertyValue(BoundingRectangleProperty, out v) != 0) return Rectangle.Empty;
                double[] a = v as double[];
                if (a == null || a.Length < 4 || a[2] <= 0 || a[3] <= 0) return Rectangle.Empty;
                return new Rectangle((int)a[0], (int)a[1], (int)a[2], (int)a[3]);
            }
            finally
            {
                if (e != null) Marshal.ReleaseComObject(e);
                Marshal.ReleaseComObject(c);
            }
        }
    }

    // Fullscreen classification. Hide modes: 0 "Games only" (default), 1 "Any app", 2 "Never".
    //  * SHQueryUserNotificationState 3 (Direct3D exclusive fullscreen) or 4 (presentation mode): hide.
    //  * 2 (a fullscreen "busy" window) or a foreground window covering the widget's monitor: hide only when
    //    the foreground process is NOT on the non-game list (browsers, editors, the Claude app, Explorer...).
    // Called only from events (foreground change, ABN_FULLSCREENAPP, rude-app shell hook, 1.2 s one-shot
    // re-check, the 60 s poll); the process name comes from a Toolhelp snapshot (no handle is ever opened to
    // a game) and only when a fullscreen window is actually in front, cached per process id.
    internal enum FsReason { None, Game, Direct3D, Presentation, App }

    internal static class Fullscreen
    {
        public const string DefaultNonGame = "claude;chrome;msedge;opera;opera_gx;firefox;brave;code;devenv;discord;spotify;explorer;notepad;windowsterminal";
        /// <summary>Test switch (--fs-sim name): replaces the foreground process name used for the decision.</summary>
        public static string SimulatedProcess;
        static uint cachePid; static string cacheName;

        /// <summary>Pure decision (unit-tested). state = SHQueryUserNotificationState (-1 unknown); busy = state 2
        /// or a fullscreen foreground window on the widget's monitor; proc = foreground process (null unknown).</summary>
        public static FsReason Decide(int mode, int state, bool busy, string proc, string nonGame, string windowClass = null)
        {
            if (mode == 2) return FsReason.None;
            if (state == 3) return FsReason.Direct3D;
            if (state == 4) return FsReason.Presentation;
            // Shell UI is never a game or an app, whatever the non-game list says: Quick Settings (its sound flyout
            // announces fullscreen) and Explorer's monitor-sized hosts, e.g. XamlExplorerHostIslandWindow while a
            // taskbar preview's thumbnail button (mute, next track...) is pressed.
            if (IsShellSurface(proc, windowClass)) return FsReason.None;
            if (!busy && state != 2) return FsReason.None;
            if (mode == 1) return FsReason.App;
            return IsNonGame(proc, nonGame) ? FsReason.None : FsReason.Game;
        }

        public static string Normalize(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            string n = name.Trim().ToLowerInvariant();
            int slash = n.LastIndexOfAny(new[] { '\\', '/' });
            if (slash >= 0) n = n.Substring(slash + 1);
            if (n.EndsWith(".exe", StringComparison.Ordinal)) n = n.Substring(0, n.Length - 4);
            return n;
        }

        /// <summary>Quick Settings, or an explorer.exe window other than File Explorer (taskbar previews, Task View...).</summary>
        public static bool IsShellSurface(string proc, string windowClass)
        {
            if (windowClass == "ControlCenterWindow") return true;
            return Normalize(proc) == "explorer" && !string.IsNullOrEmpty(windowClass) && windowClass != "CabinetWClass";
        }

        public static bool IsNonGame(string proc, string nonGame)
        {
            string p = Normalize(proc);
            if (p.Length == 0 || string.IsNullOrEmpty(nonGame)) return false;
            foreach (string item in nonGame.Split(';', ',', '\n'))
                if (Normalize(item) == p) return true;
            return false;
        }

        /// <summary>Gathers the shell state and decides. proc receives the foreground process when relevant.</summary>
        public static FsReason Detect(IntPtr self, IntPtr widgetMonitor, int mode, string nonGame, out string proc)
        {
            proc = null;
            if (mode == 2) return FsReason.None;
            int st;
            if (Native.SHQueryUserNotificationState(out st) != 0) st = -1;
            IntPtr fg = Native.GetForegroundWindow();
            bool own; string cls;
            bool covers = CoversMonitor(fg, self, widgetMonitor, out own, out cls);
            if (st != 2 && st != 3 && st != 4 && !covers) return FsReason.None;
            if (own || cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
            {
                if (st == 3 || st == 4) return Decide(mode, st, false, null, nonGame);
                return FsReason.None; // our own panel or the desktop/taskbar in front: nothing to hide for
            }
            proc = ProcessOf(fg);
            return Decide(mode, st, covers, proc, nonGame, cls);
        }

        static bool CoversMonitor(IntPtr fg, IntPtr self, IntPtr widgetMonitor, out bool own, out string cls)
        {
            own = false; cls = "";
            if (fg == IntPtr.Zero) return false;
            if (fg == self) { own = true; return false; }
            cls = Native.ClassName(fg);
            uint pid;
            Native.GetWindowThreadProcessId(fg, out pid);
            if (pid == Native.GetCurrentProcessId()) { own = true; return false; }
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") return false;
            Native.RECT r;
            if (!Native.GetWindowRect(fg, out r)) return false;
            IntPtr mon = Native.MonitorFromWindow(fg, 2);
            var mi = new Native.MONITORINFO(); mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            if (!Native.GetMonitorInfo(mon, ref mi)) return false;
            bool covers = r.Left <= mi.rcMonitor.Left && r.Top <= mi.rcMonitor.Top && r.Right >= mi.rcMonitor.Right && r.Bottom >= mi.rcMonitor.Bottom;
            return covers && (widgetMonitor == IntPtr.Zero || mon == widgetMonitor);
        }

        /// <summary>Exe name (without .exe) of the window's process via Toolhelp; cached per pid. null if unknown.</summary>
        public static string ProcessOf(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0) return null;
            if (!string.IsNullOrEmpty(SimulatedProcess) && pid != Native.GetCurrentProcessId()) return Normalize(SimulatedProcess);
            if (pid == cachePid && cacheName != null) return cacheName;
            string name = null;
            IntPtr snap = Native.CreateToolhelp32Snapshot(2 /*TH32CS_SNAPPROCESS*/, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return null;
            try
            {
                var e = new Native.PROCESSENTRY32W();
                e.dwSize = (uint)Marshal.SizeOf(typeof(Native.PROCESSENTRY32W));
                if (Native.Process32First(snap, ref e))
                    do { if (e.th32ProcessID == pid) { name = e.szExeFile; break; } } while (Native.Process32Next(snap, ref e));
            }
            finally { Native.CloseHandle(snap); }
            if (name == null) return null;
            cachePid = pid; cacheName = Normalize(name);
            return cacheName;
        }
    }

    // ------------------------------------------------------------------------
    // Drawing (all glyphs are drawn in code)
    // ------------------------------------------------------------------------
    internal static class Art
    {
        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            AddRound(p, r, rad);
            return p;
        }

        public static void AddRound(GraphicsPath p, RectangleF r, float rad)
        {
            p.StartFigure();
            float d = Math.Min(rad * 2f, Math.Min(r.Width, r.Height));
            if (d <= 0.5f) { p.AddRectangle(r); return; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
        }

        static Color A(Color c, int a) { return Color.FromArgb(Math.Max(0, Math.Min(255, a * c.A / 255)), c); }

        public static void Stroke(Graphics g, GraphicsPath p, Color c, float w, bool glow)
        {
            if (glow)
            {
                using (var a = new Pen(A(c, 26), w * 5f)) { a.LineJoin = LineJoin.Round; g.DrawPath(a, p); }
                using (var b = new Pen(A(c, 70), w * 2.6f)) { b.LineJoin = LineJoin.Round; g.DrawPath(b, p); }
            }
            using (var pen = new Pen(c, w))
            {
                pen.LineJoin = LineJoin.Round; pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                g.DrawPath(pen, p);
            }
        }

        public static void Fill(Graphics g, GraphicsPath p, Color c, bool glow, float glowW)
        {
            if (glow)
            {
                using (var a = new Pen(A(c, 30), glowW * 4f)) { a.LineJoin = LineJoin.Round; g.DrawPath(a, p); }
                using (var b = new Pen(A(c, 70), glowW * 2f)) { b.LineJoin = LineJoin.Round; g.DrawPath(b, p); }
            }
            using (var br = new SolidBrush(c)) g.FillPath(br, p);
        }

        public static void Device(Graphics g, Kind k, RectangleF b, Color c, float sw, bool glow)
        {
            float x = b.X, y = b.Y, w = b.Width, h = b.Height, cx = x + w / 2f;
            using (var s = new GraphicsPath())
            using (var f = new GraphicsPath())
            {
                switch (k)
                {
                    case Kind.Mouse:
                        AddRound(s, new RectangleF(x + w * 0.24f, y + h * 0.04f, w * 0.52f, h * 0.92f), w * 0.26f);
                        s.StartFigure(); s.AddLine(cx, y + h * 0.06f, cx, y + h * 0.38f);
                        s.StartFigure(); s.AddLine(x + w * 0.25f, y + h * 0.40f, x + w * 0.75f, y + h * 0.40f);
                        break;
                    case Kind.Keyboard:
                        AddRound(s, new RectangleF(x + w * 0.03f, y + h * 0.22f, w * 0.94f, h * 0.56f), w * 0.09f);
                        for (int row = 0; row < 2; row++)
                            for (int i = 0; i < 4; i++)
                                f.AddEllipse(x + w * (0.20f + i * 0.2f) - sw * 0.6f, y + h * (0.37f + row * 0.13f) - sw * 0.6f, sw * 1.2f, sw * 1.2f);
                        s.StartFigure(); s.AddLine(x + w * 0.32f, y + h * 0.65f, x + w * 0.68f, y + h * 0.65f);
                        break;
                    case Kind.Headset:
                        s.AddArc(x + w * 0.14f, y + h * 0.08f, w * 0.72f, h * 0.78f, 180, 180);
                        AddRound(f, new RectangleF(x + w * 0.07f, y + h * 0.46f, w * 0.22f, h * 0.40f), w * 0.07f);
                        AddRound(f, new RectangleF(x + w * 0.71f, y + h * 0.46f, w * 0.22f, h * 0.40f), w * 0.07f);
                        break;
                    case Kind.Phone:
                        AddRound(s, new RectangleF(x + w * 0.27f, y + h * 0.04f, w * 0.46f, h * 0.92f), w * 0.10f);
                        s.StartFigure(); s.AddLine(cx - w * 0.07f, y + h * 0.82f, cx + w * 0.07f, y + h * 0.82f);
                        break;
                    case Kind.Gamepad:
                        AddRound(s, new RectangleF(x + w * 0.04f, y + h * 0.24f, w * 0.92f, h * 0.54f), h * 0.24f);
                        s.StartFigure(); s.AddLine(x + w * 0.22f, y + h * 0.51f, x + w * 0.38f, y + h * 0.51f);
                        s.StartFigure(); s.AddLine(x + w * 0.30f, y + h * 0.43f, x + w * 0.30f, y + h * 0.59f);
                        f.AddEllipse(x + w * 0.63f - sw, y + h * 0.46f - sw, sw * 2f, sw * 2f);
                        f.AddEllipse(x + w * 0.75f - sw, y + h * 0.57f - sw, sw * 2f, sw * 2f);
                        break;
                    case Kind.Computer:
                        AddRound(s, new RectangleF(x + w * 0.15f, y + h * 0.18f, w * 0.70f, h * 0.48f), w * 0.05f);
                        s.StartFigure(); s.AddLine(x + w * 0.04f, y + h * 0.78f, x + w * 0.96f, y + h * 0.78f);
                        break;
                    case Kind.Speaker:
                        AddRound(s, new RectangleF(x + w * 0.22f, y + h * 0.05f, w * 0.56f, h * 0.90f), w * 0.10f);
                        s.StartFigure(); s.AddEllipse(cx - w * 0.15f, y + h * 0.46f, w * 0.30f, w * 0.30f);
                        f.AddEllipse(cx - sw * 0.8f, y + h * 0.22f - sw * 0.8f, sw * 1.6f, sw * 1.6f);
                        break;
                    case Kind.Watch:
                        AddRound(s, new RectangleF(x + w * 0.26f, y + h * 0.24f, w * 0.48f, h * 0.52f), w * 0.12f);
                        s.StartFigure(); s.AddLines(new PointF[] { new PointF(x + w * 0.36f, y + h * 0.24f), new PointF(x + w * 0.38f, y + h * 0.04f), new PointF(x + w * 0.62f, y + h * 0.04f), new PointF(x + w * 0.64f, y + h * 0.24f) });
                        s.StartFigure(); s.AddLines(new PointF[] { new PointF(x + w * 0.36f, y + h * 0.76f), new PointF(x + w * 0.38f, y + h * 0.96f), new PointF(x + w * 0.62f, y + h * 0.96f), new PointF(x + w * 0.64f, y + h * 0.76f) });
                        break;
                    default:
                        AddRound(s, new RectangleF(x + w * 0.16f, y + h * 0.16f, w * 0.68f, h * 0.68f), w * 0.16f);
                        f.AddEllipse(cx - w * 0.1f, y + h * 0.4f, w * 0.2f, w * 0.2f);
                        break;
                }
                if (s.PointCount > 0) Stroke(g, s, c, sw, glow);
                if (f.PointCount > 0) Fill(g, f, c, glow, sw);
            }
        }

        public static void Battery(Graphics g, RectangleF r, bool vertical, int level, Color outline, Color fill,
                                   bool charging, float sw, bool glow, Color boltFill, Color boltEdge)
        {
            RectangleF body, nub;
            if (!vertical)
            {
                float nw = Math.Max(sw * 1.2f, r.Width * 0.08f);
                body = new RectangleF(r.X, r.Y, r.Width - nw - sw * 0.4f, r.Height);
                nub = new RectangleF(body.Right + sw * 0.4f, r.Y + r.Height * 0.31f, nw, r.Height * 0.38f);
            }
            else
            {
                float nh = Math.Max(sw * 1.2f, r.Height * 0.08f);
                body = new RectangleF(r.X, r.Y + nh + sw * 0.4f, r.Width, r.Height - nh - sw * 0.4f);
                nub = new RectangleF(r.X + r.Width * 0.31f, r.Y, r.Width * 0.38f, nh);
            }
            RectangleF bo = RectangleF.Inflate(body, -sw / 2f, -sw / 2f);
            using (var p = Round(bo, Math.Min(bo.Width, bo.Height) * 0.24f)) Stroke(g, p, outline, sw, glow);
            using (var p = Round(nub, Math.Min(nub.Width, nub.Height) * 0.4f)) Fill(g, p, outline, false, sw);
            if (level > 0)
            {
                float gap = Math.Max(1f, sw * 0.85f);
                RectangleF inner = RectangleF.Inflate(bo, -(sw / 2f + gap), -(sw / 2f + gap));
                float frac = Math.Min(100, level) / 100f;
                RectangleF fr = vertical
                    ? new RectangleF(inner.X, inner.Bottom - Math.Max(1.2f, inner.Height * frac), inner.Width, Math.Max(1.2f, inner.Height * frac))
                    : new RectangleF(inner.X, inner.Y, Math.Max(1.2f, inner.Width * frac), inner.Height);
                if (fr.Width > 0.5f && fr.Height > 0.5f)
                    using (var p = Round(fr, Math.Min(fr.Width, fr.Height) * 0.2f)) Fill(g, p, fill, glow, sw * 0.6f);
            }
            if (charging) Bolt(g, body, boltFill, boltEdge, sw);
        }

        static void Bolt(Graphics g, RectangleF b, Color c, Color edge, float sw)
        {
            float cx = b.X + b.Width / 2f, cy = b.Y + b.Height / 2f, s = Math.Min(b.Width, b.Height) * 0.95f;
            PointF[] pts =
            {
                new PointF(cx + s * 0.12f, cy - s * 0.56f), new PointF(cx - s * 0.30f, cy + s * 0.08f), new PointF(cx - s * 0.02f, cy + s * 0.08f),
                new PointF(cx - s * 0.12f, cy + s * 0.56f), new PointF(cx + s * 0.30f, cy - s * 0.08f), new PointF(cx + s * 0.02f, cy - s * 0.08f)
            };
            using (var p = new GraphicsPath())
            {
                p.AddPolygon(pts);
                using (var pen = new Pen(edge, Math.Max(1f, sw))) { pen.LineJoin = LineJoin.Round; g.DrawPath(pen, p); }
                using (var br = new SolidBrush(c)) g.FillPath(br, p);
            }
        }

        public static void Switch(Graphics g, Rectangle r, bool on, Palette p)
        {
            var rf = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f);
            using (var path = Round(rf, rf.Height / 2f))
            {
                if (on)
                {
                    using (var b = new SolidBrush(p.Accent)) g.FillPath(b, path);
                    using (var lb = new LinearGradientBrush(RectangleF.Inflate(rf, 0, 1), Color.FromArgb(40, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
                        g.FillPath(lb, path); // soft top sheen
                }
                else
                {
                    using (var b = new SolidBrush(p.Card)) g.FillPath(b, path);
                    using (var pen = new Pen(p.Sub, 1.2f)) g.DrawPath(pen, path);
                }
            }
            float d = r.Height * (on ? 0.66f : 0.5f);
            float cx = on ? r.Right - r.Height / 2f : r.Left + r.Height / 2f, cy = r.Top + r.Height / 2f;
            if (on) using (var s = new SolidBrush(Color.FromArgb(40, 0, 0, 0))) g.FillEllipse(s, cx - d / 2f, cy - d / 2f + 1f, d, d); // knob shadow
            using (var b = new SolidBrush(on ? p.AccentText : p.Sub)) g.FillEllipse(b, cx - d / 2f, cy - d / 2f, d, d);
        }

        /// <summary>Text with a soft 1-2 px halo of the opposite tone, so it stays readable on whatever shows through
        /// a translucent surface (Liquid Glass). Drawn once per repaint, no effect pass.</summary>
        public static void HaloText(Graphics g, string t, Font f, Color c, Color halo, float x, float y, float haloW)
        {
            using (var p = new GraphicsPath())
            {
                p.AddString(t, f.FontFamily, (int)f.Style, f.Size, new PointF(x, y), StringFormat.GenericTypographic);
                if (halo.A > 0 && haloW > 0)
                    using (var pen = new Pen(halo, haloW)) { pen.LineJoin = LineJoin.Round; g.DrawPath(pen, p); }
                using (var b = new SolidBrush(c)) g.FillPath(b, p);
            }
        }

        public static void Logo(Graphics g, RectangleF r, Color tile, Color ink)
        {
            using (var p = Round(r, r.Width * 0.28f)) using (var b = new SolidBrush(tile)) g.FillPath(b, p);
            float sw = Math.Max(1f, r.Width / 13f);
            RectangleF br = new RectangleF(r.X + r.Width * 0.19f, r.Y + r.Height * 0.28f, r.Width * 0.62f, r.Height * 0.34f);
            Battery(g, br, false, 70, ink, ink, false, sw, false, ink, ink);
            using (var pen = new Pen(ink, sw))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                g.DrawLine(pen, r.X + r.Width * 0.22f, r.Y + r.Height * 0.76f, r.Right - r.Width * 0.22f, r.Y + r.Height * 0.76f);
            }
        }
    }

    // ------------------------------------------------------------------------
    // Liquid Glass: a translucent frosted capsule painted with static alpha gradients only - no blur pass,
    // no screen capture, no animation or timer. Layers: soft drop shadow (kept out from under the body),
    // tinted body (dark or light), sheen in the upper half + faint light pooled at the bottom rim,
    // a soft specular lens under the top edge, a light inner rim and a thin outer edge.
    // The same recipe is duplicated in SoundModule.cs (Draw.Glass) for the media strip, which also builds alone.
    // ------------------------------------------------------------------------
    internal static class Glass
    {
        static Color W(int a) { return Color.FromArgb(Math.Max(0, Math.Min(255, a)), 255, 255, 255); }
        static Color C(int a, int r, int g, int b) { return Color.FromArgb(Math.Max(0, Math.Min(255, a)), r, g, b); }
        static RectangleF Pad(RectangleF r) { return RectangleF.Inflate(r, 0, 1f); } // gradient rect a bit larger: no wrap seam

        static LinearGradientBrush Vertical(RectangleF r, Color[] colors, float[] stops)
        {
            var b = new LinearGradientBrush(Pad(r), colors[0], colors[colors.Length - 1], LinearGradientMode.Vertical);
            var cb = new ColorBlend(colors.Length);
            cb.Colors = colors; cb.Positions = stops;
            b.InterpolationColors = cb;
            return b;
        }

        /// <summary>tint 0.2..2: strength of the body tint (pills ~1, hover cards ~1.8 for legibility).</summary>
        public static void Paint(Graphics g, RectangleF r, float rad, bool dark, float s, float tint, bool shadow)
        {
            if (r.Width < 3 || r.Height < 3) return;
            tint = Math.Max(0.2f, Math.Min(2.2f, tint));
            rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2f);
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (shadow) Shadow(g, r, rad, dark, s);
            using (GraphicsPath body = Art.Round(r, rad))
            {
                // 1. tinted body
                using (var b = new LinearGradientBrush(Pad(r),
                    dark ? C((int)(96 * tint), 40, 44, 52) : C((int)(150 * tint), 255, 255, 255),
                    dark ? C((int)(132 * tint), 16, 18, 22) : C((int)(118 * tint), 230, 234, 241), LinearGradientMode.Vertical))
                    g.FillPath(b, body);
                // 2. sheen (upper half) and light pooled along the lower rim
                using (LinearGradientBrush b = Vertical(r,
                    dark ? new[] { W(40), W(7), W(0), W(20) } : new[] { W(125), W(28), W(0), W(62) },
                    new[] { 0f, 0.48f, 0.70f, 1f }))
                    g.FillPath(b, body);
                // 3. specular: a soft elliptical glow hugging the top edge, fading out in every direction
                float lensW = r.Width * (r.Width > r.Height * 3f ? 0.70f : 0.80f);
                var lens = new RectangleF(r.X + (r.Width - lensW) / 2f, r.Y + Math.Max(1f, 1.2f * s), lensW, r.Height * 0.55f);
                if (lens.Width > 2 && lens.Height > 2)
                    using (var lp = new GraphicsPath())
                    {
                        lp.AddEllipse(lens);
                        using (var pb = new PathGradientBrush(lp))
                        {
                            pb.CenterPoint = new PointF(lens.X + lens.Width / 2f, lens.Y + lens.Height * 0.18f);
                            pb.CenterColor = W(dark ? 58 : 165);
                            pb.SurroundColors = new[] { W(0) };
                            pb.FocusScales = new PointF(0.55f, 0.25f); // broad bright core along the top
                            g.FillPath(pb, lp);
                        }
                    }
            }
            // 4. inner rim light + 5. thin outer edge (1 px lines, inside the body so nothing is clipped)
            float lw = Math.Max(1f, (float)Math.Round(s));
            RectangleF rimR = RectangleF.Inflate(r, -lw * 1.5f, -lw * 1.5f);
            if (rimR.Width > 2 && rimR.Height > 2)
                using (GraphicsPath rim = Art.Round(rimR, Math.Max(0.5f, rad - lw * 1.5f)))
                using (LinearGradientBrush b = Vertical(rimR, dark ? new[] { W(115), W(14), W(48) } : new[] { W(235), W(70), W(160) }, new[] { 0f, 0.55f, 1f }))
                using (var pen = new Pen(b, lw))
                    g.DrawPath(pen, rim);
            RectangleF edgeR = RectangleF.Inflate(r, -lw * 0.5f, -lw * 0.5f);
            using (GraphicsPath edge = Art.Round(edgeR, Math.Max(0.5f, rad - lw * 0.5f)))
            using (LinearGradientBrush b = Vertical(edgeR, dark ? new[] { C(70, 0, 0, 0), C(105, 0, 0, 0) } : new[] { C(38, 0, 0, 0), C(72, 0, 0, 0) }, new[] { 0f, 1f }))
            using (var pen = new Pen(b, lw))
                g.DrawPath(pen, edge);
            g.SmoothingMode = sm;
        }

        /// <summary>Three soft layers offset downwards; the body area is excluded so the glass stays clear.</summary>
        public static void Shadow(Graphics g, RectangleF r, float rad, bool dark, float s)
        {
            Region old = g.Clip;
            using (GraphicsPath hole = Art.Round(RectangleF.Inflate(r, -1f, -1f), Math.Max(0.5f, rad - 1f)))
            {
                g.SetClip(hole, CombineMode.Exclude);
                int[] a = dark ? new[] { 26, 15, 8 } : new[] { 20, 11, 6 };
                for (int i = 0; i < 3; i++)
                {
                    float grow = (i + 1) * 0.9f * s;
                    RectangleF sr = RectangleF.Inflate(r, grow, grow);
                    sr.Offset(0, (0.9f + 0.45f * i) * s);
                    using (GraphicsPath p = Art.Round(sr, rad + grow))
                    using (var b = new SolidBrush(C(a[i], 0, 0, 0))) g.FillPath(b, p);
                }
            }
            g.Clip = old;
            old.Dispose();
        }

        /// <summary>Text / icon ink on glass, and the halo around it.</summary>
        public static Color Ink(bool dark) { return dark ? Color.FromArgb(247, 248, 250) : Color.FromArgb(20, 22, 26); }
        public static Color Halo(bool dark) { return dark ? Color.FromArgb(70, 0, 0, 0) : Color.FromArgb(150, 255, 255, 255); }

        [DllImport("dwmapi.dll")] static extern int DwmFlush();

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
                    DwmFlush();
                }
                bmp = new Bitmap(screenRect.Width, screenRect.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(screenRect.Left, screenRect.Top, 0, 0, screenRect.Size, CopyPixelOperation.SourceCopy);
                int r = (int)Math.Round(blurRadius * scale);
                // Keep a little texture for the optical bend; use the previous
                // frosted treatment for large windows where filtering would cost too much.
                bool optical = screenRect.Width >= 24 && screenRect.Height >= 24 &&
                    (long)screenRect.Width * screenRect.Height <= 620000;
                if (r > 0) Blur(bmp, optical ? Math.Max(1, r * 2 / 3) : r, optical ? 1 : 2);
                if (optical) RefractDesktopGlass(bmp, scale, 1.0f);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    var full = new RectangleF(0, 0, bmp.Width, bmp.Height);
                    using (var tint = new LinearGradientBrush(Pad(full),
                        dark ? C(68, 24, 30, 42) : C(135, 244, 247, 252),
                        dark ? C(92, 14, 18, 28) : C(160, 226, 234, 246), LinearGradientMode.Vertical))
                        g.FillRectangle(tint, full);
                    using (LinearGradientBrush sheen = Vertical(full,
                        dark ? new[] { W(42), W(14), W(4), W(20) } : new[] { W(95), W(25), W(5), W(42) },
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

        // Native approximation of the layered optics demonstrated by
        // zerowing's MIT Liquid Glass: https://github.com/MuhammadaliMS/liquid-glass
        // One bounded pixel pass over an already captured local backdrop, never a live
        // screen sampler or WebGL shader. The face, bevel and colour fringe are kept separate.
        internal static bool RefractDesktopGlass(Bitmap bmp,float scale,float strength)
        {
            if(bmp==null || bmp.Width<24 || bmp.Height<24 || (long)bmp.Width*bmp.Height>620000 ||
                bmp.PixelFormat!=PixelFormat.Format32bppArgb || float.IsNaN(strength) || strength<=0) return false;
            int width=bmp.Width,height=bmp.Height;
            float dpi=Math.Max(.75f,Math.Min(2.5f,scale));
            float power=Math.Min(1.6f,strength);
            float halfW=(width-1)*.5f, halfH=(height-1)*.5f;
            float rounding=Math.Min(20*dpi,halfH*.82f), edge=Math.Min(18*dpi,halfH*.62f);
            float innerW=halfW-rounding,innerH=halfH-rounding;
            var box=new Rectangle(0,0,width,height);
            BitmapData data=bmp.LockBits(box,ImageLockMode.ReadWrite,PixelFormat.Format32bppArgb);
            try
            {
                int stride=data.Stride;if(stride<=0)return false;
                int bytes=stride*height;
                var src=new byte[bytes];var dst=new byte[bytes];
                Marshal.Copy(data.Scan0,src,0,bytes);
                Buffer.BlockCopy(src,0,dst,0,bytes);
                for(int y=0;y<height;y++)
                {
                    float dy=y-halfH, sygn=dy>=0?1f:-1f, ay=Math.Abs(dy);
                    float uy=Math.Max(ay-innerH,0), ly=halfH-ay;
                    for(int x=0;x<width;x++)
                    {
                        float dx=x-halfW, sxgn=dx>=0?1f:-1f, ax=Math.Abs(dx);
                        float ux=Math.Max(ax-innerW,0), nx=0,ny=0,inset;
                        float lx=halfW-ax;
                        if(ux>0&&uy>0)
                        {
                            float length=(float)Math.Sqrt(ux*ux+uy*uy);
                            inset=rounding-length;nx=ux/length*sxgn;ny=uy/length*sygn;
                        }
                        else if(lx<ly){inset=lx;nx=sxgn;}
                        else{inset=ly;ny=sygn;}
                        float bevel=Math.Max(0f,1f-Math.Max(0f,inset)/edge);
                        bevel*=bevel;
                        float bend=bevel*dpi*12f*power;
                        float face=.062f*power*(1f-bevel);
                        float sampleX=x-dx*face-nx*bend;
                        float sampleY=y-dy*face-ny*bend;
                        float split=bevel*dpi*.9f*power;
                        int id=y*stride+x*4;
                        dst[id]=OpticalChannel(src,stride,width,height,sampleX+nx*split,sampleY+ny*split,0);
                        dst[id+1]=OpticalChannel(src,stride,width,height,sampleX,sampleY,1);
                        dst[id+2]=OpticalChannel(src,stride,width,height,sampleX-nx*split,sampleY-ny*split,2);
                    }
                }
                Marshal.Copy(dst,0,data.Scan0,bytes);
                return true;
            }
            finally{bmp.UnlockBits(data);}
        }
        static byte OpticalChannel(byte[] pixels,int stride,int width,int height,float x,float y,int channel)
        {
            x=Math.Max(0f,Math.Min(width-1.001f,x));y=Math.Max(0f,Math.Min(height-1.001f,y));
            int ix=(int)x,iy=(int)y; float fx=x-ix,fy=y-iy;
            int offset=iy*stride+ix*4+channel;
            float lo=pixels[offset]+(pixels[offset+4]-pixels[offset])*fx;
            int next=offset+stride;
            float hi=pixels[next]+(pixels[next+4]-pixels[next])*fx;
            return (byte)(lo+(hi-lo)*fy+.5f);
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

        public static Point OffsetInOwner(Control ctrl, Form owner)
        {
            if (ctrl == null || owner == null || ctrl == owner) return Point.Empty;
            if (ctrl.IsHandleCreated && owner.IsHandleCreated)
                return owner.PointToClient(ctrl.PointToScreen(Point.Empty));
            int x = 0, y = 0;
            Control c = ctrl;
            while (c != null && c != owner) { x += c.Left; y += c.Top; c = c.Parent; }
            return new Point(x, y);
        }

        public static void PaintControlBackdrop(Graphics g, Control ctrl, Bitmap backdrop, Form owner, bool dark)
        {
            if (ctrl == null || ctrl.Width <= 0 || ctrl.Height <= 0) return;
            if (backdrop != null && owner != null)
            {
                Point off = OffsetInOwner(ctrl, owner);
                var src = new Rectangle(off.X, off.Y, ctrl.Width, ctrl.Height);
                var dst = new Rectangle(0, 0, ctrl.Width, ctrl.Height);
                g.DrawImage(backdrop, dst, src, GraphicsUnit.Pixel);
                return;
            }
            var r = new RectangleF(0, 0, ctrl.Width, ctrl.Height);
            using (var lb = new LinearGradientBrush(Pad(r),
                dark ? C(255, 28, 32, 42) : C(255, 236, 240, 248),
                dark ? C(255, 16, 19, 26) : C(255, 218, 224, 235), LinearGradientMode.Vertical))
                g.FillRectangle(lb, r);
        }

        public static void PaintCard(Graphics g, RectangleF r, float rad, bool dark, float s, bool hover, bool dimmed)
        {
            if (r.Width < 3 || r.Height < 3) return;
            rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2f);
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int topA = dark ? (dimmed ? 12 : hover ? 44 : 26) : (dimmed ? 95 : hover ? 195 : 155);
            int botA = dark ? (dimmed ? 6 : hover ? 24 : 12) : (dimmed ? 75 : hover ? 165 : 125);
            using (GraphicsPath p = Art.Round(r, rad))
            {
                using (var b = new LinearGradientBrush(Pad(r),
                    dark ? W(topA) : C(topA, 255, 255, 255),
                    dark ? W(botA) : C(botA, 238, 242, 248), LinearGradientMode.Vertical))
                    g.FillPath(b, p);
                using (LinearGradientBrush rim = Vertical(r,
                    dark ? new[] { W(hover ? 105 : 78), W(20), W(38) } : new[] { W(235), W(95), W(155) },
                    new[] { 0f, 0.55f, 1f }))
                using (var pen = new Pen(rim, Math.Max(1f, s * 0.9f)))
                    g.DrawPath(pen, p);
            }
            g.SmoothingMode = sm;
        }

        public static void PaintPillTrack(Graphics g, RectangleF r, bool dark, float s)
        {
            if (r.Width < 4 || r.Height < 4) return;
            float rad = r.Height / 2f;
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Art.Round(r, rad))
            {
                using (var b = new SolidBrush(dark ? W(18) : C(110, 210, 218, 230))) g.FillPath(b, p);
                using (LinearGradientBrush rim = Vertical(r,
                    dark ? new[] { W(46), W(16), W(30) } : new[] { W(190), W(75), W(130) },
                    new[] { 0f, 0.5f, 1f }))
                using (var pen = new Pen(rim, Math.Max(1f, s * 0.85f)))
                    g.DrawPath(pen, p);
            }
            g.SmoothingMode = sm;
        }
    }

    // ------------------------------------------------------------------------
    // Shared taskbar row: lets another module (e.g. a media strip) sit right of the battery pill
    // ------------------------------------------------------------------------

    /// <summary>
    /// A module that shares the taskbar row with the battery pill (for example a media-player strip).
    /// Implement it in another source file compiled into the same exe (build.bat adds SoundModule.cs
    /// automatically when it exists). BatteryDock discovers every public, non-abstract class that
    /// implements this interface and has a public parameterless constructor; TaskbarRow.Register()
    /// also works. All calls arrive on the UI thread. The module owns and draws its own window;
    /// BatteryDock only reserves the slot, places it and tells it when to hide.
    /// </summary>
    public interface ITaskbarRowModule
    {
        /// <summary>Width in physical pixels wanted for a taskbar row of this height (0 = hide, no slot reserved).</summary>
        int MeasureWidth(int rowHeight, float scale);
        /// <summary>Screen rectangle reserved for the module: right of the pill after a gap, full taskbar-row height.</summary>
        void Place(Rectangle slot, bool darkTaskbar, float scale);
        /// <summary>False while a fullscreen game/app runs or the slot is not needed; true when it may show again.</summary>
        void SetVisible(bool visible);
        /// <summary>The taskbar may have been raised above the row (foreground change): re-assert HWND_TOPMOST without activating.</summary>
        void BringToFront();
        /// <summary>BatteryDock is exiting: destroy windows and release resources.</summary>
        void Shutdown();
    }

    /// <summary>Layout host for the shared taskbar row.</summary>
    public static class TaskbarRow
    {
        internal static readonly List<ITaskbarRowModule> Modules = new List<ITaskbarRowModule>();
        internal static IntPtr Host;
        static Rectangle pill;

        /// <summary>Screen bounds of the battery pill (empty until the first layout).</summary>
        public static Rectangle PillBounds { get { return pill; } internal set { pill = value; } }

        /// <summary>The widget form (UI thread owner, BeginInvoke target). Set before modules are constructed.</summary>
        public static Form HostForm { get; internal set; }

        /// <summary>Gap in physical pixels between the pill and the module slot.</summary>
        public static int GapFor(float scale) { return Math.Max(4, (int)Math.Round(8 * scale)); }

        /// <summary>True while the row is hidden for a fullscreen game (BatteryDock's "Hide in fullscreen" rule).</summary>
        public static bool FullscreenActive { get; internal set; }

        /// <summary>Current UI language: "en" or "ar" (Arabic, right-to-left).</summary>
        public static string LanguageCode { get { return Lang.Code; } }
        /// <summary>Language setting: 0 automatic, 1 English, 2 Arabic. Setting it saves and raises LanguageChanged.</summary>
        public static int LanguageMode
        {
            get { return Lang.Mode; }
            set { if (SetLanguageImpl != null) SetLanguageImpl(value); }
        }
        internal static Action<int> SetLanguageImpl;
        /// <summary>Raised on the UI thread after the UI language changed.</summary>
        public static event EventHandler LanguageChanged;
        internal static void RaiseLanguageChanged() { if (LanguageChanged != null) LanguageChanged(null, EventArgs.Empty); }

        /// <summary>The shared "Start with Windows" entry (HKCU Run value with this exe's current path).</summary>
        public static bool StartWithWindows { get { return AutoStart.Get(); } set { AutoStart.Set(value); } }

        /// <summary>Set by the Island module (Island.cs) when it is compiled in: re-reads the Island switch.
        /// Null in the standalone build, which hides the Island switch in the panel and menu.</summary>
        internal static Action IslandApply { get; set; }
        internal static Action CustomBarApply { get; set; }
        internal static Action CustomBarTick { get; set; }
        internal static Func<Rectangle> CustomBarBounds { get; set; }
        // On the centered dock the devices and media are two independent anchors.
        internal static Func<int, int, int, Point> CustomRowPlace { get; set; }
        internal static Func<int> CustomRowCapacity { get; set; }
        internal static int CustomModuleLeft { get; set; }
        internal static Func<bool> CustomModuleReady { get; set; }
        internal static int CustomModuleLimit = -1; // -1 keeps the native taskbar's positioning rules

        /// <summary>Optional extra text for "Copy diagnostics" (a module's own status).</summary>
        public static Func<string> ExtraDiagnostics;

        /// <summary>Adds a module (UI thread). Discovered modules are registered automatically.</summary>
        public static void Register(ITaskbarRowModule module)
        {
            if (module == null || Modules.Contains(module)) return;
            Modules.Add(module);
            RequestLayout();
        }

        /// <summary>Thread-safe: re-measure and re-place the row (call when the module's width changes).</summary>
        public static void RequestLayout()
        {
            IntPtr h = Host;
            if (h != IntPtr.Zero) Native.PostMessage(h, Widget.WM_APP_LAYOUT, IntPtr.Zero, IntPtr.Zero);
        }

        internal static void Discover()
        {
            Type[] types;
            try { types = typeof(TaskbarRow).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }
            foreach (Type t in types)
            {
                if (t == null || !t.IsClass || t.IsAbstract || !typeof(ITaskbarRowModule).IsAssignableFrom(t)) continue;
                if (t.GetConstructor(Type.EmptyTypes) == null) continue;
                bool known = false;
                foreach (ITaskbarRowModule m in Modules) if (m.GetType() == t) known = true;
                if (known) continue;
                try { Modules.Add((ITaskbarRowModule)Activator.CreateInstance(t)); }
                catch (Exception) { }
            }
        }
    }

    // ------------------------------------------------------------------------
    // 32-bit DIB pushed with UpdateLayeredWindow (per-pixel alpha). Shared by widget and hover card.
    // ------------------------------------------------------------------------
    internal sealed class LayeredSurface : IDisposable
    {
        IntPtr memDC, dib, oldObj, bits;
        public Bitmap Bitmap;
        public int W, H;

        public bool Ensure(int w, int h)
        {
            if (Bitmap != null && w == W && h == H) return true;
            Free();
            if (w <= 0 || h <= 0) return false;
            var bi = new Native.BITMAPINFOHEADER();
            bi.biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER)); bi.biWidth = w; bi.biHeight = -h; bi.biPlanes = 1; bi.biBitCount = 32;
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            try
            {
                memDC = Native.CreateCompatibleDC(screen);
                dib = Native.CreateDIBSection(screen, ref bi, 0, out bits, IntPtr.Zero, 0);
            }
            finally { Native.ReleaseDC(IntPtr.Zero, screen); }
            if (memDC == IntPtr.Zero || dib == IntPtr.Zero) { Free(); return false; }
            oldObj = Native.SelectObject(memDC, dib);
            Bitmap = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits);
            W = w; H = h;
            return true;
        }

        public void Push(IntPtr hwnd, int x, int y, byte alpha)
        {
            if (memDC == IntPtr.Zero || hwnd == IntPtr.Zero) return;
            var dst = new Native.POINT(x, y);
            var size = new Native.SIZE(W, H);
            var src = new Native.POINT(0, 0);
            var bf = new Native.BLENDFUNCTION();
            bf.BlendOp = 0; bf.BlendFlags = 0; bf.AlphaFormat = 1; bf.SourceConstantAlpha = alpha;
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            try { Native.UpdateLayeredWindow(hwnd, screen, ref dst, ref size, memDC, ref src, 0, ref bf, 2); }
            finally { Native.ReleaseDC(IntPtr.Zero, screen); }
        }

        public void Free()
        {
            if (Bitmap != null) { Bitmap.Dispose(); Bitmap = null; }
            if (memDC != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) Native.SelectObject(memDC, oldObj);
                Native.DeleteDC(memDC); memDC = IntPtr.Zero; oldObj = IntPtr.Zero;
            }
            if (dib != IntPtr.Zero) { Native.DeleteObject(dib); dib = IntPtr.Zero; }
            bits = IntPtr.Zero; W = 0; H = 0;
        }

        public void Dispose() { Free(); }
    }

    // ------------------------------------------------------------------------
    // Hover card shown above the pill: icon, bold name, "90% . Connected . 2.4 GHz".
    // Click-through, never activated, created on hover and disposed when the cursor leaves.
    // ------------------------------------------------------------------------
    internal sealed class HoverCard : Form
    {
        readonly LayeredSurface surf = new LayeredSurface();

        public HoverCard()
        {
            Text = "BatteryDock.Card";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style = Native.WS_POPUP;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                return cp;
            }
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        public void ShowFor(Dev d, Rectangle anchor, bool above, Settings s, float sc)
        {
            int m, ch;
            if (!Render(d, s, sc, out m, out ch)) return;
            int w = surf.W;
            Rectangle mon = Screen.FromRectangle(anchor).Bounds;
            int gap = (int)Math.Round(6 * sc);
            int x = anchor.Left + anchor.Width / 2 - w / 2;
            int y = above ? anchor.Top - gap - ch - m : anchor.Bottom + gap - m;
            x = Math.Max(mon.Left - m, Math.Min(mon.Right - w + m, x));
            surf.Push(Handle, x, y, 255);
            if (!Visible) Show();
        }

        internal Bitmap Snapshot() { return surf.Bitmap == null ? null : new Bitmap(surf.Bitmap); }

        /// <summary>Status words for the card and the panel row ("Connected", "Asleep", "Updated 5 min ago"...).</summary>
        internal static string StatusText(Dev d)
        {
            if (!d.Connected) return Lang.T("Not connected");
            if (IsNetPhone(d) && d.Level >= 0) return PhoneSync.AgeText(d.Updated, DateTime.UtcNow);
            if (d.Charging) return Lang.T("Charging");
            if (d.Asleep && d.Level >= 0) return Lang.T("Asleep · last reading");
            return Lang.T("Connected");
        }

        /// <summary>The phone's row while its level comes from the home network (PhoneSync).</summary>
        internal static bool IsNetPhone(Dev d)
        {
            return d != null && d.Link != null && d.Link.EndsWith("Home network", StringComparison.Ordinal);
        }

        // Draws the card (with its soft shadow margin m) into the layered surface: icon, bold name,
        // "64% . Updated 5 min ago . Home network" and a slim level bar. Liquid Glass: frosted body.
        internal bool Render(Dev d, Settings s, float sc, out int margin, out int cardHeight)
        {
            margin = 0; cardHeight = 0;
            bool dark = UiTheme.BarDark(s), glass = s.Style == 4;
            Color bg = dark ? Color.FromArgb(250, 32, 32, 34) : Color.FromArgb(252, 250, 250, 251);
            Color border = dark ? Color.FromArgb(255, 62, 62, 66) : Color.FromArgb(255, 214, 214, 220);
            Color nameC = glass ? Glass.Ink(dark) : (dark ? Color.FromArgb(245, 245, 245) : Color.FromArgb(22, 22, 24));
            Color grey = dark ? (glass ? Color.FromArgb(190, 194, 202) : Color.FromArgb(158, 158, 164)) : (glass ? Color.FromArgb(76, 80, 90) : Color.FromArgb(98, 98, 106));

            string title = d == null ? "BatteryDock" : Lang.Name(d.Name), lead = "", rest;
            Color leadC = grey, iconC = grey;
            Kind kind = d == null ? Kind.Generic : d.Kind;
            int bar = -1; bool barDim = false;
            if (d == null) rest = Lang.T("No battery devices found yet");
            else
            {
                string status = StatusText(d);
                if (d.Level >= 0)
                {
                    lead = d.Level.ToString(CultureInfo.InvariantCulture) + "%";
                    leadC = s.LevelColor(d.Level);
                    rest = " · " + status + " · " + Lang.T(d.Link);
                    bar = d.Level; barDim = d.Asleep || d.Stale;
                }
                else if (IsNetPhone(d) && d.Note != null) rest = Lang.T(d.Note) + " · " + Lang.T(d.Link);
                else rest = Lang.T(d.Link == "2.4 GHz" ? "Battery not readable" : "No battery info") + " · " + status + " · " + Lang.T(d.Link);
                if (d.Connected) iconC = d.Level >= 0 ? s.LevelColor(d.Level) : s.High;
                if (barDim) { leadC = Color.FromArgb(170, leadC); iconC = Color.FromArgb(170, iconC); }
            }
            bool rtl = Lang.Rtl;

            float pad = 12 * sc, icon = 20 * sc, gapI = 11 * sc, sh = 9 * sc, rad = (glass ? 14 : 10) * sc;
            float barH = (float)Math.Max(2.0, Math.Round(3 * sc)), barGap = 7 * sc;
            using (var fmt = (StringFormat)StringFormat.GenericTypographic.Clone())
            using (var fN = new Font("Segoe UI", 13f * sc, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fL = new Font("Segoe UI", 12f * sc, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                float nameW, leadW, restW, nameH, lineH;
                using (var mb = new Bitmap(1, 1))
                using (Graphics mg = Graphics.FromImage(mb))
                {
                    nameW = mg.MeasureString(title, fN, 4000, fmt).Width;
                    leadW = lead.Length > 0 ? mg.MeasureString(lead, fL, 4000, fmt).Width : 0f;
                    restW = mg.MeasureString(rest, fL, 4000, fmt).Width;
                    nameH = fN.GetHeight(mg); lineH = fL.GetHeight(mg);
                }
                float textW = Math.Max(nameW, leadW + restW);
                int cw = (int)Math.Ceiling(pad + icon + gapI + textW + pad + 2 * sc + (rtl ? 14 * sc : 0)); // RTL: room for the padded string format
                int ch = (int)Math.Ceiling(pad * 0.85f + nameH + sc + lineH + (bar >= 0 ? barGap + barH : 0) + pad * 0.9f);
                int m = (int)Math.Ceiling(sh);
                int w = cw + 2 * m, h = ch + 2 * m;
                if (!surf.Ensure(w, h)) return false;
                margin = m; cardHeight = ch;
                using (Graphics g = Graphics.FromImage(surf.Bitmap))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    var cardR = new RectangleF(m, m, cw, ch);
                    if (glass) Glass.Paint(g, cardR, rad, dark, sc, 1.85f, true); // more tint than the pills: it floats over anything
                    else
                    {
                        for (int i = 3; i >= 0; i--) // soft shadow
                        {
                            float grow = 1 + i * sh / 4f;
                            RectangleF sr = RectangleF.Inflate(cardR, grow, grow);
                            sr.Offset(0, 1.5f * sc);
                            using (GraphicsPath p = Art.Round(sr, rad + grow))
                            using (var b = new SolidBrush(Color.FromArgb(dark ? 18 : 10, 0, 0, 0))) g.FillPath(b, p);
                        }
                        using (GraphicsPath p = Art.Round(RectangleF.Inflate(cardR, -0.5f, -0.5f), rad))
                        {
                            using (var b = new SolidBrush(bg)) g.FillPath(b, p);
                            using (var pen = new Pen(border, 1f)) g.DrawPath(pen, p);
                        }
                    }
                    float textTop = cardR.Y + pad * 0.85f;
                    float iy = textTop + (nameH + sc + lineH - icon) / 2f; // icon centred on the two text lines
                    float ix = rtl ? cardR.Right - pad - icon : cardR.X + pad;
                    Art.Device(g, kind, new RectangleF(ix, iy, icon, icon), iconC, Math.Max(1.2f, icon / 10.5f), false);
                    float tx = cardR.X + pad + icon + gapI, ty = textTop;
                    float barX, barW = textW;
                    if (!rtl)
                    {
                        using (var b = new SolidBrush(nameC)) g.DrawString(title, fN, b, tx, ty, fmt);
                        ty += nameH + sc;
                        if (lead.Length > 0) using (var b = new SolidBrush(leadC)) g.DrawString(lead, fL, b, tx, ty, fmt);
                        using (var b = new SolidBrush(grey)) g.DrawString(rest, fL, b, tx + leadW, ty, fmt);
                        barX = tx;
                    }
                    else
                    {
                        // Right-to-left: icon on the right, text right-aligned, the level first (rightmost).
                        float left = cardR.X + pad, right = ix - gapI;
                        using (var rf = new StringFormat(StringFormatFlags.DirectionRightToLeft | StringFormatFlags.NoWrap | StringFormatFlags.NoClip))
                        {
                            using (var b = new SolidBrush(nameC)) g.DrawString(title, fN, b, new RectangleF(left - 4 * sc, ty, right - left + 4 * sc, nameH * 1.6f), rf);
                            ty += nameH + sc;
                            if (lead.Length > 0) using (var b = new SolidBrush(leadC)) g.DrawString(lead, fL, b, right - leadW, ty, StringFormat.GenericTypographic);
                            using (var b = new SolidBrush(grey)) g.DrawString(rest, fL, b, new RectangleF(left - 4 * sc, ty, right - leadW - left + 4 * sc, lineH * 1.6f), rf);
                        }
                        barX = right - textW;
                    }
                    if (bar >= 0)
                    {
                        // slim level bar under the text (fills from the reading side: right in Arabic)
                        var track = new RectangleF(barX, ty + lineH + barGap, barW, barH);
                        Color trackC = glass ? Color.FromArgb(dark ? 46 : 40, dark ? 255 : 0, dark ? 255 : 0, dark ? 255 : 0) : Color.FromArgb(dark ? 52 : 34, dark ? 255 : 0, dark ? 255 : 0, dark ? 255 : 0);
                        using (GraphicsPath p = Art.Round(track, barH / 2f)) using (var b = new SolidBrush(trackC)) g.FillPath(b, p);
                        float fw = Math.Max(barH, barW * Math.Min(100, bar) / 100f);
                        var fill = new RectangleF(rtl ? track.Right - fw : track.X, track.Y, fw, barH);
                        using (GraphicsPath p = Art.Round(fill, barH / 2f)) using (var b = new SolidBrush(leadC)) g.FillPath(b, p);
                    }
                }
            }
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            surf.Dispose();
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------------
    // The taskbar widget (layered, no-activate tool window)
    // ------------------------------------------------------------------------
    internal sealed class Widget : Form
    {
        public const string WindowTitle = "BatteryDock.Widget.5E1A";
        public const int WM_APP_SHOWPANEL = 0x8001, WM_APP_EXIT = 0x8002, WM_APP_APPBAR = 0x8003, WM_APP_LAYOUT = 0x8004, WM_APP_DUMPSTATE = 0x8005;
        static readonly Color NeonA = Color.FromArgb(0x2E, 0xE6, 0xFF);

        sealed class Cell { public Dev D; public RectangleF R; }
        sealed class Lay
        {
            public int W, H; public float U, Gap, PadX, FontPx, BattW, BattH, TextMin;
            public List<Cell> Cells = new List<Cell>();
        }

        readonly Settings S;
        readonly bool openPanelAtStart;
        List<Dev> devices = new List<Dev>();
        Dictionary<string, Dev> last;
        readonly HashSet<string> lowNotified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool scanning, scanAgain;
        DateTime lastScan = DateTime.MinValue;
        readonly WinTimer pollTimer, scanDebounce, layoutDebounce, animTimer, hoverTimer, blinkTimer, firstShowTimer, cardDelay, fsRecheck, zRecheck;

        readonly LayeredSurface surf = new LayeredSurface();
        Rectangle wb = new Rectangle(-32000, -32000, 1, 1);
        byte constAlpha = 255;
        TaskbarInfo tbi; Lay lay; float scale = 1f;
        int[] moduleWidths = new int[0];

        bool fullscreen, hoverHidden, hoverPeek, dragging, mouseDownL;
        // why the widget is (or was last) hidden, for the panel's status line
        FsReason fsReason = FsReason.None; string fsProc, fsIgnored; DateTime fsHiddenAt = DateTime.MinValue, fsShownAt = DateTime.MinValue;
        FsReason lastReason = FsReason.None; string lastProc;
        Point downPt, downWin;
        bool blinkOn; DateTime blinkUntil;
        int animKind; DateTime animStart; float flashAmt;
        readonly HashSet<string> flashKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Rectangle startBtn = Rectangle.Empty, trayBtn = Rectangle.Empty; IntPtr shellTaskbar;
        bool uiaBusy, waitingFirstShell;
        int shellHookMsg, taskbarCreatedMsg;
        IntPtr winEventHook, devNotify, btNotify, btRadio;
        Native.WinEventProc winEventProc;
        bool appbar;
        BatteryPanel panel;
        ContextMenuStrip menu;
        HoverCard card; int hoverCell = -1;
        readonly Notifier notifier;

        public Widget(Settings s, bool openPanel)
        {
            S = s; openPanelAtStart = openPanel;
            Text = WindowTitle;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);

            pollTimer = new WinTimer(); pollTimer.Interval = 60000; pollTimer.Tick += delegate { CheckFullscreen(); StartScan(); if (TaskbarRow.CustomBarTick != null) TaskbarRow.CustomBarTick(); AlignClockTick(); };
            // One-shot re-check shortly after a fullscreen-related event: the shell's notification state lags a little.
            fsRecheck = new WinTimer(); fsRecheck.Interval = 1200; fsRecheck.Tick += delegate { fsRecheck.Stop(); CheckFullscreen(); ReassertTopmost(); };
            zRecheck = new WinTimer(); zRecheck.Interval = 250; zRecheck.Tick += delegate { zRecheck.Stop(); ReassertTopmost(); }; // one-shot per foreground change
            scanDebounce = new WinTimer(); scanDebounce.Interval = 1500; scanDebounce.Tick += delegate { scanDebounce.Stop(); StartScan(); };
            layoutDebounce = new WinTimer(); layoutDebounce.Interval = 700;
            layoutDebounce.Tick += delegate
            {
                layoutDebounce.Stop(); UiTheme.Invalidate(); Relayout(true);
                if (panel != null && !panel.IsDisposed) panel.ThemeMaybeChanged();
            };
            animTimer = new WinTimer(); animTimer.Interval = 33; animTimer.Tick += AnimTick;
            hoverTimer = new WinTimer(); hoverTimer.Interval = 150; hoverTimer.Tick += HoverTick;
            blinkTimer = new WinTimer(); blinkTimer.Interval = 500; blinkTimer.Tick += BlinkTick;
            firstShowTimer = new WinTimer(); firstShowTimer.Interval = 2500;
            firstShowTimer.Tick += delegate { firstShowTimer.Stop(); if (waitingFirstShell) { waitingFirstShell = false; Relayout(false); } };
            cardDelay = new WinTimer(); cardDelay.Interval = 350;
            cardDelay.Tick += delegate { cardDelay.Stop(); if (hoverCell >= 0 && CardAllowed() && wb.Contains(Cursor.Position)) ShowCard(); };
            notifier = new Notifier(this);
            TaskbarRow.SetLanguageImpl = SetLanguage;
        }

        /// <summary>Language setting changed (panel or a module): save, rebuild the panel, tell the modules.</summary>
        public void SetLanguage(int mode)
        {
            mode = Math.Max(0, Math.Min(2, mode));
            S.Language = mode; Lang.Mode = mode;
            S.Save();
            if (panel != null && !panel.IsDisposed) panel.LanguageChanged();
            TaskbarRow.RaiseLanguageChanged();
        }

        // ---- public surface used by the panel / notifier ----
        public Settings Cfg { get { return S; } }
        public bool IsFullscreen { get { return fullscreen; } }
        public float CurrentScale { get { return scale; } }
        public Rectangle WidgetBounds { get { return wb; } }
        public Notifier Notify { get { return notifier; } }
        public List<Dev> Devices { get { return new List<Dev>(devices); } }
        internal void SetDevicesForTest(List<Dev> d) { devices = d ?? new List<Dev>(); }
        /// <summary>The devices the pill shows (hidden / no-battery rules applied); used by the Island.</summary>
        internal List<Dev> ShownDevices() { return VisibleDevices(); }
        public string LastScanText
        {
            get { return lastScan == DateTime.MinValue ? Lang.T("not yet") : lastScan.ToString("HH:mm:ss", CultureInfo.InvariantCulture); }
        }

        static string ReasonText(FsReason r, string proc)
        {
            string p = string.IsNullOrEmpty(proc) ? "?" : proc;
            switch (r)
            {
                case FsReason.Direct3D: return Lang.T("exclusive fullscreen (Direct3D)");
                case FsReason.Presentation: return Lang.T("presentation mode");
                case FsReason.App: return Lang.F("fullscreen app ({0})", p);
                case FsReason.Game: return Lang.F("fullscreen game ({0})", p);
                default: return "";
            }
        }

        /// <summary>"Why is the widget hidden?" - one line for the panel.</summary>
        public string StatusText()
        {
            var sb = new StringBuilder();
            if (fullscreen) sb.Append(Lang.F("Status: hidden - {0}.", ReasonText(fsReason, fsProc)));
            else if (waitingFirstShell) sb.Append(Lang.T("Status: waiting for the taskbar to report the Start button position..."));
            else if (VisibleDevices().Count == 0) sb.Append(Lang.T("Status: visible, but no device to show (hidden, disconnected or without a battery reading)."));
            else sb.Append(Lang.T("Status: visible on the taskbar."));
            if (S.FsMode == 2) sb.Append(' ').Append(Lang.T("Hide in fullscreen is set to Never."));
            else if (!fullscreen && !string.IsNullOrEmpty(fsIgnored))
                sb.Append(' ').Append(Lang.F("{0} is fullscreen but on the non-game list, so the widget stays visible.", fsIgnored));
            if (!fullscreen && lastReason != FsReason.None && fsHiddenAt != DateTime.MinValue)
                sb.Append(' ').Append(Lang.F("Last hidden {0}-{1}: {2}.", fsHiddenAt.ToString("HH:mm", CultureInfo.InvariantCulture),
                    fsShownAt > fsHiddenAt ? fsShownAt.ToString("HH:mm", CultureInfo.InvariantCulture) : "?", ReasonText(lastReason, lastProc)));
            return sb.ToString();
        }

        /// <summary>Diagnostics lines about the fullscreen rule (Copy diagnostics).</summary>
        public string FullscreenDiag()
        {
            int st; if (Native.SHQueryUserNotificationState(out st) != 0) st = -1;
            return "hide in fullscreen mode=" + S.FsMode + " (0 games only, 1 any app, 2 never), hidden now=" + fullscreen +
                   " reason=" + fsReason + " proc=" + (fsProc ?? "-") + ", non-game fullscreen seen=" + (fsIgnored ?? "-") +
                   ", last hidden " + (fsHiddenAt == DateTime.MinValue ? "never" : fsHiddenAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " (" + lastReason + " " + (lastProc ?? "-") + ")") +
                   ", SHQueryUserNotificationState=" + st + "\r\nnon-game list: " + S.NonGame;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style = Native.WS_POPUP;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            shellHookMsg = Native.RegisterWindowMessage("SHELLHOOK");
            Native.RegisterShellHookWindow(Handle);
            taskbarCreatedMsg = Native.RegisterWindowMessage("TaskbarCreated");
            winEventProc = OnWinEvent;
            winEventHook = Native.SetWinEventHook(3, 3, IntPtr.Zero, winEventProc, 0, 0, 0x2); // EVENT_SYSTEM_FOREGROUND, out-of-context, skip own process
            RegisterAppBar();
            RegisterDeviceEvents();
            TaskbarRow.Host = Handle;
            TaskbarRow.HostForm = this;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            TaskbarRow.Discover();
            ApplyInteractivity();
            ApplyZOrder();
            CheckFullscreen();
            waitingFirstShell = S.Position == 0 || S.Position == 2;
            if (waitingFirstShell) firstShowTimer.Start();
            Relayout(true);
            X3Monitor.Changed += OnX3Changed;
            PhoneSync.SetReading(S.PhoneLastLevel, S.PhoneLastUtc);
            PhoneSync.Changed += OnPhoneChanged;
            ApplyPhoneSync();
            notifier.ApplyTray();
            StartScan();
            AlignClockTick();
            pollTimer.Start();
            if (openPanelAtStart) BeginInvoke((Action)ShowPanel);
        }

        /// <summary>Starts / stops the home-network listener to match the settings (no socket while off).</summary>
        public void ApplyPhoneSync()
        {
            if (S.PhoneSyncEnabled)
            {
                string before = S.PhoneSyncToken;
                S.EnsurePhoneToken();
                if (S.PhoneSyncToken != before) S.Save(); // a new token is kept at once
            }
            PhoneSync.Apply(S.PhoneSyncEnabled, S.PhoneSyncPort, S.PhoneSyncToken);
        }

        // The phone sent a valid level (listener thread): save it and rescan shortly on the UI thread.
        void OnPhoneChanged()
        {
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)delegate
                {
                    if (IsDisposed) return;
                    int l; DateTime u;
                    if (PhoneSync.GetReading(out l, out u)) { S.PhoneLastLevel = l; S.PhoneLastUtc = PhoneSync.ToUnix(u); S.SavePhoneReading(); }
                    RequestScan(250);
                });
            }
            catch (InvalidOperationException) { }
        }

        // A 2.4 GHz status reader saw a new level / asleep state, or ended (reader thread): rescan shortly on the UI thread.
        void OnX3Changed()
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)delegate { if (!IsDisposed) RequestScan(400); }); }
            catch (InvalidOperationException) { }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            X3Monitor.Changed -= OnX3Changed;
            X3Monitor.StopAll(); // cancels the pending reads, closes the receiver handles, ends the reader threads
            PhoneSync.Changed -= OnPhoneChanged;
            PhoneSync.Stop();    // closes the listening socket
            TaskbarRow.Host = IntPtr.Zero;
            pollTimer.Stop(); scanDebounce.Stop(); layoutDebounce.Stop(); animTimer.Stop(); hoverTimer.Stop(); blinkTimer.Stop(); firstShowTimer.Stop(); cardDelay.Stop(); fsRecheck.Stop(); zRecheck.Stop();
            HideCard();
            if (panel != null && !panel.IsDisposed) panel.Close();
            if (menu != null) { menu.Dispose(); menu = null; }
            foreach (ITaskbarRowModule m in TaskbarRow.Modules) { try { m.Shutdown(); } catch (Exception) { } }
            if (winEventHook != IntPtr.Zero) { Native.UnhookWinEvent(winEventHook); winEventHook = IntPtr.Zero; }
            Native.DeregisterShellHookWindow(Handle);
            UnregisterAppBar();
            if (devNotify != IntPtr.Zero) { Native.UnregisterDeviceNotification(devNotify); devNotify = IntPtr.Zero; }
            if (btNotify != IntPtr.Zero) { Native.UnregisterDeviceNotification(btNotify); btNotify = IntPtr.Zero; }
            if (btRadio != IntPtr.Zero) { Native.CloseHandle(btRadio); btRadio = IntPtr.Zero; }
            notifier.Dispose();
            surf.Free();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                pollTimer.Dispose(); scanDebounce.Dispose(); layoutDebounce.Dispose(); animTimer.Dispose();
                hoverTimer.Dispose(); blinkTimer.Dispose(); firstShowTimer.Dispose(); cardDelay.Dispose(); fsRecheck.Dispose(); zRecheck.Dispose();
            }
            surf.Dispose();
            base.Dispose(disposing);
        }

        // ---- event sources ----
        void RegisterAppBar()
        {
            var abd = new Native.APPBARDATA();
            abd.cbSize = Marshal.SizeOf(typeof(Native.APPBARDATA)); abd.hWnd = Handle; abd.uCallbackMessage = WM_APP_APPBAR;
            appbar = Native.SHAppBarMessage(0, ref abd) != IntPtr.Zero; // ABM_NEW: only to receive ABN_FULLSCREENAPP; no space reserved
        }

        void UnregisterAppBar()
        {
            if (!appbar) return;
            var abd = new Native.APPBARDATA();
            abd.cbSize = Marshal.SizeOf(typeof(Native.APPBARDATA)); abd.hWnd = Handle;
            Native.SHAppBarMessage(1, ref abd); // ABM_REMOVE
            appbar = false;
        }

        void RegisterDeviceEvents()
        {
            var f = new Native.DEV_BROADCAST_DEVICEINTERFACE();
            f.Size = Marshal.SizeOf(typeof(Native.DEV_BROADCAST_DEVICEINTERFACE)); f.DeviceType = 5;
            devNotify = Native.RegisterDeviceNotificationIface(Handle, ref f, 4); // all interface classes
            try
            {
                var p = new Native.BLUETOOTH_FIND_RADIO_PARAMS(); p.dwSize = 4;
                IntPtr radio;
                IntPtr find = Native.BluetoothFindFirstRadio(ref p, out radio);
                if (find != IntPtr.Zero)
                {
                    Native.BluetoothFindRadioClose(find);
                    btRadio = radio;
                    var h = new Native.DEV_BROADCAST_HANDLE();
                    h.Size = Marshal.SizeOf(typeof(Native.DEV_BROADCAST_HANDLE)); h.DeviceType = 6; h.Handle = radio;
                    btNotify = Native.RegisterDeviceNotificationHandle(Handle, ref h, 0); // Bluetooth connect/disconnect (HCI/L2CAP events)
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            CheckFullscreen();
            ScheduleFullscreenRecheck();
            ReassertTopmost();
            // Closing Quick Settings (sound flyout) moves the taskbar from a shell z-band back to the top of the
            // topmost windows ~40 ms AFTER the foreground change, covering the row until the next one: re-assert once more.
            zRecheck.Stop(); zRecheck.Start();
        }

        void ReassertTopmost()
        {
            if (!fullscreen && S.AlwaysOnTop && IsHandleCreated)
            {
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
                foreach (ITaskbarRowModule m in TaskbarRow.Modules) { try { m.BringToFront(); } catch (Exception) { } }
            }
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x0021: // WM_MOUSEACTIVATE
                    m.Result = new IntPtr(3); // MA_NOACTIVATE
                    return;
                case 0x0219: // WM_DEVICECHANGE
                    {
                        long w = m.WParam.ToInt64();
                        if (w == 0x7 || w == 0x8000 || w == 0x8004 || w == 0x8006) RequestScan(1500);
                        break;
                    }
                case 0x0218: // WM_POWERBROADCAST
                    {
                        long w = m.WParam.ToInt64();
                        if (w == 0xA || w == 0x12 || w == 0x7) RequestScan(2000);
                        break;
                    }
                case 0x007E: // WM_DISPLAYCHANGE
                case 0x02E0: // WM_DPICHANGED
                case 0x001A: // WM_SETTINGCHANGE (theme, work area)
                    ScheduleLayout();
                    break;
                case WM_APP_SHOWPANEL:
                    ShowPanel();
                    return;
                case WM_APP_EXIT:
                    Close();
                    return;
                case WM_APP_LAYOUT:
                    Relayout(false);
                    return;
                case WM_APP_DUMPSTATE: // --diag of another process asks what this instance shows
                    try { File.WriteAllText(Diag.InstanceFile, Diag.InstanceState(this, S), new UTF8Encoding(false)); m.Result = new IntPtr(1); }
                    catch (Exception) { m.Result = IntPtr.Zero; }
                    return;
                case WM_APP_APPBAR:
                    {
                        long w = m.WParam.ToInt64();
                        if (w == 2) // ABN_FULLSCREENAPP: classify at once on "opened" (the shell state lags), re-verify on "closed"
                        {
                            if (m.LParam != IntPtr.Zero) FullscreenOpened(); else CheckFullscreen();
                            ScheduleFullscreenRecheck();
                        }
                        else if (w == 1) ScheduleLayout(); // ABN_POSCHANGED
                        return;
                    }
            }
            if (shellHookMsg != 0 && m.Msg == shellHookMsg)
            {
                int code = (int)(m.WParam.ToInt64() & 0x7FFF);
                if (code == 1 || code == 2) { if (S.Position == 0 || S.Position == 2) ScheduleLayout(); } // window created/destroyed: icons may shift
                else if (code == 4) { CheckFullscreen(); ScheduleFullscreenRecheck(); } // (rude) app activated
            }
            else if (taskbarCreatedMsg != 0 && m.Msg == taskbarCreatedMsg)
            {
                UnregisterAppBar(); RegisterAppBar();
                startBtn = Rectangle.Empty; trayBtn = Rectangle.Empty;
                ScheduleLayout();
            }
            base.WndProc(ref m);
        }

        void ScheduleLayout() { layoutDebounce.Stop(); layoutDebounce.Start(); }

        public void RequestScan(int delayMs)
        {
            if (delayMs <= 0) { StartScan(); return; }
            scanDebounce.Stop(); scanDebounce.Interval = delayMs; scanDebounce.Start();
        }

        // ---- scanning ----
        void StartScan()
        {
            if (scanning) { scanAgain = true; return; }
            scanning = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<Dev> res = null;
                try { res = Scanner.Scan(null, 0); }
                catch (Exception) { res = null; }
                try { if (!IsDisposed) BeginInvoke((Action)delegate { OnScanDone(res); }); }
                catch (InvalidOperationException) { }
            });
        }

        void OnScanDone(List<Dev> res)
        {
            scanning = false;
            lastScan = DateTime.Now;
            if (res != null)
            {
                foreach (Dev d in res) { string n; if (S.Names.TryGetValue(d.Key, out n) && n.Length > 0) d.Name = n; }
                string phoneKey = S.PhoneDeviceKey;
                PhoneSync.Merge(res, S, DateTime.UtcNow); // the phone's home-network reading joins its Bluetooth row
                if (S.PhoneDeviceKey != phoneKey) S.SavePhoneReading();
                ProcessAlerts(res);
                devices = res;
            }
            if (panel != null && !panel.IsDisposed) panel.DevicesChanged();
            Relayout(false);
            if (scanAgain) { scanAgain = false; RequestScan(1000); }
            if (panel == null && card == null) Native.TrimWorkingSet();
        }

        void ProcessAlerts(List<Dev> now)
        {
            var map = new Dictionary<string, Dev>(StringComparer.OrdinalIgnoreCase);
            foreach (Dev d in now) map[d.Key] = d;
            if (last != null)
            {
                // A phone that is "connected" only through its home-network reading (Remote) is not a real
                // connection: no connect / disconnect alerts for it.
                foreach (Dev d in now)
                {
                    if (S.IsHidden(d.Key)) continue;
                    Dev p; last.TryGetValue(d.Key, out p);
                    bool was = p != null && p.Connected && !p.Remote;
                    if (d.Connected && !d.Remote && !was) ConnectionEvent(d, true);
                    if (S.NotifyFull && d.Connected && !d.Stale && d.Level == 100 && p != null && p.Level >= 0 && p.Level < 100)
                        notifier.Show(Lang.T("Battery charged"), Lang.F("{0} is fully charged (100%).", Lang.Name(d.Name)), false);
                }
                foreach (Dev p in last.Values)
                {
                    if (S.IsHidden(p.Key) || p.Remote) continue;
                    Dev d; map.TryGetValue(p.Key, out d);
                    if (p.Connected && (d == null || !d.Connected || d.Remote)) ConnectionEvent(p, false);
                }
            }
            bool anyLow = false;
            foreach (Dev d in now)
            {
                if (!d.Connected || d.Level < 0 || d.Stale || S.IsHidden(d.Key)) continue;
                if (d.Level <= S.Threshold)
                {
                    anyLow = true;
                    if (lowNotified.Add(d.Key))
                    {
                        if (S.NotifyLow) notifier.Show(Lang.T("Low battery"), Lang.F("{0} is at {1}%.", Lang.Name(d.Name), d.Level), true);
                        if (S.LowSound && !fullscreen)
                            try { Native.PlaySound("SystemExclamation", IntPtr.Zero, 0x10000 | 0x1 | 0x2); } catch (Exception) { } // alias, async, no default
                    }
                }
                else if (d.Level > S.Threshold + 2) lowNotified.Remove(d.Key);
            }
            if (anyLow && S.BlinkLow && !fullscreen) StartBlink();
            last = map;
        }

        void ConnectionEvent(Dev d, bool connected)
        {
            if (S.NotifyConnect) notifier.Show(Lang.T(connected ? "Device connected" : "Device disconnected"), Lang.F(connected ? "{0} connected." : "{0} disconnected.", Lang.Name(d.Name)), false);
            if (fullscreen) return;
            if (S.Sound)
                try { Native.PlaySound(connected ? "DeviceConnect" : "DeviceDisconnect", IntPtr.Zero, 0x10000 | 0x1 | 0x2); } catch (Exception) { }
            if (S.Effect == 1) { flashKeys.Add(d.Key); animKind |= 1; animStart = DateTime.UtcNow; animTimer.Start(); }
            else if (S.Effect == 2) { animKind |= 2; constAlpha = 50; animStart = DateTime.UtcNow; animTimer.Start(); }
        }

        // ---- effects (timers only run while an effect is active) ----
        void AnimTick(object sender, EventArgs e)
        {
            double t = (DateTime.UtcNow - animStart).TotalMilliseconds, dur = 700;
            if (t >= dur || fullscreen)
            {
                animTimer.Stop(); animKind = 0; flashKeys.Clear(); flashAmt = 0; constAlpha = 255;
                Redraw();
                return;
            }
            double k = t / dur;
            if ((animKind & 2) != 0) constAlpha = (byte)(50 + 205 * k);
            if ((animKind & 1) != 0) { flashAmt = (float)(1 - k); Redraw(); }
            else Push();
        }

        void StartBlink()
        {
            blinkUntil = DateTime.UtcNow.AddSeconds(10);
            if (!blinkTimer.Enabled) { blinkOn = false; blinkTimer.Start(); }
        }

        void BlinkTick(object sender, EventArgs e)
        {
            if (DateTime.UtcNow >= blinkUntil || fullscreen || !S.BlinkLow)
            {
                blinkTimer.Stop(); blinkOn = false; Redraw();
                return;
            }
            blinkOn = !blinkOn;
            Redraw();
        }

        // ---- fullscreen handling ----
        void ScheduleFullscreenRecheck() { fsRecheck.Stop(); fsRecheck.Start(); }

        void CheckFullscreen()
        {
            if (!IsHandleCreated) return;
            string proc;
            FsReason r = Fullscreen.Detect(Handle, tbi.Monitor, S.FsMode, S.NonGame, out proc);
            Classified(r, proc);
        }

        // ABN_FULLSCREENAPP "opened": SHQueryUserNotificationState may not have caught up yet, so decide from the
        // foreground process right away (Games only: a non-game app such as a browser or the Claude app keeps the widget).
        void FullscreenOpened()
        {
            if (S.FsMode == 2) return;
            IntPtr fg = Native.GetForegroundWindow();
            uint pid = 0;
            if (fg != IntPtr.Zero) Native.GetWindowThreadProcessId(fg, out pid);
            if (fg == Handle || pid == Native.GetCurrentProcessId()) { CheckFullscreen(); return; }
            string proc = Fullscreen.ProcessOf(fg);
            Classified(Fullscreen.Decide(S.FsMode, 2, true, proc, S.NonGame, Native.ClassName(fg)), proc);
        }

        void Classified(FsReason r, string proc)
        {
            bool busyNonGame = r == FsReason.None && S.FsMode == 0 && proc != null && Fullscreen.IsNonGame(proc, S.NonGame);
            fsIgnored = busyNonGame ? proc : null;
            if (r != FsReason.None) { fsReason = r; fsProc = proc; }
            SetFullscreen(r != FsReason.None);
        }

        void SetFullscreen(bool fs)
        {
            if (!IsHandleCreated || fs == fullscreen) return;
            fullscreen = fs;
            TaskbarRow.FullscreenActive = fs;
            if (fs) { fsHiddenAt = DateTime.Now; lastReason = fsReason; lastProc = fsProc; }
            else { fsShownAt = DateTime.Now; fsReason = FsReason.None; fsProc = null; }
            if (fs)
            {
                blinkTimer.Stop(); blinkOn = false; animTimer.Stop(); animKind = 0; constAlpha = 255; flashKeys.Clear(); flashAmt = 0;
                hoverTimer.Stop(); hoverHidden = false; hoverPeek = false;
                cardDelay.Stop(); HideCard();
                layoutDebounce.Stop();
                if (panel != null && !panel.IsDisposed) panel.Close();
                if (menu != null) menu.Close();
                Native.ShowWindow(Handle, 0); // SW_HIDE
                Native.SetWindowPos(Handle, Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
                foreach (ITaskbarRowModule m in TaskbarRow.Modules) { try { m.SetVisible(false); } catch (Exception) { } }
                Native.SetPriority(ProcessPriorityClass.Idle);
                Native.TrimWorkingSet();
            }
            else
            {
                Native.SetPriority(ProcessPriorityClass.BelowNormal);
                Native.ShowWindow(Handle, 4); // SW_SHOWNOACTIVATE
                ApplyInteractivity();
                ApplyZOrder();
                Relayout(true); // also re-places and shows the row modules
            }
        }

        // Reuse the existing minute poll; align its UI-clock refresh without adding another timer.
        void AlignClockTick()
        {
            bool custom = TaskbarRow.CustomBarBounds != null && !TaskbarRow.CustomBarBounds().IsEmpty;
            pollTimer.Interval = custom ? Math.Max(1000, 60000 - (int)(DateTime.Now.TimeOfDay.TotalMilliseconds % 60000)) : 60000;
        }
        // ---- settings ----
        public void ApplySettings(bool shell)
        {
            UiTheme.Invalidate();
            ApplyPhoneSync(); // idempotent; also after "Reset settings" (phone sync off again)
            if (TaskbarRow.CustomBarApply != null) TaskbarRow.CustomBarApply();
            AlignClockTick();
            ApplyInteractivity();
            ApplyZOrder();
            notifier.ApplyTray();
            if (!S.BlinkLow && blinkTimer.Enabled) { blinkTimer.Stop(); blinkOn = false; }
            Relayout(shell);
            CheckFullscreen(); // the "Hide in fullscreen" mode or the non-game list may have changed
            if (TaskbarRow.IslandApply != null) { try { TaskbarRow.IslandApply(); } catch (Exception) { } }
        }

        void ApplyZOrder()
        {
            if (!IsHandleCreated || fullscreen) return;
            Native.SetWindowPos(Handle, S.AlwaysOnTop ? Native.HWND_TOPMOST : Native.HWND_NOTOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }

        void ApplyInteractivity()
        {
            SetClickThrough(hoverHidden || (!S.Interactive && !S.HideOnHover && !hoverPeek));
        }

        void SetClickThrough(bool on)
        {
            if (!IsHandleCreated) return;
            int ex = Native.GetWindowLong(Handle, Native.GWL_EXSTYLE);
            int nx = on ? (ex | Native.WS_EX_TRANSPARENT) : (ex & ~Native.WS_EX_TRANSPARENT);
            if (nx != ex) Native.SetWindowLong(Handle, Native.GWL_EXSTYLE, nx);
        }

        // ---- layout & placement ----
        void Relayout(bool refreshShell)
        {
            if (!IsHandleCreated || fullscreen) return;
            tbi = Taskbar.Get(S.MonitorName);
            scale = Taskbar.Scale(tbi.Monitor);
            Rectangle customBar = TaskbarRow.CustomBarBounds == null ? Rectangle.Empty : TaskbarRow.CustomBarBounds();
            if (!customBar.IsEmpty) { tbi.Rect = customBar; tbi.Horizontal = true; tbi.Top = false; waitingFirstShell = false; }
            else if (refreshShell && (S.Position == 0 || S.Position == 2)) QueryShell(tbi.Hwnd);
            lay = BuildLayout();

            // Leave enough space for Start and the app overflow even with many paired devices.
            // Only limit the displayed columns. The devices panel still contains the full list.
            TaskbarRow.CustomModuleLimit = -1;
            if (!customBar.IsEmpty && TaskbarRow.CustomRowCapacity != null)
            {
                int room = TaskbarRow.CustomRowCapacity();
                int limit = Math.Max((int)Math.Round(128 * scale), room - (int)Math.Round(176 * scale));
                if (lay.W > limit && lay.Cells.Count > 0)
                {
                    float left = lay.Cells[0].R.Left;
                    lay.Cells.RemoveAll(delegate(Cell c) { return c.R.Left > left && c.R.Right + left > limit; });
                    float right = 0;
                    foreach (Cell cell in lay.Cells) right = Math.Max(right, cell.R.Right);
                    lay.W = (int)Math.Ceiling(right + left);
                }
                TaskbarRow.CustomModuleLimit = Math.Max(0, room - lay.W);
            }
            // The native row places modules after the battery. The floating bar centers the group.
            int thick = tbi.Horizontal ? tbi.Rect.Height : tbi.Rect.Width;
            int gap = TaskbarRow.GapFor(scale), slot = 0;
            moduleWidths = new int[TaskbarRow.Modules.Count];
            for (int i = 0; i < moduleWidths.Length; i++)
            {
                int w = 0;
                try { w = Math.Max(0, TaskbarRow.Modules[i].MeasureWidth(thick, scale)); } catch (Exception) { w = 0; }
                moduleWidths[i] = w;
                if (w > 0) slot += gap + w;
            }
            Point pos = !customBar.IsEmpty && TaskbarRow.CustomRowPlace != null
                ? TaskbarRow.CustomRowPlace(lay.W, lay.H, Math.Max(0, slot - gap))
                : ComputePosition(lay.W + slot, lay.H);
            wb = new Rectangle(pos, new Size(lay.W, lay.H));
            TaskbarRow.PillBounds = wb;
            if (waitingFirstShell) return; // avoid a visible jump before the Start button position is known
            Redraw();
            PlaceModules(thick);
            if (card != null) ShowCard();
        }

        void PlaceModules(int thick)
        {
            bool dark = UiTheme.BarDark(S);
            int gap = TaskbarRow.GapFor(scale), x = wb.Right;
            bool custom = TaskbarRow.CustomModuleLimit >= 0;
            if (custom) x = TaskbarRow.CustomModuleLeft - gap;
            bool ready = !custom || TaskbarRow.CustomModuleReady == null || TaskbarRow.CustomModuleReady();
            int y = wb.Top + wb.Height / 2 - thick / 2;
            for (int i = 0; i < TaskbarRow.Modules.Count; i++)
            {
                ITaskbarRowModule m = TaskbarRow.Modules[i];
                int w = i < moduleWidths.Length ? moduleWidths[i] : 0;
                try
                {
                    if (w <= 0 || !ready) { m.SetVisible(false); continue; }
                    x += gap;
                    m.Place(new Rectangle(x, y, w, thick), dark, scale);
                    m.SetVisible(true);
                    x += w;
                }
                catch (Exception) { }
            }
        }

        void QueryShell(IntPtr taskbar)
        {
            if (uiaBusy || taskbar == IntPtr.Zero) return;
            uiaBusy = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Rectangle st = Rectangle.Empty, tr = Rectangle.Empty;
                try { ShellLocator.Find(taskbar, out st, out tr); }
                catch (Exception) { }
                try
                {
                    if (!IsDisposed) BeginInvoke((Action)delegate
                    {
                        uiaBusy = false;
                        bool changed = st != startBtn || tr != trayBtn || shellTaskbar != taskbar || waitingFirstShell;
                        startBtn = st; trayBtn = tr; shellTaskbar = taskbar;
                        waitingFirstShell = false;
                        if (changed) Relayout(false);
                    });
                }
                catch (InvalidOperationException) { }
            });
        }

        // w = width of the whole row (pill + module slots); returns the pill position.
        Point ComputePosition(int w, int h)
        {
            Rectangle r = tbi.Rect;
            int gap = (int)Math.Round(8 * scale);
            if (S.Position == 3 && S.CustomX != int.MinValue && S.CustomY != int.MinValue)
            {
                var c = new Rectangle(S.CustomX, S.CustomY, w, h);
                // dropped onto the taskbar: keep the x the user chose, centre vertically in the bar
                if (tbi.Horizontal && c.IntersectsWith(tbi.Rect)) c.Y = r.Top + (r.Height - h) / 2;
                foreach (Screen s in Screen.AllScreens)
                    if (s.Bounds.IntersectsWith(c)) return c.Location;
            }
            if (!tbi.Horizontal) return new Point(r.Left + (r.Width - lay.W) / 2, r.Top + gap);
            int y = r.Top + (r.Height - h) / 2, x;
            switch (S.Position)
            {
                case 1: x = r.Left + gap; break;
                case 2: x = TrayLeft() - w - gap; break;
                default:
                    {
                        Rectangle st = shellTaskbar == tbi.Hwnd ? startBtn : Rectangle.Empty;
                        if (st.IsEmpty) st = Taskbar.ChildRect(tbi.Hwnd, "Start");
                        if (!st.IsEmpty && st.Left - w - gap >= r.Left + gap) x = st.Left - w - gap;
                        else if (!st.IsEmpty || !Taskbar.Centered()) x = TrayLeft() - w - gap; // Start is at the far left
                        else x = r.Left + r.Width / 2 - w - (int)(160 * scale);
                        break;
                    }
            }
            x = Math.Max(r.Left, Math.Min(r.Right - w, x));
            return new Point(x, y);
        }

        int TrayLeft()
        {
            int left = int.MaxValue;
            Rectangle tr = shellTaskbar == tbi.Hwnd ? trayBtn : Rectangle.Empty;
            if (!tr.IsEmpty) left = tr.Left;
            Rectangle n = Taskbar.ChildRect(tbi.Hwnd, "TrayNotifyWnd");
            if (!n.IsEmpty && n.Left > tbi.Rect.Left) left = Math.Min(left, n.Left);
            if (left == int.MaxValue) left = tbi.Rect.Right - (int)(200 * scale);
            return left;
        }

        List<Dev> VisibleDevices()
        {
            var v = new List<Dev>();
            foreach (Dev d in devices) if (d.Connected && !S.IsHidden(d.Key) && !(S.HideNoBattery && d.Level < 0)) v.Add(d);
            if (S.ShowDisconnected) foreach (Dev d in devices) if (!d.Connected && !S.IsHidden(d.Key) && !(S.HideNoBattery && d.Level < 0)) v.Add(d);
            return S.Ordered(v);
        }

        static Font WidgetFont(float px) { return new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel); }

        static string LevelText(Dev d)
        {
            if (d == null || d.Level < 0) return "--";
            return d.Level.ToString(CultureInfo.InvariantCulture) + "%";
        }

        Lay BuildLayout()
        {
            var L = new Lay();
            float s = scale;
            int thick = tbi.Horizontal ? tbi.Rect.Height : tbi.Rect.Width;
            if (thick < (int)(28 * s)) thick = (int)(48 * s);
            List<Dev> vis = VisibleDevices();
            int n = Math.Max(1, vis.Count);
            bool grid = S.Layout == 1, glass = S.Style == 4;
            int rows = (grid && n > 1) ? 2 : 1;
            // Liquid Glass: same capsule body height as the media strip's glass (32 px at a 48 px taskbar) plus
            // 3 px above and below for the soft shadow, so the bodies line up across the row.
            L.H = (int)Math.Round(thick * (glass ? (grid ? 0.88f : 0.79f) : (grid ? 0.84f : 0.70f)));
            bool dockGlass = glass && S.CustomTaskbar;
            if (dockGlass && !grid) L.H = (int)Math.Round(thick * 0.75f);
            float vMargin = glass ? (float)Math.Round((dockGlass ? 2 : 3) * s) : 0f;
            float rowGap = rows == 2 ? 2 * s : 0;
            float rowH = (L.H - 2 * vMargin - (rows == 2 && !glass ? 4 * s : 0) - rowGap) / rows;
            float u = (S.IconSize == 0 ? 14f : S.IconSize == 2 ? 20f : 16f) * s;
            u = Math.Min(u, rowH * (rows == 2 ? 0.80f : 0.62f));
            if (dockGlass && !grid) u = Math.Min(rowH * 0.6f, u);
            L.U = u;
            L.Gap = Math.Max(2f, u * 0.36f);
            L.FontPx = Math.Max(8f, u * 0.80f);
            bool vert = S.Orientation == 1;
            L.BattW = vert ? u * 0.56f : u * 1.36f;
            L.BattH = vert ? u * 0.98f : u * 0.68f;
            bool cap = S.Style == 2 || glass; // one capsule per device
            L.PadX = glass ? u * 0.78f : (cap ? u * 0.62f : u * 0.12f);
            if (dockGlass) L.PadX = u * 0.62f;
            float colGap = glass ? (dockGlass ? 9 : 5) * s : (cap ? 4 * s : u * 0.6f);
            float outer = glass ? 3 * s : (cap ? 1 * s : (S.Style == 1 ? 3 * s : 8 * s));
            float top = (L.H - (rows * rowH + rowGap)) / 2f;
            using (Font f = WidgetFont(L.FontPx))
            using (var bmp = new Bitmap(1, 1))
            using (Graphics mg = Graphics.FromImage(bmp))
            {
                L.TextMin = mg.MeasureString("88%", f, 1000, StringFormat.GenericTypographic).Width;
                float x = outer;
                int i = 0, cols = (n + rows - 1) / rows;
                for (int col = 0; col < cols; col++)
                {
                    float colW = 0;
                    var cells = new List<Cell>();
                    for (int r = 0; r < rows && i < n; r++, i++)
                    {
                        Dev d = vis.Count == 0 ? null : vis[i];
                        float cw = L.PadX * 2 + ContentWidth(L, d, mg, f);
                        var c = new Cell();
                        c.D = d;
                        c.R = new RectangleF(x, top + r * (rowH + rowGap), cw, rowH);
                        cells.Add(c);
                        colW = Math.Max(colW, cw);
                    }
                    foreach (Cell c in cells) { if (!cap) c.R.Width = colW; L.Cells.Add(c); }
                    x += colW + (col < cols - 1 ? colGap : 0);
                }
                L.W = Math.Max(1, (int)Math.Ceiling(x + outer));
            }
            return L;
        }

        // A mouse has a distinctive outline. A compact percentage beside it leaves more
        // space for the other devices. Keep the battery symbol for charging and icon-only mode.
        bool CompactMouse(Dev d)
        {
            return S.CustomTaskbar && S.Style == 4 && S.Elements == 0 &&
                d != null && d.Kind == Kind.Mouse && d.Level >= 0 && !d.Charging;
        }

        float ContentWidth(Lay L, Dev d, Graphics mg, Font f)
        {
            float w = L.U + L.Gap;
            if (!CompactMouse(d))
            {
                if (S.Elements != 1) w += L.BattW;
                if (S.Elements == 0) w += L.Gap * 0.8f;
            }
            if (S.Elements != 2) w += Math.Max(L.TextMin, mg.MeasureString(LevelText(d), f, 1000, StringFormat.GenericTypographic).Width);
            return w;
        }

        // ---- rendering ----
        void Redraw()
        {
            if (lay == null || fullscreen || !IsHandleCreated || waitingFirstShell) return;
            if (!surf.Ensure(lay.W, lay.H)) return;
            using (Graphics g = Graphics.FromImage(surf.Bitmap)) DrawWidget(g, lay);
            Push();
        }

        void Push()
        {
            if (!IsHandleCreated || fullscreen) return;
            surf.Push(Handle, wb.X, wb.Y, hoverHidden ? (byte)0 : constAlpha);
        }

        void DrawWidget(Graphics g, Lay L)
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            bool dark = UiTheme.BarDark(S), neon = S.Style == 3, glass = S.Style == 4;
            Color fg = glass ? Glass.Ink(dark) : (neon ? Color.FromArgb(235, 245, 255) : (dark ? Color.FromArgb(244, 244, 244) : Color.FromArgb(24, 24, 24)));
            int a = Math.Max(1, S.Opacity * 255 / 100);
            Color bg = neon ? Color.FromArgb(a, 8, 10, 22) : (dark ? Color.FromArgb(a, 28, 28, 30) : Color.FromArgb(a, 250, 250, 251));
            // Alpha-1 base keeps the whole rectangle hit-testable even at 0 % opacity.
            using (var hit = new SolidBrush(Color.FromArgb(1, 0, 0, 0))) g.FillRectangle(hit, 0, 0, L.W, L.H);
            RectangleF all = new RectangleF(0.5f, 0.5f, L.W - 1f, L.H - 1f);
            float rad = Math.Min(L.H / 2f, 7f * scale);
            if (glass && S.CustomTaskbar)
            {
                foreach (Cell c in L.Cells)
                {
                    using (GraphicsPath p = Art.Round(c.R, c.R.Height / 2f))
                    using (var fill = new SolidBrush(Color.FromArgb((dark ? 30 : 130) * S.Opacity / 100, Color.White)))
                    using (var rim = new Pen(dark ? Color.FromArgb(84, 229, 241, 250) : Color.FromArgb(56, 43, 65, 85), Math.Max(1f, scale)))
                    { g.FillPath(fill, p); g.DrawPath(rim, p); }
                }
            }
            else if (glass) // shadows first, so no capsule's shadow lies over its neighbour's body
            {
                foreach (Cell c in L.Cells) Glass.Shadow(g, c.R, c.R.Height / 2f, dark, scale);
                float tint = 0.45f + 0.55f * S.Opacity / 100f; // "Background opacity" = strength of the glass tint
                foreach (Cell c in L.Cells) Glass.Paint(g, c.R, c.R.Height / 2f, dark, scale, tint, false);
            }
            else if (S.Style != 2)
            {
                using (GraphicsPath p = Art.Round(all, rad))
                {
                    using (var b = new SolidBrush(bg)) g.FillPath(b, p);
                    if (S.Style == 0)
                        using (var pen = new Pen(Color.FromArgb(dark ? 64 : 52, fg.R, fg.G, fg.B), 1f)) g.DrawPath(pen, p);
                }
                if (neon)
                    using (GraphicsPath p = Art.Round(RectangleF.Inflate(all, -2.5f * scale, -2.5f * scale), Math.Max(1f, rad - 2.5f * scale)))
                        Art.Stroke(g, p, Color.FromArgb(190, NeonA), Math.Max(1f, scale), true);
            }
            using (Font f = WidgetFont(L.FontPx))
                foreach (Cell c in L.Cells)
                {
                    if (S.Style == 2) // capsule: dark pill + thin light outline
                        using (GraphicsPath p = Art.Round(RectangleF.Inflate(c.R, -0.5f, -0.5f), (c.R.Height - 1f) / 2f))
                        {
                            using (var b = new SolidBrush(bg)) g.FillPath(b, p);
                            using (var pen = new Pen(Color.FromArgb(dark ? 118 : 92, fg.R, fg.G, fg.B), Math.Max(1f, scale))) g.DrawPath(pen, p);
                        }
                    DrawCell(g, L, c, fg, dark, neon, f);
                }
        }

        static Color Mul(Color c, int alpha) { return Color.FromArgb(Math.Max(0, Math.Min(255, c.A * alpha / 255)), c.R, c.G, c.B); }

        void DrawCell(Graphics g, Lay L, Cell c, Color fg, bool dark, bool neon, Font f)
        {
            Dev d = c.D;
            float u = L.U, sw = Math.Max(1.1f, u / 10.5f);
            float cy = c.R.Y + c.R.Height / 2f, x = c.R.X + L.PadX;
            bool connected = d == null || d.Connected;
            // asleep (2.4 GHz mouse) or stale (phone: no network update for 90 min): last reading, drawn dimmer
            int dim = connected ? (d != null && (d.Asleep || d.Stale) && d.Level >= 0 ? (S.Style == 4 && !dark ? 170 : 150) : 255) : 110;
            Color iconC = Mul(neon ? NeonA : fg, neon ? dim : dim * 215 / 255);
            Art.Device(g, d == null ? Kind.Generic : d.Kind, new RectangleF(x, cy - u / 2f, u, u), iconC, sw, neon);
            x += u + L.Gap;
            Color boltEdge = dark || neon ? Color.FromArgb(20, 20, 24) : Color.White;
            var br = new RectangleF(x, cy - L.BattH / 2f, L.BattW, L.BattH);
            if (d == null || d.Level < 0)
            {
                // No battery level available: empty, dimmed battery and "--" (never an invented number).
                Color dimC = Mul(fg, connected ? 140 : 80);
                if (S.Elements != 1) { Art.Battery(g, br, S.Orientation == 1, 0, dimC, dimC, false, sw, false, fg, boltEdge); x += L.BattW + L.Gap * 0.8f; }
                if (S.Elements != 2) DrawLevelText(g, f, "--", x, cy, dimC, false);
                return;
            }
            bool low = d.Connected && d.Level <= S.Threshold;
            int alpha = Math.Min(dim, (blinkOn && low) ? 45 : 255);
            Color lvl = S.LevelColor(d.Level), outline, fill, text;
            switch (S.IconStyle)
            {
                case 1: outline = fg; fill = fg; break;
                case 2: outline = lvl; fill = Color.FromArgb(110, lvl); break;
                default: outline = Color.FromArgb(225, fg.R, fg.G, fg.B); fill = lvl; break;
            }
            text = (S.IconStyle == 0 && low) ? S.Low : fg;
            if (neon) { outline = lvl; fill = lvl; text = lvl; }
            outline = Mul(outline, alpha); fill = Mul(fill, alpha); text = Mul(text, alpha);
            if (S.Elements != 1 && !CompactMouse(d))
            {
                Art.Battery(g, br, S.Orientation == 1, d.Level, outline, fill, d.Charging, sw, neon, Mul(fg, alpha), boltEdge);
                x += L.BattW + L.Gap * 0.8f;
            }
            if (S.Elements != 2) DrawLevelText(g, f, LevelText(d), x, cy, text, neon);
            if (flashAmt > 0 && flashKeys.Contains(d.Key))
                using (GraphicsPath p = Art.Round(c.R, S.Style == 2 || S.Style == 4 ? c.R.Height / 2f : Math.Min(c.R.Height / 2f, 6f * scale)))
                using (var b = new SolidBrush(Color.FromArgb((int)(flashAmt * 130), NeonA))) g.FillPath(b, p);
        }

        void DrawLevelText(Graphics g, Font f, string t, float x, float cy, Color c, bool glow)
        {
            float lh = f.GetHeight(g);
            float y = cy - lh / 2f + lh * 0.02f;
            if (S.Style == 4 && !S.CustomTaskbar && !glow) // Liquid Glass: soft halo keeps the number readable over anything behind the glass
            {
                Color h = Glass.Halo(UiTheme.BarDark(S));
                Art.HaloText(g, t, f, c, Color.FromArgb(h.A * c.A / 255, h), x, y, Math.Max(1.6f, 2.2f * scale));
                return;
            }
            if (!glow)
            {
                using (var b = new SolidBrush(c)) g.DrawString(t, f, b, x, y, StringFormat.GenericTypographic);
                return;
            }
            using (var p = new GraphicsPath())
            {
                p.AddString(t, f.FontFamily, (int)f.Style, f.Size, new PointF(x, y), StringFormat.GenericTypographic);
                Art.Fill(g, p, c, true, Math.Max(0.8f, scale * 0.8f));
            }
        }

        // ---- hover card ----
        bool CardAllowed() { return !fullscreen && !hoverHidden && !mouseDownL && (panel == null || panel.IsDisposed) && lay != null; }

        int CellAt(Point client)
        {
            if (lay == null || lay.Cells.Count == 0) return -1;
            int best = -1; float bestD = float.MaxValue;
            for (int i = 0; i < lay.Cells.Count; i++)
            {
                RectangleF r = lay.Cells[i].R;
                if (r.Contains(client)) return i;
                float dx = Math.Max(0, Math.Max(r.Left - client.X, client.X - r.Right));
                float dy = Math.Max(0, Math.Max(r.Top - client.Y, client.Y - r.Bottom));
                float dist = dx * dx + dy * dy;
                if (dist < bestD) { bestD = dist; best = i; }
            }
            return best;
        }

        void UpdateHover(Point client)
        {
            int idx = CellAt(client);
            if (idx == hoverCell) return;
            hoverCell = idx;
            if (card != null) ShowCard();
            else { cardDelay.Stop(); cardDelay.Start(); } // one-shot, only while hovering
        }

        void ShowCard()
        {
            if (!CardAllowed() || hoverCell < 0 || hoverCell >= lay.Cells.Count) { HideCard(); return; }
            Cell c = lay.Cells[hoverCell];
            var anchor = new Rectangle(wb.X + (int)c.R.X, wb.Y, Math.Max(1, (int)c.R.Width), wb.Height);
            if (card == null || card.IsDisposed) card = new HoverCard();
            card.ShowFor(c.D, anchor, !tbi.Top, S, scale);
        }

        void HideCard()
        {
            cardDelay.Stop();
            if (card == null) return;
            HoverCard old = card;
            card = null;
            old.Close();
            old.Dispose();
        }

        // ---- mouse ----
        bool Clickable { get { return S.Interactive || hoverPeek; } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            HideCard();
            if (!Clickable || hoverHidden) return;
            if (e.Button == MouseButtons.Left) { mouseDownL = true; dragging = false; downPt = Cursor.Position; downWin = wb.Location; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (S.HideOnHover && !hoverHidden && !hoverPeek && !mouseDownL) { BeginHoverHide(); return; }
            if (!mouseDownL) { UpdateHover(e.Location); return; }
            Point p = Cursor.Position;
            int dx = p.X - downPt.X, dy = p.Y - downPt.Y;
            int slop = Math.Max(6, (int)(8 * scale)); // generous threshold so a shaky click does not become a move
            if (!dragging && !S.LockPosition && !S.CustomTaskbar && (Math.Abs(dx) > slop || Math.Abs(dy) > slop)) dragging = true;
            if (dragging)
            {
                wb.Location = new Point(downWin.X + dx, downWin.Y + dy);
                Native.SetWindowPos(Handle, IntPtr.Zero, wb.X, wb.Y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                TaskbarRow.PillBounds = wb;
                PlaceModules(tbi.Horizontal ? tbi.Rect.Height : tbi.Rect.Width);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverCell = -1;
            HideCard();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && mouseDownL)
            {
                mouseDownL = false;
                if (dragging)
                {
                    dragging = false;
                    S.Position = 3; S.CustomX = wb.X; S.CustomY = wb.Y; S.Save();
                    Relayout(false); // snaps to the taskbar centre line when dropped on the bar, re-places modules
                    if (panel != null && !panel.IsDisposed) panel.SettingsChangedExternally();
                }
                else if (Clickable) TogglePanel();
            }
            else if (e.Button == MouseButtons.Right && Clickable && !hoverHidden) ShowMenu(Cursor.Position);
        }

        void BeginHoverHide()
        {
            HideCard();
            hoverHidden = true;
            SetClickThrough(true);
            Push();
            hoverTimer.Start();
        }

        // Runs only while the cursor is over a hover-hidden widget.
        void HoverTick(object sender, EventArgs e)
        {
            Point p = Cursor.Position;
            bool inside = wb.Contains(p);
            bool ctrl = (Native.GetKeyState(0x11) & 0x8000) != 0;
            if (inside && ctrl && hoverHidden)
            {
                hoverHidden = false; hoverPeek = true;
                SetClickThrough(false); Push();
                return;
            }
            if (!inside && !mouseDownL)
            {
                hoverTimer.Stop();
                hoverHidden = false; hoverPeek = false;
                ApplyInteractivity();
                Push();
            }
        }

        // ---- panel & menu ----
        public void ShowPanel()
        {
            if (fullscreen) return;
            HideCard();
            if (panel != null && !panel.IsDisposed) { panel.Activate(); return; }
            if (lay == null) Relayout(false);
            panel = new BatteryPanel(this, S, scale);
            panel.FormClosed += delegate
            {
                panel = null;
                S.Save();
                if (!IsDisposed) BeginInvoke((Action)Native.TrimWorkingSet);
            };
            panel.ShowNear(wb, tbi.Top);
        }

        void TogglePanel()
        {
            if (panel != null && !panel.IsDisposed) panel.Close();
            else ShowPanel();
        }

        void SetPosition(int pos)
        {
            S.Position = pos;
            if (pos == 3 && (S.CustomX == int.MinValue || S.CustomY == int.MinValue)) { S.CustomX = wb.X; S.CustomY = wb.Y; }
            S.Save();
            ApplySettings(true);
            if (panel != null && !panel.IsDisposed) panel.SettingsChangedExternally();
        }

        internal void ShowMenu(Point at)
        {
            HideCard();
            if (menu != null) menu.Close();
            Palette pal = Palette.Make(UiTheme.PanelDark(S));
            var m = new ContextMenuStrip();
            m.Renderer = new MenuRenderer(pal);
            m.ShowImageMargin = false; m.ShowCheckMargin = true;
            if (Lang.Rtl) m.RightToLeft = RightToLeft.Yes;
            m.Items.Add(MakeItem(Lang.T("Open BatteryDock"), false, delegate { if (!IsDisposed) BeginInvoke((Action)ShowPanel); }, pal));
            m.Items.Add(MakeItem(Lang.T("Refresh now"), false, delegate { StartScan(); }, pal));
            m.Items.Add(new ToolStripSeparator());
            var pos = new ToolStripMenuItem(Lang.T("Position"));
            pos.ForeColor = pal.Text;
            string[] names = { Lang.T("Next to Start"), Lang.T("Taskbar left edge"), Lang.T("Next to tray"), Lang.T("Custom (drag to move)") };
            for (int i = 0; i < names.Length; i++)
            {
                int idx = i;
                pos.DropDownItems.Add(MakeItem(names[i], S.Position == i, delegate { SetPosition(idx); }, pal));
            }
            var dd = pos.DropDown as ToolStripDropDownMenu;
            if (dd != null) { dd.Renderer = m.Renderer; dd.ShowImageMargin = false; dd.ShowCheckMargin = true; if (Lang.Rtl) dd.RightToLeft = RightToLeft.Yes; }
            m.Items.Add(pos);
            m.Items.Add(MakeItem(Lang.T("Always on top"), S.AlwaysOnTop, delegate { S.AlwaysOnTop = !S.AlwaysOnTop; S.Save(); ApplySettings(false); }, pal));
            m.Items.Add(MakeItem(Lang.T("Lock position"), S.LockPosition, delegate
            {
                S.LockPosition = !S.LockPosition; S.Save();
                if (panel != null && !panel.IsDisposed) panel.SettingsChangedExternally();
            }, pal));
            if (TaskbarRow.CustomBarApply != null)
                m.Items.Add(MakeItem(Lang.T("Custom taskbar"), S.CustomTaskbar, delegate { S.CustomTaskbar = !S.CustomTaskbar; S.Save(); ApplySettings(true); }, pal));
            if (TaskbarRow.IslandApply != null)
                m.Items.Add(MakeItem(Lang.T("Island"), S.Island, delegate
                {
                    S.Island = !S.Island; S.Save(); ApplySettings(false);
                    if (panel != null && !panel.IsDisposed) panel.SettingsChangedExternally();
                }, pal));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(MakeItem(Lang.T("Exit BatteryDock"), false, delegate { if (!IsDisposed) BeginInvoke((Action)Close); }, pal));
            m.Closed += delegate
            {
                if (IsDisposed || !IsHandleCreated) { m.Dispose(); return; }
                BeginInvoke((Action)delegate { if (menu == m) menu = null; m.Dispose(); });
            };
            menu = m;
            m.Show(at);
        }

        /// <summary>Previews / tests: the pill exactly as drawn on a taskbar of the given thickness (no window).</summary>
        internal static Bitmap RenderPill(Settings s, List<Dev> devs, float scale, int thickness)
        {
            using (var w = new Widget(s, false))
            {
                w.devices = devs;
                var t = new TaskbarInfo(); t.Horizontal = true; t.Rect = new Rectangle(0, 0, 1920, thickness);
                w.tbi = t; w.scale = scale;
                Lay L = w.BuildLayout();
                var b = new Bitmap(L.W, L.H, PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(b)) w.DrawWidget(g, L);
                return b;
            }
        }

        // --preview: renders the pill in every style plus the hover card offscreen (no windows are created).
        internal static Bitmap RenderPreview(Settings s, List<Dev> devs)
        {
            var parts = new List<Bitmap>();
            using (var w = new Widget(s, false))
            {
                w.devices = devs;
                TaskbarInfo t = Taskbar.Get(s.MonitorName);
                w.tbi = t;
                w.scale = Taskbar.Scale(t.Monitor);
                int keep = s.Style;
                int[] order = { 4, 2, 0, 1, 3 }; // Liquid Glass (default) first
                foreach (int st in order)
                {
                    s.Style = st;
                    Lay L = w.BuildLayout();
                    var b = new Bitmap(L.W, L.H, PixelFormat.Format32bppPArgb);
                    using (Graphics g = Graphics.FromImage(b)) w.DrawWidget(g, L);
                    parts.Add(b);
                }
                s.Style = keep;
                List<Dev> vis = w.VisibleDevices();
                if (vis.Count == 0) vis.Add(null);
                foreach (Dev d in vis)
                    using (var c = new HoverCard())
                    {
                        int m, ch;
                        if (c.Render(d, s, w.scale, out m, out ch)) parts.Add(c.Snapshot());
                    }
            }
            int pad = 12, width = 0, height = pad;
            foreach (Bitmap b in parts) { width = Math.Max(width, b.Width); height += b.Height + pad; }
            var outB = new Bitmap(width + 2 * pad, height);
            using (Graphics g = Graphics.FromImage(outB))
            {
                g.Clear(UiTheme.BarDark(s) ? Color.FromArgb(28, 28, 28) : Color.FromArgb(238, 238, 240));
                int y = pad;
                foreach (Bitmap b in parts) { g.DrawImage(b, pad, y, b.Width, b.Height); y += b.Height + pad; b.Dispose(); }
            }
            return outB;
        }

        static ToolStripMenuItem MakeItem(string text, bool check, EventHandler click, Palette pal)
        {
            var it = new ToolStripMenuItem(text);
            it.Checked = check; it.ForeColor = pal.Text;
            it.Click += click;
            return it;
        }
    }

    internal sealed class MenuColors : ProfessionalColorTable
    {
        readonly Palette p;
        public MenuColors(Palette p) { this.p = p; UseSystemColors = false; }
        public override Color ToolStripDropDownBackground { get { return p.Card; } }
        public override Color ImageMarginGradientBegin { get { return p.Card; } }
        public override Color ImageMarginGradientMiddle { get { return p.Card; } }
        public override Color ImageMarginGradientEnd { get { return p.Card; } }
        public override Color MenuItemSelected { get { return p.CardHi; } }
        public override Color MenuItemSelectedGradientBegin { get { return p.CardHi; } }
        public override Color MenuItemSelectedGradientEnd { get { return p.CardHi; } }
        public override Color MenuItemBorder { get { return p.CardHi; } }
        public override Color MenuBorder { get { return p.Border; } }
        public override Color SeparatorDark { get { return p.Border; } }
        public override Color SeparatorLight { get { return p.Card; } }
        public override Color CheckBackground { get { return p.Card; } }
        public override Color CheckSelectedBackground { get { return p.CardHi; } }
        public override Color CheckPressedBackground { get { return p.CardHi; } }
    }

    internal sealed class MenuRenderer : ToolStripProfessionalRenderer
    {
        readonly Palette p;
        public MenuRenderer(Palette p) : base(new MenuColors(p)) { this.p = p; RoundedEdges = false; }
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = p.Text; base.OnRenderArrow(e); }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { e.TextColor = e.Item.Enabled ? p.Text : p.Sub; base.OnRenderItemText(e); }
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = e.ImageRectangle;
            using (var pen = new Pen(p.Accent, 2f))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, new PointF[]
                {
                    new PointF(r.Left + r.Width * 0.18f, r.Top + r.Height * 0.52f),
                    new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.76f),
                    new PointF(r.Left + r.Width * 0.84f, r.Top + r.Height * 0.26f)
                });
            }
        }
    }

    // ------------------------------------------------------------------------
    // Notifications: Windows balloon/toast via a temporary tray icon, or own popup
    // ------------------------------------------------------------------------
    internal sealed class Notifier : IDisposable
    {
        readonly Widget W;
        NotifyIcon icon; Icon iconObj; IntPtr hIcon;
        readonly WinTimer kill;
        ToastForm toast;

        public Notifier(Widget w)
        {
            W = w;
            kill = new WinTimer(); kill.Interval = 20000;
            kill.Tick += delegate { kill.Stop(); if (!W.Cfg.TrayIcon) DropIcon(); };
        }

        public void Show(string title, string text, bool warn)
        {
            if (W.IsFullscreen) return; // never pop anything over a game
            if (W.Cfg.WinNotify)
            {
                EnsureIcon();
                icon.ShowBalloonTip(6000, title, text, warn ? ToolTipIcon.Warning : ToolTipIcon.Info);
                kill.Stop(); kill.Start();
            }
            else
            {
                if (toast != null && !toast.IsDisposed) toast.Close();
                toast = new ToastForm(W, title, text, warn);
                toast.ShowToast();
            }
        }

        /// <summary>Permanent icon while the "TrayIcon" setting is on; balloons reuse it.</summary>
        public void ApplyTray()
        {
            if (W.Cfg.TrayIcon) EnsureIcon();
            else if (!kill.Enabled) DropIcon(); // a pending balloon keeps it until the timer ends
        }

        void EnsureIcon()
        {
            if (icon != null) return;
            MakeIcon(); // placeholder image and name for now
            icon = new NotifyIcon();
            icon.Icon = iconObj; icon.Text = "BatteryDock";
            icon.MouseUp += delegate (object o, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) W.ShowPanel();
                else if (e.Button == MouseButtons.Right)
                {
                    Native.SetForegroundWindow(W.Handle); // so a click elsewhere closes the menu
                    W.ShowMenu(Cursor.Position);
                }
            };
            icon.Visible = true;
        }

        void MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    Art.Logo(g, new RectangleF(1, 1, 30, 30), Color.FromArgb(0x5A, 0xB0, 0xFF), Color.FromArgb(14, 20, 30));
                }
                hIcon = bmp.GetHicon();
                iconObj = Icon.FromHandle(hIcon);
            }
        }

        void DropIcon()
        {
            if (icon != null) { icon.Visible = false; icon.Dispose(); icon = null; }
            if (iconObj != null) { iconObj.Dispose(); iconObj = null; }
            if (hIcon != IntPtr.Zero) { Native.DestroyIcon(hIcon); hIcon = IntPtr.Zero; }
        }

        public void Dispose()
        {
            kill.Stop(); kill.Dispose();
            DropIcon();
            if (toast != null && !toast.IsDisposed) toast.Close();
        }
    }

    internal sealed class ToastForm : Form
    {
        readonly string title, text; readonly bool warn; readonly Palette pal; readonly float sc;
        readonly Widget W; readonly WinTimer life; readonly Font fT, fB;

        public ToastForm(Widget w, string title, string text, bool warn)
        {
            W = w; this.title = title; this.text = text; this.warn = warn;
            sc = w.CurrentScale;
            pal = Palette.Make(UiTheme.PanelDark(w.Cfg));
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None; TopMost = true; BackColor = pal.Card;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            Size = new Size((int)(300 * sc), (int)(70 * sc));
            fT = new Font("Segoe UI Semibold", 13f * sc, GraphicsUnit.Pixel);
            fB = new Font("Segoe UI", 12f * sc, GraphicsUnit.Pixel);
            life = new WinTimer(); life.Interval = 5000;
            life.Tick += delegate { life.Stop(); Close(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Native.RoundCorners(Handle); }

        public void ShowToast()
        {
            Rectangle a = W.WidgetBounds;
            Rectangle wa = Screen.FromRectangle(a).WorkingArea;
            int m = (int)(8 * sc);
            int x = Math.Max(wa.Left + m, Math.Min(wa.Right - Width - m, a.Left));
            int y = a.Top - Height - (int)(10 * sc);
            if (y < wa.Top) y = a.Bottom + (int)(10 * sc);
            y = Math.Max(wa.Top + m, Math.Min(wa.Bottom - Height - m, y));
            Location = new Point(x, y);
            Show();
            life.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool rtl = Lang.Rtl;
            int bar = (int)(4 * sc);
            using (var b = new SolidBrush(warn ? W.Cfg.Low : pal.Accent)) g.FillRectangle(b, rtl ? Width - bar : 0, 0, bar, Height);
            float lx = rtl ? Width - 36 * sc : 14 * sc;
            Art.Logo(g, new RectangleF(lx, 14 * sc, 22 * sc, 22 * sc), pal.Accent, pal.Dark ? Color.FromArgb(14, 20, 30) : Color.White);
            int tx = rtl ? (int)(10 * sc) : (int)(46 * sc), tw = Width - (int)(56 * sc);
            TextRenderer.DrawText(g, title, fT, new Rectangle(tx, (int)(10 * sc), tw, (int)(22 * sc)), pal.Text, Lang.Flags(TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter));
            TextRenderer.DrawText(g, text, fB, new Rectangle(tx, (int)(32 * sc), tw, (int)(32 * sc)), pal.Sub, Lang.Flags(TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis));
            using (var pen = new Pen(pal.Border)) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Close(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { life.Dispose(); fT.Dispose(); fB.Dispose(); }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------------
    // Panel (Devices / General / Design). Created on demand, disposed on close.
    // ------------------------------------------------------------------------
    internal sealed class GlassScrollPanel : Panel
    {
        readonly BatteryPanel owner;
        public GlassScrollPanel(BatteryPanel owner)
        {
            this.owner = owner;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Glass.PaintControlBackdrop(e.Graphics, this, owner.Backdrop, owner, owner.Pal.Dark);
        }
    }

    internal sealed class BatteryPanel : Form
    {
        internal readonly Widget W; readonly Settings S;
        public Palette Pal; public readonly float Sc; public bool DialogOpen;
        internal Bitmap Backdrop;
        public readonly Font FTitle, FText, FSmall, FSemi;
        public readonly ToolTip Tips;   // explanations for devices without a battery reading
        internal bool NoActivate { get; set; } // tests: render without taking the foreground
        int tab, hoverTab = -1; bool hoverClose;
        readonly string[] tabs = { "Devices", "General", "Design" };
        readonly Panel page;
        List<Control> rows = new List<Control>();

        public BatteryPanel(Widget w, Settings s, float sc)
        {
            W = w; S = s; Sc = sc;
            Text = "BatteryDock";
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            TopMost = true; KeyPreview = true; AutoScaleMode = AutoScaleMode.None;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            ClientSize = new Size(D(330), D(470));
            FTitle = new Font("Segoe UI Semibold", 15f * sc, GraphicsUnit.Pixel);
            FText = new Font("Segoe UI", 13f * sc, GraphicsUnit.Pixel);
            FSmall = new Font("Segoe UI", 11.5f * sc, GraphicsUnit.Pixel);
            FSemi = new Font("Segoe UI Semibold", 13f * sc, GraphicsUnit.Pixel);
            Tips = new ToolTip();
            Tips.AutoPopDelay = 15000; Tips.InitialDelay = 300; Tips.ReshowDelay = 100;
            page = new GlassScrollPanel(this);
            page.AutoScroll = true;
            page.SetBounds(0, D(92), ClientSize.Width, ClientSize.Height - D(92) - D(8));
            page.HandleCreated += delegate { ThemeScrollbar(); };
            Controls.Add(page);
            Pal = Palette.Make(UiTheme.PanelDark(S));
            BackColor = Pal.Bg; page.BackColor = Pal.Bg;
            BuildPage(false);
        }

        public int D(float v) { return (int)Math.Round(v * Sc); }
        public int RowWidth { get { return page.Width - D(14) - D(18) - D(4); } }
        protected override bool ShowWithoutActivation { get { return NoActivate; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.RoundCorners(Handle);
            BorderColor();
        }

        void BorderColor()
        {
            int c = Pal.Border.R | (Pal.Border.G << 8) | (Pal.Border.B << 16);
            try { Native.DwmSetWindowAttribute(Handle, 34, ref c, 4); } catch (Exception) { }
        }

        void ThemeScrollbar()
        {
            try { Native.SetWindowTheme(page.Handle, Pal.Dark ? "DarkMode_Explorer" : "Explorer", null); } catch (Exception) { }
        }

        public void ShowNear(Rectangle anchor, bool taskbarTop)
        {
            Rectangle wa = Screen.FromRectangle(anchor).WorkingArea;
            int m = D(8);
            int x = anchor.Left + anchor.Width / 2 - Width / 2;
            int y = taskbarTop ? anchor.Bottom + D(10) : anchor.Top - Height - D(10);
            if (!taskbarTop && y < wa.Top) y = anchor.Bottom + D(10);
            x = Math.Max(wa.Left + m, Math.Min(wa.Right - Width - m, x));
            y = Math.Max(wa.Top + m, Math.Min(wa.Bottom - Height - m, y));
            Location = new Point(x, y);
            RefreshBackdrop();
            Show();
            Activate();
        }

        internal void RefreshBackdrop()
        {
            if (Backdrop != null) { Backdrop.Dispose(); Backdrop = null; }
            if (NoActivate || Width <= 0 || Height <= 0) return;
            Backdrop = Glass.CaptureBackdrop(new Rectangle(Location, Size), Sc, 22, Pal.Dark, Visible ? Handle : IntPtr.Zero);
        }

        public void ThemeMaybeChanged()
        {
            bool dark = UiTheme.PanelDark(S);
            if (dark == Pal.Dark) return;
            Pal = Palette.Make(dark);
            BackColor = Pal.Bg; page.BackColor = Pal.Bg;
            if (page.IsHandleCreated) ThemeScrollbar();
            if (IsHandleCreated) BorderColor();
            if (Visible) RefreshBackdrop();
            BuildPage(true);
            Invalidate();
        }

        public void Changed(bool shell)
        {
            W.ApplySettings(shell);
            bool dark = UiTheme.PanelDark(S);
            if (dark != Pal.Dark) ThemeMaybeChanged();
            else page.Invalidate(true);
        }

        public void DevicesChanged() { if (tab == 0) BuildPage(true); }
        public void SettingsChangedExternally() { BuildPage(true); }
        public void LanguageChanged() { BuildPage(true); Invalidate(); }
        internal int Tab { get { return tab; } set { tab = Math.Max(0, Math.Min(2, value)); BuildPage(false); Invalidate(); } }

        public void ScrollBy(int delta)
        {
            Point p = page.AutoScrollPosition;
            int y = Math.Max(0, -p.Y - Math.Sign(delta) * D(48));
            page.AutoScrollPosition = new Point(0, y);
        }

        void BuildPage(bool keepScroll)
        {
            int scroll = -page.AutoScrollPosition.Y;
            Tips.RemoveAll();
            page.SuspendLayout();
            page.AutoScrollPosition = new Point(0, 0);
            while (page.Controls.Count > 0)
            {
                Control c = page.Controls[0];
                page.Controls.RemoveAt(0);
                c.Dispose();
            }
            rows = new List<Control>();
            if (tab == 0) BuildDevices();
            else if (tab == 1) BuildGeneral();
            else BuildDesign();
            int y = D(4), x = D(14), w = RowWidth;
            foreach (Control c in rows)
            {
                c.SetBounds(x, y, w, c.Height);
                page.Controls.Add(c);
                y += c.Height + D(4);
            }
            page.AutoScrollMargin = new Size(0, D(10));
            page.ResumeLayout();
            if (keepScroll) page.AutoScrollPosition = new Point(0, scroll);
        }

        void Add(Control c) { rows.Add(c); }

        void BuildDevices()
        {
            List<Dev> devs = S.Ordered(W.Devices);
            Add(new HeaderRow(this, Lang.T("Devices")));
            if (devs.Count == 0)
                Add(new InfoRow(this, Lang.T("No devices found yet. Pair a Bluetooth device, or plug in a supported 2.4 GHz receiver."), RowWidth));
            for (int i = 0; i < devs.Count; i++) Add(new DeviceRow(this, d: devs[i], s: S, width: RowWidth, up: i > 0, down: i < devs.Count - 1));
            Add(new HeaderRow(this, Lang.T("Options")));
            Add(new ToggleRow(this, Lang.T("Show disconnected devices"), Lang.T("Paired devices that are currently off"),
                delegate { return S.ShowDisconnected; }, delegate (bool v) { S.ShowDisconnected = v; Changed(false); }));
            Add(new ToggleRow(this, Lang.T("Hide devices without a battery reading"), Lang.T("They stay listed here; only the taskbar skips them"),
                delegate { return S.HideNoBattery; }, delegate (bool v) { S.HideNoBattery = v; Changed(false); }));
            Add(new ButtonRow(this, Lang.T("Refresh now"), delegate { W.RequestScan(0); }));
            Add(new InfoRow(this, Lang.F("Updated {0}. Refreshes every 60 s and on device changes. Click a device to show or hide it on the taskbar.", W.LastScanText), RowWidth));
        }

        void BuildGeneral()
        {
            Add(new HeaderRow(this, Lang.T("Widget")));
            Add(new InfoRow(this, W.StatusText(), RowWidth, true));
            Add(new ChoiceRow(this, Lang.T("Position on the taskbar"), new string[] { Lang.T("By Start"), Lang.T("Left edge"), Lang.T("By tray"), Lang.T("Custom") },
                delegate { return S.Position; },
                delegate (int v)
                {
                    S.Position = v;
                    if (v == 3 && (S.CustomX == int.MinValue || S.CustomY == int.MinValue)) { S.CustomX = W.WidgetBounds.X; S.CustomY = W.WidgetBounds.Y; }
                    Changed(true);
                }));
            Screen[] screens = Screen.AllScreens;
            var names = new List<string>();
            names.Add(Lang.T("Primary"));
            foreach (Screen sc in screens) names.Add(Lang.F("Display {0}", DisplayNumber(sc)));
            Add(new ChoiceRow(this, Lang.T("Display"), names.ToArray(),
                delegate
                {
                    for (int i = 0; i < screens.Length; i++)
                        if (string.Equals(screens[i].DeviceName, S.MonitorName, StringComparison.OrdinalIgnoreCase)) return i + 1;
                    return 0;
                },
                delegate (int v) { S.MonitorName = v == 0 ? "" : screens[v - 1].DeviceName; Changed(true); }));
            Add(new ToggleRow(this, Lang.T("Tray icon"), Lang.T("Click: panel \u00B7 right-click: menu"),
                delegate { return S.TrayIcon; }, delegate (bool v) { S.TrayIcon = v; Changed(false); }));
            Add(new ToggleRow(this, Lang.T("Always on top"), Lang.T("Auto-hides during fullscreen games"),
                delegate { return S.AlwaysOnTop; }, delegate (bool v) { S.AlwaysOnTop = v; Changed(false); }));
            Add(new ToggleRow(this, Lang.T("Hide when mouse is over it"), Lang.T("Hold Ctrl while hovering to reveal it"),
                delegate { return S.HideOnHover; }, delegate (bool v) { S.HideOnHover = v; Changed(false); }));
            Add(new ToggleRow(this, Lang.T("Interactive"), Lang.T("Click: panel \u00B7 right-click: menu \u00B7 drag: move"),
                delegate { return S.Interactive; }, delegate (bool v) { S.Interactive = v; Changed(false); }));
            Add(new ToggleRow(this, Lang.T("Lock position"), Lang.T("The capsule cannot be dragged"),
                delegate { return S.LockPosition; }, delegate (bool v) { S.LockPosition = v; Changed(false); }));
            if (TaskbarRow.CustomBarApply != null)
                Add(new ToggleRow(this, Lang.T("Custom taskbar"), Lang.T("Replaces the Windows taskbar while BatteryDock runs."),
                    delegate { return S.CustomTaskbar; }, delegate (bool v) { S.CustomTaskbar = v; Changed(true); }));
            if (TaskbarRow.IslandApply != null)
            {
                Add(new ToggleRow(this, Lang.T("Island"), Lang.T("A small tab at the top centre of the screen. Hover it for media, the date and battery levels."),
                    delegate { return S.Island; }, delegate (bool v) { S.Island = v; Changed(false); }));
                Add(new HeaderRow(this, Lang.T("Island glass")));
                Add(new SliderRow(this, Lang.T("Background blur"), 0, 12, " px", delegate { return S.IslandBlur; },
                    delegate (int v) { S.IslandBlur = v; Changed(false); }, null, delegate { S.Save(); }));
                Add(new SliderRow(this, Lang.T("Glass opacity"), 0, 100, "%", delegate { return S.IslandOpacity; },
                    delegate (int v) { S.IslandOpacity = v; Changed(false); }, null, delegate { S.Save(); }));
            }

            Add(new HeaderRow(this, Lang.T("Fullscreen")));
            Add(new ChoiceRow(this, Lang.T("Hide in fullscreen"), new string[] { Lang.T("Games only"), Lang.T("Any app"), Lang.T("Never") },
                delegate { return S.FsMode; }, delegate (int v) { S.FsMode = v; Changed(false); BuildPage(true); }));
            if (S.FsMode == 0)
            {
                Add(new TextRow(this, Lang.T("Not games (process names, separated by ;)"), delegate { return S.NonGame; },
                    delegate (string v)
                    {
                        var parts = new List<string>();
                        foreach (string p in v.Split(';', ',', '\n'))
                        {
                            string n = Fullscreen.Normalize(p);
                            if (n.Length > 0 && !parts.Contains(n)) parts.Add(n);
                        }
                        S.NonGame = string.Join(";", parts.ToArray());
                        Changed(false);
                    }));
                Add(new ButtonRow(this, Lang.T("Restore the default list"), delegate { S.NonGame = Fullscreen.DefaultNonGame; Changed(false); BuildPage(true); }));
            }
            Add(new InfoRow(this, Lang.T("Games only: hides for exclusive fullscreen (Direct3D), presentation mode, and fullscreen windows whose process is not on the list. Any app: hides for every fullscreen window."), RowWidth));

            Add(new HeaderRow(this, Lang.T("Language")));
            Add(new ChoiceRow(this, Lang.T("Interface language"), new string[] { Lang.T("Automatic"), "English", "\u0627\u0644\u0639\u0631\u0628\u064A\u0629" },
                delegate { return S.Language; }, delegate (int v) { W.SetLanguage(v); }));

            Add(new HeaderRow(this, Lang.T("Alerts")));
            Add(new SliderRow(this, Lang.T("Alert threshold"), 0, 99, "%", delegate { return S.Threshold; },
                delegate (int v) { S.Threshold = v; Changed(false); }, new int[] { 10, 20, 50, 80 }));
            Add(new ToggleRow(this, Lang.T("Windows notifications"), Lang.T("Off: use BatteryDock's own popup"),
                delegate { return S.WinNotify; }, delegate (bool v) { S.WinNotify = v; Changed(false); }));
            Add(new ToggleRow(this, Lang.T("Low battery notification"), null,
                delegate { return S.NotifyLow; }, delegate (bool v) { S.NotifyLow = v; Changed(false); }));
            Add(new ToggleRow(this, Lang.T("Low battery sound"), Lang.T("Plays the Windows warning sound with the alert"),
                delegate { return S.LowSound; }, delegate (bool v) { S.LowSound = v; Changed(false); }));
            Add(new ToggleRow(this, Lang.T("Connect / disconnect notification"), null,
                delegate { return S.NotifyConnect; }, delegate (bool v) { S.NotifyConnect = v; Changed(false); }));
            Add(new ToggleRow(this, Lang.T("Battery charged (100%) alert"), null,
                delegate { return S.NotifyFull; }, delegate (bool v) { S.NotifyFull = v; Changed(false); }));
            Add(new ToggleRow(this, Lang.T("Blink on low battery"), Lang.T("Blinks for 10 s after each check, then stops"),
                delegate { return S.BlinkLow; }, delegate (bool v) { S.BlinkLow = v; Changed(false); }));
            Add(new ButtonRow(this, Lang.T("Send a test notification"), delegate { W.Notify.Show("BatteryDock", Lang.T("Notifications are working."), false); }));

            BuildPhone();

            Add(new HeaderRow(this, Lang.T("System")));
            Add(new ToggleRow(this, Lang.T("Start with Windows"), Lang.T("Current user only (HKCU Run key, this exe's path)"),
                AutoStart.Get, delegate (bool v)
                {
                    if (!AutoStart.Set(v)) MessageNow(Lang.F("Could not change the startup entry: {0}", AutoStart.LastError));
                    BuildPage(true);
                }));
            string other = AutoStart.Elsewhere();
            if (other != null) Add(new InfoRow(this, Lang.F("The startup entry points to another file: {0}. Turn the switch off and on to fix it.", other), RowWidth, true));
            else if (AutoStart.Get() && AutoStart.DisabledInTaskManager()) Add(new InfoRow(this, Lang.T("Task Manager has disabled the startup entry. Turn the switch off and on to enable it again."), RowWidth, true));
            Add(new InfoRow(this, Lang.T("The entry stores the current path of this exe. If you move BatteryDock.exe, turn the switch off and on again."), RowWidth));
            Add(diagRow = new ButtonRow(this, Lang.T("Copy diagnostics"), CopyDiagnostics));
            Add(new ButtonRow(this, Lang.T("Reset settings"), ResetSettings));
            Add(new InfoRow(this, Lang.F("BatteryDock {0} \u00B7 settings file: {1}", Program.Version, S.File), RowWidth));
        }

        ButtonRow diagRow;
        bool showToken; // the secret token stays masked until "Show" (until the panel closes)

        // General > Phone (home network): switch, listener state, last update, secret token, MacroDroid address.
        void BuildPhone()
        {
            Add(new HeaderRow(this, Lang.T("Phone (home network)")));
            Add(new ToggleRow(this, Lang.T("Phone battery over home network"), Lang.T("MacroDroid sends it over home Wi-Fi"),
                delegate { return S.PhoneSyncEnabled; },
                delegate (bool v)
                {
                    S.PhoneSyncEnabled = v;
                    if (v) S.EnsurePhoneToken();
                    S.Save();
                    W.ApplyPhoneSync(); // opens the port only now (Windows Firewall may ask: Private networks only)
                    W.RequestScan(200);
                    BuildPage(true);
                }));
            if (!S.PhoneSyncEnabled) return;
            string ip = PhoneSync.LanAddress() ?? "?";
            if (PhoneSync.Listening) Add(new InfoRow(this, Lang.F("Listening on port {0} · PC address {1}", S.PhoneSyncPort, ip), RowWidth, true));
            else Add(new InfoRow(this, Lang.F("Port {0} error: {1}", S.PhoneSyncPort, PhoneSync.Error ?? "?"), RowWidth, true));
            int lvl; DateTime upd;
            if (PhoneSync.GetReading(out lvl, out upd))
                Add(new InfoRow(this, Lang.F("Last update: {0} ({1}%)", upd.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) + " · " + PhoneSync.AgeText(upd, DateTime.UtcNow), lvl), RowWidth));
            else Add(new InfoRow(this, Lang.T("Waiting for the first update from the phone"), RowWidth));
            Add(new TokenRow(this, Lang.T("Secret token"), Settings.GroupToken(S.PhoneSyncToken), showToken, delegate { showToken = !showToken; BuildPage(true); }));
            ButtonRow copyTok = null, copyUrl = null;
            copyTok = new ButtonRow(this, Lang.T("Copy secret token"), delegate { if (CopyText(PhoneSync.NormalizeToken(S.PhoneSyncToken)) && !copyTok.IsDisposed) copyTok.Caption = Lang.T("Copied to clipboard"); });
            copyUrl = new ButtonRow(this, Lang.T("Copy the MacroDroid address"), delegate
            {
                if (CopyText("http://" + ip + ":" + S.PhoneSyncPort.ToString(CultureInfo.InvariantCulture) + "/battery") && !copyUrl.IsDisposed) copyUrl.Caption = Lang.T("Copied to clipboard");
            });
            Add(copyTok);
            Add(copyUrl);
            Add(new ButtonRow(this, Lang.T("Generate new token"), NewPhoneToken));
            Add(new TextRow(this, Lang.T("Device name to match"), delegate { return S.PhoneDeviceName; },
                delegate (string v)
                {
                    v = (v ?? "").Trim();
                    if (v.Length == 0 || v == S.PhoneDeviceName) return;
                    S.PhoneDeviceName = v; S.PhoneDeviceKey = ""; // match again by the new name
                    S.Save();
                    W.RequestScan(100);
                }));
            Add(new TextRow(this, Lang.T("Port (1024-65535)"), delegate { return S.PhoneSyncPort.ToString(CultureInfo.InvariantCulture); },
                delegate (string v)
                {
                    int p;
                    if (!int.TryParse((v ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out p) || p < 1024 || p > 65535 || p == S.PhoneSyncPort) return;
                    S.PhoneSyncPort = p;
                    S.Save();
                    W.ApplyPhoneSync();
                    BeginInvoke((Action)delegate { if (!IsDisposed) BuildPage(true); }); // not while the text box raises its own event
                }));
            Add(new InfoRow(this, Lang.T("Windows Firewall: allow BatteryDock on Private networks only, and set this network's profile to Private. Steps: PHONE.txt next to BatteryDock.exe."), RowWidth));
        }

        bool CopyText(string t)
        {
            try { Clipboard.SetText(t); return true; }
            catch (Exception) { return false; }
        }

        void NewPhoneToken()
        {
            DialogOpen = true;
            DialogResult r;
            try { r = MessageBox.Show(this, Lang.T("Generate a new secret token? The phone keeps sending the old one until you change it in MacroDroid."), "BatteryDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, BoxOptions); }
            finally { DialogOpen = false; }
            if (r == DialogResult.Yes)
            {
                S.PhoneSyncToken = Settings.GeneratePhoneToken();
                S.Save();
                W.ApplyPhoneSync();
                showToken = true;
                BuildPage(true);
            }
            if (!IsDisposed) Activate();
        }

        void MessageNow(string text)
        {
            DialogOpen = true;
            try { MessageBox.Show(this, text, "BatteryDock", MessageBoxButtons.OK, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1, BoxOptions); }
            finally { DialogOpen = false; }
        }

        static MessageBoxOptions BoxOptions { get { return Lang.Rtl ? (MessageBoxOptions.RightAlign | MessageBoxOptions.RtlReading) : (MessageBoxOptions)0; } }

        // "Copy diagnostics": the existing --diag report (run as a separate short-lived process so the
        // scan never overlaps the widget's own), plus this instance's state, copied to the clipboard.
        void CopyDiagnostics()
        {
            ButtonRow row = diagRow;
            if (row != null) row.Caption = Lang.T("Collecting diagnostics...");
            string extra = Diag.InstanceState(W, S);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string text = Diag.Collect(extra);
                try
                {
                    if (!IsDisposed) BeginInvoke((Action)delegate
                    {
                        bool ok = false;
                        try { Clipboard.SetText(text); ok = true; } catch (Exception) { }
                        if (row != null && !row.IsDisposed) row.Caption = Lang.T(ok ? "Diagnostics copied to the clipboard" : "Could not copy the diagnostics");
                    });
                }
                catch (InvalidOperationException) { }
            });
        }

        void BuildDesign()
        {
            Add(new HeaderRow(this, Lang.T("Appearance")));
            Add(Choice(Lang.T("Theme"), new string[] { Lang.T("Windows"), Lang.T("Dark"), Lang.T("Light") }, delegate { return S.Theme; }, delegate (int v) { S.Theme = v; }));
            Add(Choice(Lang.T("Widget style"), new string[] { Lang.T("Frame"), Lang.T("Frameless"), Lang.T("Capsules"), Lang.T("Neon"), Lang.T("Liquid Glass") }, delegate { return S.Style; }, delegate (int v) { S.Style = v; }));
            Add(Choice(Lang.T("Visible elements"), new string[] { Lang.T("Both"), Lang.T("Percent"), Lang.T("Icon") }, delegate { return S.Elements; }, delegate (int v) { S.Elements = v; }));
            Add(Choice(Lang.T("Device layout"), new string[] { Lang.T("1 row"), Lang.T("2 \u00D7 2 grid") }, delegate { return S.Layout; }, delegate (int v) { S.Layout = v; }));
            Add(Choice(Lang.T("Battery orientation"), new string[] { Lang.T("Horizontal"), Lang.T("Vertical") }, delegate { return S.Orientation; }, delegate (int v) { S.Orientation = v; }));
            Add(new SliderRow(this, Lang.T("Background opacity"), 0, 100, "%", delegate { return S.Opacity; },
                delegate (int v) { S.Opacity = v; Changed(false); }, null));
            Add(Choice(Lang.T("Icon style"), new string[] { Lang.T("Color"), Lang.T("Mono"), Lang.T("Outline") }, delegate { return S.IconStyle; }, delegate (int v) { S.IconStyle = v; }));
            Add(Choice(Lang.T("Icon size"), new string[] { Lang.T("Small"), Lang.T("Medium"), Lang.T("Large") }, delegate { return S.IconSize; }, delegate (int v) { S.IconSize = v; }));
            Add(new HeaderRow(this, Lang.T("Connect / disconnect")));
            Add(Choice(Lang.T("Effect"), new string[] { Lang.T("None"), Lang.T("Flash"), Lang.T("Fade") }, delegate { return S.Effect; }, delegate (int v) { S.Effect = v; }));
            Add(new ToggleRow(this, Lang.T("Sound on connect / disconnect"), Lang.T("Uses the Windows device sounds"),
                delegate { return S.Sound; }, delegate (bool v) { S.Sound = v; Changed(false); }));
            Add(new HeaderRow(this, Lang.T("Battery level colors")));
            Add(new ColorRow(this, S));
            Add(new SliderRow(this, Lang.T("Medium color below"), 1, 100, "%", delegate { return S.MediumBelow; },
                delegate (int v) { S.MediumBelow = v; Changed(false); }, null));
            Add(new InfoRow(this, Lang.T("Low color is used at or below the alert threshold."), RowWidth));
        }

        ChoiceRow Choice(string label, string[] opts, Func<int> get, Action<int> set)
        {
            return new ChoiceRow(this, label, opts, get, delegate (int v) { set(v); Changed(false); });
        }

        static string DisplayNumber(Screen s)
        {
            string n = s.DeviceName;
            int i = n.Length;
            while (i > 0 && char.IsDigit(n[i - 1])) i--;
            return i < n.Length ? n.Substring(i) : n;
        }

        void ResetSettings()
        {
            DialogOpen = true;
            DialogResult r;
            try { r = MessageBox.Show(this, Lang.T("Reset all BatteryDock settings to their defaults?"), "BatteryDock", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, BoxOptions); }
            finally { DialogOpen = false; }
            if (r != DialogResult.Yes) return;
            bool wasArabic = Lang.Arabic;
            S.Defaults();
            S.Save();
            Lang.Mode = S.Language;
            W.ApplySettings(true);
            ThemeMaybeChanged();
            BuildPage(false);
            Invalidate();
            if (wasArabic != Lang.Arabic) TaskbarRow.RaiseLanguageChanged();
            Activate();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Glass.PaintControlBackdrop(e.Graphics, this, Backdrop, this, Pal.Dark);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            bool rtl = Lang.Rtl;
            int cw = ClientSize.Width;
            // Subtle outer specular rim around the whole Liquid Glass panel
            var outer = new RectangleF(0.5f, 0.5f, cw - 1f, ClientSize.Height - 1f);
            using (GraphicsPath op = Art.Round(outer, D(12)))
            using (var pen = new Pen(Color.FromArgb(Pal.Dark ? 55 : 190, 255, 255, 255), Math.Max(1f, Sc * 0.85f)))
                g.DrawPath(pen, op);
            // Glowing blue BatteryDock badge
            var logoBox = new RectangleF(rtl ? cw - D(42) : D(16), D(12), D(26), D(26));
            using (var glow = new GraphicsPath())
            {
                RectangleF gr = RectangleF.Inflate(logoBox, D(6), D(6));
                glow.AddEllipse(gr);
                using (var pb = new PathGradientBrush(glow))
                {
                    pb.CenterColor = Color.FromArgb(90, 59, 130, 246);
                    pb.SurroundColors = new[] { Color.FromArgb(0, 59, 130, 246) };
                    g.FillPath(pb, glow);
                }
            }
            using (GraphicsPath lp = Art.Round(logoBox, D(7)))
            using (var lb = new LinearGradientBrush(logoBox, Color.FromArgb(255, 75, 148, 255), Color.FromArgb(255, 29, 98, 224), LinearGradientMode.Vertical))
            {
                g.FillPath(lb, lp);
                using (var pen = new Pen(Color.FromArgb(140, 255, 255, 255), 1f)) g.DrawPath(pen, lp);
            }
            Art.Logo(g, RectangleF.Inflate(logoBox, -D(4), -D(4)), Color.White, Color.FromArgb(255, 29, 98, 224));
            Color ink = Glass.Ink(Pal.Dark);
            Color subInk = Pal.Dark ? Color.FromArgb(190, 230, 235, 245) : Color.FromArgb(190, 50, 56, 68);
            TextRenderer.DrawText(g, "BatteryDock", FTitle, new Rectangle(rtl ? cw - D(250) : D(50), D(10), D(200), D(30)), ink,
                TextFormatFlags.VerticalCenter | (rtl ? TextFormatFlags.Right : TextFormatFlags.Left) | TextFormatFlags.NoPrefix);
            // Circular frosted glass close button
            Rectangle cr = CloseRect();
            var crf = new RectangleF(cr.X + D(3), cr.Y + D(3), cr.Width - D(6), cr.Height - D(6));
            using (GraphicsPath cp = Art.Round(crf, crf.Height / 2f))
            {
                using (var b = new SolidBrush(Color.FromArgb(Pal.Dark ? (hoverClose ? 55 : 26) : (hoverClose ? 200 : 140), 255, 255, 255))) g.FillPath(b, cp);
                using (var pen = new Pen(Color.FromArgb(Pal.Dark ? 65 : 210, 255, 255, 255), 1f)) g.DrawPath(pen, cp);
            }
            using (var pen = new Pen(hoverClose ? ink : subInk, Math.Max(1.2f, 1.4f * Sc)))
            {
                int m = D(12);
                g.DrawLine(pen, cr.Left + m, cr.Top + m, cr.Right - m, cr.Bottom - m);
                g.DrawLine(pen, cr.Right - m, cr.Top + m, cr.Left + m, cr.Bottom - m);
            }
            // Segmented Liquid Glass pill tabs
            var track = new RectangleF(D(14), D(48), cw - D(28), D(34));
            Glass.PaintPillTrack(g, track, Pal.Dark, Sc);
            for (int i = 0; i < tabs.Length; i++)
            {
                Rectangle tr = TabRect(i);
                bool sel = i == tab;
                if (sel)
                {
                    var pill = new RectangleF(tr.X + D(2), tr.Y + D(2), tr.Width - D(4), tr.Height - D(4));
                    using (GraphicsPath sp = Art.Round(pill, pill.Height / 2f))
                    {
                        using (var sb = new LinearGradientBrush(RectangleF.Inflate(pill, 0, 1),
                            Color.FromArgb(Pal.Dark ? 68 : 225, 255, 255, 255),
                            Color.FromArgb(Pal.Dark ? 28 : 175, 255, 255, 255), LinearGradientMode.Vertical))
                            g.FillPath(sb, sp);
                        using (var pen = new Pen(Color.FromArgb(Pal.Dark ? 125 : 240, 255, 255, 255), Math.Max(1f, Sc * 0.9f)))
                            g.DrawPath(pen, sp);
                    }
                }
                else if (i == hoverTab)
                {
                    var pill = new RectangleF(tr.X + D(2), tr.Y + D(2), tr.Width - D(4), tr.Height - D(4));
                    using (GraphicsPath hp = Art.Round(pill, pill.Height / 2f))
                    using (var b = new SolidBrush(Color.FromArgb(Pal.Dark ? 24 : 90, 255, 255, 255)))
                        g.FillPath(b, hp);
                }
                TextRenderer.DrawText(g, Lang.T(tabs[i]), sel ? FSemi : FText, tr, sel ? ink : subInk,
                    Lang.Flags(TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix));
            }
        }

        Rectangle CloseRect() { return new Rectangle(Lang.Rtl ? D(12) : ClientSize.Width - D(46), D(8), D(34), D(34)); }
        Rectangle TabRect(int i)
        {
            int x0 = D(14), w = (ClientSize.Width - D(28)) / tabs.Length;
            int slot = Lang.Rtl ? tabs.Length - 1 - i : i; // right-to-left: first tab on the right
            return new Rectangle(x0 + slot * w, D(48), w, D(34));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int ht = -1;
            for (int i = 0; i < tabs.Length; i++) if (TabRect(i).Contains(e.Location)) ht = i;
            bool hc = CloseRect().Contains(e.Location);
            if (ht != hoverTab || hc != hoverClose) { hoverTab = ht; hoverClose = hc; Invalidate(); }
            Cursor = (ht >= 0 || hc) ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverTab = -1; hoverClose = false; Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (CloseRect().Contains(e.Location)) { Close(); return; }
            for (int i = 0; i < tabs.Length; i++)
                if (TabRect(i).Contains(e.Location) && i != tab) { tab = i; BuildPage(false); Invalidate(); }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!DialogOpen && !IsDisposed) BeginInvoke((Action)delegate { if (!DialogOpen && !IsDisposed && Form.ActiveForm != this) Close(); });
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
                if (Backdrop != null) { Backdrop.Dispose(); Backdrop = null; }
                Tips.Dispose(); FTitle.Dispose(); FText.Dispose(); FSmall.Dispose(); FSemi.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ---- owner-drawn panel rows (mirrored right-to-left in Arabic) ----
    internal abstract class Row : Control
    {
        protected readonly BatteryPanel P;
        protected const TextFormatFlags TF = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;

        protected Row(BatteryPanel p, float h)
        {
            P = p;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Height = p.D(h);
        }
        protected int D(float v) { return P.D(v); }
        protected Palette Pal { get { return P.Pal; } }
        protected static void Smooth(Graphics g) { g.SmoothingMode = SmoothingMode.AntiAlias; }
        protected static bool Rtl { get { return Lang.Rtl; } }
        /// <summary>Mirrors a rectangle horizontally inside the row when the UI is right-to-left.</summary>
        protected Rectangle M(Rectangle r) { return Rtl ? new Rectangle(Width - r.Right, r.Y, r.Width, r.Height) : r; }
        protected RectangleF M(RectangleF r) { return Rtl ? new RectangleF(Width - r.Right, r.Y, r.Width, r.Height) : r; }
        protected static TextFormatFlags F(TextFormatFlags f) { return Lang.Flags(f); }
        protected override void OnPaintBackground(PaintEventArgs e) { Glass.PaintControlBackdrop(e.Graphics, this, P.Backdrop, P, Pal.Dark); }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            P.ScrollBy(e.Delta);
            var h = e as HandledMouseEventArgs;
            if (h != null) h.Handled = true; // keep DefWindowProc from scrolling the page a second time
        }
        // Apply a change after the current mouse message: it may rebuild (dispose) this row.
        protected void Later(Action a) { if (!P.IsDisposed) P.BeginInvoke(a); }
        protected void Card(Graphics g, Rectangle r, bool hover) { Card(g, r, hover, D(13)); }

        /// <summary>Frosted Liquid Glass card with specular rim highlight.</summary>
        protected void Card(Graphics g, Rectangle r, bool hover, float radius)
        {
            var rf = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f);
            Glass.PaintCard(g, rf, radius, Pal.Dark, P.Sc, hover, false);
        }

        /// <summary>Rounded pill (selected segment / hover), the selected one with a soft top highlight.</summary>
        protected static void Pill(Graphics g, RectangleF r, Color c, bool sheen)
        {
            using (GraphicsPath p = Art.Round(r, r.Height / 2f))
            {
                using (var b = new SolidBrush(c)) g.FillPath(b, p);
                if (sheen)
                    using (var lb = new LinearGradientBrush(RectangleF.Inflate(r, 0, 1), Color.FromArgb(46, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
                    {
                        var cb = new ColorBlend(3);
                        cb.Colors = new[] { Color.FromArgb(46, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) };
                        cb.Positions = new[] { 0f, 0.55f, 1f };
                        lb.InterpolationColors = cb;
                        g.FillPath(lb, p);
                    }
            }
        }
    }

    internal sealed class HeaderRow : Row
    {
        readonly string text;
        public HeaderRow(BatteryPanel p, string text) : base(p, 30) { this.text = text; }
        protected override void OnPaint(PaintEventArgs e)
        {
            TextRenderer.DrawText(e.Graphics, text, P.FSemi, new Rectangle(0, D(8), Width, Height - D(8)), Pal.Sub, F(TF | TextFormatFlags.Left));
        }
    }

    internal sealed class InfoRow : Row
    {
        readonly string text; readonly bool accent;
        const TextFormatFlags Wrap = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.Left;
        public InfoRow(BatteryPanel p, string text, int width) : this(p, text, width, false) { }
        public InfoRow(BatteryPanel p, string text, int width, bool accent) : base(p, 20)
        {
            this.text = text; this.accent = accent;
            Size sz = TextRenderer.MeasureText(text, p.FSmall, new Size(Math.Max(50, width), 0), Lang.Flags(Wrap));
            Height = sz.Height + p.D(8);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            TextRenderer.DrawText(e.Graphics, text, P.FSmall, new Rectangle(0, D(4), Width, Height - D(4)), accent ? Pal.Accent : Pal.Sub, F(Wrap));
        }
    }

    internal sealed class ToggleRow : Row
    {
        readonly string text, sub; readonly Func<bool> get; readonly Action<bool> set;
        public ToggleRow(BatteryPanel p, string text, string sub, Func<bool> get, Action<bool> set) : base(p, sub == null ? 36 : 48)
        {
            this.text = text; this.sub = sub; this.get = get; this.set = set;
            Cursor = Cursors.Hand;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; Smooth(g);
            int sw = D(40), sh = D(20);
            var sr = new Rectangle(Width - sw - D(4), (Height - sh) / 2, sw, sh);
            if (sub == null)
                TextRenderer.DrawText(g, text, P.FText, M(new Rectangle(0, 0, sr.Left - D(8), Height)), Pal.Text, F(TF | TextFormatFlags.Left));
            else
            {
                TextRenderer.DrawText(g, text, P.FText, M(new Rectangle(0, D(3), sr.Left - D(8), D(22))), Pal.Text, F(TF | TextFormatFlags.Left));
                TextRenderer.DrawText(g, sub, P.FSmall, M(new Rectangle(0, D(25), sr.Left - D(8), D(18))), Pal.Sub, F(TF | TextFormatFlags.Left));
            }
            Rectangle track = M(sr);
            if (Rtl) { g.TranslateTransform(track.Left * 2 + track.Width, 0); g.ScaleTransform(-1, 1); } // mirrored switch: "on" knob on the left
            Art.Switch(g, track, get(), Pal);
            g.ResetTransform();
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location))
            {
                bool nv = !get();
                Later(delegate { set(nv); if (!IsDisposed) Invalidate(); });
            }
        }
    }

    internal sealed class ChoiceRow : Row
    {
        readonly string label; readonly string[] opts; readonly Func<int> get; readonly Action<int> set;
        int hover = -1;
        public ChoiceRow(BatteryPanel p, string label, string[] opts, Func<int> get, Action<int> set) : base(p, 62)
        {
            this.label = label; this.opts = opts; this.get = get; this.set = set;
        }
        int[] edges; int edgesW = -1;
        Rectangle Seg(int i)
        {
            int w = Width - 1, top = D(26), h = D(30);
            if (edges == null || edgesW != w)
            {
                // equal segments, unless a label would not fit: then widths follow the label lengths
                int n = opts.Length;
                var tw = new float[n]; float sum = 0; bool fits = true;
                for (int k = 0; k < n; k++)
                {
                    tw[k] = TextRenderer.MeasureText(opts[k], P.FSmall).Width + D(12);
                    sum += tw[k];
                    if (tw[k] > w / (float)n) fits = false;
                }
                edges = new int[n + 1];
                float acc = 0;
                for (int k = 0; k < n; k++) { edges[k] = (int)Math.Round(w * acc); acc += fits ? 1f / n : tw[k] / sum; }
                edges[n] = w; edgesW = w;
            }
            return M(new Rectangle(edges[i], top, edges[i + 1] - edges[i], h)); // right-to-left: first option on the right
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; Smooth(g);
            TextRenderer.DrawText(g, label, P.FText, new Rectangle(0, 0, Width, D(24)), Pal.Text, F(TF | TextFormatFlags.Left));
            Card(g, new Rectangle(0, D(26), Width, D(30)), false, D(15)); // capsule track
            int cur = get();
            for (int i = 0; i < opts.Length; i++)
            {
                Rectangle r = Seg(i);
                RectangleF inner = RectangleF.Inflate(r, -D(3), -D(3));
                if (i == cur) Pill(g, inner, Pal.Accent, true);
                else if (i == hover) Pill(g, inner, Pal.CardHi, false);
                TextRenderer.DrawText(g, opts[i], P.FSmall, r, i == cur ? Pal.AccentText : Pal.Text, F(TF | TextFormatFlags.HorizontalCenter));
            }
        }
        int Hit(Point pt) { for (int i = 0; i < opts.Length; i++) if (Seg(i).Contains(pt)) return i; return -1; }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = Hit(e.Location);
            Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
            if (h != hover) { hover = h; Invalidate(); }
        }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = -1; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int h = Hit(e.Location);
            if (e.Button == MouseButtons.Left && h >= 0 && h != get()) Later(delegate { set(h); if (!IsDisposed) Invalidate(); });
        }
    }

    internal sealed class SliderRow : Row
    {
        readonly string label, suffix; readonly int min, max; readonly Func<int> get; readonly Action<int> set; readonly int[] presets; readonly Action commit;
        bool drag;
        public SliderRow(BatteryPanel p, string label, int min, int max, string suffix, Func<int> get, Action<int> set, int[] presets, Action commit = null)
            : base(p, presets == null ? 52 : 86)
        {
            this.label = label; this.min = min; this.max = max; this.suffix = suffix; this.get = get; this.set = set; this.presets = presets; this.commit = commit;
            Cursor = Cursors.Hand;
        }
        Rectangle Track() { return new Rectangle(D(9), D(34), Width - D(18), D(4)); }
        Rectangle Chip(int i) { int w = D(56), gap = D(8); return M(new Rectangle(i * (w + gap), D(54), w, D(26))); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; Smooth(g);
            int v = get();
            // label and value swap sides right-to-left; the track itself keeps low values on the left
            TextRenderer.DrawText(g, label, P.FText, M(new Rectangle(0, 0, Width - D(64), D(24))), Pal.Text, F(TF | TextFormatFlags.Left));
            TextRenderer.DrawText(g, v + suffix, P.FSemi, M(new Rectangle(Width - D(64), 0, D(64), D(24))), Pal.Accent, Rtl ? TF | TextFormatFlags.Left : TF | TextFormatFlags.Right);
            Rectangle t = Track();
            float frac = max > min ? (v - min) / (float)(max - min) : 0f;
            float kx = t.Left + t.Width * frac;
            using (var b = new SolidBrush(Pal.Border)) using (GraphicsPath p = Art.Round(t, t.Height / 2f)) g.FillPath(b, p);
            if (kx > t.Left + 1)
                using (var b = new SolidBrush(Pal.Accent)) using (GraphicsPath p = Art.Round(new RectangleF(t.Left, t.Top, kx - t.Left, t.Height), t.Height / 2f)) g.FillPath(b, p);
            float r = D(8), cy = t.Top + t.Height / 2f;
            using (var b = new SolidBrush(Pal.Accent)) g.FillEllipse(b, kx - r, cy - r, r * 2, r * 2);
            using (var b = new SolidBrush(Pal.Bg)) g.FillEllipse(b, kx - r * 0.42f, cy - r * 0.42f, r * 0.84f, r * 0.84f);
            if (presets != null)
                for (int i = 0; i < presets.Length; i++)
                {
                    Rectangle c = Chip(i);
                    bool sel = presets[i] == v;
                    using (GraphicsPath p = Art.Round(new RectangleF(c.X + 0.5f, c.Y + 0.5f, c.Width - 1, c.Height - 1), D(6)))
                    {
                        using (var b = new SolidBrush(sel ? Pal.Accent : Pal.Card)) g.FillPath(b, p);
                        if (!sel) using (var pen = new Pen(Pal.Border)) g.DrawPath(pen, p);
                    }
                    TextRenderer.DrawText(g, presets[i] + suffix, P.FSmall, c, sel ? Pal.AccentText : Pal.Text, TF | TextFormatFlags.HorizontalCenter);
                }
        }
        void SetFromX(int x)
        {
            Rectangle t = Track();
            float f = (x - t.Left) / (float)Math.Max(1, t.Width);
            int v = min + (int)Math.Round(Math.Max(0f, Math.Min(1f, f)) * (max - min));
            if (v != get()) { set(v); Invalidate(); }
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && e.Y >= D(22) && e.Y < D(50)) { drag = true; Capture = true; SetFromX(e.X); }
        }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (drag) SetFromX(e.X); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (drag) { drag = false; Capture = false; if (commit != null) commit(); return; }
            if (presets != null && e.Button == MouseButtons.Left)
                for (int i = 0; i < presets.Length; i++)
                    if (Chip(i).Contains(e.Location)) { set(presets[i]); if (commit != null) commit(); Invalidate(); }
        }
    }

    internal sealed class ColorRow : Row
    {
        readonly Settings S; int hover = -1;
        static readonly string[] Names = { "High", "Medium", "Low" };
        public ColorRow(BatteryPanel p, Settings s) : base(p, 66) { S = s; Cursor = Cursors.Hand; }
        Rectangle Sw(int i)
        {
            int gap = D(8), w = (Width - gap * 2) / 3;
            return M(new Rectangle(i * (w + gap), D(4), w, D(58)));
        }
        Color Get(int i) { return i == 0 ? S.High : i == 1 ? S.Med : S.Low; }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; Smooth(g);
            for (int i = 0; i < 3; i++)
            {
                Rectangle r = Sw(i);
                Card(g, r, i == hover);
                float d = D(20);
                using (var b = new SolidBrush(Get(i))) g.FillEllipse(b, r.Left + r.Width / 2f - d / 2f, r.Top + D(8), d, d);
                TextRenderer.DrawText(g, Lang.T(Names[i]), P.FSmall, new Rectangle(r.Left, r.Top + D(32), r.Width, D(20)), Pal.Text, F(TF | TextFormatFlags.HorizontalCenter));
            }
        }
        int Hit(Point pt) { for (int i = 0; i < 3; i++) if (Sw(i).Contains(pt)) return i; return -1; }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int h = Hit(e.Location); if (h != hover) { hover = h; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = -1; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int i = Hit(e.Location);
            if (e.Button != MouseButtons.Left || i < 0) return;
            using (var cd = new ColorDialog())
            {
                cd.FullOpen = true; cd.Color = Get(i);
                DialogResult r;
                P.DialogOpen = true;
                try { r = cd.ShowDialog(P); }
                finally { P.DialogOpen = false; }
                if (r == DialogResult.OK)
                {
                    Color c = Color.FromArgb(255, cd.Color.R, cd.Color.G, cd.Color.B);
                    if (i == 0) S.High = c; else if (i == 1) S.Med = c; else S.Low = c;
                    P.Changed(false);
                }
            }
            if (!P.IsDisposed) P.Activate();
            Invalidate();
        }
    }

    internal sealed class ButtonRow : Row
    {
        string text; readonly Action act; bool hover;
        public ButtonRow(BatteryPanel p, string text, Action act) : base(p, 42) { this.text = text; this.act = act; Cursor = Cursors.Hand; }
        public string Caption { get { return text; } set { text = value ?? ""; Invalidate(); } }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; Smooth(g);
            var r = new Rectangle(0, D(4), Width, Height - D(8));
            Card(g, r, hover, r.Height / 2f); // capsule button
            TextRenderer.DrawText(g, text, P.FText, r, Pal.Text, F(TF | TextFormatFlags.HorizontalCenter));
        }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location)) Later(act);
        }
    }

    /// <summary>Label + the secret token in a monospace font (masked until "Show"), for typing it into MacroDroid.</summary>
    internal sealed class TokenRow : Row
    {
        readonly string label, token; readonly bool shown; readonly Action toggle; bool hover;
        public TokenRow(BatteryPanel p, string label, string token, bool shown, Action toggle) : base(p, 62)
        {
            this.label = label; this.token = token ?? ""; this.shown = shown; this.toggle = toggle;
        }
        Rectangle Btn() { return M(new Rectangle(Width - D(72), D(29), D(66), D(24))); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; Smooth(g);
            TextRenderer.DrawText(g, label, P.FText, new Rectangle(0, 0, Width, D(24)), Pal.Text, F(TF | TextFormatFlags.Left));
            Card(g, new Rectangle(0, D(26), Width, D(30)), false, D(15));
            var sb = new StringBuilder();
            foreach (char ch in token) sb.Append(shown || ch == ' ' ? ch : '•');
            using (var f = new Font("Consolas", 14f * P.Sc, GraphicsUnit.Pixel))
                TextRenderer.DrawText(g, sb.ToString(), f, M(new Rectangle(D(12), D(26), Width - D(92), D(30))), Pal.Text,
                    TF | (Rtl ? TextFormatFlags.Right : TextFormatFlags.Left)); // Latin token: never reordered
            Rectangle b = Btn();
            Pill(g, b, hover ? Pal.CardHi : Pal.Bg, false);
            TextRenderer.DrawText(g, Lang.T(shown ? "Hide" : "Show"), P.FSmall, b, Pal.Accent, F(TF | TextFormatFlags.HorizontalCenter));
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool h = Btn().Contains(e.Location);
            Cursor = h ? Cursors.Hand : Cursors.Default;
            if (h != hover) { hover = h; Invalidate(); }
        }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && Btn().Contains(e.Location)) Later(toggle);
        }
    }

    /// <summary>Label + one-line text box; the value is applied on Enter or when the box loses focus.</summary>
    internal sealed class TextRow : Row
    {
        readonly string label; readonly Func<string> get; readonly Action<string> set;
        readonly TextBox box;
        public TextRow(BatteryPanel p, string label, Func<string> get, Action<string> set) : base(p, 58)
        {
            this.label = label; this.get = get; this.set = set;
            box = new TextBox();
            box.BorderStyle = BorderStyle.FixedSingle;
            box.Font = p.FSmall;
            box.BackColor = p.Pal.Card; box.ForeColor = p.Pal.Text;
            box.Text = get() ?? "";
            box.RightToLeft = RightToLeft.No; // process names are Latin
            box.KeyDown += delegate (object s, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Commit(); } };
            box.Leave += delegate { Commit(); };
            Controls.Add(box);
        }
        void Commit()
        {
            if (box.IsDisposed) return;
            string v = box.Text ?? "";
            if (v != (get() ?? "")) { set(v); box.Text = get() ?? ""; }
        }
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (box != null) box.SetBounds(0, D(26), Width, D(24)); // null while the base constructor sets the height
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            TextRenderer.DrawText(e.Graphics, label, P.FText, new Rectangle(0, 0, Width, D(24)), Pal.Text, F(TF | TextFormatFlags.Left));
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && !box.IsDisposed) { try { Commit(); } catch (Exception) { } } // panel closed while editing
            base.Dispose(disposing);
        }
    }

    internal sealed class DeviceRow : Row
    {
        readonly Dev d; readonly Settings S; readonly string sub; readonly int subH; bool hover;
        readonly bool canUp, canDown; int hotArrow; // 0 none, -1 up, 1 down
        const TextFormatFlags Wrap = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.Left;

        public DeviceRow(BatteryPanel p, Dev d, Settings s, int width, bool up = false, bool down = false) : base(p, 60)
        {
            this.d = d; S = s; Cursor = Cursors.Hand; canUp = up; canDown = down;
            sub = Lang.T(d.Link) + " \u00B7 " + Status();
            subH = TextRenderer.MeasureText(sub, p.FSmall, new Size(Math.Max(40, SubWidth(width)), 0), Lang.Flags(Wrap)).Height;
            int h = p.D(34) + subH + (d.Raw != null ? p.D(18) : 0) + p.D(10);
            Height = Math.Max(p.D(60), h);
            if (d.Level < 0) p.Tips.SetToolTip(this, NoReadingWhy(d)); // explanation instead of a bare "--"
        }

        int SubWidth(int width) { return width - P.D(74) - P.D(86); }

        // move up / move down arrows in a narrow column at the start of the row (mirrored in Arabic)
        Rectangle ArrowRect(int dir) { return M(new Rectangle(D(6), D(2) + (dir < 0 ? D(6) : D(30)), D(20), D(22))); }
        int ArrowAt(Point pt)
        {
            if (ArrowRect(-1).Contains(pt)) return -1; // a disabled arrow still swallows the click (no hide toggle)
            if (ArrowRect(1).Contains(pt)) return 1;
            return 0;
        }
        void DrawArrow(Graphics g, int dir, bool on)
        {
            Rectangle r = ArrowRect(dir);
            if (on && hotArrow == dir)
                using (GraphicsPath p = Art.Round(r, D(5))) using (var b = new SolidBrush(Pal.Bg)) g.FillPath(b, p);
            float cx = r.Left + r.Width / 2f, cy = r.Top + r.Height / 2f, u = D(1) * 1f, s = dir < 0 ? -1f : 1f;
            using (var pen = new Pen(on ? Pal.Text : Palette.Mix(Pal.Card, Pal.Sub, 0.35f), Math.Max(1.2f, 1.6f * P.Sc)))
            {
                pen.StartCap = pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, new[] { new PointF(cx - 4.5f * u, cy - 2.2f * u * s), new PointF(cx, cy + 2.2f * u * s), new PointF(cx + 4.5f * u, cy - 2.2f * u * s) });
            }
        }

        string Status()
        {
            if (d.Connected && d.Level >= 0) return HoverCard.StatusText(d);
            if (!d.Connected) return Lang.T("Not connected");
            return Lang.T(d.Note ?? "Connected \u00B7 no battery info");
        }

        /// <summary>Why no battery level is shown for this device (tooltip text).</summary>
        internal static string NoReadingWhy(Dev d)
        {
            if (HoverCard.IsNetPhone(d))
                return Lang.T(d.Updated == DateTime.MinValue
                    ? "The phone sends its level over the home Wi-Fi (MacroDroid). No update has arrived yet - see PHONE.txt next to BatteryDock.exe."
                    : "No update from the phone for 24 hours, so no level is shown. Check that MacroDroid runs and the phone is on the home Wi-Fi.");
            if (!d.Connected) return Lang.T("The device is not connected, so its battery cannot be read.");
            if (d.Key == "hid:1D57:FA60") return Lang.T("The receiver has not reported the mouse battery yet. Move the mouse to wake it; while it is on, the receiver sends the level every 2 seconds.");
            if (d.Link == "2.4 GHz") return Lang.T("This 2.4 GHz receiver does not report the battery to Windows (vendor protocol). BatteryDock shows no number rather than a guess.");
            if (d.Link != null && d.Link.StartsWith("Bluetooth", StringComparison.Ordinal))
                return Lang.T("Windows reports no battery level for this Bluetooth device. Many headsets and controllers only report it in the maker's app; BatteryDock never invents a number.");
            return Lang.T("This device does not report a standard battery level to Windows; BatteryDock never invents a number.");
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; Smooth(g);
            bool hidden = S.IsHidden(d.Key);
            var card = new Rectangle(0, D(2), Width, Height - D(4));
            Card(g, card, hover);
            Color main = hidden || !d.Connected ? Palette.Mix(Pal.Card, Pal.Text, 0.5f) : Pal.Text;
            DrawArrow(g, -1, canUp); DrawArrow(g, 1, canDown);
            var tile = M(new RectangleF(D(30), card.Top + D(11), D(36), D(36)));
            using (GraphicsPath p = Art.Round(tile, D(10)))
            {
                using (var b = new SolidBrush(Color.FromArgb(Pal.Dark ? 26 : 150, 255, 255, 255))) g.FillPath(b, p);
                using (var pen = new Pen(Color.FromArgb(Pal.Dark ? 55 : 210, 255, 255, 255), 1f)) g.DrawPath(pen, p);
            }
            Art.Device(g, d.Kind, RectangleF.Inflate(tile, -D(7), -D(7)), main, Math.Max(1.2f, 1.6f * P.Sc), false);
            int tx = D(74), right = Width - D(92);
            TextRenderer.DrawText(g, Lang.Name(d.Name), P.FSemi, M(new Rectangle(tx, card.Top + D(8), right - tx, D(22))), main, F(TF | TextFormatFlags.Left));
            TextRenderer.DrawText(g, sub, P.FSmall, M(new Rectangle(tx, card.Top + D(31), SubWidth(Width), subH)), Pal.Sub, F(Wrap));
            if (d.Raw != null) // LRE .. PDF around the hex bytes keeps them in order inside Arabic text
                TextRenderer.DrawText(g, Lang.F("Receiver status report: {0}", "\u202A" + d.Raw + "\u202C"), P.FSmall, M(new Rectangle(tx, card.Top + D(31) + subH + D(2), Width - tx - D(10), D(18))), Pal.Sub, F(TF | TextFormatFlags.Left));
            TextFormatFlags pf = Rtl ? TF | TextFormatFlags.Left : TF | TextFormatFlags.Right;
            if (d.Level >= 0)
            {
                Color lvl = S.LevelColor(d.Level);
                Color pillFill = hidden ? Palette.Mix(Pal.Card, lvl, 0.45f) : lvl;
                var pill = M(new RectangleF(Width - D(86), card.Top + D(9), D(78), D(24)));
                if (!hidden)
                    using (var gp = Art.Round(RectangleF.Inflate(pill, D(3), D(3)), D(15)))
                    using (var gb = new SolidBrush(Color.FromArgb(Pal.Dark ? 45 : 35, lvl)))
                        g.FillPath(gb, gp);
                using (GraphicsPath pp = Art.Round(pill, pill.Height / 2f))
                {
                    using (var pb = new LinearGradientBrush(RectangleF.Inflate(pill, 0, 1),
                        Color.FromArgb(hidden ? 90 : 185, pillFill),
                        Color.FromArgb(hidden ? 60 : 135, ControlPaint.Dark(pillFill, 0.18f)), LinearGradientMode.Vertical))
                        g.FillPath(pb, pp);
                    using (var pen = new Pen(Color.FromArgb(hidden ? 70 : 160, Color.White), 1f)) g.DrawPath(pen, pp);
                }
                var br = M(new RectangleF(Width - D(80), card.Top + D(15), D(24), D(12)));
                Art.Battery(g, br, false, d.Level, Color.White, Color.White, d.Charging, Math.Max(1.1f, 1.3f * P.Sc), false, Color.White, pillFill);
                Rectangle pct = M(new Rectangle(Width - D(54), card.Top + D(10), D(42), D(22)));
                TextRenderer.DrawText(g, d.Level + "%", P.FSemi, pct, hidden ? Color.FromArgb(180, Color.White) : Color.White, pf);
            }
            else
            {
                // no reading: "--" plus an (i) mark; hovering the row shows why (tooltip)
                int dsz = D(14);
                var info = M(new Rectangle(Width - D(30), card.Top + D(12), dsz, dsz));
                TextRenderer.DrawText(g, "--", P.FSemi, M(new Rectangle(Width - D(80), card.Top + D(8), D(46), D(22))), Pal.Sub, pf);
                using (var pen = new Pen(Pal.Sub, Math.Max(1f, 1.2f * P.Sc))) g.DrawEllipse(pen, info);
                using (var b = new SolidBrush(Pal.Sub))
                {
                    float cx = info.Left + info.Width / 2f, u = info.Width / 14f;
                    g.FillEllipse(b, cx - 1.1f * u, info.Top + 2.6f * u, 2.2f * u, 2.2f * u);
                    g.FillRectangle(b, cx - 0.9f * u, info.Top + 5.8f * u, 1.8f * u, 5.4f * u);
                }
            }
            if (hidden)
            {
                // "Hidden" badge: this device is listed here but not drawn on the taskbar.
                var badge = M(new Rectangle(Width - D(66), card.Top + D(33), D(56), D(18)));
                using (GraphicsPath p = Art.Round(badge, D(9))) using (var pen = new Pen(Pal.Border)) g.DrawPath(pen, p);
                TextRenderer.DrawText(g, Lang.T("Hidden"), P.FSmall, badge, Pal.Sub, F(TF | TextFormatFlags.HorizontalCenter));
            }
        }
        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; hotArrow = 0; Invalidate(); }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int a = ArrowAt(e.Location);
            if (a == hotArrow) return;
            hotArrow = a;
            P.Tips.SetToolTip(this, a < 0 ? Lang.T("Move up") : a > 0 ? Lang.T("Move down") : d.Level < 0 ? NoReadingWhy(d) : null);
            Invalidate();
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !ClientRectangle.Contains(e.Location)) return;
            int a = ArrowAt(e.Location);
            if (a != 0)
            {
                // the rebuild disposes this row: run it after the mouse message
                if ((a < 0 ? canUp : canDown) && S.Move(d.Key, a, P.W.Devices)) Later(delegate { S.Save(); P.Changed(false); P.DevicesChanged(); });
                return;
            }
            S.SetHidden(d.Key, !S.IsHidden(d.Key));
            P.Changed(false);
            Invalidate();
        }
    }

    // ------------------------------------------------------------------------
    // --diag: writes what every data source returns on this machine
    // ------------------------------------------------------------------------
    internal static class Diag
    {
        // Renders the widget in all styles + hover cards from a real scan (settings are read, never saved).
        public static int Preview(string outPath)
        {
            var s = new Settings();
            s.File = Path.Combine(Program.AppDir(), "BatteryDock.ini");
            if (File.Exists(s.File)) { Settings loaded = Settings.Load(); s = loaded; }
            List<Dev> devs = Scanner.Scan(null, 3000);
            X3Monitor.StopAll();
            try { using (Bitmap b = Widget.RenderPreview(s, devs)) b.Save(outPath, ImageFormat.Png); }
            catch (Exception) { return 1; }
            return 0;
        }

        /// <summary>Where a running instance writes its state when --diag asks for it (WM_APP_DUMPSTATE).</summary>
        public static string InstanceFile { get { return Path.Combine(Path.GetTempPath(), "BatteryDock-instance-state.txt"); } }

        /// <summary>Asks the running widget (if any) what it currently shows. Used by --diag.</summary>
        static string RunningInstance()
        {
            IntPtr h = Native.FindWindow(null, Widget.WindowTitle);
            if (h == IntPtr.Zero) return "no running instance\r\n";
            try { if (File.Exists(InstanceFile)) File.Delete(InstanceFile); } catch (Exception) { }
            IntPtr res;
            if (Native.SendMessageTimeout(h, Widget.WM_APP_DUMPSTATE, IntPtr.Zero, IntPtr.Zero, 0x2 /*SMTO_ABORTIFHUNG*/, 5000, out res) == IntPtr.Zero || res == IntPtr.Zero)
                return "the running instance did not answer\r\n";
            try { string t = File.ReadAllText(InstanceFile); File.Delete(InstanceFile); return t; }
            catch (Exception ex) { return "could not read the running instance's state: " + ex.Message + "\r\n"; }
        }

        public static int Run(string outPath, bool includeInstance)
        {
            var sb = new StringBuilder();
            sb.AppendLine("BatteryDock " + Program.Version + " diagnostics - " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.AppendLine("OS " + Environment.OSVersion.VersionString + ", 64-bit process: " + Environment.Is64BitProcess);
            sb.AppendLine();
            var sw = Stopwatch.StartNew();
            List<Dev> list = Scanner.Scan(sb, 3000);
            X3Monitor.StopAll();
            sb.AppendLine("scan time " + sw.ElapsedMilliseconds + " ms (includes up to 3 s of passive wait for the first 2.4 GHz status report)");
            sb.AppendLine();
            sb.AppendLine("== Devices as BatteryDock sees them ==");
            foreach (Dev d in list)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  [{0}] {1} | {2} | {3} | connected={4} | battery={5}{6}{7}",
                    d.Key, d.Name, d.Kind, d.Link, d.Connected,
                    d.Level < 0 ? "not available" : d.Level + "%",
                    d.Level >= 0 && d.Asleep ? " (asleep, last reading)" : (d.Charging ? " (charging)" : ""),
                    d.Raw != null ? " | receiver status " + d.Raw : ""));
            sb.AppendLine();
            sb.AppendLine("== Taskbar ==");
            TaskbarInfo t = Taskbar.Get("");
            sb.AppendLine("taskbar " + t.Rect + " scale " + Taskbar.Scale(t.Monitor).ToString(CultureInfo.InvariantCulture) + " centered=" + Taskbar.Centered());
            try
            {
                Rectangle st, tr;
                ShellLocator.Find(t.Hwnd, out st, out tr);
                sb.AppendLine("UIA StartButton " + st + ", tray chevron " + tr + ", Start HWND " + Taskbar.ChildRect(t.Hwnd, "Start") + ", TrayNotifyWnd " + Taskbar.ChildRect(t.Hwnd, "TrayNotifyWnd"));
            }
            catch (Exception ex) { sb.AppendLine("UIA failed: " + ex.Message); }
            int q;
            Native.SHQueryUserNotificationState(out q);
            sb.AppendLine("SHQueryUserNotificationState = " + q + " (3 D3D / 4 presentation -> hides; 2 fullscreen window -> hides only for a game, see General > Hide in fullscreen)");
            string ini = Path.Combine(Program.AppDir(), "BatteryDock.ini");
            if (File.Exists(ini))
            {
                Settings cfg = Settings.Load();
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "phone (home network) settings: enabled={0}, port={1}, token={2}, device name='{3}', key={4}, PC address {5}",
                    cfg.PhoneSyncEnabled, cfg.PhoneSyncPort, string.IsNullOrEmpty(cfg.PhoneSyncToken) ? "not set" : "set (hidden)", cfg.PhoneDeviceName,
                    string.IsNullOrEmpty(cfg.PhoneDeviceKey) ? "-" : cfg.PhoneDeviceKey, PhoneSync.LanAddress() ?? "?"));
            }
            if (includeInstance)
            {
                sb.AppendLine();
                sb.AppendLine("== Running instance (what the widget shows now) ==");
                sb.Append(RunningInstance());
            }
            try { File.WriteAllText(outPath, sb.ToString(), Encoding.UTF8); }
            catch (Exception) { return 1; }
            return 0;
        }

        /// <summary>Runs "BatteryDock.exe --diag" as a separate short-lived process (its scan never overlaps the
        /// running widget's scans) and appends the running instance's state. Worker thread.</summary>
        public static string Collect(string instanceState)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "BatteryDock-diag-" + Guid.NewGuid().ToString("N") + ".txt");
            string text = null;
            try
            {
                var psi = new ProcessStartInfo(Application.ExecutablePath, "--diag \"" + tmp + "\" --no-instance"); // this instance appends its own state below
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                    if (p != null && !p.WaitForExit(30000)) { try { p.Kill(); } catch (Exception) { } }
                if (File.Exists(tmp)) text = File.ReadAllText(tmp);
            }
            catch (Exception ex) { text = "--diag could not run: " + ex.Message + "\r\n"; }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { } }
            return (text ?? "--diag produced no output\r\n") + "\r\n== This instance ==\r\n" + instanceState;
        }

        /// <summary>State of the running instance (UI thread).</summary>
        public static string InstanceState(Widget w, Settings s)
        {
            var sb = new StringBuilder();
            sb.AppendLine("exe " + Application.ExecutablePath);
            sb.AppendLine("settings " + s.File + ", language " + Lang.Code + " (setting " + s.Language + ": 0 automatic, 1 English, 2 Arabic)");
            sb.AppendLine("status: " + w.StatusText());
            sb.AppendLine(w.FullscreenDiag());
            sb.AppendLine("position " + s.Position + " (0 next to Start), monitor '" + s.MonitorName + "', pill " + w.WidgetBounds + ", scale " + w.CurrentScale.ToString(CultureInfo.InvariantCulture));
            string run = AutoStart.Current();
            sb.AppendLine("start with Windows: " + (run ?? "off") + (AutoStart.Elsewhere() != null ? " (points to another file)" : "") + (AutoStart.DisabledInTaskManager() ? " (disabled in Task Manager)" : ""));
            foreach (Dev d in w.Devices)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  [{0}] {1} | {2} | connected={3} | battery={4} | hidden={5}",
                    d.Key, d.Name, d.Link, d.Connected, d.Level < 0 ? "n/a" : d.Level + "%" + (d.Asleep ? " (asleep, last reading)" : "") + (d.Charging ? " (charging)" : ""), s.IsHidden(d.Key)));
            string readers = X3Monitor.Describe();
            if (readers.Length > 0) sb.Append("2.4 GHz status readers of this instance:\r\n").Append(readers);
            sb.AppendLine(PhoneSync.Describe(s)); // never contains the secret token
            try
            {
                using (Process me = Process.GetCurrentProcess())
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "process: working set {0:0.0} MB, private {1:0.0} MB, threads {2}, handles {3}, priority {4}",
                        me.WorkingSet64 / 1048576.0, me.PrivateMemorySize64 / 1048576.0, me.Threads.Count, me.HandleCount, me.PriorityClass));
            }
            catch (Exception) { }
            Func<string> extra = TaskbarRow.ExtraDiagnostics;
            if (extra != null) { try { sb.AppendLine(extra()); } catch (Exception ex) { sb.AppendLine("module diagnostics failed: " + ex.Message); } }
            return sb.ToString();
        }
    }
}
