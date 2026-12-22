using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using Takaro.Cs2.Core;

namespace Takaro.Cs2.Plugin;

public sealed class TakaroCs2Plugin : BasePlugin, IPluginConfig<Cs2TakaroConfig>
{
    private TakaroWebSocketRunner? runner;
    private Cs2ServerAdapter? adapter;
    private Cs2BanStore? bans;
    private Cs2PlayerStore? playerStore;
    private readonly Dictionary<string, TakaroPlayer> knownPlayers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, TakaroPlayer> knownBySlot = new();
    private readonly HashSet<string> connectedEmitted = new(StringComparer.OrdinalIgnoreCase);

    public override string ModuleName => "Takaro CS2 Bridge";
    public override string ModuleVersion => "0.2.0"; // x-release-please-version
    public override string ModuleAuthor => "Takaro community";

    public Cs2TakaroConfig Config { get; set; } = new();

    public void OnConfigParsed(Cs2TakaroConfig config)
    {
        Config = config;
    }

    public override void Load(bool hotReload)
    {
        var coreConfig = Config.ToCoreConfig(ModuleVersion);
        var errors = coreConfig.Validate();
        if (errors.Count > 0)
        {
            foreach (var error in errors)
            {
                Console.WriteLine($"[Takaro CS2] Config error: {error}");
            }

            return;
        }

        var dataDir = Path.GetFullPath(Path.Combine(ModuleDirectory, "..", "..", "data", "TakaroCs2"));
        try
        {
            bans = new Cs2BanStore(Path.Combine(dataDir, "bans.json"));
            playerStore = new Cs2PlayerStore(Path.Combine(dataDir, "players.json"));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Takaro CS2] Ban store cannot be loaded: {ex.Message}");
            return;
        }
        adapter = new Cs2ServerAdapter(coreConfig);
        adapter.SetMapAssets(new Cs2MapAssets(Path.Combine(dataDir, "maps"), message => Console.WriteLine($"[Takaro CS2] {message}")));
        adapter.SetBanStore(bans);
        adapter.SetPlayerStore(playerStore);
        adapter.SetGameVersion(ReadPatchVersion());
        runner = new TakaroWebSocketRunner(coreConfig, adapter, message => Console.WriteLine($"[Takaro CS2] {message}"));
        _ = runner.StartAsync();

        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        RegisterEventHandler<EventPlayerConnectFull>(OnPlayerConnectFull);
        RegisterEventHandler<EventPlayerSpawn>(OnPlayerSpawn);
        RegisterListener<Listeners.OnClientAuthorized>(OnClientAuthorized);
        RegisterEventHandler<EventPlayerDisconnect>(OnPlayerDisconnect);
        RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
        RegisterEventHandler<EventOtherDeath>(OnOtherDeath);
        AddCommandListener("say", OnCommandWhileLeaving);
        AddCommandListener("say_team", OnCommandWhileLeaving);
        AddCommandListener("jointeam", OnCommandWhileLeaving);
        AddCommandListener("say", OnSay, HookMode.Post);
        AddCommandListener("say_team", OnSayTeam, HookMode.Post);

        // A plugin loaded on a running map never sees its OnMapStart. World updates only run on a live map.
        CounterStrikeSharp.API.Server.NextWorldUpdate(() =>
        {
            var map = CounterStrikeSharp.API.Server.MapName;
            if (adapter is not null && adapter.CurrentMap != map) UseMap(map);
            AdoptOnlinePlayers();
        });

