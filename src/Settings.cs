using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace PhoneCorner
{
    /// <summary>User settings, stored as phone-corner.json next to the exe.</summary>
    public sealed class Settings
    {
        // ---- general ----
        /// <summary>"adb" (scrcpy, needs USB debugging) or "kvm" (HDMI capture + USB HID, no developer mode).</summary>
        public string Mode { get; set; }
        /// <summary>Long side of the phone window as a percentage of the work-area height.</summary>
        public int SizePercent { get; set; }
        /// <summary>"bottom-right", "bottom-left", "top-right", "top-left".</summary>
        public string Corner { get; set; }
        /// <summary>Gap to the screen edge, in DIPs (scaled by monitor DPI).</summary>
        public int MarginDip { get; set; }
        /// <summary>Corner radius as a percentage of the window's short side.</summary>
        public double CornerRadiusPercent { get; set; }
        /// <summary>"region" (any radius, hard edge), "dwm" (Windows 11 small smooth radius) or "none".</summary>
        public string CornerStyle { get; set; }
        /// <summary>"primary" or a Screen.DeviceName such as \\.\DISPLAY1.</summary>
        public string Monitor { get; set; }
        /// <summary>Global show/hide hotkey, e.g. "Ctrl+Alt+P".</summary>
        public string Hotkey { get; set; }
        public bool HideFromTaskbar { get; set; }

        // ---- ADB / scrcpy ----
        /// <summary>Empty = auto-detect (PATH, winget install folder, .\scrcpy\).</summary>
        public string ScrcpyPath { get; set; }
        /// <summary>"auto" (USB if plugged, else Wi-Fi), "usb" or "wifi".</summary>
        public string Connection { get; set; }
        /// <summary>Last known Wi-Fi address of the phone (learned automatically over USB).</summary>
        public string WifiAddress { get; set; }
        /// <summary>While on USB, switch adbd to TCP/IP so the cable can be pulled later.</summary>
        public bool PrepareWifiOverUsb { get; set; }
        /// <summary>
        /// Video resolution (long side). -1 = match the window (phone encodes at window size: sharpest,
        /// least bandwidth), 0 = phone's native resolution, N = cap at N pixels. Anything but -1 uses
        /// the OpenGL renderer, whose mipmaps keep downscaled text clean.
        /// </summary>
        public int MaxSize { get; set; }
        public int MaxFps { get; set; }
        public string VideoBitRate { get; set; }
        public bool TurnScreenOff { get; set; }
        public bool Audio { get; set; }
        /// <summary>
        /// "uhid": scrcpy acts as a real USB keyboard, so the phone's own keyboard languages apply
        /// (Hebrew works; switch language on the phone side). "sdk": injected key events (ASCII only).
        /// </summary>
        public string Keyboard { get; set; }
        public string ExtraScrcpyArgs { get; set; }
        /// <summary>
        /// Set while the phone's display size/density is overridden for pixel-perfect mode:
        /// "serial|size-to-restore|density-to-restore" ("reset" = no previous override).
        /// Lets the next start undo it if the app was killed.
        /// </summary>
        public string WmRestore { get; set; }

        // ---- KVM ----
        /// <summary>"espkvm", "pikvm" or "picokvm" (Luckfox PicoKVM / JetKVM: WebRTC in a WebView2).</summary>
        public string KvmType { get; set; }
        /// <summary>Base URL, e.g. https://192.168.1.50</summary>
        public string KvmUrl { get; set; }
        public string KvmUser { get; set; }
        public string KvmPassword { get; set; }
        /// <summary>
        /// "touch": tap where you touch, using the KVM's relative mouse (Android ignores absolute
        /// mice: it only takes absolute X/Y from devices that report touch). Each touch-down sends
        /// the cursor to the top-left corner and then jumps to the target in one report, which
        /// Android moves linearly.
        /// "absolute": the KVM's absolute pointer (PCs, Samsung DeX). "relative": trackpad.
        /// </summary>
        public string KvmPointer { get; set; }
        /// <summary>Phone's screen in pixels, portrait (S24: 1080x2340). Used by "touch" pointer mode.</summary>
        public string KvmPhoneSize { get; set; }
        /// <summary>Phone pixels the cursor moves per mouse count (S24 measured: 3.065, about density/160).</summary>
        public double KvmPixelsPerCount { get; set; }
        /// <summary>Crop the black pillar/letter-box bars around the mirrored phone image.</summary>
        public bool KvmAutoCrop { get; set; }
        /// <summary>Show fps / latency numbers on the KVM window.</summary>
        public bool ShowStats { get; set; }
        /// <summary>Phone screen short side / long side (S24: 1080 / 2340). Used to find the phone inside the HDMI frame.</summary>
        public double KvmPhoneAspect { get; set; }
        /// <summary>
        /// What the KVM's absolute pointer range covers on the phone: "phone" (its own screen, the
        /// usual case in screen-mirroring) or "frame" (the whole HDMI picture, e.g. Samsung DeX).
        /// </summary>
        public string KvmInputSpace { get; set; }
        /// <summary>
        /// Touchscreen mode: "frame" (default) = touch coordinates span the whole HDMI picture,
        /// because Android ties a USB touchscreen to the display it mirrors to; "phone" = just the phone.
        /// </summary>
        public string KvmTouchSpace { get; set; }
        /// <summary>Relative (trackpad) mode: cursor counts per window pixel.</summary>
        public double KvmRelativeGain { get; set; }
        /// <summary>Play what the phone sends to the KVM's USB headset (needs the KVM audio firmware).</summary>
        public bool KvmAudioOut { get; set; }
        /// <summary>Let the phone use the laptop microphone through the KVM's USB headset; opened only while the phone records.</summary>
        public bool KvmMic { get; set; }
        /// <summary>Test aid: send a 1 kHz tone to the phone instead of the laptop microphone.</summary>
        public bool KvmMicTestTone { get; set; }
        /// <summary>SHA-1 of the KVM's self-signed certificate, pinned on first connect.</summary>
        public string KvmCertThumbprint { get; set; }
        /// <summary>PicoKVM door service (door.sh): its token; empty hides the door controls.</summary>
        public string KvmDoorToken { get; set; }
        public int KvmDoorPort { get; set; }
        /// <summary>Last LED colour sent to the cell, "R,G,B".</summary>
        public string KvmDoorLed { get; set; }
        /// <summary>The cell light fades in and out instead of staying steady (needs the hive KVM app).</summary>
        public bool KvmDoorBreathe { get; set; }
        /// <summary>Offer this PC's camera to the phone as a USB camera (needs the hive KVM app). Off by default:
        /// switching it re-plugs the phone's USB connection.</summary>
        public bool KvmCamera { get; set; }

        public Settings()
        {
            Mode = "adb";
            SizePercent = 60;
            Corner = "bottom-right";
            MarginDip = 12;
            CornerRadiusPercent = 9;
            CornerStyle = "region";
            Monitor = "primary";
            Hotkey = "Ctrl+Alt+P";
            HideFromTaskbar = true;

            ScrcpyPath = "";
            Connection = "auto";
            WifiAddress = "";
            PrepareWifiOverUsb = true;
            MaxSize = -1;
            MaxFps = 60;
            VideoBitRate = "8M";
            TurnScreenOff = false;
            Audio = false;
            Keyboard = "uhid";
            ExtraScrcpyArgs = "";
            WmRestore = "";

            KvmType = "espkvm";
            KvmUrl = "";
            KvmUser = "admin";
            KvmPassword = "";
            KvmPointer = "touch";
            KvmPhoneSize = "1080x2340";
            KvmPixelsPerCount = 3.065;
            KvmAutoCrop = true;
            ShowStats = true;
            KvmPhoneAspect = 1080.0 / 2340.0;
            KvmInputSpace = "phone";
            KvmTouchSpace = "frame";
            KvmRelativeGain = 3.0;
            KvmCertThumbprint = "";
            KvmDoorToken = "";
            KvmDoorPort = 7300;
            KvmDoorLed = "0,0,0";
            KvmAudioOut = true;
            KvmMic = true;
        }

        public static string FilePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "phone-corner.json"); }
        }

        public static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(FilePath, Encoding.UTF8));
                    if (s != null) return s;
                }
            }
            catch (Exception ex)
            {
                Log.Write("settings: failed to read " + FilePath + ": " + ex.Message + " (using defaults)");
            }
            var d = new Settings();
            d.Save();
            return d;
        }

        public void Save()
        {
            try
            {
                File.WriteAllText(FilePath, Json.Indent(new JavaScriptSerializer().Serialize(this)), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.Write("settings: failed to save: " + ex.Message);
            }
        }
    }

    internal static class Json
    {
        /// <summary>Pretty-prints compact JSON so the settings file is easy to hand-edit.</summary>
        public static string Indent(string json)
        {
            var sb = new StringBuilder();
            int depth = 0;
            bool inString = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (inString)
                {
                    sb.Append(c);
                    if (c == '\\' && i + 1 < json.Length) { sb.Append(json[++i]); }
                    else if (c == '"') inString = false;
                    continue;
                }
                switch (c)
                {
                    case '"': inString = true; sb.Append(c); break;
                    case '{':
                    case '[':
                        sb.Append(c); depth++; sb.Append('\n').Append(' ', depth * 2); break;
                    case '}':
                    case ']':
                        depth--; sb.Append('\n').Append(' ', depth * 2).Append(c); break;
                    case ',': sb.Append(c).Append('\n').Append(' ', depth * 2); break;
                    case ':': sb.Append(": "); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString() + "\n";
        }
    }

    internal static class Log
    {
        static readonly object Gate = new object();

        public static string FilePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "phone-corner.log"); }
        }

        public static void Write(string line)
        {
            lock (Gate)
            {
                try
                {
                    var fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > 2 * 1024 * 1024) fi.Delete();
                    File.AppendAllText(FilePath, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + line + Environment.NewLine, Encoding.UTF8);
                }
                catch (Exception) { }
            }
        }
    }
}
