using System;
using System.Collections.Generic;

namespace TakaroScpsl.Game
{
    /// <summary>
    /// Everything the connector asks of the SCP:SL server. The real implementation (ScpslGame) touches game
    /// state and must run on the game thread; Actions calls it through IMainThread. Tests use a fake.
    /// </summary>
    public interface IGame
    {
        /// <summary>Null when the server is up and has a map; otherwise why not.</summary>
        string NotReadyReason();
        List<OnlinePlayer> Online();
        /// <summary>Shows a message to everyone (toId null) or to one player. False when that player is not online.</summary>
        bool SendChat(string text, string sender, string toId, string colorHex);
        bool Kick(string id, string reason);
        /// <summary>Adds the game's own ban (UserIdBans.txt) and removes the player if online.</summary>
        void Ban(string id, string name, string reason, long durationSeconds);
        bool Unban(string id);
        List<BanRow> Bans();
        /// <summary>Runs a console command and returns what the console answered; null when the game knows no such command.</summary>
        ConsoleOutput RunCommand(string command);
        /// <summary>Null on success, else why the player was not moved.</summary>
        string Teleport(string id, float x, float y, float z);
        GiveResult Give(string id, string itemCode, int amount);
        List<InventoryItem> Inventory(string id);
        List<CatalogEntry> Items();
        List<CatalogEntry> Entities();
        List<LocationEntry> Locations();
        void Shutdown(string reason);
    }

    public sealed class OnlinePlayer
    {
        /// <summary>Takaro gameId: the SteamID64 for Steam players, else the game's full user id (123@discord).</summary>
        public string Id;
        public string Name;
        public string Ip;
        public int PingMs;
        public float X, Y, Z;
        /// <summary>Spectating or not spawned yet: the player has no body in the world.</summary>
        public bool Dead;
    }

    public sealed class BanRow
    {
        public string Id;
        public string Name;
        public string Reason;
        /// <summary>UTC.</summary>
        public DateTime Expires;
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
        public bool Failed;
    }

    public sealed class InventoryItem
    {
        public string Code;
        public string Name;
        public int Amount;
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
        public float X, Y, Z;
    }
}
