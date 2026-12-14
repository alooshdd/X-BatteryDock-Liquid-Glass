// EqModule.cs - BatteryDock equalizer: two editable 10-band profiles ("Games" for VALORANT footsteps,
// "Music" smooth V) written as Equalizer APO config lines into a dedicated include file
// (batterydock_eq.txt) in APO's config folder, plus automatic "Games" while VALORANT runs.
// Original code. C# 5 / .NET Framework 4.x, no dependencies. Compiled together with SoundModule.cs.
//
// Safety rules implemented here:
//  * the APO config folder is re-read from HKLM\SOFTWARE\EqualizerAPO\ConfigPath on every write;
//  * config.txt is only ever APPENDED to (one "Include: batterydock_eq.txt" line) - user lines are kept;
//  * SoundModule.SafeMode (tests) never writes anywhere except ApoConfig.OverrideConfigDir;
//  * VALORANT detection never opens a handle to the game (Toolhelp snapshot + shell window events).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BDSound
{
    // =====================================================================================
    //  Profile
    // =====================================================================================
    public sealed class EqProfile
    {
        public string Name;
        public double Preamp;
        public double[] Gains = new double[EqModule.BandCount];

        public EqProfile(string name, double preamp, double[] gains)
        {
            Name = name;
            Preamp = preamp;
            for (int i = 0; i < Gains.Length && i < gains.Length; i++) Gains[i] = gains[i];
        }

        public EqProfile Clone() { return new EqProfile(Name, Preamp, Gains); }

        public void Flat()
        {
            Preamp = 0;
            for (int i = 0; i < Gains.Length; i++) Gains[i] = 0;
        }

        /// <summary>VALORANT: tamed bass/low-mids (explosions, music), lifted 2-4 kHz presence for footsteps,
        /// a little 8 kHz air for direction cues. Preamp keeps the summed peak below 0 dBFS.</summary>
        public static EqProfile DefaultGames()
        {
            return new EqProfile(EqModule.GamesName, -5.0, new[] { -4.0, -3.0, -1.5, 0.0, 1.0, 3.0, 4.0, 2.0, 0.5, 0.0 });
        }

        /// <summary>Smooth V: warm low end, slightly relaxed mids, open treble.</summary>
        public static EqProfile DefaultMusic()
        {
            return new EqProfile(EqModule.MusicName, -6.0, new[] { 4.0, 3.0, 1.0, -1.0, -1.5, -1.0, 1.0, 2.5, 3.0, 2.5 });
        }

        public void Load(SoundIni ini, string section)
        {
            Preamp = Clamp(ini.GetDouble(section, "Preamp", Preamp), -24, 12);
            string g = ini.Get(section, "Gains", null);
            if (string.IsNullOrEmpty(g)) return;
            string[] parts = g.Split(',');
            for (int i = 0; i < Gains.Length && i < parts.Length; i++)
            {
                double v;
                if (double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) Gains[i] = Clamp(v, -12, 12);
            }
        }

        public void Save(SoundIni ini, string section)
        {
            ini.SetDouble(section, "Preamp", Preamp);
            var parts = new string[Gains.Length];
            for (int i = 0; i < Gains.Length; i++) parts[i] = Gains[i].ToString("0.0", CultureInfo.InvariantCulture);
            ini.Set(section, "Gains", string.Join(",", parts));
        }

        internal static double Clamp(double v, double lo, double hi) { return v < lo ? lo : (v > hi ? hi : v); }
    }

    // =====================================================================================
    //  Equalizer APO config access
    // =====================================================================================
    public enum ApoWriteResult { Ok, Unchanged, SafeMode, NotInstalled, FolderMissing, AccessDenied, IncludeDisabled, Error }

    public sealed class ApoStatus
    {
        public string ConfigDir;
        public string Error;
        /// <summary>HKLM\SOFTWARE\EqualizerAPO exists (false = Equalizer APO is not installed at all).</summary>
        public bool Installed;
        public bool DirExists, ConfigTxtExists, IncludePresent, IncludeCommented, ExampleIncluded, IncludeFileExists;
    }

    public static class ApoConfig
    {
        public const string IncludeFileName = "batterydock_eq.txt";
        public const string SetupSwitch = "--bd-apo-setup";
        static readonly string[] fallbackClsids = { "{EACD2258-FCAC-4FF4-B36D-419E924A6D79}", "{EC1CC9CE-FAED-4822-828A-82A81A6F018F}" };
        static string[] clsids;

        /// <summary>Tests: write here instead of the folder from the registry.</summary>
        public static string OverrideConfigDir;
        /// <summary>Tests: behave as if Equalizer APO were not installed (registry key missing).</summary>
        public static bool SimulateNotInstalled;

        static readonly Regex includeRx = new Regex(@"^\s*Include\s*:\s*""?batterydock_eq\.txt""?\s*$", RegexOptions.IgnoreCase);
        static readonly Regex includeCommentedRx = new Regex(@"^\s*#.*Include\s*:\s*""?batterydock_eq\.txt", RegexOptions.IgnoreCase);
        static readonly Regex exampleRx = new Regex(@"^\s*Include\s*:\s*""?example\.txt""?\s*$", RegexOptions.IgnoreCase);

        /// <summary>APO config folder, re-read from the registry at every call (64-bit view).</summary>
        public static string ReadConfigDir(out string error)
        {
            bool installed;
            return ReadConfigDir(out error, out installed);
        }

        public static string ReadConfigDir(out string error, out bool installed)
        {
            error = null; installed = true;
            if (SimulateNotInstalled) { installed = false; error = L.T("Equalizer APO is not installed (HKLM\\SOFTWARE\\EqualizerAPO is missing)."); return null; }
            if (!string.IsNullOrEmpty(OverrideConfigDir)) return OverrideConfigDir;
            try
            {
                using (RegistryKey hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey k = hk.OpenSubKey(@"SOFTWARE\EqualizerAPO"))
                {
                    if (k == null) { installed = false; error = L.T("Equalizer APO is not installed (HKLM\\SOFTWARE\\EqualizerAPO is missing)."); return null; }
                    string p = k.GetValue("ConfigPath") as string;
                    if (string.IsNullOrEmpty(p)) { error = L.T("Equalizer APO's registry value ConfigPath is empty."); return null; }
                    return Environment.ExpandEnvironmentVariables(p.Trim());
                }
            }
            catch (Exception ex) { error = L.F("Cannot read the Equalizer APO registry key: {0}", ex.Message); return null; }
        }

        /// <summary>Equalizer APO's Device Selector (DeviceSelector.exe; older versions: Configurator.exe), or null.</summary>
        public static string DeviceSelectorPath()
        {
            if (SimulateNotInstalled) return null;
            var dirs = new List<string>();
            try
            {
                using (RegistryKey hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey k = hk.OpenSubKey(@"SOFTWARE\EqualizerAPO"))
                {
                    string ip = k == null ? null : k.GetValue("InstallPath") as string;
                    if (!string.IsNullOrEmpty(ip)) dirs.Add(Environment.ExpandEnvironmentVariables(ip.Trim()));
                }
            }
            catch { }
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EqualizerAPO"));
            foreach (string d in dirs)
                foreach (string exe in new[] { "DeviceSelector.exe", "Configurator.exe" })
                {
                    string p = Path.Combine(d, exe);
                    if (File.Exists(p)) return p;
                }
            return null;
        }

        /// <summary>User action only: starts the Device Selector (it asks for administrator rights itself).</summary>
        public static bool OpenDeviceSelector()
        {
            string p = DeviceSelectorPath();
            return p != null && SoundModule.ShellOpen(p, null);
        }

        /// <summary>Read-only inspection of the APO folder and config.txt.</summary>
        public static ApoStatus Inspect()
        {
            var s = new ApoStatus();
            string err;
            s.ConfigDir = ReadConfigDir(out err, out s.Installed);
            s.Error = err;
            if (s.ConfigDir == null) return s;
            s.DirExists = Directory.Exists(s.ConfigDir);
            if (!s.DirExists) { s.Error = L.F("Config folder does not exist: {0}", s.ConfigDir); return s; }
            string cfg = Path.Combine(s.ConfigDir, "config.txt");
            s.ConfigTxtExists = File.Exists(cfg);
            s.IncludeFileExists = File.Exists(Path.Combine(s.ConfigDir, IncludeFileName));
            if (s.ConfigTxtExists)
            {
                try
                {
                    foreach (string line in File.ReadAllLines(cfg))
                    {
                        if (includeRx.IsMatch(line)) s.IncludePresent = true;
                        else if (includeCommentedRx.IsMatch(line)) s.IncludeCommented = true;
                        if (exampleRx.IsMatch(line)) s.ExampleIncluded = true;
                    }
                }
                catch (Exception ex) { s.Error = "Cannot read config.txt: " + ex.Message; }
            }
            return s;
        }

        /// <summary>Writes the include file and makes sure config.txt includes it.</summary>
        public static ApoWriteResult Write(string text, out string message)
        {
            if (SoundModule.SafeMode && string.IsNullOrEmpty(OverrideConfigDir)) { message = L.T("Safe mode: nothing was written."); return ApoWriteResult.SafeMode; }
            string err;
            string dir = ReadConfigDir(out err);
            if (dir == null) { message = err; return ApoWriteResult.NotInstalled; }
            if (!Directory.Exists(dir))
            {
                message = L.F("Equalizer APO config folder not found: {0}. If Equalizer APO was just installed, finish its setup and reboot, then press Apply.", dir);
                return ApoWriteResult.FolderMissing;
            }
            string target = Path.Combine(dir, IncludeFileName);
            string cfg = Path.Combine(dir, "config.txt");
            try
            {
                bool same = File.Exists(target) && File.ReadAllText(target) == text;
                if (!same) WriteFile(target, text);
                bool commented;
                bool added = EnsureInclude(cfg, out commented);
                if (commented)
                {
                    message = L.T("config.txt has the BatteryDock Include line commented out - the equalizer stays inactive until you re-enable it.");
                    return ApoWriteResult.IncludeDisabled;
                }
                message = L.F(same && !added ? "Up to date: {0}" : "Written: {0}", target) + (added ? " " + L.T("(Include line added to config.txt)") : "");
                return same && !added ? ApoWriteResult.Unchanged : ApoWriteResult.Ok;
            }
            catch (UnauthorizedAccessException)
            {
                message = L.F("No write permission in {0}. Use \"Fix permissions\" (one administrator prompt) to allow BatteryDock to update its own EQ file.", dir);
                return ApoWriteResult.AccessDenied;
            }
            catch (Exception ex)
            {
                message = L.F("Could not write the Equalizer APO config: {0}", ex.Message);
                return ApoWriteResult.Error;
            }
        }

        static void WriteFile(string target, string text)
        {
            var enc = new UTF8Encoding(false);
            string tmp = target + ".bdtmp";
            try
            {
                File.WriteAllText(tmp, text, enc);   // atomic replace when the folder is writable
                if (File.Exists(target)) File.Replace(tmp, target, null);
                else File.Move(tmp, target);
            }
            catch (UnauthorizedAccessException)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                if (!File.Exists(target)) throw;
                File.WriteAllText(target, text, enc); // folder locked but our file was granted to us (Fix permissions)
            }
            catch (IOException)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                File.WriteAllText(target, text, enc);
            }
        }

        /// <summary>Appends "Include: batterydock_eq.txt" to config.txt if no active line exists. Never rewrites
        /// or removes existing lines. Returns true when the line was added.</summary>
        public static bool EnsureInclude(string configTxt, out bool commentedOut)
        {
            commentedOut = false;
            byte[] raw = File.Exists(configTxt) ? File.ReadAllBytes(configTxt) : new byte[0];
            Encoding enc = DetectEncoding(raw);
            string content = raw.Length == 0 ? "" : enc.GetString(raw, Preamble(raw), raw.Length - Preamble(raw));
            bool present = false;
            foreach (string line in content.Split('\n'))
            {
                string l = line.TrimEnd('\r');
                if (includeRx.IsMatch(l)) present = true;
                else if (includeCommentedRx.IsMatch(l)) commentedOut = true;
            }
            if (present) { commentedOut = false; return false; }
            if (commentedOut) return false;
            string nl = content.Contains("\r\n") || content.Length == 0 ? "\r\n" : "\n";
            var sb = new StringBuilder();
            if (content.Length > 0 && !content.EndsWith("\n")) sb.Append(nl);
            sb.Append("# BatteryDock equalizer (added automatically - delete these two lines to remove it)").Append(nl);
            sb.Append("Include: ").Append(IncludeFileName).Append(nl);
            byte[] add = enc.GetBytes(sb.ToString());
            using (var fs = new FileStream(configTxt, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                if (raw.Length == 0 && enc is UnicodeEncoding) { byte[] bom = enc.GetPreamble(); fs.Write(bom, 0, bom.Length); }
                fs.Write(add, 0, add.Length);
            }
            return true;
        }

        static int Preamble(byte[] b)
        {
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return 3;
            if (b.Length >= 2 && ((b[0] == 0xFF && b[1] == 0xFE) || (b[0] == 0xFE && b[1] == 0xFF))) return 2;
            return 0;
        }

        static Encoding DetectEncoding(byte[] b)
        {
            if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return new UnicodeEncoding(false, true);
            if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return new UnicodeEncoding(true, true);
            return new UTF8Encoding(false); // UTF-8 / ASCII: our appended text is pure ASCII
        }

        /// <summary>Explicit user action only: turns APO's demo "Include: example.txt" (a +4 dB bass boost that
        /// would stack with the Games profile) into a comment. Only that exact line is touched.</summary>
        public static bool CommentOutExampleInclude(out string message)
        {
            message = null;
            if (SoundModule.SafeMode && string.IsNullOrEmpty(OverrideConfigDir)) { message = L.T("Safe mode: nothing was written."); return false; }
            string err;
            string dir = ReadConfigDir(out err);
            if (dir == null) { message = err; return false; }
            string cfg = Path.Combine(dir, "config.txt");
            try
            {
                byte[] raw = File.ReadAllBytes(cfg);
                Encoding enc = DetectEncoding(raw);
                int pre = Preamble(raw);
                string content = enc.GetString(raw, pre, raw.Length - pre);
                string[] lines = content.Split('\n');
                bool changed = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    string l = lines[i].TrimEnd('\r');
                    if (!exampleRx.IsMatch(l)) continue;
                    lines[i] = "# (disabled by BatteryDock) " + lines[i];
                    changed = true;
                }
                if (!changed) { message = L.T("config.txt does not include example.txt."); return false; }
                byte[] body = enc.GetBytes(string.Join("\n", lines));
                using (var fs = new FileStream(cfg, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    if (pre > 0) fs.Write(raw, 0, pre);
                    fs.Write(body, 0, body.Length);
                }
                message = L.T("APO's demo bass boost (Include: example.txt) is now commented out.");
                return true;
            }
            catch (Exception ex) { message = L.F("Could not edit config.txt: {0}", ex.Message); return false; }
        }

        // ------------------------------------------------------------------ elevation (only if needed)
        /// <summary>Starts this exe elevated once to add the Include line and grant the current user write access
        /// to batterydock_eq.txt only. Afterwards no elevation is needed. Runs asynchronously.</summary>
        public static void LaunchElevatedSetup(Action<bool, string> done)
        {
            string err;
            string dir = ReadConfigDir(out err);
            if (dir == null) { if (done != null) done(false, err); return; }
            if (SoundModule.SafeMode) { if (done != null) done(false, "Safe mode"); return; }
            string sid;
            using (WindowsIdentity id = WindowsIdentity.GetCurrent()) sid = id.User.Value;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = false;
                string msg;
                try
                {
                    var psi = new ProcessStartInfo(Application.ExecutablePath, SetupSwitch + " \"" + dir.TrimEnd('\\') + "\" " + sid);
                    psi.UseShellExecute = true;
                    psi.Verb = "runas";
                    using (Process p = Process.Start(psi))
                    {
                        if (p != null && p.WaitForExit(120000)) ok = p.ExitCode == 0;
                    }
                    msg = L.T(ok ? "Permissions fixed - BatteryDock can now update its EQ file without admin rights." : "The elevated setup did not complete.");
                }
                catch (System.ComponentModel.Win32Exception) { msg = L.T("Administrator prompt was cancelled."); }
                catch (Exception ex) { msg = ex.Message; }
                SoundModule.Post(delegate { if (done != null) done(ok, msg); });
            });
        }

        /// <summary>Elevated helper entry: args = { SetupSwitch, configDir, userSid }. Returns the exit code.</summary>
        public static int RunElevatedSetup(string[] args)
        {
            try
            {
                if (args.Length < 3) return 2;
                string dir = args[1];
                var sid = new SecurityIdentifier(args[2]);
                if (!Directory.Exists(dir)) return 3;
                string target = Path.Combine(dir, IncludeFileName);
                if (!File.Exists(target)) File.WriteAllText(target, "# BatteryDock equalizer - generated file\r\n", new UTF8Encoding(false));
                bool commented;
                EnsureInclude(Path.Combine(dir, "config.txt"), out commented);
                FileSecurity fsec = File.GetAccessControl(target);
                fsec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify, AccessControlType.Allow));
                File.SetAccessControl(target, fsec);
                return 0;
            }
            catch { return 1; }
        }

        // ------------------------------------------------------------------ which endpoints carry APO
        static string[] Clsids()
        {
            if (clsids != null) return clsids;
            var list = new List<string>();
            try
            {
                using (RegistryKey hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey k = hk.OpenSubKey(@"SOFTWARE\Classes\AudioEngine\AudioProcessingObjects"))
                {
                    if (k != null)
                        foreach (string sub in k.GetSubKeyNames())
                            using (RegistryKey s = k.OpenSubKey(sub))
                            {
                                string fn = s == null ? null : s.GetValue("FriendlyName") as string;
                                if (fn != null && fn.IndexOf("EqualizerAPO", StringComparison.OrdinalIgnoreCase) >= 0) list.Add(sub);
                            }
                }
            }
            catch { }
            if (list.Count == 0) list.AddRange(fallbackClsids);
            clsids = list.ToArray();
            return clsids;
        }

        /// <summary>True when an Equalizer APO CLSID is registered in the endpoint's FxProperties (read-only).
        /// This shows the installer's registration, not that the audio engine actually loaded it.</summary>
        public static bool IsRegisteredOn(AudioDevice d)
        {
            if (d == null || string.IsNullOrEmpty(d.EndpointGuid)) return false;
            string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\" + (d.IsCapture ? "Capture" : "Render") + "\\" + d.EndpointGuid + "\\FxProperties";
            try
            {
                using (RegistryKey hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey k = hk.OpenSubKey(path))
                {
                    if (k == null) return false;
                    string[] ids = Clsids();
                    foreach (string name in k.GetValueNames())
                    {
                        object v = k.GetValue(name);
                        var arr = v as string[];
                        var s = v as string;
                        if (s != null) arr = new[] { s };
                        if (arr == null) continue;
                        foreach (string x in arr)
                            foreach (string id in ids)
                                if (x != null && x.IndexOf(id.Trim('{', '}'), StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    }
                }
            }
            catch { }
            return false;
        }
    }

    // =====================================================================================
    //  VALORANT detection: shell window-created events + Toolhelp (no handles, no polling
    //  while the game is not running; a 15 s low-cost check only while it runs).
    // =====================================================================================
    internal sealed class GameWatcher : IDisposable
    {
        public static readonly string[] Targets = { "VALORANT-Win64-Shipping.exe", "VALORANT.exe" };
        readonly ShellWatcher shell;
        System.Threading.Timer exitTimer;
        bool started;
        public bool Running { get; private set; }
        public uint Pid { get; private set; }
        public event EventHandler RunningChanged; // UI thread

        public GameWatcher(ShellWatcher shell) { this.shell = shell; }

        public bool EventDriven { get { return shell != null && shell.ShellHookActive; } }

        public void Start()
        {
            if (started) return;
            started = true;
            if (shell != null) { shell.WindowCreated += OnCreated; shell.WindowDestroyed += OnDestroyed; }
            CheckNow();
        }

        public void Stop()
        {
            if (!started) return;
            started = false;
            if (shell != null) { shell.WindowCreated -= OnCreated; shell.WindowDestroyed -= OnDestroyed; }
            StopTimer();
            if (Running) { Running = false; Pid = 0; Raise(); }
        }

        static bool IsTarget(string exe)
        {
            foreach (string t in Targets) if (string.Equals(t, exe, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        void OnCreated(IntPtr hwnd)
        {
            if (Running) return;
            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0) return;
            string exe;
            if (ProcessSnapshot.Take().TryGetValue(pid, out exe) && IsTarget(exe)) Set(true, pid);
        }

        void OnDestroyed(IntPtr hwnd)
        {
            if (Running && exitTimer != null) exitTimer.Change(1500, 15000); // re-check soon after a window closed
        }

        public void CheckNow()
        {
            uint pid = ProcessSnapshot.FindAny(Targets);
            Set(pid != 0, pid);
        }

        void Set(bool running, uint pid)
        {
            bool changed = running != Running;
            Running = running;
            Pid = running ? pid : 0;
            if (running && exitTimer == null)
                exitTimer = new System.Threading.Timer(delegate
                {
                    if (ProcessSnapshot.FindAny(Targets) == 0) SoundModule.Post(CheckNow);
                }, null, 15000, 15000);
            else if (!running) StopTimer();
            if (changed) Raise();
        }

        void StopTimer()
        {
            if (exitTimer != null) { exitTimer.Dispose(); exitTimer = null; }
        }

        void Raise() { if (RunningChanged != null) RunningChanged(this, EventArgs.Empty); }

        public void Dispose() { Stop(); }
    }

    // =====================================================================================
    //  Global hotkey: a message-only window + RegisterHotKey (no keyboard hook, nothing runs between
    //  presses). Unregistered in Dispose; a failed registration (combination taken) is only reported.
    // =====================================================================================
    internal sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        public const int Id = 0xBD01;
        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        static extern bool UnregisterHotKey(IntPtr hwnd, int id);

        public bool Registered { get; private set; }
        public int LastError { get; private set; }
        public event EventHandler Pressed;

        public HotkeyWindow()
        {
            var cp = new CreateParams();
            cp.Caption = "BDSoundHotkey";
            cp.Parent = new IntPtr(-3); // HWND_MESSAGE
            CreateHandle(cp);
        }

        public bool Register(uint mods, uint vk)
        {
            Unregister();
            Registered = RegisterHotKey(Handle, Id, mods | 0x4000 /*MOD_NOREPEAT*/, vk);
            LastError = Registered ? 0 : System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            return Registered;
        }

        public void Unregister()
        {
            if (!Registered) return;
            UnregisterHotKey(Handle, Id);
            Registered = false;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 /*WM_HOTKEY*/ && m.WParam.ToInt64() == Id)
            {
                try { if (Pressed != null) Pressed(this, EventArgs.Empty); }
                catch (Exception ex) { SoundModule.Log("hotkey action: " + ex.Message); }
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            Unregister();
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    // =====================================================================================
    //  Equalizer state + include-file builder
    // =====================================================================================
    public static class EqModule
    {
        public const int BandCount = 10;
        public static readonly int[] Bands = { 62, 125, 250, 500, 1000, 2000, 4000, 8000, 12000, 16000 };
        public static readonly double[] Q = { 1.41, 1.41, 1.41, 1.41, 1.41, 1.41, 1.41, 1.41, 2.0, 2.0 };
        public const string GamesName = "Games", MusicName = "Music";
        public const string Section = "Equalizer";
        public static readonly string[] ScopeModes = { "ApoPlayback", "DefaultOutput", "All" };
        public static readonly string[] ScopeNames = { "Playback devices with Equalizer APO", "Current default output only", "Every APO device (no Device: line)" };

        public static EqProfile Games = EqProfile.DefaultGames();
        public static EqProfile Music = EqProfile.DefaultMusic();
        public static bool Enabled;
        public static string Active = MusicName;
        public static bool AutoGames = true;
        public static string Scope = "ApoPlayback";
        public static string ActiveBeforeGame;
        public static string LastStatus = "";
        public static ApoWriteResult LastResult = ApoWriteResult.Unchanged;
        public static event EventHandler StateChanged; // UI thread

        static GameWatcher games;
        static System.Windows.Forms.Timer applyTimer;
        static bool initialized;

        // ---- global hotkey (RegisterHotKey, no keyboard hook): toggles Games / Music and shows a toast
        public const string DefaultHotkey = "Ctrl+Alt+E";
        public static bool HotkeyEnabled = true;
        public static string Hotkey = DefaultHotkey;
        /// <summary>Win32 error of the last failed registration (1409 = the combination is used by another app), 0 if none.</summary>
        public static int HotkeyError;
        static HotkeyWindow hotkey;

        public static EqProfile ActiveProfile { get { return Active == GamesName ? Games : Music; } }
        public static bool GameRunning { get { return games != null && games.Running; } }
        public static bool GameDetectionEventDriven { get { return games != null && games.EventDriven; } }
        public static bool HotkeyRegistered { get { return hotkey != null && hotkey.Registered; } }
        internal static IntPtr HotkeyHandle { get { return hotkey == null ? IntPtr.Zero : hotkey.Handle; } }

        internal static void Init(Control host, SoundIni ini, ShellWatcher shell)
        {
            if (initialized) return;
            initialized = true;
            Load(ini);
            games = new GameWatcher(shell);
            games.RunningChanged += OnGame;
            if (AutoGames) games.Start();
            UpdateHotkey();
            if (Enabled || MicBoost.ApoEnabled) ScheduleApply(); // keeps the file consistent after a reboot (no-op if unchanged)
        }

        public static void Load(SoundIni ini)
        {
            Enabled = ini.GetBool(Section, "Enabled", false);
            Active = ini.Get(Section, "Active", MusicName) == GamesName ? GamesName : MusicName; // last used profile
            AutoGames = ini.GetBool(Section, "AutoGames", true);
            string sc = ini.Get(Section, "Scope", "ApoPlayback");
            Scope = Array.IndexOf(ScopeModes, sc) >= 0 ? sc : "ApoPlayback";
            HotkeyEnabled = ini.GetBool(Section, "Hotkey", true);
            string hk = ini.Get(Section, "HotkeyKeys", DefaultHotkey);
            uint m, vk;
            Hotkey = ParseHotkey(hk, out m, out vk) ? hk : DefaultHotkey;
            Games = EqProfile.DefaultGames(); Games.Load(ini, "EqGames");
            Music = EqProfile.DefaultMusic(); Music.Load(ini, "EqMusic");
        }

        public static void Save(SoundIni ini)
        {
            ini.SetBool(Section, "Enabled", Enabled);
            ini.Set(Section, "Active", ActiveBeforeGame ?? Active); // do not persist the temporary game switch
            ini.SetBool(Section, "AutoGames", AutoGames);
            ini.Set(Section, "Scope", Scope);
            ini.SetBool(Section, "Hotkey", HotkeyEnabled);
            ini.Set(Section, "HotkeyKeys", Hotkey);
            Games.Save(ini, "EqGames");
            Music.Save(ini, "EqMusic");
        }

        /// <summary>"Ctrl+Alt+E" -> MOD_CONTROL|MOD_ALT, 'E'. Needs at least one modifier and one key.</summary>
        public static bool ParseHotkey(string text, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrEmpty(text)) return false;
            foreach (string raw in text.Split('+'))
            {
                string p = raw.Trim().ToUpperInvariant();
                if (p.Length == 0) return false;
                if (p == "CTRL" || p == "CONTROL") mods |= 0x2;
                else if (p == "ALT") mods |= 0x1;
                else if (p == "SHIFT") mods |= 0x4;
                else if (p == "WIN") mods |= 0x8;
                else if (vk != 0) return false;
                else if (p.Length == 1 && ((p[0] >= 'A' && p[0] <= 'Z') || (p[0] >= '0' && p[0] <= '9'))) vk = p[0];
                else if (p.Length >= 2 && p.Length <= 3 && p[0] == 'F')
                {
                    int n;
                    if (!int.TryParse(p.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n < 1 || n > 24) return false;
                    vk = (uint)(0x70 + n - 1);
                }
                else return false;
            }
            return mods != 0 && vk != 0;
        }

        /// <summary>Registers / unregisters the hotkey to match the setting. Never throws; a combination that
        /// another app already owns leaves the hotkey off and is reported in HotkeyStatusText.</summary>
        public static void UpdateHotkey()
        {
            HotkeyError = 0;
            uint mods = 0, vk = 0;
            bool want = HotkeyEnabled && ParseHotkey(Hotkey, out mods, out vk);
            if (!want)
            {
                if (hotkey != null) { hotkey.Dispose(); hotkey = null; }
                return;
            }
            try
            {
                if (hotkey == null) { hotkey = new HotkeyWindow(); hotkey.Pressed += delegate { ToggleProfile(true); }; }
                if (!hotkey.Register(mods, vk))
                {
                    HotkeyError = hotkey.LastError;
                    SoundModule.Log("hotkey " + Hotkey + " not registered (error " + HotkeyError + ")");
                }
            }
            catch (Exception ex) { HotkeyError = -1; SoundModule.Log("hotkey: " + ex.Message); }
        }

        public static void SetHotkeyEnabled(bool on)
        {
            HotkeyEnabled = on;
            UpdateHotkey();
            Changed(false);
        }

        public static string HotkeyStatusText(bool localized)
        {
            if (!HotkeyEnabled) return localized ? L.T("Hotkey off") : "off";
            if (HotkeyRegistered) return localized ? L.F("{0} switches Games / Music", Hotkey) : Hotkey + " registered";
            if (HotkeyError == 1409) return localized ? L.F("{0} is already used by another app - hotkey not active.", Hotkey) : Hotkey + " taken by another app (1409)";
            return localized ? L.F("Could not register {0} (error {1}).", Hotkey, HotkeyError) : Hotkey + " failed (" + HotkeyError + ")";
        }

        /// <summary>Hotkey action: Games <-> Music (manual choice, saved as the last used profile) + toast.</summary>
        public static void ToggleProfile(bool toast)
        {
            SetActive(Active == GamesName ? MusicName : GamesName, true);
            if (!toast) return;
            string name = L.T(Active == GamesName ? "Games" : "Music");
            string text = L.F("Equalizer: {0}", name);
            ApoStatus st = ApoConfig.Inspect();
            if (!st.Installed) text += "  ·  " + L.T("Equalizer APO is not installed");
            else if (!Enabled) text += "  ·  " + L.T("equalizer is off");
            SoundModule.ShowToast(Active == GamesName ? Glyph.Speaker : Glyph.Music, text);
        }

        static void OnGame(object sender, EventArgs e)
        {
            if (!AutoGames) return;
            if (games.Running)
            {
                if (Active != GamesName) { ActiveBeforeGame = Active; Active = GamesName; }
                SoundModule.Log("VALORANT detected - EQ profile Games");
            }
            else if (ActiveBeforeGame != null)
            {
                Active = ActiveBeforeGame;
                ActiveBeforeGame = null;
                SoundModule.Log("VALORANT closed - EQ profile " + Active);
            }
            Changed(true);
        }

        public static void SetActive(string name, bool manual)
        {
            Active = name == GamesName ? GamesName : MusicName;
            if (manual) ActiveBeforeGame = null;
            Changed(true);
        }

        public static void SetEnabled(bool on) { Enabled = on; Changed(true); }

        public static void SetAutoGames(bool on)
        {
            AutoGames = on;
            if (games != null) { if (on) games.Start(); else games.Stop(); }
            Changed(false);
        }

        internal static void Changed(bool apply)
        {
            SoundModule.ScheduleSave();
            if (apply) ScheduleApply();
            if (StateChanged != null) StateChanged(null, EventArgs.Empty);
        }

        public static void ScheduleApply()
        {
            if (SoundModule.Sync == null) { Apply(); return; }
            if (applyTimer == null)
            {
                applyTimer = new System.Windows.Forms.Timer();
                applyTimer.Interval = 400; // one-shot debounce while sliders move
                applyTimer.Tick += delegate { applyTimer.Stop(); Apply(); };
            }
            applyTimer.Stop();
            applyTimer.Start();
        }

        public static ApoWriteResult Apply()
        {
            string text = BuildIncludeText(SoundModule.Audio);
            string msg;
            LastResult = ApoConfig.Write(text, out msg);
            LastStatus = msg;
            SoundModule.Log("EQ: " + msg);
            if (StateChanged != null) StateChanged(null, EventArgs.Empty);
            return LastResult;
        }

        /// <summary>Device GUIDs the EQ is limited to (null = no Device: line).</summary>
        public static List<AudioDevice> ScopeDevices(AudioManager am)
        {
            if (Scope == "All" || am == null) return null;
            var list = new List<AudioDevice>();
            if (Scope == "DefaultOutput")
            {
                AudioDevice d = am.GetDefault(false);
                if (d != null) list.Add(d);
                return list.Count > 0 ? list : null;
            }
            foreach (AudioDevice d in am.GetDevices(false, AudioManager.StateActive | AudioManager.StateUnplugged | AudioManager.StateDisabled))
                if (ApoConfig.IsRegisteredOn(d)) list.Add(d);
            if (list.Count == 0) { AudioDevice d = am.GetDefault(false); if (d != null) list.Add(d); }
            return list.Count > 0 ? list : null;
        }

        public static string BuildIncludeText(AudioManager am)
        {
            string reason = Active == GamesName && ActiveBeforeGame != null ? "auto: VALORANT running" : "manual";
            return BuildIncludeText(Enabled, ActiveProfile, reason, ScopeDevices(am), MicBoost.BuildApoBlock(am));
        }

        /// <summary>Pure text builder (unit-testable). Equalizer APO syntax:
        /// "Preamp: -5.0 dB", "Filter: ON PK Fc 62 Hz Gain -4.0 dB Q 1.41", "Device: {guid}", "Device: all".</summary>
        public static string BuildIncludeText(bool enabled, EqProfile p, string reason, List<AudioDevice> scope, string micBlock)
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append("# BatteryDock equalizer - generated by BatteryDock; manual edits here are overwritten.\r\n");
            sb.Append("# Bands (Hz): 62 125 250 500 1k 2k 4k 8k 12k 16k\r\n");
            if (!enabled || p == null)
            {
                sb.Append("# Equalizer: OFF\r\n");
            }
            else
            {
                sb.Append("# Equalizer: ON, profile ").Append(p.Name).Append(" (").Append(reason).Append(")\r\n");
                if (scope != null && scope.Count > 0)
                {
                    var guids = new List<string>();
                    foreach (AudioDevice d in scope)
                    {
                        sb.Append("# Output: ").Append((d.Name ?? "").Replace("\r", " ").Replace("\n", " ")).Append("\r\n");
                        guids.Add(d.EndpointGuid);
                    }
                    sb.Append("Device: ").Append(string.Join("; ", guids.ToArray())).Append("\r\n");
                }
                sb.Append("Preamp: ").Append(p.Preamp.ToString("0.0", ci)).Append(" dB\r\n");
                for (int i = 0; i < BandCount; i++)
                {
                    if (Math.Abs(p.Gains[i]) < 0.05) continue; // a 0 dB peaking filter is a no-op; skip to save DSP
                    sb.Append("Filter: ON PK Fc ").Append(Bands[i].ToString(ci)).Append(" Hz Gain ")
                      .Append(p.Gains[i].ToString("0.0", ci)).Append(" dB Q ").Append(Q[i].ToString("0.00", ci)).Append("\r\n");
                }
                if (scope != null && scope.Count > 0) sb.Append("Device: all\r\n");
            }
            if (!string.IsNullOrEmpty(micBlock)) sb.Append(micBlock);
            return sb.ToString();
        }

        /// <summary>Highest summed gain (dB) of the profile's peaking filters (RBJ cookbook, fs 48 kHz), excluding preamp.</summary>
        public static double PeakGainDb(EqProfile p)
        {
            const double fs = 48000.0;
            double peak = double.MinValue;
            for (int k = 0; k <= 600; k++)
            {
                double f = 20.0 * Math.Pow(1000.0, k / 600.0); // 20 Hz .. 20 kHz
                double w = 2 * Math.PI * f / fs;
                double total = 0;
                for (int i = 0; i < BandCount; i++)
                {
                    if (Math.Abs(p.Gains[i]) < 0.05) continue;
                    total += PeakingDb(Bands[i], p.Gains[i], Q[i], fs, w);
                }
                if (total > peak) peak = total;
            }
            return peak;
        }

        static double PeakingDb(double f0, double gainDb, double q, double fs, double w)
        {
            double A = Math.Pow(10, gainDb / 40), w0 = 2 * Math.PI * f0 / fs, alpha = Math.Sin(w0) / (2 * q), c = Math.Cos(w0);
            double b0 = 1 + alpha * A, b1 = -2 * c, b2 = 1 - alpha * A, a0 = 1 + alpha / A, a1 = -2 * c, a2 = 1 - alpha / A;
            double cw = Math.Cos(w), sw = Math.Sin(w), c2 = Math.Cos(2 * w), s2 = Math.Sin(2 * w);
            double nr = b0 + b1 * cw + b2 * c2, ni = -(b1 * sw + b2 * s2);
            double dr = a0 + a1 * cw + a2 * c2, di = -(a1 * sw + a2 * s2);
            return 10 * Math.Log10((nr * nr + ni * ni) / (dr * dr + di * di));
        }

        /// <summary>Preamp that keeps the summed peak at or below 0 dB (rounded to 0.5 dB).</summary>
        public static double SuggestedPreamp(EqProfile p)
        {
            double peak = PeakGainDb(p);
            return peak <= 0 ? 0 : -Math.Ceiling(peak * 2) / 2.0;
        }

        public static void Dispose()
        {
            if (!initialized) return;
            initialized = false;
            if (hotkey != null) { hotkey.Dispose(); hotkey = null; } // UnregisterHotKey
            if (applyTimer != null)
            {
                bool pending = applyTimer.Enabled;
                applyTimer.Dispose();
                applyTimer = null;
                if (pending) Apply();
            }
            if (games != null) { games.Dispose(); games = null; }
        }
    }

    // =====================================================================================
    //  Equalizer page
    // =====================================================================================
    internal sealed class EqPage : SoundPage
    {
        readonly ToggleSwitch onOff, auto, hotkeyOn;
        readonly GlyphButton gamesBtn, musicBtn, fixBtn, exampleBtn;
        readonly ThemedLabel gameLbl, status, exampleLbl, hotkeyLbl;
        readonly FlatSlider preamp;
        readonly ThemedLabel preampVal;
        readonly FlatSlider[] bands = new FlatSlider[EqModule.BandCount];
        readonly ThemedLabel[] vals = new ThemedLabel[EqModule.BandCount];
        readonly ComboBox scope;
        readonly WarningCard card;
        bool loading;

        public EqPage()
        {
            Text = "Equalizer";
            // warning card (Equalizer APO missing / not on the output device); hidden until needed, pushes the page down
            var topCard = Add(new Panel(), 10, 6, 356, 86);
            topCard.Tag = "card";
            topCard.SendToBack();
            var eqCard = Add(new Panel(), 10, 94, 356, 196);
            eqCard.Tag = "card";
            eqCard.SendToBack();
            eqCard.Paint += delegate(object es, PaintEventArgs ee)
            {
                if (bands[0] == null) return;
                Graphics g = ee.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var pts = new PointF[EqModule.BandCount];
                int pad = Dpi.S(10);
                for (int i = 0; i < EqModule.BandCount; i++)
                {
                    FlatSlider b = bands[i];
                    float frac = (b.Value - b.Minimum) / Math.Max(0.0001f, b.Maximum - b.Minimum);
                    float len = b.Height - 2 * pad;
                    float cy = b.Top - eqCard.Top + pad + len * (1f - frac);
                    float cx = b.Left - eqCard.Left + b.Width / 2f;
                    pts[i] = new PointF(cx, cy);
                }
                float zeroY = bands[0].Top - eqCard.Top + bands[0].Height / 2f;
                using (var zp = new Pen(Color.FromArgb(40, 255, 255, 255), 1f))
                    g.DrawLine(zp, Dpi.Sf(44), zeroY, eqCard.Width - Dpi.Sf(10), zeroY);
                using (var gp = new Pen(Color.FromArgb(55, 110, 220, 255), Dpi.Sf(5)))
                    g.DrawCurve(gp, pts, 0.45f);
                using (var cp = new Pen(Color.FromArgb(165, 215, 245, 255), Dpi.Sf(1.6f)))
                    g.DrawCurve(cp, pts, 0.45f);
            };
            card = Add(new WarningCard(), 14, 10, 348, 60);
            onOff = AddToggle(L.T("Equalizer"), 14, 10, 150, EqModule.Enabled, delegate(bool v) { EqModule.SetEnabled(v); });
            gamesBtn = AddButton(L.T("Games"), Glyph.None, 196, 10, 80, 28, delegate { EqModule.SetActive(EqModule.GamesName, true); });
            musicBtn = AddButton(L.T("Music"), Glyph.Music, 282, 10, 80, 28, delegate { EqModule.SetActive(EqModule.MusicName, true); });
            auto = AddToggle(L.T("Switch to Games while VALORANT runs"), 14, 44, 348, EqModule.AutoGames, delegate(bool v) { EqModule.SetAutoGames(v); });
            gameLbl = AddLabel("", 14, 70, 348, true, false);

            NoMirror = true; // the frequency axis stays low -> high from left to right in both languages
            int x0 = 14, colW = 31, top = 96;
            preampVal = AddLabel("", x0 - 4, top, colW + 8, true, false);
            preampVal.TextAlign = ContentAlignment.MiddleCenter;
            preamp = AddSlider(x0, top + 18, colW, 150, -24, 6, 0.5f, 0, delegate(float v) { if (!loading) { EqModule.ActiveProfile.Preamp = v; Edited(); } });
            preamp.Vertical = true;
            ThemedLabel pl = AddLabel(L.T("Pre"), x0 - 4, top + 170, colW + 8, true, false);
            pl.TextAlign = ContentAlignment.MiddleCenter;
            for (int i = 0; i < EqModule.BandCount; i++)
            {
                int band = i;
                int x = x0 + (i + 1) * colW + 4;
                vals[i] = AddLabel("", x - 4, top, colW + 8, true, false);
                vals[i].TextAlign = ContentAlignment.MiddleCenter;
                bands[i] = AddSlider(x, top + 18, colW, 150, -12, 12, 0.5f, 0, delegate(float v) { if (!loading) { EqModule.ActiveProfile.Gains[band] = v; Edited(); } });
                bands[i].Vertical = true;
                bands[i].CenterZero = true;
                int f = EqModule.Bands[i];
                ThemedLabel fl = AddLabel(f >= 1000 ? (f / 1000) + "k" : f.ToString(CultureInfo.InvariantCulture), x - 4, top + 170, colW + 8, true, false);
                fl.TextAlign = ContentAlignment.MiddleCenter;
            }
            NoMirror = false;
            AddButton(L.T("Reset flat"), Glyph.None, 14, 294, 110, 28, delegate { EqModule.ActiveProfile.Flat(); Edited(); LoadValues(); });
            AddButton(L.T("Auto preamp"), Glyph.None, 130, 294, 110, 28, delegate { EqProfile p = EqModule.ActiveProfile; p.Preamp = EqModule.SuggestedPreamp(p); Edited(); LoadValues(); });
            AddButton(L.T("Defaults"), Glyph.Refresh, 246, 294, 116, 28, delegate
            {
                EqProfile d = EqModule.Active == EqModule.GamesName ? EqProfile.DefaultGames() : EqProfile.DefaultMusic();
                EqProfile p = EqModule.ActiveProfile;
                p.Preamp = d.Preamp;
                Array.Copy(d.Gains, p.Gains, p.Gains.Length);
                Edited(); LoadValues();
            });
            AddLabel(L.T("Apply to"), 14, 334, 70, false, false);
            scope = AddCombo(84, 330, 278, L.T(EqModule.ScopeNames), Array.IndexOf(EqModule.ScopeModes, EqModule.Scope), delegate(int i)
            {
                EqModule.Scope = EqModule.ScopeModes[Math.Max(0, i)];
                EqModule.Changed(true);
            });
            status = AddLabel("", 14, 362, 348, true, false);
            status.Height = Dpi.S(64);
            AddButton(L.T("Apply now"), Glyph.Check, 14, 430, 110, 28, delegate { EqModule.Apply(); });
            AddButton(L.T("APO folder"), Glyph.Folder, 130, 430, 110, 28, OpenFolder);
            fixBtn = AddButton(L.T("Fix permissions"), Glyph.None, 246, 430, 116, 28, delegate
            {
                ApoConfig.LaunchElevatedSetup(delegate(bool ok, string msg) { status.Text = msg; if (ok) EqModule.Apply(); });
            });
            exampleLbl = AddLabel(L.T("config.txt also includes APO's demo example.txt (+4 dB bass boost) which stacks with these profiles."), 14, 466, 348, true, false);
            exampleLbl.Height = Dpi.S(36);
            exampleBtn = AddButton(L.T("Disable example.txt"), Glyph.None, 14, 504, 160, 28, delegate
            {
                string msg;
                ApoConfig.CommentOutExampleInclude(out msg);
                status.Text = msg;
                UpdateStatus();
            });
            hotkeyOn = AddToggle(L.F("Hotkey {0}: switch Games / Music", EqModule.Hotkey), 14, 544, 348, EqModule.HotkeyEnabled, delegate(bool v)
            {
                EqModule.SetHotkeyEnabled(v);
                UpdateHotkey();
            });
            hotkeyLbl = AddLabel("", 14, 572, 348, true, false);
            hotkeyLbl.Height = Dpi.S(34);
        }

        internal WarningCard Card { get { return card; } }

        protected override void Activated()
        {
            EqModule.StateChanged += OnState;
            LoadValues();
            UpdateStatus();
        }

        protected override void Deactivated() { EqModule.StateChanged -= OnState; }

        internal override void RefreshForTest() { LoadValues(); UpdateStatus(); }

        void OnState(object sender, EventArgs e) { LoadValues(); UpdateStatus(); }

        void EditedCurve() { foreach (Control c in Controls) if ("card".Equals(c.Tag)) c.Invalidate(); }
        void Edited()
        {
            EqModule.Changed(true);
            UpdateLabels();
            EditedCurve();
        }

        void LoadValues()
        {
            loading = true;
            EqProfile p = EqModule.ActiveProfile;
            onOff.Checked = EqModule.Enabled;
            auto.Checked = EqModule.AutoGames;
            gamesBtn.Selected = EqModule.Active == EqModule.GamesName;
            musicBtn.Selected = EqModule.Active == EqModule.MusicName;
            gamesBtn.Invalidate(); musicBtn.Invalidate();
            preamp.Value = (float)p.Preamp;
            for (int i = 0; i < bands.Length; i++) bands[i].Value = (float)p.Gains[i];
            scope.SelectedIndex = Array.IndexOf(EqModule.ScopeModes, EqModule.Scope);
            hotkeyOn.Checked = EqModule.HotkeyEnabled;
            loading = false;
            UpdateLabels();
            UpdateHotkey();
            EditedCurve();
        }

        void UpdateLabels()
        {
            EqProfile p = EqModule.ActiveProfile;
            preampVal.Text = Fmt(p.Preamp);
            for (int i = 0; i < bands.Length; i++) vals[i].Text = Fmt(p.Gains[i]);
            double peak = EqModule.PeakGainDb(p);
            string game = EqModule.AutoGames
                ? L.T(EqModule.GameRunning ? "VALORANT is running - Games profile active." : "VALORANT not running.")
                : L.T("Automatic switching is off.");
            gameLbl.Text = game + "  " + L.F("Peak {0} dB, headroom {1} dB", Fmt(peak), Fmt(-(p.Preamp + peak)));
        }

        void UpdateHotkey()
        {
            hotkeyLbl.Text = EqModule.HotkeyStatusText(true);
            hotkeyLbl.Sub = EqModule.HotkeyRegistered || !EqModule.HotkeyEnabled;
            hotkeyLbl.SetTheme(Theme);
            if (!hotkeyLbl.Sub) hotkeyLbl.ForeColor = Theme.Dark ? Color.FromArgb(255, 196, 92) : Color.FromArgb(157, 93, 0); // amber: combination taken
        }

        static string Fmt(double v) { return (v > 0 ? "+" : "") + v.ToString("0.#", CultureInfo.InvariantCulture); }

        void UpdateStatus()
        {
            ApoStatus st = ApoConfig.Inspect();
            string where = st.ConfigDir == null ? st.Error : L.F("APO config: {0}", st.ConfigDir) + (st.DirExists ? "" : " " + L.T("(missing)"));
            string last = string.IsNullOrEmpty(EqModule.LastStatus) ? (EqModule.Enabled ? "" : L.T("Equalizer is off.")) : EqModule.LastStatus;
            status.Text = where + "\r\n" + last;
            fixBtn.Visible = EqModule.LastResult == ApoWriteResult.AccessDenied;
            exampleLbl.Visible = exampleBtn.Visible = st.ExampleIncluded;
            UpdateCard(st);
        }

        /// <summary>Clear warning instead of silently doing nothing: APO missing, its folder missing, or APO not
        /// installed on the current output device - each with the exact steps to fix it.</summary>
        void UpdateCard(ApoStatus st)
        {
            string selector = ApoConfig.DeviceSelectorPath();
            string action = selector != null ? L.T("Open Device Selector") : null;
            Action open = selector != null ? (Action)delegate { if (!ApoConfig.OpenDeviceSelector()) status.Text = L.T("Device Selector could not be started."); } : null;
            AudioDevice def = SoundModule.Audio == null ? null : SoundModule.Audio.GetDefault(false);
            if (!st.Installed)
            {
                card.SetContent(L.T("Equalizer APO is not installed"),
                    L.T("The equalizer only works through the free Equalizer APO audio driver add-on; until it is installed nothing is applied.") + "\r\n" +
                    L.T("1. Install Equalizer APO (equalizerapo.com).") + "\r\n" +
                    L.T("2. Open Equalizer APO Device Selector, tick your output device, click OK.") + "\r\n" +
                    L.T("3. Restart Windows, then press Apply now."), null, null);
                ShowCard(card, true);
            }
            else if (st.ConfigDir == null || !st.DirExists)
            {
                card.SetContent(L.T("Equalizer APO's config folder is missing"),
                    (st.Error ?? "") + "\r\n" +
                    L.T("1. Open Equalizer APO Device Selector, tick your output device, click OK (or reinstall Equalizer APO).") + "\r\n" +
                    L.T("2. Restart Windows, then press Apply now."), action, open);
                ShowCard(card, true);
            }
            else if (def != null && string.IsNullOrEmpty(ApoConfig.OverrideConfigDir) && !ApoConfig.IsRegisteredOn(def))
            {
                card.SetContent(L.F("Equalizer APO is not installed on {0}", def.Name),
                    L.T("The EQ has no effect on this output device yet.") + "\r\n" +
                    L.F("1. Open Equalizer APO Device Selector, tick \"{0}\" under Playback devices, click OK.", def.Name) + "\r\n" +
                    L.T("2. Restart Windows, then press Apply now."), action, open);
                ShowCard(card, true);
            }
            else ShowCard(card, false);
        }

        void OpenFolder()
        {
            string err;
            string dir = ApoConfig.ReadConfigDir(out err);
            if (dir != null && Directory.Exists(dir)) SoundModule.ShellOpen(dir, null);
            else status.Text = err ?? L.F("Folder not found: {0}", dir);
        }
    }
}