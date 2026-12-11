using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Sandbox;
using Sandbox.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Networking;
using Sandbox.Engine.Physics;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.GameSystems.BankingAndCurrency;
using Sandbox.Game.Gui;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Screens.Helpers;
using Sandbox.Game.Entities.Planet;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using SpaceEngineers.Game.EntityComponents.GameLogic.Buffs;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.GameServices;
using VRage.Network;
using VRage.ObjectBuilders;
using VRageMath;

namespace TakaroSpaceEngineers.Game
{
    /// <summary>IGame against the running dedicated server. Every member must be called on the game thread.</summary>
    public sealed class SpaceEngineersGame : IGame
    {
        public string NotReadyReason()
        {
            if (MySession.Static == null || !MySession.Static.Ready || MyMultiplayer.Static == null) return "the world is still loading";
            return null;
        }

        static bool Ready { get { return MySession.Static != null && MySession.Static.Ready && MyMultiplayer.Static != null; } }

        // ------------------------------------------------------------ players

        /// <summary>A person on a client: not a creature, a combat bot or the server itself.</summary>
        public static bool IsHuman(MyPlayer p)
        {
            return p != null && p.Id.SerialId == 0 && p.IsRealPlayer && !p.IsWildlifeAgent && p.Id.SteamId != 0 && p.Id.SteamId != Sync.MyId;
        }

        static string Id(ulong id) { return id.ToString(CultureInfo.InvariantCulture); }

        static MyPlayer Find(string gameId)
        {
            if (!Ready || !ulong.TryParse(gameId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)) return null;
            MyPlayer p = MySession.Static.Players.GetPlayerById(new MyPlayer.PlayerId(id));
            return IsHuman(p) && MySession.Static.Players.IsPlayerOnline(p.Identity.IdentityId) ? p : null;
        }

        public List<OnlinePlayer> Online()
        {
            if (!Ready) return new List<OnlinePlayer>();
            Dictionary<ulong, short> pings = null;
            if (MyMultiplayer.Static.ReplicationLayer is MyReplicationServer server)
            {
                server.GetClientPings(out VRage.Serialization.SerializableDictionary<ulong, short> measured);
                pings = measured?.Dictionary;
            }
            return MySession.Static.Players.GetOnlinePlayers().Where(IsHuman).Select(p => Snapshot(p, pings)).ToList();
        }

        public static OnlinePlayer Snapshot(MyPlayer p, Dictionary<ulong, short> pings = null)
        {
            ulong id = p.Id.SteamId;
            var o = new OnlinePlayer { GameId = Id(id), Platform = Platform(id), Name = PlatformIcon.TrimIcon(p.DisplayName), Ip = Ip(id), HasPosition = false };
            if (pings != null && pings.TryGetValue(id, out short ms)) o.PingMs = ms;
            MyCharacter body = p.Character;
            o.Dead = body == null || body.IsDead;
            if (body != null && !body.Closed)
            {
                Vector3D at = body.PositionComp.GetPosition();
                o.X = at.X; o.Y = at.Y; o.Z = at.Z; o.HasPosition = true;
            }
            return o;
        }

        static string Platform(ulong id)
        {
            switch (MyMultiplayer.Static?.GetMemberServiceName(id))
            {
                case "Xbox network": case "GDK": return "xbox";
                case "PlayStation": return "psn";
                case "Steam": return "steam";
                default: return PlayerRegistry.IsSteamId(Id(id)) ? "steam" : null;
            }
        }

        /// <summary>Null when the game does not know the address (a relayed or crossplay connection).</summary>
        static string Ip(ulong id)
        {
            try
            {
                var state = new MyP2PSessionState();
                if (MyGameService.Peer2Peer == null || !MyGameService.Peer2Peer.GetSessionState(id, ref state) || state.RemoteIP == 0 || state.UsingRelay) return null;
                uint ip = state.RemoteIP;
                return (ip >> 24) + "." + ((ip >> 16) & 255) + "." + ((ip >> 8) & 255) + "." + (ip & 255);
            }
            catch (Exception) { return null; }
        }

