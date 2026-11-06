// A fake ESPKVM for testing Phone Corner without hardware.
// Serves the ESPKVM wire protocol (login cookie, MJPEG /stream, binary /ws input, /api/v1/video/status)
// over plain HTTP. The "phone" is drawn pillar-boxed in a 1920x1080 frame, like Samsung screen
// mirroring, and the last absolute pointer position is drawn as a red dot (filled while pressed),
// so you can see that touches land where you put your finger.
//
// Build:  tools\build-mock.ps1      Run:  bin\MockKvm.exe [http://localhost:8765/] [portrait|landscape]
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

static class MockKvm
{
    static volatile int _x = -1, _y = -1, _buttons;
    static readonly System.Collections.Generic.Dictionary<int, Point> Touches = new System.Collections.Generic.Dictionary<int, Point>();
    static int _moves;
    static readonly object LogLock = new object();
    static bool _landscape;

    static void Main(string[] args)
    {
        string prefix = args.Length > 0 ? args[0] : "http://localhost:8765/";
        _landscape = args.Length > 1 && args[1] == "landscape";
        var l = new HttpListener();
        l.Prefixes.Add(prefix);
        l.Start();
        Log("mock ESPKVM listening on " + prefix + (_landscape ? " (landscape phone)" : " (portrait phone)"));
        while (true)
        {
            var ctx = l.GetContext();
            ThreadPool.QueueUserWorkItem(_ => Handle(ctx));
        }
    }

