using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using InventorySystem;
using LabApi.Events.Arguments.ServerEvents;
using LabApi.Events.Handlers;
using LabApi.Features.Wrappers;
using MapGeneration;
using Mirror;
using Mirror.LiteNetLib4Mirror;
using PlayerRoles;
using PlayerRoles.FirstPersonControl;
using UnityEngine;

namespace TakaroScpsl.Game
{
    /// <summary>The only class that calls the game API. Every member must run on the game thread.</summary>
    public sealed class ScpslGame : IGame
    {
        public string NotReadyReason()
        {
            if (!NetworkServer.active) return "the server is not accepting players yet";
            return null;
        }

        /// <summary>Real, authenticated players: no server host, no bots (dummies).</summary>
        static IEnumerable<Player> RealPlayers()
        {
            return Player.List.Where(p => p != null && !p.IsDestroyed && p.IsPlayer && p.IsReady && !p.IsNpc && !p.IsDummy);
        }

        static Player Find(string id)
        {
            return RealPlayers().FirstOrDefault(p => PlayerRegistry.FromUserId(p.UserId) == id);
        }

        public static OnlinePlayer Snapshot(Player p)
        {
            var o = new OnlinePlayer { Id = PlayerRegistry.FromUserId(p.UserId), Name = p.Nickname };
            try
            {
                Vector3 v = p.Position;
                o.X = v.x; o.Y = v.y; o.Z = v.z;
                o.Dead = !p.IsAlive;
                o.Ip = p.IpAddress;
                var conn = p.ConnectionToClient;
                if (conn != null && LiteNetLib4MirrorServer.Peers != null && LiteNetLib4MirrorServer.Peers.TryGetValue(conn.connectionId, out var peer))
                    o.PingMs = peer.Ping;
            }
            catch (Exception) { } // a leaving player has lost parts of its object
            return o;
        }

        public List<OnlinePlayer> Online() { return RealPlayers().Select(Snapshot).Where(p => p.Id != null).ToList(); }

        /// <summary>Takaro text must not be read as rich text by the client.</summary>
        static string Plain(string s)
        {
            s = s ?? "";
            return s.IndexOf('<') < 0 ? s : "<noparse>" + s.Replace("</noparse>", "") + "</noparse>";
        }

        readonly ScreenLines _screen = new ScreenLines();

        void Show(Player p, string line)
        {
            int seconds = Plugin.MessageSeconds;
            // A hint replaces the previous one and, unlike a broadcast, the client does not copy it into the console.
            p.SendHint(_screen.Add(p.UserId, line, DateTime.UtcNow, seconds), seconds);
            p.SendConsoleMessage(line, "white");
        }

        public bool SendChat(string text, string sender, string toId, string colorHex)
        {
            string line = (string.IsNullOrEmpty(sender) ? "" : "<color=" + colorHex + ">" + Plain(sender) + "</color>: ") + Plain(text);
            if (toId != null)
            {
                Player p = Find(toId);
                if (p == null) return false;
                Show(p, line);
                return true;
            }
            foreach (Player p in RealPlayers()) Show(p, line);
            return true;
        }

        public bool Kick(string id, string reason)
        {
            Player p = Find(id);
            return p != null && p.Kick(reason);
        }

        public void Ban(string id, string name, string reason, long durationSeconds)
        {
            Player p = Find(id);
            string userId = p != null ? p.UserId : PlayerRegistry.ToUserId(id);
            string nick = p?.Nickname ?? (string.IsNullOrEmpty(name) ? "Unknown" : name);
            // The ban file is one ';'-separated line per ban.
            string clean = reason.Replace(";", ",").Replace("\r", " ").Replace("\n", " ");
            if (!Server.BanUserId(userId, clean, durationSeconds, nick.Replace(";", ",")))
                throw new ActionFailure("the game refused to ban " + userId);
            p?.Kick("You have been banned. Reason: " + clean);
        }

        public bool Unban(string id) { return Server.UnbanUserId(PlayerRegistry.ToUserId(id)); }

