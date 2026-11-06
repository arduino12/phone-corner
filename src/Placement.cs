using System;
using System.Drawing;
using System.Windows.Forms;

namespace PhoneCorner
{
    /// <summary>Where the phone window goes and how its corners are cut.</summary>
    internal static class Placement
    {
        public static Screen TargetScreen(Settings s)
        {
            if (!string.IsNullOrEmpty(s.Monitor) && s.Monitor != "primary")
            {
                foreach (var sc in Screen.AllScreens)
                    if (string.Equals(sc.DeviceName, s.Monitor, StringComparison.OrdinalIgnoreCase)) return sc;
            }
            return Screen.PrimaryScreen;
        }

        /// <summary>
        /// Rectangle (physical pixels) for content with the given aspect ratio (width / height),
        /// anchored to the configured corner of the work area (i.e. above the taskbar).
        /// </summary>
        public static Rectangle Compute(Settings s, double aspect)
        {
            return Compute(s, aspect, Size.Empty);
        }

        /// <summary>Room kept above/below the phone for the toolbar pill (DIPs).</summary>
        public const int ToolbarReserveDip = 42;

        /// <summary>
        /// Like Compute(s, aspect), but in pixel-perfect mode (SizePercent 0) the window is exactly
        /// <paramref name="pixelSize"/>, so one video pixel is one screen pixel. If that doesn't fit,
        /// the largest size that does is used instead.
        /// </summary>
        public static Rectangle Compute(Settings s, double aspect, Size pixelSize)
        {
            Rectangle work = TargetScreen(s).WorkingArea;
            double scale = Native.ScaleFor(work);
            int margin = (int)Math.Round(s.MarginDip * scale);
            int w, h;

            if (s.SizePercent <= 0)
            {
                Size fit = MaxFit(s, aspect);
                bool fits = !pixelSize.IsEmpty && pixelSize.Width <= work.Width - 2 * margin &&
                            pixelSize.Height <= work.Height - 2 * margin - (int)Math.Round(ToolbarReserveDip * scale);
                w = fits ? pixelSize.Width : fit.Width;
                h = fits ? pixelSize.Height : fit.Height;
            }
            else
            {
                int pct = Math.Max(15, Math.Min(95, s.SizePercent));
                int longSide = (int)Math.Round(work.Height * pct / 100.0);
                if (aspect <= 1.0)
                {
                    h = longSide;
                    w = (int)Math.Round(h * aspect);
                }
                else
                {
                    w = longSide;
                    h = (int)Math.Round(w / aspect);
                }
                // Never exceed the work area.
                if (w > work.Width - 2 * margin) { w = work.Width - 2 * margin; h = (int)Math.Round(w / aspect); }
                if (h > work.Height - 2 * margin) { h = work.Height - 2 * margin; w = (int)Math.Round(h * aspect); }
            }

            string c = (s.Corner ?? "bottom-right").ToLowerInvariant();
            int x = c.EndsWith("left") ? work.Left + margin : work.Right - margin - w;
            int y = c.StartsWith("top") ? work.Top + margin : work.Bottom - margin - h;
            return new Rectangle(x, y, w, h);
        }

        /// <summary>
        /// Largest window with this aspect that fits the work area (leaving room for the toolbar),
        /// with both sides multiples of 16: phone H.264 encoders pad other widths (440 came out as 448).
        /// </summary>
        public static Size MaxFit(Settings s, double aspect)
        {
            Rectangle work = TargetScreen(s).WorkingArea;
            double scale = Native.ScaleFor(work);
            int margin = (int)Math.Round(s.MarginDip * scale);
            int availW = work.Width - 2 * margin;
            int availH = work.Height - 2 * margin - (int)Math.Round(ToolbarReserveDip * scale);
            int h = availH, w = (int)Math.Floor(h * aspect);
            if (w > availW) { w = availW; h = (int)Math.Floor(w / aspect); }
            return new Size(w - w % 16, h - h % 16);
        }

        public static int RadiusFor(Settings s, Size size)
        {
            int shortSide = Math.Min(size.Width, size.Height);
            return Math.Max(0, (int)Math.Round(shortSide * s.CornerRadiusPercent / 100.0));
        }

        /// <summary>Round the corners of any top-level window (works across processes).</summary>
        public static void Shape(IntPtr hwnd, Settings s, Size size)
        {
            string style = (s.CornerStyle ?? "region").ToLowerInvariant();
            if (style == "dwm")
            {
                Native.SetWindowRgn(hwnd, IntPtr.Zero, true);
                int pref = Native.DWMWCP_ROUND;
                int hr = Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, 4);
                if (hr != 0) Log.Write("dock: DWM corner preference failed, hr=0x" + hr.ToString("X8"));
                return;
            }
            int none = Native.DWMWCP_DONOTROUND;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref none, 4);
            if (style == "none")
            {
                Native.SetWindowRgn(hwnd, IntPtr.Zero, true);
                return;
            }
            int d = 2 * RadiusFor(s, size);
            // The region is owned by the window after SetWindowRgn succeeds; right/bottom are exclusive.
            IntPtr rgn = Native.CreateRoundRectRgn(0, 0, size.Width + 1, size.Height + 1, d, d);
            Native.SetWindowRgn(hwnd, rgn, true);
        }

        /// <summary>Keep a window off the taskbar and Alt+Tab (it is a widget, not an app).</summary>
        public static void MakeToolWindow(IntPtr hwnd)
        {
            long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            long want = (ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW;
            if (want == ex) return;
            // The taskbar only notices the change if the window is re-shown.
            bool visible = Native.IsWindowVisible(hwnd);
            if (visible) Native.ShowWindow(hwnd, Native.SW_HIDE);
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(want));
            if (visible) Native.ShowWindow(hwnd, Native.SW_SHOWNOACTIVATE);
        }
    }
}
