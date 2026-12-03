using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SDG.Framework.Devkit;
using SDG.Unturned;
using Steamworks;
using UnityEngine;

namespace TakaroUnturned.Game
{
    /// <summary>IGame on the real server. Every member runs on the game thread (callers go through IMainThread).</summary>
    public sealed class UnturnedGame : IGame
    {
        static readonly string[][] SkillNames =
        {
            new[] { "Overkill", "Sharpshooter", "Dexterity", "Cardio", "Exercise", "Diving", "Parkour" },
            new[] { "Sneakybeaky", "Vitality", "Immunity", "Toughness", "Strength", "Warmblooded", "Survival" },
            new[] { "Healing", "Crafting", "Outdoors", "Cooking", "Fishing", "Agriculture", "Mechanic", "Engineer" },
        };
        static readonly string[] SpecialityKeys = { "offense", "defense", "support" };

        public string NotReadyReason()
        {
            if (!Provider.isServer) return "the game is not running as a server";
            if (!Level.isLoaded) return "the level is still loading";
            return null;
        }

        // ------------------------------------------------------------ players

        public static OnlinePlayer Snapshot(SteamPlayer sp)
        {
            var p = new OnlinePlayer
            {
                SteamId = sp.playerID.steamID.m_SteamID.ToString(CultureInfo.InvariantCulture),
                CharacterId = sp.playerID.characterID,
                CharacterName = sp.playerID.characterName,
                SteamName = sp.playerID.playerName,
                PingMs = (int)Math.Round(sp.ping * 1000f),
            };
            try
            {
                if (sp.transportConnection != null && sp.transportConnection.TryGetIPv4Address(out uint ip))
                    p.Ip = ((ip >> 24) & 255) + "." + ((ip >> 16) & 255) + "." + ((ip >> 8) & 255) + "." + (ip & 255);
            }
            catch (Exception) { }
            Player pl = sp.player;
            if (pl != null)
            {
                Vector3 pos = pl.transform.position;
                p.X = pos.x; p.Y = pos.y; p.Z = pos.z;
                p.Dead = pl.life != null && pl.life.isDead;
            }
            return p;
        }

        public List<OnlinePlayer> Online()
        {
            var list = new List<OnlinePlayer>();
            foreach (SteamPlayer sp in Provider.clients) if (sp != null) list.Add(Snapshot(sp));
            return list;
        }

        static SteamPlayer Find(string steamId)
        {
            if (!ulong.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)) return null;
            foreach (SteamPlayer sp in Provider.clients) if (sp != null && sp.playerID.steamID.m_SteamID == id) return sp;
            return null;
        }

        static CSteamID Id(string steamId)
        {
            return new CSteamID(ulong.Parse(steamId, NumberStyles.None, CultureInfo.InvariantCulture));
        }

        // ------------------------------------------------------------ chat, console

        public bool SendChat(string text, string toSteamId, string colorHex, string iconUrl)
        {
            SteamPlayer to = null;
            if (!string.IsNullOrEmpty(toSteamId))
            {
                to = Find(toSteamId);
                if (to == null) return false;
            }
            Color color = Color.white;
            if (!string.IsNullOrEmpty(colorHex)) ColorUtility.TryParseHtmlString(colorHex, out color);
            ChatManager.serverSendMessage(text, color, null, to, EChatMode.SAY, string.IsNullOrEmpty(iconUrl) ? null : iconUrl, true);
            return true;
        }

        public ConsoleOutput RunCommand(string command)
        {
            var sb = new StringBuilder();
            bool failed = false;
            CommandWindowOutputted capture = (text, color) =>
            {
                if (text == null) return;
                sb.AppendLine(text.ToString());
                if (color == ConsoleColor.Red) failed = true;
            };
            CommandWindow.onCommandWindowOutputted += capture;
            bool found;
            try { found = Commander.execute(CSteamID.Nil, command); }
            finally { CommandWindow.onCommandWindowOutputted -= capture; }
            return found ? new ConsoleOutput { Text = sb.ToString().TrimEnd(), Failed = failed } : null;
        }

        // ------------------------------------------------------------ moderation

        public bool Kick(string steamId, string reason)
        {
            if (Find(steamId) == null) return false;
            Provider.kick(Id(steamId), reason);
            return true;
        }

        public void Ban(string steamId, string reason, uint durationSeconds)
        {
            SteamPlayer sp = Find(steamId);
            uint ip = 0;
            IEnumerable<byte[]> hwids = null;
            if (sp != null)
            {
                try { sp.transportConnection?.TryGetIPv4Address(out ip); } catch (Exception) { }
                hwids = sp.playerID.GetHwids();
            }
            // Writes the ban list entry and, when the player is online, removes them through Provider.ban.
            SteamBlacklist.ban(Id(steamId), ip, hwids, CSteamID.Nil, reason, durationSeconds);
            SteamBlacklist.save();
        }