        public List<BanRow> Bans()
        {
            var rows = new List<BanRow>();
            foreach (BanDetails b in BanHandler.GetBans(BanHandler.BanType.UserId))
            {
                string id = PlayerRegistry.FromUserId(b.Id);
                if (id == null) continue;
                long ticks = Math.Max(DateTime.MinValue.Ticks, Math.Min(DateTime.MaxValue.Ticks, b.Expires));
                rows.Add(new BanRow { Id = id, Name = b.OriginalName, Reason = b.Reason, Expires = new DateTime(ticks, DateTimeKind.Utc) });
            }
            return rows;
        }

        /// <summary>A Remote Admin command (players, give, forceclass, ...), else a server console command of that name.</summary>
        public ConsoleOutput RunCommand(string command)
        {
            bool? succeeded = null;
            LabApi.Events.LabEventHandler<CommandExecutedEventArgs> done = e => succeeded = e.ExecutedSuccessfully;
            ServerEvents.CommandExecuted += done;
            try
            {
                string text = Server.RunCommand("/" + command);
                if (text == "Unknown command!")
                {
                    text = Server.RunCommand(command);
                    if (text != null && text.StartsWith("Command ", StringComparison.Ordinal) && text.EndsWith(" does not exist!", StringComparison.Ordinal))
                        return null;
                }
                return new ConsoleOutput { Text = Names.Untagged(text).TrimEnd(), Failed = succeeded == false };
            }
            finally { ServerEvents.CommandExecuted -= done; }
        }

        public string Teleport(string id, float x, float y, float z)
        {
            Player p = Find(id);
            if (p == null || !p.IsAlive) return "player " + id + " is not spawned (spectating or in the lobby)";
            var target = new Vector3(x, y, z);
            // Outside the facility a player falls forever without ever dying.
            if (!Physics.Raycast(target + Vector3.up, Vector3.down, 200f, FpcStateProcessor.Mask, QueryTriggerInteraction.Ignore))
                return "there is no ground at that position";
            p.Position = target;
            return null;
        }

        static IEnumerable<ItemType> ItemTypes()
        {
            return InventoryItemLoader.AvailableItems.Keys.Where(t => t != ItemType.None && t != ItemType.DebugRagdollMover).OrderBy(t => (int)t);
        }

        public static string ItemName(ItemType t)
        {
            // The game's own lookup (cached by the game). It returns the code when an item has no translation.
            string name = InventorySystem.Items.ItemTranslationReader.GetName(t);
            return string.IsNullOrEmpty(name) || name == t.ToString() ? Names.Item(t.ToString()) : name;
        }

        /// <summary>By item code (the game's ItemType name), its number, or the English name.</summary>
        static bool TryItem(string code, out ItemType type)
        {
            foreach (ItemType t in ItemTypes())
                if (string.Equals(t.ToString(), code, StringComparison.OrdinalIgnoreCase) || ((int)t).ToString(CultureInfo.InvariantCulture) == code
                    || string.Equals(ItemName(t), code, StringComparison.OrdinalIgnoreCase)) { type = t; return true; }
            type = ItemType.None;
            return false;
        }

        static bool IsAmmo(ItemType t) { return t.ToString().StartsWith("Ammo", StringComparison.Ordinal); }

        public GiveResult Give(string id, string itemCode, int amount)
        {
            Player p = Find(id);
            if (p == null) return new GiveResult { Error = "player " + id + " is not online" };
            if (!p.IsAlive) return new GiveResult { Error = "player " + id + " is not spawned (spectating or in the lobby); give the item while they are alive" };
            if (!TryItem(itemCode, out ItemType type)) return new GiveResult { Error = "unknown item '" + itemCode + "'" };
            var result = new GiveResult { Code = type.ToString(), Name = ItemName(type) };
            if (IsAmmo(type))
            {
                p.AddAmmo(type, (ushort)Math.Min(amount, ushort.MaxValue));
                result.Given = amount;
                result.Ok = true;
                return result;
            }
            for (int i = 0; i < amount; i++)
            {
                if (!p.IsInventoryFull && p.AddItem(type) != null) { result.Given++; continue; }
                Pickup drop = Pickup.Create(type, p.Position);
                if (drop == null) break;
                drop.Spawn();
                result.Given++;
                result.Dropped++;
            }
            result.Ok = result.Given == amount;
            if (!result.Ok) result.Error = "only " + result.Given + " of " + amount + " " + result.Name + " could be given";
            return result;
        }

