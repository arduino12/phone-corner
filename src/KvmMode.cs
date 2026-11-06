using System;
using System.Drawing;

namespace PhoneCorner
{
    /// <summary>
    /// KVM mode: no developer mode needed. The phone's HDMI output (USB-C dock, screen mirroring)
    /// goes into an ESPKVM/PiKVM; the KVM's USB HID port goes back into the dock, so the phone
    /// sees a USB mouse. This window shows the KVM's video and turns touches into mouse events.
    /// </summary>
    internal sealed class KvmMode : IPhoneMode
    {
        readonly Settings _s;
        readonly System.Windows.Forms.Timer _redock = new System.Windows.Forms.Timer { Interval = 1000 };
        KvmWindow _win;
        KvmSession _session;
        double _aspect;
        bool _hidden;
        volatile string _status = "Starting…";

        public event Action StatusChanged;

        public KvmMode(Settings s)
        {
            _s = s;
            // Never leave a typed-in password in plain text on disk.
            if (!string.IsNullOrEmpty(s.KvmPassword) && !s.KvmPassword.StartsWith("dpapi:"))
            {
                s.KvmPassword = Secrets.Protect(s.KvmPassword);
                s.Save();
            }
            _aspect = s.KvmPhoneAspect > 0 ? s.KvmPhoneAspect : 1080.0 / 2340.0;
            _redock.Tick += (o, e) => Place();
        }

        public string Name { get { return _session != null ? "KVM (" + _session.Name + ")" : "KVM"; } }

        public string Status
        {
            get
            {
                var ss = _session;
                string st = _status;
                if (ss != null && ss.Fps > 0) st += " · " + Math.Round(ss.Fps) + " fps";
                return st;
            }
        }

        public void Start()
        {
            KvmTls.Install(_s);
            _win = new KvmWindow(_s);
            _win.Show();
            Place();
            _redock.Start();
            Connect();
        }

        void Connect()
        {
            try
            {
                _session = new KvmSession(_s);
            }
            catch (KvmException ex)
            {
                SetStatus(ex.Message);
                return;
            }
            _win.Session = _session;
            _session.FrameReady += _win.PushFrame;
            _session.ContentAspectChanged += a => OnUi(() => { _aspect = a; Place(); });
            _session.StatusChanged += () =>
            {
                SetStatus(_session == null ? _status : _session.Status);
            };
            _session.Start();
        }

        void SetStatus(string s)
        {
            _status = s;
            OnUi(() => { if (_win != null) _win.StatusText = s; });
            var h = StatusChanged;
            if (h != null) h();
        }

        void OnUi(Action a)
        {
            var w = _win;
            if (w == null || w.IsDisposed || !w.IsHandleCreated) return;
            if (w.InvokeRequired)
            {
                try { w.BeginInvoke(a); } catch (InvalidOperationException) { }
            }
            else a();
        }

        bool _dragging;

        public bool IsHidden { get { return _hidden; } }

        public Rectangle CurrentRect
        {
            get { return _win == null || _win.IsDisposed || _hidden ? Rectangle.Empty : _win.Bounds; }
        }

        public void SetDragging(bool dragging)
        {
            _dragging = dragging;
        }

        public void MoveTo(Point p)
        {
            if (_win == null || _win.IsDisposed) return;
            Native.SetWindowPos(_win.Handle, Native.HWND_TOPMOST, p.X, p.Y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        void Place()
        {
            if (_win == null || _win.IsDisposed || _hidden || _dragging) return;
            Rectangle r = Target();
            if (_win.Bounds != r)
            {
                Native.SetWindowPos(_win.Handle, Native.HWND_TOPMOST, r.X, r.Y, r.Width, r.Height, Native.SWP_NOACTIVATE);
                Placement.Shape(_win.Handle, _s, r.Size);
            }
            if (_session != null) _session.SetOutputSize(r.Size);
        }

        public void ToggleVisible()
        {
            if (_win == null) return;
            _hidden = !_hidden;
            if (_hidden) _win.Hide();
            else
            {
                Native.ShowWindow(_win.Handle, Native.SW_SHOWNOACTIVATE);
                Place();
            }
        }

        public void Reconnect()
        {
            if (_session != null)
            {
                _session.Dispose();
                _session = null;
            }
            _win.Session = null;
            Connect();
            Place();
        }

        public void Relayout()
        {
            if (_win != null && !_win.IsDisposed)
            {
                Rectangle r = Target();
                Placement.Shape(_win.Handle, _s, r.Size);
            }
            Place();
        }

        /// <summary>Pixel-perfect mode shows the capture's phone pixels 1:1 (e.g. 354×768 from a 1024×768 capture).</summary>
        Rectangle Target()
        {
            return Placement.Compute(_s, _aspect, _session != null ? _session.CropSize : Size.Empty);
        }

        public void Dispose()
        {
            _redock.Stop();
            _redock.Dispose();
            if (_session != null) _session.Dispose();
            _session = null;
            if (_win != null) _win.Dispose();
            _win = null;
        }
    }
}
