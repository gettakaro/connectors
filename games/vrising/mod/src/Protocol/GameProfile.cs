using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace TakaroVRising.Protocol
{
    /// <summary>What the mod tells Takaro about itself and the game: identify's game and connector, the game.profile Capability and the getGameIcon answer.</summary>
    public sealed class GameProfile
    {
        public const string GameIdentifier = "vrising", ConnectorName = "takaro-vrising", DisplayName = "V Rising",
            Capability = "game.profile", IconResource = "TakaroVRising.icon-256.png";
        const int MaxGameVersionLength = 32, MaxIconBytes = 128 * 1024;
        static readonly Regex Semver = new Regex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant);

        readonly string _connectorVersion, _gameVersion, _iconRevision;
        public string GameVersion { get { return _gameVersion; } }
        readonly byte[] _icon;

        public GameProfile(string connectorVersion, string gameVersion, byte[] icon)
        {
            _connectorVersion = connectorVersion != null && Semver.IsMatch(connectorVersion) ? connectorVersion : null;
            _gameVersion = IsValidGameVersion(gameVersion) ? gameVersion : null;
            if (icon != null && icon.Length > 0 && icon.Length <= MaxIconBytes)
            {
                _icon = icon;
                using (var sha = SHA256.Create())
                    _iconRevision = string.Concat(sha.ComputeHash(icon).Take(6).Select(b => b.ToString("x2")));
            }
        }

        static bool IsValidGameVersion(string version)
        {
            return !string.IsNullOrEmpty(version) && version.Length <= MaxGameVersionLength && version.All(c => c >= 0x20 && c <= 0x7E);
        }

        /// <summary>The server root's VERSION file reads "VRisingServer: v1.1.15.0-r101082-b2 (202609071358)"; gives "1.1.15.0", or null.</summary>
        public static string ParseVersionFile(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            Match m = Regex.Match(text, @"v(\d+(?:\.\d+){1,3})");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>The game version from the VERSION file in the server root (the working directory); null when missing.</summary>
        public static string ReadGameVersion(string serverRoot)
        {
            try { return ParseVersionFile(File.ReadAllText(Path.Combine(serverRoot, "VERSION"), Encoding.UTF8)); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        public static byte[] LoadEmbeddedIcon()
        {
            using (Stream stream = typeof(GameProfile).Assembly.GetManifestResourceStream(IconResource))
            {
                if (stream == null) return null;
                using (var copy = new MemoryStream())
                {
                    stream.CopyTo(copy);
                    return copy.ToArray();
                }
            }
        }

        public void AddToIdentify(JObject payload)
        {
            payload["game"] = GameIdentifier;
            // Takaro refuses the whole identify on a malformed connector version.
            if (_connectorVersion != null) payload["connector"] = new JObject { ["name"] = ConnectorName, ["version"] = _connectorVersion };
        }

        public JObject ToCapability()
        {
            var parameters = new JObject { ["name"] = DisplayName };
            if (_gameVersion != null) parameters["version"] = _gameVersion;
            if (_icon != null) parameters["icon"] = new JObject { ["revision"] = _iconRevision, ["size"] = _icon.Length };
            return new JObject { ["name"] = Capability, ["parameters"] = parameters };
        }

        /// <summary>The getGameIcon answer, or null without a usable icon.</summary>
        public JObject IconAnswer()
        {
            return _icon == null ? null : new JObject { ["revision"] = _iconRevision, ["data"] = Convert.ToBase64String(_icon) };
        }
    }
}