        public List<InventoryItem> Inventory(string id)
        {
            var rows = new List<InventoryItem>();
            Player p = Find(id);
            if (p == null) return rows;
            foreach (Item item in p.Items)
                if (item != null) rows.Add(new InventoryItem { Code = item.Type.ToString(), Name = ItemName(item.Type), Amount = 1 });
            foreach (KeyValuePair<ItemType, ushort> ammo in p.Ammo)
                if (ammo.Value > 0) rows.Add(new InventoryItem { Code = ammo.Key.ToString(), Name = ItemName(ammo.Key), Amount = ammo.Value });
            return rows;
        }

        public List<CatalogEntry> Items()
        {
            return ItemTypes().Select(t => new CatalogEntry { Code = t.ToString(), Name = ItemName(t) }).ToList();
        }

        public static string RoleName(RoleTypeId role)
        {
            string name = RoleTranslations.GetRoleName(role);
            if (role == RoleTypeId.NtfFlamingo) return "Nine-Tailed Fox Flamingo";
            return string.IsNullOrEmpty(name) || name == role.ToString() ? Names.Words(role.ToString()) : name;
        }

        public List<CatalogEntry> Entities()
        {
            return ((RoleTypeId[])Enum.GetValues(typeof(RoleTypeId)))
                .Where(r => r != RoleTypeId.None && r != RoleTypeId.Spectator && r != RoleTypeId.Overwatch && r != RoleTypeId.Filmmaker
                            && r != RoleTypeId.Destroyed && r != RoleTypeId.CustomRole)
                .Select(r => new CatalogEntry { Code = r.ToString(), Name = RoleName(r) }).ToList();
        }

        public List<LocationEntry> Locations()
        {
            var list = new List<LocationEntry>();
            var seen = new Dictionary<string, int>();
            foreach (Room room in Room.List.Where(r => r != null && !r.IsDestroyed && r.Name.ToString() != "Unnamed").OrderBy(r => r.Name.ToString(), StringComparer.Ordinal).ThenBy(r => r.Position.x))
            {
                string key = room.Name.ToString();
                seen.TryGetValue(key, out int n);
                seen[key] = ++n;
                Vector3 v = StandingSpot(room);
                list.Add(new LocationEntry
                {
                    Code = n == 1 ? key : key + "-" + n, Name = n == 1 ? Names.Room(key) : Names.Room(key) + " " + n,
                    X = v.x, Y = v.y, Z = v.z,
                });
            }
            return list;
        }

        // A room's centre is often over a drop (bridges, shafts), so a player sent there dies. Use the centre
        // only when there is floor under it, else a spot just inside one of the room's doors.
        static Vector3 StandingSpot(Room room)
        {
            Vector3 centre = room.Position, spot;
            // The centre of a Tesla room is the gate itself.
            if (room.Name != RoomName.HczTesla && HasFloor(centre, out spot)) return spot;
            foreach (Door door in room.Doors.OrderBy(d => (d.Position - centre).sqrMagnitude).ThenBy(d => d.Position.x).ThenBy(d => d.Position.z))
            {
                Vector3 forward = door.Transform.forward;
                if (Vector3.Dot(forward, centre - door.Position) < 0) forward = -forward;
                if (HasFloor(door.Position + forward * 1.5f, out spot)) return spot;
                if (HasFloor(door.Position - forward * 1.5f, out spot)) return spot;
            }
            return centre;
        }

        // spot is where a standing player's position would be: 1 m above the floor, with room for the body.
        static bool HasFloor(Vector3 at, out Vector3 spot)
        {
            spot = at;
            RaycastHit hit;
            if (!Physics.Raycast(at + Vector3.up * 1.5f, Vector3.down, out hit, 3f, FpcStateProcessor.Mask, QueryTriggerInteraction.Ignore)) return false;
            spot = hit.point + Vector3.up;
            return !Physics.CheckCapsule(spot - Vector3.up * 0.5f, spot + Vector3.up * 0.4f, 0.35f, FpcStateProcessor.Mask, QueryTriggerInteraction.Ignore);
        }

        public void Shutdown(string reason)
        {
            if (!string.IsNullOrEmpty(reason)) Server.SendBroadcast(Plain(reason), 5);
            Server.Shutdown();
        }
    }
}
