// Android screen mirror UI and launcher. scrcpy is bundled as a verified build resource.
// Device discovery is automatic; interactive scrcpy control is limited to the selected phone session.
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Globalization;
using System.Drawing.Drawing2D;

namespace BatteryDock
{
    internal sealed class PhoneMirrorPanel : Form
    {
        const string WindowTitle = "BatteryDock Phone Mirror";
        static PhoneMirrorPanel current;
        readonly Widget owner;
        readonly List<Font> ownedFonts = new List<Font>();
        Bitmap backdrop;
        bool darkTheme;
        ListBox devices;
        Label hint, status;
        Button connect, scan, fullScreen, hidePanel;
        BackgroundWorker worker, scanWorker;
        Process scrcpy, adb;
        Timer windowTimer;
        bool closing;
        bool forceClose;
        bool adbServerStarted;
        string runtimeAdb;
        readonly string adbServerPort;
        bool pairingAvailable;
        int unauthorizedCount;

        sealed class MirrorDevice
        {
            public string Serial;
            public string Name;
            public bool Network;
            public override string ToString()
            {
                string route = Network ? "Wi-Fi / network" : "USB";
                return Name + "  ·  " + route;
            }
        }

        sealed class ScanResult
        {
            public List<MirrorDevice> Devices = new List<MirrorDevice>();
            public bool PairingAvailable;
            public int Unauthorized;
            public string Error;
        }

        sealed class AdbResult
        {
            public int ExitCode;
            public string Output;
        }

        PhoneMirrorPanel(Widget host)
        {
            owner = host;
            darkTheme = UiTheme.BarDark(host.Cfg);
            adbServerPort = (5037 + (Process.GetCurrentProcess().Id % 30000)).ToString(CultureInfo.InvariantCulture);
            Text = "BatteryDock Phone Mirror";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(18, 22, 30);
            Opacity = 1.0;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            ForeColor = Color.WhiteSmoke;
            Font baseFont = new Font("Segoe UI", 9f); Font = baseFont; ownedFonts.Add(baseFont);
            ClientSize = new Size(430, 340);
            BuildControls();
            Shown += delegate { ScanDevices(); };
            FormClosing += OnFormClosing;
            FormClosed += OnClosed;
        }

        public static void ShowPanel(Widget host)
        {
            if (current != null && !current.IsDisposed) { if (!current.Visible) { current.RefreshGlassBackdrop(); current.Show(); } current.Activate(); return; }
            current = new PhoneMirrorPanel(host);
            Rectangle work = Screen.FromControl(host).WorkingArea;
            Rectangle pill = TaskbarRow.PillBounds;
            int x = pill.IsEmpty ? work.Right - current.Width - 12 : Math.Max(work.Left + 6, Math.Min(pill.Left, work.Right - current.Width - 6));
            int y = Math.Max(work.Top + 8, work.Bottom - current.Height - host.Height - 8);
            current.Location = new Point(x, y);
            current.RefreshGlassBackdrop();
            current.Show();
        }

        public static void TogglePanel(Widget host)
        {
            if (current != null && !current.IsDisposed && current.Visible) { current.Hide(); return; }
            ShowPanel(host);
        }

        public static void ClosePanel() { if (current != null && !current.IsDisposed) { current.forceClose = true; current.Close(); } }

