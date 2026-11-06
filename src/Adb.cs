using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;

namespace PhoneCorner
{
    internal sealed class AdbDevice
    {
        public string Serial;
        public string State;
        public string Model;

        /// <summary>Wi-Fi transports: "ip:port" (adb tcpip) or "adb-XXXX._adb-tls-connect._tcp" (wireless debugging).</summary>
        public bool IsNetwork
        {
            get { return Serial.Contains(":") || Serial.Contains("._adb-tls-connect."); }
        }

        public override string ToString()
        {
            return Serial + " (" + (IsNetwork ? "Wi-Fi" : "USB") + (string.IsNullOrEmpty(Model) ? "" : ", " + Model) + ")";
        }
    }

    /// <summary>Thin wrapper around adb.exe. Always uses the adb that ships with scrcpy so the two never fight over the server version.</summary>
    internal sealed class Adb
    {
        public readonly string Path;

        public Adb(string path) { Path = path; }

        public string Run(string args, int timeoutMs)
        {
            var psi = new ProcessStartInfo(Path, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            try
            {
                using (var p = Process.Start(psi))
                {
                    var o = p.StandardOutput.ReadToEndAsync();
                    var e = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch (Exception) { }
                        Log.Write("adb " + args + ": timed out after " + timeoutMs + " ms");
                        return "";
                    }
                    return o.Result + e.Result;
                }
            }
            catch (Exception ex)
            {
                Log.Write("adb " + args + ": " + ex.Message);
                return "";
            }
        }

        public List<AdbDevice> Devices()
        {
            var list = new List<AdbDevice>();
            foreach (var raw in Run("devices -l", 15000).Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("List of") || line.StartsWith("*")) continue;
                var parts = Regex.Split(line, @"\s+");
                if (parts.Length < 2) continue;
                var d = new AdbDevice { Serial = parts[0], State = parts[1] };
                var m = Regex.Match(line, @"model:(\S+)");
                if (m.Success) d.Model = m.Groups[1].Value;
                list.Add(d);
            }
            return list;
        }

        public string Shell(string serial, string cmd, int timeoutMs)
        {
            return Run("-s " + serial + " shell " + cmd, timeoutMs);
        }

        /// <summary>Phone's natural (portrait) width / height, or 0 if unknown.</summary>
        public double DisplayAspect(string serial)
        {
            string o = Shell(serial, "wm size", 8000);
            var m = Regex.Match(o, @"Override size:\s*(\d+)x(\d+)");
            if (!m.Success) m = Regex.Match(o, @"Physical size:\s*(\d+)x(\d+)");
            if (!m.Success) return 0;
            double w = double.Parse(m.Groups[1].Value), h = double.Parse(m.Groups[2].Value);
            return Math.Min(w, h) / Math.Max(w, h);
        }

        public sealed class DisplayInfo
        {
            /// <summary>Current (override or physical) size, portrait.</summary>
            public int Width, Height, Density;
            /// <summary>"WxH" / "dpi" the user had overridden before us, or null.</summary>
            public string SizeOverride, DensityOverride;
        }

        public DisplayInfo ReadDisplay(string serial)
        {
            string size = Shell(serial, "wm size", 8000), dens = Shell(serial, "wm density", 8000);
            var phys = Regex.Match(size, @"Physical size:\s*(\d+)x(\d+)");
            var ovr = Regex.Match(size, @"Override size:\s*(\d+)x(\d+)");
            var pd = Regex.Match(dens, @"Physical density:\s*(\d+)");
            var od = Regex.Match(dens, @"Override density:\s*(\d+)");
            if (!phys.Success || !pd.Success) return null;
            var m = ovr.Success ? ovr : phys;
            int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value);
            return new DisplayInfo
            {
                Width = Math.Min(a, b),
                Height = Math.Max(a, b),
                Density = int.Parse((od.Success ? od : pd).Groups[1].Value),
                SizeOverride = ovr.Success ? ovr.Groups[1].Value + "x" + ovr.Groups[2].Value : null,
                DensityOverride = od.Success ? od.Groups[1].Value : null,
            };
        }

        public string WifiIp(string serial)
        {
            string o = Shell(serial, "ip -f inet addr show wlan0", 8000);
            var m = Regex.Match(o, @"inet (\d+\.\d+\.\d+\.\d+)/");
            return m.Success ? m.Groups[1].Value : null;
        }

        public bool Connect(string address)
        {
            string o = Run("connect " + address, 8000);
            return o.Contains("connected to") && !o.Contains("cannot") && !o.Contains("failed");
        }

        /// <summary>
        /// Puts adbd on the phone in TCP/IP mode (port 5555) while it is on USB, so the cable can be
        /// pulled later. Returns "ip:5555" or null. Lasts until the phone reboots.
        /// </summary>
        public string PrepareWifi(string usbSerial)
        {
            string ip = WifiIp(usbSerial);
            if (ip == null)
            {
                Log.Write("adb: phone has no Wi-Fi address (wlan0 down?)");
                return null;
            }
            string addr = ip + ":5555";
            if (Connect(addr)) return addr;

            Log.Write("adb: switching " + usbSerial + " to TCP/IP on " + addr);
            Run("-s " + usbSerial + " tcpip 5555", 8000);
            Thread.Sleep(2500); // adbd restarts on the phone; USB transport re-enumerates
            Run("-s " + usbSerial + " wait-for-device", 10000);
            return Connect(addr) ? addr : null;
        }

        /// <summary>Phones paired via Android 11+ "Wireless debugging" advertise themselves over mDNS.</summary>
        public bool ConnectViaMdns()
        {
            bool any = false;
            foreach (var line in Run("mdns services", 8000).Split('\n'))
            {
                if (!line.Contains("_adb-tls-connect._tcp")) continue;
                var m = Regex.Match(line, @"(\d+\.\d+\.\d+\.\d+:\d+)");
                if (m.Success && Connect(m.Groups[1].Value)) any = true;
            }
            return any;
        }
    }
}
