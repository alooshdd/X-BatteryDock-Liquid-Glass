// SoundTest.cs - test harness / standalone host for the BatteryDock sound module (not part of the final exe).
//   SoundModule-test.exe                 read-only checks on this PC (devices, sessions, media, IPolicyConfig,
//                                        mic topology, APO include written to a TEMP folder, UI rendered to PNG)
//   SoundModule-test.exe --ui [--safe] [--seconds N] [--ini path]
//                                        runs the real module (taskbar strip, panel, hooks); --safe blocks every
//                                        system write (volume, default device, media keys, APO, mic levels).
// Nothing in the default (test) mode changes volume, default devices, mic levels or the real APO folder,
// and no media command (play/pause/next) is ever sent.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace BDSound
{
    internal static class SoundTestProgram
    {
        static int fails, passes;
        static StringBuilder report = new StringBuilder();
        static string outDir;

        [DllImport("user32.dll")] static extern IntPtr SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetProcessDPIAware();
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();

        [STAThread]
        static int Main(string[] args)
        {
            int code;
            if (SoundModule.HandleCommandLine(args, out code)) return code;
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4)) == IntPtr.Zero) SetProcessDPIAware(); }
            catch (EntryPointNotFoundException) { SetProcessDPIAware(); }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            outDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (Has(args, "--ui")) return RunUi(args);
            return RunTests();
        }

        static bool Has(string[] a, string s) { foreach (string x in a) if (string.Equals(x, s, StringComparison.OrdinalIgnoreCase)) return true; return false; }

        static string Arg(string[] a, string name)
        {
            for (int i = 0; i < a.Length - 1; i++) if (string.Equals(a[i], name, StringComparison.OrdinalIgnoreCase)) return a[i + 1];
            return null;
        }

        // ------------------------------------------------------------------ standalone UI host
        static int RunUi(string[] args)
        {
            SoundModule.SafeMode = Has(args, "--safe");
            string ini = Arg(args, "--ini") ?? Path.Combine(outDir, "SoundModule-ui.ini");
            var host = new Form();
            host.ShowInTaskbar = false;
            host.Text = "BatteryDock Sound host";
            GC.KeepAlive(host.Handle);
            SoundModule.ExitRequested = Application.ExitThread;
            SoundModule.Init(host, ini);
            string secs = Arg(args, "--seconds");
            System.Windows.Forms.Timer quit = null;
            int s;
            if (secs != null && int.TryParse(secs, out s) && s > 0)
            {
                quit = new System.Windows.Forms.Timer();
                quit.Interval = s * 1000;
                quit.Tick += delegate { quit.Stop(); Application.ExitThread(); };
                quit.Start();
            }
            Application.Run();
            if (quit != null) quit.Dispose();
            SoundModule.Dispose();
            host.Dispose();
            return 0;
        }

        // ------------------------------------------------------------------ tests
        static void Line(string s) { Console.WriteLine(s); report.AppendLine(s); }
        static void Head(string s) { Line(""); Line("=== " + s + " ==="); }
        static void Check(bool ok, string what) { if (ok) passes++; else fails++; Line((ok ? "PASS " : "FAIL ") + what); }
        static void Info(string s) { Line("     " + s); }

        static void Pump(int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(15); }
        }

        static int RunTests()
        {
            SoundModule.SafeMode = true; // belt and braces: every setter in the module is blocked
            Line("BatteryDock sound module - read-only test run " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            Line("OS " + Environment.OSVersion.VersionString + ", " + (Environment.Is64BitProcess ? "64-bit" : "32-bit") + " process, CLR " + Environment.Version + ", DPI scale " + Dpi.Scale.ToString("0.##", CultureInfo.InvariantCulture));
            Line("Safe mode: ON (no volume / default device / media key / mic level / real APO writes)");

            Run("Core Audio devices", TestDevices);
            Run("Per-app audio sessions (default output)", TestSessions);
            Run("GSMTC media sessions (read-only)", TestMedia);
            Run("IPolicyConfig feasibility (read-only)", TestPolicy);
            Run("Microphone topology (read-only)", TestMic);
            Run("Bluetooth audio receiver (read-only: no connection is opened, none is closed)", TestReceiver);
            Run("Equalizer APO (real registry read-only; writes only to a TEMP folder)", TestApo);
            Run("VALORANT detection", TestGame);
            Run("Mic driver level: original remembered, restored on off / exit / after a crash (fake driver, temp INI)", TestMicRestore);
            Run("EQ hotkey parsing", TestHotkeyParse);
            Run("Module init + taskbar strip + panel rendering (safe mode, nothing shown)", TestUi);

            Head("Summary");
            Line(passes + " passed, " + fails + " failed");
            try { File.WriteAllText(Path.Combine(outDir, "test-report.txt"), report.ToString(), new UTF8Encoding(false)); }
            catch (Exception ex) { Console.WriteLine("could not write report: " + ex.Message); }
            return fails;
        }

        static void Run(string name, Action a)
        {
            Head(name);
            try { a(); }
            catch (Exception ex) { Check(false, name + " threw " + ex.GetType().Name + ": " + ex.Message); Line(ex.StackTrace); }
        }

        static AudioManager am;

        static void TestDevices()
        {
            am = new AudioManager(null);
            foreach (bool capture in new[] { false, true })
            {
                List<AudioDevice> all = am.GetDevices(capture, AudioManager.StateAll);
                List<AudioDevice> active = am.GetDevices(capture, AudioManager.StateActive);
                AudioDevice def = am.GetDefault(capture);
                Check(active.Count > 0, (capture ? "capture" : "render") + " endpoints: " + active.Count + " active / " + all.Count + " total");
                Info("default " + (capture ? "capture" : "render") + ": " + (def == null ? "(none)" : def.Name));
                foreach (AudioDevice d in active)
                {
                    float sc, db, mn, mx, st; bool mu; uint hw;
                    string vol = am.ReadEndpointVolume(d.Id, out sc, out db, out mn, out mx, out st, out mu, out hw)
                        ? string.Format(CultureInfo.InvariantCulture, "{0:0}% ({1:0.0} dB, range {2:0.0}..{3:0.0}){4}, hw 0x{5:X}", sc * 100, db, mn, mx, mu ? " muted" : "", hw)
                        : "volume n/a";
                    Info((def != null && d.Id == def.Id ? "* " : "  ") + d.Name + "  [" + d.EndpointGuid + "] " + vol + (ApoConfig.IsRegisteredOn(d) ? "  APO-registered" : ""));
                }
            }
        }

        static void TestSessions()
        {
            List<AppSession> list = am.GetSessions();
            Check(true, list.Count + " session(s) on the default output");
            bool allQi = true;
            foreach (AppSession s in list) allQi &= s.HasVolumeControl;
            Check(list.Count == 0 || allQi, "ISimpleAudioVolume obtained for every session (per-app slider/mute work)");
            foreach (AppSession s in list)
            {
                Info(string.Format(CultureInfo.InvariantCulture, "{0,-28} pid {1,-6} vol {2,3:0}% {3} state {4}{5}", s.DisplayName, s.Pid, s.GetVolume() * 100,
                    s.GetMute() ? "MUTED" : "     ", s.State == 1 ? "active" : (s.State == 0 ? "inactive" : "expired"), s.ExePath == null && !s.IsSystem ? " (no path)" : ""));
                s.Dispose();
            }
        }

        static void TestMedia()
        {
            var mgr = WinRt.Wait(global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync(), 5000);
            Check(mgr != null, "GlobalSystemMediaTransportControlsSessionManager obtained from .NET Framework (no extra dependencies)");
            var cur = mgr.GetCurrentSession();
            Info("current session: " + (cur == null ? "(none)" : cur.SourceAppUserModelId));
            int n = 0;
            bool spotify = false;
            foreach (var s in mgr.GetSessions())
            {
                n++;
                var p = WinRt.Wait(s.TryGetMediaPropertiesAsync(), 5000);
                var pi = s.GetPlaybackInfo();
                var tl = s.GetTimelineProperties();
                string art = "no thumbnail";
                if (p.Thumbnail != null)
                {
                    byte[] bytes = MediaHub.ReadAll(WinRt.Wait(p.Thumbnail.OpenReadAsync(), 5000));
                    using (Bitmap b = MediaHub.DecodeScaled(bytes, 128))
                        art = bytes == null ? "thumbnail unreadable" : "thumbnail " + bytes.Length + " bytes -> " + (b == null ? "decode failed" : b.Width + "x" + b.Height);
                }
                Info(string.Format("{0} [{1}] title=\"{2}\" artist=\"{3}\" status={4} {5}/{6} {7}",
                    MediaItem.FriendlyApp(s.SourceAppUserModelId), s.SourceAppUserModelId, p.Title, p.Artist, pi.PlaybackStatus,
                    Draw.Time(tl.Position), Draw.Time(tl.EndTime), art));
                Info("   controls: playpause=" + pi.Controls.IsPlayPauseToggleEnabled + " next=" + pi.Controls.IsNextEnabled + " prev=" + pi.Controls.IsPreviousEnabled + " seek=" + pi.Controls.IsPlaybackPositionEnabled + "  (none pressed)");
                if (s.SourceAppUserModelId.IndexOf("spotify", StringComparison.OrdinalIgnoreCase) >= 0 && !string.IsNullOrEmpty(p.Title)) spotify = true;
            }
            bool spotifyRunning = Process.GetProcessesByName("Spotify").Length > 0;
            if (spotifyRunning)
            {
                Check(n > 0, n + " media session(s) read");
                Check(spotify, "Spotify session with title/artist found");
            }
            else Info(n + " media session(s); Spotify is not running, so the Spotify check is skipped");
        }

        static void TestPolicy()
        {
            bool ok;
            string msg = am.ProbePolicyConfig(out ok);
            Check(ok, "IPolicyConfig: " + msg);
            Info("SetDefaultEndpoint was NOT called (default device unchanged). If unusable, the UI falls back to the Sound panel.");
        }

        static void TestMic()
        {
            List<MicReport> reports = MicBoost.ProbeAll(am);
            Check(reports.Count > 0, reports.Count + " active capture endpoint(s) probed (read-only, nothing set)");
            MicReport h888 = null;
            foreach (MicReport r in reports)
            {
                Line("");
                Info("MIC " + r.Device.Name + "  [" + r.Device.EndpointGuid + "]");
                if (r.AdapterId != null) Info("   adapter: " + r.AdapterId);
                foreach (MicPart p in r.Parts) Info("   " + p);
                if (r.TopologyError != null) Info("   topology: " + r.TopologyError);
                Info("   VERDICT: " + r.Verdict);
                if (r.Device.Name.IndexOf("H888", StringComparison.OrdinalIgnoreCase) >= 0) h888 = r;
            }
            Check(h888 != null, "H888 microphone found among active capture endpoints");
        }

        static void TestReceiver()
        {
            bool ok = BtReceiver.Supported;
            Check(ok, "Windows.Media.Audio.AudioPlaybackConnection available from .NET Framework (GetDeviceSelector)");
            if (!ok) return;
            List<BtReceiver.Device> list = BtReceiver.ListDevicesForTest(8000);
            Check(true, list.Count + " paired device(s) can send audio to this PC (DeviceInformation.FindAllAsync, one query)");
            foreach (BtReceiver.Device d in list) Info("   " + d.Name);
            Check(!BtReceiver.CanCreateForTest("BatteryDock-test-invalid-id"), "TryCreateFromId with an invalid id -> no object, no exception");
            // safe mode: Open must not even create the connection object (nothing is opened to the phone)
            if (list.Count > 0)
            {
                BtReceiver.Open(list[0].Id, list[0].Name);
                Check(BtReceiver.State == BtReceiver.Phase.Failed && BtReceiver.LastError == "safe mode", "safe mode: Open does nothing (" + BtReceiver.StatusText() + ")");
                BtReceiver.Close();
                Check(BtReceiver.State == BtReceiver.Phase.Idle, "Close -> idle (" + BtReceiver.StatusText() + ")");
            }
            var store = new List<string>();
            foreach (Process p in Process.GetProcesses())
            {
                try { if (p.ProcessName.IndexOf("Receiver", StringComparison.OrdinalIgnoreCase) >= 0 || p.ProcessName.IndexOf("BluetoothAudio", StringComparison.OrdinalIgnoreCase) >= 0) store.Add(p.ProcessName); }
                catch { }
                finally { p.Dispose(); }
            }
            Info("other receiver apps running: " + (store.Count == 0 ? "none" : string.Join(", ", store.ToArray())) + " (never touched)");
        }

        static void TestApo()
        {
            // 1) real configuration, read-only
            string savedOverride = ApoConfig.OverrideConfigDir;
            ApoConfig.OverrideConfigDir = null;
            ApoStatus real = ApoConfig.Inspect();
            Info("registry ConfigPath -> " + (real.ConfigDir ?? "(none)") + (real.Error != null ? "  [" + real.Error + "]" : ""));
            Info("folder exists: " + real.DirExists + ", config.txt: " + real.ConfigTxtExists + ", our Include line present: " + real.IncludePresent +
                 ", batterydock_eq.txt present: " + real.IncludeFileExists + ", APO demo example.txt included: " + real.ExampleIncluded);
            Check(real.ConfigDir != null, "APO config path read from HKLM\\SOFTWARE\\EqualizerAPO (re-read at every write)");
            string userConfig = real.ConfigTxtExists ? File.ReadAllText(Path.Combine(real.ConfigDir, "config.txt"))
                : "Preamp: -6 dB\r\nInclude: example.txt\r\nGraphicEQ: 25 0; 40 0\r\n";

            // 2) everything that writes goes to a temp folder
            string tmp = Path.Combine(Path.GetTempPath(), "bdsound-apo-test-" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(tmp);
            File.WriteAllText(Path.Combine(tmp, "config.txt"), userConfig, new UTF8Encoding(false));
            ApoConfig.OverrideConfigDir = tmp;
            bool savedEnabled = EqModule.Enabled; string savedActive = EqModule.Active;
            bool savedMic = MicBoost.ApoEnabled; string savedMicDev = MicBoost.ApoDeviceId;
            try
            {
                EqModule.Enabled = true;
                EqModule.SetActive(EqModule.GamesName, true);
                ApoWriteResult r1 = ApoConfig.Write(EqModule.BuildIncludeText(am), out msgA);
                Check(r1 == ApoWriteResult.Ok, "write Games profile -> " + r1 + " (" + msgA + ")");
                string inc = File.ReadAllText(Path.Combine(tmp, ApoConfig.IncludeFileName));
                Line("----- " + ApoConfig.IncludeFileName + " (Games) -----");
                Line(inc.TrimEnd());
                Line("----- config.txt after write -----");
                string cfg1 = File.ReadAllText(Path.Combine(tmp, "config.txt"));
                Line(cfg1.TrimEnd());
                Line("-----");
                Check(inc.Contains("Preamp: -5.0 dB") && inc.Contains("Filter: ON PK Fc 4000 Hz Gain 4.0 dB Q 1.41"), "Games profile lines use APO syntax with '.' decimals");
                Check(cfg1.StartsWith(userConfig, StringComparison.Ordinal), "all original config.txt lines preserved (append-only)");
                ApoWriteResult r2 = ApoConfig.Write(EqModule.BuildIncludeText(am), out msgA);
                Check(r2 == ApoWriteResult.Unchanged, "identical re-apply -> " + r2 + " (no rewrite)");
                EqModule.SetActive(EqModule.MusicName, true);
                ApoWriteResult r3 = ApoConfig.Write(EqModule.BuildIncludeText(am), out msgA);
                string inc2 = File.ReadAllText(Path.Combine(tmp, ApoConfig.IncludeFileName));
                Check(r3 == ApoWriteResult.Ok && inc2.Contains("profile Music") && inc2.Contains("Fc 62 Hz Gain 4.0 dB"), "switch to Music rewrote the include file");
                Line("----- " + ApoConfig.IncludeFileName + " (Music, filters only) -----");
                foreach (string l in inc2.Split('\n')) if (l.StartsWith("Preamp") || l.StartsWith("Filter") || l.StartsWith("Device")) Line(l.TrimEnd());
                string cfg2 = File.ReadAllText(Path.Combine(tmp, "config.txt"));
                Check(Count(cfg2, "Include: batterydock_eq.txt") == 1, "exactly one Include line after several writes");

                // mic APO block (H888 microphone), still only in the temp folder
                AudioDevice mic = null;
                foreach (AudioDevice d in am.GetDevices(true, AudioManager.StateActive)) if (d.Name.IndexOf("H888", StringComparison.OrdinalIgnoreCase) >= 0) mic = d;
                if (mic != null)
                {
                    MicBoost.ApoEnabled = true; MicBoost.ApoDeviceId = mic.Id; MicBoost.ApoPreampDb = 12;
                    ApoConfig.Write(EqModule.BuildIncludeText(am), out msgA);
                    string inc3 = File.ReadAllText(Path.Combine(tmp, ApoConfig.IncludeFileName));
                    Check(inc3.Contains("Device: " + mic.EndpointGuid) && inc3.Contains("Preamp: 12.0 dB"), "mic boost block (method a) generated for " + mic.Name);
                    Line("----- mic block -----");
                    Line(MicBoost.BuildApoBlock(am).TrimEnd());
                }
                // EQ off keeps the file but without filters
                EqModule.Enabled = false; MicBoost.ApoEnabled = false;
                ApoConfig.Write(EqModule.BuildIncludeText(am), out msgA);
                string off = File.ReadAllText(Path.Combine(tmp, ApoConfig.IncludeFileName));
                Check(off.Contains("Equalizer: OFF") && !off.Contains("Filter:") && !off.Contains("Preamp:"), "EQ off -> include file has no Preamp/Filter lines");
                // permission problem -> clear status instead of an exception
                string incPath = Path.Combine(tmp, ApoConfig.IncludeFileName);
                File.SetAttributes(incPath, FileAttributes.ReadOnly);
                EqModule.Enabled = true;
                ApoWriteResult r4 = ApoConfig.Write(EqModule.BuildIncludeText(am), out msgA);
                File.SetAttributes(incPath, FileAttributes.Normal);
                Check(r4 == ApoWriteResult.AccessDenied, "read-only include file -> " + r4 + ": " + msgA);
                // missing folder -> clear status
                ApoConfig.OverrideConfigDir = Path.Combine(tmp, "does-not-exist");
                ApoWriteResult r5 = ApoConfig.Write("x", out msgA);
                Check(r5 == ApoWriteResult.FolderMissing, "missing config folder -> " + r5);
                // EQ math
                foreach (EqProfile p in new[] { EqProfile.DefaultGames(), EqProfile.DefaultMusic() })
                {
                    double peak = EqModule.PeakGainDb(p);
                    Check(p.Preamp + peak <= 0.6, string.Format(CultureInfo.InvariantCulture, "{0}: summed filter peak {1:0.00} dB, preamp {2:0.0} dB -> max {3:0.00} dB (no clipping)", p.Name, peak, p.Preamp, p.Preamp + peak));
                }
            }
            finally
            {
                ApoConfig.OverrideConfigDir = savedOverride;
                EqModule.Enabled = savedEnabled; EqModule.Active = savedActive;
                MicBoost.ApoEnabled = savedMic; MicBoost.ApoDeviceId = savedMicDev;
                try { Directory.Delete(tmp, true); } catch { }
            }
            ApoStatus after = ApoConfig.Inspect();
            Check(after.IncludeFileExists == real.IncludeFileExists && after.IncludePresent == real.IncludePresent, "real APO folder untouched by the test");
        }

        static string msgA;

        static int Count(string s, string what)
        {
            int n = 0, i = 0;
            while ((i = s.IndexOf(what, i, StringComparison.OrdinalIgnoreCase)) >= 0) { n++; i += what.Length; }
            return n;
        }

        static void TestGame()
        {
            var sw = Stopwatch.StartNew();
            uint pid = ProcessSnapshot.FindAny(GameWatcher.Targets);
            sw.Stop();
            Check(true, "VALORANT running now: " + (pid != 0 ? "yes (pid " + pid + ")" : "no") + "; Toolhelp check took " + sw.Elapsed.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture) + " ms (no handle opened)");
            using (var shell = new ShellWatcher())
            {
                Check(shell.ShellHookActive, "shell hook registered: VALORANT start is detected from window-created events (no polling while not running)");
                Info("fullscreen app active right now: " + shell.Fullscreen);
            }
        }

        // ------------------------------------------------------------------ mic restore (no real level is touched)
        sealed class FakeDriver
        {
            public readonly List<string> Calls = new List<string>();
            public bool Fail;
            public readonly HashSet<string> Unplugged = new HashSet<string>();   // writes to these devices fail
            public readonly Dictionary<string, float> Level = new Dictionary<string, float>(); // dev|part -> current dB
            public string Ini;                                                  // INI checked at every write
            public readonly List<string> Unprotected = new List<string>();      // writes made without an original on disk
            public bool Write(string dev, string part, float db, out string error)
            {
                Calls.Add(dev + "|" + part + "|" + db.ToString("0.##", CultureInfo.InvariantCulture));
                if (Ini != null && float.IsNaN(OrigOnDisk(Ini, dev, part))) Unprotected.Add(Calls[Calls.Count - 1]);
                bool fail = Fail || Unplugged.Contains(dev);
                error = fail ? "simulated failure (device not present)" : null;
                if (!fail) Level[dev + "|" + part] = db;
                return !fail;
            }
            public string Last { get { return Calls.Count == 0 ? "" : Calls[Calls.Count - 1]; } }
            public float Of(string dev, string part) { float v; return Level.TryGetValue(dev + "|" + part, out v) ? v : float.NaN; }
        }

        static MicPart FakePart(string id, float currentDb)
        {
            var part = new MicPart();
            part.GlobalId = id; part.Name = "Mic Boost"; part.HasLevel = true; part.MinDb = 0; part.MaxDb = 30; part.StepDb = 10;
            part.LevelsDb = new float[] { currentDb };
            return part;
        }

        static float Orig(string dev, string part) { float db; return MicBoost.TryGetOriginal(dev, part, out db) ? db : float.NaN; }

        /// <summary>Saved original for dev/part as read straight from the INI file (NaN if absent).</summary>
        static float OrigOnDisk(string ini, string dev, string part)
        {
            var s = new SoundIni(ini);
            int n = s.GetInt(MicBoost.Section, "OrigCount", 0);
            for (int i = 1; i <= n; i++)
                if (s.Get(MicBoost.Section, "Orig" + i + "Device", "") == dev && s.Get(MicBoost.Section, "Orig" + i + "Part", "") == part)
                    return (float)s.GetDouble(MicBoost.Section, "Orig" + i + "Db", double.NaN);
            return float.NaN;
        }

        static void TestMicRestore()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "bdsound-mic-test-" + Process.GetCurrentProcess().Id + ".ini");
            if (File.Exists(tmp)) File.Delete(tmp);
            const string A = "{0.0.1.00000000}.{mic-A}", B = "{0.0.1.00000000}.{mic-B}";
            var fake = new FakeDriver();
            fake.Ini = tmp;
            MicBoost.Writer = fake.Write;
            try
            {
                MicBoost.Load(new SoundIni(tmp));
                Check(!MicBoost.HasOriginal, "fresh INI: no original level pending");
                MicPart part = FakePart("part-boost", 10f);
                string err;
                bool ok = MicBoost.ApplyDriverBoost(null, A, part, 30f, out err);
                Check(ok && fake.Last == A + "|part-boost|30", "boost on: driver part set to +30 dB (" + fake.Last + ")");
                Check(OrigOnDisk(tmp, A, "part-boost") == 10f, "original level 10 dB written to the INI before the driver write (crash-safe)");
                part.LevelsDb = new float[] { 30f }; // the driver now reports the boosted level
                MicBoost.ApplyDriverBoost(null, A, part, 20f, out err);
                Check(Orig(A, "part-boost") == 10f && OrigOnDisk(tmp, A, "part-boost") == 10f, "second change keeps the first original (10 dB), never the boosted level");

                // crash: the process dies without restoring; next start reloads the INI and restores
                MicBoost.Load(new SoundIni(tmp));
                Check(Orig(A, "part-boost") == 10f, "after a simulated crash the pending original is read back from the INI");
                fake.Calls.Clear();
                MicBoost.RecoverOnStart(null);
                Check(fake.Calls.Count >= 1 && fake.Calls[0] == A + "|part-boost|10", "next start restores 10 dB (" + string.Join(", ", fake.Calls.ToArray()) + ")");
                Check(!MicBoost.HasOriginal && float.IsNaN(OrigOnDisk(tmp, A, "part-boost")) && new SoundIni(tmp).Get(MicBoost.Section, "OrigCount", "none") == "none", "restored original removed from the INI");

                // boost off restores
                part.LevelsDb = new float[] { 10f };
                MicBoost.ApplyDriverBoost(null, A, part, 30f, out err);
                fake.Calls.Clear();
                MicBoost.TurnDriverBoostOff(null, out err);
                Check(fake.Last == A + "|part-boost|10" && !MicBoost.DriverBoostOn && !MicBoost.HasOriginal, "boost off restores the original 10 dB");

                // exit restores (setting stays on for the next start)
                MicBoost.ApplyDriverBoost(null, A, part, 30f, out err);
                fake.Calls.Clear();
                MicBoost.Shutdown(null);
                Check(fake.Last == A + "|part-boost|10" && MicBoost.DriverBoostOn && !MicBoost.HasOriginal, "exit restores the original 10 dB (boost setting kept for the next start)");

                // a failed restore keeps the original for later
                MicBoost.ApplyDriverBoost(null, A, part, 30f, out err);
                fake.Fail = true;
                MicBoost.Shutdown(null);
                Check(MicBoost.HasOriginal && OrigOnDisk(tmp, A, "part-boost") == 10f, "restore failure (device gone): original kept in the INI for the next start");
                fake.Fail = false;
                MicBoost.Shutdown(null);
                Check(!MicBoost.HasOriginal, "restored once the driver accepts it");

                // ---- verifier case: A boosted, A unplugged, then B boosted. B must get its OWN saved original.
                fake.Level.Clear(); fake.Calls.Clear();
                MicBoost.DriverBoostOn = false;
                MicPart pa = FakePart("part-A", 5f), pb = FakePart("part-B", -3f);
                MicBoost.ApplyDriverBoost(null, A, pa, 25f, out err);
                fake.Unplugged.Add(A);                       // mic A disappears while boosted
                ok = MicBoost.ApplyDriverBoost(null, B, pb, 20f, out err);
                Check(ok && fake.Of(B, "part-B") == 20f, "mic B boosted to +20 dB while mic A is unplugged");
                Check(Orig(B, "part-B") == -3f && OrigOnDisk(tmp, B, "part-B") == -3f, "mic B's own original (-3 dB) saved in the INI before B was written");
                Check(Orig(A, "part-A") == 5f && OrigOnDisk(tmp, A, "part-A") == 5f, "mic A's original (5 dB) still pending (restore failed, not dropped)");
                Check(MicBoost.LastDriverMessage.Contains("-3") && !MicBoost.LastDriverMessage.Contains("original 5"), "status quotes B's original (-3 dB), not A's: " + MicBoost.LastDriverMessage);

                // boost off with A still unplugged: B restored, A kept
                MicBoost.TurnDriverBoostOff(null, out err);
                Check(fake.Of(B, "part-B") == -3f && float.IsNaN(Orig(B, "part-B")), "boost off restores mic B to -3 dB");
                Check(Orig(A, "part-A") == 5f && OrigOnDisk(tmp, A, "part-A") == 5f && err != null, "boost off: mic A still unplugged -> its original kept, error reported: " + err);

                // exit / crash / next start with A still missing: kept; A comes back -> restored
                MicBoost.Shutdown(null);
                Check(Orig(A, "part-A") == 5f, "exit with mic A missing: original kept for later");
                MicBoost.Load(new SoundIni(tmp));             // next start (or after a crash)
                MicBoost.RecoverOnStart(null);
                Check(Orig(A, "part-A") == 5f && OrigOnDisk(tmp, A, "part-A") == 5f, "next start with mic A missing: still pending, nothing lost");
                fake.Unplugged.Remove(A);                     // mic A plugged back in -> device event
                MicBoost.RetryPending(null);
                Check(fake.Of(A, "part-A") == 5f && !MicBoost.HasOriginal && float.IsNaN(OrigOnDisk(tmp, A, "part-A")), "mic A plugged back in: restored to 5 dB and forgotten");

                // the active boost is never undone by a device event
                MicBoost.ApplyDriverBoost(null, B, FakePart("part-B", -3f), 20f, out err);
                MicBoost.RetryPending(null);
                Check(fake.Of(B, "part-B") == 20f && Orig(B, "part-B") == -3f, "device event keeps the active boost on mic B (its original stays saved)");
                MicBoost.TurnDriverBoostOff(null, out err);

                // no saved original -> no driver write
                fake.Calls.Clear();
                File.SetAttributes(tmp, FileAttributes.ReadOnly);
                ok = MicBoost.ApplyDriverBoost(null, B, FakePart("part-B", -3f), 20f, out err);
                File.SetAttributes(tmp, FileAttributes.Normal);
                Check(!ok && fake.Calls.Count == 0 && !MicBoost.HasOriginal, "settings file not writable -> boost refused, driver never written: " + err);
                Check(fake.Unprotected.Count == 0, "every driver write in this test happened while that device's original was saved in the INI" +
                    (fake.Unprotected.Count > 0 ? " - UNPROTECTED: " + string.Join(", ", fake.Unprotected.ToArray()) : ""));
            }
            finally
            {
                MicBoost.Writer = null;
                try { File.SetAttributes(tmp, FileAttributes.Normal); } catch { }
                MicBoost.Load(new SoundIni(Path.Combine(Path.GetTempPath(), "bdsound-mic-empty-" + Process.GetCurrentProcess().Id + ".ini")));
                MicBoost.DriverBoostOn = false;
                try { File.Delete(tmp); } catch { }
                try { File.Delete(Path.Combine(Path.GetTempPath(), "bdsound-mic-empty-" + Process.GetCurrentProcess().Id + ".ini")); } catch { }
            }
        }

        static void TestHotkeyParse()
        {
            uint m, vk;
            Check(EqModule.ParseHotkey("Ctrl+Alt+E", out m, out vk) && m == 0x3 && vk == 'E', "Ctrl+Alt+E -> MOD_CONTROL|MOD_ALT + 'E'");
            Check(EqModule.ParseHotkey("ctrl + shift + F9", out m, out vk) && m == 0x6 && vk == 0x78, "ctrl + shift + F9 parsed");
            Check(!EqModule.ParseHotkey("E", out m, out vk) && !EqModule.ParseHotkey("Ctrl+Alt", out m, out vk) && !EqModule.ParseHotkey("Ctrl+Alt+Foo", out m, out vk), "invalid combinations rejected (no modifier / no key / unknown key)");
        }

        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);

        /// <summary>True when Ctrl+Alt+E is free right now (registers and immediately releases it, thread hotkey).</summary>
        static bool HotkeyFree()
        {
            bool ok = RegisterHotKey(IntPtr.Zero, 0x7A11, 0x3 | 0x4000, 'E');
            if (ok) UnregisterHotKey(IntPtr.Zero, 0x7A11);
            return ok;
        }

        static T FindPage<T>(SoundPanel sp) where T : SoundPage
        {
            foreach (SoundPage p in sp.Pages) if (p is T) return (T)p;
            return null;
        }

        static void TestUi()
        {
            string ini = Path.Combine(outDir, "SoundModule-test.ini");
            if (File.Exists(ini)) File.Delete(ini);
            var host = new Form();
            host.ShowInTaskbar = false;
            GC.KeepAlive(host.Handle);
            long gdi0 = Native.GetGuiResources(GetCurrentProcess(), 0), user0 = Native.GetGuiResources(GetCurrentProcess(), 1);
            ApoConfig.OverrideConfigDir = Path.Combine(Path.GetTempPath(), "bdsound-never-written"); // EQ is off anyway
            SoundModule.Init(host, ini, false); // no live widget: nothing appears on the taskbar
            Pump(2500); // let the asynchronous GSMTC requests complete
            MediaHub hub = SoundModule.Media;
            MediaItem cur = hub.Current;
            Check(hub.Ready, "MediaHub ready (event driven): " + hub.Items.Count + " session(s), current = " + (cur == null ? "(none)" : cur.AppName + " - " + cur.Display));
            if (cur != null)
            {
                Info("app icon: " + (cur.AppIcon == null ? "none" : cur.AppIcon.Width + "x" + cur.AppIcon.Height) + ", album art: " + (cur.Art == null ? "none" : cur.Art.Width + "x" + cur.Art.Height) + ", position " + Draw.Time(cur.LivePosition) + "/" + Draw.Time(cur.Duration));
                Check(cur.AppIcon != null, "icon of the playing app extracted (" + AppIcons.ExeFromAumid(cur.AppId) + ")");
            }

            // taskbar geometry + strip rendering (the widget window is never shown)
            using (var w = new TaskbarWidget())
            {
                w.PrepareForTest();
                Info("taskbar " + w.TaskbarRect + ", centered=" + TaskbarLayout.CenterAligned() + ", Start " + w.StartRect + ", Widgets " + w.WidgetsRect);
                Check(w.StartRect.Width > 0, "Start button located via UI Automation (AutomationId StartButton)");
                bool withTitle;
                Rectangle planned = w.PlannedBounds(out withTitle);
                Info("planned strip bounds " + planned + ", inline title: " + withTitle);
                foreach (string frame in SoundSettings.FrameModes)
                {
                    SoundModule.Settings.Frame = frame;
                    foreach (bool full in new[] { false, true })
                        using (Bitmap b = w.RenderBitmap(full))
                        {
                            string f = Path.Combine(outDir, "strip-" + frame.ToLowerInvariant() + (full ? "-title" : "") + ".png");
                            SaveOnTaskbarColor(b, f);
                            if (frame == "Frameless" && !full) Check(b.Width > 0 && b.Height > 0, "strip rendered " + b.Width + "x" + b.Height + " -> " + Path.GetFileName(f));
                        }
                }
                SoundModule.Settings.Frame = "Frameless";
                using (Bitmap card = w.RenderCardForTest(cur)) SaveOnTaskbarColor(card, Path.Combine(outDir, "hover-card.png"));
            }
            using (Bitmap o = VolumeOsd.Render(0.42f, false)) SaveOnTaskbarColor(o, Path.Combine(outDir, "osd.png"));

            // panel pages rendered off-screen
            Control panel = SoundModule.GetPanelControl();
            var holder = new Form();
            holder.FormBorderStyle = FormBorderStyle.None;
            holder.ShowInTaskbar = false;
            holder.StartPosition = FormStartPosition.Manual;
            holder.Location = new Point(-20000, -20000);
            holder.ClientSize = panel.Size;
            panel.Dock = DockStyle.Fill;
            holder.Controls.Add(panel);
            holder.Show();
            var sp = (SoundPanel)panel;
            foreach (SoundPage page in sp.Pages)
            {
                sp.SelectPage(page.Text);
                Pump(page is VolumePage ? 600 : 250);
                page.RefreshForTest();
                Pump(100);
                using (var bmp = new Bitmap(panel.Width, panel.Height))
                {
                    panel.DrawToBitmap(bmp, new Rectangle(0, 0, panel.Width, panel.Height));
                    string f = Path.Combine(outDir, "panel-" + page.Text.ToLowerInvariant() + ".png");
                    bmp.Save(f, ImageFormat.Png);
                    Check(true, "panel page '" + page.Text + "' rendered -> " + Path.GetFileName(f));
                }
            }
            sp.SelectPage("Playing");

            // ---- EQ hotkey: RegisterHotKey at init, WM_HOTKEY toggles Games/Music + toast, graceful when taken
            Check(EqModule.HotkeyEnabled && EqModule.Hotkey == "Ctrl+Alt+E", "hotkey defaults: on, Ctrl+Alt+E");
            if (EqModule.HotkeyRegistered)
            {
                Check(true, "Ctrl+Alt+E registered with RegisterHotKey (message-only window, no keyboard hook)");
                Check(!HotkeyFree(), "while registered, another registration of Ctrl+Alt+E fails (combination owned by BatteryDock)");
                string before = EqModule.Active;
                PostMessage(EqModule.HotkeyHandle, 0x0312, new IntPtr(HotkeyWindow.Id), IntPtr.Zero); // what Windows posts on the key press
                Pump(300);
                VolumeOsd o = null;
                foreach (Form f in Application.OpenForms) if (f is VolumeOsd) o = (VolumeOsd)f;
                Check(EqModule.Active != before, "WM_HOTKEY toggled the EQ profile " + before + " -> " + EqModule.Active);
                Check(o != null && o.Visible && o.LastText != null && o.LastText.StartsWith("Equalizer: "), "toast shown: \"" + (o == null ? "-" : o.LastText) + "\"");
                PostMessage(EqModule.HotkeyHandle, 0x0312, new IntPtr(HotkeyWindow.Id), IntPtr.Zero);
                Pump(300);
                Check(EqModule.Active == before, "second press switches back to " + before);
                EqModule.SetHotkeyEnabled(false);
                Check(!EqModule.HotkeyRegistered && HotkeyFree(), "hotkey off -> UnregisterHotKey (Ctrl+Alt+E free again)");
                EqModule.SetHotkeyEnabled(true);
                Check(EqModule.HotkeyRegistered, "hotkey on again -> registered");
            }
            else Info("Ctrl+Alt+E was not free at init (" + EqModule.HotkeyStatusText(false) + ") - checking the graceful path only");
            // graceful failure: hold the combination elsewhere, then ask the module to register
            EqModule.SetHotkeyEnabled(false);
            bool held = RegisterHotKey(IntPtr.Zero, 0x7A12, 0x3 | 0x4000, 'E');
            EqModule.SetHotkeyEnabled(true);
            Check(held && !EqModule.HotkeyRegistered && EqModule.HotkeyError == 1409, "combination taken by another owner -> not registered, error 1409, no exception: \"" + EqModule.HotkeyStatusText(true) + "\"");
            if (held) UnregisterHotKey(IntPtr.Zero, 0x7A12);
            EqModule.UpdateHotkey();
            Check(EqModule.HotkeyRegistered, "registers once the combination is free again");

            // ---- warning cards when Equalizer APO is missing (EQ page and Mic page)
            EqPage eqp = FindPage<EqPage>(sp);
            MicPage micp = FindPage<MicPage>(sp);
            sp.SelectPage("Equalizer");
            ApoConfig.SimulateNotInstalled = true;
            eqp.RefreshForTest(); Pump(100);
            Check(eqp.Card.Visible && eqp.Card.Title == "Equalizer APO is not installed" && eqp.Card.Body.Contains("Device Selector") && eqp.Card.Body.Contains("tick"),
                "EQ page: warning card 'Equalizer APO is not installed' with the fix steps");
            SavePanel(panel, "panel-eq-apo-missing.png");
            sp.SelectPage("Mic");
            micp.RefreshForTest(); Pump(100);
            Check(micp.Card.Visible && micp.Card.Body.Contains("Capture devices") && micp.Card.Body.Contains("OK"), "Mic page: warning card with the Device Selector steps");
            SavePanel(panel, "panel-mic-apo-missing.png");
            ApoConfig.SimulateNotInstalled = false;
            string savedDir = ApoConfig.OverrideConfigDir;
            ApoConfig.OverrideConfigDir = Path.Combine(Path.GetTempPath(), "bdsound-no-such-folder");
            sp.SelectPage("Equalizer");
            eqp.RefreshForTest(); Pump(100);
            Check(eqp.Card.Visible && eqp.Card.Title.Contains("config folder is missing"), "EQ page: card for a missing config folder");
            string okDir = Path.Combine(Path.GetTempPath(), "bdsound-apo-ok-" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(okDir);
            ApoConfig.OverrideConfigDir = okDir;
            eqp.RefreshForTest(); Pump(100);
            Check(!eqp.Card.Visible, "EQ page: no card when the APO folder exists");
            ApoConfig.OverrideConfigDir = savedDir;
            try { Directory.Delete(okDir, true); } catch { }

            // ---- Arabic: every page rebuilt right-to-left, no missing translation
            L.Missing.Clear();
            SoundModule.SetLanguage("ar");
            Pump(200); // ResetUi runs posted
            holder.Controls.Clear();
            panel = SoundModule.GetPanelControl();
            panel.Dock = DockStyle.Fill;
            holder.Controls.Add(panel);
            sp = (SoundPanel)panel;
            foreach (SoundPage page in sp.Pages)
            {
                sp.SelectPage(page.Text);
                Pump(page is VolumePage ? 600 : 200);
                page.RefreshForTest();
                Pump(100);
                SavePanel(panel, "panel-ar-" + page.Text.ToLowerInvariant() + ".png");
            }
            ApoConfig.SimulateNotInstalled = true;
            sp.SelectPage("Equalizer"); FindPage<EqPage>(sp).RefreshForTest(); Pump(100); SavePanel(panel, "panel-ar-eq-apo-missing.png");
            sp.SelectPage("Mic"); FindPage<MicPage>(sp).RefreshForTest(); Pump(100); SavePanel(panel, "panel-ar-mic-apo-missing.png");
            ApoConfig.SimulateNotInstalled = false;
            var missing = new List<string>();
            foreach (string k in L.Missing) if (!k.StartsWith("state ")) missing.Add(k);
            Check(missing.Count == 0, "Arabic: no untranslated label on any page (" + L.Count + " entries)" + (missing.Count > 0 ? " MISSING: " + string.Join(" | ", missing.ToArray()) : ""));
            Check(L.T("Equalizer") != "Equalizer" && L.Flags(TextFormatFlags.Left) == (TextFormatFlags.Right | TextFormatFlags.RightToLeft), "Arabic text + right-to-left flags active");
            SoundModule.SetLanguage("en");
            Pump(200);
            holder.Controls.Clear();
            panel = SoundModule.GetPanelControl();
            panel.Dock = DockStyle.Fill;
            holder.Controls.Add(panel);
            Check(!L.Arabic && L.T("Equalizer") == "Equalizer", "back to English");

            holder.Hide();
            Pump(200);

            // idle cost of the initialized module (panel hidden, no widget)
            using (Process me = Process.GetCurrentProcess())
            {
                me.Refresh();
                TimeSpan cpu0 = me.TotalProcessorTime;
                var sw = Stopwatch.StartNew();
                Pump(4000);
                me.Refresh();
                double cpu = (me.TotalProcessorTime - cpu0).TotalMilliseconds / sw.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100;
                Info(string.Format(CultureInfo.InvariantCulture, "idle CPU over 4 s (incl. this harness' 15 ms DoEvents loop): {0:0.000}%", cpu));
                Info(string.Format(CultureInfo.InvariantCulture, "working set {0:0.0} MB, private {1:0.0} MB, handles {2}, threads {3}, GDI {4}, USER {5}, priority {6}",
                    me.WorkingSet64 / 1048576.0, me.PrivateMemorySize64 / 1048576.0, me.HandleCount, me.Threads.Count,
                    Native.GetGuiResources(GetCurrentProcess(), 0), Native.GetGuiResources(GetCurrentProcess(), 1), me.PriorityClass));
                Check(me.PriorityClass == ProcessPriorityClass.BelowNormal, "process priority BelowNormal");
            }

            holder.Controls.Clear();
            holder.Dispose();
            SoundModule.Dispose();
            host.Dispose();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Pump(100);
            long gdi1 = Native.GetGuiResources(GetCurrentProcess(), 0), user1 = Native.GetGuiResources(GetCurrentProcess(), 1);
            Info("GDI objects before init " + gdi0 + ", after dispose " + gdi1 + "; USER objects " + user0 + " -> " + user1);
            Check(gdi1 - gdi0 < 40, "GDI objects released after Dispose (delta " + (gdi1 - gdi0) + ")");
            if (File.Exists(ini)) Info("test INI written by the module: " + ini);
            ApoConfig.OverrideConfigDir = null;
        }

        static void SavePanel(Control panel, string name)
        {
            using (var bmp = new Bitmap(panel.Width, panel.Height))
            {
                panel.DrawToBitmap(bmp, new Rectangle(0, 0, panel.Width, panel.Height));
                bmp.Save(Path.Combine(outDir, name), ImageFormat.Png);
            }
        }

        static void SaveOnTaskbarColor(Bitmap b, string file)
        {
            // composite over a dark Windows 11 taskbar colour so the transparent strip is visible in the PNG
            using (var o = new Bitmap(b.Width + 16, b.Height + 16))
            {
                using (Graphics g = Graphics.FromImage(o))
                {
                    g.Clear(Color.FromArgb(28, 28, 28));
                    g.DrawImage(b, 8, 8, b.Width, b.Height);
                }
                o.Save(file, ImageFormat.Png);
            }
        }
    }
}
