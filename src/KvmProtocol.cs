using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace PhoneCorner
{
    internal sealed class TouchContact
    {
        public int Id;       // 0..4, stable while the finger is down
        public bool Down;    // false once, on the frame where the finger lifts
        public double X, Y;  // 0..1 of the target screen
    }

    /// <summary>A failure the user can act on (wrong password, wrong codec, ...).</summary>
    internal sealed class KvmException : Exception
    {
        public KvmException(string message) : base(message) { }
    }

    /// <summary>
    /// Wire format of one IP-KVM. Coordinates are normalized 0..1; buttons are a bitmask
    /// (1 = left, 2 = right, 4 = middle).
    /// </summary>
    internal abstract class KvmProtocol
    {
        protected readonly Settings S;
        protected readonly Uri Base;
        protected readonly CookieContainer Cookies = new CookieContainer();

        protected KvmProtocol(Settings s)
        {
            S = s;
            string url = (s.KvmUrl ?? "").Trim();
            if (url.Length == 0) throw new KvmException("Set KvmUrl in settings (e.g. https://192.168.1.50)");
            if (!url.Contains("://")) url = "https://" + url;
            Base = new Uri(url.TrimEnd('/') + "/");
        }

        public abstract string Name { get; }
        public abstract void Login();
        public abstract HttpWebRequest StreamRequest();
        public abstract Uri WsUri { get; }
        public abstract void ConfigureWs(ClientWebSocket ws);
        public abstract List<byte[]> OnConnect(bool relative);
        public abstract byte[] Ping();
        public abstract bool IsPong(byte[] m, int len);
        public abstract byte[] Abs(int buttons, double nx, double ny);
        /// <summary>Messages that move the button state from oldB to newB (pointer is at nx, ny).</summary>
        public abstract List<byte[]> Buttons(int oldB, int newB, double nx, double ny, bool relative);
        public abstract List<byte[]> Rel(int buttons, int dx, int dy);
        public abstract byte[] Wheel(int buttons, double nx, double ny, int steps, bool relative);
        /// <summary>
        /// A full frame of touch contacts for a HID touchscreen on the target, or null when this
        /// KVM has none (stock firmware). Coordinates 0..1 of the target screen.
        /// </summary>
        public virtual byte[] Touch(IList<TouchContact> contacts) { return null; }

        /// <summary>Messages for one physical key press/release; <paramref name="st"/> already includes it.</summary>
        public abstract List<byte[]> Key(Keyboard.Key k, bool down, KeyboardState st);

        /// <summary>WebSocket of the KVM's USB audio (UAC2 headset) bridge, or null when there is none.</summary>
        public virtual Uri AudioUri { get { return null; } }

        /// <summary>
        /// Make the KVM present (or stop presenting) its USB headset to the target. Returns false when
        /// the firmware has no such setting. Changing it re-attaches USB on the KVM.
        /// </summary>
        public virtual int SyncUsbAudio(bool want, bool mic) { return -1; }

        /// <summary>Handle a non-pong message from the device; returns a status line or null.</summary>
        public virtual string OnMessage(byte[] m, int len) { return null; }
        /// <summary>Extra numbers from the device for the stats overlay, or null.</summary>
        public virtual string PollDeviceStats() { return null; }

        protected Uri WsBase
        {
            get { return new Uri((Base.Scheme == "https" ? "wss" : "ws") + "://" + Base.Authority + Base.AbsolutePath); }
        }

        protected HttpWebRequest Request(string path, string method)
        {
            var r = (HttpWebRequest)WebRequest.Create(new Uri(Base, path));
            r.Method = method;
            r.CookieContainer = Cookies;
            r.Timeout = 8000;
            r.ReadWriteTimeout = 8000;
            r.KeepAlive = true;
            r.UserAgent = "PhoneCorner/1.0";
            return r;
        }

        protected static string ReadBody(HttpWebResponse resp)
        {
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) return sr.ReadToEnd();
        }

        protected static int StatusOf(WebException ex)
        {
            var r = ex.Response as HttpWebResponse;
            return r == null ? 0 : (int)r.StatusCode;
        }

        protected string Password
        {
            get { return Secrets.Unprotect(S.KvmPassword); }
        }

        protected static short Clamp16(int v) { return (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, v)); }
        protected static sbyte Clamp8(int v) { return (sbyte)Math.Max(-127, Math.Min(127, v)); }

        public static KvmProtocol Create(Settings s)
        {
            if (string.Equals(s.KvmType, "pikvm", StringComparison.OrdinalIgnoreCase)) return new PiKvmProtocol(s);
            return new EspKvmProtocol(s);
        }
    }

    // ====================================================================== ESPKVM
    // Source: github.com/espkvm/espkvm — docs/API.md, kvm_proto.h, http_server.c.

    internal sealed class EspKvmProtocol : KvmProtocol
    {
        const int AbsMax = 32767;

        public EspKvmProtocol(Settings s) : base(s) { }

        public override string Name { get { return "ESPKVM"; } }

        public override void Login()
        {
            if (string.IsNullOrEmpty(S.KvmPassword)) return; // "Require login" may be off on the device
            var r = Request("api/v1/auth/login", "POST");
            r.ContentType = "application/json";
            var body = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                { "user", string.IsNullOrEmpty(S.KvmUser) ? "admin" : S.KvmUser },
                { "password", Password },
            }));
            using (var rs = r.GetRequestStream()) rs.Write(body, 0, body.Length);
            try
            {
                using (var resp = (HttpWebResponse)r.GetResponse())
                {
                    string json = ReadBody(resp);
                    if (json.Contains("\"mustChange\":true") || json.Contains("\"mustChange\": true"))
                        throw new KvmException("ESPKVM still has its default password: change it in the ESPKVM web console first");
                }
            }
            catch (WebException ex)
            {
                int code = StatusOf(ex);
                if (code == 401 || code == 403) throw new KvmException("ESPKVM rejected the user/password");
                if (code == 0) throw new KvmException("Cannot reach " + Base.Host + ": " + ex.Message);
                throw;
            }
        }

        public override HttpWebRequest StreamRequest()
        {
            var r = Request("stream", "GET");
            r.Timeout = 10000;
            r.ReadWriteTimeout = 10000;
            return r;
        }

        public override Uri WsUri { get { return new Uri(WsBase, "ws"); } }

        public override Uri AudioUri { get { return new Uri(WsBase, "uac"); } }

        /// <summary>
        /// usb_audio = present a headset at all; usb_audio_mic = include its microphone (off keeps the
        /// phone on its own mic, e.g. for calls). Only keys the firmware has are touched.
        /// </summary>
        public override int SyncUsbAudio(bool want, bool mic)
        {
            try
            {
                Dictionary<string, object> cur;
                var get = Request("api/v1/settings", "GET");
                using (var resp = (HttpWebResponse)get.GetResponse())
                    cur = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(ReadBody(resp));
                object v, vm;
                if (cur == null || !cur.TryGetValue("usb_audio", out v)) return -1; // stock firmware
                var changes = new List<string>();
                if (!(v is bool) || (bool)v != want) changes.Add("\"usb_audio\":" + (want ? "true" : "false"));
                if (cur.TryGetValue("usb_audio_mic", out vm) && (!(vm is bool) || (bool)vm != mic))
                    changes.Add("\"usb_audio_mic\":" + (mic ? "true" : "false"));
                if (changes.Count == 0) return 0;

                var put = Request("api/v1/settings", "PUT");
                put.ContentType = "application/json";
                var body = Encoding.UTF8.GetBytes("{" + string.Join(",", changes) + "}");
                using (var rs = put.GetRequestStream()) rs.Write(body, 0, body.Length);
                using ((HttpWebResponse)put.GetResponse()) { }
                Log.Write("kvm: USB headset " + (want ? "on" : "off") + (want ? (mic ? " with microphone" : ", speaker only") : "") + " (" + string.Join(", ", changes) + ")");

                // The firmware applies this by dropping off the bus and coming back. After the phone has
                // recorded from the headset (Samsung's USB-audio offload), the phone stops answering on
                // that port until the KVM really powers its USB down - which a restart does, in ~8 s.
                var restart = Request("api/v1/system/restart", "POST");
                restart.Headers["X-ESP-KVM"] = "1";
                restart.ContentLength = 0;
                using ((HttpWebResponse)restart.GetResponse()) { }
                Log.Write("kvm: restarting the KVM so the phone sees the new USB device cleanly");
                return 1;
            }
            catch (Exception ex)
            {
                Log.Write("kvm: could not set usb_audio: " + ex.Message);
                return -1;
            }
        }

        public override void ConfigureWs(ClientWebSocket ws)
        {
            ws.Options.Cookies = Cookies;
        }

        public override List<byte[]> OnConnect(bool relative)
        {
            return new List<byte[]> { new byte[] { 0x07 } }; // take control from any browser console
        }

        public override byte[] Ping() { return new byte[] { 0x06 }; }
        public override bool IsPong(byte[] m, int len) { return len >= 1 && m[0] == 0x82; }

        public override byte[] Abs(int buttons, double nx, double ny)
        {
            return AbsMsg(buttons, nx, ny, 0);
        }

        static byte[] AbsMsg(int buttons, double nx, double ny, int wheel)
        {
            int x = (int)Math.Round(Math.Max(0, Math.Min(1, nx)) * AbsMax);
            int y = (int)Math.Round(Math.Max(0, Math.Min(1, ny)) * AbsMax);
            return new byte[] { 0x01, (byte)buttons, (byte)x, (byte)(x >> 8), (byte)y, (byte)(y >> 8), (byte)Clamp8(wheel), 0 };
        }

        static byte[] RelMsg(int buttons, int dx, int dy, int wheel)
        {
            short x = Clamp16(dx), y = Clamp16(dy);
            return new byte[] { 0x02, (byte)buttons, (byte)x, (byte)(x >> 8), (byte)y, (byte)(y >> 8), (byte)Clamp8(wheel), 0 };
        }

        public override List<byte[]> Buttons(int oldB, int newB, double nx, double ny, bool relative)
        {
            // Every pointer report carries the full button state.
            return new List<byte[]> { relative ? RelMsg(newB, 0, 0, 0) : AbsMsg(newB, nx, ny, 0) };
        }

        public override List<byte[]> Rel(int buttons, int dx, int dy)
        {
            return new List<byte[]> { RelMsg(buttons, dx, dy, 0) };
        }

        public override byte[] Wheel(int buttons, double nx, double ny, int steps, bool relative)
        {
            return relative ? RelMsg(buttons, 0, 0, steps) : AbsMsg(buttons, nx, ny, steps);
        }

        /// <summary>Boot-keyboard report: 0x03, modifiers, 6 keys.</summary>
        public override List<byte[]> Key(Keyboard.Key k, bool down, KeyboardState st)
        {
            var msg = new byte[8];
            msg[0] = 0x03;
            msg[1] = st.Modifiers;
            Buffer.BlockCopy(st.Keys6(), 0, msg, 2, 6);
            return new List<byte[]> { msg };
        }

        /// <summary>
        /// Opcode 0x0A (Phone Corner firmware branch "phone-touch-mic"): 0x0A, n, then n x
        /// { id u8, flags u8 (bit0 = touching), x u16 LE, y u16 LE } in 0..32767.
        /// </summary>
        public override byte[] Touch(IList<TouchContact> contacts)
        {
            int n = Math.Min(5, contacts.Count);
            var msg = new byte[2 + 6 * n];
            msg[0] = 0x0A;
            msg[1] = (byte)n;
            for (int i = 0; i < n; i++)
            {
                var c = contacts[i];
                int x = (int)Math.Round(Math.Max(0, Math.Min(1, c.X)) * AbsMax);
                int y = (int)Math.Round(Math.Max(0, Math.Min(1, c.Y)) * AbsMax);
                int o = 2 + 6 * i;
                msg[o] = (byte)c.Id;
                msg[o + 1] = (byte)(c.Down ? 1 : 0);
                msg[o + 2] = (byte)x; msg[o + 3] = (byte)(x >> 8);
                msg[o + 4] = (byte)y; msg[o + 5] = (byte)(y >> 8);
            }
            return msg;
        }

        public override string OnMessage(byte[] m, int len)
        {
            if (len >= 2 && m[0] == 0x83)
            {
                switch (m[1])
                {
                    case 0: return "another console has control";
                    case 3: return "view-only session (no input)";
                }
            }
            return null;
        }

        public override string PollDeviceStats()
        {
            try
            {
                var r = Request("api/v1/video/status", "GET");
                r.Timeout = 3000;
                using (var resp = (HttpWebResponse)r.GetResponse())
                {
                    var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(ReadBody(resp));
                    var sb = new StringBuilder();
                    object lag;
                    if (d.TryGetValue("lagMs", out lag) && lag is Dictionary<string, object>)
                    {
                        object total;
                        if (((Dictionary<string, object>)lag).TryGetValue("total", out total)) sb.Append("dev lag " + total + " ms");
                    }
                    object fps;
                    if (d.TryGetValue("fps", out fps)) sb.Append((sb.Length > 0 ? " · " : "") + "dev " + fps + " fps");
                    return sb.Length > 0 ? sb.ToString() : null;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    // ====================================================================== PiKVM
    // Source: github.com/pikvm/kvmd — kvmd/apps/kvmd/api/{auth,hid}.py, web/share/js/kvm/{session,mouse,stream_mjpeg}.js.

    internal sealed class PiKvmProtocol : KvmProtocol
    {
        public PiKvmProtocol(Settings s) : base(s) { }

        public override string Name { get { return "PiKVM"; } }

        void Auth(HttpWebRequest r)
        {
            r.Headers["X-KVMD-User"] = string.IsNullOrEmpty(S.KvmUser) ? "admin" : S.KvmUser;
            r.Headers["X-KVMD-Passwd"] = Password;
        }

        public override void Login()
        {
            var r = Request("api/auth/check", "GET");
            Auth(r);
            try
            {
                using ((HttpWebResponse)r.GetResponse()) { }
            }
            catch (WebException ex)
            {
                int code = StatusOf(ex);
                if (code == 401 || code == 403) throw new KvmException("PiKVM rejected the user/password");
                if (code == 0) throw new KvmException("Cannot reach " + Base.Host + ": " + ex.Message);
                throw;
            }
        }

        public override HttpWebRequest StreamRequest()
        {
            var r = Request("streamer/stream?key=phonecorner" + Environment.TickCount, "GET");
            Auth(r);
            r.Timeout = 10000;
            r.ReadWriteTimeout = 10000;
            return r;
        }

        public override Uri WsUri { get { return new Uri(WsBase, "api/ws?stream=0"); } }

        public override void ConfigureWs(ClientWebSocket ws)
        {
            ws.Options.SetRequestHeader("X-KVMD-User", string.IsNullOrEmpty(S.KvmUser) ? "admin" : S.KvmUser);
            ws.Options.SetRequestHeader("X-KVMD-Passwd", Password);
        }

        public override List<byte[]> OnConnect(bool relative)
        {
            return new List<byte[]>();
        }

        public override byte[] Ping() { return new byte[] { 0x00 }; }
        public override bool IsPong(byte[] m, int len) { return len == 1 && m[0] == 0xFF; }

        public override byte[] Abs(int buttons, double nx, double ny)
        {
            // kvmd's wire range is -32768..32767 (it remaps to the HID's 0..32767).
            int x = (int)Math.Round(-32768 + Math.Max(0, Math.Min(1, nx)) * 65535);
            int y = (int)Math.Round(-32768 + Math.Max(0, Math.Min(1, ny)) * 65535);
            return new byte[] { 0x03, (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y };
        }

        public override List<byte[]> Buttons(int oldB, int newB, double nx, double ny, bool relative)
        {
            var list = new List<byte[]>();
            string[] names = { "left", "right", "middle" };
            for (int i = 0; i < 3; i++)
            {
                int bit = 1 << i;
                if ((oldB & bit) == (newB & bit)) continue;
                var name = Encoding.ASCII.GetBytes(names[i]);
                var msg = new byte[2 + name.Length];
                msg[0] = 0x02;
                msg[1] = (byte)((newB & bit) != 0 ? 1 : 0);
                Buffer.BlockCopy(name, 0, msg, 2, name.Length);
                list.Add(msg);
            }
            return list;
        }

        public override List<byte[]> Rel(int buttons, int dx, int dy)
        {
            // [0x04, squash, (dx i8, dy i8)...]
            var pairs = new List<byte>();
            while (dx != 0 || dy != 0)
            {
                int sx = Math.Max(-127, Math.Min(127, dx)), sy = Math.Max(-127, Math.Min(127, dy));
                pairs.Add((byte)(sbyte)sx);
                pairs.Add((byte)(sbyte)sy);
                dx -= sx; dy -= sy;
            }
            var msg = new byte[2 + pairs.Count];
            msg[0] = 0x04;
            pairs.CopyTo(msg, 2);
            return new List<byte[]> { msg };
        }

        public override byte[] Wheel(int buttons, double nx, double ny, int steps, bool relative)
        {
            return new byte[] { 0x05, 0x00, 0x00, (byte)Clamp8(steps) };
        }

        /// <summary>kvmd key event: 0x01, flags (bit0 = pressed), KeyboardEvent.code in ASCII.</summary>
        public override List<byte[]> Key(Keyboard.Key k, bool down, KeyboardState st)
        {
            var name = Encoding.ASCII.GetBytes(k.Code);
            var msg = new byte[2 + name.Length];
            msg[0] = 0x01;
            msg[1] = (byte)(down ? 1 : 0);
            Buffer.BlockCopy(name, 0, msg, 2, name.Length);
            return new List<byte[]> { msg };
        }
    }

    // ====================================================================== secrets / TLS

    internal static class Secrets
    {
        const string Prefix = "dpapi:";

        /// <summary>Encrypts a plain-text password for the current Windows user (no-op if already encrypted).</summary>
        public static string Protect(string value)
        {
            if (string.IsNullOrEmpty(value) || value.StartsWith(Prefix)) return value;
            var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
            return Prefix + Convert.ToBase64String(enc);
        }

        public static string Unprotect(string value)
        {
            if (string.IsNullOrEmpty(value) || !value.StartsWith(Prefix)) return value ?? "";
            try
            {
                var dec = ProtectedData.Unprotect(Convert.FromBase64String(value.Substring(Prefix.Length)), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(dec);
            }
            catch (Exception)
            {
                throw new KvmException("Saved KVM password can't be decrypted on this account: retype it in settings");
            }
        }
    }

    internal static class KvmTls
    {
        static Settings _s;

        /// <summary>
        /// KVMs use self-signed certificates. Trust the first certificate seen for the configured host
        /// and pin it (KvmCertThumbprint); a different one later is refused.
        /// </summary>
        public static void Install(Settings s)
        {
            _s = s;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            ServicePointManager.DefaultConnectionLimit = 16; // video stream + websocket + status polling
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.ServerCertificateValidationCallback = (sender, cert, chain, errors) =>
            {
                if (errors == System.Net.Security.SslPolicyErrors.None) return true;
                if (cert == null || _s == null) return false;
                string thumb = cert.GetCertHashString();
                if (string.IsNullOrEmpty(_s.KvmCertThumbprint))
                {
                    _s.KvmCertThumbprint = thumb;
                    _s.Save();
                    Log.Write("kvm: pinned certificate " + thumb + " (" + cert.Subject + ")");
                    return true;
                }
                if (string.Equals(thumb, _s.KvmCertThumbprint, StringComparison.OrdinalIgnoreCase)) return true;
                Log.Write("kvm: certificate " + thumb + " does not match pinned " + _s.KvmCertThumbprint);
                return false;
            };
        }
    }
}
