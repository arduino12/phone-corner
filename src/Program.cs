using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: System.Reflection.AssemblyTitle("Phone Corner")]
[assembly: System.Reflection.AssemblyVersion("1.1.5.0")]

namespace PhoneCorner
{
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            bool fresh;
            using (var mutex = new Mutex(true, "PhoneCorner.SingleInstance", out fresh))
            {
                if (!fresh) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => Log.Write("ui: " + e.Exception);
                Log.Write("---- Phone Corner starting");
                Application.Run(new TrayApp());
            }
        }
    }

    internal sealed class TrayApp : ApplicationContext
    {
        const int HotkeyId = 1;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        Settings _s;
        readonly NotifyIcon _tray;
        readonly Control _ui;
        readonly HotkeyWindow _hotkeyWindow;
        IPhoneMode _mode;

        public TrayApp()
        {
            _s = Settings.Load();
            _ui = new Control();
            _ui.CreateControl(); // gives us a UI-thread handle to marshal worker callbacks onto

            _tray = new NotifyIcon
            {
                Icon = MakeIcon(),
                Text = "Phone Corner",
                Visible = true,
                ContextMenuStrip = new ContextMenuStrip(),
            };
            _tray.ContextMenuStrip.Opening += (s, e) => { BuildMenu(); e.Cancel = false; };
            _tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleVisible(); };

            _hotkeyWindow = new HotkeyWindow(ToggleVisible);
            RegisterHotkey();
            StartMode();
            BuildMenu();
            _toolbar = new PhoneToolbar(() => _s, () => _mode, () => _door, ConfirmAndExit, OnDragEnd);
            _toolbar.Show();
        }

        PhoneToolbar _toolbar;

        void ConfirmAndExit()
        {
            var answer = MessageBox.Show(_toolbar,
                "Close Phone Corner?\n\nThe phone window goes away until you start Phone Corner again.",
                "Phone Corner", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (answer == DialogResult.Yes) ExitApp();
        }

        /// <summary>The phone was dropped somewhere: snap to the nearest corner of that screen.</summary>
        void OnDragEnd(Point center)
        {
            var screen = Screen.FromPoint(center);
            var w = screen.WorkingArea;
            string oldMonitor = _s.Monitor;
            _s.Corner = (center.Y < w.Top + w.Height / 2 ? "top" : "bottom") + "-" + (center.X < w.Left + w.Width / 2 ? "left" : "right");
            _s.Monitor = screen.Primary ? "primary" : screen.DeviceName;
            _s.Save();
            if (_mode == null) return;
            _mode.SetDragging(false);
            _mode.Relayout();
            if (_s.Monitor != oldMonitor) ReconnectIfMatchingWindow();
        }

        /// <summary>In "match window" resolution the phone encodes at the window size, so a new size needs a new stream.</summary>
        void ReconnectIfMatchingWindow()
        {
            if (_mode != null && _s.Mode != "kvm" && _s.MaxSize < 0) _mode.Reconnect();
        }

        // ------------------------------------------------------------------ mode lifecycle

        /// <summary>PicoKVM / JetKVM-style devices stream WebRTC only and run in a WebView2.</summary>
        static bool IsPico(Settings s)
        {
            return string.Equals(s.KvmType, "picokvm", StringComparison.OrdinalIgnoreCase);
        }

        void StartMode()
        {
            StopMode();
            if (string.Equals(_s.Mode, "kvm", StringComparison.OrdinalIgnoreCase))
                _mode = IsPico(_s) ? (IPhoneMode)new PicoKvmMode(_s) : new KvmMode(_s);
            else
                _mode = new ScrcpyMode(_s);
            _mode.StatusChanged += () =>
            {
                if (_ui.IsHandleCreated) _ui.BeginInvoke((Action)UpdateTooltip);
            };
            _mode.Start();
            UpdateTooltip();
            StartDoor();
        }

        DoorClient _door;

        /// <summary>The cell's door controls exist only for a PicoKVM with a door token set.</summary>
        void StartDoor()
        {
            if (_door != null) { _door.Dispose(); _door = null; }
            if (!string.Equals(_s.Mode, "kvm", StringComparison.OrdinalIgnoreCase) || !IsPico(_s)) return;
            if (string.IsNullOrEmpty(_s.KvmDoorToken)) return;
            if (!_s.KvmDoorToken.StartsWith("dpapi:"))
            {
                _s.KvmDoorToken = Secrets.Protect(_s.KvmDoorToken);    // never leave it in plain text on disk
                _s.Save();
            }
            try
            {
                string url = (_s.KvmUrl ?? "").Trim();
                if (!url.Contains("://")) url = "http://" + url;
                _door = new DoorClient(new Uri(url).Host, _s.KvmDoorPort > 0 ? _s.KvmDoorPort : 7300, Secrets.Unprotect(_s.KvmDoorToken));
            }
            catch (Exception ex)
            {
                Log.Write("door: " + ex.Message);
            }
        }

        void StopMode()
        {
            if (_door != null) { _door.Dispose(); _door = null; }
            if (_mode == null) return;
            _mode.Dispose();
            _mode = null;
        }

        void UpdateTooltip()
        {
            if (_mode == null) return;
            string t = "Phone Corner — " + _mode.Status;
            _tray.Text = t.Length > 63 ? t.Substring(0, 62) + "…" : t;
        }

        void ToggleVisible()
        {
            if (_mode != null) _mode.ToggleVisible();
        }

        void ChangeAndSave(Action change, bool restart)
        {
            change();
            _s.Save();
            if (restart) StartMode();
            else if (_mode != null) _mode.Relayout();
        }

        // ------------------------------------------------------------------ menu

        void BuildMenu()
        {
            var m = _tray.ContextMenuStrip;
            m.Items.Clear();
            // The menu is rebuilt on every opening. Set its font and limits each time, so nothing
            // carried over from an earlier opening (a font rescaled for another monitor's
            // scaling, a very long status text) can make it grow over the screen.
            m.Font = SystemFonts.MenuFont;
            Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
            m.MaximumSize = new Size(Math.Max(320, area.Width / 2), area.Height);

            string statusText = _mode == null ? "—" : _mode.Name + ": " + _mode.Status;
            statusText = statusText.Replace('\r', ' ').Replace('\n', ' ');
            if (statusText.Length > 90) statusText = statusText.Substring(0, 89) + "…";
            var status = new ToolStripMenuItem(statusText) { Enabled = false };
            m.Items.Add(status);
            if (_door != null)
            {
                string door = _door.Error != null ? "no link" : (_door.Door ?? "…");
                m.Items.Add(new ToolStripMenuItem("Cell door: " + door) { Enabled = false });
            }
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Item("Show / hide\t" + _s.Hotkey, ToggleVisible));
            m.Items.Add(Item("Reconnect", () => { if (_mode != null) _mode.Reconnect(); }));
            var pico = _mode as PicoKvmMode;
            if (pico != null) m.Items.Add(Item("Measure screen-to-PC delay (open http://<KVM address>/hive/latency on the phone)", pico.MeasureLatency));
            m.Items.Add(new ToolStripSeparator());

            var mode = new ToolStripMenuItem("Mode");
            mode.DropDownItems.Add(Radio("ADB — scrcpy (needs USB debugging)", _s.Mode != "kvm", () => ChangeAndSave(() => _s.Mode = "adb", true)));
            mode.DropDownItems.Add(Radio("KVM — HDMI capture + USB mouse (no developer mode)", _s.Mode == "kvm", () => ChangeAndSave(() => _s.Mode = "kvm", true)));
            m.Items.Add(mode);

            var size = new ToolStripMenuItem("Size");
            bool adbMode = _s.Mode != "kvm";
            size.DropDownItems.Add(Radio(adbMode
                    ? "Pixel-perfect 1:1 (phone renders at window size)"
                    : "Pixel-perfect 1:1 (capture pixels, no scaling)",
                _s.SizePercent <= 0, () =>
                {
                    bool was = _s.SizePercent <= 0;
                    ChangeAndSave(() => _s.SizePercent = 0, adbMode && !was);
                }));
            size.DropDownItems.Add(new ToolStripSeparator());
            foreach (int pct in new[] { 40, 50, 60, 70, 80, 90 })
            {
                int p = pct;
                size.DropDownItems.Add(Radio(p + "% of screen height", _s.SizePercent == p, () =>
                {
                    // Leaving ADB pixel-perfect needs a restart so the phone's display is restored.
                    bool leavingPixelPerfect = adbMode && _s.SizePercent <= 0;
                    ChangeAndSave(() => _s.SizePercent = p, leavingPixelPerfect);
                    if (!leavingPixelPerfect) ReconnectIfMatchingWindow();
                }));
            }
            m.Items.Add(size);

            var res = new ToolStripMenuItem("Resolution");
            if (_s.Mode == "kvm")
            {
                res.DropDownItems.Add(new ToolStripMenuItem("KVM: set by the HDMI capture (EDID); Size → Pixel-perfect shows it 1:1") { Enabled = false });
            }
            else if (_s.SizePercent <= 0)
            {
                res.DropDownItems.Add(new ToolStripMenuItem("Pixel-perfect: the phone renders at exactly the window's size") { Enabled = false });
            }
            else
            {
                res.DropDownItems.Add(Radio("Match window (sharpest, lowest latency)", _s.MaxSize < 0, () => ChangeAndSave(() => _s.MaxSize = -1, true)));
                foreach (int px in new[] { 1280, 1600, 1920 })
                {
                    int v = px;
                    res.DropDownItems.Add(Radio(v + " px (long side)", _s.MaxSize == v, () => ChangeAndSave(() => _s.MaxSize = v, true)));
                }
                res.DropDownItems.Add(Radio("Original (phone's native resolution)", _s.MaxSize == 0, () => ChangeAndSave(() => _s.MaxSize = 0, true)));
            }
            m.Items.Add(res);

            var corner = new ToolStripMenuItem("Corner");
            foreach (var c in new[] { "bottom-right", "bottom-left", "top-right", "top-left" })
            {
                string cc = c;
                corner.DropDownItems.Add(Radio(char.ToUpper(c[0]) + c.Substring(1).Replace('-', ' '), _s.Corner == c, () => ChangeAndSave(() => _s.Corner = cc, false)));
            }
            corner.DropDownItems.Add(new ToolStripSeparator());
            corner.DropDownItems.Add(Radio("Rounded (phone-like radius)", _s.CornerStyle == "region", () => ChangeAndSave(() => _s.CornerStyle = "region", false)));
            corner.DropDownItems.Add(Radio("Windows 11 rounding (small, smooth)", _s.CornerStyle == "dwm", () => ChangeAndSave(() => _s.CornerStyle = "dwm", false)));
            corner.DropDownItems.Add(Radio("Square", _s.CornerStyle == "none", () => ChangeAndSave(() => _s.CornerStyle = "none", false)));
            m.Items.Add(corner);

            if (Screen.AllScreens.Length > 1)
            {
                var mon = new ToolStripMenuItem("Monitor");
                mon.DropDownItems.Add(Radio("Primary", _s.Monitor == "primary", () => ChangeAndSave(() => _s.Monitor = "primary", false)));
                foreach (var sc in Screen.AllScreens)
                {
                    string name = sc.DeviceName;
                    mon.DropDownItems.Add(Radio(name.Replace(@"\\.\", "") + "  " + sc.Bounds.Width + "×" + sc.Bounds.Height,
                        _s.Monitor == name, () => ChangeAndSave(() => _s.Monitor = name, false)));
                }
                m.Items.Add(mon);
            }

            var adb = new ToolStripMenuItem("ADB options");
            foreach (var c in new[] { "auto", "usb", "wifi" })
            {
                string cc = c;
                string label = c == "auto" ? "Connect: USB if plugged, else Wi-Fi" : c == "usb" ? "Connect: USB only" : "Connect: Wi-Fi only";
                adb.DropDownItems.Add(Radio(label, _s.Connection == c, () => ChangeAndSave(() => _s.Connection = cc, true)));
            }
            adb.DropDownItems.Add(new ToolStripSeparator());
            adb.DropDownItems.Add(Check("Turn phone screen off while mirroring", _s.TurnScreenOff, () => ChangeAndSave(() => _s.TurnScreenOff = !_s.TurnScreenOff, true)));
            adb.DropDownItems.Add(Check("Play phone audio on the laptop", _s.Audio, () => ChangeAndSave(() => _s.Audio = !_s.Audio, true)));
            adb.DropDownItems.Add(new ToolStripSeparator());
            adb.DropDownItems.Add(Radio("Keyboard: physical (phone's languages, Hebrew OK)", _s.Keyboard == "uhid", () => ChangeAndSave(() => _s.Keyboard = "uhid", true)));
            adb.DropDownItems.Add(Radio("Keyboard: injected (English only)", _s.Keyboard != "uhid", () => ChangeAndSave(() => _s.Keyboard = "sdk", true)));
            if (!string.IsNullOrEmpty(_s.WifiAddress))
                adb.DropDownItems.Add(new ToolStripMenuItem("Wi-Fi address: " + _s.WifiAddress) { Enabled = false });
            m.Items.Add(adb);

            var kvm = new ToolStripMenuItem("KVM options");
            kvm.DropDownItems.Add(Radio("ESPKVM", _s.KvmType != "pikvm" && !IsPico(_s), () => ChangeAndSave(() => _s.KvmType = "espkvm", _s.Mode == "kvm")));
            kvm.DropDownItems.Add(Radio("PiKVM", _s.KvmType == "pikvm", () => ChangeAndSave(() => _s.KvmType = "pikvm", _s.Mode == "kvm")));
            kvm.DropDownItems.Add(Radio("PicoKVM / JetKVM (WebRTC, real touchscreen)", IsPico(_s), () => ChangeAndSave(() => _s.KvmType = "picokvm", _s.Mode == "kvm")));
            kvm.DropDownItems.Add(new ToolStripSeparator());
            kvm.DropDownItems.Add(Radio("Pointer: real touchscreen, multi-touch (ESPKVM touch firmware)", _s.KvmPointer == "touchscreen", () => ChangeAndSave(() => _s.KvmPointer = "touchscreen", false)));
            kvm.DropDownItems.Add(Radio("Pointer: tap where you touch via mouse (stock KVM firmware)", _s.KvmPointer == "touch", () => ChangeAndSave(() => _s.KvmPointer = "touch", false)));
            kvm.DropDownItems.Add(Radio("Pointer: absolute USB mouse (PC / DeX; Android ignores it)", _s.KvmPointer == "absolute", () => ChangeAndSave(() => _s.KvmPointer = "absolute", false)));
            kvm.DropDownItems.Add(Radio("Pointer: trackpad", _s.KvmPointer == "relative", () => ChangeAndSave(() => _s.KvmPointer = "relative", false)));
            kvm.DropDownItems.Add(new ToolStripSeparator());
            kvm.DropDownItems.Add(Check("Crop black bars around the phone", _s.KvmAutoCrop, () => ChangeAndSave(() => _s.KvmAutoCrop = !_s.KvmAutoCrop, false)));
            kvm.DropDownItems.Add(Check("Show performance stats", _s.ShowStats, () => ChangeAndSave(() => _s.ShowStats = !_s.ShowStats, false)));
            kvm.DropDownItems.Add(new ToolStripSeparator());
            kvm.DropDownItems.Add(Check("Play the phone's sound here (KVM USB audio firmware)", _s.KvmAudioOut, () => ChangeAndSave(() => _s.KvmAudioOut = !_s.KvmAudioOut, false)));
            kvm.DropDownItems.Add(Check("Phone may use this laptop's microphone (only while it records)", _s.KvmMic, () => ChangeAndSave(() => _s.KvmMic = !_s.KvmMic, false)));
            kvm.DropDownItems.Add(Check("Phone may use this laptop's camera (adds a USB camera; hive KVM app)", _s.KvmCamera, () => ChangeAndSave(() => _s.KvmCamera = !_s.KvmCamera, false)));
            kvm.DropDownItems.Add(new ToolStripMenuItem("Address: " + (string.IsNullOrEmpty(_s.KvmUrl) ? "(not set — Edit settings)" : _s.KvmUrl)) { Enabled = false });
            m.Items.Add(kvm);

            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Check("Start with Windows", IsAutostart(), ToggleAutostart));
            m.Items.Add(Item("Edit settings…", () => Process.Start("notepad.exe", "\"" + Settings.FilePath + "\"")));
            m.Items.Add(Item("Reload settings", () => { _s = Settings.Load(); RegisterHotkey(); StartMode(); }));
            m.Items.Add(Item("Open log", () => Process.Start("notepad.exe", "\"" + Log.FilePath + "\"")));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Item("Exit", ExitApp));
        }

        static ToolStripMenuItem Item(string text, Action a)
        {
            var i = new ToolStripMenuItem(text);
            i.Click += (s, e) => a();
            return i;
        }

        static ToolStripMenuItem Radio(string text, bool on, Action a)
        {
            var i = Item(text, a);
            i.Checked = on;
            return i;
        }

        static ToolStripMenuItem Check(string text, bool on, Action a)
        {
            return Radio(text, on, a);
        }

        // ------------------------------------------------------------------ hotkey / autostart

        void RegisterHotkey()
        {
            Native.UnregisterHotKey(_hotkeyWindow.Handle, HotkeyId);
            uint mods, vk;
            if (!ParseHotkey(_s.Hotkey, out mods, out vk))
            {
                Log.Write("hotkey: cannot parse '" + _s.Hotkey + "'");
                return;
            }
            if (!Native.RegisterHotKey(_hotkeyWindow.Handle, HotkeyId, mods | Native.MOD_NOREPEAT, vk))
                Log.Write("hotkey: " + _s.Hotkey + " is already taken by another app");
        }

        static bool ParseHotkey(string text, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrEmpty(text)) return false;
            foreach (var raw in text.Split('+'))
            {
                string p = raw.Trim();
                switch (p.ToLowerInvariant())
                {
                    case "ctrl": case "control": mods |= Native.MOD_CONTROL; break;
                    case "alt": mods |= Native.MOD_ALT; break;
                    case "shift": mods |= Native.MOD_SHIFT; break;
                    case "win": mods |= Native.MOD_WIN; break;
                    default:
                        Keys k;
                        if (!Enum.TryParse(p, true, out k)) return false;
                        vk = (uint)k;
                        break;
                }
            }
            return vk != 0;
        }

        static bool IsAutostart()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue("PhoneCorner") != null;
        }

        static void ToggleAutostart()
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (k.GetValue("PhoneCorner") != null) k.DeleteValue("PhoneCorner");
                else k.SetValue("PhoneCorner", "\"" + Application.ExecutablePath + "\"");
            }
        }

        void ExitApp()
        {
            if (_toolbar != null) { _toolbar.Dispose(); _toolbar = null; }
            StopMode();
            Native.UnregisterHotKey(_hotkeyWindow.Handle, HotkeyId);
            _hotkeyWindow.DestroyHandle();
            _tray.Visible = false;
            _tray.Dispose();
            ExitThread();
        }

        static Icon MakeIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var body = RoundRect(new RectangleF(8, 1, 16, 30), 4))
                    using (var screen = RoundRect(new RectangleF(10, 4, 12, 22), 2))
                    {
                        g.FillPath(new SolidBrush(Color.FromArgb(255, 32, 38, 46)), body);
                        g.FillPath(new SolidBrush(Color.FromArgb(255, 86, 180, 255)), screen);
                        g.DrawPath(new Pen(Color.FromArgb(255, 210, 220, 230), 1.2f), body);
                    }
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        internal static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        sealed class HotkeyWindow : NativeWindow
        {
            readonly Action _onHotkey;

            public HotkeyWindow(Action onHotkey)
            {
                _onHotkey = onHotkey;
                CreateHandle(new CreateParams());
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == Native.WM_HOTKEY) _onHotkey();
                base.WndProc(ref m);
            }
        }
    }
}
