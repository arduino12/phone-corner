using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PhoneCorner
{
    /// <summary>
    /// A small pill next to the phone window: drag handle, minimize/restore, close (with confirm).
    /// It follows the phone window; when the phone is minimized it stays in the corner so the
    /// phone can be brought back with one tap.
    /// </summary>
    internal sealed class PhoneToolbar : Form
    {
        const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3, WM_TABLET_QUERYSYSTEMGESTURESTATUS = 0x02CC;
        const int BtnW = 36, BtnH = 30, Pad = 3, Gap = 6; // DIPs
        const int BtnGrip = 0, BtnMin = 1, BtnClose = 2;
        // Door controls of a hive cell (PicoKVM with the door service), left of the three buttons.
        const int BtnOpen = 3, BtnLed = 4, AreaStatus = 5, StatusW = 92;

        readonly Func<Settings> _settings;
        readonly Func<IPhoneMode> _mode;
        readonly Func<DoorClient> _door;
        string _doorShown = "", _flash, _flashDetail;
        bool _flashBad;
        DateTime _flashUntil;
        readonly Action _onClose;
        readonly Action<Point> _onDragEnd;
        readonly Timer _follow = new Timer { Interval = 50 };
        readonly ToolTip _tip = new ToolTip { InitialDelay = 400 };
        double _scale = 1;
        int _hover = -1, _pressed = -1;
        bool _dragging, _lastHidden;
        Point _dragStart, _selfStart;
        Rectangle _phoneStart;

        public PhoneToolbar(Func<Settings> settings, Func<IPhoneMode> mode, Func<DoorClient> door, Action onClose, Action<Point> onDragEnd)
        {
            _settings = settings;
            _mode = mode;
            _door = door;
            _onClose = onClose;
            _onDragEnd = onDragEnd;
            Text = "PhoneCorner toolbar";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(28, 31, 36);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Size = new Size(3 * BtnW + 2 * Pad, BtnH + 2 * Pad);
            _follow.Tick += (o, e) => { if (!_dragging) Reposition(); WatchDoor(); };
            _follow.Start();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= (int)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
            if (m.Msg == WM_TABLET_QUERYSYSTEMGESTURESTATUS) { m.Result = (IntPtr)(0x1 | 0x8 | 0x10 | 0x10000); return; }
            base.WndProc(ref m);
        }

        int S(int dip) { return (int)Math.Round(dip * _scale); }

        bool PhoneHidden
        {
            get { var m = _mode(); return m != null && m.IsHidden; }
        }

        void Reposition()
        {
            var s = _settings();
            var m = _mode();
            Rectangle work = Placement.TargetScreen(s).WorkingArea;
            _scale = Native.ScaleFor(work);
            var size = new Size(S(3 * BtnW + 2 * Pad + DoorDip), S(BtnH + 2 * Pad));
            Rectangle phone = m == null ? Rectangle.Empty : m.CurrentRect;
            string corner = (s.Corner ?? "bottom-right").ToLowerInvariant();
            bool right = !corner.EndsWith("left"), bottom = !corner.StartsWith("top");

            Point p;
            if (!phone.IsEmpty)
            {
                p = new Point(right ? phone.Right - size.Width : phone.Left,
                              bottom ? phone.Top - S(Gap) - size.Height : phone.Bottom + S(Gap));
            }
            else
            {
                int margin = S(s.MarginDip);
                p = new Point(right ? work.Right - margin - size.Width : work.Left + margin,
                              bottom ? work.Bottom - margin - size.Height : work.Top + margin);
            }
            var want = new Rectangle(p, size);
            if (Bounds != want)
            {
                bool resized = Size != size;
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, p.X, p.Y, size.Width, size.Height, Native.SWP_NOACTIVATE);
                if (resized) ShapeRound();
            }
            bool hidden = PhoneHidden;
            if (hidden != _lastHidden) { _lastHidden = hidden; Invalidate(); }
        }

        void ShapeRound()
        {
            int d = Height;
            Native.SetWindowRgn(Handle, Native.CreateRoundRectRgn(0, 0, Width + 1, Height + 1, d, d), true);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Reposition();
            ShapeRound();
        }

        /// <summary>Width of the door controls, 0 when this cell has none.</summary>
        int DoorDip { get { return _door() != null ? StatusW + 2 * BtnW : 0; } }

        Rectangle ButtonRect(int i)
        {
            if (i == AreaStatus) return new Rectangle(S(Pad), S(Pad), S(StatusW), S(BtnH));
            if (i >= BtnOpen) return new Rectangle(S(Pad + StatusW) + (i - BtnOpen) * S(BtnW), S(Pad), S(BtnW), S(BtnH));
            return new Rectangle(S(Pad + DoorDip) + i * S(BtnW), S(Pad), S(BtnW), S(BtnH));
        }

        int HitTest(Point p)
        {
            int n = _door() != null ? 6 : 3;
            for (int i = 0; i < n; i++) if (ButtonRect(i).Contains(p)) return i;
            return -1;
        }

        /// <summary>Repaint when the door readings change or a message times out.</summary>
        void WatchDoor()
        {
            var d = _door();
            if (_flash != null && DateTime.UtcNow > _flashUntil) _flash = null;
            string now = d == null ? "" : d.Temp + "|" + d.Door + "|" + d.Error + "|" + _flash;
            if (now == _doorShown) return;
            _doorShown = now;
            Invalidate();
        }

        void Flash(string text, bool bad, string detail)
        {
            _flash = text; _flashBad = bad; _flashDetail = detail;
            _flashUntil = DateTime.UtcNow.AddSeconds(bad ? 6 : 2);
        }

        static Color LedColor(Settings s)
        {
            try
            {
                string[] p = (s.KvmDoorLed ?? "").Split(',');
                return Color.FromArgb(int.Parse(p[0]) & 255, int.Parse(p[1]) & 255, int.Parse(p[2]) & 255);
            }
            catch (Exception) { return Color.Black; }
        }

        void SetLed(Color c)
        {
            var d = _door();
            if (d == null) return;
            var s = _settings();
            s.KvmDoorLed = c.R + "," + c.G + "," + c.B;
            s.Save();
            Invalidate();
            d.Led(c, s.KvmDoorBreathe, err => Ui(() => { if (err != null) Flash("LED failed", true, err); }));
        }

        void Ui(Action a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        void ShowLedMenu()
        {
            var menu = new ContextMenuStrip();
            var names = new[] { "Off", "White", "Red", "Green", "Blue", "Yellow", "Cyan", "Magenta" };
            var cols = new[] { Color.Black, Color.White, Color.Red, Color.Lime, Color.Blue, Color.Yellow, Color.Cyan, Color.Magenta };
            for (int i = 0; i < names.Length; i++)
            {
                Color c = cols[i];
                var bmp = new Bitmap(16, 16);
                using (var g = Graphics.FromImage(bmp))
                using (var b = new SolidBrush(c))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillEllipse(b, 1, 1, 13, 13);
                    g.DrawEllipse(Pens.Gray, 1, 1, 13, 13);
                }
                menu.Items.Add(new ToolStripMenuItem(names[i], bmp, (o, e) => SetLed(c)));
            }
            menu.Items.Add(new ToolStripSeparator());
            var breathe = new ToolStripMenuItem("Breathing") { Checked = _settings().KvmDoorBreathe };
            breathe.Click += (o, e) =>
            {
                var st = _settings();
                st.KvmDoorBreathe = !st.KvmDoorBreathe;
                SetLed(LedColor(st));
            };
            menu.Items.Add(breathe);
            menu.Items.Add(new ToolStripMenuItem("Custom…", null, (o, e) =>
            {
                using (var dlg = new ColorDialog { Color = LedColor(_settings()), FullOpen = true })
                    if (dlg.ShowDialog() == DialogResult.OK) SetLed(dlg.Color);
            }));
            menu.Closed += (o, e) => Ui(menu.Dispose);
            var r = ButtonRect(BtnLed);
            menu.Show(this, new Point(r.Left, r.Bottom));
        }

        /// <summary>A padlock; open has its shackle lifted out on one side.</summary>
        void DrawLock(Graphics g, Pen pen, float cx, float cy, bool open)
        {
            float bw = S(11), bh = S(8), sw = S(7), sh = S(9);
            var body = new RectangleF(cx - bw / 2, cy - S(1), bw, bh);
            float sx = cx - sw / 2 + (open ? S(5) : 0), sy = body.Top - sh / 2;
            g.DrawArc(pen, sx, sy, sw, sh, 180, 180);
            g.DrawLine(pen, sx, sy + sh / 2, sx, body.Top);
            if (!open) g.DrawLine(pen, sx + sw, sy + sh / 2, sx + sw, body.Top);
            using (var path = TrayApp.RoundRect(body, S(2)))
                g.DrawPath(pen, path);
        }

        void PaintDoor(Graphics g, Pen pen, Color fg)
        {
            var d = _door();
            if (d == null) return;
            var sr = ButtonRect(AreaStatus);
            using (var font = new Font("Segoe UI", 9f))
            {
                string text;
                Color col = fg;
                if (_flash != null) { text = _flash; col = _flashBad ? Color.FromArgb(255, 120, 110) : Color.FromArgb(120, 220, 140); }
                else if (d.Error != null) { text = "No door link"; col = Color.FromArgb(150, 156, 166); }
                else text = (d.Temp ?? "--") + "°C";
                var tr = new Rectangle(sr.X + S(6), sr.Y, sr.Width - S(8), sr.Height);
                TextRenderer.DrawText(g, text, font, tr, col, BackColor,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
            // One button shows the door switch and opens the lock: a green closed padlock while
            // the door is shut, an amber open padlock while it is open, grey with no reading.
            var or = ButtonRect(BtnOpen);
            bool known = d.Error == null && (d.Door == "closed" || d.Door == "open");
            bool closed = known && d.Door == "closed";
            Color lc = !known ? Color.FromArgb(150, 156, 166) : closed ? Color.FromArgb(110, 215, 130) : Color.FromArgb(255, 190, 80);
            using (var p2 = new Pen(lc, pen.Width) { StartCap = pen.StartCap, EndCap = pen.EndCap })
                DrawLock(g, p2, or.X + or.Width / 2f - (closed ? 0 : S(2)), or.Y + or.Height / 2f, !closed);
            // LED button: the current colour
            var lr = ButtonRect(BtnLed);
            float rad = S(7), lx = lr.X + lr.Width / 2f, ly = lr.Y + lr.Height / 2f;
            using (var b = new SolidBrush(LedColor(_settings())))
                g.FillEllipse(b, lx - rad, ly - rad, 2 * rad, 2 * rad);
            g.DrawEllipse(pen, lx - rad, ly - rad, 2 * rad, 2 * rad);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            for (int i = 0; i < 5; i++)
            {
                if (i >= BtnOpen && _door() == null) break;
                var r = ButtonRect(i);
                if (i == _hover || i == _pressed)
                {
                    Color c = i == BtnClose ? Color.FromArgb(200, 50, 50) : Color.FromArgb(60, 66, 76);
                    using (var b = new SolidBrush(c))
                    using (var path = TrayApp.RoundRect(new RectangleF(r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2), r.Height / 2f - 1))
                        g.FillPath(b, path);
                }
            }
            var fg = Color.FromArgb(225, 230, 236);
            float lw = Math.Max(1.5f, (float)(1.6 * _scale));
            using (var pen = new Pen(fg, lw) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var dot = new SolidBrush(fg))
            {
                PaintDoor(g, pen, fg);

                // grip: 2 x 3 dots
                var gr = ButtonRect(BtnGrip);
                float cx = gr.X + gr.Width / 2f, cy = gr.Y + gr.Height / 2f, sp = S(5), rad = (float)(1.7 * _scale);
                for (int ix = -1; ix <= 1; ix += 2)
                    for (int iy = -1; iy <= 1; iy++)
                        g.FillEllipse(dot, cx + ix * sp / 2 - rad, cy + iy * sp - rad, 2 * rad, 2 * rad);

                // minimize "—" or restore (a little phone)
                var mr = ButtonRect(BtnMin);
                cx = mr.X + mr.Width / 2f; cy = mr.Y + mr.Height / 2f;
                if (PhoneHidden)
                {
                    float w = S(9), h = S(15);
                    using (var path = TrayApp.RoundRect(new RectangleF(cx - w / 2, cy - h / 2, w, h), S(2)))
                        g.DrawPath(pen, path);
                }
                else
                {
                    g.DrawLine(pen, cx - S(6), cy + S(1), cx + S(6), cy + S(1));
                }

                // close "×"
                var cr = ButtonRect(BtnClose);
                cx = cr.X + cr.Width / 2f; cy = cr.Y + cr.Height / 2f;
                float k = S(5);
                g.DrawLine(pen, cx - k, cy - k, cx + k, cy + k);
                g.DrawLine(pen, cx - k, cy + k, cx + k, cy - k);
            }
        }

        string TipFor(int i, bool hidden)
        {
            var d = _door();
            switch (i)
            {
                case BtnOpen:
                    if (d == null || d.Error != null) return "Open the cell door (no door reading)";
                    if (d.Door == "closed") return "Cell door is closed · click to open the lock";
                    if (d.Door == "open") return "Cell door is open · click to pulse the lock again";
                    return "Open the cell door (door switch not read yet)";
                case BtnLed: return "Cell light colour";
                case AreaStatus:
                    if (d == null) return null;
                    if (_flash != null && _flashDetail != null) return _flashDetail;
                    if (d.Error != null) return d.Error;
                    return d.Temp == null ? "No temperature sensor" : "Cell temperature " + d.Temp + " °C";
                case BtnGrip: return "Drag to move (snaps to the nearest corner)";
                case BtnMin: return hidden ? "Show phone" : "Minimize";
                case BtnClose: return "Close Phone Corner";
            }
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_pressed == BtnGrip && (e.Button & MouseButtons.Left) != 0)
            {
                Point now = PointToScreen(e.Location);
                int dx = now.X - _dragStart.X, dy = now.Y - _dragStart.Y;
                if (!_dragging && (Math.Abs(dx) > S(4) || Math.Abs(dy) > S(4)))
                {
                    _dragging = true;
                    var m = _mode();
                    if (m != null) m.SetDragging(true);
                }
                if (_dragging)
                {
                    var m = _mode();
                    if (m != null && !_phoneStart.IsEmpty) m.MoveTo(new Point(_phoneStart.X + dx, _phoneStart.Y + dy));
                    Native.SetWindowPos(Handle, Native.HWND_TOPMOST, _selfStart.X + dx, _selfStart.Y + dy, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                }
                return;
            }
            int h = HitTest(e.Location);
            if (h != _hover)
            {
                _hover = h;
                _tip.SetToolTip(this, TipFor(h, PhoneHidden));
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = -1;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            _pressed = HitTest(e.Location);
            if (_pressed == BtnGrip)
            {
                _dragStart = PointToScreen(e.Location);
                _selfStart = Location;
                var m = _mode();
                _phoneStart = m == null ? Rectangle.Empty : m.CurrentRect;
                Capture = true;
            }
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            int pressed = _pressed;
            _pressed = -1;
            Capture = false;
            Invalidate();
            if (pressed == BtnGrip)
            {
                if (!_dragging) return;
                _dragging = false;
                var m = _mode();
                Rectangle phone = m == null ? Rectangle.Empty : m.CurrentRect;
                Rectangle self = Bounds;
                Point center = phone.IsEmpty
                    ? new Point(self.X + self.Width / 2, self.Y + self.Height / 2)
                    : new Point(phone.X + phone.Width / 2, phone.Y + phone.Height / 2);
                _onDragEnd(center);
                return;
            }
            if (pressed < 0 || pressed != HitTest(e.Location)) return;
            if (pressed == BtnMin)
            {
                var m = _mode();
                if (m != null) m.ToggleVisible();
                _tip.SetToolTip(this, TipFor(BtnMin, PhoneHidden));
                Invalidate();
            }
            else if (pressed == BtnClose)
            {
                _onClose();
            }
            else if (pressed == BtnOpen)
            {
                var d = _door();
                if (d == null) return;
                Flash("Opening…", false, null);
                d.Open(err => Ui(() =>
                {
                    if (err == null) Flash("Opened", false, null);
                    else Flash("Open failed", true, err);
                }));
            }
            else if (pressed == BtnLed)
            {
                ShowLedMenu();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _follow.Dispose();
                _tip.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
