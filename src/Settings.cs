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
        public int MaxSize { get; set; }
        public int MaxFps { get; set; }
        public string VideoBitRate { get; set; }
        public bool TurnScreenOff { get; set; }
        public bool Audio { get; set; }
        public string ExtraScrcpyArgs { get; set; }

        // ---- KVM ----
        /// <summary>"espkvm" or "pikvm".</summary>
        public string KvmType { get; set; }
        /// <summary>Base URL, e.g. https://192.168.1.50</summary>
        public string KvmUrl { get; set; }
        public string KvmUser { get; set; }
        public string KvmPassword { get; set; }
        /// <summary>"absolute" or "relative".</summary>
        public string KvmPointer { get; set; }
        /// <summary>Crop the black pillar/letter-box bars around the mirrored phone image.</summary>
        public bool KvmAutoCrop { get; set; }
        /// <summary>Show fps / latency numbers on the KVM window.</summary>
        public bool ShowStats { get; set; }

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
            MaxSize = 1280;
            MaxFps = 60;
            VideoBitRate = "8M";
            TurnScreenOff = false;
            Audio = false;
            ExtraScrcpyArgs = "";

            KvmType = "espkvm";
            KvmUrl = "";
            KvmUser = "admin";
            KvmPassword = "";
            KvmPointer = "absolute";
            KvmAutoCrop = true;
            ShowStats = true;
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
