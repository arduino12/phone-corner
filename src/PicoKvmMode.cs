using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PhoneCorner
{
    /// <summary>
    /// KVM mode for Luckfox PicoKVM / JetKVM-style devices. They only send H.264 over WebRTC, so the
    /// device's own web page runs in a WebView2 (Edge) control: it decodes the video and turns
    /// touches into the device's USB touchscreen. A script injected into the page hides everything
    /// except the video and crops it to the phone.
    /// Set the device's input mode to "Touch Screen" once, in its web interface.
    /// </summary>
    internal sealed class PicoKvmMode : IPhoneMode
    {
        readonly Settings _s;
        readonly Timer _redock = new Timer { Interval = 1000 };
        PicoWindow _win;
        WebView2 _web;
        double _aspect;
        Size _cropPx = Size.Empty;
        bool _hidden, _dragging;
        string _status = "Starting…";
        double _fps, _latency;
        // The runtime from which everything here works as intended: popovers came with 114. Older
        // ones get a plainer layout; before 102 they cannot accept the KVM's own certificate.
        const int GoodRuntime = 114;
        string _note = "";
        bool _ready;        // the page's script is registered; without it the page must not be opened
        readonly EscHold _esc;

        public event Action StatusChanged;

        public PicoKvmMode(Settings s)
        {
            _s = s;
            _aspect = s.KvmPhoneAspect > 0 ? s.KvmPhoneAspect : 1080.0 / 2340.0;
            _redock.Tick += (o, e) => { Place(); Watchdog(); };
            _esc = new EscHold(() => _win == null || _win.IsDisposed ? IntPtr.Zero : _win.Handle,
                () => Page("window.__pcEsc && window.__pcEsc()"),
                () => Page("document.exitPointerLock()"));
        }

        DateTime _lastVideo = DateTime.UtcNow, _lastReload = DateTime.UtcNow;
        bool _linkUp;       // the KVM answered the page within the last seconds
        bool _kvmReady;     // ...and said it has a picture from the phone
        // The KVM serves one viewer. When another one connects, this page is told so and stops.
        // Reloading then would throw the other viewer out, who would do the same to us, for ever.
        bool _taken;
        DateTime _lastStats = DateTime.UtcNow;      // last report of any kind from the page

        /// <summary>
        /// After the KVM restarts or drops the session its page can sit on an error screen for
        /// good. With no video for a while, load the page again (and keep trying, spaced out).
        /// </summary>
        void Watchdog()
        {
            if (!_ready || _web == null || _web.CoreWebView2 == null || _hidden) return;
            DateTime now = DateTime.UtcNow;
            if ((now - _lastVideo).TotalSeconds < 12) return;       // _lastVideo: last report of frames from the page
            _fps = 0;
            if (_taken && (now - _lastStats).TotalSeconds < 8) return;
            // A page that stopped reporting is as good as disconnected.
            bool link = _linkUp && (now - _lastStats).TotalSeconds < 8;
            // The KVM answers and has no picture: the phone sends nothing, and reloading would
            // only delay the picture when it returns. Reload anyway after a long while.
            if (link && !_kvmReady && (now - _lastVideo).TotalSeconds < 120) return;
            // The KVM answers and has a picture, yet no frame reaches this window: the session
            // is stuck (seen after the KVM restarted). Give it a little longer, then reload.
            if (link && _kvmReady && (now - _lastVideo).TotalSeconds < 20) return;
            if ((now - _lastReload).TotalSeconds < 20) return;
            _lastReload = now;
            Log.Write("picokvm: no video, reloading");
            Reconnect();
        }

        public string Name { get { return "KVM (PicoKVM)"; } }

        public string Status
        {
            get
            {
                string t = _status;
                if (_fps > 0) t += " · " + Math.Round(_fps) + " fps";
                if (_fps > 0 && _latency > 0) t += " · " + Math.Round(_latency) + " ms";
                return _note.Length > 0 ? t + " · " + _note : t;
            }
        }

        public void Start()
        {
            _win = new PicoWindow();
            _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black };
            _win.Controls.Add(_web);
            _win.Show();
            Place();
            _redock.Start();
            Init();
        }

        Uri KvmUri()
        {
            string url = (_s.KvmUrl ?? "").Trim();
            if (url.Length == 0) return null;
            if (!url.Contains("://")) url = "http://" + url;   // these devices serve plain http by default
            Uri u;
            return Uri.TryCreate(url, UriKind.Absolute, out u) ? u : null;
        }

        async void Init()
        {
            Uri uri = KvmUri();
            if (uri == null)
            {
                SetStatus("Set KvmUrl in settings (e.g. http://192.168.1.50)");
                return;
            }
            try
            {
                string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                           "PhoneCorner", "WebView2");
                // The stream has to start without a click, sound included.
                var opts = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
                var env = await CoreWebView2Environment.CreateAsync(null, data, opts);
                await _web.EnsureCoreWebView2Async(env);
                if (_win == null || _win.IsDisposed) return;

                var core = _web.CoreWebView2;
                int major;
                string version = env.BrowserVersionString ?? "";
                int.TryParse(version.Split('.')[0], out major);
                Log.Write("picokvm: WebView2 runtime " + version);
                _note = major > 0 && major < GoodRuntime ? "WebView2 " + major + " is old, update it" : "";

                // First what this mode cannot do without; every runtime has these.
                await core.AddScriptToExecuteOnDocumentCreatedAsync(Script());
                core.WebMessageReceived += OnMessage;
                core.NavigationStarting += (o, e) => _esc.Set(false);      // a new page holds no mouse
                core.NavigationCompleted += (o, e) =>
                {
                    if (!e.IsSuccess) SetStatus("Cannot open " + uri.Host + " (" + e.WebErrorStatus + ")");
                    else if (_fps <= 0) SetStatus("Waiting for video from " + uri.Host);
                };
                core.ProcessFailed += (o, e) =>
                {
                    _esc.Set(false);
                    Log.Write("picokvm: WebView2 process failed: " + e.ProcessFailedKind);
                    SetStatus("WebView2 stopped (" + e.ProcessFailedKind + "); use Reconnect");
                };
                // The page may open this PC's microphone, and only when the setting allows it.
                core.PermissionRequested += (o, e) =>
                {
                    bool mic = e.PermissionKind == CoreWebView2PermissionKind.Microphone, cam = e.PermissionKind == CoreWebView2PermissionKind.Camera;
                    if (!mic && !cam) return;
                    Uri kvm = KvmUri(), asking;
                    bool ours = kvm != null && Uri.TryCreate(e.Uri, UriKind.Absolute, out asking) && asking.Host == kvm.Host;
                    e.State = ours && (mic ? _s.KvmMic : _s.KvmCamera) ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
                };

                // Then the refinements. Each belongs to some later runtime, and an older one
                // throws on it: that must cost only the one feature.
                var st = core.Settings;
                Optional("context menu", () => st.AreDefaultContextMenusEnabled = false);   // press-and-hold must reach the phone
                Optional("status bar", () => st.IsStatusBarEnabled = false);
                Optional("zoom", () => st.IsZoomControlEnabled = false);
                Optional("pinch", () => st.IsPinchZoomEnabled = false);              // pinch goes to the phone, not to the page
                Optional("swipe", () => st.IsSwipeNavigationEnabled = false);
                Optional("browser keys", () => st.AreBrowserAcceleratorKeysEnabled = false); // F5, Ctrl+R etc. go to the phone
                Optional("passwords", () => st.IsPasswordAutosaveEnabled = false);
                Optional("autofill", () => st.IsGeneralAutofillEnabled = false);
                bool certs = Optional("certificate check", () => core.ServerCertificateErrorDetected += OnCertificateError);
                if (!certs && uri.Scheme == Uri.UriSchemeHttps)
                    Log.Write("picokvm: this runtime cannot accept the KVM's own certificate; update WebView2 or use http://");

                _ready = true;
                SetStatus("Connecting to " + uri.Host);
                core.Navigate(uri.ToString());
            }
            catch (WebView2RuntimeNotFoundException)
            {
                SetStatus("The WebView2 runtime is missing (install Microsoft Edge WebView2)");
            }
            catch (Exception ex)
            {
                Log.Write("picokvm: " + ex);
                SetStatus("WebView2: " + ex.Message);
            }
        }

        static bool Optional(string what, Action set)
        {
            try { set(); return true; }
            catch (Exception ex)
            {
                string m = ex.Message;
                int nl = m.IndexOfAny(new[] { '\r', '\n' });
                Log.Write("picokvm: WebView2 without '" + what + "': " + (nl > 0 ? m.Substring(0, nl) : m));
                return false;
            }
        }

        /// <summary>
        /// The KVM's HTTPS certificate is self-signed. Trust the first one seen and pin it
        /// (KvmCertThumbprint); a different certificate later is refused.
        /// </summary>
        void OnCertificateError(object sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e)
        {
            Uri kvm = KvmUri(), req;
            if (kvm == null || !Uri.TryCreate(e.RequestUri, UriKind.Absolute, out req) ||
                !string.Equals(req.Host, kvm.Host, StringComparison.OrdinalIgnoreCase))
                return;                                   // only the KVM itself gets this treatment
            string thumb;
            try { thumb = e.ServerCertificate.ToX509Certificate2().Thumbprint; }
            catch (Exception) { return; }
            if (string.IsNullOrEmpty(_s.KvmCertThumbprint))
            {
                _s.KvmCertThumbprint = thumb;
                _s.Save();
                Log.Write("picokvm: pinned certificate " + thumb);
            }
            if (string.Equals(_s.KvmCertThumbprint, thumb, StringComparison.OrdinalIgnoreCase))
                e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
            else
            {
                e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
                Log.Write("picokvm: certificate " + thumb + " does not match pinned " + _s.KvmCertThumbprint);
                SetStatus("The KVM's certificate changed. If that is expected, clear KvmCertThumbprint in settings");
            }
        }

        string Script()
        {
            return PageScript
                .Replace("__AUTOCROP__", _s.KvmAutoCrop ? "true" : "false")
                .Replace("__STATS__", _s.ShowStats ? "true" : "false")
                .Replace("__AUDIO__", _s.KvmAudioOut ? "true" : "false")
                .Replace("__MIC__", _s.KvmMic ? "true" : "false")
                .Replace("__CAM__", _s.KvmCamera ? "true" : "false")
                .Replace("__ASPECT__", _aspect.ToString("0.#####", CultureInfo.InvariantCulture));
        }

        void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                var m = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(e.TryGetWebMessageAsString());
                string t = Convert.ToString(m["t"]);
                if (t == "crop")
                {
                    int w = Convert.ToInt32(m["w"]), h = Convert.ToInt32(m["h"]);
                    if (w < 16 || h < 16) return;
                    _cropPx = new Size(w, h);
                    _aspect = (double)w / h;
                    Log.Write("picokvm: phone area " + w + "x" + h + " of " + m["vw"] + "x" + m["vh"]);
                    Place();
                }
                else if (t == "log")
                {
                    Log.Write("picokvm: " + m["m"]);
                }
                else if (t == "lock")
                {
                    _esc.Set(m["on"] is bool && (bool)m["on"]);
                }
                else if (t == "reload")
                {
                    _lastReload = DateTime.UtcNow;
                    Reconnect();
                }
                else if (t == "stats")
                {
                    _fps = Convert.ToDouble(m["fps"], CultureInfo.InvariantCulture);
                    object lat;
                    _latency = m.TryGetValue("lat", out lat) && lat != null ? Convert.ToDouble(lat, CultureInfo.InvariantCulture) : 0;
                    if (_fps > 0) _lastVideo = DateTime.UtcNow;
                    object link;
                    _linkUp = m.TryGetValue("link", out link) && link is bool && (bool)link;
                    object ready;
                    _kvmReady = m.TryGetValue("ready", out ready) && ready is bool && (bool)ready;
                    _lastStats = DateTime.UtcNow;
                    object taken;
                    bool wasTaken = _taken;
                    _taken = m.TryGetValue("taken", out taken) && taken is bool && (bool)taken;
                    if (_taken && !wasTaken) Log.Write("picokvm: another viewer took the KVM; not reconnecting");
                    SetStatus(_fps > 0 ? "Connected" : _taken ? "Another viewer is using this KVM (Reconnect takes it back)" : "Waiting for video");
                }
            }
            catch (Exception ex)
            {
                Log.Write("picokvm: bad page message: " + ex.Message);
            }
        }

        void SetStatus(string s)
        {
            _status = s;
            var h = StatusChanged;
            if (h != null) h();
        }

        public bool IsHidden { get { return _hidden; } }

        public Rectangle CurrentRect
        {
            get { return _win == null || _win.IsDisposed || _hidden ? Rectangle.Empty : _win.Bounds; }
        }

        public void SetDragging(bool dragging) { _dragging = dragging; }

        public void MoveTo(Point p)
        {
            if (_win == null || _win.IsDisposed) return;
            Native.SetWindowPos(_win.Handle, Native.HWND_TOPMOST, p.X, p.Y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        /// <summary>
        /// A phone turned to landscape keeps the window's size, turned on its side, instead of
        /// growing to the full width of the screen.
        /// </summary>
        Rectangle Target()
        {
            if (_aspect <= 1.0) return Placement.Compute(_s, _aspect, _cropPx);
            Rectangle p = Placement.Compute(_s, 1.0 / _aspect, new Size(_cropPx.Height, _cropPx.Width));
            Rectangle work = Placement.TargetScreen(_s).WorkingArea;
            int w = Math.Min(p.Height, work.Width);
            int h = (int)Math.Round(w / _aspect);
            string c = (_s.Corner ?? "bottom-right").ToLowerInvariant();
            int x = c.EndsWith("left") ? p.X : p.Right - w;
            int y = c.StartsWith("top") ? p.Y : p.Bottom - h;
            return new Rectangle(Math.Max(work.X, x), y, w, h);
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
            _fps = 0;
            _taken = false;
            if (_ready && _web != null && _web.CoreWebView2 != null)
            {
                Uri uri = KvmUri();
                if (uri != null) _web.CoreWebView2.Navigate(uri.ToString());
            }
            Place();
        }

        /// <summary>
        /// Times the picture from the phone drawing a frame to this PC showing it, using the time
        /// code of the KVM's page /hive/latency open on the phone. The result appears in the label.
        /// </summary>
        public void MeasureLatency()
        {
            if (_web != null && _web.CoreWebView2 != null)
                _web.CoreWebView2.ExecuteScriptAsync("window.__pcDelayTest && window.__pcDelayTest()");
        }

        void Page(string script)
        {
            if (_web != null && _web.CoreWebView2 != null) _web.CoreWebView2.ExecuteScriptAsync(script);
        }

        public void Relayout()
        {
            if (_win != null && !_win.IsDisposed)
            {
                Rectangle r = Target();
                Placement.Shape(_win.Handle, _s, r.Size);
            }
            Place();
            if (_web != null && _web.CoreWebView2 != null)
                _web.CoreWebView2.ExecuteScriptAsync("window.__pcMic && window.__pcMic(" + (_s.KvmMic ? "true" : "false") + "); window.__pcCam && window.__pcCam(" + (_s.KvmCamera ? "true" : "false") + ")");
        }

        public void Dispose()
        {
            _redock.Stop();
            _redock.Dispose();
            _esc.Dispose();
            if (_web != null) _web.Dispose();
            _web = null;
            if (_win != null) _win.Dispose();
            _win = null;
        }

        /// <summary>Borderless, always on top, kept out of the taskbar and Alt+Tab.</summary>
        sealed class PicoWindow : Form
        {
            public PicoWindow()
            {
                Text = "PhoneCorner KVM";
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                BackColor = Color.Black;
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
        }

        // Runs in the KVM's page. Until the video plays, the page is left alone so its own login or
        // error screens stay usable. Then everything but the video is covered, the video is scaled
        // so the phone fills the window, and the phone's area and frame rate are reported back.
        const string PageScript = @"
(function () {
  if (window.__phoneCorner) return;
  window.__phoneCorner = true;
  // This window does its own cropping and takes mouse and touch as they are: keep the KVM
  // page's own phone view (crop, mouse capture) off here.
  try { localStorage.setItem('hivePhoneView', '0'); } catch (e) { }
  var CFG = { autoCrop: __AUTOCROP__, aspect: __ASPECT__, stats: __STATS__, audio: __AUDIO__, mic: __MIC__, cam: __CAM__ };
  var video = null, crop = null, sentCrop = '', frames = 0, fps = 0, lastFpsAt = 0;
  var shrinkRun = 0, lastCand = null, deadTicks = 0, tick = 0, counting = null;
  var cv = document.createElement('canvas');
  cv.width = 480; cv.height = 270;
  var cx = cv.getContext('2d', { willReadFrequently: true });

  function post(o) { try { window.chrome.webview.postMessage(JSON.stringify(o)); } catch (e) { } }

  // ---- sound after the picture comes back ----
  // The phone plays through the KVM's USB sound card, but when HDMI (re)connects Android moves
  // its sound to HDMI, the newest output, and the KVM cannot capture that. So when frames return
  // after a gap, ask the KVM to re-plug its USB side (its own 'reinitializeUsbGadget' call, sent
  // on the page's RPC channel): USB is then the newest output again. The page is reloaded
  // afterwards because the KVM only restarts its audio stream for a new session.
  var kvmReplugs = false, peer = null;
  // The KVM is asked every second whether it has a picture. An answer proves the link is alive
  // (the connection state alone can stay 'connected' on a dead session), and tells the host
  // window whether missing frames mean 'the phone sends nothing' or 'this page is stuck'.
  var rpcOkAt = 0, kvmReady = false;
  function askKvm() {
    try { if (rpcChannel && rpcChannel.readyState === 'open') rpcChannel.send(JSON.stringify({ jsonrpc: '2.0', id: 899998, method: 'getVideoState', params: {} })); } catch (e) { }
  }
  var rpcChannel = null, rpcId = 900000, totalFrames = 0, seenFrames = 0, stillTicks = 0, replugging = false;
  try {
    var origCreate = RTCPeerConnection.prototype.createDataChannel;
    RTCPeerConnection.prototype.createDataChannel = function (label) {
      var ch = origCreate.apply(this, arguments);
      if (label === 'rpc') {
        rpcChannel = ch;
        peer = this;
        window.__pcPeer = this;
        // Lets the host window send KVM commands (brightness keys and the like).
        window.__pcRpc = function (method, params) {
          try { ch.send(JSON.stringify({ jsonrpc: '2.0', id: ++rpcId, method: method, params: params || {} })); return true; } catch (e) { return false; }
        };
        // A hive build of the KVM app re-plugs its USB by itself; then this page must not.
        ch.addEventListener('open', function () {
          try { ch.send(JSON.stringify({ jsonrpc: '2.0', id: 899999, method: 'getHiveInfo', params: {} })); } catch (e) { }
        });
        ch.addEventListener('message', function (ev) {
          try {
            var m = JSON.parse(ev.data);
            if (m.id === 899999 && m.result && m.result.usbReplugOnVideoReturn) kvmReplugs = true;
            if (m.id === 899998) { rpcOkAt = performance.now(); kvmReady = !!(m.result && m.result.ready); }
          } catch (e) { }
        });
      }
      return ch;
    };
  } catch (e) { }

  function gapFlag(v) {
    try {
      if (v === undefined) return sessionStorage.getItem('pc-gap') === '1';
      if (v) sessionStorage.setItem('pc-gap', '1'); else sessionStorage.removeItem('pc-gap');
    } catch (e) { }
    return false;
  }

  function watchGap() {
    if (!CFG.audio || replugging) return;
    if (document.visibilityState !== 'visible') { stillTicks = 0; return; }   // a hidden window gets no frames
    if (totalFrames === seenFrames) {
      if (++stillTicks === 4 && seenFrames > 0) gapFlag(true);       // 2 s without a frame
      return;
    }
    stillTicks = 0;
    seenFrames = totalFrames;
    if (!gapFlag() || !rpcChannel || rpcChannel.readyState !== 'open') return;
    gapFlag(false);
    if (kvmReplugs) return;
    replugging = true;
    setTimeout(function () {
      try { rpcChannel.send(JSON.stringify({ jsonrpc: '2.0', id: ++rpcId, method: 'reinitializeUsbGadget', params: {} })); } catch (e) { }
      post({ t: 'log', m: 'picture came back: re-plugging the KVM USB so the phone sound returns to it' });
      setTimeout(function () { post({ t: 'reload' }); }, 6000);
    }, 2500);
  }

  // ---- top layer ----
  var POP = typeof HTMLElement.prototype.showPopover === 'function';
  function isOpen(el) {
    if (!POP) return el.hasAttribute('data-pc-open');
    try { return el.matches(':popover-open'); } catch (e) { return false; }
  }
  function openTop(el) { if (POP) el.showPopover(); else el.setAttribute('data-pc-open', ''); }
  function closeTop(el) { if (POP) el.hidePopover(); else el.removeAttribute('data-pc-open'); }
  // Marks the elements around the video, so none of them moves or clips it.
  function markPath(v) {
    var old = document.querySelectorAll('[data-pc-path]');
    for (var i = 0; i < old.length; i++) if (!v || !old[i].contains(v)) old[i].removeAttribute('data-pc-path');
    for (var p = v && v.parentElement; p && p !== document.body; p = p.parentElement)
      if (!p.hasAttribute('data-pc-path')) p.setAttribute('data-pc-path', '');
  }

  var PLACED = ' { position: fixed !important; inset: auto !important; display: block !important;' +
    ' border: 0 !important; padding: 0 !important; background: #000 !important; overflow: hidden !important; opacity: 1 !important; filter: none !important;' +
    ' left: var(--pc-l) !important; top: var(--pc-t) !important; width: var(--pc-w) !important; height: var(--pc-h) !important;' +
    ' max-width: none !important; max-height: none !important; min-width: 0 !important; min-height: 0 !important;' +
    ' object-fit: fill !important; transform: none !important; transition: none !important; animation: none !important;' +
    ' margin: 0 !important; border-radius: 0 !important; box-shadow: none !important; touch-action: none !important; cursor: default !important; }';

  var css = document.createElement('style');
  css.textContent =
    'html.pc-on, html.pc-on body { overflow: hidden !important; background: #000 !important; touch-action: none !important; }' +
    // The video is shown as a popover: that puts it in the browser's top layer, above every
    // other part of the page and outside any clipping or transform of its parents.
    'html.pc-on video:popover-open::backdrop { background: #000; }' +
    'html.pc-on video:popover-open' + PLACED +
    // Without popovers (WebView2 before 114): everything but the video is made invisible, and
    // the video's parents are kept from moving or clipping it. A rule an old browser cannot
    // read is dropped whole, so these stand apart from the popover ones.
    'html.pc-on video[data-pc-open]' + PLACED +
    'html.pc-plain.pc-on body * { visibility: hidden !important; }' +
    'html.pc-plain.pc-on body video[data-pc-open], html.pc-plain body #pc-stats, html.pc-plain body #pc-msg, html.pc-plain body #pc-msg * { visibility: visible !important; }' +
    '[data-pc-path] { transform: none !important; translate: none !important; scale: none !important; rotate: none !important; filter: none !important;' +
    ' backdrop-filter: none !important; perspective: none !important; contain: none !important; container-type: normal !important; will-change: auto !important;' +
    ' animation: none !important; overflow: visible !important; clip-path: none !important; opacity: 1 !important; }' +
    'html.pc-plain #pc-stats:not([data-pc-open]), html.pc-plain #pc-msg:not([data-pc-open]) { display: none; }' +
    'html.pc-plain #pc-stats[data-pc-open] { display: block; }' +
    'html.pc-plain #pc-msg { z-index: 2147483646; }' +
    '#pc-stats { position: fixed; z-index: 2147483647; font: 11px Segoe UI, sans-serif; color: #fff; white-space: nowrap;' +
    ' background: rgba(0,0,0,.55); padding: 2px 6px; border-radius: 6px; pointer-events: none;' +
    ' inset: 6px auto auto 50%; transform: translateX(-50%); margin: 0; border: 0; overflow: hidden; }' +
    // Shown instead of the KVM page's own error screens, which are laid out for a wide window.
    '#pc-msg { position: fixed; inset: 0; width: 100vw; height: 100vh; max-width: none; max-height: none; margin: 0; border: 0;' +
    ' padding: 0 18px; box-sizing: border-box; background: #0b0d10; color: #e8eaed; font: 15px Segoe UI, sans-serif;' +
    ' text-align: center; pointer-events: none; }' +
    '#pc-msg:popover-open { display: flex; }' +
    '#pc-msg[data-pc-open] { display: flex; }' +
    '#pc-msg { flex-direction: column; align-items: center; justify-content: center; gap: 10px; }' +
    '#pc-msg small { color: #9aa0a6; font-size: 12px; line-height: 1.4; }' +
    '#pc-msg i { width: 34px; height: 56px; border: 2px solid #5f6368; border-radius: 7px; opacity: .8; }';

  var statsEl = document.createElement('div');
  statsEl.id = 'pc-stats';
  statsEl.setAttribute('popover', 'manual');   // top layer too, opened after the video so it is above it

  var msgEl = document.createElement('div');
  msgEl.id = 'pc-msg';
  msgEl.setAttribute('popover', 'manual');
  var MSG_IDLE = '<i></i><div>No picture from the phone</div><small>Waiting for it to send its screen.<br>Check that the phone is connected and unlocked.</small>';
  var MSG_TAKEN = '<i></i><div>Another viewer is using this phone</div><small>The KVM shows the phone to one viewer at a time.<br>Click here to take it back.</small>';
  var msgTaken = false;
  msgEl.innerHTML = MSG_IDLE;
  msgEl.addEventListener('click', function () { if (msgTaken) post({ t: 'reload' }); });
  var idleTicks = 0, idleFrames = -1;
  // The window reloads this page while there is no picture; start with the message up then.
  try { if (sessionStorage.getItem('pc-nopic') === '1') idleTicks = 6; } catch (e) { }

  // No frame for three seconds: cover the window with a plain message.
  function watchPicture() {
    if (document.visibilityState !== 'visible') { idleTicks = 0; return; }
    if (totalFrames !== idleFrames && idleFrames !== -1) idleTicks = 0; else idleTicks++;
    idleFrames = totalFrames;
    var taken = location.pathname.indexOf('other-session') >= 0;
    if (taken !== msgTaken) {
      msgTaken = taken;
      msgEl.innerHTML = taken ? MSG_TAKEN : MSG_IDLE;
      msgEl.style.pointerEvents = taken ? 'auto' : '';
      msgEl.style.cursor = taken ? 'pointer' : '';
    }
    if (taken && idleTicks < 6) idleTicks = 6;
    try {
      var open = isOpen(msgEl);
      if (idleTicks >= 6 && !open && msgEl.isConnected) { openTop(msgEl); sessionStorage.setItem('pc-nopic', '1'); }
      else if (idleTicks === 0 && open) { closeTop(msgEl); sessionStorage.removeItem('pc-nopic'); }
    } catch (e) { }
  }

  function showStats(on) {
    try {
      var open = isOpen(statsEl);
      if (on && !open && statsEl.isConnected) openTop(statsEl);
      else if (!on && open) closeTop(statsEl);
    } catch (e) { }
  }

  function mount() {
    if (!POP) document.documentElement.classList.add('pc-plain');
    if (!css.isConnected && document.head) document.head.appendChild(css);
    if (!statsEl.isConnected && document.body) document.body.appendChild(statsEl);
    if (!msgEl.isConnected && document.body) document.body.appendChild(msgEl);
  }

  function fallbackCrop() {
    // A portrait phone centred in the frame.
    var w = CFG.aspect * video.videoHeight / video.videoWidth;
    if (!(w > 0) || w >= 1) return [0, 1, 0, 1];
    return [0.5 - w / 2, 0.5 + w / 2, 0, 1];
  }

  function detect() {
    try { cx.drawImage(video, 0, 0, 480, 270); } catch (e) { return null; }
    var d = cx.getImageData(0, 0, 480, 270).data;
    var cols = new Uint16Array(480), rows = new Uint16Array(270);
    for (var y = 0; y < 270; y++) {
      for (var x = 0; x < 480; x++) {
        var i = (y * 480 + x) * 4;
        if (d[i] > 40 || d[i + 1] > 40 || d[i + 2] > 40) { cols[x]++; rows[y]++; }
      }
    }
    var x0 = -1, x1 = -1, y0 = -1, y1 = -1;
    for (var a = 0; a < 480; a++) if (cols[a] > 5) { if (x0 < 0) x0 = a; x1 = a + 1; }
    for (var b = 0; b < 270; b++) if (rows[b] > 9) { if (y0 < 0) y0 = b; y1 = b + 1; }
    if (x0 < 0 || y0 < 0) return null;                 // a black screen says nothing
    var half;
    if ((x1 - x0) / 480 < 0.9) {                       // bars left and right: portrait phone
      half = Math.max(0.5 - x0 / 480, x1 / 480 - 0.5);
      return [0.5 - half, 0.5 + half, 0, 1];
    }
    if ((y1 - y0) / 270 < 0.9) {                       // bars above and below
      half = Math.max(0.5 - y0 / 270, y1 / 270 - 0.5);
      return [0, 1, 0.5 - half, 0.5 + half];
    }
    return [0, 1, 0, 1];
  }

  function close(a, b) {
    for (var i = 0; i < 4; i++) if (Math.abs(a[i] - b[i]) > 0.008) return false;
    return true;
  }

  // The picture only grows at once. Dark content at the phone's edges looks like a wider bar,
  // so a smaller area has to be seen several times in a row before it is believed.
  function consider(c) {
    if (!c) return;
    if (!crop) { crop = c; return; }
    if (close(c, crop)) { shrinkRun = 0; return; }
    var grows = c[0] < crop[0] - 0.008 || c[1] > crop[1] + 0.008 || c[2] < crop[2] - 0.008 || c[3] > crop[3] + 0.008;
    var shrinks = c[0] > crop[0] + 0.008 || c[1] < crop[1] - 0.008 || c[2] > crop[2] + 0.008 || c[3] < crop[3] - 0.008;
    if (grows && !shrinks) {
      crop = [Math.min(c[0], crop[0]), Math.max(c[1], crop[1]), Math.min(c[2], crop[2]), Math.max(c[3], crop[3])];
      shrinkRun = 0;
      return;
    }
    // Wider one way and narrower the other is the phone turning, which dark content cannot
    // imitate: two matching looks (one second) are enough. A plain shrink might be a dark
    // scene, so that needs three.
    shrinkRun = lastCand && close(lastCand, c) ? shrinkRun + 1 : 1;
    lastCand = c;
    if (shrinkRun >= (grows ? 2 : 3)) { crop = c; shrinkRun = 0; }
  }

  function layout() {
    var c = crop || [0, 1, 0, 1];
    var W = window.innerWidth, H = window.innerHeight;
    var vw = W / (c[1] - c[0]), vh = H / (c[3] - c[2]);
    var r = document.documentElement.style;
    r.setProperty('--pc-w', vw + 'px');
    r.setProperty('--pc-h', vh + 'px');
    r.setProperty('--pc-l', (-c[0] * vw) + 'px');
    r.setProperty('--pc-t', (-c[2] * vh) + 'px');
    var key = c.join(',') + '/' + video.videoWidth + 'x' + video.videoHeight;
    if (key !== sentCrop) {
      sentCrop = key;
      post({ t: 'crop', w: Math.round((c[1] - c[0]) * video.videoWidth), h: Math.round((c[3] - c[2]) * video.videoHeight),
             vw: video.videoWidth, vh: video.videoHeight });
    }
  }

  function count(v) {
    if (counting === v || !v.requestVideoFrameCallback) return;
    counting = v;
    var cb = function (now, md) {
      frames++; totalFrames++;
      // Delay of this frame: from the KVM sending it (the browser works that out from the
      // stream's timing reports) until it is on this screen. Without those reports yet, from
      // its arrival here plus half the network round trip.
      if (md) {
        var disp = md.expectedDisplayTime || now, d = -1;
        if (md.captureTime > 0) { d = disp - md.captureTime; capN++; capSum += d; }
        if (md.receiveTime > 0) { var r = disp - md.receiveTime + rttMs / 2; rcvN++; rcvSum += r; if (d < 0 || d > 3000) d = r; }
        if (d >= 0 && d < 3000) { latSum += d; latN++; }
      }
      if (dt) dtFrame(now, md);
      if (counting === v && v.isConnected) v.requestVideoFrameCallback(cb);
    };
    v.requestVideoFrameCallback(cb);
  }

  // ---- delay ----
  var latSum = 0, latN = 0, latMs = 0, rttMs = 0, capSum = 0, capN = 0, rcvSum = 0, rcvN = 0, latLogAt = 0;
  // The browser holds received frames back to smooth out uneven arrival, and after any hiccup
  // it keeps a long hold (over 100 ms was measured) for minutes. A remote screen wants the
  // newest frame at once, so the picture is asked to play with no hold-back at all.
  function lowDelay() {
    if (window.__pcKeepBuffer) return;
    try {
      peer.getReceivers().forEach(function (r) {
        if (!r.track || r.track.kind !== 'video') return;
        if ('jitterBufferTarget' in r && r.jitterBufferTarget !== 0) r.jitterBufferTarget = 0;
        if ('playoutDelayHint' in r && r.playoutDelayHint !== 0) r.playoutDelayHint = 0;
      });
    } catch (e) { }
  }
  function readRtt() {
    if (!peer || !peer.getStats) return;
    lowDelay();
    peer.getStats().then(function (st) {
      st.forEach(function (r) {
        if (r.type === 'candidate-pair' && r.nominated && r.currentRoundTripTime >= 0) rttMs = r.currentRoundTripTime * 1000;
      });
    }, function () { });
  }

  // Screen-to-PC test. The phone shows the KVM's page /hive/latency: the KVM's clock in
  // milliseconds as a block code (8 x 3 blocks in a green frame), redrawn on every frame. This
  // side sets its own clock to the KVM's the same way, reads the code out of every frame it
  // shows, and the difference is the delay from the phone drawing a frame to this PC showing it.
  var dt = null, testText = '', testUntil = 0;
  var tcv = document.createElement('canvas');
  tcv.width = 480; tcv.height = 270;
  var tcx = tcv.getContext('2d', { willReadFrequently: true });
  function dtSync(done) {
    var best = null, n = 0;
    (function one() {
      if (n++ >= 12) { done(best); return; }
      var a = performance.now();
      fetch('/hive/time?' + Math.random(), { cache: 'no-store' }).then(function (r) { return r.text(); }).then(function (s) {
        var b = performance.now();
        if (!best || b - a < best.rtt) best = { rtt: b - a, off: parseFloat(s) - (a + b) / 2 };
        one();
      }, one);
    })();
  }
  function dtFrame(now, md) {
    if (dt.off === null) return;
    try { tcx.drawImage(video, 0, 0, 480, 270); } catch (e) { return; }
    var d = tcx.getImageData(0, 0, 480, 270).data, x0 = 480, x1 = -1, y0 = 270, y1 = -1;
    for (var y = 0; y < 270; y++) {
      for (var x = 0; x < 480; x++) {
        var i = (y * 480 + x) * 4;
        if (d[i + 1] > 140 && d[i] < 110 && d[i + 2] < 110) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
      }
    }
    var fw = x1 - x0 + 1, fh = y1 - y0 + 1;
    if (fw < 40 || fh < 16) { dt.miss++; return; }
    var tx = fw * 0.05, ty = fh * 0.1, cw = (fw - 2 * tx) / 8, ch = (fh - 2 * ty) / 3, bits = 0;
    for (var k = 0; k < 24; k++) {
      var px = Math.round(x0 + tx + (k % 8 + 0.5) * cw), py = Math.round(y0 + ty + (Math.floor(k / 8) + 0.5) * ch), q = (py * 480 + px) * 4;
      bits = (bits << 1) | (d[q] + d[q + 1] + d[q + 2] > 384 ? 1 : 0);
    }
    var code = bits >> 8;
    if ((bits & 255) !== ((~((code >> 8) ^ code)) & 255)) { dt.bad++; return; }
    var shown = Math.floor((md && md.expectedDisplayTime ? md.expectedDisplayTime : now) + dt.off);
    var lat = (((shown - code) % 65536) + 65536) % 65536;
    if (lat > 5000) { dt.bad++; return; }
    dt.v.push(lat);
    if (md && md.rtpTimestamp !== undefined) dt.f.push({ rtp: md.rtpTimestamp >>> 0, shown: shown, lat: lat });
  }
  // The KVM lists when each frame left it (/hive/frames: a running tick count and the time).
  // A frame's RTP timestamp is that tick count plus a start value fixed for the session; the
  // start value is the one that makes the most frames shown here appear in the KVM's list.
  function dtSent() {
    var d = dt;
    fetch('/hive/frames?' + Math.random(), { cache: 'no-store' }).then(function (r) { return r.ok ? r.text() : ''; }).then(function (t) {
      if (dt !== d && !d.keep) return;
      t.split('\n').forEach(function (l) {
        var p = l.split(' ');
        if (p.length === 2 && !(p[0] in d.sent)) { d.sent[p[0]] = parseInt(p[1], 10) / 10; d.sentN++; }
      });
    }, function () { });
  }
  function dtSplit() {
    if (!dt.sentN || dt.f.length < 20) return '';
    var keys = Object.keys(dt.sent), f = dt.f, probe = f[Math.floor(f.length / 2)], best = null, bestN = 0, step = Math.max(1, Math.floor(f.length / 40));
    for (var k = 0; k < keys.length; k++) {
      var start = (probe.rtp - parseInt(keys[k], 10)) >>> 0, n = 0;
      for (var i = 0; i < f.length; i += step) if (((f[i].rtp - start) >>> 0) in dt.sent) n++;
      if (n > bestN) { bestN = n; best = start; }
    }
    if (best === null || bestN < 10) return '';
    var a = [], c = [];
    for (var j = 0; j < f.length; j++) {
      var at = dt.sent[(f[j].rtp - best) >>> 0];
      if (at === undefined) continue;
      var after = f[j].shown - at;
      if (after < -5 || after > f[j].lat + 5) continue;
      a.push(f[j].lat - after); c.push(after);
    }
    if (a.length < 10) return '';
    var med = function (v) { v.sort(function (x, y) { return x - y; }); return Math.round(v[Math.floor(v.length / 2)]); };
    return ' = ' + med(a) + ' ms phone+KVM, ' + med(c) + ' ms network+PC';
  }
  function dtText(final) {
    var v = dt.v.slice().sort(function (a, b) { return a - b; });
    if (!v.length) return final ? 'no time code seen: open http://' + location.host + '/hive/latency on the phone' : 'looking for the time code\u2026';
    var at = function (p) { return v[Math.min(v.length - 1, Math.floor(p * v.length))]; };
    return 'screen\u2192PC ' + at(0.5) + ' ms (' + at(0.05) + '\u2013' + at(0.95) + ', ' + v.length + ' frames)';
  }
  window.__pcDelayTest = function () {
    if (dt) return;
    if (!video) { testText = 'no picture to test'; testUntil = performance.now() + 8000; paintStats(); return; }
    dt = { off: null, v: [], miss: 0, bad: 0, f: [], sent: {}, sentN: 0 };
    testText = 'setting the clock\u2026'; testUntil = performance.now() + 60000; paintStats();
    dtSync(function (best) {
      if (!dt) return;
      if (!best) { dt = null; testText = 'this KVM has no delay test (needs hive firmware 24 or newer)'; testUntil = performance.now() + 10000; paintStats(); return; }
      dt.off = best.off; dt.rtt = best.rtt;
      var ticks = 0, timer = setInterval(function () {
        if (!dt) { clearInterval(timer); return; }
        ticks++;
        dtSent();
        var done = ticks >= 20 || (ticks >= 8 && !dt.v.length);
        testText = dtText(done);
        if (done) testText += dtSplit();
        if (done) {
          clearInterval(timer);
          post({ t: 'log', m: 'delay test: ' + testText + '; clock set within ' + (dt.rtt / 2).toFixed(1) + ' ms; frames without code ' + dt.miss + ', unreadable ' + dt.bad });
          dt = null; testUntil = performance.now() + 60000;
        }
        paintStats();
      }, 1000);
    });
  };

  function paintStats() {
    var live = video && video.videoWidth > 0;
    var test = performance.now() < testUntil ? testText : '';
    if (!live || (!CFG.stats && !test)) { showStats(false); return; }
    var t = CFG.stats ? Math.round(fps) + ' fps' + (latMs > 0 ? '  ' + Math.round(latMs) + ' ms' : '') + '  ' + video.videoWidth + '\u00d7' + video.videoHeight : '';
    statsEl.textContent = t + (t && test ? '  \u00b7  ' : '') + test;
    showStats(true);
  }

  // ---- placement check ----
  // The video is placed by the style sheet above. If something on this PC keeps that from
  // applying (an old browser part without popovers, a page style that wins), the video would
  // sit small in the page: then put the same numbers on the element itself, and log it.
  var badTicks = 0, forced = false, placeLogged = '';
  function expected() {
    var c = crop || [0, 1, 0, 1], W = window.innerWidth, H = window.innerHeight;
    var w = W / (c[1] - c[0]), h = H / (c[3] - c[2]);
    return { l: -c[0] * w, t: -c[2] * h, w: w, h: h };
  }
  function force() {
    markPath(video);
    var e = expected(), s = video.style;
    var set = { position: 'fixed', left: e.l + 'px', top: e.t + 'px', width: e.w + 'px', height: e.h + 'px', inset: 'auto',
      'max-width': 'none', 'max-height': 'none', 'min-width': '0', 'min-height': '0', 'object-fit': 'fill', transform: 'none',
      margin: '0', padding: '0', border: '0', 'z-index': '2147483646', display: 'block', background: '#000' };
    s.setProperty('inset', 'auto', 'important');
    for (var k in set) if (k !== 'inset') s.setProperty(k, set[k], 'important');
  }
  function verifyPlace() {
    var e = expected(), r = video.getBoundingClientRect();
    var ok = Math.abs(r.width - e.w) < 2 && Math.abs(r.height - e.h) < 2 && Math.abs(r.left - e.l) < 2 && Math.abs(r.top - e.t) < 2;
    if (forced) force();
    if (ok) { badTicks = 0; return; }
    if (++badTicks < 2) return;
    var open = isOpen(video);
    var why = 'video at ' + Math.round(r.left) + ',' + Math.round(r.top) + ' ' + Math.round(r.width) + 'x' + Math.round(r.height) +
      ' instead of ' + Math.round(e.l) + ',' + Math.round(e.t) + ' ' + Math.round(e.w) + 'x' + Math.round(e.h) +
      '; window ' + window.innerWidth + 'x' + window.innerHeight + ' scale ' + window.devicePixelRatio +
      '; popover ' + (video.showPopover ? (open ? 'open' : 'closed') : 'unsupported') + (forced ? '; already forced' : '; forcing');
    if (why !== placeLogged) { placeLogged = why; post({ t: 'log', m: why }); }
    forced = true;
    force();
  }

  // The page keeps its sound muted until someone clicks its volume button, which is hidden here.
  function sound() {
    var a = document.querySelector('audio#global-audio');
    if (!a || !a.srcObject) return;
    if (a.muted === CFG.audio) a.muted = !CFG.audio;
    if (CFG.audio && a.paused) { var p = a.play(); if (p && p.catch) p.catch(function () { }); }
  }

  // ---- microphone ----
  // A hive KVM app plays what arrives on the 'hive-mic' channel to the phone as a USB
  // microphone, and says '1' while something on the phone records and '0' when it stops.
  // This PC's microphone is open only between those two.
  var micCh = null, micStream = null, micCtx = null, micWanted = false;
  function micStop() {
    micWanted = false;
    if (micStream) { micStream.getTracks().forEach(function (t) { t.stop(); }); micStream = null; post({ t: 'log', m: 'microphone closed' }); }
    if (micCtx) { try { micCtx.close(); } catch (e) { } micCtx = null; }
  }
  function micStart() {
    if (micWanted || !CFG.mic) return;
    micWanted = true;
    navigator.mediaDevices.getUserMedia({ audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: true } }).then(function (st) {
      if (!micWanted) { st.getTracks().forEach(function (t) { t.stop(); }); return; }
      micStream = st;
      micCtx = new AudioContext({ sampleRate: 48000 });
      var src = micCtx.createMediaStreamSource(st), proc = micCtx.createScriptProcessor(512, 1, 1), mute = micCtx.createGain();
      mute.gain.value = 0;
      proc.onaudioprocess = function (e) {
        var f = e.inputBuffer.getChannelData(0), out = new Int16Array(f.length);
        for (var i = 0; i < f.length; i++) { var v = f[i] * 32767; out[i] = v > 32767 ? 32767 : v < -32768 ? -32768 : v; }
        if (micCh && micCh.readyState === 'open' && micCh.bufferedAmount < 16384) { try { micCh.send(out.buffer); } catch (err) { } }
      };
      src.connect(proc); proc.connect(mute); mute.connect(micCtx.destination);
      post({ t: 'log', m: 'microphone open: the phone is recording' });
    }).catch(function (err) { micWanted = false; post({ t: 'log', m: 'microphone refused: ' + err }); });
  }
  function micLink() {
    if (!CFG.mic) { if (micCh) { try { micCh.close(); } catch (e) { } micCh = null; micStop(); } return; }
    if (micCh && micCh.readyState !== 'closed' && micCh.readyState !== 'closing') return;
    if (!kvmReplugs || !peer || peer.connectionState !== 'connected') return;
    micStop();
    try {
      micCh = peer.createDataChannel('hive-mic', { ordered: false, maxRetransmits: 0 });
      micCh.onmessage = function (e) { if (e.data === '1') micStart(); else if (e.data === '0') micStop(); else post({ t: 'log', m: 'microphone: ' + e.data }); };
      micCh.onclose = micStop;
    } catch (e) { micCh = null; }
  }
  window.__pcMic = function (on) { CFG.mic = !!on; micLink(); };

  // ---- camera ----
  // While the 'hive-cam' channel is open the KVM shows the phone a USB camera. It says '1'
  // when the phone starts using it and '0' when it stops; this PC's camera is on only then.
  // Pictures go as 640x480 JPEGs in pieces: one byte (1 = last piece) and then the data.
  var camCh = null, camStream = null, camVideo = null, camCanvas = null, camTimer = 0, camWanted = false, camBusy = false;
  function camStop() {
    camWanted = false;
    if (camTimer) { clearInterval(camTimer); camTimer = 0; }
    if (camStream) { camStream.getTracks().forEach(function (t) { t.stop(); }); camStream = null; post({ t: 'log', m: 'camera closed' }); }
    camVideo = null;
  }
  function camSend() {
    if (camBusy || !camVideo || camVideo.readyState < 2 || !camCh || camCh.readyState !== 'open' || camCh.bufferedAmount > 200000) return;
    var vw = camVideo.videoWidth, vh = camVideo.videoHeight;
    if (!vw || !vh) return;
    var s = Math.max(640 / vw, 480 / vh), w = vw * s, h = vh * s;
    camCanvas.getContext('2d').drawImage(camVideo, (640 - w) / 2, (480 - h) / 2, w, h);
    camBusy = true;
    camCanvas.toBlob(function (blob) {
      if (!blob) { camBusy = false; return; }
      blob.arrayBuffer().then(function (buf) {
        camBusy = false;
        if (!camCh || camCh.readyState !== 'open') return;
        var all = new Uint8Array(buf), step = 15000;
        for (var o = 0; o < all.length; o += step) {
          var part = all.subarray(o, Math.min(o + step, all.length)), msg = new Uint8Array(part.length + 1);
          msg[0] = o + step >= all.length ? 1 : 0;
          msg.set(part, 1);
          try { camCh.send(msg.buffer); } catch (e) { return; }
        }
      }, function () { camBusy = false; });
    }, 'image/jpeg', 0.55);
  }
  function camStart() {
    if (camWanted || !CFG.cam) return;
    camWanted = true;
    navigator.mediaDevices.getUserMedia({ video: { width: { ideal: 640 }, height: { ideal: 480 }, frameRate: { ideal: 30 } } }).then(function (st) {
      if (!camWanted) { st.getTracks().forEach(function (t) { t.stop(); }); return; }
      camStream = st;
      camVideo = document.createElement('video');
      camVideo.muted = true; camVideo.playsInline = true; camVideo.srcObject = st;
      var p = camVideo.play(); if (p && p.catch) p.catch(function () { });
      if (!camCanvas) { camCanvas = document.createElement('canvas'); camCanvas.width = 640; camCanvas.height = 480; }
      camTimer = setInterval(camSend, 90);   // about 11 pictures a second: the KVM's small processor decrypts every byte
      post({ t: 'log', m: 'camera open: the phone is using it' });
    }).catch(function (err) { camWanted = false; post({ t: 'log', m: 'camera refused: ' + err }); });
  }
  function camLink() {
    if (!CFG.cam) { if (camCh) { try { camCh.close(); } catch (e) { } camCh = null; camStop(); } return; }
    if (camCh && camCh.readyState !== 'closed' && camCh.readyState !== 'closing') return;
    if (!kvmReplugs || !peer || peer.connectionState !== 'connected') return;
    camStop();
    try {
      camCh = peer.createDataChannel('hive-cam');
      camCh.onmessage = function (e) { if (e.data === '1') camStart(); else if (e.data === '0') camStop(); else post({ t: 'log', m: 'camera: ' + e.data }); };
      camCh.onclose = camStop;
    } catch (e) { camCh = null; }
  }
  window.__pcCam = function (on) { CFG.cam = !!on; camLink(); };

  function step() {
    tick++;
    mount();
    micLink();
    camLink();
    sound();
    watchGap();
    watchPicture();
    var v = document.querySelector('video');
    var live = v && v.videoWidth > 0 && v.readyState >= 2;
    if (!live) {
      // Give the page back after a few seconds without video, so its own messages show.
      if (++deadTicks > 6) {
        document.documentElement.classList.remove('pc-on');
        showStats(false);
        if (v && isOpen(v)) { try { closeTop(v); } catch (e) { } v.removeAttribute('popover'); }
        markPath(null);
      }
    } else {
      deadTicks = 0;
      if (v !== video) { video = v; crop = null; sentCrop = ''; forced = false; badTicks = 0; }
      count(v);
      if (!CFG.autoCrop) crop = fallbackCrop();
      else consider(detect());
      if (!crop) crop = fallbackCrop();
      layout();
      document.documentElement.classList.add('pc-on');
      if (v.getAttribute('popover') !== 'manual') v.setAttribute('popover', 'manual');
      if (!POP) markPath(v);
      if (!isOpen(v)) { showStats(false); try { openTop(v); } catch (e) { } }
      verifyPlace();
    }
    var now = performance.now();
    if (now - lastFpsAt >= 1000) {
      fps = lastFpsAt ? frames * 1000 / (now - lastFpsAt) : 0;
      frames = 0; lastFpsAt = now;
      latMs = latN ? latSum / latN : 0;
      latSum = 0; latN = 0;
      readRtt();
      if (now - latLogAt > 60000 && (capN || rcvN)) {
        latLogAt = now;
        post({ t: 'log', m: 'delay: ' + (capN ? Math.round(capSum / capN) + ' ms from the KVM sending' : 'no timing reports yet') +
          ', ' + (rcvN ? Math.round(rcvSum / rcvN) : '?') + ' ms from arrival + half round trip (' + Math.round(rttMs) + ' ms round trip)' });
        capSum = capN = rcvSum = rcvN = 0;
      }
      askKvm();
      var linked = rpcOkAt > 0 && now - rpcOkAt < 5000;
      post({ t: 'stats', fps: live ? Math.round(fps * 10) / 10 : 0, lat: live ? Math.round(latMs) : 0, link: linked, ready: linked && kvmReady,
             taken: location.pathname.indexOf('other-session') >= 0 });
      paintStats();
    }
  }

  // ---- mouse held in the picture ----
  // In relative mouse mode the KVM's page takes the mouse (pointer lock) on a click. The host
  // window is told, and then keeps Esc from the browser: see EscHold.cs. A short Esc comes back
  // here, to be typed on the phone.
  document.addEventListener('pointerlockchange', function () {
    var on = !!document.pointerLockElement;
    post({ t: 'lock', on: on });
    if (dt) return;
    testText = on ? 'hold Esc for 3 seconds to release the mouse' : '';
    testUntil = on ? performance.now() + 4000 : 0;
    paintStats();
  });
  window.__pcEsc = function () {
    fake('keydown', 'Escape', 'Escape', false);
    setTimeout(function () { fake('keyup', 'Escape', 'Escape', false); }, 40);
  };

  // ---- keyboard language ----
  // The phone gets physical keys, so what it types depends on its own keyboard language, which
  // Ctrl+Space switches. Follow the PC: when a letter key arrives in the other language, send
  // Ctrl+Space first. The phone's language is a guess kept across runs; if it is ever the wrong
  // way round, pressing Ctrl+Space once by hand puts it right.
  var phoneLang = null, held = [], holdTimer = 0;
  try { phoneLang = localStorage.getItem('pc-phone-lang'); } catch (e) { }
  if (phoneLang !== 'alt') phoneLang = 'en';

  function fake(type, code, key, ctrl) {
    document.dispatchEvent(new KeyboardEvent(type, { code: code, key: key, ctrlKey: ctrl, bubbles: true, cancelable: true }));
  }

  function copy(e) {
    return { target: e.target, ev: new KeyboardEvent(e.type, { key: e.key, code: e.code, location: e.location, repeat: e.repeat,
      ctrlKey: e.ctrlKey, shiftKey: e.shiftKey, altKey: e.altKey, metaKey: e.metaKey, bubbles: true, cancelable: true }) };
  }

  function flush() {
    holdTimer = 0;
    var q = held; held = [];
    for (var i = 0; i < q.length; i++) (q[i].target && q[i].target.isConnected ? q[i].target : document).dispatchEvent(q[i].ev);
  }

  function langOf(e) {
    if (e.ctrlKey || e.altKey || e.metaKey || e.shiftKey || e.key.length !== 1) return null;
    if (e.getModifierState && e.getModifierState('CapsLock')) return null;
    if (/[a-z]/.test(e.key)) return 'en';
    return /\p{L}/u.test(e.key) ? 'alt' : null;
  }

  function onKey(e) {
    if (!e.isTrusted) return;                       // our own copies
    if (holdTimer) {                                // keep the order while the phone switches
      e.stopImmediatePropagation(); e.preventDefault();
      held.push(copy(e));
      return;
    }
    if (e.type !== 'keydown' || e.repeat) return;
    var lang = langOf(e);
    if (!lang || lang === phoneLang) return;
    phoneLang = lang;
    try { localStorage.setItem('pc-phone-lang', lang); } catch (x) { }
    e.stopImmediatePropagation(); e.preventDefault();
    held.push(copy(e));
    fake('keydown', 'ControlLeft', 'Control', true);
    fake('keydown', 'Space', ' ', true);
    fake('keyup', 'Space', ' ', true);
    fake('keyup', 'ControlLeft', 'Control', false);
    holdTimer = setTimeout(flush, 250);
  }
  window.addEventListener('keydown', onKey, true);
  window.addEventListener('keyup', onKey, true);

  window.addEventListener('resize', function () { if (video && crop) layout(); });
  window.addEventListener('contextmenu', function (e) { e.preventDefault(); }, true);
  setInterval(step, 500);
})();
";
    }
}
