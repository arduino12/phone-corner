using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PhoneCorner
{
    /// <summary>
    /// One connection to an IP-KVM: pulls MJPEG video (cropped to the phone and scaled to the
    /// window on this thread, so the UI only blits) and pushes pointer events over the WebSocket.
    /// </summary>
    internal sealed class KvmSession : IDisposable
    {
        readonly Settings _s;
        readonly KvmProtocol _p;
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        readonly ManualResetEvent _loggedIn = new ManualResetEvent(false);
        Thread _video, _input, _stats;
        volatile HttpWebRequest _streamReq;

        public event Action<Bitmap> FrameReady;          // receiver owns the bitmap
        public event Action<double> ContentAspectChanged; // width / height of the phone picture
        public event Action StatusChanged;

        // ---- output geometry (set by the UI) ----
        readonly object _geo = new object();
        Size _outSize = Size.Empty;
        Rectangle _crop = Rectangle.Empty;
        Size _src = Size.Empty;
        string _cropKind = "", _pendingKind = "";

        // ---- stats ----
        volatile string _status = "Starting…";
        volatile string _deviceStats;
        int _framesThisSecond;
        long _bytesThisSecond;
        long _secondStart;
        double _fps, _mbps, _decodeMs;
        readonly Stopwatch _clock = Stopwatch.StartNew();

        InputChannel _channel;

        public KvmSession(Settings s)
        {
            _s = s;
            _p = KvmProtocol.Create(s);
        }

        public string Name { get { return _p.Name; } }
        public string Status { get { return _status; } }

        public string StatsLine
        {
            get
            {
                var sb = new StringBuilder();
                Size src;
                lock (_geo) src = _src;
                if (!src.IsEmpty) sb.Append(src.Width + "×" + src.Height + " · ");
                sb.AppendFormat("{0:0} fps · {1:0.0} Mb/s\ndecode {2:0} ms", _fps, _mbps, _decodeMs);
                var ch = _channel;
                if (ch != null && ch.RttMs >= 0) sb.Append(" · input rtt " + ch.RttMs + " ms");
                string d = _deviceStats;
                if (!string.IsNullOrEmpty(d)) sb.Append("\n" + d);
                string a = AudioLine();
                if (!string.IsNullOrEmpty(a)) sb.Append("\n" + a);
                return sb.ToString();
            }
        }

        public double Fps { get { return _fps; } }

        void SetStatus(string s)
        {
            if (_status == s) return;
            _status = s;
            Log.Write("kvm: " + s);
            var h = StatusChanged;
            if (h != null) h();
        }

        public void Start()
        {
            _video = new Thread(VideoLoop) { IsBackground = true, Name = "kvm-video" };
            _input = new Thread(InputLoop) { IsBackground = true, Name = "kvm-input" };
            _stats = new Thread(StatsLoop) { IsBackground = true, Name = "kvm-stats" };
            _audio = new Thread(AudioLoop) { IsBackground = true, Name = "kvm-audio" };
            _video.Start();
            _input.Start();
            _stats.Start();
            _audio.Start();
        }

        public void SetOutputSize(Size s)
        {
            lock (_geo) _outSize = s;
        }

        // ================================================================== video

        void VideoLoop()
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    SetStatus("Connecting to " + _p.Name + " at " + _s.KvmUrl + "…");
                    _p.Login();
                    _loggedIn.Set();
                    var req = _p.StreamRequest();
                    _streamReq = req;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        SetStatus("Connected to " + _p.Name);
                        ReadMjpeg(resp, ct);
                    }
                    if (!ct.IsCancellationRequested) SetStatus("Video stream ended — reconnecting…");
                }
                catch (KvmException ex)
                {
                    SetStatus(ex.Message);
                    ct.WaitHandle.WaitOne(5000);
                    continue;
                }
                catch (WebException ex)
                {
                    if (ct.IsCancellationRequested) break;
                    var r = ex.Response as HttpWebResponse;
                    if (r != null && (int)r.StatusCode == 409)
                        SetStatus(_p.Name + " is streaming H.264 — set its video codec to MJPEG");
                    else if (r != null && ((int)r.StatusCode == 401 || (int)r.StatusCode == 403))
                        SetStatus(_p.Name + " refused the video stream (login?)");
                    else
                        SetStatus("Video: " + ex.Message);
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    Log.Write("kvm: video error: " + ex);
                    SetStatus("Video: " + ex.Message);
                }
                finally
                {
                    _streamReq = null;
                }
                ct.WaitHandle.WaitOne(3000);
            }
        }

        /// <summary>Parses multipart/x-mixed-replace; uses Content-Length when given, else scans for the JPEG end marker.</summary>
        void ReadMjpeg(HttpWebResponse resp, CancellationToken ct)
        {
            var stream = new BufferedStream(resp.GetResponseStream(), 1 << 16);
            byte[] buf = new byte[1 << 20];
            while (!ct.IsCancellationRequested)
            {
                // Headers of the next part: skip blank lines and the boundary, stop at the empty line after headers.
                int length = -1;
                bool inHeaders = false;
                while (true)
                {
                    string line = ReadLine(stream);
                    if (line == null) return;
                    if (line.Length == 0)
                    {
                        if (inHeaders) break;
                        continue;
                    }
                    if (line.StartsWith("--")) { inHeaders = true; continue; }
                    inHeaders = true;
                    int colon = line.IndexOf(':');
                    if (colon > 0 && line.Substring(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(line.Substring(colon + 1).Trim(), out length);
                }

                int n;
                if (length > 0)
                {
                    if (length > buf.Length) buf = new byte[length * 2];
                    n = 0;
                    while (n < length)
                    {
                        int r = stream.Read(buf, n, length - n);
                        if (r <= 0) return;
                        n += r;
                    }
                }
                else
                {
                    n = ReadUntilJpegEnd(stream, ref buf);
                    if (n <= 0) return;
                }
                OnJpeg(buf, n);
            }
        }

        static string ReadLine(Stream s)
        {
            var sb = new StringBuilder();
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) return sb.Length > 0 ? sb.ToString() : null;
                if (b == '\n') return sb.ToString().TrimEnd('\r');
                sb.Append((char)b);
                if (sb.Length > 4096) throw new IOException("MJPEG header line too long");
            }
        }

        static int ReadUntilJpegEnd(Stream s, ref byte[] buf)
        {
            int n = 0, prev = -1;
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) return 0;
                if (n == buf.Length) Array.Resize(ref buf, buf.Length * 2);
                buf[n++] = (byte)b;
                if (prev == 0xFF && b == 0xD9) return n;
                prev = b;
            }
        }

        void OnJpeg(byte[] buf, int len)
        {
            long t0 = _clock.ElapsedTicks;
            Bitmap output = null;
            try
            {
                using (var ms = new MemoryStream(buf, 0, len, false))
                using (var img = Image.FromStream(ms, false, false))
                {
                    Size src = img.Size;
                    Rectangle crop;
                    Size outSize;
                    bool recheck;
                    lock (_geo)
                    {
                        recheck = src != _src || _crop.IsEmpty;
                        _src = src;
                    }
                    if (recheck || (_framesThisSecond % 8) == 0) UpdateCrop(img);
                    lock (_geo)
                    {
                        crop = _crop;
                        outSize = _outSize;
                    }
                    if (!outSize.IsEmpty && !crop.IsEmpty)
                    {
                        output = new Bitmap(outSize.Width, outSize.Height, PixelFormat.Format32bppPArgb);
                        using (var g = Graphics.FromImage(output))
                        {
                            g.CompositingMode = CompositingMode.SourceCopy;
                            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                            g.PixelOffsetMode = PixelOffsetMode.Half;
                            using (var ia = new ImageAttributes())
                            {
                                ia.SetWrapMode(WrapMode.TileFlipXY); // no dark fringe at the edges
                                g.DrawImage(img, new Rectangle(0, 0, outSize.Width, outSize.Height),
                                    crop.X, crop.Y, crop.Width, crop.Height, GraphicsUnit.Pixel, ia);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("kvm: bad frame (" + len + " bytes): " + ex.Message);
                if (output != null) output.Dispose();
                return;
            }

            double ms_ = (_clock.ElapsedTicks - t0) * 1000.0 / Stopwatch.Frequency;
            _decodeMs = _decodeMs == 0 ? ms_ : _decodeMs * 0.9 + ms_ * 0.1;
            _framesThisSecond++;
            _bytesThisSecond += len;
            long now = _clock.ElapsedMilliseconds;
            if (now - _secondStart >= 1000)
            {
                double secs = (now - _secondStart) / 1000.0;
                _fps = _framesThisSecond / secs;
                _mbps = _bytesThisSecond * 8 / 1e6 / secs;
                _framesThisSecond = 0;
                _bytesThisSecond = 0;
                _secondStart = now;
                var h = StatusChanged;
                if (h != null) h();
            }

            if (output == null) return;
            var fr = FrameReady;
            if (fr != null) fr(output); else output.Dispose();
        }

        /// <summary>
        /// Phone screen-mirroring puts a portrait phone in the middle of a landscape HDMI frame
        /// (black bars left/right) or a landscape phone with bars top/bottom. Detect which, and
        /// crop to the phone using its known aspect ratio.
        /// </summary>
        void UpdateCrop(Image img)
        {
            int W = img.Width, H = img.Height;
            double a = _s.KvmPhoneAspect > 0.2 && _s.KvmPhoneAspect < 1 ? _s.KvmPhoneAspect : 1080.0 / 2340.0;
            string kind = "full";

            if (_s.KvmAutoCrop)
            {
                const int tw = 160;
                int th = Math.Max(16, (int)Math.Round(tw * (double)H / W));
                int[] colMax = new int[tw], rowMax = new int[th];
                using (var thumb = new Bitmap(tw, th, PixelFormat.Format32bppRgb))
                {
                    using (var g = Graphics.FromImage(thumb))
                    {
                        g.InterpolationMode = InterpolationMode.Bilinear;
                        g.DrawImage(img, 0, 0, tw, th);
                    }
                    var data = thumb.LockBits(new Rectangle(0, 0, tw, th), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                    var px = new int[tw * th];
                    for (int y = 0; y < th; y++)
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), px, y * tw, tw);
                    thumb.UnlockBits(data);
                    for (int y = 0; y < th; y++)
                        for (int x = 0; x < tw; x++)
                        {
                            int c = px[y * tw + x];
                            int v = Math.Max((c >> 16) & 0xFF, Math.Max((c >> 8) & 0xFF, c & 0xFF));
                            if (v > colMax[x]) colMax[x] = v;
                            if (v > rowMax[y]) rowMax[y] = v;
                        }
                }

                const int black = 28;
                bool anything = false;
                foreach (int v in colMax) if (v > black) { anything = true; break; }
                if (!anything)
                {
                    // Phone screen is off/black: keep whatever crop we had.
                    lock (_geo) if (!_crop.IsEmpty) return;
                }
                else
                {
                    // Bars expected (in thumbnail pixels), checked with a safety margin.
                    int pillar = (int)Math.Floor((tw - tw * (H * a) / W) / 2 * 0.85);
                    int bar = (int)Math.Floor((th - th * (W * a) / H) / 2 * 0.85);
                    if (pillar >= 2 && AllBelow(colMax, 0, pillar, black) && AllBelow(colMax, tw - pillar, tw, black))
                        kind = "portrait";
                    else if (bar >= 2 && AllBelow(rowMax, 0, bar, black) && AllBelow(rowMax, th - bar, th, black))
                        kind = "landscape";
                }
            }

            Rectangle crop;
            if (kind == "portrait")
            {
                int w = (int)Math.Round(H * a);
                crop = new Rectangle((W - w) / 2, 0, w, H);
            }
            else if (kind == "landscape")
            {
                int h = (int)Math.Round(W * a);
                crop = new Rectangle(0, (H - h) / 2, W, h);
            }
            else
            {
                crop = new Rectangle(0, 0, W, H);
            }

            bool changed;
            lock (_geo)
            {
                // Require the same answer twice before switching, so one odd frame can't flip it.
                if (!_crop.IsEmpty && kind != _cropKind && kind != _pendingKind)
                {
                    _pendingKind = kind;
                    return;
                }
                _pendingKind = "";
                changed = _crop != crop;
                _crop = crop;
                _cropKind = kind;
            }
            if (changed)
            {
                Log.Write("kvm: picture " + W + "x" + H + ", phone looks " + kind + " → crop " + crop);
                var h = ContentAspectChanged;
                if (h != null) h(crop.Width / (double)crop.Height);
            }
        }

        static bool AllBelow(int[] v, int from, int to, int limit)
        {
            for (int i = Math.Max(0, from); i < Math.Min(v.Length, to); i++) if (v[i] > limit) return false;
            return true;
        }

        public double ContentAspect
        {
            get
            {
                lock (_geo) return _crop.IsEmpty ? (_s.KvmPhoneAspect > 0 ? _s.KvmPhoneAspect : 0.46) : _crop.Width / (double)_crop.Height;
            }
        }

        // ================================================================== input

        void InputLoop()
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(new[] { _loggedIn, ct.WaitHandle }) != 0) break;
                var ch = new InputChannel(_p, _s.KvmPointer == "relative");
                ch.Message += msg => { if (msg != null) SetStatus(_p.Name + ": " + msg); };
                _channel = ch;
                try
                {
                    ch.Run(ct);
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    Log.Write("kvm: input channel: " + (ex is AggregateException ? ex.InnerException : ex).Message);
                }
                finally
                {
                    _channel = null;
                    ch.Dispose();
                }
                ct.WaitHandle.WaitOne(2000);
            }
        }

        Thread _audio;
        volatile AudioChannel _audioCh;

        /// <summary>USB-headset audio both ways, when the KVM firmware has it (404 = stock firmware: stop trying).</summary>
        void AudioLoop()
        {
            var ct = _cts.Token;
            if (_p.AudioUri == null) return;
            int backoff = 3000;
            string lastError = null;
            int synced = -1; // last usb_audio / usb_audio_mic state we set on the KVM
            while (!ct.IsCancellationRequested)
            {
                if (WaitHandle.WaitAny(new[] { _loggedIn, ct.WaitHandle }) != 0) break;
                bool want = _s.KvmAudioOut || _s.KvmMic;
                int state = (want ? 1 : 0) | (_s.KvmMic ? 2 : 0);
                if (synced != state)
                {
                    // Present a sound card to the phone only while sound is wanted, and its microphone
                    // only when the laptop mic is offered, so the phone keeps its own otherwise.
                    int r = _p.SyncUsbAudio(want, _s.KvmMic);
                    synced = state;
                    if (r == 1)
                    {
                        // The KVM is restarting: give it time, then connect at once.
                        if (ct.WaitHandle.WaitOne(10000)) break;
                        backoff = 3000;
                        lastError = null;
                    }
                }
                if (!want) { ct.WaitHandle.WaitOne(3000); continue; }
                var ch = new AudioChannel(_p, _s);
                _audioCh = ch;
                try
                {
                    ch.Run(ct);
                    backoff = 3000;
                    lastError = null;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    // The HTTP status of a refused upgrade hides a few InnerExceptions down.
                    int status = 0;
                    for (Exception e = ex; e != null; e = e.InnerException)
                    {
                        var we = e as WebException;
                        if (we != null && we.Response is HttpWebResponse) { status = (int)((HttpWebResponse)we.Response).StatusCode; break; }
                        var ae = e as AggregateException;
                        if (ae != null && ae.InnerExceptions.Count > 0 && ae.InnerExceptions[0] != e.InnerException) { e = ae.InnerExceptions[0]; }
                    }
                    if (status == 404)
                    {
                        Log.Write("audio: this KVM firmware has no USB audio (/uac)");
                        return;
                    }
                    string msg = ex.GetBaseException().Message + (status != 0 ? " (HTTP " + status + ")" : "");
                    if (msg != lastError) Log.Write("audio: " + msg); // don't repeat the same failure
                    lastError = msg;
                    backoff = Math.Min(backoff * 2, 10000); // a KVM restart takes ~8 s: don't wait much longer
                }
                finally
                {
                    _audioCh = null;
                    ch.Dispose();
                }
                ct.WaitHandle.WaitOne(backoff);
            }
        }

        string AudioLine()
        {
            var a = _audioCh;
            if (a == null) return null;
            int f = a.Flags;
            return "audio: phone " + ((f & 1) != 0 ? "playing" : "idle") +
                   ((f & 2) != 0 ? (a.MicSilent ? " · mic on, but the laptop mic is SILENT (muted?)" : " · mic on") : "");
        }

        void StatsLoop()
        {
            var ct = _cts.Token;
            while (!ct.WaitHandle.WaitOne(2000))
            {
                if (!_s.ShowStats) continue;
                try { _deviceStats = _p.PollDeviceStats(); } catch (Exception) { }
            }
        }

        /// <summary>Maps a point in the window (0..1 of the phone picture) to the KVM's absolute range (0..1).</summary>
        public void MapToDevice(double u, double v, out double nx, out double ny)
        {
            MapToDevice(u, v, string.Equals(_s.KvmInputSpace, "frame", StringComparison.OrdinalIgnoreCase), out nx, out ny);
        }

        /// <summary>
        /// <paramref name="frame"/>: the target ties the pointer to the HDMI display, so 0..1 spans
        /// the whole captured frame (black bars included) rather than just the phone picture.
        /// That is what Android does with a USB touchscreen while it mirrors to HDMI.
        /// </summary>
        public void MapToDevice(double u, double v, bool frame, out double nx, out double ny)
        {
            nx = u; ny = v;
            if (!frame) return;
            lock (_geo)
            {
                if (_crop.IsEmpty || _src.IsEmpty) return;
                nx = (_crop.X + u * _crop.Width) / _src.Width;
                ny = (_crop.Y + v * _crop.Height) / _src.Height;
            }
        }

        public KvmProtocol Protocol { get { return _p; } }

        public void Send(byte[] msg, bool coalesce)
        {
            var ch = _channel;
            if (ch != null && msg != null) ch.Enqueue(msg, coalesce);
        }

        public void Send(List<byte[]> msgs)
        {
            foreach (var m in msgs) Send(m, false);
        }

        public void Delay(int ms)
        {
            var ch = _channel;
            if (ch != null) ch.EnqueueDelay(ms);
        }

        /// <summary>Size of the phone picture in the capture's own pixels (for pixel-perfect windows).</summary>
        public Size CropSize
        {
            get { lock (_geo) return _crop.Size; }
        }

        public void Dispose()
        {
            _cts.Cancel();
            var r = _streamReq;
            if (r != null) try { r.Abort(); } catch (Exception) { }
            var ch = _channel;
            if (ch != null) ch.Dispose();
            var ac = _audioCh;
            if (ac != null) ac.Dispose();
            if (_video != null) _video.Join(2000);
            if (_input != null) _input.Join(2000);
        }
    }

    /// <summary>The KVM's input WebSocket: ordered sends, mouse-move coalescing, ping/RTT.</summary>
    internal sealed class InputChannel : IDisposable
    {
        sealed class Msg { public byte[] Data; public bool Coalesce; public int DelayMs; }

        readonly KvmProtocol _p;
        readonly bool _relative;
        readonly ClientWebSocket _ws = new ClientWebSocket();
        readonly List<Msg> _queue = new List<Msg>();
        readonly AutoResetEvent _signal = new AutoResetEvent(false);
        readonly Stopwatch _clock = Stopwatch.StartNew();
        long _pingSentAt = -1;

        public volatile int RttMs = -1;
        public event Action<string> Message;

        public InputChannel(KvmProtocol p, bool relative)
        {
            _p = p;
            _relative = relative;
        }

        public void Enqueue(byte[] data, bool coalesce)
        {
            lock (_queue)
            {
                // Only the latest pointer position matters; never reorder around button changes.
                if (coalesce && _queue.Count > 0 && _queue[_queue.Count - 1].Coalesce)
                    _queue[_queue.Count - 1].Data = data;
                else
                    _queue.Add(new Msg { Data = data, Coalesce = coalesce });
            }
            _signal.Set();
        }

        /// <summary>Pause the outgoing stream (e.g. so the target sees two moves as separate motions).</summary>
        public void EnqueueDelay(int ms)
        {
            lock (_queue) _queue.Add(new Msg { DelayMs = ms });
            _signal.Set();
        }

        public void Run(CancellationToken ct)
        {
            _p.ConfigureWs(_ws);
            _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            _ws.ConnectAsync(_p.WsUri, ct).Wait(ct);
            Log.Write("kvm: input connected " + _p.WsUri);
            lock (_queue) _queue.Clear();
            foreach (var m in _p.OnConnect(_relative)) SendNow(m, ct);

            var recv = new Thread(() => ReceiveLoop(ct)) { IsBackground = true, Name = "kvm-ws-recv" };
            recv.Start();

            long lastPing = 0;
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                _signal.WaitOne(50);
                List<Msg> batch;
                lock (_queue)
                {
                    batch = new List<Msg>(_queue);
                    _queue.Clear();
                }
                foreach (var m in batch)
                {
                    if (m.Data == null) Thread.Sleep(m.DelayMs);
                    else SendNow(m.Data, ct);
                }

                long now = _clock.ElapsedMilliseconds;
                if (Interlocked.Read(ref _pingSentAt) < 0 && now - lastPing >= 1000)
                {
                    lastPing = now;
                    Interlocked.Exchange(ref _pingSentAt, now);
                    SendNow(_p.Ping(), ct);
                }
                long sent = Interlocked.Read(ref _pingSentAt);
                if (sent >= 0 && now - sent > 10000) throw new IOException("no pong for 10 s");
            }
        }

        void SendNow(byte[] data, CancellationToken ct)
        {
            _ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, true, ct).Wait(ct);
        }

        void ReceiveLoop(CancellationToken ct)
        {
            var buf = new byte[64 * 1024];
            try
            {
                while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
                {
                    int n = 0;
                    WebSocketReceiveResult r;
                    do
                    {
                        r = _ws.ReceiveAsync(new ArraySegment<byte>(buf, n, buf.Length - n), ct).Result;
                        n += r.Count;
                    } while (!r.EndOfMessage && n < buf.Length);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    if (r.MessageType != WebSocketMessageType.Binary) continue;
                    if (_p.IsPong(buf, n))
                    {
                        long sent = Interlocked.Exchange(ref _pingSentAt, -1);
                        if (sent >= 0) RttMs = (int)(_clock.ElapsedMilliseconds - sent);
                        continue;
                    }
                    var h = Message;
                    if (h != null) h(_p.OnMessage(buf, n));
                }
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            try { _ws.Abort(); } catch (Exception) { }
            try { _ws.Dispose(); } catch (Exception) { }
        }
    }
}
