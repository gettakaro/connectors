using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace TakaroSpaceEngineers.Protocol
{
    /// <summary>
    /// A small RFC 6455 client over SslStream (ws:// and wss://). .NET Framework's ClientWebSocket needs the native
    /// websocket.dll, which Wine does not implement and Windows Server installs may lack; this works on both.
    /// One thread may call Receive while others call Send.
    /// </summary>
    public sealed class TlsWebSocket : IWsConnection
    {
        const int MaxMessageBytes = 16 * 1024 * 1024;
        const string AcceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        static readonly TimeSpan PerAddressTimeout = TimeSpan.FromSeconds(6);

        readonly object _sendLock = new object();
        readonly RandomNumberGenerator _rng = RandomNumberGenerator.Create();
        volatile TcpClient _tcp;
        Stream _stream;
        volatile bool _closed;

        /// <summary>Null: the system's certificate validation. Tests set it to trust their own self-signed certificate.</summary>
        internal RemoteCertificateValidationCallback CertificateValidation { get; set; }

        public void Connect(Uri uri, TimeSpan timeout)
        {
            DateTime until = DateTime.UtcNow + timeout;
            bool tls = uri.Scheme == "wss";
            if (!tls && uri.Scheme != "ws") throw new ArgumentException("unsupported scheme '" + uri.Scheme + "', use wss://");
            int port = uri.IsDefaultPort || uri.Port <= 0 ? (tls ? 443 : 80) : uri.Port;

            TcpClient tcp = Dial(uri.DnsSafeHost, port, until);
            _tcp = tcp;
            if (_closed) { tcp.Close(); throw new IOException("aborted"); }
            tcp.NoDelay = true;
            int left = Math.Max(1000, (int)(until - DateTime.UtcNow).TotalMilliseconds);
            tcp.ReceiveTimeout = left;
            tcp.SendTimeout = 15000;
            try { tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch (SocketException) { }

            Stream s = tcp.GetStream();
            if (tls)
            {
                var ssl = CertificateValidation == null ? new SslStream(s, false) : new SslStream(s, false, CertificateValidation);
                ssl.AuthenticateAsClient(uri.DnsSafeHost, null, SslProtocols.Tls12, true);
                s = ssl;
            }
            Upgrade(s, uri, port, tls);
            tcp.ReceiveTimeout = 0; // TakaroClient watches for a silent link itself
            _stream = s;
        }

        /// <summary>Tries IPv4 before IPv6, each for a few seconds: a host with broken IPv6 must not eat the whole deadline.</summary>
        static TcpClient Dial(string host, int port, DateTime until)
        {
            IPAddress[] all = IPAddress.TryParse(host, out IPAddress literal) ? new[] { literal } : Dns.GetHostAddresses(host);
            Exception last = null;
            foreach (IPAddress ip in all.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
            {
                TimeSpan left = until - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) break;
                if (left > PerAddressTimeout) left = PerAddressTimeout;
                var tcp = new TcpClient(ip.AddressFamily);
                try
                {
                    IAsyncResult r = tcp.BeginConnect(ip, port, null, null);
                    if (!r.AsyncWaitHandle.WaitOne(left)) throw new TimeoutException("connect to " + host + " timed out");
                    tcp.EndConnect(r);
                    return tcp;
                }
                catch (Exception e) { last = e; tcp.Close(); }
            }
            throw last ?? new IOException("no address for " + host);
        }

        void Upgrade(Stream s, Uri uri, int port, bool tls)
        {
            var nonce = new byte[16];
            _rng.GetBytes(nonce);
            string key = Convert.ToBase64String(nonce);
            string host = port == (tls ? 443 : 80) ? uri.Host : uri.Host + ":" + port;
            string path = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
            byte[] req = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nHost: " + host + "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: "
                + key + "\r\nSec-WebSocket-Version: 13\r\n\r\n");
            s.Write(req, 0, req.Length);
            s.Flush();

            var head = new List<byte>(512);
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) throw new IOException("the server closed the connection during the WebSocket upgrade");
                head.Add((byte)b);
                int n = head.Count;
                if (n >= 4 && head[n - 1] == '\n' && head[n - 2] == '\r' && head[n - 3] == '\n' && head[n - 4] == '\r') break;
                if (n > 16384) throw new IOException("WebSocket upgrade answer is too long");
            }
            string[] lines = Encoding.ASCII.GetString(head.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            string[] status = lines[0].Split(' ');
            if (status.Length < 2 || status[1] != "101") throw new IOException("WebSocket upgrade refused: " + lines[0]);
            string accept = lines.Skip(1).Where(l => l.StartsWith("Sec-WebSocket-Accept:", StringComparison.OrdinalIgnoreCase))
                .Select(l => l.Substring(l.IndexOf(':') + 1).Trim()).FirstOrDefault();
            if (accept != AcceptFor(key)) throw new IOException("WebSocket upgrade answer has a wrong Sec-WebSocket-Accept");
        }

        public static string AcceptFor(string key)
        {
            using (SHA1 sha = SHA1.Create()) return Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + AcceptGuid)));
        }

        public void Send(string text) { SendFrame(0x1, Encoding.UTF8.GetBytes(text)); }

        void SendFrame(byte opcode, byte[] payload)
        {
            int n = payload.Length, ext = n < 126 ? 0 : n <= 0xFFFF ? 2 : 8;
            var frame = new byte[2 + ext + 4 + n];
            frame[0] = (byte)(0x80 | opcode);
            frame[1] = (byte)(0x80 | (ext == 0 ? n : ext == 2 ? 126 : 127));
            for (int i = 0; i < ext; i++) frame[2 + i] = (byte)((long)n >> (8 * (ext - 1 - i)));
            var mask = new byte[4];
            lock (_sendLock)
            {
                if (_closed || _stream == null) throw new IOException("closed");
                _rng.GetBytes(mask);
                Buffer.BlockCopy(mask, 0, frame, 2 + ext, 4);
                int at = 6 + ext;
                for (int i = 0; i < n; i++) frame[at + i] = (byte)(payload[i] ^ mask[i & 3]);
                _stream.Write(frame, 0, frame.Length);
                _stream.Flush();
            }
        }

        public string Receive()
        {
            var message = new MemoryStream();
            bool started = false;
            while (true)
            {
                byte[] h = ReadExact(2);
                if (h == null) return null;
                bool fin = (h[0] & 0x80) != 0;
                int opcode = h[0] & 0x0F;
                if ((h[0] & 0x70) != 0) throw new IOException("WebSocket frame uses an extension that was not negotiated");
                if ((h[1] & 0x80) != 0) throw new IOException("masked WebSocket frame from the server");
                long len = h[1] & 0x7F;
                if (len >= 126)
                {
                    byte[] e = ReadExact(len == 126 ? 2 : 8);
                    if (e == null) return null;
                    len = 0;
                    foreach (byte b in e) len = (len << 8) | b;
                }
                if (len < 0 || len + message.Length > MaxMessageBytes) throw new IOException("WebSocket message is too large");
                byte[] payload = ReadExact((int)len);
                if (payload == null) return null;

                switch (opcode)
                {
                    case 0x8:
                        try { SendFrame(0x8, payload.Length >= 2 ? new[] { payload[0], payload[1] } : new byte[0]); } catch (Exception) { }
                        return null;
                    case 0x9: SendFrame(0xA, payload); continue;
                    case 0xA: continue;
                    case 0x0: if (!started) throw new IOException("WebSocket continuation without a start"); break;
                    case 0x1: case 0x2: if (started) throw new IOException("new WebSocket message inside a fragmented one"); started = true; break;
                    default: throw new IOException("unknown WebSocket opcode " + opcode);
                }
                message.Write(payload, 0, payload.Length);
                if (fin) return Encoding.UTF8.GetString(message.ToArray());
            }
        }

        /// <summary>Null when the peer closed the connection.</summary>
        byte[] ReadExact(int n)
        {
            var buf = new byte[n];
            int at = 0;
            while (at < n)
            {
                int r = _stream.Read(buf, at, n - at);
                if (r <= 0) return null;
                at += r;
            }
            return buf;
        }

        public void Abort()
        {
            _closed = true;
            try { _tcp?.Close(); } catch (Exception) { }
        }

        public void Dispose() { Abort(); }
    }
}
