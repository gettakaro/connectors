using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace TakaroSpaceEngineers.Core
{
    /// <summary>
    /// TakaroConfig.txt, key=value, '#' comments. Every key is documented in TakaroConfig.txt.example.
    /// Unknown keys are ignored. Looked up in the server's data folder first
    /// (&lt;data&gt;/Takaro/TakaroConfig.txt), then next to the plugin DLL.
    /// </summary>
    public sealed class Config
    {
        public const string FileName = "TakaroConfig.txt";
        /// <summary>Where a derived identity is kept, in the Takaro data folder next to players.json.</summary>
        public const string IdentityFileName = "identity.txt";

        public string WsUrl = "wss://connect.takaro.io/";
        public string IdentityToken;
        /// <summary>True when TakaroConfig.txt sets IDENTITY_TOKEN; otherwise IdentityToken is derived or stored.</summary>
        public bool IdentityConfigured;
        public string RegistrationToken;
        public string ServerName = "Space Engineers";
        public string ChatSenderName;
        /// <summary>Colour of messages Takaro sends, as #RRGGBB.</summary>
        public string ChatColor = "#62C1FF";
        public bool Debug;
        public bool EnableDestructiveCommands;
        /// <summary>Forward server console lines to Takaro as log events (budgeted).</summary>
        public bool ForwardLog = true;
        public int LogLinesPerMinute = 60;
        public HashSet<string> ConsoleAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "help", "status", "players", "say", "save", "bans", "kick", "ban", "unban", "give", "teleport", "credits",
        };
        /// <summary>1 (default): offer protocol v1 with the Capability Manifest. 0: v0 only.</summary>
        public int ProtocolVersion = 1;

        public string LoadedFrom;

        /// <summary>The first existing file of the candidates, parsed.</summary>
        public static Config Load(IEnumerable<string> candidates)
        {
            var tried = new List<string>();
            foreach (string path in candidates)
            {
                if (string.IsNullOrEmpty(path)) continue;
                tried.Add(path);
                if (File.Exists(path)) return Parse(File.ReadAllLines(path), path);
            }
            throw new FileNotFoundException(FileName + " not found (looked in " + string.Join(", ", tried.ToArray()) + ")");
        }

        public static Config Parse(IEnumerable<string> lines, string source = null)
        {
            var c = new Config { LoadedFrom = source };
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim().ToUpperInvariant();
                string v = line.Substring(eq + 1).Trim();
                switch (k)
                {
                    case "TAKARO_WS_URL": if (v.Length > 0) c.WsUrl = v; break;
                    case "IDENTITY_TOKEN": c.IdentityToken = v; break;
                    case "REGISTRATION_TOKEN": c.RegistrationToken = v; break;
                    case "SERVER_NAME": if (v.Length > 0) c.ServerName = v; break;
                    case "CHAT_SENDER_NAME": c.ChatSenderName = v; break;
                    case "CHAT_COLOR": if (IsHexColor(v)) c.ChatColor = v.StartsWith("#") ? v : "#" + v; break;
                    case "DEBUG": c.Debug = Bool(v); break;
                    case "ENABLE_DESTRUCTIVE_COMMANDS": c.EnableDestructiveCommands = Bool(v); break;
                    case "FORWARD_LOG": c.ForwardLog = Bool(v); break;
                    case "LOG_LINES_PER_MINUTE":
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lpm)) c.LogLinesPerMinute = Math.Max(0, lpm);
                        break;
                    case "CONSOLE_ALLOWLIST":
                        c.ConsoleAllowlist = new HashSet<string>(
                            v.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
                        break;
                    case "PROTOCOL_VERSION": if (int.TryParse(v, out int pv)) c.ProtocolVersion = pv <= 0 ? 0 : 1; break;
                }
            }
            c.IdentityConfigured = !string.IsNullOrEmpty(c.IdentityToken);
            if (!c.IdentityConfigured) c.IdentityToken = DeriveIdentity(c.ServerName);
            return c;
        }

        static string DeriveIdentity(string serverName)
        {
            return "space-engineers-" + Regex.Replace(serverName.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        }

        /// <summary>
        /// Without IDENTITY_TOKEN the identity is derived from SERVER_NAME once, on the first start, and kept in
        /// <paramref name="path"/>; later starts use the kept value, so a renamed server stays the same server in
        /// Takaro. An IDENTITY_TOKEN in TakaroConfig.txt always wins. Returns what happened, for the log; throws
        /// IOException when the derived identity cannot be kept (it is still used for this run).
        /// </summary>
        public string UseStoredIdentity(string path)
        {
            if (IdentityConfigured) return "identity from IDENTITY_TOKEN";
            string stored = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
            if (stored.Length > 0)
            {
                IdentityToken = stored;
                return "identity from " + path;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, IdentityToken + Environment.NewLine);
            return "identity derived from SERVER_NAME and kept in " + path;
        }

        static bool IsHexColor(string v) { return Regex.IsMatch(v ?? "", "^#?[0-9A-Fa-f]{6}$"); }

        static bool Bool(string v) { return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("yes", StringComparison.OrdinalIgnoreCase); }
    }
}
