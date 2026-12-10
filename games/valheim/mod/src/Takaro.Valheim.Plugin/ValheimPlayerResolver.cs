using Takaro.Valheim.Core;

#if TAKARO_VALHEIM_PLUGIN
using BepInEx.Logging;

namespace Takaro.Valheim.Plugin;

public sealed class ValheimPlayerResolver
{
    private readonly ManualLogSource logger;
    private readonly KnownPlayerNames knownNames;

    public ValheimPlayerResolver(ManualLogSource logger, KnownPlayerNames knownNames)
    {
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.knownNames = knownNames ?? throw new ArgumentNullException(nameof(knownNames));
    }

    public bool TryGetKnownName(string gameId, out string name) => knownNames.TryGet(gameId, out name);

    public static string GameIdOf(ZNet.PlayerInfo player) =>
        FirstNonEmpty(player.m_userInfo.m_id.ToString(), player.m_characterID.ToString());

    public TakaroPlayer ToTakaroPlayer(ZNet.PlayerInfo player)
    {
        var playerId = GameIdOf(player);
        var takaroPlayer = PlayerMapper.ToTakaroPlayer(new ValheimPlayer(
            FirstNonEmpty(player.m_name, player.m_userInfo.m_serverAssignedDisplayName, player.m_userInfo.m_displayName, playerId),
            playerId,
            null,
            null,
            ReadPing(PeerOf(player)))) with
        {
            Character = ReadCharacter(player.m_characterID, player.m_name)
        };

        logger.LogDebug($"Takaro Valheim player mapped: name={takaroPlayer.Name}, gameId={takaroPlayer.GameId}, platformId={takaroPlayer.PlatformId ?? "<none>"}.");
        try
        {
            knownNames.Observe(takaroPlayer.GameId, takaroPlayer.Name);
        }
        catch (Exception exception)
        {
            logger.LogWarning($"Takaro Valheim could not store the known name of {takaroPlayer.GameId}: {exception.Message}");
        }

        return takaroPlayer;
    }

    public TakaroPlayer ToTakaroPlayer(ZNetPeer peer)
    {
        var hostName = peer.m_socket?.GetHostName();
        hostName = FirstNonEmpty(hostName, peer.m_uid.ToString());
        var platformId = hostName.Contains('_') ? hostName : $"Steam_{hostName}";
        return PlayerMapper.ToTakaroPlayer(new ValheimPlayer(
            FirstNonEmpty(peer.m_playerName, platformId),
            platformId,
            null,
            null,
            ReadPing(peer))) with
        {
            Character = ReadCharacter(peer.m_characterID, peer.m_playerName)
        };
    }

    private static ZNetPeer? PeerOf(ZNet.PlayerInfo player)
    {
        var network = ZNet.instance;
        return network is null || player.m_characterID.IsNone() ? null : network.GetPeer(player.m_characterID.UserID);
    }

    /// <summary>
    /// The round-trip time the transport measures for this peer, in milliseconds;
    /// null when the socket has no measurement.
    /// </summary>
    private static int? ReadPing(ZNetPeer? peer)
    {
        try
        {
            if (peer?.m_socket is not { } socket)
            {
                return null;
            }

            if (socket is ZSteamSocket)
            {
                return SteamServerPing.TryRead(socket);
            }

            socket.GetConnectionQuality(out _, out _, out var ping, out _, out _);
            return PlayerMapper.ToPing(ping);
        }
        catch
        {
            return null;
        }
    }

    private static TakaroCharacter? ReadCharacter(ZDOID characterZdoId, string? fallbackName)
    {
        var zdo = characterZdoId.IsNone() ? null : ZDOMan.instance?.GetZDO(characterZdoId);
        return zdo is null
            ? null
            : PlayerMapper.ToCharacter(
                zdo.GetLong(ZDOVars.s_playerID, 0L),
                zdo.GetString(ZDOVars.s_playerName, string.Empty),
                fallbackName ?? string.Empty);
    }

    public bool TryResolvePlayer(
        string identifier,
        out ZNet.PlayerInfo playerInfo,
        out ZNetPeer? peer,
        out TakaroPlayer? player)
    {
        if (TryFindPlayerInfo(identifier, out playerInfo, out var playerInfoAmbiguous))
        {
            player = ToTakaroPlayer(playerInfo);
            peer = TryFindPeer(playerInfo, player, out var resolvedPeer) ? resolvedPeer : null;
            return true;
        }

        if (playerInfoAmbiguous)
        {
            playerInfo = default;
            peer = null;
            player = null;
            return false;
        }

        var peerCandidates = GetPeerCandidates()
            .Where(candidate => candidate.IsReady)
            .ToArray();
        var peerFound = PlayerMapper.TryFindUnique(
            peerCandidates.Select(candidate => candidate.Player),
            identifier,
            out player,
            out var peerAmbiguous);
        if (peerFound && !peerAmbiguous && player is not null)
        {
            playerInfo = default;
            var resolvedPeerPlayer = player;
            peer = peerCandidates
                .First(candidate => ReferenceEquals(candidate.Player, resolvedPeerPlayer))
                .Source;
            return true;
        }

        playerInfo = default;
        peer = null;
        player = null;
        return false;
    }

