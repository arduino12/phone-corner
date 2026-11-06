using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace PhoneCorner
{
    /// <summary>
    /// Two-way sound with the phone through the KVM's USB audio (UAC2 headset) — WebSocket /uac:
    ///   client -> device  0x01                     subscribe
    ///   client -> device  0x11 + s16le mono 48 kHz  laptop microphone (only while the phone records)
    ///   device -> client  0x10 + s16le stereo 48 kHz  what the phone plays into the USB headset
    ///   device -> client  0x12, flags               bit0 = phone is playing, bit1 = phone is recording
    /// </summary>
    internal sealed class AudioChannel : IDisposable
    {
        readonly KvmProtocol _p;
        readonly Settings _s;
        readonly ClientWebSocket _ws = new ClientWebSocket();
        readonly object _sendGate = new object();
        WaveOut _out;
        WaveIn _in;
        CancellationToken _ct;

        public volatile int Flags;
        public long FramesPlayed, FramesSent;

        public AudioChannel(KvmProtocol p, Settings s)
        {
            _p = p;
            _s = s;
        }

        /// <summary>Runs until the connection drops. Throws WebException-ish errors (404: firmware without USB audio).</summary>
        public void Run(CancellationToken ct)
        {
            _ct = ct;
            _p.ConfigureWs(_ws);
            _ws.ConnectAsync(_p.AudioUri, ct).Wait(ct);
            Log.Write("audio: connected " + _p.AudioUri);
            Send(new byte[] { 0x01 });

            var buf = new byte[16384];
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
                if (n < 1) continue;

                if (buf[0] == 0x10 && n > 1)
                {
                    for (int i = 1; i + 1 < n; i += 2) { short v = (short)(buf[i] | buf[i + 1] << 8); _rxSq += v * (double)v; _rxSamples++; }
                    if (++FramesPlayed % 500 == 0)
                    {
                        Log.Write(string.Format("audio: phone -> laptop {0} frames, {1} bytes each, rms {2:0}", FramesPlayed, n - 1, Math.Sqrt(_rxSq / Math.Max(1, _rxSamples))));
                        _rxSq = 0; _rxSamples = 0;
                    }
                    if (!_s.KvmAudioOut) continue;
                    if (_out == null) _out = new WaveOut(48000, 2);
                    _out.Write(buf, 1, n - 1);
                }
                else if (buf[0] == 0x12 && n >= 2)
                {
                    int f = buf[1];
                    if (f != Flags) Log.Write("audio: phone " + ((f & 1) != 0 ? "playing" : "silent") + ", " + ((f & 2) != 0 ? "recording" : "not recording"));
                    Flags = f;
                    bool wantMic = (f & 2) != 0 && _s.KvmMic;
                    if (wantMic && _in == null && _tone == null)
                    {
                        if (_s.KvmMicTestTone) StartTone();
                        // The laptop microphone is opened only while the phone actually records.
                        else _in = new WaveIn(48000, 1, 480, OnMic);
                    }
                    else if (!wantMic)
                    {
                        if (_in != null) { _in.Dispose(); _in = null; }
                        StopTone();
                    }
                    if ((f & 1) == 0 && _out != null) { _out.Dispose(); _out = null; }
                }
            }
        }

        double _rxSq;
        long _rxSamples;
        Thread _tone;
        volatile bool _toneStop;

        /// <summary>Test aid ("KvmMicTestTone"): a 1 kHz tone instead of the microphone, 10 ms per message.</summary>
        void StartTone()
        {
            _toneStop = false;
            _tone = new Thread(() =>
            {
                Log.Write("audio: sending a 1 kHz test tone instead of the microphone");
                var pcm = new byte[960];
                double ph = 0;
                var sw = Stopwatch.StartNew();
                for (long n = 0; !_toneStop; n++)
                {
                    for (int i = 0; i < 480; i++)
                    {
                        short v = (short)(Math.Sin(ph) * 8000);
                        ph += 2 * Math.PI * 1000 / 48000;
                        pcm[2 * i] = (byte)v; pcm[2 * i + 1] = (byte)(v >> 8);
                    }
                    OnMic(pcm, pcm.Length);
                    long due = (n + 1) * 10 - sw.ElapsedMilliseconds;
                    if (due > 0) Thread.Sleep((int)due);
                }
            }) { IsBackground = true, Name = "mic-tone" };
            _tone.Start();
        }

        void StopTone()
        {
            if (_tone == null) return;
            _toneStop = true;
            _tone.Join(500);
            _tone = null;
        }

        int _quietFrames;
        public volatile bool MicSilent;

        void OnMic(byte[] pcm, int len)
        {
            // A muted laptop microphone, or one Windows' privacy settings block, delivers exact
            // zeros; say so instead of leaving the phone's caller wondering. Noise-suppressing
            // arrays (Intel Smart Sound and the like) gate a quiet room down to a sample or two,
            // which is not that.
            int peak = 0;
            for (int i = 0; i + 1 < len; i += 2) { int v = Math.Abs((short)(pcm[i] | pcm[i + 1] << 8)); if (v > peak) peak = v; }
            if (peak == 0) { if (++_quietFrames == 300) { MicSilent = true; Log.Write("audio: the laptop microphone sends digital silence (muted, or blocked in Windows' privacy settings?)"); } }
            else { _quietFrames = 0; MicSilent = false; }

            var msg = new byte[len + 1];
            msg[0] = 0x11;
            Buffer.BlockCopy(pcm, 0, msg, 1, len);
            try { Send(msg); FramesSent++; } catch (Exception) { }
        }

        void Send(byte[] data)
        {
            lock (_sendGate)
                _ws.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, true, _ct).Wait(_ct);
        }

        public void Dispose()
        {
            StopTone();
            if (_in != null) { _in.Dispose(); _in = null; }
            if (_out != null) { _out.Dispose(); _out = null; }
            try { _ws.Abort(); } catch (Exception) { }
            try { _ws.Dispose(); } catch (Exception) { }
        }
    }

    // ====================================================================== WinMM

    internal static class WinMM
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEFORMATEX
        {
            public ushort wFormatTag, nChannels;
            public uint nSamplesPerSec, nAvgBytesPerSec;
            public ushort nBlockAlign, wBitsPerSample, cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WAVEHDR
        {
            public IntPtr lpData;
            public int dwBufferLength, dwBytesRecorded;
            public IntPtr dwUser;
            public int dwFlags, dwLoops;
            public IntPtr lpNext, reserved;
        }

        public const int WHDR_DONE = 1;
        public const int CALLBACK_EVENT = 0x50000;

        [DllImport("winmm.dll")] public static extern int waveOutOpen(out IntPtr h, int dev, ref WAVEFORMATEX f, IntPtr cb, IntPtr inst, int flags);
        [DllImport("winmm.dll")] public static extern int waveOutPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveOutUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveOutWrite(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveOutReset(IntPtr h);
        [DllImport("winmm.dll")] public static extern int waveOutClose(IntPtr h);
        [DllImport("winmm.dll")] public static extern int waveInOpen(out IntPtr h, int dev, ref WAVEFORMATEX f, IntPtr cb, IntPtr inst, int flags);
        [DllImport("winmm.dll")] public static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] public static extern int waveInStart(IntPtr h);
        [DllImport("winmm.dll")] public static extern int waveInReset(IntPtr h);
        [DllImport("winmm.dll")] public static extern int waveInClose(IntPtr h);

        public static WAVEFORMATEX Pcm16(int rate, int channels)
        {
            return new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = (ushort)channels,
                nSamplesPerSec = (uint)rate,
                wBitsPerSample = 16,
                nBlockAlign = (ushort)(channels * 2),
                nAvgBytesPerSec = (uint)(rate * channels * 2),
            };
        }

        public static readonly int HdrSize = Marshal.SizeOf(typeof(WAVEHDR));

        public static IntPtr NewHeader(int bytes)
        {
            IntPtr hdr = Marshal.AllocHGlobal(HdrSize);
            var h = new WAVEHDR { lpData = Marshal.AllocHGlobal(bytes), dwBufferLength = bytes, dwFlags = WHDR_DONE };
            Marshal.StructureToPtr(h, hdr, false);
            return hdr;
        }

        public static void FreeHeader(IntPtr hdr)
        {
            var h = (WAVEHDR)Marshal.PtrToStructure(hdr, typeof(WAVEHDR));
            Marshal.FreeHGlobal(h.lpData);
            Marshal.FreeHGlobal(hdr);
        }

        public static int FlagsOf(IntPtr hdr) { return Marshal.ReadInt32(hdr, IntPtr.Size + 8 + IntPtr.Size); }
    }

    /// <summary>Plays PCM chunks with a small jitter buffer; drops audio rather than drifting behind.</summary>
    internal sealed class WaveOut : IDisposable
    {
        const int Buffers = 16, MaxQueued = 8, Prebuffer = 3;
        readonly IntPtr _h;
        readonly IntPtr[] _hdr = new IntPtr[Buffers];
        readonly bool[] _prepared = new bool[Buffers];
        readonly int _bufBytes;
        int _next;
        bool _started;
        readonly Queue<byte[]> _pre = new Queue<byte[]>();

        public WaveOut(int rate, int channels)
        {
            var f = WinMM.Pcm16(rate, channels);
            int err = WinMM.waveOutOpen(out _h, -1, ref f, IntPtr.Zero, IntPtr.Zero, 0);
            if (err != 0) throw new InvalidOperationException("waveOutOpen failed: " + err);
            _bufBytes = rate * channels * 2 / 10; // up to 100 ms per chunk
            for (int i = 0; i < Buffers; i++) _hdr[i] = WinMM.NewHeader(_bufBytes);
        }

        int Queued()
        {
            int q = 0;
            for (int i = 0; i < Buffers; i++) if ((WinMM.FlagsOf(_hdr[i]) & WinMM.WHDR_DONE) == 0) q++;
            return q;
        }

        public void Write(byte[] data, int offset, int count)
        {
            count = Math.Min(count, _bufBytes);
            var chunk = new byte[count];
            Buffer.BlockCopy(data, offset, chunk, 0, count);
            if (!_started)
            {
                _pre.Enqueue(chunk);
                if (_pre.Count < Prebuffer) return;
                _started = true;
                while (_pre.Count > 0) Submit(_pre.Dequeue());
                return;
            }
            if (Queued() >= MaxQueued) return; // too far behind: drop, keep latency low
            Submit(chunk);
        }

        void Submit(byte[] chunk)
        {
            int i = _next;
            IntPtr hdr = _hdr[i];
            if ((WinMM.FlagsOf(hdr) & WinMM.WHDR_DONE) == 0) return; // all busy
            _next = (_next + 1) % Buffers;
            if (_prepared[i]) WinMM.waveOutUnprepareHeader(_h, hdr, WinMM.HdrSize);
            var h = (WinMM.WAVEHDR)Marshal.PtrToStructure(hdr, typeof(WinMM.WAVEHDR));
            Marshal.Copy(chunk, 0, h.lpData, chunk.Length);
            h.dwBufferLength = chunk.Length;
            h.dwFlags = 0;
            Marshal.StructureToPtr(h, hdr, false);
            WinMM.waveOutPrepareHeader(_h, hdr, WinMM.HdrSize);
            _prepared[i] = true;
            WinMM.waveOutWrite(_h, hdr, WinMM.HdrSize);
        }

        public void Dispose()
        {
            WinMM.waveOutReset(_h);
            for (int i = 0; i < Buffers; i++)
            {
                if (_prepared[i]) WinMM.waveOutUnprepareHeader(_h, _hdr[i], WinMM.HdrSize);
                WinMM.FreeHeader(_hdr[i]);
            }
            WinMM.waveOutClose(_h);
        }
    }

    /// <summary>Records PCM in fixed-size chunks on its own thread.</summary>
    internal sealed class WaveIn : IDisposable
    {
        const int Buffers = 8;
        readonly IntPtr _h;
        readonly IntPtr[] _hdr = new IntPtr[Buffers];
        readonly AutoResetEvent _event = new AutoResetEvent(false);
        readonly Thread _thread;
        readonly Action<byte[], int> _onData;
        readonly int _bytes;
        volatile bool _stop;

        public WaveIn(int rate, int channels, int framesPerChunk, Action<byte[], int> onData)
        {
            _onData = onData;
            _bytes = framesPerChunk * channels * 2;
            var f = WinMM.Pcm16(rate, channels);
            int err = WinMM.waveInOpen(out _h, -1, ref f, _event.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WinMM.CALLBACK_EVENT);
            if (err != 0) throw new InvalidOperationException("waveInOpen failed: " + err);
            for (int i = 0; i < Buffers; i++)
            {
                _hdr[i] = WinMM.NewHeader(_bytes);
                var h = (WinMM.WAVEHDR)Marshal.PtrToStructure(_hdr[i], typeof(WinMM.WAVEHDR));
                h.dwFlags = 0;
                Marshal.StructureToPtr(h, _hdr[i], false);
                WinMM.waveInPrepareHeader(_h, _hdr[i], WinMM.HdrSize);
                WinMM.waveInAddBuffer(_h, _hdr[i], WinMM.HdrSize);
            }
            _thread = new Thread(Loop) { IsBackground = true, Name = "mic" };
            _thread.Start();
            WinMM.waveInStart(_h);
            Log.Write("audio: laptop microphone opened");
        }

        void Loop()
        {
            var tmp = new byte[_bytes];
            int idx = 0;
            while (!_stop)
            {
                _event.WaitOne(200);
                // Buffers complete in order.
                while (!_stop && (WinMM.FlagsOf(_hdr[idx]) & WinMM.WHDR_DONE) != 0)
                {
                    var h = (WinMM.WAVEHDR)Marshal.PtrToStructure(_hdr[idx], typeof(WinMM.WAVEHDR));
                    if (h.dwBytesRecorded > 0)
                    {
                        Marshal.Copy(h.lpData, tmp, 0, h.dwBytesRecorded);
                        try { _onData(tmp, h.dwBytesRecorded); } catch (Exception) { }
                    }
                    h.dwFlags &= ~WinMM.WHDR_DONE;
                    h.dwBytesRecorded = 0;
                    Marshal.StructureToPtr(h, _hdr[idx], false);
                    WinMM.waveInAddBuffer(_h, _hdr[idx], WinMM.HdrSize);
                    idx = (idx + 1) % Buffers;
                }
            }
        }

        public void Dispose()
        {
            _stop = true;
            _event.Set();
            _thread.Join(1000);
            WinMM.waveInReset(_h);
            for (int i = 0; i < Buffers; i++)
            {
                WinMM.waveInUnprepareHeader(_h, _hdr[i], WinMM.HdrSize);
                WinMM.FreeHeader(_hdr[i]);
            }
            WinMM.waveInClose(_h);
            Log.Write("audio: laptop microphone closed");
        }
    }
}
