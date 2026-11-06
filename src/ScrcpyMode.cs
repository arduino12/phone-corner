using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace PhoneCorner
{
    internal interface IPhoneMode : IDisposable
    {
        string Name { get; }
        string Status { get; }
        event Action StatusChanged;
        void Start();
        void ToggleVisible();
        void Reconnect();
        /// <summary>Settings that affect placement changed; re-dock now.</summary>
        void Relayout();

        /// <summary>Screen rectangle of the phone window, or Empty when there is none / it is hidden.</summary>
        Rectangle CurrentRect { get; }
        bool IsHidden { get; }
        /// <summary>While true the mode stops snapping its window back to the corner.</summary>
        void SetDragging(bool dragging);
        void MoveTo(Point topLeft);
    }

    /// <summary>
    /// ADB mode: runs scrcpy (video + real multi-touch over adb) and keeps its borderless window
    /// docked in the screen corner with rounded corners. Needs USB debugging on the phone.
    /// </summary>
    internal sealed class ScrcpyMode : IPhoneMode
    {
        const string WindowTitle = "PhoneCorner";

        readonly Settings _s;
        readonly System.Windows.Forms.Timer _dockTimer;
        readonly AutoResetEvent _wake = new AutoResetEvent(false);
        Thread _worker;
        volatile bool _stopping;
        volatile bool _restartRequested;

        readonly object _gate = new object();
        Process _proc;

        // UI-thread state
        IntPtr _hwnd;
        double _aspect = 1080.0 / 2340.0; // width / height of the mirrored content
        Size _shapedSize;
        bool _hidden;

        volatile string _status = "Starting…";
        volatile int _fps;
        volatile string _transport = "";

        public event Action StatusChanged;

        public ScrcpyMode(Settings s)
        {
            _s = s;
            _dockTimer = new System.Windows.Forms.Timer { Interval = 150 };
            _dockTimer.Tick += delegate { DockTick(); };
        }

        public string Name { get { return "ADB (scrcpy)"; } }

        public string Status
        {
            get
            {
                string st = _status;
                if (_fps > 0) st += " · " + _fps + " fps";
                return st;
            }
        }

        public void Start()
        {
            _dockTimer.Start();
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "scrcpy-lifecycle" };
            _worker.Start();
        }

        void SetStatus(string s)
        {
            if (_status == s) return;
            _status = s;
            Log.Write("adb: " + s);
            var h = StatusChanged;
            if (h != null) h();
        }

        // ------------------------------------------------------------------ lifecycle (worker thread)

        void WorkerLoop()
        {
            while (!_stopping)
            {
                try
                {
                    RunOnce();
                }
                catch (Exception ex)
                {
                    Log.Write("adb: worker error: " + ex);
                }
                if (_stopping) break;
                // Back off before the next attempt, unless someone asked for an immediate reconnect.
                _wake.WaitOne(_restartRequested ? 0 : 3000);
                _restartRequested = false;
            }
        }

        void RunOnce()
        {
            string scrcpy = FindScrcpy();
            if (scrcpy == null)
            {
                SetStatus("scrcpy not found — install it: winget install --exact Genymobile.scrcpy");
                _wake.WaitOne(10000);
                return;
            }
            string dir = Path.GetDirectoryName(scrcpy);
            string adbPath = File.Exists(Path.Combine(dir, "adb.exe")) ? Path.Combine(dir, "adb.exe") : "adb";
            var adb = new Adb(adbPath);

            SetStatus("Looking for the phone…");
            AdbDevice dev = PickDevice(adb);
            if (dev == null)
            {
                SetStatus(_s.Connection == "usb"
                    ? "Phone not found — plug it in by USB (USB debugging on)"
                    : "Phone not found — plug in USB once, or turn on Wireless debugging");
                return;
            }

            RestoreDisplayIfNeeded(adb, dev.Serial);
            double a = adb.DisplayAspect(dev.Serial);
            if (a > 0) _aspect = a;
            _transport = dev.IsNetwork ? "Wi-Fi" : "USB";

            // Pixel-perfect: the window shows the phone's pixels 1:1. If the phone's resolution is
            // taller than the screen, the phone renders at the window's size instead (wm size +
            // proportional wm density, so the layout stays the same), restored when we stop.
            _pixelSize = Size.Empty;
            string restoreCmd = null;
            bool pixelPerfect = _s.SizePercent <= 0;
            if (pixelPerfect)
            {
                var wm = adb.ReadDisplay(dev.Serial);
                if (wm != null)
                {
                    Size fit = Placement.MaxFit(_s, wm.Width / (double)wm.Height);
                    if (wm.Width <= fit.Width && wm.Height <= fit.Height)
                    {
                        _pixelSize = new Size(wm.Width, wm.Height);
                    }
                    else
                    {
                        int density = (int)Math.Round(wm.Density * fit.Width / (double)wm.Width);
                        restoreCmd = (wm.SizeOverride == null ? "wm size reset" : "wm size " + wm.SizeOverride) + "; " +
                                     (wm.DensityOverride == null ? "wm density reset" : "wm density " + wm.DensityOverride);
                        _s.WmRestore = dev.Serial + "|" + restoreCmd;
                        _s.Save();
                        adb.Shell(dev.Serial, "wm size " + fit.Width + "x" + fit.Height, 8000);
                        adb.Shell(dev.Serial, "wm density " + density, 8000);
                        Log.Write("adb: pixel-perfect: phone renders at " + fit.Width + "x" + fit.Height + " @ " + density + " dpi (was " +
                                  wm.Width + "x" + wm.Height + " @ " + wm.Density + ")");
                        _pixelSize = fit;
                    }
                    _aspect = _pixelSize.Width / (double)_pixelSize.Height;
                }
            }

            Rectangle r = Placement.Compute(_s, _aspect, _pixelSize);
            var args = new System.Collections.Generic.List<string>
            {
                "-s", Quote(dev.Serial),
                "--window-title=" + WindowTitle,
                "--window-borderless",
                "--always-on-top",
                "--window-x=" + r.X, "--window-y=" + r.Y,
                "--window-height=" + r.Height,
                "--print-fps",
                "--stay-awake",
            };
            if (!_s.Audio) args.Add("--no-audio");
            if (_s.TurnScreenOff) args.Add("--turn-screen-off");
            if (string.Equals(_s.Keyboard, "uhid", StringComparison.OrdinalIgnoreCase)) args.Add("--keyboard=uhid");
            if (pixelPerfect)
            {
                // Video = the phone's display = the window: nothing is scaled anywhere.
            }
            else if (_s.MaxSize < 0)
            {
                // Phone encodes at the window's size: 1:1 pixels, nothing for the PC to shrink.
                args.Add("--max-size=" + Math.Max(r.Width, r.Height));
            }
            else
            {
                if (_s.MaxSize > 0) args.Add("--max-size=" + _s.MaxSize);
                // Direct3D shrinks without mipmaps (jagged text); OpenGL builds mipmaps.
                args.Add("--render-driver=opengl");
            }
            if (_s.MaxFps > 0) args.Add("--max-fps=" + _s.MaxFps);
            if (!string.IsNullOrEmpty(_s.VideoBitRate)) args.Add("--video-bit-rate=" + _s.VideoBitRate);
            if (!string.IsNullOrEmpty(_s.ExtraScrcpyArgs)) args.Add(_s.ExtraScrcpyArgs);

            var psi = new ProcessStartInfo(scrcpy, string.Join(" ", args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = dir,
            };
            psi.EnvironmentVariables["ADB"] = adbPath;
            Log.Write("adb: starting " + scrcpy + " " + psi.Arguments);

            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += OnScrcpyOutput;
            p.ErrorDataReceived += OnScrcpyOutput;
            p.Start();
            KillWithUs.Add(p);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            lock (_gate) _proc = p;
            _fps = 0;
            SetStatus("Connected over " + _transport + " (" + (dev.Model ?? dev.Serial).Replace('_', ' ') + ")");
            if (restoreCmd != null)
            {
                // Runs on the phone, outside adb's session: undoes the override once scrcpy's server
                // is gone, even if the cable is pulled or this app is killed. ("Serve[r]" keeps
                // pgrep from matching this watcher's own command line.)
                adb.Shell(dev.Serial, "\"setsid sh -c 'sleep 8; while pgrep -f genymobile.scrcpy.Serve[r] >/dev/null; do sleep 2; done; " +
                                      restoreCmd + "' </dev/null >/dev/null 2>&1 &\"", 8000);
            }

            while (!p.HasExited && !_stopping && !_restartRequested)
                _wake.WaitOne(250);

            if (!p.HasExited) CloseGracefully(p);
            Log.Write("adb: scrcpy exited with code " + SafeExitCode(p));
            lock (_gate) _proc = null;
            _fps = 0;
            if (restoreCmd != null) RestoreDisplayIfNeeded(adb, dev.Serial);
            if (!_stopping) SetStatus("Disconnected — retrying…");
            p.Dispose();
        }

        Size _pixelSize = Size.Empty; // pixel-perfect video size, portrait; Empty when not pixel-perfect

        /// <summary>Undo a pixel-perfect display override left on this phone (normal stop or after a crash).</summary>
        void RestoreDisplayIfNeeded(Adb adb, string serial)
        {
            string w = _s.WmRestore ?? "";
            int bar = w.IndexOf('|');
            if (bar <= 0 || w.Substring(0, bar) != serial) return;
            string cmd = w.Substring(bar + 1);
            string o = adb.Shell(serial, "\"" + cmd + "\"", 8000);
            if (o.Contains("error"))
            {
                Log.Write("adb: could not restore the phone's display yet: " + o.Trim());
                return;
            }
            Log.Write("adb: restored the phone's display (" + cmd + ")");
            _s.WmRestore = "";
            _s.Save();
        }

        AdbDevice PickDevice(Adb adb)
        {
            var devs = adb.Devices().Where(d => d.State == "device").ToList();
            AdbDevice usb = devs.FirstOrDefault(d => !d.IsNetwork);
            AdbDevice net = devs.FirstOrDefault(d => d.IsNetwork);
            string mode = (_s.Connection ?? "auto").ToLowerInvariant();

            if (usb != null)
            {
                // Learn the Wi-Fi address while we have a cable, so a later unplug keeps working.
                if (_s.PrepareWifiOverUsb && net == null && mode != "usb")
                {
                    string addr = adb.PrepareWifi(usb.Serial);
                    if (addr != null && addr != _s.WifiAddress) { _s.WifiAddress = addr; _s.Save(); }
                    devs = adb.Devices().Where(d => d.State == "device").ToList();
                    usb = devs.FirstOrDefault(d => !d.IsNetwork) ?? usb;
                    net = devs.FirstOrDefault(d => d.IsNetwork);
                }
                if (mode != "wifi") return usb;
            }
            if (mode == "usb") return null;
            if (net != null) return net;

            if (!string.IsNullOrEmpty(_s.WifiAddress) && adb.Connect(_s.WifiAddress)) return Refind(adb);
            if (adb.ConnectViaMdns()) return Refind(adb);
            return null;
        }

        static AdbDevice Refind(Adb adb)
        {
            return adb.Devices().FirstOrDefault(d => d.State == "device" && d.IsNetwork);
        }

        void OnScrcpyOutput(object sender, DataReceivedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            var m = Regex.Match(e.Data, @"(\d+) fps");
            if (m.Success)
            {
                int f = int.Parse(m.Groups[1].Value);
                if (f != _fps) { _fps = f; var h = StatusChanged; if (h != null) h(); }
                return;
            }
            Log.Write("scrcpy: " + e.Data);
        }

        string FindScrcpy()
        {
            if (!string.IsNullOrEmpty(_s.ScrcpyPath) && File.Exists(_s.ScrcpyPath)) return _s.ScrcpyPath;

            string local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scrcpy", "scrcpy.exe");
            if (File.Exists(local)) return local;

            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    string c = Path.Combine(d.Trim(), "scrcpy.exe");
                    if (d.Trim().Length > 0 && File.Exists(c)) return c;
                }
                catch (ArgumentException) { }
            }

            // winget installs into a versioned folder and only adds it to PATH for new shells.
            string pkgs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(pkgs))
            {
                var hit = Directory.GetDirectories(pkgs, "Genymobile.scrcpy*")
                    .SelectMany(p => Directory.GetFiles(p, "scrcpy.exe", SearchOption.AllDirectories))
                    .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                    .FirstOrDefault();
                if (hit != null) return hit;
            }
            return null;
        }

        void CloseGracefully(Process p)
        {
            // WM_CLOSE lets scrcpy restore the phone (screen on, stay-awake off) before it exits.
            IntPtr h = FindWindowFor(p.Id);
            if (h != IntPtr.Zero) Native.PostMessage(h, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            if (!p.WaitForExit(3000))
            {
                try { p.Kill(); } catch (Exception) { }
            }
        }

        static string SafeExitCode(Process p)
        {
            try { return p.ExitCode.ToString(); } catch (Exception) { return "?"; }
        }

        static string Quote(string s) { return "\"" + s + "\""; }

        // ------------------------------------------------------------------ docking (UI thread)

        static IntPtr FindWindowFor(int pid)
        {
            IntPtr found = IntPtr.Zero;
            Native.EnumWindows((h, l) =>
            {
                uint wpid;
                Native.GetWindowThreadProcessId(h, out wpid);
                if (wpid == pid && Native.GetTitle(h) == WindowTitle) { found = h; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        void DockTick()
        {
            Process p;
            lock (_gate) p = _proc;
            if (p == null) { _hwnd = IntPtr.Zero; return; }

            if (_hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd))
            {
                int pid;
                try { if (p.HasExited) return; pid = p.Id; } catch (Exception) { return; }
                _hwnd = FindWindowFor(pid);
                if (_hwnd == IntPtr.Zero || !Native.IsWindowVisible(_hwnd)) { _hwnd = IntPtr.Zero; return; }
                _shapedSize = Size.Empty;
                if (_s.HideFromTaskbar) Placement.MakeToolWindow(_hwnd);
                if (_hidden) Native.ShowWindow(_hwnd, Native.SW_HIDE);
                Log.Write("adb: docking scrcpy window 0x" + _hwnd.ToString("X"));
            }
            if (_hidden || _dragging) return;

            Native.RECT r;
            if (!Native.GetWindowRect(_hwnd, out r) || r.Width <= 0 || r.Height <= 0) return;

            // scrcpy resizes its window when the phone rotates; follow the new orientation.
            bool windowLandscape = r.Width > r.Height;
            bool contentLandscape = _aspect > 1.0;
            if (windowLandscape != contentLandscape && Math.Abs(r.Width - r.Height) > 8) _aspect = 1.0 / _aspect;

            Size px = _pixelSize;
            if (!px.IsEmpty && _aspect > 1.0) px = new Size(px.Height, px.Width);
            Rectangle t = Placement.Compute(_s, _aspect, px);
            bool sizeOff = Math.Abs(r.Width - t.Width) > 1 || Math.Abs(r.Height - t.Height) > 1;
            if (sizeOff || r.Left != t.X || r.Top != t.Y)
            {
                Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, t.X, t.Y, t.Width, t.Height, Native.SWP_NOACTIVATE);
            }
            if (t.Size != _shapedSize)
            {
                Placement.Shape(_hwnd, _s, t.Size);
                _shapedSize = t.Size;
            }
        }

        public void ToggleVisible()
        {
            _hidden = !_hidden;
            if (_hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd)) return;
            if (_hidden)
            {
                Native.ShowWindow(_hwnd, Native.SW_HIDE);
            }
            else
            {
                Native.ShowWindow(_hwnd, Native.SW_SHOWNOACTIVATE);
                Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
        }

        public void Relayout()
        {
            _shapedSize = Size.Empty;
            DockTick();
        }

        bool _dragging;

        public bool IsHidden { get { return _hidden; } }

        public Rectangle CurrentRect
        {
            get
            {
                Native.RECT r;
                if (_hidden || _hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd) || !Native.GetWindowRect(_hwnd, out r)) return Rectangle.Empty;
                return new Rectangle(r.Left, r.Top, r.Width, r.Height);
            }
        }

        public void SetDragging(bool dragging)
        {
            _dragging = dragging;
        }

        public void MoveTo(Point p)
        {
            if (_hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd)) return;
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, p.X, p.Y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        public void Reconnect()
        {
            _restartRequested = true;
            _wake.Set();
        }

        public void Dispose()
        {
            _stopping = true;
            _dockTimer.Stop();
            _wake.Set();
            Process p;
            lock (_gate) p = _proc;
            if (p != null && !p.HasExited) CloseGracefully(p);
            if (_worker != null) _worker.Join(5000);
            _dockTimer.Dispose();
        }
    }
}
