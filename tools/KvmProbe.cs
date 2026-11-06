// Sends scripted pointer reports to the KVM configured in bin\phone-corner.json, for measuring how
// the target OS reacts. Build: tools\build-tools.ps1. Usage:
//   KvmProbe.exe rel <dx> <dy> | abs <x01> <y01> | btn <mask> | wheel <n> | sleep <ms> ...
using System;
using System.Threading;

namespace PhoneCorner
{
    static class KvmProbe
    {
        static int Main(string[] args)
        {
            var s = Settings.Load();
            KvmTls.Install(s);
            var p = KvmProtocol.Create(s);
            p.Login();
            var cts = new CancellationTokenSource();
            var ch = new InputChannel(p, true);
            var t = new Thread(() => { try { ch.Run(cts.Token); } catch (Exception ex) { Console.WriteLine("ws: " + ex.GetBaseException().Message); } });
            t.Start();
            Thread.Sleep(600);
            int buttons = 0;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "rel": foreach (var m in p.Rel(buttons, int.Parse(args[++i]), int.Parse(args[++i]))) ch.Enqueue(m, false); break;
                    case "abs": ch.Enqueue(p.Abs(buttons, double.Parse(args[++i]), double.Parse(args[++i])), false); break;
                    case "btn":
                        int nb = int.Parse(args[++i]);
                        foreach (var m in p.Buttons(buttons, nb, 0, 0, true)) ch.Enqueue(m, false);
                        buttons = nb;
                        break;
                    case "wheel": ch.Enqueue(p.Wheel(buttons, 0, 0, int.Parse(args[++i]), true), false); break;
                    case "sleep": Thread.Sleep(int.Parse(args[++i])); break;
                }
                Thread.Sleep(15);
            }
            Thread.Sleep(300);
            Console.WriteLine("rtt " + ch.RttMs + " ms");
            cts.Cancel();
            ch.Dispose();
            return 0;
        }
    }
}
