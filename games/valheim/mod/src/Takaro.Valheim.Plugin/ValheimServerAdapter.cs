using Takaro.Valheim.Core;

#if TAKARO_VALHEIM_PLUGIN
using BepInEx.Logging;
using UnityEngine;

namespace Takaro.Valheim.Plugin;

public sealed class ValheimServerAdapter : IValheimTakaroAdapter, IValheimPositionSnapshotAdapter
{
    private readonly ManualLogSource logger;
    private readonly ConsoleCommandPolicy commandPolicy;
    private readonly Action requestShutdown;
    private readonly ValheimPlayerResolver playerResolver;
    private readonly CompanionInventoryCache companionInventory;
    private readonly CompanionProgressionCache companionProgression;
    private readonly string chatSenderName;
    private readonly PlayerPositionCache playerPositions = new(TimeSpan.FromSeconds(30));
    private readonly Dictionary<string, HashSet<string>> banAliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> banNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly WorldMapService worldMap;
    private readonly BanTerms banTerms;

    public ValheimServerAdapter(
        ManualLogSource logger,
        ConnectorConfig config,
        Action requestShutdown,
        ValheimPlayerResolver playerResolver,
        CompanionInventoryCache companionInventory,
        CompanionProgressionCache companionProgression,
        WorldMapService worldMap,
        BanTerms banTerms)
    {
        this.banTerms = banTerms ?? throw new ArgumentNullException(nameof(banTerms));
        this.logger = logger;
        this.worldMap = worldMap ?? throw new ArgumentNullException(nameof(worldMap));
        commandPolicy = new ConsoleCommandPolicy(config.CommandAllowlistExact, config.CommandAllowlistPrefixes);
        this.requestShutdown = requestShutdown;
        this.playerResolver = playerResolver ?? throw new ArgumentNullException(nameof(playerResolver));
        this.companionInventory = companionInventory ?? throw new ArgumentNullException(nameof(companionInventory));
        this.companionProgression = companionProgression ?? throw new ArgumentNullException(nameof(companionProgression));
        chatSenderName = config.ChatSenderName;
    }

    private static readonly TimeSpan MainLoopStallLimit = TimeSpan.FromSeconds(8);
    private static volatile string? notReadyReason = "Valheim server networking has not started yet.";
    private static long lastMainLoopTicks = DateTime.UtcNow.Ticks;

    /// <summary>
    /// Called from the plugin's Update every frame: publishes readiness. Not throttled, so a
    /// reachability check right after the game logs that its world is loaded already sees it.
    /// </summary>
    public static void RefreshReadiness()
    {
        Interlocked.Exchange(ref lastMainLoopTicks, DateTime.UtcNow.Ticks);
        notReadyReason = ZNet.instance is null || !ZNet.instance.IsServer()
            ? "Valheim server networking has not started yet."
            : ZoneSystem.instance is null || !ZoneSystem.instance.LocationsGenerated
                ? "Valheim world is still loading; players cannot join yet."
                : null;
    }

    public static bool WorldReady => notReadyReason is null;

    // Answered off the main thread from the readiness the game loop last published.
    public Task<TakaroActionResult> TestReachabilityAsync(CancellationToken cancellationToken = default)
    {
        var stalledFor = DateTime.UtcNow - new DateTime(Interlocked.Read(ref lastMainLoopTicks), DateTimeKind.Utc);
        var reason = stalledFor > MainLoopStallLimit
            ? $"Valheim server main loop has not run for {stalledFor.TotalSeconds:0} s."
            : notReadyReason;
        return Task.FromResult(reason is null
            ? TakaroActionResult.Ok(new { connectable = true })
            : TakaroActionResult.Ok(new { connectable = false, reason }));
    }

    public Task<TakaroActionResult> GetPlayersAsync(CancellationToken cancellationToken = default)
    {
        var network = ZNet.instance;
        playerPositions.SwitchWorld(network);
        if (network is null)
        {
            return Task.FromResult(RuntimeArrayActionPolicy.FromSource<TakaroPlayer>(
                sourceAvailable: false,
                values: null,
                sourceName: "Valheim networking"));
        }

        var players = network.GetPlayerList().Select(playerResolver.ToTakaroPlayer).ToArray();
        companionProgression.ObservePlayerList(players);

        logger.LogInfo($"Takaro Valheim getPlayers returned {players.Length} player(s).");
        return Task.FromResult(RuntimeArrayActionPolicy.FromSource(
            sourceAvailable: true,
            values: players,
            sourceName: "Valheim player list"));
    }

    public async Task<TakaroActionResult> GetPlayerAsync(string identifier, CancellationToken cancellationToken = default)
    {
        var playersResult = await GetPlayersAsync(cancellationToken);
        return RuntimePlayerActionPolicy.Find(playersResult, identifier);
    }

