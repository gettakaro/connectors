using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TakaroSpaceEngineers.Protocol;

/// <summary>TlsWebSocket over a real loopback socket (ws:// and wss://), against a hand-written server side.</summary>
public static partial class ContractTests
{
    sealed class WsServer : IDisposable
    {
        readonly TcpListener _l = new TcpListener(IPAddress.Loopback, 0);
        readonly X509Certificate2 _cert;
        public Stream S;
        public string Request;
        public Uri Url { get { return new Uri((_cert == null ? "ws" : "wss") + "://127.0.0.1:" + ((IPEndPoint)_l.LocalEndpoint).Port + "/path?x=1"); } }
        /// <summary>With a certificate the server side speaks TLS 1.2 (wss://).</summary>
        public WsServer(X509Certificate2 cert = null) { _cert = cert; _l.Start(); }

        public Task Accept(Func<string, string> answer)
        {
            return Task.Run(() =>
            {
                Stream raw = _l.AcceptTcpClient().GetStream();
                if (_cert != null)
                {
                    var ssl = new SslStream(raw, false);
                    ssl.AuthenticateAsServer(_cert, false, SslProtocols.Tls12, false);
                    raw = ssl;
                }
                S = raw;
                var sb = new StringBuilder();
                while (!sb.ToString().EndsWith("\r\n\r\n")) sb.Append((char)S.ReadByte());
                Request = sb.ToString();
                string key = Request.Split('\n').First(h => h.StartsWith("Sec-WebSocket-Key:")).Split(':')[1].Trim();
                byte[] b = Encoding.ASCII.GetBytes(answer(key));
                S.Write(b, 0, b.Length);
            });
        }

        public void Frame(int first, byte[] payload)
        {
            var m = new MemoryStream();
            m.WriteByte((byte)first);
            if (payload.Length < 126) m.WriteByte((byte)payload.Length);
            else if (payload.Length <= 0xFFFF) { m.WriteByte(126); m.WriteByte((byte)(payload.Length >> 8)); m.WriteByte((byte)payload.Length); }
            else { m.WriteByte(127); for (int i = 7; i >= 0; i--) m.WriteByte((byte)((long)payload.Length >> (8 * i))); }
            m.Write(payload, 0, payload.Length);
            byte[] all = m.ToArray();
            S.Write(all, 0, all.Length);
        }

        byte[] Read(int n) { var b = new byte[n]; for (int at = 0; at < n;) { int r = S.Read(b, at, n - at); if (r <= 0) throw new IOException("eof"); at += r; } return b; }

        /// <summary>Reads one client frame; the masked flag must be set.</summary>
        public byte[] ReadFrame(out int opcode)
        {
            byte[] h = Read(2);
            opcode = h[0] & 15;
            if ((h[1] & 0x80) == 0) throw new IOException("client frame is not masked");
            long n = h[1] & 127;
            if (n >= 126) n = Read(n == 126 ? 2 : 8).Aggregate(0L, (a, b) => (a << 8) | b);
            byte[] mask = Read(4), p = Read((int)n);
            for (int i = 0; i < p.Length; i++) p[i] ^= mask[i & 3];
            return p;
        }

        public void Dispose() { try { S?.Dispose(); } catch (Exception) { } _l.Stop(); }
    }

    static string Switching(string key) { return "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nsec-websocket-accept: " + TlsWebSocket.AcceptFor(key) + "\r\n\r\n"; }

    static string ConnectError(Func<string, string> answer)
    {
        using (var server = new WsServer())
        using (var ws = new TlsWebSocket())
        {
            server.Accept(answer);
            try { ws.Connect(server.Url, TimeSpan.FromSeconds(5)); return null; }
            catch (Exception e) { return e.Message; }
        }
    }

