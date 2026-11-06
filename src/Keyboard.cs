using System;
using System.Collections.Generic;

namespace PhoneCorner
{
    /// <summary>
    /// Physical keys (Windows scan codes) to USB HID usages and to the web KeyboardEvent.code names
    /// PiKVM wants. Physical, not characters: the phone applies its own keyboard layout, so Hebrew,
    /// English or anything else comes out as the phone is set (Ctrl+Space switches on Android).
    /// </summary>
    internal static class Keyboard
    {
        public sealed class Key
        {
            public byte Usage;   // HID usage (keyboard page)
            public string Code;  // KeyboardEvent.code
            public byte ModBit;  // non-zero for modifiers (bit in the boot report's modifier byte)
        }

        static readonly Dictionary<int, Key> Map = new Dictionary<int, Key>();

        static void Add(int scan, bool ext, byte usage, string code, byte mod = 0)
        {
            Map[(ext ? 0x100 : 0) | scan] = new Key { Usage = usage, Code = code, ModBit = mod };
        }

        static Keyboard()
        {
            string letters = "abcdefghijklmnopqrstuvwxyz";
            int[] letterScan = { 0x1E, 0x30, 0x2E, 0x20, 0x12, 0x21, 0x22, 0x23, 0x17, 0x24, 0x25, 0x26, 0x32, 0x31, 0x18, 0x19, 0x10, 0x13, 0x1F, 0x14, 0x16, 0x2F, 0x11, 0x2D, 0x15, 0x2C };
            for (int i = 0; i < 26; i++) Add(letterScan[i], false, (byte)(0x04 + i), "Key" + char.ToUpper(letters[i]));
            for (int d = 1; d <= 9; d++) Add(0x01 + d, false, (byte)(0x1D + d), "Digit" + d);
            Add(0x0B, false, 0x27, "Digit0");

            Add(0x1C, false, 0x28, "Enter"); Add(0x01, false, 0x29, "Escape"); Add(0x0E, false, 0x2A, "Backspace");
            Add(0x0F, false, 0x2B, "Tab"); Add(0x39, false, 0x2C, "Space"); Add(0x0C, false, 0x2D, "Minus");
            Add(0x0D, false, 0x2E, "Equal"); Add(0x1A, false, 0x2F, "BracketLeft"); Add(0x1B, false, 0x30, "BracketRight");
            Add(0x2B, false, 0x31, "Backslash"); Add(0x27, false, 0x33, "Semicolon"); Add(0x28, false, 0x34, "Quote");
            Add(0x29, false, 0x35, "Backquote"); Add(0x33, false, 0x36, "Comma"); Add(0x34, false, 0x37, "Period");
            Add(0x35, false, 0x38, "Slash"); Add(0x3A, false, 0x39, "CapsLock"); Add(0x56, false, 0x64, "IntlBackslash");
            for (int f = 1; f <= 10; f++) Add(0x3A + f, false, (byte)(0x39 + f), "F" + f);
            Add(0x57, false, 0x44, "F11"); Add(0x58, false, 0x45, "F12");

            Add(0x52, true, 0x49, "Insert"); Add(0x47, true, 0x4A, "Home"); Add(0x49, true, 0x4B, "PageUp");
            Add(0x53, true, 0x4C, "Delete"); Add(0x4F, true, 0x4D, "End"); Add(0x51, true, 0x4E, "PageDown");
            Add(0x4D, true, 0x4F, "ArrowRight"); Add(0x4B, true, 0x50, "ArrowLeft"); Add(0x50, true, 0x51, "ArrowDown");
            Add(0x48, true, 0x52, "ArrowUp"); Add(0x37, true, 0x46, "PrintScreen"); Add(0x5D, true, 0x65, "ContextMenu");

            Add(0x45, false, 0x53, "NumLock"); Add(0x35, true, 0x54, "NumpadDivide"); Add(0x37, false, 0x55, "NumpadMultiply");
            Add(0x4A, false, 0x56, "NumpadSubtract"); Add(0x4E, false, 0x57, "NumpadAdd"); Add(0x1C, true, 0x58, "NumpadEnter");
            int[] padScan = { 0x52, 0x4F, 0x50, 0x51, 0x4B, 0x4C, 0x4D, 0x47, 0x48, 0x49 };
            for (int n = 0; n <= 9; n++) Add(padScan[n], false, (byte)(n == 0 ? 0x62 : 0x58 + n), "Numpad" + n);
            Add(0x53, false, 0x63, "NumpadDecimal");

            Add(0x1D, false, 0xE0, "ControlLeft", 0x01); Add(0x2A, false, 0xE1, "ShiftLeft", 0x02);
            Add(0x38, false, 0xE2, "AltLeft", 0x04); Add(0x5B, true, 0xE3, "MetaLeft", 0x08);
            Add(0x1D, true, 0xE4, "ControlRight", 0x10); Add(0x36, false, 0xE5, "ShiftRight", 0x20);
            Add(0x38, true, 0xE6, "AltRight", 0x40); Add(0x5C, true, 0xE7, "MetaRight", 0x80);
        }

        /// <summary>Key for a WM_KEYDOWN/UP lParam (scan code in bits 16-23, extended flag in bit 24), or null.</summary>
        public static Key FromLParam(long lParam)
        {
            int scan = (int)((lParam >> 16) & 0xFF);
            bool ext = ((lParam >> 24) & 1) != 0;
            Key k;
            return Map.TryGetValue((ext ? 0x100 : 0) | scan, out k) ? k : null;
        }
    }

    /// <summary>Keyboard state as a USB boot keyboard sees it: modifier bits plus up to 6 keys held.</summary>
    internal sealed class KeyboardState
    {
        public byte Modifiers;
        public readonly List<byte> Held = new List<byte>();

        /// <summary>Applies a press/release; false if nothing changed (auto-repeat, unknown key).</summary>
        public bool Apply(Keyboard.Key k, bool down)
        {
            if (k.ModBit != 0)
            {
                byte m = down ? (byte)(Modifiers | k.ModBit) : (byte)(Modifiers & ~k.ModBit);
                if (m == Modifiers) return false;
                Modifiers = m;
                return true;
            }
            if (down)
            {
                if (Held.Contains(k.Usage) || Held.Count >= 6) return false;
                Held.Add(k.Usage);
                return true;
            }
            return Held.Remove(k.Usage);
        }

        public byte[] Keys6()
        {
            var keys = new byte[6];
            for (int i = 0; i < Held.Count && i < 6; i++) keys[i] = Held[i];
            return keys;
        }

        public void Clear()
        {
            Modifiers = 0;
            Held.Clear();
        }
    }
}