    // Runs on the Unity thread every few seconds, so it reads only the player list and each
    // owning peer's reference position: no name mapping, ping reads or ZDO lookups.
    public IReadOnlyList<PlayerPositionSample>? CaptureOnlinePositions()
    {
        var network = ZNet.instance;
        if (network is null || !network.IsServer())
        {
            return null;
        }

        var players = network.GetPlayerList();
        if (players.Count > 1000)
        {
            return null;
        }

        var snapshot = new List<PlayerPositionSample>(players.Count);
        var gameIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var info in players)
        {
            var gameId = ValheimPlayerResolver.GameIdOf(info);
            var peer = info.m_characterID.IsNone() ? null : network.GetPeer(info.m_characterID.UserID);
            if (!gameIds.Add(gameId)
                || !TryResolveServerKnownPosition(info, peer, out var where)
                || !IsFinite(where.x) || !IsFinite(where.y) || !IsFinite(where.z))
            {
                return null;
            }

            snapshot.Add(new PlayerPositionSample(gameId, new TakaroPosition(where.x, where.y, where.z, "valheim")));
        }

        return snapshot;
    }

    public Task<TakaroActionResult> GetPlayerLocationAsync(string identifier, CancellationToken cancellationToken = default)
    {
        var currentNetwork = ZNet.instance;
        playerPositions.SwitchWorld(currentNetwork);
        if (currentNetwork is null)
        {
            return Task.FromResult(TakaroActionResult.Error(
                "runtime_unavailable",
                "Valheim networking is not available yet."));
        }

        var now = DateTimeOffset.UtcNow;
        if (playerResolver.TryResolvePlayer(identifier, out var playerInfo, out var peer, out var player))
        {
            if (TryResolveServerKnownPosition(playerInfo, peer, out var position) && player is not null)
            {
                var observed = new TakaroPosition(position.x, position.y, position.z, "valheim");
                if (playerPositions.RememberIfCurrentWorld(currentNetwork, player, observed, now))
                {
                    return Task.FromResult(TakaroActionResult.Ok(observed));
                }
            }

            if (playerPositions.TryGetForCurrentWorld(currentNetwork, identifier, now, out var recent))
            {
                return Task.FromResult(TakaroActionResult.Ok(recent));
            }

            logger.LogInfo($"Takaro Valheim getPlayerLocation has no real server-observed position for '{identifier}'.");
            return Task.FromResult(TakaroActionResult.Error(
                "player_position_unavailable",
                $"Valheim does not expose a real server-observed position for player '{identifier}'."));
        }

        if (playerPositions.TryGetForCurrentWorld(currentNetwork, identifier, now, out var lastKnown))
        {
            logger.LogInfo($"Takaro Valheim getPlayerLocation returned a fresh server-observed last-known position for offline player '{identifier}'.");
            return Task.FromResult(TakaroActionResult.Ok(lastKnown));
        }

        return Task.FromResult(TakaroActionResult.Error(
            "player_not_found",
            $"Valheim player '{identifier}' is not online and has no fresh server-observed position."));
    }

    // A Valheim player's inventory lives in the client's character profile; the dedicated
    // server only sees equipped items' visuals. The only source is the optional inventory
    // companion's client-reported snapshot. Without a fresh one the answer is an error
    // (server_only_unsupported), never a made-up empty list.
    public Task<TakaroActionResult> GetPlayerInventoryAsync(string identifier, CancellationToken cancellationToken = default)
    {
        playerResolver.TryResolvePlayer(identifier, out _, out _, out var player);
        var result = CompanionInventoryActionPolicy.FromResolvedPlayer(player, companionInventory, DateTimeOffset.UtcNow);
        if (result.Success && result.Payload is IEnumerable<TakaroInventoryItem> items)
        {
            var named = items
                .Select(item => item with { Name = DisplayName(item.Name, item.Code) })
                .ToArray();
            logger.LogInfo($"Takaro Valheim getPlayerInventory returned {named.Length} client-reported stack(s) for '{identifier}' from the inventory companion.");
            return Task.FromResult(TakaroActionResult.Ok(named));
        }

        return Task.FromResult(result);
    }

    // Skills live in the character file on the client and no skill value reaches the server, so
    // the only source is the optional client mod. A player without it reads as a known player
    // with no tracks, which leaves what Takaro stored untouched.
    public Task<TakaroActionResult> GetPlayerProgressionAsync(string identifier, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Ok(companionProgression.Read(identifier)));

    public Task<TakaroActionResult> GiveItemAsync(string identifier, string itemCode, int amount, string? quality, CancellationToken cancellationToken = default)
    {
        var amountValidation = GiveItemPolicy.PlanStacks(amount, maxStackSize: 0);
        if (!amountValidation.Success)
        {
            return Task.FromResult(TakaroActionResult.Error(
                amountValidation.ErrorCode!,
                amountValidation.ErrorMessage!));
        }

        if (ZRoutedRpc.instance is null)
        {
            return Task.FromResult(TakaroActionResult.Error("rpc_unavailable", "Valheim routed RPC is not available yet."));
        }

        if (!playerResolver.TryResolvePlayer(identifier, out var playerInfo, out var peer, out var player) || peer is null || player is null)
        {
            return Task.FromResult(TakaroActionResult.Error("player_not_found", $"Valheim player '{identifier}' is not online."));
        }

        if (!TryResolveServerKnownPosition(playerInfo, peer, out var position))
        {
            return Task.FromResult(TakaroActionResult.Error(
                "position_unavailable",
                $"Valheim has no server-known position for player '{identifier}'."));
        }

        if (!TryFindItemDropPrefab(itemCode, out var prefab, out var itemDrop))
        {
            return Task.FromResult(TakaroActionResult.Error("item_not_found", $"Valheim item '{itemCode}' was not found."));
        }

        if (!TryResolveQuality(quality, itemDrop, out var qualityLevel, out var qualityError))
        {
            return Task.FromResult(TakaroActionResult.Error("invalid_quality", qualityError!));
        }

        var maxStack = itemDrop.m_itemData.m_shared?.m_maxStackSize ?? 0;
        var stackPlan = GiveItemPolicy.PlanStacks(amount, maxStack);
        if (!stackPlan.Success)
        {
            return Task.FromResult(TakaroActionResult.Error(
                stackPlan.ErrorCode!,
                stackPlan.ErrorMessage!));
        }

        var itemDisplayName = DisplayName(itemDrop.m_itemData.m_shared?.m_name, prefab.name);

        var dropCount = 0;
        foreach (var stack in stackPlan.Stacks)
        {
            var offset = new Vector3((dropCount % 3) - 1, 1.25f, dropCount / 3);
            DropItemStack(prefab, itemDrop, stack, qualityLevel, position + offset);
            dropCount++;
        }

        SendHudMessage(peer, $"{amount}x {itemDisplayName} dropped at your feet.");

        logger.LogInfo($"Takaro Valheim dropped {amount}x {prefab.name} for {player.Name} ({player.GameId}) at x={position.x}, y={position.y}, z={position.z}.");
        return Task.FromResult(TakaroActionResult.Ok(new
        {
            dropped = true,
            delivery = "world-drop",
            stacks = dropCount,
            player,
            item = new { code = prefab.name, name = itemDisplayName, amount, quality = qualityLevel.ToString() },
            position = new TakaroPosition(position.x, position.y, position.z, "valheim")
        }));
    }

    public Task<TakaroActionResult> SendMessageAsync(string message, string? recipientIdentifier, string? senderNameOverride, CancellationToken cancellationToken = default)
    {
        if (ZRoutedRpc.instance is null || ZNet.instance is null)
        {
            return Task.FromResult(TakaroActionResult.Error("rpc_unavailable", "Valheim routed RPC is not available yet."));
        }

        var text = message?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return Task.FromResult(TakaroActionResult.Error("invalid_message", "Valheim chat messages cannot be empty."));
        }

        if (!TakaroChatParticipant.Active)
        {
            return Task.FromResult(TakaroActionResult.Error(
                "chat_participant_unavailable",
                "The Takaro chat participant is not active on this Valheim build, so server chat cannot be shown."));
        }

        var sender = string.IsNullOrWhiteSpace(senderNameOverride) ? chatSenderName : senderNameOverride!.Trim();
        TakaroChatParticipant.EnsureName(sender);

        if (!string.IsNullOrWhiteSpace(recipientIdentifier))
        {
            if (!playerResolver.TryResolvePlayer(recipientIdentifier!, out _, out var peer, out var recipient) || peer is null || recipient is null || !peer.IsReady())
            {
                return Task.FromResult(TakaroActionResult.Error("player_not_found", $"Valheim player '{recipientIdentifier}' is not online."));
            }

            TakaroChatParticipant.Send(peer, text);
            logger.LogInfo($"Takaro Valheim server chat sent as '{sender}' to {recipient.Name} ({recipient.GameId}).");
            return Task.FromResult(TakaroActionResult.Ok(new { sent = true, recipients = 1 }));
        }

        var sent = 0;
        foreach (var peer in ZNet.instance.GetPeers())
        {
            if (peer.IsReady())
            {
                TakaroChatParticipant.Send(peer, text);
                sent++;
            }
        }

        logger.LogInfo($"Takaro Valheim server chat sent as '{sender}' to {sent} player(s).");
        return Task.FromResult(TakaroActionResult.Ok(new { sent = true, recipients = sent }));
    }

    public Task<TakaroActionResult> ExecuteConsoleCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        logger.LogInfo($"Takaro command requested: {command}");
        ValheimServerEventBridge.EmitLog("info", $"Takaro command requested: {command}");
        if (!commandPolicy.IsAllowed(command))
        {
            logger.LogWarning($"Takaro Valheim blocked non-allowlisted console command: {command}");
            ValheimServerEventBridge.EmitLog("warning", $"Blocked non-allowlisted console command: {command}");
            return Task.FromResult(TakaroActionResult.Ok(new { success = false, rawResult = "command_not_allowed: Console command is not allowlisted." }));
        }

        if (Console.instance is not null)
        {
            Console.instance.TryRunCommand(command, silentFail: false, skipAllowedCheck: true);
        }
        else if (ZNet.instance is not null)
        {
            ZNet.instance.RemoteCommand(command);
        }
        else
        {
            return Task.FromResult(TakaroActionResult.Error("console_unavailable", "Valheim console command dispatcher is not available yet."));
        }

        logger.LogInfo($"Takaro Valheim executed allowlisted console command: {command}");
        ValheimServerEventBridge.EmitLog("info", $"Executed allowlisted console command: {command}");
        return Task.FromResult(TakaroActionResult.Ok(new { success = true, rawResult = $"Executed allowlisted Valheim console command: {command}" }));
    }

    public Task<TakaroActionResult> ListItemsAsync(CancellationToken cancellationToken = default)
    {
        var scene = ZNetScene.instance;
        if (scene?.m_prefabs is null)
        {
            return Task.FromResult(RuntimeArrayActionPolicy.FromSource<object>(
                sourceAvailable: false,
                values: null,
                sourceName: "Valheim item prefab registry"));
        }

        var items = scene.m_prefabs
            .Select(prefab => new { Prefab = prefab, ItemDrop = prefab.GetComponent<ItemDrop>() })
            .Where(entry => entry.ItemDrop != null && IsPlayerItem(entry.ItemDrop))
            .Select(entry => new
            {
                code = entry.Prefab.name,
                name = DisplayName(entry.ItemDrop.m_itemData.m_shared.m_name, entry.Prefab.name),
                amount = 1,
                quality = "1"
            })
            .GroupBy(item => item.code)
            .Select(group => group.First())
            .OrderBy(item => item.code)
            .ToArray();

        logger.LogInfo($"Takaro Valheim listItems returned {items.Length} item prefab(s); creature-only gear without an inventory icon left out.");
        return Task.FromResult(RuntimeArrayActionPolicy.FromSource(true, items, "Valheim item prefab registry"));
    }

    /// <summary>
    /// True for items a player can hold. Creature attacks and creature-only gear (Abomination_attack1,
    /// draugr_sword, Charred_Helmet, NPC hair) are item prefabs too, but have no inventory icon; no
    /// recipe makes them and nothing drops them.
    /// </summary>
    private static bool IsPlayerItem(ItemDrop itemDrop) =>
        itemDrop.m_itemData?.m_shared?.m_icons is { Length: > 0 } icons && icons.Any(icon => icon != null);

    public Task<TakaroActionResult> ListEntitiesAsync(CancellationToken cancellationToken = default)
    {
        var scene = ZNetScene.instance;
        if (scene?.m_prefabs is null)
        {
            return Task.FromResult(RuntimeArrayActionPolicy.FromSource<object>(
                sourceAvailable: false,
                values: null,
                sourceName: "Valheim entity prefab registry"));
        }

        var entities = scene.m_prefabs
            .Select(prefab => new { Prefab = prefab, Character = prefab.GetComponent<Character>() })
            .Where(entry => entry.Character != null && entry.Prefab.GetComponent<Player>() == null)
            .Select(entry => new
            {
                code = entry.Prefab.name,
                name = DisplayName(entry.Character.m_name, entry.Prefab.name)
            })
            .GroupBy(entity => entity.code)
            .Select(group => group.First())
            .OrderBy(entity => entity.code)
            .ToArray();

        logger.LogInfo($"Takaro Valheim listEntities returned {entities.Length} character prefab(s).");
        return Task.FromResult(RuntimeArrayActionPolicy.FromSource(true, entities, "Valheim entity prefab registry"));
    }

    public Task<TakaroActionResult> ListLocationsAsync(CancellationToken cancellationToken = default)
    {
        var zoneSystem = ZoneSystem.instance;
        // Until generation finishes the list is partial; [] would read as a world without places.
        if (zoneSystem is null || !zoneSystem.LocationsGenerated)
        {
            return Task.FromResult(RuntimeArrayActionPolicy.FromSource<object>(
                sourceAvailable: false,
                values: null,
                sourceName: "Valheim zone system"));
        }

        var locations = NotableLocations.Select(zoneSystem.GetLocationList()
            .Select(instance => new ValheimLocationInstance(
                instance.m_location.m_prefabName,
                instance.m_position.x,
                instance.m_position.y,
                instance.m_position.z)));

        logger.LogInfo($"Takaro Valheim listLocations returned {locations.Length} notable location(s): "
            + string.Join(", ", locations.GroupBy(location => location.Name).Select(group => $"{group.Key} x{group.Count()}")) + ".");
        return Task.FromResult(RuntimeArrayActionPolicy.FromSource(true, locations, "Valheim location registry"));
    }

    // Both run off the main thread (see TakaroRequestDispatcher) and read only the published
    // raster that ValheimWorldMap rendered from the world generator.
    public Task<TakaroActionResult> GetMapInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(worldMap.GetMapInfo());

    public Task<TakaroActionResult> GetMapTileAsync(int x, int y, int z, CancellationToken cancellationToken = default) =>
        Task.FromResult(worldMap.GetMapTile(x, y, z));

    public Task<TakaroActionResult> TeleportPlayerAsync(string identifier, TakaroPosition position, CancellationToken cancellationToken = default)
    {
        if (ZRoutedRpc.instance is null)
        {
            return Task.FromResult(TakaroActionResult.Error("rpc_unavailable", "Valheim routed RPC is not available yet."));
        }

        if (!playerResolver.TryResolvePlayer(identifier, out _, out var peer, out var player) || peer is null || player is null)
        {
            return Task.FromResult(TakaroActionResult.Error("player_not_found", $"Valheim player '{identifier}' is not online."));
        }

        if (peer.m_characterID.IsNone())
        {
            return Task.FromResult(TakaroActionResult.Error(
                "character_unavailable",
                $"Valheim player '{identifier}' has no server-known character id."));
        }

        var target = new Vector3((float)position.X, (float)position.Y, (float)position.Z);
        ZRoutedRpc.instance.InvokeRoutedRPC(
            peer.m_uid,
            peer.m_characterID,
            "RPC_TeleportTo",
            target,
            Quaternion.identity,
            true);
        logger.LogInfo($"Takaro Valheim routed base-game teleportPlayer to {player.Name} ({player.GameId}): x={position.X}, y={position.Y}, z={position.Z}.");
        return Task.FromResult(TakaroActionResult.Ok(new { queued = true, player, position }));
    }

    public Task<TakaroActionResult> KickPlayerAsync(string identifier, string? reason, CancellationToken cancellationToken = default)
    {
        var znet = ZNet.instance;
        if (znet is null)
        {
            return Task.FromResult(TakaroActionResult.Error("znet_unavailable", "Valheim networking is not available yet."));
        }

        if (!playerResolver.TryResolvePlayer(identifier, out _, out var peer, out var player) || player is null)
        {
            return Task.FromResult(TakaroActionResult.Error("player_not_found", $"Valheim player '{identifier}' is not online."));
        }

        if (peer is not null)
        {
            peer.m_rpc?.Invoke("Kicked");
        }
        else
        {
            znet.Kick(player.GameId);
        }

        logger.LogInfo($"Takaro Valheim kicked {player.Name} ({player.GameId}). Reason: {reason ?? "<none>"}.");
        return Task.FromResult(TakaroActionResult.Ok());
    }

    public Task<TakaroActionResult> BanPlayerAsync(string identifier, string? reason, DateTimeOffset? expiresAt, CancellationToken cancellationToken = default)
    {
        var znet = ZNet.instance;
        if (znet is null)
        {
            return Task.FromResult(TakaroActionResult.Error("znet_unavailable", "Valheim networking is not available yet."));
        }

        playerResolver.TryResolvePlayer(identifier, out _, out var peer, out var player);
        var primaryIdentifier = FirstNonEmpty(player?.GameId, identifier);
        var displayName = ModerationFactory.PickPlayerName(
            primaryIdentifier,
            player?.Name,
            peer?.m_playerName,
            playerResolver.TryGetKnownName(primaryIdentifier, out var knownName) ? knownName : null);

        // The terms first: a ban whose end could not be stored would never be lifted.
        if (!TryRecordBanTerms(primaryIdentifier, reason, expiresAt, out var failure))
        {
            return Task.FromResult(failure!);
        }

        znet.Ban(primaryIdentifier);
        RememberBanAliases(primaryIdentifier, displayName, identifier, player, peer);

        if (peer is not null)
        {
            peer.m_rpc?.Invoke("Kicked");
        }

        logger.LogInfo(
            $"Takaro Valheim banned {displayName ?? "<unknown name>"} ({primaryIdentifier}) until {(expiresAt is { } end ? end.ToString("O") : "lifted")}. Reason: {reason ?? "<none>"}.");
        return Task.FromResult(TakaroActionResult.Ok());
    }

    public Task<TakaroActionResult> UnbanPlayerAsync(string identifier, CancellationToken cancellationToken = default)
    {
        var znet = ZNet.instance;
        if (znet is null)
        {
            return Task.FromResult(TakaroActionResult.Error("znet_unavailable", "Valheim networking is not available yet."));
        }

        var candidates = znet.Banned
            .Where(ban => BanMatchesIdentifier(ban, identifier))
            .Append(identifier)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!TryForgetBanTerms(candidates, out var failure))
        {
            return Task.FromResult(failure!);
        }

        foreach (var candidate in candidates)
        {
            znet.Unban(candidate);
            banAliases.Remove(candidate);
            banNames.Remove(candidate);
        }

        logger.LogInfo($"Takaro Valheim unban requested for '{identifier}', removed {candidates.Length} matching alias(es).");
        return Task.FromResult(TakaroActionResult.Ok());
    }

    public Task<TakaroActionResult> ListBansAsync(CancellationToken cancellationToken = default)
    {
        var network = ZNet.instance;
        if (network?.Banned is null)
        {
            return Task.FromResult(RuntimeArrayActionPolicy.FromSource<object>(
                sourceAvailable: false,
                values: null,
                sourceName: "Valheim ban registry"));
        }

        // Without the stored terms every timed ban would read as permanent.
        try
        {
            banTerms.RequireReadable();
        }
        catch (Exception exception)
        {
            return Task.FromResult(TakaroActionResult.Error(ProtocolErrorCodes.GameError, exception.Message));
        }

        var bans = network.Banned
            .Select(ban =>
            {
                var term = banTerms.TryGet(ban, out var stored) ? stored : null;
                return new ValheimBan(
                    GameId: ban,
                    Name: ModerationFactory.PickPlayerName(
                        ban,
                        banNames.TryGetValue(ban, out var banName) ? banName : null,
                        playerResolver.TryGetKnownName(ban, out var knownName) ? knownName : null) ?? string.Empty,
                    Reason: term?.Reason,
                    ExpiresAt: term?.ExpiresAt);
            })
            .ToArray();
        var entries = ModerationFactory.CreateBanEntries(bans);

        logger.LogInfo(
            $"Takaro Valheim listBans returned {entries.Length} of {bans.Length} ban entry/entries; "
            + $"{bans.Length - entries.Length} without a known player name left out.");
        return Task.FromResult(RuntimeArrayActionPolicy.FromSource(
            true,
            entries,
            "Valheim ban registry"));
    }

    public Task<TakaroActionResult> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        requestShutdown();
        return Task.FromResult(TakaroActionResult.Ok());
    }

    private static void SendHudMessage(ZNetPeer peer, string message) =>
        ZRoutedRpc.instance.InvokeRoutedRPC(
            peer.m_uid,
            "ShowMessage",
            (int)MessageHud.MessageType.TopLeft,
            $"Takaro: {message}");

    /// <summary>
    /// Lifts bans whose time is up. Valheim's ban list has no expiry, so the connector ends a timed
    /// ban itself. Runs on the main thread from the plugin's Update; cheap when nothing is due.
    /// </summary>
    private string? lastExpiryProblem;

    public void LiftExpiredBans(DateTimeOffset now)
    {
        var znet = ZNet.instance;
        if (znet?.Banned is null)
        {
            return;
        }

        try
        {
            banTerms.RequireReadable();
            var banned = znet.Banned.ToArray();
            banTerms.Retain(banned);
            foreach (var due in banTerms.Due(now))
            {
                var matches = banned
                    .Where(ban => string.Equals(PlayerMapper.ToCanonicalPlatformUserId(ban), due, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                foreach (var ban in matches)
                {
                    znet.Unban(ban);
                    banAliases.Remove(ban);
                    banNames.Remove(ban);
                }

                banTerms.Forget(new[] { due });
                logger.LogInfo($"Takaro Valheim lifted the expired ban of {due}.");
            }
        }
        catch (Exception exception)
        {
            // Runs every few seconds: say it once per problem, not on every sweep.
            if (exception.Message != lastExpiryProblem)
            {
                lastExpiryProblem = exception.Message;
                logger.LogWarning($"Takaro Valheim could not lift expired bans: {exception.Message}");
            }

            return;
        }

        lastExpiryProblem = null;
    }

    private bool TryRecordBanTerms(string gameId, string? reason, DateTimeOffset? expiresAt, out TakaroActionResult? failure)
    {
        try
        {
            banTerms.Record(gameId, reason, expiresAt);
            failure = null;
            return true;
        }
        catch (Exception exception)
        {
            logger.LogWarning($"Takaro Valheim did not ban {gameId}: its ban terms could not be stored: {exception.Message}");
            failure = TakaroActionResult.Error(ProtocolErrorCodes.GameError, $"The ban could not be stored: {exception.Message}");
            return false;
        }
    }

    private bool TryForgetBanTerms(IEnumerable<string> gameIds, out TakaroActionResult? failure)
    {
        try
        {
            banTerms.Forget(gameIds);
            failure = null;
            return true;
        }
        catch (Exception exception)
        {
            logger.LogWarning($"Takaro Valheim did not unban: the stored ban terms could not be changed: {exception.Message}");
            failure = TakaroActionResult.Error(ProtocolErrorCodes.GameError, $"The unban could not be stored: {exception.Message}");
            return false;
        }
    }

    private void RememberBanAliases(string primaryIdentifier, string? displayName, string requestedIdentifier, TakaroPlayer? player, ZNetPeer? peer)
    {
        var aliases = new[]
            {
                primaryIdentifier,
                requestedIdentifier,
                displayName,
                player?.GameId,
                player?.Name,
                player?.SteamId,
                player?.PlatformId,
                peer?.m_playerName,
                peer?.m_socket.GetHostName()
            }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToArray();

        foreach (var alias in aliases)
        {
            if (!banAliases.TryGetValue(alias, out var values))
            {
                values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                banAliases[alias] = values;
            }

            foreach (var value in aliases)
            {
                values.Add(value);
            }
        }

        if (displayName is not null)
        {
            banNames[primaryIdentifier] = displayName;
        }
    }

    private bool BanMatchesIdentifier(string ban, string identifier)
    {
        if (Matches(ban, identifier)
            || Matches(PlayerMapper.ToCanonicalPlatformUserId(ban), PlayerMapper.ToCanonicalPlatformUserId(identifier)))
        {
            return true;
        }

        if (banAliases.TryGetValue(identifier, out var aliases) && aliases.Contains(ban))
        {
            return true;
        }

        if (banAliases.TryGetValue(ban, out var banAliasSet) && banAliasSet.Contains(identifier))
        {
            return true;
        }

        return false;
    }

    private static bool TryResolveServerKnownPosition(ZNet.PlayerInfo playerInfo, ZNetPeer? peer, out Vector3 position)
    {
        if (peer is not null && peer.IsReady() && peer.m_refPos != Vector3.zero)
        {
            position = peer.m_refPos;
            return true;
        }

        if (playerInfo.m_publicPosition)
        {
            position = playerInfo.m_position;
            return true;
        }

        position = Vector3.zero;
        return false;
    }

    private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    private static bool TryFindItemDropPrefab(string itemCode, out GameObject prefab, out ItemDrop itemDrop)
    {
        prefab = null!;
        itemDrop = null!;

        var scene = ZNetScene.instance;
        if (scene is null)
        {
            return false;
        }

        var candidates = new[]
            {
                scene.GetPrefab(itemCode),
                ObjectDB.instance?.GetItemPrefab(itemCode)
            }
            .Concat(scene.m_prefabs ?? [])
            .Where(candidate => candidate is not null)
            .Cast<GameObject>();

        foreach (var candidate in candidates)
        {
            if (candidate.TryGetComponent<ItemDrop>(out var candidateDrop)
                && ItemMatches(candidate, candidateDrop, itemCode))
            {
                prefab = candidate;
                itemDrop = candidateDrop;
                return true;
            }
        }

        return false;
    }

    private static bool ItemMatches(GameObject prefab, ItemDrop itemDrop, string itemCode)
    {
        var rawName = itemDrop.m_itemData.m_shared?.m_name;
        return Matches(prefab.name, itemCode)
            || Matches(DisplayName(rawName, prefab.name), itemCode)
            || Matches(rawName, itemCode)
            || Matches(rawName?.Trim().TrimStart('$'), itemCode);
    }

    private static bool TryResolveQuality(string? quality, ItemDrop itemDrop, out int qualityLevel, out string? error)
    {
        var maxQuality = itemDrop.m_itemData.m_shared?.m_maxQuality > 0
            ? itemDrop.m_itemData.m_shared.m_maxQuality
            : 1;
        if (string.IsNullOrWhiteSpace(quality))
        {
            qualityLevel = ClampQuality(itemDrop.m_itemData.m_quality, maxQuality);
            error = null;
            return true;
        }

        if (!int.TryParse(quality, out var parsed) || parsed <= 0)
        {
            qualityLevel = 1;
            error = $"Valheim item quality must be a positive integer, got '{quality}'.";
            return false;
        }

        qualityLevel = ClampQuality(parsed, maxQuality);
        error = null;
        return true;
    }

    private static int ClampQuality(int quality, int maxQuality) =>
        Math.Min(Math.Max(quality, 1), Math.Max(maxQuality, 1));

    private static void DropItemStack(
        GameObject prefab,
        ItemDrop itemDrop,
        int stack,
        int qualityLevel,
        Vector3 position)
    {
        var itemData = itemDrop.m_itemData.Clone();
        itemData.m_dropPrefab = prefab;
        itemData.m_quality = qualityLevel;
        itemData.m_stack = stack;
        ItemDrop.DropItem(itemData, stack, position, Quaternion.identity);
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "unknown";

    private static bool Matches(string? value, string? needle) =>
        !string.IsNullOrWhiteSpace(value)
        && !string.IsNullOrWhiteSpace(needle)
        && value!.Equals(needle, StringComparison.OrdinalIgnoreCase);

    private static string DisplayName(string? rawName, string fallback) =>
        ValheimLocalizer.Localize(rawName, fallback);
}
#else
namespace Takaro.Valheim.Plugin;

public sealed class ValheimServerAdapter : IValheimTakaroAdapter
{
    public Task<TakaroActionResult> TestReachabilityAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Ok(new { connectable = false }));

    public Task<TakaroActionResult> GetPlayersAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(RuntimeArrayActionPolicy.FromSource<TakaroPlayer>(false, null, "Valheim networking"));

    public Task<TakaroActionResult> GetPlayerAsync(string identifier, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error("runtime_unavailable", "Valheim networking is unavailable in reference-free scaffold mode."));

    public Task<TakaroActionResult> GetPlayerLocationAsync(string identifier, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error(
            "player_position_unavailable",
            "Reference-free scaffold has no server-owned player position."));

    public Task<TakaroActionResult> GetPlayerInventoryAsync(string identifier, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error(
            "player_component_unavailable",
            "Reference-free scaffold has no server-owned Player inventory component."));

    public Task<TakaroActionResult> GetPlayerProgressionAsync(string identifier, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Ok());

    public Task<TakaroActionResult> GiveItemAsync(string identifier, string itemCode, int amount, string? quality, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error("scaffold_mode", "Build with Valheim references to enable item giving."));

    public Task<TakaroActionResult> SendMessageAsync(string message, string? recipientIdentifier, string? senderNameOverride, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error("scaffold_mode", "Build with Valheim references to enable server messaging."));

    public Task<TakaroActionResult> ExecuteConsoleCommandAsync(string command, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error("scaffold_mode", "Build with Valheim references to enable console commands."));

    public Task<TakaroActionResult> ListItemsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(RuntimeArrayActionPolicy.FromSource<object>(false, null, "Valheim item prefab registry"));

    public Task<TakaroActionResult> ListEntitiesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(RuntimeArrayActionPolicy.FromSource<object>(false, null, "Valheim entity prefab registry"));

    public Task<TakaroActionResult> ListLocationsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(RuntimeArrayActionPolicy.FromSource<object>(false, null, "Valheim zone system"));

    public Task<TakaroActionResult> GetMapInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new WorldMapService().GetMapInfo());

    public Task<TakaroActionResult> GetMapTileAsync(int x, int y, int z, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error("scaffold_mode", "Build with Valheim references to render the world map."));

    public Task<TakaroActionResult> TeleportPlayerAsync(string identifier, TakaroPosition position, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error("scaffold_mode", "Build with Valheim references to enable teleport."));

    public Task<TakaroActionResult> KickPlayerAsync(string identifier, string? reason, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error("scaffold_mode", "Build with Valheim references to enable moderation."));

    public Task<TakaroActionResult> BanPlayerAsync(string identifier, string? reason, DateTimeOffset? expiresAt, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error("scaffold_mode", "Build with Valheim references to enable moderation."));

    public Task<TakaroActionResult> UnbanPlayerAsync(string identifier, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error("scaffold_mode", "Build with Valheim references to enable moderation."));

    public Task<TakaroActionResult> ListBansAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(RuntimeArrayActionPolicy.FromSource<object>(false, null, "Valheim ban registry"));

    public Task<TakaroActionResult> ShutdownAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(TakaroActionResult.Error("scaffold_mode", "Build with Valheim references to enable shutdown."));
}
#endif
