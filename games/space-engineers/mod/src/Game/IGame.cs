using System.Collections.Generic;

namespace TakaroSpaceEngineers.Game
{
    /// <summary>
    /// Everything the connector asks of the Space Engineers server. The real implementation (SpaceEngineersGame)
    /// touches game state and must run on the game thread; Actions calls it through IMainThread. Tests use a fake.
    /// </summary>
    public interface IGame
    {
        /// <summary>Null when the world is loaded and running; otherwise why not.</summary>
        string NotReadyReason();
        List<OnlinePlayer> Online();
        /// <summary>Sends chat to everyone (toGameId null) or to one player only. False when that player is not online.</summary>
        bool SendChat(string text, string sender, string toGameId, string colorHex);
        bool Kick(string gameId);
        /// <summary>Adds the player to the server's own ban list (and removes them if online). It stores no reason or expiry.</summary>
        void Ban(string gameId);
        bool Unban(string gameId);
        List<string> Bans();
        bool Teleport(string gameId, double x, double y, double z);
        GiveResult Give(string gameId, string itemCode, int amount);
        /// <summary>Null when the player has no body in the world (dead or choosing a spawn).</summary>
        List<InventoryItem> Inventory(string gameId);
        List<CatalogEntry> Items();
        List<CatalogEntry> Entities();
        List<LocationEntry> Locations();
        /// <summary>The player's survival buff levels; null when the world has them off or the player has no body.</summary>
        List<BuffLevel> Buffs(string gameId);
        ServerStatus Status();
        /// <summary>Starts saving the world. False when a save is already running.</summary>
        bool Save();
        /// <summary>The player's Space Credits after adding delta; null when the game does not know the player or refuses.</summary>
        long? Credits(string gameId, long delta);
    }

    public sealed class OnlinePlayer
    {
        public string GameId;
        /// <summary>steam, xbox or psn: the platform the id belongs to.</summary>
        public string Platform = "steam";
        public string Name;
        public string Ip;
        public int PingMs;
        public bool HasPosition = true;
        public double X, Y, Z;
        public bool Dead;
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

    public sealed class InventoryItem
    {
        public string Code;
        public string Name;
        public double Amount;
    }

    public sealed class CatalogEntry
    {
        public string Code;
        public string Name;
        public string Description;
    }

    public sealed class LocationEntry
    {
        public string Code;
        public string Name;
        public double X, Y, Z;
        /// <summary>Metres; 0 when the place has no radius.</summary>
        public double Radius;
    }

    public sealed class BuffLevel
    {
        public string Key;
        public string Name;
        public int Level;
    }

    public sealed class ServerStatus
    {
        public string WorldName;
        public string GameVersion;
        public double SimSpeed;
        public int Players, MaxPlayers;
        public double UptimeMinutes;
    }
}