        public bool Unban(string steamId)
        {
            bool removed = SteamBlacklist.unban(Id(steamId));
            if (removed) SteamBlacklist.save();
            return removed;
        }

        public List<BanRow> Bans()
        {
            return SteamBlacklist.list.Select(b => new BanRow
            {
                SteamId = b.playerID.m_SteamID.ToString(CultureInfo.InvariantCulture),
                Reason = b.reason,
                BannedAt = b.banned,
                DurationSeconds = b.duration,
            }).ToList();
        }

        public uint Now() { return Provider.time; }

        // ------------------------------------------------------------ world

        public bool Teleport(string steamId, float x, float y, float z)
        {
            SteamPlayer sp = Find(steamId);
            Player pl = sp?.player;
            if (pl == null || pl.life == null || pl.life.isDead) return false;
            pl.teleportToLocationUnsafe(new Vector3(x, y, z), pl.look != null ? pl.look.yaw : 0f);
            return true;
        }

        public List<LocationEntry> Locations()
        {
            var list = new List<LocationEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (LocationDevkitNode n in LocationDevkitNodeSystem.Get().GetAllNodes())
                {
                    if (n == null || string.IsNullOrEmpty(n.locationName) || !seen.Add(n.locationName)) continue;
                    Vector3 p = n.transform.position;
                    list.Add(new LocationEntry { Name = n.locationName, X = p.x, Y = p.y, Z = p.z });
                }
            }
            catch (Exception) { }
            return list.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public MapFrame Map()
        {
            if (Level.info == null) return null;
            var f = new MapFrame { LevelName = Level.info.name, ImagePath = Path.Combine(Level.info.path, "Map.png") };
            CartographyVolume volume = CartographyVolumeManager.Get()?.GetMainVolume();
            if (volume != null)
            {
                Bounds b = volume.CalculateWorldBounds();
                f.MinX = b.min.x; f.MaxX = b.max.x; f.MinZ = b.min.z; f.MaxZ = b.max.z;
            }
            else
            {
                // Legacy maps: the image covers the playable square (size minus the border on each side).
                float half = (Level.size - Level.border * 2f) / 2f;
                f.MinX = -half; f.MaxX = half; f.MinZ = -half; f.MaxZ = half;
            }
            return f;
        }

        // ------------------------------------------------------------ items