        // ------------------------------------------------------------ chat

        // The event the game itself uses for text meant for one client. It is protected, and the public wrapper
        // (SendChatMessageToPlayer) cannot set a sender name. SendChatMessageColored can, but it sends a private
        // message to every client and leaves hiding it to them.
        static readonly Action<ChatMsg> ToPlayer = (Action<ChatMsg>)Delegate.CreateDelegate(typeof(Action<ChatMsg>),
            typeof(MyMultiplayerBase).GetMethod("OnChatMessageReceived_ToPlayer", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new MissingMethodException("MyMultiplayerBase.OnChatMessageReceived_ToPlayer"));

        public bool SendChat(string text, string sender, string toGameId, string colorHex)
        {
            if (!Ready) return false;
            List<MyPlayer> to;
            if (toGameId == null) to = MySession.Static.Players.GetOnlinePlayers().Where(IsHuman).ToList();
            else
            {
                MyPlayer one = Find(toGameId);
                if (one == null) return false;
                to = new List<MyPlayer> { one };
            }
            var msg = new ChatMsg
            {
                Text = text,
                Author = Sync.MyId,
                Channel = (byte)ChatChannel.GlobalScripted,
                CustomData = new ChatMessageCustomData { AuthorName = sender, TextColor = Hex(colorHex) },
            };
            foreach (MyPlayer p in to) MyMultiplayer.RaiseStaticEvent(s => ToPlayer, msg, new EndpointId(p.Id.SteamId));
            return true;
        }

        static Color Hex(string rgb)
        {
            int v = int.Parse(rgb.TrimStart('#'), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new Color((v >> 16) & 255, (v >> 8) & 255, v & 255);
        }

        // ------------------------------------------------------------ moderation

        public bool Kick(string gameId)
        {
            MyPlayer p = Find(gameId);
            if (p == null) return false;
            // add: false, or the game would also refuse the player for the next five minutes.
            MyMultiplayer.Static.KickClient(p.Id.SteamId, true, false);
            return true;
        }

        public void Ban(string gameId) { MyMultiplayer.Static.BanClient(ulong.Parse(gameId, CultureInfo.InvariantCulture), true); }

        public bool Unban(string gameId)
        {
            ulong id = ulong.Parse(gameId, CultureInfo.InvariantCulture);
            if (!MySandboxGame.ConfigDedicated.Banned.Contains(id)) return false;
            MyMultiplayer.Static.BanClient(id, false);
            return true;
        }

        public List<string> Bans() { return MySandboxGame.ConfigDedicated.Banned.Distinct().Select(Id).ToList(); }

        // ------------------------------------------------------------ world

        /// <summary>Moves the player alone: someone in a seat leaves it first, the ship stays.</summary>
        public bool Teleport(string gameId, double x, double y, double z)
        {
            MyCharacter body = Find(gameId)?.Character;
            var to = new Vector3D(x, y, z);
            if (body == null || body.IsDead || body.Closed || !MySession.IsInsideWorld(to)) return false;
            if (body.IsOnLadder) body.GetOffLadder();
            if (body.Parent is MyCockpit seat && !seat.RemovePilot()) return false;
            MatrixD m = body.WorldMatrix;
            m.Translation = MyEntities.FindFreePlaceCustom(to, 1f) ?? to;
            if (body.Physics != null) { body.Physics.LinearVelocity = Vector3.Zero; body.Physics.AngularVelocity = Vector3.Zero; }
            body.Teleport(m);
            return true;
        }

        public List<LocationEntry> Locations()
        {
            var list = new List<LocationEntry>();
            foreach (MyPlanet p in MyPlanets.GetPlanets())
            {
                Vector3D c = p.PositionComp.WorldAABB.Center;
                string name = Words(p.Generator?.Id.SubtypeName ?? p.StorageName);
                list.Add(new LocationEntry { Code = p.StorageName, Name = name, X = c.X, Y = c.Y, Z = c.Z, Radius = p.AverageRadius });
            }
            foreach (MyFaction f in MySession.Static.Factions.GetAllFactions())
                foreach (IMyFactionStation s in f.Stations)
                    list.Add(new LocationEntry
                    {
                        Code = "station-" + s.Id.ToString(CultureInfo.InvariantCulture),
                        Name = "[" + f.Tag + "] " + MyTexts.SubstituteTexts(f.Name) + " " + Words(s.Type.ToString()),
                        X = s.Position.X, Y = s.Position.Y, Z = s.Position.Z,
                    });
            return list;
        }

        public ServerStatus Status()
        {
            return new ServerStatus
            {
                WorldName = MySession.Static.Name,
                GameVersion = Version,
                SimSpeed = Sync.ServerSimulationRatio,
                Players = MySession.Static.Players.GetOnlinePlayers().Count(IsHuman),
                MaxPlayers = MyMultiplayer.Static.MemberLimit,
                UptimeMinutes = (DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMinutes,
            };
        }

        /// <summary>The version as players see it, for example 1.206.030.</summary>
        public static string Version { get { return MyFinalBuildConstants.APP_VERSION_STRING_DOTS.ToString(); } }

        public bool Save()
        {
            if (!Ready || MyAsyncSaving.InProgress) return false;
            MyAsyncSaving.Start();
            return true;
        }

        public long? Credits(string gameId, long delta)
        {
            if (!Ready) return null;
            long identity = MySession.Static.Players.TryGetIdentityId(ulong.Parse(gameId, CultureInfo.InvariantCulture));
            if (identity == 0 || !MyBankingSystem.Static.TryGetAccountInfo(identity, out MyAccountInfo _)) return null;
            if (delta != 0 && !MyBankingSystem.ChangeBalance(identity, delta)) return null;
            return MyBankingSystem.GetBalance(identity);
        }

        // ------------------------------------------------------------ items

        /// <summary>Type/Subtype, the pair that identifies an item: SteelPlate alone is fine, but Iron is both an ore and an ingot.</summary>
        static string Code(MyDefinitionId id) { return id.TypeId.ToString().Replace("MyObjectBuilder_", "") + "/" + id.SubtypeName; }

        static bool Listed(MyPhysicalItemDefinition d)
        {
            return d.Public && d.Enabled && !string.IsNullOrWhiteSpace(d.DisplayNameText) && !(d.Id.TypeId == typeof(MyObjectBuilder_TreeObject));
        }

        static string Name(MyPhysicalItemDefinition d)
        {
            string n = d.DisplayNameText;
            return string.IsNullOrWhiteSpace(n) ? Words(d.Id.SubtypeName) : n.Replace("\n", " ").Trim();
        }

        static IEnumerable<MyPhysicalItemDefinition> Definitions()
        {
            return MyDefinitionManager.Static.GetAllDefinitions().OfType<MyPhysicalItemDefinition>().Where(Listed);
        }

        public List<CatalogEntry> Items()
        {
            return Unique(Definitions().OrderBy(d => Code(d.Id), StringComparer.Ordinal)
                .Select(d => new CatalogEntry { Code = Code(d.Id), Name = Name(d), Description = Clean(d.DescriptionText) }));
        }

        static string Clean(string s) { return string.IsNullOrWhiteSpace(s) ? null : Regex.Replace(s, @"\s+", " ").Trim(); }

        /// <summary>Different things with one display name get their kind added: "Astronaut (Combat Astronaut)".</summary>
        static List<CatalogEntry> Unique(IEnumerable<CatalogEntry> rows)
        {
            List<CatalogEntry> list = rows.ToList();
            foreach (IGrouping<string, CatalogEntry> g in list.GroupBy(e => e.Name).Where(g => g.Count() > 1).ToList())
                foreach (CatalogEntry e in g)
                {
                    string kind = Words(e.Code.Substring(e.Code.IndexOf('/') + 1));
                    if (kind != e.Name) e.Name += " (" + kind + ")";
                }
            return list;
        }

        /// <summary>SpaceSpiderBlack -> Space Spider Black.</summary>
        static string Words(string s)
        {
            return string.IsNullOrEmpty(s) ? s : Regex.Replace(s.Replace('_', ' '), "(?<=[a-z0-9])(?=[A-Z])", " ").Trim();
        }

        static MyPhysicalItemDefinition FindItem(string item, out string error)
        {
            error = null;
            string code = item.Replace("MyObjectBuilder_", "");
            List<MyPhysicalItemDefinition> all = Definitions().ToList();
            MyPhysicalItemDefinition hit = all.FirstOrDefault(d => string.Equals(Code(d.Id), code, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
            List<MyPhysicalItemDefinition> named = all.Where(d => string.Equals(d.Id.SubtypeName, code, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Name(d), item, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 1) return named[0];
            error = named.Count == 0 ? "unknown item '" + item + "'" : "'" + item + "' is ambiguous, use one of " + string.Join(", ", named.Select(d => Code(d.Id)));
            return null;
        }

        /// <summary>Items that do not stack are dropped one by one, so a large overflow of those is refused.</summary>
        const int MaxSeparateDrops = 20;

        public GiveResult Give(string gameId, string itemCode, int amount)
        {
            MyCharacter body = Find(gameId)?.Character;
            if (body == null || body.IsDead) return new GiveResult { Error = "player " + gameId + " has no body in the world; give the item after they spawn" };
            MyPhysicalItemDefinition def = FindItem(itemCode, out string error);
            if (def == null) return new GiveResult { Error = error };
            MyInventory inv = body.GetInventory();
            if (inv == null) return new GiveResult { Error = "player " + gameId + " has no inventory" };

            MyFixedPoint room = inv.ComputeAmountThatFits(def.Id);
            int fits = (int)Math.Min(amount, Math.Floor((double)room));
            int over = amount - fits;
            MyObjectBuilder_PhysicalObject Builder() { return (MyObjectBuilder_PhysicalObject)MyObjectBuilderSerializer.CreateNewObject(def.Id); }
            bool stacks = Builder().CanStack(Builder());
            if (!stacks && over > MaxSeparateDrops) return new GiveResult { Error = "only " + fits + " of " + amount + " fit in the inventory, and " + Name(def) + " does not stack" };
            if (fits > 0 && !inv.AddItems(fits, Builder())) return new GiveResult { Error = "the game refused to add " + Name(def) };
            MatrixD m = body.WorldMatrix;
            for (int i = 0; i < (over == 0 ? 0 : stacks ? 1 : over); i++)
                MyFloatingObjects.Spawn(new MyPhysicalInventoryItem(stacks ? over : 1, Builder()), m.Translation + m.Up * 1.2 + m.Forward * 1.0, m.Forward, m.Up, body.Physics);
            return new GiveResult { Ok = true, Code = Code(def.Id), Name = Name(def), Given = amount, Dropped = over };
        }

        public List<InventoryItem> Inventory(string gameId)
        {
            MyCharacter body = Find(gameId)?.Character;
            MyInventory inv = body == null || body.IsDead ? null : body.GetInventory();
            if (inv == null) return null;
            var list = new List<InventoryItem>();
            foreach (MyPhysicalInventoryItem i in inv.GetItems())
            {
                MyDefinitionId id = i.Content.GetObjectId();
                string name = MyDefinitionManager.Static.TryGetPhysicalItemDefinition(id, out MyPhysicalItemDefinition d) ? Name(d) : Words(id.SubtypeName);
                list.Add(new InventoryItem { Code = Code(id), Name = name, Amount = (double)i.Amount });
            }
            return list;
        }

        public List<BuffLevel> Buffs(string gameId)
        {
            MyCharacter body = Find(gameId)?.Character;
            if (body == null || body.IsDead || !MySurvivalBuffsProgression.BuffsEnabled) return null;
            if (!body.Components.TryGet(out MySurvivalBuffsProgression progression)) return null;
            return progression.GetActiveBuffs().OfType<MySurvivalBuffBase>()
                .Select(b => new BuffLevel { Key = Key(b), Name = MyTexts.GetString(b.NameId), Level = b.Level }).OrderBy(b => b.Key, StringComparer.Ordinal).ToList();
        }

        /// <summary>MyWeldingSpeedBuff -> buff.welding-speed. Takaro allows no hyphen in a key's first segment.</summary>
        static string Key(MySurvivalBuffBase b)
        {
            return "buff." + Regex.Replace(Regex.Replace(b.GetType().Name, "^My|Buff$", ""), "(?<=[a-z])(?=[A-Z])", "-").ToLowerInvariant();
        }

        // ------------------------------------------------------------ creatures and kills

        public List<CatalogEntry> Entities()
        {
            return Unique(MyDefinitionManager.Static.GetBotDefinitions().Where(b => !string.IsNullOrWhiteSpace(b.DisplayNameText))
                .OrderBy(b => b.Id.SubtypeName, StringComparer.Ordinal).Select(b => new CatalogEntry { Code = b.Id.SubtypeName, Name = b.DisplayNameText }));
        }

        /// <summary>The creature's name exactly as listEntities has it.</summary>
        public string CreatureName(MyCharacter c)
        {
            string subtype = c.DefinitionId?.SubtypeName;
            MyBotDefinition bot = MyDefinitionManager.Static.GetBotDefinitions().FirstOrDefault(b => b.Id.SubtypeName == subtype)
                ?? MyDefinitionManager.Static.GetBotDefinitions().OfType<MyAgentDefinition>().FirstOrDefault(a => a.BotModel == c.Definition?.Name);
            if (bot == null) return Words(c.Definition?.Name ?? subtype ?? "Creature");
            return Entities().FirstOrDefault(e => e.Code == bot.Id.SubtypeName)?.Name ?? bot.DisplayNameText;
        }

        /// <summary>The person behind a damage source and what they used; null when no person controlled it.</summary>
        public static MyPlayer Attacker(MyDamageInformation info, out string weapon)
        {
            weapon = null;
            if (info.AttackerId == 0 || !MyEntities.TryGetEntityById(info.AttackerId, out MyEntity source)) return null;
            MyPlayer player;
            if (source is MyCharacter c)
            {
                player = MyPlayer.GetPlayerFromCharacter(c);
                weapon = Held(c.CurrentWeapon);
            }
            else if (source is IMyHandheldGunObject<MyDeviceBase> held)
            {
                player = MyEntities.TryGetEntityById(held.OwnerId, out MyCharacter owner) ? MyPlayer.GetPlayerFromCharacter(owner) : null;
                weapon = Held(held);
            }
            else
            {
                // A ship gun, a tool block or the ship itself: whoever flies it.
                player = MySession.Static.Players.GetControllingPlayer(source) ?? MySession.Static.Players.GetControllingPlayer(source.GetTopMostParent());
                weapon = source is MyCubeBlock block ? block.BlockDefinition.DisplayNameText : source is MyCubeGrid ? "Ship" : null;
            }
            if (string.IsNullOrWhiteSpace(weapon)) weapon = Words(info.Type.String);
            return IsHuman(player) ? player : null;
        }

        static string Held(object gun) { return gun is IMyHandheldGunObject<MyDeviceBase> h && h.PhysicalItemDefinition != null ? Name(h.PhysicalItemDefinition) : null; }
    }
}
