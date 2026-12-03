using System.Collections.Generic;

namespace TakaroUnturned.Game
{
    /// <summary>
    /// Everything the connector asks of the Unturned server. The real implementation (UnturnedGame) touches game
    /// state and must run on the game thread; Actions calls it through IMainThread. Tests use a fake.
    /// </summary>
    public interface IGame
    {
        /// <summary>Null when the server is up and the level is loaded; otherwise why not.</summary>
        string NotReadyReason();
        List<OnlinePlayer> Online();
        /// <summary>Sends chat to everyone (toSteamId null) or to one player. False when that player is not online.</summary>
        bool SendChat(string text, string toSteamId, string colorHex, string iconUrl);
        bool Kick(string steamId, string reason);
        /// <summary>Adds or updates the game's own ban (Blacklist.dat) and removes the player if online.</summary>
        void Ban(string steamId, string reason, uint durationSeconds);
        bool Unban(string steamId);
        List<BanRow> Bans();
        /// <summary>Unix seconds as the game counts them for bans.</summary>
        uint Now();
        /// <summary>Runs a console command and returns what the console printed meanwhile; null when the game knows no such command.</summary>
        /// <summary>Runs a console command and captures what it printed; null when the game has no such command.</summary>
        ConsoleOutput RunCommand(string command);
        bool Teleport(string steamId, float x, float y, float z);
        GiveResult Give(string steamId, string itemCode, int amount);
        List<InventoryItem> Inventory(string steamId);
        List<CatalogEntry> Items();
        List<CatalogEntry> Entities();
        List<LocationEntry> Locations();
        PlayerProgress Progress(string steamId);
        MapFrame Map();
        void Shutdown(int seconds, string reason);
    }

    public sealed class OnlinePlayer
    {
        public string SteamId;
        public int CharacterId;
        public string CharacterName;
        public string SteamName;
        public string Ip;
        public int PingMs;
        public float X, Y, Z;
        public bool Dead;
    }

    public sealed class BanRow
    {
        public string SteamId;
        public string Reason;
        public uint BannedAt;
        public uint DurationSeconds;
    }

    public sealed class GiveResult
    {
        public bool Ok;
        public string Error;
        public string Code;
        public string Name;
        public int Given;
        public int Dropped;
    }

    public sealed class ConsoleOutput
    {
        public string Text;
        /// <summary>The command printed an error (red console line), e.g. an unknown player or item.</summary>
        public bool Failed;
    }

    public sealed class InventoryItem
    {
        public string Code;
        public string Name;
        public int Amount;
        public int Quality;
    }

    public sealed class CatalogEntry
    {
        public string Code;
        public string Name;
        public string Description;
    }

    public sealed class LocationEntry
    {
        public string Name;
        public float X, Y, Z;
    }

    public sealed class PlayerProgress
    {
        public uint Experience;
        public int Reputation;
        public List<SkillLevel> Skills = new List<SkillLevel>();
    }

    public sealed class SkillLevel
    {
        public string Speciality;
        public string Key;
        public string Name;
        public int Level;
        public int Max;
    }

    /// <summary>Where the level's satellite image is and which world rectangle it shows (1 pixel per metre on new maps).</summary>
    public sealed class MapFrame
    {
        public string LevelName;
        public string ImagePath;
        public float MinX, MaxX, MinZ, MaxZ;
    }
}
