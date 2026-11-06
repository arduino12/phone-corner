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

        readonly Func<Settings> _settings;
        readonly Func<IPhoneMode> _mode;
        readonly Action _onClose;
        readonly Action<Point> _onDragEnd;
        readonly Timer _follow = new Timer { Interval = 50 };
        readonly ToolTip _tip = new ToolTip { InitialDelay = 400 };
        double _scale = 1;
        int _hover = -1, _pressed = -1;
        bool _dragging, _lastHidden;
        Point _dragStart, _selfStart;
        Rectangle _phoneStart;

        public PhoneToolbar(Func<Settings> settings, Func<IPhoneMode> mode, Action onClose, Action<Point> onDragEnd)
        {
            _settings = settings;
            _mode = mode;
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
            _follow.Tick += (o, e) => { if (!_dragging) Reposition(); };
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
            var size = new Size(S(3 * BtnW + 2 * Pad), S(BtnH + 2 * Pad));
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

        Rectangle ButtonRect(int i)
        {
            return new Rectangle(S(Pad) + i * S(BtnW), S(Pad), S(BtnW), S(BtnH));
        }

        int HitTest(Point p)
        {
            for (int i = 0; i < 3; i++) if (ButtonRect(i).Contains(p)) return i;
            return -1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            for (int i = 0; i < 3; i++)
            {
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

        static string TipFor(int i, bool hidden)
        {
            switch (i)
            {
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