        void BuildControls()
        {
            Panel header = new Panel(); header.SetBounds(0, 0, ClientSize.Width, 40); header.BackColor = Color.Transparent; Controls.Add(header);
            Label title = TextLabel(T("Phone screen", "شاشة الموبايل"), 16, 7, 330, 26, true); header.Controls.Add(title);
            hidePanel = new Button(); hidePanel.Text = T("Hide", "إخفاء"); hidePanel.AccessibleName = T("Hide phone mirror panel", "إخفاء لوحة الهاتف"); hidePanel.SetBounds(350, 6, 64, 28); StyleButton(hidePanel, false); hidePanel.Click += delegate { Hide(); }; header.Controls.Add(hidePanel);
            header.MouseDown += DragPanel; title.MouseDown += DragPanel;

            Controls.Add(TextLabel(T("Available phones", "الموبايلات المتاحة"), 16, 46, 260, 24, false));
            scan = new Button(); scan.Text = T("Refresh", "تحديث"); scan.SetBounds(330, 43, 82, 28); StyleButton(scan, false); scan.Click += delegate { ScanDevices(); }; Controls.Add(scan);
            devices = new ListBox(); devices.SetBounds(16, 74, 396, 84); devices.IntegralHeight = false; devices.BorderStyle = BorderStyle.FixedSingle; StyleInput(devices); Controls.Add(devices);
            hint = TextLabel("", 16, 164, 396, 38, false); hint.ForeColor = Color.FromArgb(204, 214, 229); Controls.Add(hint);
            status = TextLabel(T("Searching for phones…", "جاري البحث عن الموبايلات…"), 16, 206, 396, 28, false); status.ForeColor = Color.FromArgb(96, 220, 160); Controls.Add(status);
            connect = new Button(); connect.Text = T("Connect", "اتصال"); connect.SetBounds(16, 244, 92, 34); StyleButton(connect, true); connect.Click += OnConnect; Controls.Add(connect);
            fullScreen = new Button(); fullScreen.Text = T("Full screen", "ملء الشاشة"); fullScreen.SetBounds(116, 244, 118, 34); StyleButton(fullScreen, false); fullScreen.Enabled = false; fullScreen.Click += ToggleMirrorWindowSize; Controls.Add(fullScreen);
            Button receiver = new Button(); receiver.Text = T("Bluetooth audio receiver", "مستقبِل صوت البلوتوث"); receiver.SetBounds(242, 244, 170, 34); StyleButton(receiver, false);
            receiver.Click += delegate { BDSound.SoundModule.ShowPanel("Receiver"); }; Controls.Add(receiver);
            Label foot = TextLabel(T("Hide this panel anytime; the phone window keeps running.", "اخفِ اللوحة في أي وقت، ونافذة الهاتف تفضل شغالة."), 16, 286, 396, 32, false);
            foot.ForeColor = Color.FromArgb(145, 155, 169); Controls.Add(foot);
            hint.Text = T("Connect by USB, or pair Wireless debugging once in Android settings. No address entry needed.", "وصّل USB أو اقترن مرة من إعدادات تصحيح الشبكة في Android. مش محتاج تكتب عنوان.");
        }

        void StyleButton(Button button, bool primary)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = primary ? Color.FromArgb(92, 198, 169) : Color.FromArgb(91, 108, 132);
            button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(44, 104, 93) : Color.FromArgb(52, 65, 84);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(38, 81, 76);
            button.BackColor = primary ? Color.FromArgb(32, 77, 70) : Color.FromArgb(38, 49, 66);
            button.ForeColor = Color.WhiteSmoke;
        }

        void DragPanel(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            ReleaseCapture(); SendMessage(Handle, 0x00A1, new IntPtr(2), IntPtr.Zero);
            RefreshGlassBackdrop();
        }

        void RefreshGlassBackdrop()
        {
            darkTheme = UiTheme.BarDark(owner.Cfg);
            Bitmap next = Glass.CaptureBackdrop(new Rectangle(Location, Size), BDSound.Dpi.Scale, 22, darkTheme, Visible ? Handle : IntPtr.Zero);
            Bitmap old = backdrop; backdrop = next;
            if (old != null) old.Dispose();
            Invalidate(true);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Glass.PaintControlBackdrop(e.Graphics, this, backdrop, this, darkTheme);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (GraphicsPath outline = Art.Round(new RectangleF(0.5f, 0.5f, ClientSize.Width - 1f, ClientSize.Height - 1f), BDSound.Dpi.Scale * 16f))
            using (Pen rim = new Pen(Color.FromArgb(darkTheme ? 82 : 205, 255, 255, 255), Math.Max(1f, BDSound.Dpi.Scale)))
                e.Graphics.DrawPath(rim, outline);
        }

