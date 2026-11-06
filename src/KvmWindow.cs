using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PhoneCorner
{
    /// <summary>
    /// The phone picture coming from the KVM, in a borderless rounded window that never takes
    /// focus. Touch arrives as WM_POINTER (handled here so Windows doesn't turn it into mouse
    /// clicks or press-and-hold right-clicks) and goes out as the KVM's USB pointer events.
    /// </summary>
    internal sealed class KvmWindow : Form
    {
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;
        const int WM_POINTERUPDATE = 0x0245, WM_POINTERDOWN = 0x0246, WM_POINTERUP = 0x0247;
        const int WM_TABLET_QUERYSYSTEMGESTURESTATUS = 0x02CC;
        const uint POINTER_FLAG_INCONTACT = 0x0004, POINTER_FLAG_PRIMARY = 0x2000;

        readonly Settings _s;
        readonly object _frameLock = new object();
        readonly Stopwatch _clock = Stopwatch.StartNew();
        readonly Timer _longPress = new Timer { Interval = 350 };
        readonly Timer _overlay = new Timer { Interval = 500 };
        readonly Font _statsFont = new Font("Segoe UI", 8f);
        readonly Font _msgFont = new Font("Segoe UI", 9.5f);
        Bitmap _frame;
        volatile bool _invalidatePending;
        string _statusText = "Starting…";

        // pointer state
        int _buttons;
        double _lastU = 0.5, _lastV = 0.5;
        Point _relLast, _relDownAt;
        long _relDownTime;
        bool _relMoved, _relDragging, _touchActive;
        double _relRemX, _relRemY;

        public KvmSession Session { get; set; }

        public KvmWindow(Settings s)
        {
            _s = s;
            Text = "PhoneCorner KVM";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
            _longPress.Tick += (o, e) => OnLongPress();
            _overlay.Tick += (o, e) => { if (_s.ShowStats || _frame == null) Invalidate(); };
            _overlay.Start();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                // Not WS_EX_NOACTIVATE: the window takes focus when touched, so typing goes to the phone.
                var cp = base.CreateParams;
                cp.ExStyle |= (int)Native.WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        // ================================================================== keyboard

        readonly KeyboardState _keys = new KeyboardState();

        /// <summary>Every key goes to the phone, Tab and arrows included (no dialog navigation here).</summary>
        public override bool PreProcessMessage(ref Message msg)
        {
            if (msg.Msg >= 0x100 && msg.Msg <= 0x109) return false;
            return base.PreProcessMessage(ref msg);
        }

        protected override bool IsInputKey(Keys keyData) { return true; }

        bool OnKey(ref Message m)
        {
            bool down = m.Msg == 0x100 || m.Msg == 0x104;           // WM_KEYDOWN / WM_SYSKEYDOWN
            long lp = m.LParam.ToInt64();
            if (down && ((lp >> 30) & 1) != 0) return true;          // auto-repeat: the phone repeats a held key itself
            var k = Keyboard.FromLParam(lp);
            var ss = Session;
            if (k == null || ss == null) return true;
            if (_keys.Apply(k, down))
            {
                if (down) _pressed.Add(k); else _pressed.Remove(k);
                ss.Send(ss.Protocol.Key(k, down, _keys));
            }
            return true;
        }

        readonly System.Collections.Generic.List<Keyboard.Key> _pressed = new System.Collections.Generic.List<Keyboard.Key>();

        /// <summary>Focus left the phone window: lift every key so nothing sticks on the phone.</summary>
        void ReleaseKeys()
        {
            var ss = Session;
            foreach (var k in _pressed.ToArray())
            {
                _keys.Apply(k, false);
                if (ss != null) ss.Send(ss.Protocol.Key(k, false, _keys));
            }
            _pressed.Clear();
            _keys.Clear();
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            ReleaseKeys();
            Invalidate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            ReleaseKeys();
            Invalidate();
        }

        void TakeKeyboard()
        {
            if (!ContainsFocus) Activate();
        }

        public string StatusText
        {
            get { return _statusText; }
            set { _statusText = value; Invalidate(); }
        }

        /// <summary>Called on the video thread with a bitmap already sized to the window.</summary>
        public void PushFrame(Bitmap b)
        {
            Bitmap old;
            lock (_frameLock)
            {
                old = _frame;
                _frame = b;
            }
            if (old != null) old.Dispose();
            if (_invalidatePending || !IsHandleCreated || IsDisposed) return;
            _invalidatePending = true;
            try
            {
                BeginInvoke((Action)(() => { _invalidatePending = false; Invalidate(); }));
            }
            catch (InvalidOperationException) { _invalidatePending = false; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            bool drew = false;
            lock (_frameLock)
            {
                if (_frame != null)
                {
                    if (_frame.Size == ClientSize)
                        g.DrawImageUnscaled(_frame, 0, 0);
                    else
                    {
                        g.InterpolationMode = InterpolationMode.Bilinear;
                        g.DrawImage(_frame, ClientRectangle);
                    }
                    drew = true;
                }
            }
            if (!drew)
            {
                g.Clear(Color.FromArgb(18, 20, 24));
                var r = ClientRectangle;
                r.Inflate(-16, -16);
                TextRenderer.DrawText(g, _statusText, _msgFont, r, Color.FromArgb(200, 210, 220),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            }
            if (ContainsFocus)
            {
                // Typing goes to the phone while this frame is shown.
                int r = PhoneCorner.Placement.RadiusFor(_s, ClientSize);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var pen = new Pen(Color.FromArgb(220, 64, 156, 255), 3f))
                using (var path = TrayApp.RoundRect(new RectangleF(1.5f, 1.5f, ClientSize.Width - 3f, ClientSize.Height - 3f), Math.Max(1, r - 1)))
                    g.DrawPath(pen, path);
                g.SmoothingMode = SmoothingMode.None;
            }
            var session = Session;
            if (_s.ShowStats && session != null)
            {
                string text = session.Name + "  " + session.StatsLine;
                int inset = Math.Max(6, Placement.RadiusFor(_s, ClientSize) / 2);
                var size = TextRenderer.MeasureText(g, text, _statsFont, new Size(ClientSize.Width - 2 * inset, 200), TextFormatFlags.WordBreak);
                var box = new Rectangle(inset, inset, Math.Min(ClientSize.Width - 2 * inset, size.Width + 8), size.Height + 4);
                using (var bg = new SolidBrush(Color.FromArgb(150, 0, 0, 0))) g.FillRectangle(bg, box);
                TextRenderer.DrawText(g, text, _statsFont, new Rectangle(box.X + 4, box.Y + 2, box.Width - 8, box.Height), Color.FromArgb(120, 255, 160), TextFormatFlags.WordBreak);
            }
        }

        // ================================================================== input plumbing

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x100: // WM_KEYDOWN
                case 0x101: // WM_KEYUP
                case 0x104: // WM_SYSKEYDOWN (Alt combinations)
                case 0x105: // WM_SYSKEYUP
                    OnKey(ref m);
                    m.Result = IntPtr.Zero;
                    return;
                case 0x102: // WM_CHAR: the phone makes its own characters
                case 0x106: // WM_SYSCHAR: no beep, no system menu
                    m.Result = IntPtr.Zero;
                    return;
                case WM_TABLET_QUERYSYSTEMGESTURESTATUS:
                    // No press-and-hold right-click, no tap feedback, no flicks.
                    m.Result = (IntPtr)(0x00000001 | 0x00000008 | 0x00000010 | 0x00010000);
                    return;
                case WM_POINTERDOWN:
                case WM_POINTERUPDATE:
                case WM_POINTERUP:
                    {
                        long wp = m.WParam.ToInt64(), lp = m.LParam.ToInt64();
                        uint flags = (uint)((wp >> 16) & 0xFFFF);
                        if (TouchScreen)
                        {
                            // Real multi-touch: every finger, by its Windows pointer id.
                            int id = (int)(wp & 0xFFFF);
                            var pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                            bool canceled = (flags & 0x8000) != 0; // POINTER_FLAG_CANCELED (in the message flags' high bits)
                            if (m.Msg == WM_POINTERDOWN) FingerDown(id, pt);
                            else if (m.Msg == WM_POINTERUP || canceled) FingerUp(id, pt);
                            else if ((flags & POINTER_FLAG_INCONTACT) != 0) FingerMove(id, pt);
                        }
                        else if ((flags & POINTER_FLAG_PRIMARY) != 0)
                        {
                            var pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                            if (m.Msg == WM_POINTERDOWN) TouchDown(pt);
                            else if (m.Msg == WM_POINTERUP) TouchUp(pt);
                            else if ((flags & POINTER_FLAG_INCONTACT) != 0) TouchMove(pt);
                        }
                        m.Result = IntPtr.Zero; // handled: no mouse promotion
                        return;
                    }
            }
            base.WndProc(ref m);
        }

        /// <summary>Trackpad mode: finger drags move the cursor, tap = click.</summary>
        bool Relative { get { return _s.KvmPointer == "relative"; } }
        /// <summary>Real HID touchscreen on the target (needs the phone-touch-mic ESPKVM firmware).</summary>
        bool TouchScreen { get { return _s.KvmPointer == "touchscreen"; } }
        /// <summary>Tap-where-you-touch through the relative mouse (what Android accepts from stock KVMs).</summary>
        bool Seek { get { return _s.KvmPointer != "relative" && _s.KvmPointer != "absolute" && !TouchScreen; } }

        // ---- touchscreen mode: up to 5 fingers, sent as full frames ----

        readonly System.Collections.Generic.Dictionary<int, TouchContact> _fingers =
            new System.Collections.Generic.Dictionary<int, TouchContact>();

        void SendFingers(bool keyFrame)
        {
            var ss = Session;
            if (ss == null) return;
            var list = new System.Collections.Generic.List<TouchContact>(_fingers.Values);
            list.Sort((a, b) => a.Id.CompareTo(b.Id));
            var msg = ss.Protocol.Touch(list);
            if (msg != null) ss.Send(msg, !keyFrame); // a move-only frame may replace the previous one
            // Lifted fingers are reported once, then forgotten.
            var gone = new System.Collections.Generic.List<int>();
            foreach (var kv in _fingers) if (!kv.Value.Down) gone.Add(kv.Key);
            foreach (int k in gone) _fingers.Remove(k);
        }

        void PlaceFinger(TouchContact c, Point p)
        {
            double u, v, nx, ny;
            Norm(p, out u, out v);
            var ss = Session;
            // Android binds the USB touchscreen to the HDMI display it mirrors to, so touches are
            // in frame coordinates ("KvmTouchSpace": "phone" for a target that maps it to its own screen).
            bool frame = !string.Equals(_s.KvmTouchSpace, "phone", StringComparison.OrdinalIgnoreCase);
            if (ss != null) ss.MapToDevice(u, v, frame, out nx, out ny); else { nx = u; ny = v; }
            c.X = nx; c.Y = ny;
        }

        void FingerDown(int pointerId, Point p)
        {
            TakeKeyboard();
            if (_fingers.ContainsKey(pointerId) || _fingers.Count >= 5) return;
            int id = 0;
            while (true)
            {
                bool used = false;
                foreach (var c in _fingers.Values) if (c.Id == id) { used = true; break; }
                if (!used) break;
                id++;
            }
            var f = new TouchContact { Id = id, Down = true };
            PlaceFinger(f, p);
            _fingers[pointerId] = f;
            SendFingers(true);
        }

        void FingerMove(int pointerId, Point p)
        {
            TouchContact f;
            if (!_fingers.TryGetValue(pointerId, out f)) return;
            PlaceFinger(f, p);
            SendFingers(false);
        }

        void FingerUp(int pointerId, Point p)
        {
            TouchContact f;
            if (!_fingers.TryGetValue(pointerId, out f)) return;
            PlaceFinger(f, p);
            f.Down = false;
            SendFingers(true);
        }
        /// <summary>Button reports go to the relative-mouse interface.</summary>
        bool UsesRelDevice { get { return _s.KvmPointer != "absolute"; } }

        // Seek mode: where we believe the cursor is, in mouse counts from the phone's top-left.
        double _estX, _estY;
        bool _estValid;

        /// <summary>
        /// Moves the phone's cursor to (u, v) of its screen. Android moves a mouse linearly for a
        /// single report after a pause, so: slam into the top-left corner, wait a moment, then jump
        /// in one report. Later moves are relative to that.
        /// </summary>
        void SeekTo(Point p, bool rehome)
        {
            var ss = Session;
            if (ss == null) return;
            double u, v;
            Norm(p, out u, out v);
            _lastU = u; _lastV = v;

            int shortPx = 1080, longPx = 2340;
            var m = System.Text.RegularExpressions.Regex.Match(_s.KvmPhoneSize ?? "", @"(\d+)\s*[xX×]\s*(\d+)");
            if (m.Success)
            {
                int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value);
                shortPx = Math.Min(a, b); longPx = Math.Max(a, b);
            }
            bool landscape = ClientSize.Width > ClientSize.Height;
            double gain = _s.KvmPixelsPerCount > 0.1 ? _s.KvmPixelsPerCount : 3.0;
            double tx = u * (landscape ? longPx : shortPx) / gain;
            double ty = v * (landscape ? shortPx : longPx) / gain;

            if (rehome || !_estValid)
            {
                ss.Send(ss.Protocol.Rel(_buttons, -32767, -32767));
                // Let Android's velocity estimate settle so the jump is not accelerated.
                ss.Delay(45);
                _estX = _estY = 0;
                _estValid = true;
            }
            int dx = (int)Math.Round(tx - _estX), dy = (int)Math.Round(ty - _estY);
            if (dx == 0 && dy == 0) return;
            ss.Send(ss.Protocol.Rel(_buttons, dx, dy));
            _estX += dx;
            _estY += dy;
        }

        void Norm(Point p, out double u, out double v)
        {
            u = ClientSize.Width > 1 ? Math.Max(0, Math.Min(1, p.X / (double)(ClientSize.Width - 1))) : 0.5;
            v = ClientSize.Height > 1 ? Math.Max(0, Math.Min(1, p.Y / (double)(ClientSize.Height - 1))) : 0.5;
        }

        void SendAbsMove(Point p)
        {
            var ss = Session;
            if (ss == null) return;
            double u, v, nx, ny;
            Norm(p, out u, out v);
            _lastU = u; _lastV = v;
            ss.MapToDevice(u, v, out nx, out ny);
            ss.Send(ss.Protocol.Abs(_buttons, nx, ny), true);
        }

        void SetButtons(int b)
        {
            var ss = Session;
            if (ss == null || b == _buttons) { _buttons = b; return; }
            double nx, ny;
            ss.MapToDevice(_lastU, _lastV, out nx, out ny);
            ss.Send(ss.Protocol.Buttons(_buttons, b, nx, ny, UsesRelDevice));
            _buttons = b;
        }

        void SendRel(Point p)
        {
            var ss = Session;
            if (ss == null) return;
            double gx = (p.X - _relLast.X) * _s.KvmRelativeGain + _relRemX;
            double gy = (p.Y - _relLast.Y) * _s.KvmRelativeGain + _relRemY;
            int dx = (int)Math.Truncate(gx), dy = (int)Math.Truncate(gy);
            _relRemX = gx - dx; _relRemY = gy - dy;
            _relLast = p;
            if (dx != 0 || dy != 0) ss.Send(ss.Protocol.Rel(_buttons, dx, dy));
        }

        // ---- touch: absolute = finger is the pointer; relative = trackpad (tap = click, hold = drag) ----

        void TouchDown(Point p)
        {
            TakeKeyboard();
            _touchActive = true;
            if (Seek)
            {
                SeekTo(p, true);
                SetButtons(_buttons | 1);
                return;
            }
            if (!Relative)
            {
                SendAbsMove(p);
                SetButtons(_buttons | 1);
                return;
            }
            _relLast = _relDownAt = p;
            _relDownTime = _clock.ElapsedMilliseconds;
            _relMoved = _relDragging = false;
            _relRemX = _relRemY = 0;
            _longPress.Stop();
            _longPress.Start();
        }

        void TouchMove(Point p)
        {
            if (!_touchActive) return;
            if (Seek) { SeekTo(p, false); return; }
            if (!Relative) { SendAbsMove(p); return; }
            if (Math.Abs(p.X - _relDownAt.X) > 8 || Math.Abs(p.Y - _relDownAt.Y) > 8)
            {
                _relMoved = true;
                _longPress.Stop();
            }
            SendRel(p);
        }

        void TouchUp(Point p)
        {
            if (!_touchActive) return;
            _touchActive = false;
            if (Seek)
            {
                SeekTo(p, false);
                SetButtons(_buttons & ~1);
                return;
            }
            if (!Relative)
            {
                SendAbsMove(p);
                SetButtons(_buttons & ~1);
                return;
            }
            _longPress.Stop();
            if (_relDragging)
                SetButtons(_buttons & ~1);
            else if (!_relMoved && _clock.ElapsedMilliseconds - _relDownTime < 300)
            {
                SetButtons(_buttons | 1);
                SetButtons(_buttons & ~1);
            }
            _relDragging = false;
        }

        void OnLongPress()
        {
            _longPress.Stop();
            if (!_touchActive || _relMoved || !Relative) return;
            _relDragging = true;
            SetButtons(_buttons | 1);
        }

        // ---- a real mouse works too (hover, right-click = Android "back", wheel = scroll) ----

        static int Bit(MouseButtons b)
        {
            switch (b)
            {
                case MouseButtons.Left: return 1;
                case MouseButtons.Right: return 2;
                case MouseButtons.Middle: return 4;
            }
            return 0;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            TakeKeyboard();
            if (TouchScreen)
            {
                // Left button = one finger; right button stays a mouse click (Android: Back).
                if (e.Button == MouseButtons.Left) FingerDown(-1, e.Location);
                else SetButtons(_buttons | Bit(e.Button));
                return;
            }
            if (Seek) SeekTo(e.Location, _buttons == 0); // re-anchor on the first button
            else if (Relative) _relLast = e.Location;
            else SendAbsMove(e.Location);
            SetButtons(_buttons | Bit(e.Button));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_touchActive) return;
            if (TouchScreen)
            {
                if ((e.Button & MouseButtons.Left) != 0) FingerMove(-1, e.Location);
                return;
            }
            if (Seek)
            {
                // Only while a button is down. Hover moves used to be sent too, and Android's
                // pointer acceleration made the phone's cursor drift away from the Windows one.
                if (_buttons != 0) SeekTo(e.Location, false);
            }
            else if (Relative) SendRel(e.Location);
            else SendAbsMove(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (TouchScreen && e.Button == MouseButtons.Left)
            {
                FingerUp(-1, e.Location);
                return;
            }
            if (Seek && _buttons == Bit(e.Button)) SeekTo(e.Location, false);
            SetButtons(_buttons & ~Bit(e.Button));
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            if (Relative) _relLast = PointToClient(Cursor.Position);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var ss = Session;
            if (ss == null) return;
            int steps = e.Delta / 120;
            if (steps == 0) steps = Math.Sign(e.Delta);
            double nx, ny;
            ss.MapToDevice(_lastU, _lastV, out nx, out ny);
            ss.Send(ss.Protocol.Wheel(_buttons, nx, ny, steps, UsesRelDevice), false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _longPress.Dispose();
                _overlay.Dispose();
                _statsFont.Dispose();
                _msgFont.Dispose();
                lock (_frameLock)
                {
                    if (_frame != null) _frame.Dispose();
                    _frame = null;
                }
            }
            base.Dispose(disposing);
        }
    }
}