    /// <summary>Maps an authenticated network peer to its Takaro player.</summary>
    public bool TryResolvePeerPlayer(ZNetPeer peer, out TakaroPlayer? player)
    {
        if (peer is null || !peer.IsReady())
        {
            player = null;
            return false;
        }

        player = TryFindPlayerInfoForPeer(peer, out var playerInfo)
            ? ToTakaroPlayer(playerInfo)
            : ToTakaroPlayer(peer);
        return true;
    }

    public bool TryResolveConnectedPeer(
        long sender,
        out ZNetPeer? peer,
        out TakaroPlayer? player)
    {
        if (PeerResolutionPolicy.TryResolveReadySender(
                GetPeerCandidates(),
                sender,
                out var resolved)
            && resolved is not null
            && TryFindPlayerInfoForPeer(resolved.Source, out var playerInfo))
        {
            peer = resolved.Source;
            player = ToTakaroPlayer(playerInfo);
            return true;
        }

        peer = null;
        player = null;
        return false;
    }

    private bool TryFindPlayerInfoForPeer(
        ZNetPeer peer,
        out ZNet.PlayerInfo playerInfo)
    {
        var matches = (ZNet.instance?.GetPlayerList() ?? [])
            .Select(candidate => new
            {
                Source = candidate,
                Player = ToTakaroPlayer(candidate)
            })
            .Where(candidate =>
                TryFindPeer(candidate.Source, candidate.Player, out var resolvedPeer)
                && ReferenceEquals(resolvedPeer, peer))
            .Take(2)
            .ToArray();
        if (matches.Length != 1)
        {
            playerInfo = default;
            return false;
        }

        playerInfo = matches[0].Source;
        return true;
    }

    private bool TryFindPlayerInfo(
        string identifier,
        out ZNet.PlayerInfo player,
        out bool ambiguous)
    {
        var candidates = (ZNet.instance?.GetPlayerList() ?? [])
            .Select(candidate => new
            {
                Source = candidate,
                Player = ToTakaroPlayer(candidate)
            })
            .ToArray();
        if (!PlayerMapper.TryFindUnique(
                candidates.Select(candidate => candidate.Player),
                identifier,
                out var resolvedPlayer,
                out ambiguous)
            || resolvedPlayer is null)
        {
            player = default;
            return false;
        }

        player = candidates
            .First(candidate => ReferenceEquals(candidate.Player, resolvedPlayer))
            .Source;
        return true;
    }

    private bool TryFindPeer(ZNet.PlayerInfo playerInfo, TakaroPlayer player, out ZNetPeer peer)
    {
        var characterId = playerInfo.m_characterID.IsNone()
            ? null
            : playerInfo.m_characterID.ToString();
        var stableIdentifiers = new[]
        {
            playerInfo.m_userInfo.m_id.m_userID,
            playerInfo.m_userInfo.m_id.ToString(),
            player.GameId,
            player.PlatformId,
            player.SteamId
        };
        var names = new[]
        {
            playerInfo.m_name,
            playerInfo.m_userInfo.m_serverAssignedDisplayName,
            playerInfo.m_userInfo.m_displayName,
            player.Name
        };
        if (PeerResolutionPolicy.TryAssociate(
                GetPeerCandidates(),
                characterId,
                stableIdentifiers,
                names,
                out var resolved,
                out _)
            && resolved is not null)
        {
            peer = resolved.Source;
            return true;
        }

        peer = null!;
        return false;
    }

    private PeerResolutionCandidate<ZNetPeer>[] GetPeerCandidates() =>
        (ZNet.instance?.GetPeers() ?? [])
            .Select(candidate => new PeerResolutionCandidate<ZNetPeer>(
                candidate,
                candidate.m_uid,
                candidate.IsReady(),
                candidate.m_characterID.IsNone() ? null : candidate.m_characterID.ToString(),
                candidate.m_socket?.GetHostName(),
                ToTakaroPlayer(candidate)))
            .ToArray();

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "unknown";

}
#else
namespace Takaro.Valheim.Plugin;
#endif