        void ScanDevices()
        {
            if (closing || (scanWorker != null && scanWorker.IsBusy) || (worker != null && worker.IsBusy)) return;
            scan.Enabled = false; connect.Enabled = false; status.Text = T("Searching for phones…", "جاري البحث عن الموبايلات…");
            scanWorker = new BackgroundWorker();
            scanWorker.DoWork += delegate(object sender, DoWorkEventArgs e)
            {
                ScanResult result = new ScanResult();
                try
                {
                    string dir = EnsureTools();
                    runtimeAdb = Path.Combine(dir, "adb.exe");
                    AdbResult listed = RunAdbCapture(runtimeAdb, "devices -l", 10000);
                    if (listed.ExitCode != 0) throw new InvalidOperationException("ADB discovery failed.");
                    ParseDevices(listed.Output, result);
                    AdbResult mdns = RunAdbCapture(runtimeAdb, "mdns services", 10000);
                    if (mdns.ExitCode == 0) ParseMdns(mdns.Output, result);
                    if (result.Devices.Count > 0)
                    {
                        AdbResult refreshed = RunAdbCapture(runtimeAdb, "devices -l", 10000);
                        if (refreshed.ExitCode == 0) { result.Devices.Clear(); result.Unauthorized = 0; ParseDevices(refreshed.Output, result); }
                    }
                }
                catch { result.Error = T("Could not scan for phones. Try Refresh.", "تعذر البحث عن الموبايل. جرّب تحديث."); }
                finally { StopAdbServer(); }
                e.Result = result;
            };
            scanWorker.RunWorkerCompleted += delegate(object sender, RunWorkerCompletedEventArgs e)
            {
                if (!closing && !IsDisposed)
                {
                    devices.Items.Clear();
                    ScanResult result = e.Error == null ? e.Result as ScanResult : null;
                    pairingAvailable = result != null && result.PairingAvailable;
                    unauthorizedCount = result == null ? 0 : result.Unauthorized;
                    if (result != null) foreach (MirrorDevice device in result.Devices) devices.Items.Add(device);
                    if (devices.Items.Count > 0) devices.SelectedIndex = 0;
                    if (result == null || result.Error != null) status.Text = result == null ? T("Phone scan failed. Try Refresh.", "فشل البحث عن الموبايل. جرّب تحديث.") : result.Error;
                    else if (devices.Items.Count > 0) status.Text = T("Found " + devices.Items.Count + " phone(s). Select one and connect.", "تم العثور على " + devices.Items.Count + " موبايل. اختار واحد واضغط اتصال.");
                    else if (unauthorizedCount > 0) status.Text = T("Unlock the phone and allow the USB debugging prompt, then Refresh.", "افتح الموبايل ووافق على رسالة تصحيح USB، وبعدها حدّث.");
                    else if (pairingAvailable) status.Text = T("Wireless debugging is available; pair once in Android settings, then Refresh.", "تصحيح الشبكة متاح؛ اقترن مرة من إعدادات Android وبعدها حدّث.");
                    else status.Text = T("No phone found. Connect USB or enable paired Wireless debugging, then Refresh.", "مش لاقي موبايل. وصّل USB أو فعّل تصحيح الشبكة المقترن وبعدها حدّث.");
                    scan.Enabled = true; connect.Enabled = true;
                }
                if (scanWorker != null) { scanWorker.Dispose(); scanWorker = null; }
            };
            scanWorker.RunWorkerAsync();
        }

