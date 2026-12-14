// Separate layered taskbar entry for the Android screen mirror.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BatteryDock
{
    public sealed class PhoneMirrorRowModule : ITaskbarRowModule
    {
        Rectangle slot;
        readonly Widget host;
        MirrorPill pill;

        public PhoneMirrorRowModule()
        {
            host = TaskbarRow.HostForm as Widget;
            if (host == null) return;
            pill = new MirrorPill(host);
            TaskbarRow.LanguageChanged += OnLanguage;
        }

        public int MeasureWidth(int rowHeight, float scale) { return Math.Max(40, (int)Math.Round(rowHeight * 1.25)); }

        public void Place(Rectangle bounds, bool darkTaskbar, float scale)
        {
            slot = bounds;
            if (pill != null) pill.Place(slot);
        }

        public void SetVisible(bool visible) { if (pill != null) pill.SetVisible(visible); }
        public void BringToFront() { if (pill != null && pill.Visible) pill.BringToFront(); }
        public void Shutdown()
        {
            TaskbarRow.LanguageChanged -= OnLanguage;
            if (pill != null) { pill.Close(); pill.Dispose(); pill = null; }
            PhoneMirrorPanel.ClosePanel();
        }

        void OnLanguage(object sender, EventArgs e) { if (pill != null) pill.Render(); }

        sealed class MirrorPill : Form
        {
            readonly Widget owner;
            readonly LayeredSurface surface = new LayeredSurface();
            bool hot, pressed, trackingMouse;
            bool darkTaskbar = true;
            float scale = 1f;

            public MirrorPill(Widget host)
            {
                owner = host;
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                AccessibleName = "Phone screen mirror";
                AccessibleRole = AccessibleRole.PushButton;
                Text = AccessibleName;
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.Style = unchecked((int)0x80000000); // WS_POPUP
                    cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000 | 0x00000008; // LAYERED | TOOLWINDOW | NOACTIVATE | TOPMOST
                    return cp;
                }
            }

            protected override bool ShowWithoutActivation { get { return true; } }

            public void Place(Rectangle bounds)
            {
                if (bounds.Width <= 0 || bounds.Height <= 0) return;
                darkTaskbar = UiTheme.BarDark(owner.Cfg);
                scale = Math.Max(0.75f, bounds.Height / 38f);
                Bounds = bounds;
                if (Visible) Render();
            }

            public void SetVisible(bool visible)
            {
                if (visible)
                {
                    if (!Visible) Show();
                    Render();
                }
                else if (Visible) Hide();
            }

            public void Render()
            {
                if (Width <= 0 || Height <= 0 || !surface.Ensure(Width, Height)) return;
                using (Graphics g = Graphics.FromImage(surface.Bitmap))
                using (GraphicsPath path = Rounded(new Rectangle(2, 3, Math.Max(1, Width - 5), Math.Max(1, Height - 6)), Math.Min((Height - 6) / 2, 14)))
                using (Pen icon = new Pen(darkTaskbar ? Color.FromArgb(242, 154, 235, 213) : Color.FromArgb(245, 16, 120, 108), Math.Max(1f, Height / 23f)))
                using (SolidBrush phoneFill = new SolidBrush(darkTaskbar ? Color.FromArgb(95, 119, 207, 183) : Color.FromArgb(105, 16, 120, 108)))
                using (SolidBrush screenFill = new SolidBrush(Color.FromArgb(215, 30, 43, 53)))
                using (SolidBrush touchFill = new SolidBrush(darkTaskbar ? Color.FromArgb(240, 196, 255, 245) : Color.FromArgb(240, 16, 120, 108)))
                using (Pen touchEdge = new Pen(darkTaskbar ? Color.FromArgb(245, 92, 208, 180) : Color.FromArgb(245, 245, 250, 255), Math.Max(1f, Height / 28f)))
                {
                    g.Clear(Color.Transparent); g.SmoothingMode = SmoothingMode.AntiAlias;
                    RectangleF body = new RectangleF(2, 3, Math.Max(1, Width - 5), Math.Max(1, Height - 6));
                    Glass.Paint(g, body, body.Height / 2f, darkTaskbar, scale, 1.05f, true);
                    if (hot || pressed)
                    {
                        using (SolidBrush highlight = new SolidBrush(Color.FromArgb(pressed ? 34 : 19, 255, 255, 255))) g.FillPath(highlight, path);
                    }
                    float s = Math.Max(12f, Math.Min(18f, Height * .52f)), phoneWidth = Math.Max(8f, s * .62f);
                    float x = (Width - phoneWidth) / 2f, y = (Height - s) / 2f;
                    using (GraphicsPath phone = Rounded(new Rectangle((int)x, (int)y, (int)phoneWidth, (int)s), 3))
                    using (GraphicsPath screen = Rounded(new Rectangle((int)(x + 2f), (int)(y + 2f), (int)Math.Max(2f, phoneWidth - 4f), (int)(s * .65f)), 2))
                    {
                        g.FillPath(phoneFill, phone); g.DrawPath(icon, phone); g.FillPath(screenFill, screen); g.DrawPath(icon, screen);
                    }
                    float home = Math.Max(1f, Height * .04f);
                    g.FillEllipse(phoneFill, x + phoneWidth / 2f - home, y + s * .82f - home, home * 2f, home * 2f);
                    float px = x + phoneWidth * .72f, py = y + s * .48f;
                    using (GraphicsPath touch = new GraphicsPath())
                    {
                        touch.AddPolygon(new[] {
                            new PointF(px, py), new PointF(px + 7f, py + 5f), new PointF(px + 4f, py + 5.5f),
                            new PointF(px + 5.2f, py + 9f), new PointF(px + 3f, py + 9.8f), new PointF(px + 1.8f, py + 6.5f),
                            new PointF(px - 0.2f, py + 8f)
                        });
                        g.FillPath(touchFill, touch); g.DrawPath(touchEdge, touch);
                    }
                }
                surface.Push(Handle, Left, Top, 255);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0200)
                {
                    if (!trackingMouse) { TrackMouse(); hot = true; Render(); }
                }
                else if (m.Msg == 0x02A3) { trackingMouse = false; hot = false; if (!pressed) Render(); } // WM_MOUSELEAVE
                else if (m.Msg == 0x0201) { pressed = true; SetCapture(Handle); Render(); m.Result = IntPtr.Zero; return; } // WM_LBUTTONDOWN
                else if (m.Msg == 0x0202)
                {
                    bool click = pressed && Bounds.Contains(Cursor.Position); pressed = false; ReleaseCapture(); Render();
                    if (click) PhoneMirrorPanel.TogglePanel(owner);
                    m.Result = IntPtr.Zero; return;
                }
                if (m.Msg == 0x0021) { m.Result = new IntPtr(3); return; } // WM_MOUSEACTIVATE / MA_NOACTIVATE
                base.WndProc(ref m);
            }

            void TrackMouse()
            {
                TrackMouseEventData data = new TrackMouseEventData(); data.Size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(TrackMouseEventData)); data.Flags = 2; data.Window = Handle;
                trackingMouse = TrackMouseEvent(ref data);
            }

            static GraphicsPath Rounded(Rectangle r, int radius)
            {
                GraphicsPath p = new GraphicsPath();
                int d = Math.Max(2, radius * 2);
                p.AddArc(r.Left, r.Top, d, d, 180, 90); p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90); p.CloseFigure();
                return p;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) surface.Dispose();
                base.Dispose(disposing);
            }

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            struct TrackMouseEventData { public int Size, Flags; public IntPtr Window; public int HoverTime; }
            [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool TrackMouseEvent(ref TrackMouseEventData data);
            [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SetCapture(IntPtr window);
            [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ReleaseCapture();
        }
    }
}