        static ItemAsset ResolveItem(string code)
        {
            code = (code ?? "").Trim();
            if (Guid.TryParse(code, out Guid guid)) return Assets.find<ItemAsset>(guid);
            if (ushort.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out ushort id)) return Assets.find(EAssetType.ITEM, id) as ItemAsset;
            // A display name (modules and the shop sometimes send the name instead of the code).
            var all = new List<ItemAsset>();
            Assets.find(all);
            return all.FirstOrDefault(a => a != null && string.Equals(a.itemName, code, StringComparison.OrdinalIgnoreCase))
                ?? all.FirstOrDefault(a => a != null && string.Equals(a.name, code, StringComparison.OrdinalIgnoreCase));
        }

        public GiveResult Give(string steamId, string itemCode, int amount)
        {
            Player pl = Find(steamId)?.player;
            if (pl == null) return new GiveResult { Error = "player " + steamId + " is not in the world" };
            if (pl.life == null || pl.life.isDead) return new GiveResult { Error = "player " + steamId + " is dead; give the item after they respawn" };
            ItemAsset asset = ResolveItem(itemCode);
            if (asset == null) return new GiveResult { Error = "unknown item '" + itemCode + "'" };
            if (asset.isPro) return new GiveResult { Error = "item '" + itemCode + "' is a cosmetic (skin) and cannot be given" };
            var r = new GiveResult { Ok = true, Code = asset.id.ToString(CultureInfo.InvariantCulture), Name = asset.itemName };
            for (int i = 0; i < amount; i++)
            {
                var item = new Item(asset.id, EItemOrigin.ADMIN);
                if (pl.inventory.tryAddItem(item, true)) r.Given++;
                else { ItemManager.dropItem(item, pl.transform.position, false, true, true); r.Dropped++; }
            }
            return r;
        }

        public List<InventoryItem> Inventory(string steamId)
        {
            Player pl = Find(steamId)?.player;
            var list = new List<InventoryItem>();
            if (pl == null) return list;
            for (byte page = 0; page < PlayerInventory.PAGES; page++)
            {
                if (page == PlayerInventory.STORAGE || page == PlayerInventory.AREA) continue;
                Items items = pl.inventory.items[page];
                if (items == null) continue;
                byte n = items.getItemCount();
                for (byte i = 0; i < n; i++)
                {
                    ItemJar jar = items.getItem(i);
                    if (jar?.item == null) continue;
                    ItemAsset a = jar.GetAsset();
                    list.Add(new InventoryItem
                    {
                        Code = jar.item.id.ToString(CultureInfo.InvariantCulture),
                        Name = a != null && !string.IsNullOrEmpty(a.itemName) ? a.itemName : jar.item.id.ToString(CultureInfo.InvariantCulture),
                        Amount = 1, // one inventory item; item.amount is its contents (rounds in a magazine), not a count
                        Quality = jar.item.quality,
                    });
                }
            }
            PlayerClothing c = pl.clothing;
            if (c != null)
                foreach (ItemAsset a in new ItemAsset[] { c.hatAsset, c.glassesAsset, c.maskAsset, c.shirtAsset, c.vestAsset, c.backpackAsset, c.pantsAsset })
                    if (a != null)
                        list.Add(new InventoryItem { Code = a.id.ToString(CultureInfo.InvariantCulture), Name = a.itemName, Amount = 1, Quality = -1 });
            return list;
        }

        public List<CatalogEntry> Items()
        {
            var all = new List<ItemAsset>();
            Assets.find(all);
            var seen = new HashSet<ushort>();
            return all
                .Where(a => a != null && !a.isPro && a.id != 0 && !string.IsNullOrWhiteSpace(a.itemName) && seen.Add(a.id))
                .OrderBy(a => a.id)
                .Select(a => new CatalogEntry
                {
                    Code = a.id.ToString(CultureInfo.InvariantCulture),
                    Name = a.itemName.Trim(),
                    Description = string.IsNullOrWhiteSpace(a.itemDescription) ? null : a.itemDescription.Trim(),
                })
                .ToList();
        }

        public List<CatalogEntry> Entities()
        {
            var list = new List<CatalogEntry>();
            foreach (EZombieSpeciality s in Enum.GetValues(typeof(EZombieSpeciality)))
            {
                if (s == EZombieSpeciality.NONE) continue;
                list.Add(new CatalogEntry { Code = "zombie." + s.ToString().ToLowerInvariant(), Name = ZombieName(s) });
            }
            var animals = new List<AnimalAsset>();
            Assets.find(animals);
            var seen = new HashSet<ushort>();
            foreach (AnimalAsset a in animals.Where(a => a != null && !string.IsNullOrWhiteSpace(a.animalName) && seen.Add(a.id)).OrderBy(a => a.id))
                list.Add(new CatalogEntry { Code = "animal." + a.id.ToString(CultureInfo.InvariantCulture), Name = a.animalName.Trim() });
            return list;
        }

        public static string ZombieName(EZombieSpeciality s)
        {
            switch (s)
            {
                case EZombieSpeciality.NORMAL: return "Zombie";
                case EZombieSpeciality.MEGA: return "Mega Zombie";
                case EZombieSpeciality.CRAWLER: return "Crawler Zombie";
                case EZombieSpeciality.SPRINTER: return "Sprinter Zombie";
                case EZombieSpeciality.FLANKER_FRIENDLY: return "Flanker Zombie";
                case EZombieSpeciality.FLANKER_STALK: return "Stalker Flanker Zombie";
                case EZombieSpeciality.BURNER: return "Burner Zombie";
                case EZombieSpeciality.ACID: return "Acid Zombie";
                case EZombieSpeciality.SPIRIT: return "Spirit Zombie";
                default:
                    string n = s.ToString().ToLowerInvariant().Replace('_', ' ');
                    n = string.Join(" ", n.Split(' ').Where(w => w.Length > 0).Select(w => char.ToUpperInvariant(w[0]) + w.Substring(1)).ToArray());
                    n = n.Replace("Dl ", "").Replace("Boss ", "Boss ");
                    return n + " Zombie";
            }
        }

        // ------------------------------------------------------------ progression, shutdown

        public PlayerProgress Progress(string steamId)
        {
            Player pl = Find(steamId)?.player;
            if (pl == null || pl.skills == null) return null;
            var p = new PlayerProgress { Experience = pl.skills.experience, Reputation = pl.skills.reputation };
            Skill[][] skills = pl.skills.skills;
            for (int s = 0; s < skills.Length && s < SkillNames.Length; s++)
                for (int k = 0; k < skills[s].Length && k < SkillNames[s].Length; k++)
                    p.Skills.Add(new SkillLevel
                    {
                        Speciality = SpecialityKeys[s],
                        Key = SkillNames[s][k].ToLowerInvariant(),
                        Name = SkillNames[s][k],
                        Level = skills[s][k].level,
                        Max = skills[s][k].max,
                    });
            return p;
        }

        public void Shutdown(int seconds, string reason)
        {
            if (string.IsNullOrEmpty(reason)) Provider.shutdown(seconds);
            else Provider.shutdown(seconds, reason);
        }
    }
}
