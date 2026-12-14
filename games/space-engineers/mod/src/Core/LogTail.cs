using System;
using System.IO;
using System.Text;
using System.Threading;

namespace TakaroSpaceEngineers.Core
{
    /// <summary>
    /// Follows the server's own log file from where it ends now. Space Engineers has no hook that sees every log line.
    /// The path is asked for again on every pass, so a new file is picked up from its start.
    /// </summary>
    public sealed class LogTail
    {
        readonly Func<string> _path;
        readonly Action<string> _line;
        readonly ManualResetEvent _stop = new ManualResetEvent(false);
        readonly Decoder _utf8 = Encoding.UTF8.GetDecoder();
        readonly StringBuilder _partial = new StringBuilder();
        string _current;
        long _at;

        public LogTail(Func<string> path, Action<string> line) { _path = path; _line = line; }

        public void Start(TimeSpan interval)
        {
            Poll();
            new Thread(() => { while (!_stop.WaitOne(interval)) Poll(); }) { IsBackground = true, Name = "takaro-log" }.Start();
        }

        public void Stop() { _stop.Set(); }

        public void Poll()
        {
            try
            {
                string path = _path();
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (path != _current)
                    {
                        _at = _current == null ? f.Length : 0;
                        _current = path;
                        Reset();
                    }
                    if (f.Length < _at) { _at = 0; Reset(); }
                    f.Seek(_at, SeekOrigin.Begin);
                    var buf = new byte[32768];
                    var chars = new char[32769];
                    int n;
                    while ((n = f.Read(buf, 0, buf.Length)) > 0)
                    {
                        _at += n;
                        int c = _utf8.GetChars(buf, 0, n, chars, 0);
                        for (int i = 0; i < c; i++)
                        {
                            if (chars[i] != '\n') { _partial.Append(chars[i]); continue; }
                            string line = _partial.ToString().TrimEnd('\r');
                            _partial.Length = 0;
                            _line(line);
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void Reset() { _partial.Length = 0; _utf8.Reset(); }
    }
}