        static void ParseDevices(string output, ScanResult result)
        {
            if (output == null) return;
            string[] lines = output.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;
                string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                bool network = parts[0].IndexOf(':') >= 0;
                if (parts[1] == "unauthorized" || parts[1] == "offline") { result.Unauthorized++; continue; }
                if (parts[1] != "device") continue;
                string name = "Android phone";
                for (int j = 2; j < parts.Length; j++) if (parts[j].StartsWith("model:", StringComparison.Ordinal)) { name = parts[j].Substring(6).Replace('_', ' '); break; }
                result.Devices.Add(new MirrorDevice { Serial = parts[0], Name = name, Network = network });
            }
        }

        void ParseMdns(string output, ScanResult result)
        {
            if (output == null) return;
            string[] lines = output.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.IndexOf("_adb-tls-pairing._tcp", StringComparison.OrdinalIgnoreCase) >= 0) result.PairingAvailable = true;
                if (line.IndexOf("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase) < 0) continue;
                string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                for (int j = parts.Length - 1; j >= 0; j--)
                {
                    string endpoint = parts[j].TrimEnd('.', ',');
                    int colon = endpoint.LastIndexOf(':');
                    if (colon <= 0 || colon == endpoint.Length - 1) continue;
                    string ip = endpoint.Substring(0, colon), port = endpoint.Substring(colon + 1);
                    if (!ValidEndpoint(ip, port)) continue;
                    AdbResult connected = RunAdbCapture(runtimeAdb, "connect " + Quote(endpoint), 10000);
                    if (connected.ExitCode == 0 && (connected.Output.IndexOf("connected to", StringComparison.OrdinalIgnoreCase) >= 0 || connected.Output.IndexOf("already connected", StringComparison.OrdinalIgnoreCase) >= 0)) break;
                }
            }
        }

        void OnConnect(object sender, EventArgs e)
        {
            if (worker != null && worker.IsBusy) return;
            if (scrcpy != null && !scrcpy.HasExited) { StopMirror(); return; }
            MirrorDevice selected = devices.SelectedItem as MirrorDevice;
            if (selected == null) { status.Text = T("Connect or pair a phone, then Refresh.", "وصّل أو اقترن بالموبايل وبعدها حدّث."); return; }
            connect.Enabled = false; scan.Enabled = false; status.Text = T("Starting screen mirror…", "جاري تشغيل عرض الشاشة…");
            worker = new BackgroundWorker();
            worker.DoWork += delegate(object s, DoWorkEventArgs a)
            {
                try
                {
                    string dir = EnsureTools();
                    string adbPath = Path.Combine(dir, "adb.exe"), scrcpyPath = Path.Combine(dir, "scrcpy.exe");
                    runtimeAdb = adbPath;
                    string serial = selected.Serial;
                    if (selected.Network)
                    {
                        AdbResult connected = RunAdbCapture(adbPath, "connect " + Quote(serial), 15000);
                        if (connected.ExitCode != 0 || (connected.Output.IndexOf("connected to", StringComparison.OrdinalIgnoreCase) < 0 && connected.Output.IndexOf("already connected", StringComparison.OrdinalIgnoreCase) < 0))
                        { a.Result = T("Could not reconnect to the paired phone. Check that it is on the same network.", "مش قادر أعيد الاتصال بالموبايل المقترن. اتأكد إنه على نفس الشبكة."); return; }
                    }
                    lock (this) { if (closing) return; adbServerStarted = true; }
                    ProcessStartInfo psi = new ProcessStartInfo(); psi.FileName = scrcpyPath; psi.WorkingDirectory = dir; psi.UseShellExecute = false;
                    psi.CreateNoWindow = true; psi.WindowStyle = ProcessWindowStyle.Normal;
                    psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                    psi.EnvironmentVariables["ADB_SERVER_PORT"] = adbServerPort;
                    int windowWidth = 420, windowHeight = 840;
                    try
                    {
                        Rectangle work = Screen.PrimaryScreen.WorkingArea;
                        windowHeight = Math.Max(240, Math.Min(900, work.Height - 80));
                        windowWidth = Math.Max(200, Math.Min(500, work.Width - 40));
                        if (windowHeight * 0.48 > windowWidth) windowHeight = (int)(windowWidth / 0.48);
                        else windowWidth = (int)(windowHeight * 0.48);
                    }
                    catch { }
                    psi.Arguments = "--serial=" + Quote(serial) + " --no-audio --render-fit=letterbox --background-color=#000000 --window-title=" + Quote(WindowTitle) + " --window-width=" + windowWidth.ToString(CultureInfo.InvariantCulture) + " --window-height=" + windowHeight.ToString(CultureInfo.InvariantCulture);
                    Process p = Process.Start(psi);
                    p.OutputDataReceived += delegate { };
                    p.ErrorDataReceived += delegate { };
                    p.BeginOutputReadLine(); p.BeginErrorReadLine();
                    lock (this) { if (closing) { try { p.Kill(); } catch { } } else scrcpy = p; }
                    p.EnableRaisingEvents = true;
                    p.Exited += delegate
                    {
                        try { BeginInvoke((MethodInvoker)delegate
                        {
                            if (scrcpy == p) { scrcpy = null; p.Dispose(); StopWindowTimer(); StopAdbServer(); fullScreen.Enabled = false; fullScreen.Text = T("Full screen", "ملء الشاشة"); connect.Text = T("Connect", "اتصال"); status.Text = T("Mirror closed.", "اتقفل العرض."); }
                        }); } catch { }
                    };
                    a.Result = p;
                }
                catch (Exception)
                {
                    Process failed = null; lock (this) { failed = scrcpy; scrcpy = null; }
                    if (failed != null) { try { if (!failed.HasExited) failed.Kill(); } catch { } failed.Dispose(); }
                    a.Result = T("Could not start the mirror. Approve the phone prompt and retry.", "ماقدرتش أشغل العرض. وافق على رسالة الموبايل وحاول تاني.");
                }
            };
            worker.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs a)
            {
                if (closing || IsDisposed) { if (worker != null) { worker.Dispose(); worker = null; } return; }
                connect.Enabled = true; scan.Enabled = true;
                if (a.Error != null) status.Text = T("Could not start the mirror.", "ماقدرتش أشغل العرض.");
                else if (a.Result is string) { StopAdbServer(); status.Text = (string)a.Result; }
                else if (a.Result is Process)
                {
                    bool live = false; try { live = !((Process)a.Result).HasExited; } catch { }
                    if (live) { status.Text = T("Opening mirror window…", "جاري فتح نافذة العرض…"); connect.Text = T("Disconnect", "فصل"); StartWindowReadyTimer(); }
                    else { status.Text = T("Mirror closed.", "اتقفل العرض."); connect.Text = T("Connect", "اتصال"); }
                }
                if (worker != null) { worker.Dispose(); worker = null; }
            };
            worker.RunWorkerAsync();
        }

        AdbResult RunAdbCapture(string exe, string args, int timeout)
        {
            Process p = new Process(); p.StartInfo.FileName = exe; p.StartInfo.Arguments = args; p.StartInfo.UseShellExecute = false; p.StartInfo.CreateNoWindow = true;
            p.StartInfo.RedirectStandardOutput = true; p.StartInfo.RedirectStandardError = true;
            p.StartInfo.EnvironmentVariables["ADB_SERVER_PORT"] = adbServerPort;
            StringBuilder output = new StringBuilder();
            p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
            lock (this) { if (closing) { p.Dispose(); return new AdbResult { ExitCode = -1, Output = "" }; } adb = p; }
            try
            {
                if (!p.Start()) return new AdbResult { ExitCode = -1, Output = "" };
                bool stopNow; lock (this) { adbServerStarted = true; stopNow = closing; }
                if (stopNow) { try { p.Kill(); } catch { } return new AdbResult { ExitCode = -1, Output = "" }; }
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                if (!p.WaitForExit(timeout)) { try { p.Kill(); } catch { } return new AdbResult { ExitCode = -1, Output = "" }; }
                p.WaitForExit(); string result; lock (output) result = output.ToString();
                return new AdbResult { ExitCode = p.ExitCode, Output = result };
            }
            finally { lock (this) { if (adb == p) adb = null; } p.Dispose(); }
        }

        void StartWindowReadyTimer()
        {
            StopWindowTimer();
            int attempts = 0;
            windowTimer = new Timer(); windowTimer.Interval = 120;
            windowTimer.Tick += delegate
            {
                attempts++;
                if (scrcpy == null || scrcpy.HasExited)
                {
                    StopWindowTimer(); fullScreen.Enabled = false;
                    status.Text = T("Mirror closed.", "اتقفل العرض."); connect.Text = T("Connect", "اتصال"); return;
                }
            if (GetMirrorWindow() != IntPtr.Zero)
                {
                    StopWindowTimer(); fullScreen.Enabled = true; fullScreen.Text = IsZoomed(GetMirrorWindow()) ? T("Restore", "استعادة") : T("Full screen", "ملء الشاشة");
                    status.Text = T("Connected · mouse and keyboard are ready", "متصل · الماوس والكيبورد جاهزين"); return;
                }
                if (attempts >= 80)
                {
                    StopWindowTimer();
                    status.Text = T("Mirror is running, but its window did not appear. Try Disconnect, then Connect.", "العرض شغال لكن نافذته ما ظهرتش. اضغط فصل وبعدها اتصال.");
                }
            };
            windowTimer.Start();
        }

        IntPtr GetMirrorWindow()
        {
            try { if (scrcpy == null || scrcpy.HasExited) return IntPtr.Zero; scrcpy.Refresh(); return scrcpy.MainWindowHandle; }
            catch { return IntPtr.Zero; }
        }

        void ToggleMirrorWindowSize(object sender, EventArgs e)
        {
            IntPtr h = GetMirrorWindow();
            if (h == IntPtr.Zero) { status.Text = T("Mirror window is not ready yet.", "نافذة العرض لسه ما جهزتش."); return; }
            bool maximize = !IsZoomed(h);
            ShowWindow(h, maximize ? 3 : 9);
            SetForegroundWindow(h);
            fullScreen.Text = maximize ? T("Restore", "استعادة") : T("Full screen", "ملء الشاشة");
        }

        void StopMirror()
        {
            StopWindowTimer();
            Process p = scrcpy; scrcpy = null;
            fullScreen.Enabled = false; fullScreen.Text = T("Full screen", "ملء الشاشة");
            if (p != null) { try { if (!p.HasExited) p.Kill(); } catch { } p.Dispose(); }
            StopAdbServer();
            connect.Text = T("Connect", "اتصال"); status.Text = T("Disconnected", "تم الفصل");
        }

        void StopAdbServer()
        {
            string exe;
            lock (this)
            {
                if (!adbServerStarted || string.IsNullOrEmpty(runtimeAdb)) return;
                adbServerStarted = false; exe = runtimeAdb;
            }
            Process p = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(); psi.FileName = exe; psi.Arguments = "kill-server";
                psi.WorkingDirectory = Path.GetDirectoryName(exe); psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.EnvironmentVariables["ADB_SERVER_PORT"] = adbServerPort;
                p = Process.Start(psi);
                if (p != null && !p.WaitForExit(2500)) { try { p.Kill(); } catch { } }
            }
            catch { }
            finally { if (p != null) p.Dispose(); }
        }

        void StopWindowTimer()
        {
            if (windowTimer != null) { windowTimer.Stop(); windowTimer.Dispose(); windowTimer = null; }
        }

        string EnsureTools()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BatteryDock", "PhoneMirror", "scrcpy-v5.1");
            string dir = Path.Combine(root, "scrcpy-win64-v5.1");
            if (File.Exists(Path.Combine(dir, "scrcpy.exe")) && File.Exists(Path.Combine(dir, "adb.exe"))) return dir;
            Directory.CreateDirectory(root);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            using (Stream zipStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BatteryDock.scrcpy.zip"))
            {
                if (zipStream == null) throw new InvalidOperationException("The bundled mirror package is missing.");
                string temp = Path.Combine(root, "extract-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
                try
                {
                    using (ZipArchive archive = new ZipArchive(zipStream, ZipArchiveMode.Read))
                    {
                        foreach (ZipArchiveEntry entry in archive.Entries)
                        {
                            string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                            if (relative.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)) continue;
                            string name = Path.GetFileName(relative);
                            if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".vbs", StringComparison.OrdinalIgnoreCase)) continue;
                            string target = Path.GetFullPath(Path.Combine(temp, relative));
                            if (!target.StartsWith(Path.GetFullPath(temp) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Invalid package path.");
                            Directory.CreateDirectory(Path.GetDirectoryName(target));
                            using (Stream input = entry.Open()) using (FileStream output = File.Create(target)) input.CopyTo(output);
                        }
                    }
                    Directory.Move(Path.Combine(temp, "scrcpy-win64-v5.1"), dir);
                }
                finally { try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { } }
            }
            if (!File.Exists(Path.Combine(dir, "scrcpy.exe")) || !File.Exists(Path.Combine(dir, "adb.exe"))) throw new InvalidDataException("Mirror package is incomplete.");
            return dir;
        }

        static bool ValidEndpoint(string ip, string port)
        {
            IPAddress parsed; if (!IPAddress.TryParse(ip, out parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || !string.Equals(parsed.ToString(), ip, StringComparison.Ordinal) || !ValidPort(port)) return false;
            byte[] b = parsed.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }
        static bool ValidPort(string value) { int n; return int.TryParse(value, out n) && n > 0 && n <= 65535; }
        static string Quote(string s) { return "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""; }
        Label TextLabel(string s, int x, int y, int w, int h, bool bold)
        {
            Label l = new Label(); l.Text = s; l.SetBounds(x, y, w, h);
            if (bold) { Font f = new Font(Font, FontStyle.Bold); ownedFonts.Add(f); l.Font = f; }
            else l.Font = Font;
            l.RightToLeft = Lang.Arabic ? RightToLeft.Yes : RightToLeft.No;
            l.TextAlign = Lang.Arabic ? ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft; return l;
        }
        void StyleInput(Control c) { c.BackColor = Color.FromArgb(39, 42, 49); c.ForeColor = Color.WhiteSmoke; }
        string T(string en, string ar) { return Lang.Arabic ? ar : en; }
        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!forceClose) { e.Cancel = true; Hide(); }
        }
        void OnClosed(object sender, FormClosedEventArgs e)
        {
            closing = true;
            lock (this) { if (adb != null) try { if (!adb.HasExited) adb.Kill(); } catch { } }
            StopMirror(); if (worker != null && !worker.IsBusy) { worker.Dispose(); worker = null; }
            if (scanWorker != null && !scanWorker.IsBusy) { scanWorker.Dispose(); scanWorker = null; }
            if (current == this) current = null;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
                foreach (Font f in ownedFonts) f.Dispose(); ownedFonts.Clear();
            }
        }

        protected override CreateParams CreateParams
        {
            get { CreateParams cp = base.CreateParams; cp.ClassStyle |= 0x00020000; return cp; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int preference = 2; DwmSetWindowAttribute(Handle, 33, ref preference, Marshal.SizeOf(typeof(int))); } catch { }
        }

        [DllImport("dwmapi.dll", PreserveSig = true)] static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);
        [DllImport("user32.dll", SetLastError = true)] static extern bool ReleaseCapture();
        [DllImport("user32.dll", EntryPoint = "SendMessageW", SetLastError = true)] static extern IntPtr SendMessage(IntPtr hWnd, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)] static extern bool ShowWindow(IntPtr hWnd, int command);
        [DllImport("user32.dll", SetLastError = true)] static extern bool IsZoomed(IntPtr hWnd);
        [DllImport("user32.dll", SetLastError = true)] static extern bool SetForegroundWindow(IntPtr hWnd);
    }
}