    static void WebSocketTests()
    {
        Check(TlsWebSocket.AcceptFor("dGhlIHNhbXBsZSBub25jZQ==") == "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", "websocket: accept key matches the RFC 6455 example");
        using (var server = new WsServer())
        using (var ws = new TlsWebSocket())
        {
            Task accept = server.Accept(Switching);
            ws.Connect(server.Url, TimeSpan.FromSeconds(5));
            accept.Wait(5000);
            Check(server.Request.StartsWith("GET /path?x=1 HTTP/1.1\r\nHost: 127.0.0.1:"), "websocket: the upgrade asks for the path and host", server.Request.Split('\r')[0]);

            foreach (int n in new[] { 0, 125, 126, 65535, 65536, 200000 })
            {
                string text = new string('é', n / 2) + (n % 2 == 1 ? "x" : "");
                Task.Run(() => ws.Send(text));
                string got = Encoding.UTF8.GetString(server.ReadFrame(out int op));
                Task.Run(() => server.Frame(0x81, Encoding.UTF8.GetBytes(text)));
                Check(op == 1 && got == text && ws.Receive() == text, "websocket: " + n + " bytes both ways");
            }

            byte[] euro = Encoding.UTF8.GetBytes("a€b");
            server.Frame(0x01, euro.Take(2).ToArray());
            server.Frame(0x89, new byte[] { 7, 8 });
            server.Frame(0x80, euro.Skip(2).ToArray());
            Check(ws.Receive() == "a€b", "websocket: a fragmented message with a ping in between is joined");
            Check(server.ReadFrame(out int pong).SequenceEqual(new byte[] { 7, 8 }) && pong == 10, "websocket: the ping is answered with its payload");

            Task.WaitAll(Enumerable.Range(0, 50).Select(i => Task.Run(() => ws.Send("m" + i))).ToArray());
            var seen = Enumerable.Range(0, 50).Select(i => Encoding.UTF8.GetString(server.ReadFrame(out int _))).ToList();
            Check(seen.Distinct().Count() == 50 && seen.All(m => m.StartsWith("m")), "websocket: parallel sends do not mix");

            server.Frame(0x88, new byte[] { 3, 232 });
            Check(ws.Receive() == null && server.ReadFrame(out int close).Length == 2 && close == 8, "websocket: a close is answered and ends Receive");
        }

        using (var server = new WsServer())
        using (var ws = new TlsWebSocket())
        {
            server.Accept(Switching).ContinueWith(_ => { Thread.Sleep(100); });
            ws.Connect(server.Url, TimeSpan.FromSeconds(5));
            bool ended = false;
            Task reader = Task.Run(() => { try { ws.Receive(); } catch (Exception) { } ended = true; });
            Thread.Sleep(200);
            ws.Abort();
            Check(reader.Wait(3000) && ended, "websocket: Abort ends a blocked Receive");
        }

        Check((ConnectError(k => "HTTP/1.1 503 Service Unavailable\r\n\r\n") ?? "").Contains("503"), "websocket: a refused upgrade names the status");
        Check((ConnectError(k => Switching("other")) ?? "").Contains("Accept"), "websocket: a wrong accept key is refused");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using (var silent = new WsServer())
        using (var ws = new TlsWebSocket())
        {
            string error = null;
            try { ws.Connect(silent.Url, TimeSpan.FromSeconds(2)); } catch (Exception e) { error = e.Message; }
            Check(error != null && sw.Elapsed < TimeSpan.FromSeconds(6), "websocket: a server that never answers times out", sw.Elapsed.ToString());
        }
    }

    /// <summary>A throwaway self-signed certificate for 127.0.0.1, made with openssl (Mono cannot create one itself).</summary>
    static X509Certificate2 TestCertificate(out string error)
    {
        error = null;
        string dir = TempDir();
        try
        {
            foreach (string args in new[]
            {
                "req -x509 -newkey rsa:2048 -nodes -keyout key.pem -out cert.pem -days 2 -subj /CN=127.0.0.1 -addext subjectAltName=IP:127.0.0.1",
                "pkcs12 -export -inkey key.pem -in cert.pem -out cert.pfx -passout pass:test -keypbe PBE-SHA1-3DES -certpbe PBE-SHA1-3DES -macalg sha1",
            })
            {
                var psi = new System.Diagnostics.ProcessStartInfo("openssl", args) { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    if (p.ExitCode != 0) { error = "openssl " + args.Split(' ')[0] + ": " + err; return null; }
                }
            }
            return new X509Certificate2(File.ReadAllBytes(Path.Combine(dir, "cert.pfx")), "test", X509KeyStorageFlags.Exportable);
        }
        catch (Exception e) { error = e.GetType().Name + ": " + e.Message; return null; }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    static void TlsTests()
    {
        X509Certificate2 cert = TestCertificate(out string why);
        Check(cert != null && cert.HasPrivateKey, "tls: a self-signed test certificate (needs openssl, which the mono image has)", why ?? "");
        if (cert == null) return;

        using (var server = new WsServer(cert))
        using (var ws = new TlsWebSocket())
        {
            // Trust exactly this certificate, as a pinned test hook; everything else still fails.
            ws.CertificateValidation = (sender, presented, chain, errors) => presented != null && new X509Certificate2(presented).Thumbprint == cert.Thumbprint;
            Task accept = server.Accept(Switching);
            string error = null;
            try { ws.Connect(server.Url, TimeSpan.FromSeconds(5)); } catch (Exception e) { error = e.GetType().Name + ": " + e.Message; }
            Check(error == null && accept.Wait(5000) && server.S is SslStream && server.Request.StartsWith("GET /path?x=1 HTTP/1.1"),
                "wss: TLS 1.2 handshake with a trusted certificate, then the upgrade", error ?? "");
            if (error == null)
            {
                Task.Run(() => ws.Send("over tls"));
                string got = Encoding.UTF8.GetString(server.ReadFrame(out int op));
                server.Frame(0x81, Encoding.UTF8.GetBytes("back over tls"));
                Check(op == 1 && got == "over tls" && ws.Receive() == "back over tls", "wss: frames both ways over TLS");
            }
        }

        using (var server = new WsServer(cert))
        using (var ws = new TlsWebSocket())
        {
            server.Accept(Switching);
            Exception refused = null;
            try { ws.Connect(server.Url, TimeSpan.FromSeconds(5)); } catch (Exception e) { refused = e; }
            Check(refused is AuthenticationException && server.Request == null, "wss: a certificate the system does not trust is refused before the upgrade",
                refused == null ? "connected" : refused.GetType().Name + ": " + refused.Message);
        }
    }
}
