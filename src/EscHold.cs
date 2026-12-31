using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PhoneCorner
{
    /// <summary>
    /// While the page holds the mouse (pointer lock), a browser lets go at the first touch of Esc
    /// and a page cannot prevent it. This takes Esc before the browser sees it: held for three
    /// seconds it releases the mouse, a shorter press is passed on as an ordinary Esc.
    /// The keyboard hook exists only while the mouse is held.
    /// </summary>
    internal sealed class EscHold : IDisposable
    {
        const int HoldMs = 3000;
        const int WH_KEYBOARD_LL = 13, VK_ESCAPE = 0x1B, LLKHF_UP = 0x80;

        delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);

        readonly Func<IntPtr> _window;
        readonly Action _tap, _release;
        readonly HookProc _proc;        // kept in a field: Windows calls it for as long as the hook lives
        readonly Timer _timer = new Timer { Interval = 50 };
        readonly Stopwatch _since = new Stopwatch();
        IntPtr _hook;
        bool _active, _down, _released, _tapDue;

        /// <param name="window">the window that must be in front for Esc to be taken</param>
        /// <param name="tap">a short Esc</param>
        /// <param name="release">Esc held for three seconds</param>
        public EscHold(Func<IntPtr> window, Action tap, Action release)
        {
            _window = window;
            _tap = tap;
            _release = release;
            _proc = OnKey;
            _timer.Tick += (o, e) => Tick();
        }

        /// <summary>Follows the page: true while it holds the mouse.</summary>
        public void Set(bool active)
        {
            _active = active;
            if (active && _hook == IntPtr.Zero)
            {
                _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
                if (_hook == IntPtr.Zero) Log.Write("esc: no keyboard hook (error " + Marshal.GetLastWin32Error() + "); Esc releases the mouse at once");
            }
            // After a release Esc is still down: keep taking it until it comes up, so the end of
            // a long press does not reach the phone.
            else if (!active && !_down) Unhook();
        }

        IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
        {
            // KBDLLHOOKSTRUCT: vkCode, scanCode, flags, ...
            if (code >= 0 && Marshal.ReadInt32(lParam) == VK_ESCAPE)
            {
                bool up = (Marshal.ReadInt32(lParam, 8) & LLKHF_UP) != 0;
                if (up && _down)
                {
                    _down = false;
                    // The timer does the rest: calls into WebView2 are not allowed from inside a hook.
                    _tapDue = !_released && _active;
                    return new IntPtr(1);
                }
                if (!up && _down) return new IntPtr(1);     // auto-repeat
                if (!up && _active && GetForegroundWindow() == _window())
                {
                    _down = true;
                    _released = false;
                    _since.Restart();
                    _timer.Start();
                    return new IntPtr(1);
                }
            }
            return CallNextHookEx(_hook, code, wParam, lParam);
        }

        void Tick()
        {
            if (!_down)
            {
                _timer.Stop();
                if (_tapDue) { _tapDue = false; _tap(); }
                if (!_active) Unhook();
                return;
            }
            if (!_released && _since.ElapsedMilliseconds >= HoldMs)
            {
                _released = true;
                _release();
            }
            // An Esc whose release never arrived (the lock screen took it) must not stay "down".
            if (_since.ElapsedMilliseconds > 30000) _down = false;
        }

        void Unhook()
        {
            if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        public void Dispose()
        {
            _active = _down = false;
            _timer.Dispose();
            Unhook();
        }
    }
}
