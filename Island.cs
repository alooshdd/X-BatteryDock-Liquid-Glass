// Island.cs - a small black tab hanging from the top centre of the primary screen. Hovering it grows it
// into a panel with the current media (art, title, artist, previous / play-pause / next, from the sound
// module's MediaHub), the month with this week's days (today highlighted) and the battery levels of the
// devices the pill shows. It shrinks back when the mouse leaves.
// Compiled only in the combined build (build.bat adds it next to SoundModule.cs); BatteryDock.cs finds it by
// reflection (ITaskbarRowModule) and shows its switch only when TaskbarRow.IslandApply is set.
// Cost: no timer runs while the tab is collapsed and idle; the timer runs only while the cursor rests on the
// tab, during the expand / collapse animation and while the panel is open. Per-pixel-alpha layered window,
// never activated, not in Alt+Tab, hidden with the row in fullscreen games, follows DPI / display changes.
// No webcam, no calendar account: the date area is computed locally.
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
using System.Windows.Forms;
using Microsoft.Win32;

namespace BatteryDock
{
    internal sealed class Island : ITaskbarRowModule
    {
        // Logical sizes (96 DPI). Collapsed tab, expanded panel, concave "shoulders" where it meets the edge.
        const float CW = 150, CH = 12, CE = 6;
        const float EW = 500, EH = 158, EE = 10, ER = 26;
        const int OpenMs = 220, CloseMs = 190, LeaveGraceMs = 220;

        /// <summary>What one frame shows (live data or the preview's sample data).</summary>
        internal sealed class View
        {
            public bool HasMedia, Playing, CanPrev = true, CanNext = true;
            public string Title = "", Artist = "";
            public Bitmap Art;
            public List<Dev> Devs = new List<Dev>();
            public Settings S;
            public DateTime Today = DateTime.Today;
        }

