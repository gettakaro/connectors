using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace TakaroVRising.Core
{
    /// <summary>
    /// TakaroConfig.txt next to the plugin DLL, key=value, '#' comments. Every key is documented in
    /// TakaroConfig.txt.example. Unknown keys are ignored.
    /// </summary>
    public sealed class Config
    {
        public string WsUrl = "wss://connect.takaro.io/";
        public string IdentityToken;
        public string RegistrationToken;
        public string ServerName = "V Rising";
        public string ChatSenderName = "Takaro";
        public bool Debug;
        public bool EnableDestructiveCommands;
        /// <summary>Connector console commands executeConsoleCommand may run (see Actions.Console).</summary>
        public HashSet<string> ConsoleAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "help", "players", "say", "version", "bans", "nearby",
        };
        /// <summary>1 (default): offer protocol v1 with the Capability Manifest. 0: v0 only.</summary>
        public int ProtocolVersion = 1;

        public static Config Load(string path)
        {
            var c = new Config();
            if (!File.Exists(path)) throw new FileNotFoundException("TakaroConfig.txt not found", path);
            foreach (string raw in File.ReadAllLines(path))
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
                    case "CHAT_SENDER_NAME": if (v.Length > 0) c.ChatSenderName = v; break;
                    case "DEBUG": c.Debug = Bool(v); break;
                    case "ENABLE_DESTRUCTIVE_COMMANDS": c.EnableDestructiveCommands = Bool(v); break;
                    case "CONSOLE_ALLOWLIST":
                        c.ConsoleAllowlist = new HashSet<string>(
                            v.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
                        break;
                    case "PROTOCOL_VERSION": if (int.TryParse(v, out int pv)) c.ProtocolVersion = pv <= 0 ? 0 : 1; break;
                }
            }
            if (string.IsNullOrEmpty(c.IdentityToken))
                c.IdentityToken = "vrising-" + Regex.Replace(c.ServerName.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            return c;
        }

        static bool Bool(string v) { return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("yes", StringComparison.OrdinalIgnoreCase); }
    }
}