    static void Log(string s)
    {
        lock (LogLock) Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s);
    }

    static void Handle(HttpListenerContext ctx)
    {
        string path = ctx.Request.Url.AbsolutePath;
        Log(ctx.Request.HttpMethod + " " + path + (ctx.Request.IsWebSocketRequest ? " [websocket]" : "") +
            "  cookie=" + (ctx.Request.Headers["Cookie"] ?? "-"));
        try
        {
            if (path == "/api/v1/auth/login")
            {
                string body = new StreamReader(ctx.Request.InputStream).ReadToEnd();
                Log("  login body: " + System.Text.RegularExpressions.Regex.Replace(body, "\"password\"\\s*:\\s*\"[^\"]*\"", "\"password\":\"***\""));
                ctx.Response.AppendHeader("Set-Cookie", "kvm_session=tok123; Path=/; HttpOnly; SameSite=Strict");
                Json(ctx, "{\"mustChange\":false}");
            }
            else if (path == "/stream") Stream(ctx);
            else if (path == "/api/v1/video/status")
                Json(ctx, "{\"fps\":30,\"frames\":123,\"frameAgeMs\":12,\"lagMs\":{\"wait\":5,\"send\":3,\"total\":42,\"totalMax\":60}}");
            else if (path == "/ws" && ctx.Request.IsWebSocketRequest) Ws(ctx).Wait();
            else if (path == "/uac" && ctx.Request.IsWebSocketRequest) Uac(ctx).Wait();
            else { ctx.Response.StatusCode = 404; ctx.Response.Close(); }
        }
        catch (Exception ex)
        {
            Log("  " + path + " ended: " + ex.GetBaseException().Message);
        }
    }

    static void Json(HttpListenerContext ctx, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = b.Length;
        ctx.Response.OutputStream.Write(b, 0, b.Length);
        ctx.Response.Close();
    }

    static Rectangle PhoneRect()
    {
        return _landscape ? new Rectangle(0, (1080 - 886) / 2, 1920, 886) : new Rectangle((1920 - 498) / 2, 0, 498, 1080);
    }

    static void Stream(HttpListenerContext ctx)
    {
        ctx.Response.ContentType = "multipart/x-mixed-replace; boundary=frame";
        var os = ctx.Response.OutputStream;
        var jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/jpeg");
        var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using (var bmp = new Bitmap(1920, 1080, PixelFormat.Format24bppRgb))
        using (var font = new Font("Segoe UI", 28f, FontStyle.Bold))
        {
            for (int n = 0; ; n++)
            {
                var ph = PhoneRect();
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Black);
                    double t = sw.Elapsed.TotalSeconds;
                    using (var br = new LinearGradientBrush(ph, Color.FromArgb(40, 90 + (int)(60 * Math.Sin(t)), 200), Color.FromArgb(230, 120, 40), 90f))
                        g.FillRectangle(br, ph);
                    using (var pen = new Pen(Color.FromArgb(120, 255, 255, 255), 2))
                        for (int i = 1; i < 10; i++)
                        {
                            g.DrawLine(pen, ph.X + ph.Width * i / 10, ph.Y, ph.X + ph.Width * i / 10, ph.Bottom);
                            g.DrawLine(pen, ph.X, ph.Y + ph.Height * i / 10, ph.Right, ph.Y + ph.Height * i / 10);
                        }
                    g.DrawString("MOCK " + n, font, Brushes.White, ph.X + 20, ph.Y + 40);
                    lock (Touches)
                        foreach (var kv in Touches)
                        {
                            float fx = ph.X + kv.Value.X / 32767f * ph.Width, fy = ph.Y + kv.Value.Y / 32767f * ph.Height;
                            g.FillEllipse(Brushes.Lime, fx - 22, fy - 22, 44, 44);
                            g.DrawString(kv.Key.ToString(), font, Brushes.Black, fx - 12, fy - 24);
                        }
                    if (_x >= 0)
                    {
                        // ESPKVM absolute range 0..32767 covers the phone's own screen.
                        float px = ph.X + _x / 32767f * ph.Width, py = ph.Y + _y / 32767f * ph.Height;
                        var dot = new RectangleF(px - 18, py - 18, 36, 36);
                        if ((_buttons & 1) != 0) g.FillEllipse(Brushes.Red, dot);
                        else g.DrawEllipse(new Pen(Color.Red, 5), dot);
                    }
                }
                byte[] data;
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, jpeg, ep);
                    data = ms.ToArray();
                }
                var head = Encoding.ASCII.GetBytes("--frame\r\nContent-Type: image/jpeg\r\nContent-Length: " + data.Length + "\r\n\r\n");
                os.Write(head, 0, head.Length);
                os.Write(data, 0, data.Length);
                os.Write(new byte[] { 13, 10 }, 0, 2);
                os.Flush();
                long due = (n + 1) * 1000L / 30;
                long wait = due - sw.ElapsedMilliseconds;
                if (wait > 0) Thread.Sleep((int)wait);
            }
        }
    }

    /// <summary>USB-headset bridge: says the phone plays and records, streams a 440 Hz tone, measures the mic.</summary>
    static async Task Uac(HttpListenerContext ctx)
    {
        var wsc = await ctx.AcceptWebSocketAsync(null);
        var ws = wsc.WebSocket;
        var buf = new byte[8192];
        var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
        Log("  uac: subscribe 0x" + buf[0].ToString("X2"));
        await ws.SendAsync(new ArraySegment<byte>(new byte[] { 0x12, 3 }), WebSocketMessageType.Binary, true, CancellationToken.None);
        var tone = Task.Run(async () =>
        {
            double ph = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (long n = 0; ws.State == WebSocketState.Open; n++)
            {
                var f = new byte[1 + 480 * 4];
                f[0] = 0x10;
                for (int i = 0; i < 480; i++)
                {
                    short v = (short)(Math.Sin(ph) * 300); ph += 2 * Math.PI * 440 / 48000;
                    f[1 + i * 4] = (byte)v; f[2 + i * 4] = (byte)(v >> 8); f[3 + i * 4] = (byte)v; f[4 + i * 4] = (byte)(v >> 8);
                }
                try { await ws.SendAsync(new ArraySegment<byte>(f), WebSocketMessageType.Binary, true, CancellationToken.None); } catch (Exception) { break; }
                long due = (n + 1) * 10 - sw.ElapsedMilliseconds;
                if (due > 0) await Task.Delay((int)due);
            }
        });
        long frames = 0; double sumSq = 0; long samples = 0;
        while (ws.State == WebSocketState.Open)
        {
            r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
            if (r.MessageType == WebSocketMessageType.Close) break;
            if (buf[0] != 0x11) continue;
            for (int i = 1; i + 1 < r.Count; i += 2) { short v = (short)(buf[i] | buf[i + 1] << 8); sumSq += v * (double)v; samples++; }
            if (++frames % 100 == 0) { Log(string.Format("  uac: mic frames={0} bytes/frame={1} rms={2:0}", frames, r.Count - 1, Math.Sqrt(sumSq / Math.Max(1, samples)))); sumSq = 0; samples = 0; }
        }
        await tone;
    }

    static async Task Ws(HttpListenerContext ctx)
    {
        var wsc = await ctx.AcceptWebSocketAsync(null);
        var ws = wsc.WebSocket;
        var buf = new byte[1024];
        while (ws.State == WebSocketState.Open)
        {
            var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
            if (r.MessageType == WebSocketMessageType.Close) break;
            int n = r.Count;
            if (n == 0) continue;
            switch (buf[0])
            {
                case 0x06:
                    await ws.SendAsync(new ArraySegment<byte>(new byte[] { 0x82 }), WebSocketMessageType.Binary, true, CancellationToken.None);
                    break;
                case 0x07:
                    Log("  ws: take control");
                    await ws.SendAsync(new ArraySegment<byte>(new byte[] { 0x83, 1 }), WebSocketMessageType.Binary, true, CancellationToken.None);
                    break;
                case 0x01:
                    {
                        int b = buf[1], x = buf[2] | buf[3] << 8, y = buf[4] | buf[5] << 8;
                        sbyte wheel = (sbyte)buf[6];
                        bool changed = b != _buttons;
                        _x = x; _y = y; _buttons = b;
                        if (changed || wheel != 0 || (++_moves % 25) == 1)
                            Log(string.Format("  ws: abs x={0} y={1} ({2:0.000},{3:0.000}) buttons={4} wheel={5}", x, y, x / 32767.0, y / 32767.0, b, wheel));
                        break;
                    }
                case 0x02:
                    Log(string.Format("  ws: rel buttons={0} dx={1} dy={2} wheel={3}", buf[1], (short)(buf[2] | buf[3] << 8), (short)(buf[4] | buf[5] << 8), (sbyte)buf[6]));
                    break;
                case 0x0A:
                    {
                        // touch frame: n x { id, flags, x u16, y u16 }
                        int cnt = buf[1];
                        var sb = new StringBuilder("  ws: touch n=" + cnt);
                        lock (Touches)
                        {
                            for (int c = 0; c < cnt && 2 + 6 * c + 5 < n; c++)
                            {
                                int o = 2 + 6 * c, id = buf[o];
                                bool down = (buf[o + 1] & 1) != 0;
                                int tx = buf[o + 2] | buf[o + 3] << 8, ty = buf[o + 4] | buf[o + 5] << 8;
                                if (down) Touches[id] = new Point(tx, ty); else Touches.Remove(id);
                                sb.AppendFormat(" [{0} {1} {2:0.000},{3:0.000}]", id, down ? "down" : "up", tx / 32767.0, ty / 32767.0);
                            }
                            if (cnt == 0) Touches.Clear();
                        }
                        if (++_moves % 10 == 1 || sb.ToString().Contains("up") || cnt == 0) Log(sb.ToString());
                        break;
                    }
                default:
                    Log("  ws: opcode 0x" + buf[0].ToString("X2") + " len " + n);
                    break;
            }
        }
    }
}
