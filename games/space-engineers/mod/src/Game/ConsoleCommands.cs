using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TakaroSpaceEngineers.Protocol;

namespace TakaroSpaceEngineers.Game
{
    /// <summary>
    /// The commands behind executeConsoleCommand. The dedicated server has no command console of its own (its window
    /// only prints), so the connector brings these.
    /// </summary>
    public sealed class ConsoleCommands
    {
        sealed class Command
        {
            public string Usage, Help;
            public Func<string[], string, Task<string>> Run;
        }

        readonly Actions _actions;
        readonly IGame _game;
        readonly IMainThread _main;
        readonly SortedDictionary<string, Command> _all = new SortedDictionary<string, Command>(StringComparer.OrdinalIgnoreCase);

        public ConsoleCommands(Actions actions, IGame game, IMainThread main)
        {
            _actions = actions; _game = game; _main = main;
            Add("status", "", "world, players, simulation speed and uptime", async (w, rest) => await Status());
            Add("players", "", "online players with their ids", async (w, rest) => await Players());
            Add("say", "<text>", "send a chat message to everyone", async (w, rest) => { Need(rest.Length > 0, "say"); await _actions.Say(rest, null, null); return "sent"; });
            Add("save", "", "save the world", async (w, rest) => await _main.Run(() => _game.Save()) ? "saving the world" : throw new ActionFailure("a save is already running"));
            Add("bans", "", "banned players", async (w, rest) => await Bans());
            Add("kick", "<player> [reason]", "remove a player", async (w, rest) => { string id = await Player(w, "kick"); await _actions.Kick(id, After(rest, w[0])); return "kicked " + id; });
            Add("ban", "<player> [reason]", "ban a player permanently", async (w, rest) => { string id = await Player(w, "ban"); await _actions.Ban(id, After(rest, w[0]), null); return "banned " + id; });
            Add("unban", "<id>", "lift a ban", async (w, rest) => { Need(w.Length == 1, "unban"); return await _actions.Unban(w[0]) ? "unbanned " + w[0] : w[0] + " was not banned"; });
            Add("give", "<player> <item> [amount]", "give an item, for example: give Alex Component/SteelPlate 100", async (w, rest) => await Give(w));
            Add("teleport", "<player> <x> <y> <z>", "move a player", async (w, rest) =>
            {
                Need(w.Length == 4, "teleport");
                string id = await Player(w, "teleport");
                await _actions.Teleport(id, Number(w[1]), Number(w[2]), Number(w[3]));
                return "teleported " + id;
            });
            Add("credits", "<player> [+amount|-amount]", "show or change a player's Space Credits", async (w, rest) => await Credits(w));
        }

        void Add(string name, string usage, string help, Func<string[], string, Task<string>> run)
        {
            _all[name] = new Command { Usage = (name + " " + usage).Trim(), Help = help, Run = run };
        }

        public IEnumerable<string> Names { get { return _all.Keys.Concat(new[] { "help" }); } }

        /// <summary>The command's output; throws when it fails.</summary>
        public async Task<string> Run(string line, ICollection<string> allowed)
        {
            string[] words = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string rest = After(line, words[0]);
            if (words[0].Equals("help", StringComparison.OrdinalIgnoreCase))
                return string.Join("\n", _all.Where(c => allowed.Contains(c.Key)).Select(c => c.Value.Usage + " - " + c.Value.Help));
            if (!_all.TryGetValue(words[0], out Command cmd)) throw new ActionFailure("unknown command '" + words[0] + "', try help", ErrorCodes.NotFound);
            return await cmd.Run(words.Skip(1).ToArray(), rest);
        }

        static string After(string text, string word)
        {
            text = text.TrimStart();
            return text.Length <= word.Length ? "" : text.Substring(word.Length).Trim();
        }

        void Need(bool ok, string command) { if (!ok) throw new ArgsException("usage: " + _all[command].Usage); }

        static double Number(string s)
        {
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : throw new ArgsException("'" + s + "' is not a number");
        }

        /// <summary>The first word as an id, or as the exact name of one online player.</summary>
        async Task<string> Player(string[] w, string command)
        {
            Need(w.Length > 0, command);
            if (PlayerRegistry.IsGameId(w[0])) return w[0];
            List<PlayerRecord> hits = (await _actions.OnlinePlayers()).Where(p => string.Equals(p.Name, w[0], StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 1) return hits[0].GameId;
            throw new ActionFailure((hits.Count == 0 ? "no online player is called '" : "several online players are called '") + w[0] + "'; use the id from `players`", ErrorCodes.NotFound);
        }

        async Task<string> Status()
        {
            string why = await _main.Run(() => _game.NotReadyReason());
            if (why != null) throw new ActionFailure(why);
            ServerStatus s = await _main.Run(() => _game.Status());
            return string.Format(CultureInfo.InvariantCulture, "world: {0}\nversion: {1}\nplayers: {2}/{3}\nsimulation speed: {4:0.00}\nuptime: {5:0} min",
                s.WorldName, s.GameVersion, s.Players, s.MaxPlayers, s.SimSpeed, s.UptimeMinutes);
        }

        async Task<string> Players()
        {
            List<PlayerRecord> on = await _actions.OnlinePlayers();
            return on.Count == 0 ? "no players online" : string.Join("\n", on.Select(p => p.GameId + " " + p.Name + (p.PingMs > 0 ? " (" + p.PingMs + " ms)" : "")));
        }

        async Task<string> Bans()
        {
            JArray rows = await _actions.ListBans();
            return rows.Count == 0 ? "nobody is banned" : string.Join("\n", rows.Select(b =>
                (string)b["player"]["gameId"] + " " + (string)b["player"]["name"] + ", " + ((string)b["expiresAt"] == null ? "permanent" : "until " + (string)b["expiresAt"])
                + ((string)b["reason"] == null ? "" : ": " + (string)b["reason"])));
        }

        async Task<string> Give(string[] w)
        {
            Need(w.Length == 2 || w.Length == 3, "give");
            GiveResult r = await _actions.Give(await Player(w, "give"), w[1], w.Length == 3 ? Number(w[2]) : 1);
            return "gave " + r.Given + "x " + r.Name + (r.Dropped > 0 ? " (" + r.Dropped + " dropped at the player, inventory full)" : "");
        }

        async Task<string> Credits(string[] w)
        {
            Need(w.Length == 1 || w.Length == 2, "credits");
            string id = await Player(w, "credits");
            long delta = 0;
            if (w.Length == 2 && !long.TryParse(w[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out delta)) throw new ArgsException("'" + w[1] + "' is not a whole number");
            long? now = await _main.Run(() => _game.Credits(id, delta));
            if (now == null) throw new ActionFailure("the game has no account for " + id + " or the balance is too low");
            return id + " has " + now.Value.ToString(CultureInfo.InvariantCulture) + " Space Credits";
        }
    }
}