        sealed class Win : Form
        {
            readonly Island owner;
            public Win(Island o)
            {
                owner = o;
                FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
                Text = "";
            }
            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                    return cp;
                }
            }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0021) { m.Result = new IntPtr(3); return; } // WM_MOUSEACTIVATE -> MA_NOACTIVATE
                if (m.Msg == 0x02E0) { owner.Relocate(); m.Result = IntPtr.Zero; return; } // WM_DPICHANGED: we place ourselves
                base.WndProc(ref m);
            }
            protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); owner.OnMove(e.Location); }
            protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (e.Button == MouseButtons.Left) owner.OnClick(e.Location); }
        }

        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Native.POINT pt, uint flags);
        [DllImport("dwmapi.dll")] static extern int DwmFlush();

        Win win;
        readonly LayeredSurface surface = new LayeredSurface();
        readonly Timer timer = new Timer();
        BDSound.MediaHub hub;
        bool shown, lastPlaying, disposed;
        int state;              // 0 collapsed, 1 opening, 2 open, 3 closing
        float t;                // expansion progress 0..1 (linear in time)
        float tFrom;
        long animStartTicks;
        DateTime leaveSince;
        bool leaving;
        int hover = -1;         // 0 previous, 1 play/pause, 2 next
        float scale = 1f;
        Rectangle screen;
        Point origin;
        Bitmap backdrop, backdropSource;
        int backdropBlur = -1;

        public Island()
        {
            if (!(TaskbarRow.HostForm is Widget)) return;
            timer.Tick += delegate { Tick(); };
            TaskbarRow.IslandApply = Apply;
            TaskbarRow.LanguageChanged += OnLanguage;
            SystemEvents.DisplaySettingsChanged += OnDisplay;
        }

        Widget Host { get { return TaskbarRow.HostForm as Widget; } }
        bool Wanted
        {
            get { Widget w = Host; return !disposed && w != null && !w.IsDisposed && w.Cfg.Island && !TaskbarRow.FullscreenActive; }
        }

        // ---- ITaskbarRowModule: no slot in the taskbar row; the host's show/hide carries the fullscreen rule ----
        public int MeasureWidth(int rowHeight, float scale) { return 0; }
        public void Place(Rectangle slot, bool darkTaskbar, float scale) { }
        public void SetVisible(bool visible) { Apply(); } // the row calls this with false for a 0-wide module; decide from the rules
        public void BringToFront()
        {
            if (shown && win != null && win.IsHandleCreated)
                Native.SetWindowPos(win.Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }
        public void Shutdown()
        {
            if (disposed) return;
            disposed = true;
            timer.Stop(); timer.Dispose();
            TaskbarRow.LanguageChanged -= OnLanguage;
            SystemEvents.DisplaySettingsChanged -= OnDisplay;
            if (hub != null) hub.Changed -= OnMedia;
            if (TaskbarRow.IslandApply == (Action)Apply) TaskbarRow.IslandApply = null;
            if (win != null) { win.Dispose(); win = null; }
            surface.Dispose();
            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            if (backdropSource != null) { backdropSource.Dispose(); backdropSource = null; }
        }

        void OnLanguage(object sender, EventArgs e) { if (state != 0) Render(); }
        void OnDisplay(object sender, EventArgs e)
        {
            Widget w = Host;
            if (w != null && w.IsHandleCreated && !w.IsDisposed) w.BeginInvoke((Action)Relocate);
        }

        /// <summary>Shows or hides the tab from the switch and the fullscreen rule (UI thread).</summary>
        void Apply()
        {
            if (disposed) return;
            EnsureHub();
            if (!Wanted)
            {
                timer.Stop(); leaving = false; state = 0; t = 0; hover = -1;
                if (win != null && shown) win.Hide();
                shown = false;
                surface.Free();
                if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
                if (backdropSource != null) { backdropSource.Dispose(); backdropSource = null; }
                backdropBlur = -1;
                return;
            }
            if (win == null) win = new Win(this);
            if (!shown)
            {
                Relocate();
                win.Show(); // ShowWithoutActivation: SW_SHOWNOACTIVATE
                shown = true;
            }
            else
            {
                if (state != 0 && backdropSource != null && backdropBlur != Host.Cfg.IslandBlur) BuildBackdrop();
                Render();
            }
            BringToFront();
        }

        void EnsureHub()
        {
            if (hub != null) return;
            if (!BDSound.SoundModule.IsInitialized || BDSound.SoundModule.Media == null) return;
            hub = BDSound.SoundModule.Media;
            hub.Changed += OnMedia;
        }

        void OnMedia(object sender, EventArgs e)
        {
            if (!shown) return;
            BDSound.MediaItem it = hub.Current;
            bool playing = it != null && it.IsPlaying;
            if (state != 0 || playing != lastPlaying) Render(); // collapsed: redraw only for the "playing" marks
        }

        /// <summary>Primary screen bounds and DPI changed (or first show): recompute and redraw.</summary>
        void Relocate()
        {
            if (disposed || win == null) return;
            screen = Screen.PrimaryScreen.Bounds;
            scale = Taskbar.Scale(MonitorFromPoint(new Native.POINT(screen.Left + screen.Width / 2, screen.Top), 1));
            if (scale <= 0) scale = 1f;
            if (state != 0) CaptureBackdrop();
            Render();
        }

        // ---- interaction ----
        Rectangle PanelScreenRect(float k, float inflate)
        {
            float w = Lerp(CW, EW, k) * scale, h = Lerp(CH, EH, k) * scale;
            int x = (int)Math.Floor(screen.Left + screen.Width / 2f - w / 2 - inflate * scale);
            return new Rectangle(x, screen.Top, (int)Math.Ceiling(w + 2 * inflate * scale), (int)Math.Ceiling(h + inflate * scale));
        }

        void OnMove(Point client)
        {
            if (!shown) return;
            if (state == 0)
            {
                Begin(true);
                return;
            }
            if (state == 3) { Begin(true); return; } // came back while it was closing
            if (state == 2)
            {
                int h = HitButton(client);
                if (h != hover) { hover = h; Render(); }
            }
        }

        void OnClick(Point client)
        {
            if ((state != 1 && state != 2) || (state == 1 && t < 0.18f) || hub == null) return;
            int b = HitButton(client);
            BDSound.MediaItem it = hub.Current;
            if (b < 0 || it == null) return;
            if (b == 0) hub.Previous(it);
            else if (b == 1) hub.PlayPause(it);
            else hub.Next(it);
        }

        int HitButton(Point client)
        {
            for (int i = 0; i < 3; i++)
            {
                RectangleF r = ButtonRect(i, 3 * EE * scale, scale, Lang.Rtl);
                r.Inflate(3 * scale, 3 * scale);
                if (r.Contains(client)) return i;
            }
            return -1;
        }

        void Tick()
        {
            if (!Wanted) { Apply(); return; }
            DateTime now = DateTime.Now;
            Point cur = Control.MousePosition;
            if (state == 0) { timer.Stop(); return; }
            bool inside = PanelScreenRect(Ease(t), 4).Contains(cur);
            if (inside) leaving = false;
            else if (!leaving) { leaving = true; leaveSince = now; }
            if (state == 1 || state == 3)
            {
                double ms = (Stopwatch.GetTimestamp() - animStartTicks) * 1000.0 / Stopwatch.Frequency;
                t = state == 1 ? Math.Min(1f, tFrom + (float)(ms / OpenMs)) : Math.Max(0f, tFrom - (float)(ms / CloseMs));
                if (state == 1 && t >= 1f) { state = 2; timer.Interval = 100; }
                else if (state == 3 && t <= 0f)
                {
                    state = 0; timer.Stop(); hover = -1;
                    if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
                    if (backdropSource != null) { backdropSource.Dispose(); backdropSource = null; }
                    backdropBlur = -1;
                    Render(); // back to the small surface (Ensure re-allocates it at the tab's size)
                    return;
                }
                Render();
            }
            if (state != 3 && leaving && (now - leaveSince).TotalMilliseconds >= LeaveGraceMs) Begin(false);
        }

        void Begin(bool open)
        {
            if (open) CaptureBackdrop();
            tFrom = t; animStartTicks = Stopwatch.GetTimestamp(); leaving = false;
            state = open ? 1 : 3;
            if (!open) hover = -1;
            timer.Interval = 16;
            timer.Start();
            Render();
        }

        // ---- drawing ----
        void CaptureBackdrop()
        {
            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            if (backdropSource != null) { backdropSource.Dispose(); backdropSource = null; }
            backdropBlur = -1;
            if (win == null || !win.IsHandleCreated || screen.Width <= 0 || screen.Height <= 0) return;
            int w = (int)Math.Ceiling((EW + 6 * EE) * scale);
            int h = (int)Math.Ceiling(EH * 1.04f * scale);
            int x = screen.Left + (screen.Width - w) / 2;
            int y = screen.Top;
            Bitmap sample = null;
            try
            {
                Native.ShowWindow(win.Handle, 0); // Keep the existing frame out of its own captured backdrop.
                DwmFlush();
                sample = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(sample))
                    g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
                backdropSource = sample;
                sample = null;
                BuildBackdrop();
            }
            catch (Exception) { }
            finally
            {
                if (sample != null) sample.Dispose();
                Native.ShowWindow(win.Handle, 4); // SW_SHOWNOACTIVATE: put the window back after the capture
            }
        }

        void BuildBackdrop()
        {
            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            backdropBlur = Host.Cfg.IslandBlur;
            if (backdropSource == null) return;
            backdrop = backdropSource.Clone(new Rectangle(0, 0, backdropSource.Width, backdropSource.Height), PixelFormat.Format32bppArgb);
            int radius = (int)Math.Round(backdropBlur * scale);
            if (radius > 0) Blur(backdrop, radius, 2);
        }

        static void Blur(Bitmap bitmap, int radius, int passes)
        {
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int width = bitmap.Width, height = bitmap.Height, stride = data.Stride;
                int length = stride * height;
                byte[] pixels = new byte[length], temp = new byte[length];
                Marshal.Copy(data.Scan0, pixels, 0, length);
                for (int pass = 0; pass < passes; pass++)
                {
                    BlurLine(pixels, temp, width, height, stride, radius, true);
                    BlurLine(temp, pixels, width, height, stride, radius, false);
                }
                Marshal.Copy(pixels, 0, data.Scan0, length);
            }
            finally { bitmap.UnlockBits(data); }
        }

        static void BlurLine(byte[] src, byte[] dst, int width, int height, int stride, int radius, bool horizontal)
        {
            int lines = horizontal ? height : width;
            int length = horizontal ? width : height;
            int divisor = radius * 2 + 1;
            for (int line = 0; line < lines; line++)
            {
                int s0 = 0, s1 = 0, s2 = 0, s3 = 0;
                for (int k = -radius; k <= radius; k++)
                {
                    int pos = Math.Max(0, Math.Min(length - 1, k));
                    int index = horizontal ? line * stride + pos * 4 : pos * stride + line * 4;
                    s0 += src[index]; s1 += src[index + 1]; s2 += src[index + 2]; s3 += src[index + 3];
                }
                for (int pos = 0; pos < length; pos++)
                {
                    int index = horizontal ? line * stride + pos * 4 : pos * stride + line * 4;
                    dst[index] = (byte)(s0 / divisor); dst[index + 1] = (byte)(s1 / divisor);
                    dst[index + 2] = (byte)(s2 / divisor); dst[index + 3] = (byte)(s3 / divisor);
                    int remove = Math.Max(0, Math.Min(length - 1, pos - radius));
                    int add = Math.Max(0, Math.Min(length - 1, pos + radius + 1));
                    int ri = horizontal ? line * stride + remove * 4 : remove * stride + line * 4;
                    int ai = horizontal ? line * stride + add * 4 : add * stride + line * 4;
                    s0 += src[ai] - src[ri]; s1 += src[ai + 1] - src[ri + 1];
                    s2 += src[ai + 2] - src[ri + 2]; s3 += src[ai + 3] - src[ri + 3];
                }
            }
        }

        View LiveView()
        {
            var v = new View();
            Widget w = Host;
            v.S = w.Cfg;
            v.Devs = w.ShownDevices();
            v.Today = DateTime.Today;
            BDSound.MediaItem it = hub == null ? null : hub.Current;
            if (it != null && (it.Title.Length > 0 || it.Artist.Length > 0))
            {
                v.HasMedia = true; v.Title = it.Title; v.Artist = it.Artist; v.Art = it.Art; v.Playing = it.IsPlaying;
                v.CanPrev = it.CanPrev; v.CanNext = it.CanNext;
            }
            else if (it != null) v.Playing = it.IsPlaying;
            return v;
        }

        void Render()
        {
            if (disposed || win == null || Host == null) return;
            View v = LiveView();
            lastPlaying = v.Playing;
            bool full = state != 0;
            int bw = (int)Math.Ceiling((full ? EW + 6 * EE : CW + 2 * CE) * scale);
            int bh = (int)Math.Ceiling((full ? EH * 1.04f : CH) * scale);
            if (!surface.Ensure(bw, bh)) return;
            using (Graphics g = Graphics.FromImage(surface.Bitmap))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.Clear(Color.Transparent);
                g.CompositingMode = CompositingMode.SourceOver;
                Draw(g, bw, scale, Ease(t), v, hover, backdrop, v.S.IslandOpacity);
            }
            origin = new Point(screen.Left + (screen.Width - bw) / 2, screen.Top);
            surface.Push(win.Handle, origin.X, origin.Y, 255);
        }

        static float Lerp(float a, float b, float k) { return a + (b - a) * k; }
        static float Ease(float x)
        {
            x = Math.Max(0f, Math.Min(1f, x));
            return x * x * (3f - 2f * x);
        }
        static Color A(Color c, float a) { return Color.FromArgb(Math.Max(0, Math.Min(255, (int)(c.A * a))), c.R, c.G, c.B); }

        static GraphicsPath Shape(float left, float w, float h, float r, float e)
        {
            float right = left + w;
            r = Math.Min(r, Math.Min(w / 2, h - e));
            if (r < 0.5f) r = 0.5f;
            var p = new GraphicsPath();
            p.AddArc(left - 2 * e, -e, 2 * e, 2 * e, 270, 90);       // left shoulder: concave flare into the top edge
            p.AddArc(left, h - 2 * r, 2 * r, 2 * r, 180, -90);       // bottom left
            p.AddArc(right - 2 * r, h - 2 * r, 2 * r, 2 * r, 90, -90); // bottom right
            p.AddArc(right, -e, 2 * e, 2 * e, 180, 90);              // right shoulder
            p.CloseFigure();
            return p;
        }

        /// <summary>Draws one frame: k = eased expansion (0 collapsed .. 1 open).</summary>
        internal static void Draw(Graphics g, int bw, float s, float k, View v, int hover, Bitmap backdrop = null, int glassOpacity = 50)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float w = Lerp(CW, EW, k) * s, h = Lerp(CH, EH, k) * s, r = Lerp(CH / 2, ER, k) * s, e = Lerp(CE, EE, k) * s;
            float left = bw / 2f - w / 2;
            using (GraphicsPath path = Shape(left, w, h, r, e))
            {
                if (backdrop != null)
                {
                    GraphicsState bgState = g.Save();
                    g.SetClip(path, CombineMode.Intersect);
                    g.DrawImage(backdrop, new Rectangle(0, 0, bw, (int)Math.Ceiling(EH * 1.04f * s)));
                    g.Restore(bgState);
                }
                int glassAlpha = backdrop == null ? 255 : Math.Min(255, Math.Max(0, glassOpacity) * 270 / 100);
                using (var tint = new SolidBrush(Color.FromArgb(glassAlpha, 8, 9, 13)))
                    g.FillPath(tint, path);
                if (backdrop != null)
                {
                    using (var edge = new Pen(Color.FromArgb(62, 255, 255, 255), Math.Max(1f, 0.75f * s)))
                        g.DrawPath(edge, path);
                }

                float marks = 1 - Math.Min(1f, k / 0.3f);
                if (marks > 0 && v.Playing)
                {
                    // three short level bars at the tab's trailing end while something plays
                    float bx = Lang.Rtl ? left + 12 * s : left + w - 12 * s - 10 * s, by = h - 3 * s;
                    float[] hs = { 4, 7, 5 };
                    using (var b = new SolidBrush(A(v.S.High, marks)))
                        for (int i = 0; i < 3; i++) g.FillRectangle(b, bx + i * 4 * s, by - hs[i] * s, 2 * s, hs[i] * s);
                }

                float alpha = Math.Max(0f, Math.Min(1f, (k - 0.15f) / 0.85f));
                alpha = alpha * alpha * (3f - 2f * alpha);
                if (alpha > 0)
                {
                    GraphicsState gs = g.Save();
                    g.TranslateTransform(0, (1f - alpha) * 7f * s);
                    g.SetClip(path);
                    DrawContent(g, bw / 2f - EW * s / 2, s, alpha, v, hover, backdrop != null);
                    g.Restore(gs);
                }
            }
        }

        // Panel-local logical rect -> bitmap rect (mirrored for Arabic).
        static RectangleF R(float ox, float s, bool rtl, float x, float y, float w, float h)
        {
            if (rtl) x = EW - x - w;
            return new RectangleF(ox + x * s, y * s, w * s, h * s);
        }

        static RectangleF ButtonRect(int i, float ox, float s, bool rtl)
        {
            // media controls keep their left-to-right order in Arabic too (as players do)
            int slot = rtl ? 2 - i : i;
            return R(ox, s, rtl, 104 + slot * 40, 66, 30, 30);
        }

        static void Text(Graphics g, string t, Font f, Color c, RectangleF r, StringAlignment al, bool rtl)
        {
            using (var sf = new StringFormat(StringFormatFlags.NoWrap))
            using (var b = new SolidBrush(c))
            {
                sf.Trimming = StringTrimming.EllipsisCharacter;
                sf.Alignment = al; sf.LineAlignment = StringAlignment.Center;
                if (rtl) sf.FormatFlags |= StringFormatFlags.DirectionRightToLeft;
                g.DrawString(t ?? "", f, b, r, sf);
            }
        }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static CultureInfo DateCulture()
        {
            if (Lang.Arabic) { try { return new CultureInfo("ar-EG"); } catch (Exception) { } }
            return new CultureInfo("en-US");
        }

        static void DrawContent(Graphics g, float ox, float s, float a, View v, int hover, bool hasBackdrop)
        {
            bool rtl = Lang.Rtl;
            Color white = Color.FromArgb(242, 242, 245), grey = Color.FromArgb(150, 150, 158), dim = Color.FromArgb(70, 70, 78);
            using (var fTitle = new Font("Segoe UI", 14 * s, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fSub = new Font("Segoe UI", 12 * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fSmall = new Font("Segoe UI", 10.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fNum = new Font("Segoe UI", 12 * s, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fChip = new Font("Segoe UI", 11 * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var fChipB = new Font("Segoe UI", 11 * s, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                // ---- media: art, title, artist, controls ----
                RectangleF art = R(ox, s, rtl, 18, 20, 74, 74);
                using (GraphicsPath ap = Round(art, 14 * s))
                {
                    if (v.HasMedia && v.Art != null)
                    {
                        GraphicsState st = g.Save();
                        g.SetClip(ap, CombineMode.Intersect);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        using (var ia = new ImageAttributes())
                        {
                            var cm = new ColorMatrix(); cm.Matrix33 = a; ia.SetColorMatrix(cm);
                            float side = Math.Min(v.Art.Width, v.Art.Height);
                            g.DrawImage(v.Art, Rectangle.Round(art), (v.Art.Width - side) / 2, (v.Art.Height - side) / 2, side, side, GraphicsUnit.Pixel, ia);
                        }
                        g.Restore(st);
                    }
                    else
                    {
                        using (var b = new LinearGradientBrush(art, A(Color.FromArgb(46, 46, 54), a), A(Color.FromArgb(26, 26, 31), a), 45f)) g.FillPath(b, ap);
                        // a simple note glyph
                        float cx = art.X + art.Width / 2, cy = art.Y + art.Height / 2;
                        using (var b = new SolidBrush(A(grey, a)))
                        {
                            g.FillEllipse(b, cx - 9 * s, cy + 4 * s, 10 * s, 8 * s);
                            g.FillRectangle(b, cx - 0.5f * s, cy - 13 * s, 2.2f * s, 22 * s);
                            g.FillRectangle(b, cx - 0.5f * s, cy - 13 * s, 9 * s, 3 * s);
                        }
                    }
                }
                string title = v.HasMedia ? v.Title : Lang.T("Nothing playing");
                Text(g, title, fTitle, A(white, a), R(ox, s, rtl, 104, 20, 180, 22), StringAlignment.Near, rtl);
                if (v.HasMedia && v.Artist.Length > 0) Text(g, v.Artist, fSub, A(grey, a), R(ox, s, rtl, 104, 42, 180, 18), StringAlignment.Near, rtl);
                for (int i = 0; i < 3; i++)
                {
                    RectangleF br = ButtonRect(i, ox, s, rtl);
                    bool enabled = v.HasMedia && (i == 1 || (i == 0 ? v.CanPrev : v.CanNext));
                    if (enabled && hover == i) using (var hb = new SolidBrush(A(Color.FromArgb(255, 44, 44, 50), a))) g.FillEllipse(hb, br);
                    DrawGlyph(g, i, br, s, A(enabled ? white : dim, a), v.Playing);
                }

                // ---- date: month and this week ----
                CultureInfo ci = DateCulture();
                DateTime today = v.Today.Date;
                string month = ci.DateTimeFormat.GetMonthName(today.Month) + " " + today.Year.ToString(CultureInfo.InvariantCulture);
                Text(g, month, fNum, A(white, a), R(ox, s, rtl, 318, 18, 164, 22), StringAlignment.Near, rtl);
                DayOfWeek first = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
                DateTime start = today.AddDays(-(((int)today.DayOfWeek - (int)first + 7) % 7));
                float colW = 164f / 7;
                for (int i = 0; i < 7; i++)
                {
                    DateTime d = start.AddDays(i);
                    string dn = ci.DateTimeFormat.GetShortestDayName(d.DayOfWeek);
                    if (!Lang.Arabic && dn.Length > 0) dn = dn.Substring(0, 1);
                    bool isToday = d == today;
                    Text(g, dn, fSmall, A(isToday ? white : grey, a), R(ox, s, rtl, 318 + i * colW, 44, colW, 16), StringAlignment.Center, false);
                    RectangleF num = R(ox, s, rtl, 318 + i * colW + (colW - 24) / 2, 64, 24, 24);
                    if (isToday) using (var b = new SolidBrush(A(white, a))) g.FillEllipse(b, num);
                    Text(g, d.Day.ToString(CultureInfo.InvariantCulture), fNum, A(isToday ? Color.Black : (d.Month == today.Month ? white : grey), a), num, StringAlignment.Center, false);
                }

                // ---- battery chips ----
                int n = Math.Min(4, v.Devs.Count);
                if (n > 0)
                {
                    float gap = 6, cw = (EW - 36 - gap * (n - 1)) / n;
                    bool glyph = n < 4; // four chips: no battery glyph, the name gets the room
                    for (int i = 0; i < n; i++)
                    {
                        Dev d = v.Devs[i];
                        float x = 18 + i * (cw + gap);
                        RectangleF chip = R(ox, s, rtl, x, 110, cw, 30);
                        using (GraphicsPath cp = Round(chip, 15 * s))
                        {
                            if (!hasBackdrop)
                                using (var b = new SolidBrush(A(Color.FromArgb(255, 28, 28, 33), a))) g.FillPath(b, cp);
                            else
                                using (var pen = new Pen(A(Color.FromArgb(40, 255, 255, 255), a), Math.Max(1f, 0.65f * s))) g.DrawPath(pen, cp);
                        }
                        Color lc = d.Level < 0 ? grey : d.Level <= v.S.Threshold ? v.S.Low : d.Level < v.S.MediumBelow ? v.S.Med : v.S.High;
                        if (!d.Connected || d.Asleep || d.Stale) lc = Palette.Mix(lc, Color.FromArgb(28, 28, 33), 0.45f);
                        float nameX = 12;
                        if (glyph)
                        {
                            RectangleF bt = R(ox, s, rtl, x + 10, 120, 17, 10);
                            using (var pen = new Pen(A(grey, a), Math.Max(1f, 1.1f * s)))
                            using (GraphicsPath bp = Round(bt, 2.5f * s)) g.DrawPath(pen, bp);
                            RectangleF nub = R(ox, s, rtl, x + 27.5f, 123, 1.8f, 4);
                            using (var b = new SolidBrush(A(grey, a))) g.FillRectangle(b, nub);
                            if (d.Level > 0)
                            {
                                float fw = 13 * Math.Min(100, d.Level) / 100f;
                                RectangleF fill = R(ox, s, rtl, x + 12, 122, Math.Max(1.5f, fw), 6);
                                using (var b = new SolidBrush(A(lc, a))) g.FillRectangle(b, fill);
                            }
                            nameX = 34;
                        }
                        string pct = d.Level < 0 ? "–" : d.Level.ToString(CultureInfo.InvariantCulture) + "%";
                        Text(g, Lang.Name(d.Name), fChip, A(white, a), R(ox, s, rtl, x + nameX, 110, cw - nameX - 46, 30), StringAlignment.Near, rtl);
                        Text(g, pct, fChipB, A(lc, a), R(ox, s, rtl, x + cw - 48, 110, 38, 30), StringAlignment.Far, rtl);
                    }
                }
            }
        }

        static void DrawGlyph(Graphics g, int i, RectangleF r, float s, Color c, bool playing)
        {
            float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            using (var b = new SolidBrush(c))
            {
                if (i == 1)
                {
                    if (playing)
                    {
                        g.FillRectangle(b, cx - 6 * s, cy - 8 * s, 4 * s, 16 * s);
                        g.FillRectangle(b, cx + 2 * s, cy - 8 * s, 4 * s, 16 * s);
                    }
                    else g.FillPolygon(b, new PointF[] { new PointF(cx - 5 * s, cy - 9 * s), new PointF(cx + 9 * s, cy), new PointF(cx - 5 * s, cy + 9 * s) });
                    return;
                }
                float dir = i == 0 ? -1 : 1; // previous points left, next points right
                for (int k = 0; k < 2; k++)
                {
                    float bx = cx + dir * (k == 0 ? -5 : 2) * s;
                    g.FillPolygon(b, new PointF[] { new PointF(bx, cy - 6 * s), new PointF(bx + dir * 7 * s, cy), new PointF(bx, cy + 6 * s) });
                }
                g.FillRectangle(b, dir > 0 ? cx + 9 * s : cx - 11 * s, cy - 6 * s, 2 * s, 12 * s);
            }
        }

        // ---- --island-preview <png>: collapsed + expanded (English and Arabic) with sample data, no windows ----
        internal static int Preview(string outPath)
        {
            try
            {
                Settings s = Settings.Load();
                float sc = 1.5f;
                var v = new View();
                v.S = s; v.HasMedia = true; v.Playing = true; v.Title = "Sample Track Title"; v.Artist = "Sample Artist";
                v.Art = new Bitmap(128, 128);
                using (Graphics g = Graphics.FromImage(v.Art))
                using (var b = new LinearGradientBrush(new Rectangle(0, 0, 128, 128), Color.FromArgb(255, 255, 120, 80), Color.FromArgb(255, 90, 60, 200), 45f))
                    g.FillRectangle(b, 0, 0, 128, 128);
                string[] names = { "Mouse", "Headset", "Phone", "This PC" };
                int[] levels = { 82, 41, 15, 100 };
                for (int i = 0; i < names.Length; i++)
                {
                    var d = new Dev(); d.Key = "sample:" + i; d.Name = names[i]; d.Level = levels[i]; d.Connected = true;
                    v.Devs.Add(d);
                }
                int bw = (int)Math.Ceiling((EW + 2 * EE) * sc), bh = (int)Math.Ceiling(EH * sc);
                int pad = (int)(16 * sc);
                var frames = new List<Bitmap>();
                int keepLang = Lang.Mode;
                foreach (float k in new float[] { 0f, 1f, -1f })
                {
                    Lang.Mode = k < 0 ? 2 : 1;
                    if (k < 0) v.Devs.RemoveAt(3); // the Arabic frame shows the three-chip layout (with battery glyphs)
                    var b = new Bitmap(bw, k == 0 ? (int)Math.Ceiling(CH * sc) : bh, PixelFormat.Format32bppPArgb);
                    using (Graphics g = Graphics.FromImage(b)) Draw(g, bw, sc, Math.Abs(k), v, k > 0 ? 1 : -1);
                    frames.Add(b);
                }
                Lang.Mode = keepLang;
                int H = pad;
                foreach (Bitmap b in frames) H += b.Height + pad * 2;
                using (var outB = new Bitmap(bw + 2 * pad, H))
                {
                    using (Graphics g = Graphics.FromImage(outB))
                    {
                        g.Clear(Color.FromArgb(255, 96, 110, 140));
                        int y = pad;
                        foreach (Bitmap b in frames)
                        {
                            using (var sb = new SolidBrush(Color.FromArgb(255, 70, 84, 112))) g.FillRectangle(sb, 0, y - 2, outB.Width, 2); // "screen top" marker
                            g.DrawImage(b, pad, y, b.Width, b.Height);
                            y += b.Height + pad * 2;
                            b.Dispose();
                        }
                    }
                    string dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    outB.Save(outPath, ImageFormat.Png);
                }
                v.Art.Dispose();
                return 0;
            }
            catch (Exception) { return 1; }
        }
    }
}