        _ = EmitAsync("log", EventFactory.Log("Takaro CS2 bridge loaded."));
    }

    public override void Unload(bool hotReload)
    {
        _ = EmitAsync("log", EventFactory.Log("Takaro CS2 bridge unloading."));
        runner?.Dispose();
        runner = null;
        adapter = null;
        knownPlayers.Clear();
        knownBySlot.Clear();
        connectedEmitted.Clear();
        bans = null;
        playerStore = null;
    }

    /// <summary>
    /// Players already in the game when the plugin loads send no connect event here. Takaro still has
    /// them online, so count them as connected, without a new join, to report their deaths and leave.
    /// </summary>
    private void AdoptOnlinePlayers()
    {
        foreach (var controller in CounterStrikeSharp.API.Utilities.GetPlayers())
        {
            if (controller.Connected != PlayerConnectedState.Connected) continue;
            RememberAuthenticatedPlayer(controller);
            if (knownBySlot.TryGetValue(controller.Slot, out var player)) connectedEmitted.Add(player.GameId);
        }
    }

    private void OnMapStart(string map)
    {
        Console.WriteLine($"[Takaro CS2] Map started: {map}.");
        UseMap(map);
    }

    private void UseMap(string map)
    {
        adapter?.SetCurrentMap(map, CounterStrikeSharp.API.Server.MaxPlayers);
        var active = runner;
        if (active is not null) _ = Task.Run(() => active.UpdateCapabilitiesAsync());
    }

    private static string? ReadPatchVersion()
    {
        try
        {
            var path = Path.Combine(CounterStrikeSharp.API.Server.GameDirectory, "csgo", "steam.inf");
            var line = File.ReadLines(path).FirstOrDefault(value => value.StartsWith("PatchVersion=", StringComparison.Ordinal));
            return line?["PatchVersion=".Length..].Trim();
        }
        catch (IOException)
        {
            return null;
        }
    }

    private HookResult OnPlayerConnectFull(EventPlayerConnectFull ev, GameEventInfo info)
    {
        RememberAuthenticatedPlayer(ev.Userid, emitConnected: true);
        return HookResult.Continue;
    }

    private HookResult OnPlayerSpawn(EventPlayerSpawn ev, GameEventInfo info)
    {
        if (ev.Userid is { } controller)
        {
            var slot = controller.Slot;
            CounterStrikeSharp.API.Server.NextWorldUpdate(() =>
                RememberAuthenticatedPlayer(CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(slot), emitConnected: true));
        }
        return HookResult.Continue;
    }

    private void OnClientAuthorized(int slot, CounterStrikeSharp.API.Modules.Entities.SteamID steamId) =>
        CounterStrikeSharp.API.Server.NextWorldUpdate(() =>
        {
            var controller = CounterStrikeSharp.API.Utilities.GetPlayerFromSlot(slot);
            // The slot may have been reused since the callback was queued.
            if (controller?.AuthorizedSteamID?.SteamId64 != steamId.SteamId64) return;
            // A banned player is told why once they are in the game and can read it.
            if (bans?.IsBanned(steamId.SteamId64.ToString()) == true) return;
            RememberAuthenticatedPlayer(controller);
        });

    private void RememberAuthenticatedPlayer(CCSPlayerController? controller, bool emitConnected = false)
    {
        var player = MapPlayer(controller);
        if (player is not null)
        {
            if (bans?.Find(player.GameId) is { } ban)
            {
                // Before the player is fully in the game they cannot see the reason yet.
                if (emitConnected && controller is not null) adapter?.Remove(controller, banned: true, ban.Reason);
                return;
            }
            if (!knownPlayers.ContainsKey(player.GameId))
            {
                Console.WriteLine($"[Takaro CS2] Authenticated player remembered: {player.GameId}.");
                knownPlayers[player.GameId] = player;
                playerStore?.Remember(player);
            }
            if (controller is not null) knownBySlot[controller.Slot] = player;
            // The player is connected once fully in game, even while still choosing a team.
            if (emitConnected && connectedEmitted.Add(player.GameId))
            {
                adapter?.RememberPosition(player, controller);
                _ = EmitAsync("player-connected", EventFactory.PlayerConnected(player));
            }
        }
    }

    private HookResult OnPlayerDisconnect(EventPlayerDisconnect ev, GameEventInfo info)
    {
        var player = MapPlayer(ev.Userid) ?? (ev.Userid is not null && knownBySlot.TryGetValue(ev.Userid.Slot, out var known) ? known : null);
        if (player is not null)
        {
            adapter?.RememberPosition(player, ev.Userid);
            // Keep the name the player left with: an offline ban is listed under it.
            if (knownPlayers.Remove(player.GameId, out var joined) && joined.Name != player.Name && player.Name != player.GameId)
                playerStore?.Remember(player);
            if (connectedEmitted.Remove(player.GameId))
                _ = EmitAsync("player-disconnected", EventFactory.PlayerDisconnected(player, ev.Reason.ToString()));
        }
        if (ev.Userid is not null) knownBySlot.Remove(ev.Userid.Slot);

        return HookResult.Continue;
    }

    private HookResult OnPlayerDeath(EventPlayerDeath ev, GameEventInfo info)
    {
        var victim = MapPlayer(ev.Userid);
        if (victim is null)
        {
            return HookResult.Continue;
        }

        // CS2 kills the pawn of a player who leaves; that is not a death in the game.
        if (ev.Userid?.Connected != PlayerConnectedState.Connected || !connectedEmitted.Contains(victim.GameId))
        {
            return HookResult.Continue;
        }

        var attacker = MapPlayer(ev.Attacker);
        if (attacker?.GameId == victim.GameId)
        {
            attacker = null;
        }

        var origin = ev.Userid?.PlayerPawn.Value?.AbsOrigin;
        var position = origin is null ? null : new TakaroPosition(origin.X, origin.Y, origin.Z);
        var weapon = string.IsNullOrWhiteSpace(ev.Weapon) ? ev.Weapon : Cs2WeaponNames.Display(ev.Weapon);
        var headshot = ev.Headshot;
        // A leaving player's pawn can die just before the disconnect event, so decide one update later.
        CounterStrikeSharp.API.Server.NextWorldUpdate(() =>
        {
            if (connectedEmitted.Contains(victim.GameId))
                _ = EmitAsync("player-death", EventFactory.PlayerDeath(victim, attacker, weapon, headshot, position));
        });
        return HookResult.Continue;
    }

    private HookResult OnOtherDeath(EventOtherDeath ev, GameEventInfo info)
    {
        var attacker = MapPlayer(CounterStrikeSharp.API.Utilities.GetPlayerFromUserid(ev.Attacker));
        if (attacker is null || string.IsNullOrWhiteSpace(ev.Othertype) || string.IsNullOrWhiteSpace(ev.Weapon)) return HookResult.Continue;
        var entity = ev.Othertype.Trim().ToLowerInvariant() switch
        {
            "chicken" or "npc_chicken" => "Chicken",
            "hostage" or "npc_hostage" => "Hostage",
            _ => System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(ev.Othertype.Replace('_', ' '))
        };
        var weaponCode = ev.Weapon.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase) ? ev.Weapon : $"weapon_{ev.Weapon}";
        var weapon = Cs2ItemCatalog.Name(weaponCode);
        _ = EmitAsync("entity-killed", EventFactory.EntityKilled(attacker, entity, weapon));
        return HookResult.Continue;
    }

    // A player who is about to be removed cannot chat or join a team in the meantime.
    private HookResult OnCommandWhileLeaving(CCSPlayerController? player, CommandInfo commandInfo) =>
        player is not null && adapter?.IsLeaving(player) == true ? HookResult.Handled : HookResult.Continue;

    private HookResult OnSay(CCSPlayerController? player, CommandInfo commandInfo) =>
        OnChat(player, commandInfo, teamOnly: false);

    private HookResult OnSayTeam(CCSPlayerController? player, CommandInfo commandInfo) =>
        OnChat(player, commandInfo, teamOnly: true);

    private HookResult OnChat(CCSPlayerController? controller, CommandInfo commandInfo, bool teamOnly)
    {
        var player = MapPlayer(controller);
        var message = commandInfo.ArgString.Trim().Trim('"');
        Console.WriteLine($"[Takaro CS2] Chat hook: authenticated={player is not null}, teamOnly={teamOnly}.");
        if (player is not null && !string.IsNullOrWhiteSpace(message))
        {
            _ = EmitAsync("chat-message", EventFactory.ChatMessage(player, message, teamOnly));
        }
        else if (controller is null && !string.IsNullOrWhiteSpace(message))
        {
            _ = EmitAsync("chat-message", EventFactory.ServerChat(message));
        }

        return HookResult.Continue;
    }

    private TakaroPlayer? MapPlayer(CCSPlayerController? controller)
    {
        var player = Cs2ServerAdapter.ToCs2Player(controller);
        if (player is null || (!Config.IncludeBots && player.IsBot))
        {
            return null;
        }

        return PlayerMapper.ToTakaroPlayer(player);
    }

    private Task EmitAsync(string eventType, object data)
    {
        Console.WriteLine($"[Takaro CS2] Event queued: {eventType}.");
        return runner?.SendGameEventAsync(eventType, data) ?? Task.CompletedTask;
    }
}
