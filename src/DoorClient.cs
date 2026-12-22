using System;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace PhoneCorner
{
    /// <summary>
    /// Talks to the cell's door service on the KVM (door.sh behind socat, TCP port 7300): one
    /// "TOKEN command" line per connection, one answer line back. Polls temperature and the door
    /// switch, and sends "open" and "led R G B".
    /// </summary>
    internal sealed class DoorClient : IDisposable
    {
        readonly string _host, _token;
        readonly int _port;
        readonly object _gate = new object();
        readonly Timer _poll;
        volatile bool _disposed;

        /// <summary>Temperature in °C as the sensor reports it ("23.4"), or null when there is no sensor.</summary>
        public volatile string Temp;
        /// <summary>"closed", "open", or null when unknown.</summary>
        public volatile string Door;
        /// <summary>Last failure, shown in the toolbar; null when the last request worked.</summary>
        public volatile string Error;

        public event Action Changed;

        public DoorClient(string host, int port, string token)
        {
            _host = host;
            _port = port;
            _token = token;
            _poll = new Timer(o => Poll(), null, 500, 2000);
        }

        void Poll()
        {
            if (_disposed || !Monitor.TryEnter(_gate)) return;      // a slow request is still running
            try
            {
                string r = Query("status");
                string temp = null, door = null;
                foreach (string part in r.Split(' '))
                {
                    if (part.StartsWith("temp=")) temp = part.Substring(5);
                    else if (part.StartsWith("door=")) door = part.Substring(5);
                }
                if (r.StartsWith("error")) { Set(null, null, r.Substring(r.IndexOf(':') + 1).Trim()); return; }
                Set(temp == "na" ? null : temp, door, null);
            }
            catch (Exception ex)
            {
                Set(null, null, "No answer from the door service (" + ex.Message + ")");
            }
            finally { Monitor.Exit(_gate); }
        }

        void Set(string temp, string door, string error)
        {
            if (temp == Temp && door == Door && error == Error) return;
            Temp = temp; Door = door; Error = error;
            Raise();
        }

        void Raise()
        {
            var h = Changed;
            if (h != null) h();
        }

        /// <summary>Pulses the lock. <paramref name="done"/> gets null on success or the error text.</summary>
        public void Open(Action<string> done) { Send("open", done); }

        public void Led(Color c, bool breathe, Action<string> done)
        {
            Send("led " + c.R + " " + c.G + " " + c.B + (breathe ? " breathe" : " solid"), done);
        }

        void Send(string cmd, Action<string> done)
        {
            ThreadPool.QueueUserWorkItem(o =>
            {
                string err = null;
                try
                {
                    string r;
                    lock (_gate) r = Query(cmd);
                    if (r != "ok") err = r.StartsWith("error:") ? r.Substring(6).Trim() : r;
                }
                catch (Exception ex) { err = ex.Message; }
                if (done != null && !_disposed) done(err);
            });
        }

        string Query(string cmd)
        {
            using (var tcp = new TcpClient())
            {
                var ar = tcp.BeginConnect(_host, _port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(2000)) throw new IOException("timeout");
                tcp.EndConnect(ar);
                tcp.ReceiveTimeout = 4000;
                tcp.SendTimeout = 2000;
                var s = tcp.GetStream();
                byte[] req = Encoding.ASCII.GetBytes(_token + " " + cmd + "\n");
                s.Write(req, 0, req.Length);
                using (var rd = new StreamReader(s, Encoding.ASCII))
                    return (rd.ReadLine() ?? "error: empty answer").Trim();
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _poll.Dispose();
        }
    }
}
