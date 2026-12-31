using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Takaro;
using Takaro.Config;
using Takaro.Services;
using Takaro.WebSocket;

public static partial class ContractHarness
{
    private static int _assertions;

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 3)
                throw new ArgumentException(
                    "Expected the Generic Connector fixture path, the legacy parity fixture path "
                        + "and the 7d2d project directory"
                );

            JObject fixture = JObject.Parse(File.ReadAllText(args[0]));
            JObject legacy = JObject.Parse(File.ReadAllText(args[1]));
            string projectDir = args[2];
            ConfigureFixtureGameProfile(fixture);
            AssertBanExpiryConversion();
            AssertBanExpiryKeepsTheSentInstant();
            AssertLedgerResetForgetsTheOldAccount();
            AssertConsoleCommandOutcomeClassification();
            AssertResponseSerialization(fixture);
            AssertStableEventPayloads();
            AssertLegacyIdentityFieldsOnTheWire();
            AssertDisconnectedLocationReadWindow();
            AssertServerMessageEchoGuard();
            AssertWorldDtoSerialization(fixture);
            AssertPlayerProximateItemDelivery();
            AssertGiveItemProductionValidationAndCardinality();
            AssertLegacyParityIdentities(legacy);
            AssertLegacyParityBans(legacy);
            AssertLegacyParityGiveQuality(legacy);
            AssertLegacyParityEntityKilled(legacy);
            AssertLegacyParityChatChannels(legacy);
            AssertPushedPositions();
            AssertProductionNotFoundReadSemantics();
            AssertBuildTargetMatching();
            AssertWrongBuildInventoryFailsLoudly();
            AssertNestedArgumentParsing();
            AssertRouterParsingAndCardinality(fixture);
            AssertControlFramesDoNotEnterRequestDispatch();
            AssertProtocolErrorsAreBoundedAndSafe();
            AssertIdentifyRejectionIsDetected();
            AssertIdentifyPayload(fixture);
            AssertManifestMatchesAnsweredActions(fixture);
            AssertIdentifyResponsesAreParsed(fixture);
            AssertV1EventFraming(fixture);
            AssertLedgerAcknowledgesByStream();
            AssertV1ErrorResponses(fixture);
            AssertListLocationsMatchesLocationDto();
            AssertMissingLocalisationIsNotShown();
            AssertOutboundLedgerReplaysUnconfirmedEvents();
            AssertPositionSnapshotsStayCurrentAcrossReconnects();
            AssertPositionReceiptTimeout();
            AssertPositionReceiptScopedToSocket();
            AssertPositionBatchesWaitForAcknowledgement();
            AssertBanCaptureKeepsOneRecordPerPlayer();
            AssertUnbanLiftsTheEntriesTheMirrorReports();
            AssertBanCaptureMergesBothStores();
            AssertBanCaptureSendsOnlyRealNames();
            AssertBanCaptureDropsWhiteSpaceNames();
            AssertGameIdMustBeAnEosId();
            AssertGiveItemQualityOnlyForItemsWithQuality();
            AssertConnectDeadline();
            AssertAbandonedSocketCannotTouchTheSession();
            AssertIdentifyAnswerSetsTheNegotiatedVersion();
            AssertRefusedIdentifyIsNeverConfirmed();
            AssertAcknowledgementsAreRoutedByVersion();
            AssertUnconfirmedEventsReplayOnTheNextSocket();
            AssertCorrelatedMalformedRequestsTerminate();
            AssertRawRequestsAreNotLogged();
            AssertMapCatalog();
            AssertMapRouting();
            AssertMapFrameV1();
            AssertMapCapabilityDeclaration();
            AssertMapTileV1Routing();
            AssertConfigFiles();
            AssertShippedGameProfile(fixture, projectDir);
            AssertGameProfileLimits(fixture);
            AssertGetGameIcon(fixture, projectDir);
            RunFamilies();
            Console.WriteLine("Contract harness passed: " + _assertions + " assertions");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    // Takaro's PlayerService.resolveRef matches existing profiles on steamId,
    // epicOnlineServicesId, xboxLiveId and platformId, and never derives steamId from
    // platformId. Profiles from Takaro's built-in 7D2D integration have no platformId,
    // so every player object on the wire must carry steamId or xboxLiveId or Takaro
    // duplicates the player. Takaro keeps one epicOnlineServicesId per player and the
    // game's EOS id is per game, so it is sent only for a player with neither.
    private static void AssertLegacyIdentityFieldsOnTheWire()
    {
        ClientInfo steamClient = new ClientInfo
        {
            CrossplatformId = new PlatformUserIdentifierAbs
            {
                CombinedString = "EOS_000213691caa4c17ab8134415efd0889",
            },
            PlatformId = new PlatformUserIdentifierAbs
            {
                CombinedString = "Steam_76561198000000001",
            },
            playerName = "Steam Player",
            ip = "192.0.2.30",
            ping = 12,
        };
        foreach (
            KeyValuePair<string, Takaro.TakaroPlayer> shape in new Dictionary<
                string,
                Takaro.TakaroPlayer
            >
            {
                {
                    "connected player",
                    Takaro.Shared.TransformClientInfoToTakaroPlayer(steamClient)
                },
                {
                    "event identity",
                    Takaro.Shared.TransformClientInfoToTakaroPlayerIdentity(steamClient)
                },
                {
                    "mirror record",
                    Takaro.Shared.TransformPlayerRecordToTakaroPlayer(
                        Takaro.Shared.BuildPlayerRecord(steamClient)
                    )
                },
                {
                    "ban player",
                    Takaro
                        .Shared.TransformBanRecordToTakaroBan(
                            new Takaro.Persistence.BanRecord
                            {
                                GameId = "000213691caa4c17ab8134415efd0889",
                                Name = "Steam Player",
                                SteamId = "76561198000000001",
                                EpicOnlineServicesId = "000213691caa4c17ab8134415efd0889",
                                Reason = "fixture",
                            }
                        )
                        .Player
                },
            }
        )
        {
            JObject json = JObject.Parse(JsonConvert.SerializeObject(shape.Value));
            Equal(
                "000213691caa4c17ab8134415efd0889",
                (string)json["gameId"],
                shape.Key + " gameId stays the EOS id"
            );
            Equal("76561198000000001", (string)json["steamId"], shape.Key + " carries steamId");
            True(
                json["epicOnlineServicesId"] == null,
                shape.Key + " leaves the per-game EOS id out for a Steam player"
            );
            Equal(
                "steam:76561198000000001",
                (string)json["platformId"],
                shape.Key + " keeps platformId"
            );
            True(json["xboxLiveId"] == null, shape.Key + " omits an unknown xboxLiveId");
        }

        JObject xbox = JObject.Parse(
            JsonConvert.SerializeObject(
                Takaro.Shared.TransformClientInfoToTakaroPlayer(
                    new ClientInfo
                    {
                        CrossplatformId = new PlatformUserIdentifierAbs
                        {
                            CombinedString = "EOS_fixture-xbox-eos",
                        },
                        PlatformId = new PlatformUserIdentifierAbs
                        {
                            CombinedString = "XBL_2535400000000001",
                        },
                        playerName = "Xbox Player",
                    }
                )
            )
        );
        Equal("2535400000000001", (string)xbox["xboxLiveId"], "Xbox player carries xboxLiveId");
        True(xbox["epicOnlineServicesId"] == null, "Xbox player leaves the per-game EOS id out");
        Equal("xbox:2535400000000001", (string)xbox["platformId"], "Xbox player platformId");
        True(xbox["steamId"] == null, "Xbox player omits steamId");

        JObject eosOnly = JObject.Parse(
            JsonConvert.SerializeObject(
                Takaro.Shared.TransformClientInfoToTakaroPlayerIdentity(
                    new ClientInfo
                    {
                        CrossplatformId = new PlatformUserIdentifierAbs
                        {
                            CombinedString = "EOS_fixture-eos-only",
                        },
                        PlatformId = new PlatformUserIdentifierAbs { CombinedString = "" },
                        playerName = "EOS Player",
                    }
                )
            )
        );
        Equal(
            "fixture-eos-only",
            (string)eosOnly["epicOnlineServicesId"],
            "EOS-only player carries epicOnlineServicesId"
        );
        Equal("eos:fixture-eos-only", (string)eosOnly["platformId"], "EOS-only platformId");
        True(
            eosOnly["steamId"] == null && eosOnly["xboxLiveId"] == null,
            "EOS-only player sends no empty steamId or xboxLiveId"
        );

        WebSocketTransport.Instance.TerminalMessages.Clear();
        GameEventPublisher.SendPlayerDisconnected(
            Takaro.Shared.TransformClientInfoToTakaroPlayerIdentity(steamClient)
        );
        AssertPublishedEvent("player-disconnected", out JObject disconnectedData);
        Equal(
            "76561198000000001",
            (string)disconnectedData["player"]["steamId"],
            "player-disconnected frame carries steamId"
        );
        True(
            disconnectedData["player"]["epicOnlineServicesId"] == null,
            "player-disconnected frame leaves the per-game EOS id out"
        );
    }

    private static void AssertDisconnectedLocationReadWindow()
    {
        DateTime now = DateTime.Parse("2026-07-24T10:24:12Z").ToUniversalTime();

        True(
            PlayerLocationReadWindow.IsReadable(true, DateTime.MinValue, now),
            "online player location is readable"
        );
        True(
            PlayerLocationReadWindow.IsReadable(false, now.AddSeconds(-1), now),
            "recent disconnect location remains readable for Takaro enrichment"
        );
        True(
            PlayerLocationReadWindow.IsReadable(false, now.AddMinutes(-10), now),
            "disconnect location remains readable at the grace boundary"
        );
        True(
            !PlayerLocationReadWindow.IsReadable(false, now.AddMinutes(-10).AddSeconds(-1), now),
            "stale offline player location is not exposed"
        );

        TimeZoneInfo utcPlusTwo = TimeZoneInfo.CreateCustomTimeZone(
            "fixture-utc-plus-two",
            TimeSpan.FromHours(2),
            "Fixture UTC+2",
            "Fixture UTC+2"
        );
        DateTime localWallTime = DateTime.SpecifyKind(
            now.AddHours(2).AddSeconds(-1),
            DateTimeKind.Unspecified
        );
        True(
            PlayerLocationReadWindow.IsReadable(false, localWallTime, now, utcPlusTwo),
            "LiteDB local wall time is normalized before disconnect age comparison"
        );
    }

    private static void AssertServerMessageEchoGuard()
    {
        var guard = new ServerMessageEchoGuard();
        DateTimeOffset now = DateTimeOffset.Parse("2026-07-24T09:20:25Z");
        const string outbound = "{\"msg\":\"TESTING native log\",\"timestamp\":\"fixture\"}";
        string nativeEcho = "Chat (from '-non-player-', entity id '-1', to 'Global'): " + outbound;

        guard.Record(outbound, now);
        True(
            guard.ShouldSuppress(nativeEcho, now.AddSeconds(1)),
            "recent Takaro server-message echo is suppressed"
        );
        True(
            !guard.ShouldSuppress(nativeEcho, now.AddSeconds(1)),
            "server-message echo suppression is consumed exactly once"
        );

        guard.Record("ordinary announcement", now);
        True(
            !guard.ShouldSuppress(
                "Chat (from 'Fixture Player', entity id '7', to 'Global'): ordinary announcement",
                now.AddSeconds(1)
            ),
            "player chat with matching text is not suppressed"
        );

        guard.Record("ordinary announcement", now);
        True(
            !guard.ShouldSuppress(
                "Chat (from '-non-player-', entity id '-1', to 'Global'): prefix: ordinary announcement",
                now.AddSeconds(1)
            ),
            "non-player suffix collision is not suppressed"
        );
        True(
            guard.ShouldSuppress(
                "Chat (from '-non-player-', entity id '-1', to 'Global'): ordinary announcement",
                now.AddSeconds(1)
            ),
            "suffix collision does not consume the exact global echo"
        );

        guard.Record("private announcement", now);
        True(
            !guard.ShouldSuppress(
                "Chat (from '-non-player-', entity id '-1', to 'Whisper'): private announcement",
                now.AddSeconds(1)
            ),
            "non-global server chat is not suppressed"
        );
        True(
            !guard.ShouldSuppress(
                "Chat (from '-non-player-', entity id '-1', to 'Global'): ordinary announcement",
                now.AddSeconds(31)
            ),
            "expired server-message echoes are not suppressed"
        );

        for (int index = 0; index < ServerMessageEchoGuard.MaxEntries + 1; index++)
            guard.Record("message-" + index, now);
        True(
            !guard.ShouldSuppress(
                "Chat (from '-non-player-', entity id '-1', to 'Global'): message-0",
                now.AddSeconds(1)
            ),
            "server-message echo guard stays bounded"
        );
        True(
            guard.ShouldSuppress(
                "Chat (from '-non-player-', entity id '-1', to 'Global'): message-128",
                now.AddSeconds(1)
            ),
            "server-message echo guard retains the newest bounded entry"
        );
    }

    private static void AssertStableEventPayloads()
    {
        var client = new ClientInfo
        {
            CrossplatformId = new PlatformUserIdentifierAbs
            {
                CombinedString = "EOS_fixture-event-player",
            },
            PlatformId = new PlatformUserIdentifierAbs
            {
                CombinedString = "Steam_fixture-event-platform",
            },
            playerName = "Fixture Event Player",
            ip = "192.0.2.25",
            ping = 73,
        };
        Takaro.TakaroPlayer identity = Takaro.Shared.TransformClientInfoToTakaroPlayerIdentity(
            client
        );
        JObject identityJson = JObject.Parse(JsonConvert.SerializeObject(identity));
        Equal("fixture-event-player", (string)identityJson["gameId"], "identity gameId");
        Equal("Fixture Event Player", (string)identityJson["name"], "identity name");
        Equal(
            "steam:fixture-event-platform",
            (string)identityJson["platformId"],
            "identity platformId"
        );
        True(identityJson["ip"] == null, "identity snapshot omits teardown IP");
        True(identityJson["ping"] == null, "identity snapshot omits teardown ping");

        WebSocketTransport.Instance.TerminalMessages.Clear();
        GameEventPublisher.SendPlayerDisconnected(identity);
        AssertPublishedEvent("player-disconnected", out JObject disconnectedData);
        TokenEqual(identityJson, disconnectedData["player"], "disconnect uses stable identity");

        WebSocketTransport.Instance.TerminalMessages.Clear();
        GameEventPublisher.SendPlayerDeath(
            identity,
            null,
            new UnityEngine.Vector3(10.5f, 20.25f, 30.75f)
        );
        AssertPublishedEvent("player-death", out JObject deathData);
        TokenEqual(identityJson, deathData["player"], "death uses stable identity");
        True(deathData["attacker"] == null, "death omits missing attacker");
        Equal(10.5f, (float)deathData["position"]["x"], "death position x");
        Equal(20.25f, (float)deathData["position"]["y"], "death position y");
        Equal(30.75f, (float)deathData["position"]["z"], "death position z");

        WebSocketTransport.Instance.TerminalMessages.Clear();
        GameEventPublisher.SendEntityKilled(identity, "animalRabbit", null);
        AssertPublishedEvent("entity-killed", out JObject killedData);
        TokenEqual(identityJson, killedData["player"], "entity kill uses stable identity");
        Equal(
            "animalRabbit",
            (string)killedData["entity"],
            "entity kill carries the internal class name"
        );
        Equal("unknown", (string)killedData["weapon"], "entity kill weapon fallback");

        WebSocketTransport.Instance.TerminalMessages.Clear();
        GameEventPublisher.SendEntityKilled(identity, null, "Steel Club");
        AssertPublishedEvent("entity-killed", out JObject unnamedKill);
        Equal("unknown", (string)unnamedKill["entity"], "entity kill name fallback");
        Equal("Steel Club", (string)unnamedKill["weapon"], "entity kill weapon name");
    }

    private static void AssertIdentifyRejectionIsDetected()
    {
        // Verbatim shape of Takaro's reply to a stale registration token.
        string rejected =
            "{\"type\":\"identifyResponse\",\"payload\":{\"error\":{\"name\":\"BadRequestError\","
            + "\"message\":\"Invalid registrationToken provided\",\"http\":400}},\"requestId\":\"r1\"}";
        True(
            ProtocolDiagnostics.TryGetIdentifyRejection(rejected, out string reason),
            "identify error is a rejection"
        );
        Equal("Invalid registrationToken provided", reason, "identify rejection reason");

        string accepted =
            "{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs-1\"},\"requestId\":\"r2\"}";
        True(
            !ProtocolDiagnostics.TryGetIdentifyRejection(accepted, out _),
            "identify with gameServerId is accepted"
        );
        True(
            !ProtocolDiagnostics.TryGetIdentifyRejection(
                "{\"type\":\"identifyResponse\",\"payload\":{\"error\":null}}",
                out _
            ),
            "null error is not a rejection"
        );
        True(
            !ProtocolDiagnostics.TryGetIdentifyRejection(
                "{\"type\":\"pong\",\"payload\":{\"error\":{\"message\":\"x\"}}}",
                out _
            ),
            "only identifyResponse can reject identify"
        );
        True(
            !ProtocolDiagnostics.TryGetIdentifyRejection("not json", out _),
            "malformed frame is not a rejection"
        );
        True(
            ProtocolDiagnostics.TryGetIdentifyRejection(
                "{\"type\":\"identifyResponse\",\"payload\":{\"error\":\"plain text reason\"}}",
                out string plain
            )
                && plain == "plain text reason",
            "string error is a rejection with its text"
        );
    }

    private static JObject ProtocolV1(JObject fixture)
    {
        return (JObject)fixture["protocolV1"];
    }

    private static JObject SerializeFrame(object message)
    {
        return JObject.Parse(JsonConvert.SerializeObject(message));
    }

    private static JObject WithSortedCapabilities(JObject identify)
    {
        JObject copy = (JObject)identify.DeepClone();
        var sorted = new JArray(
            ((JArray)copy["payload"]["capabilities"]).OrderBy(c => (string)c["name"])
        );
        copy["payload"]["capabilities"] = sorted;
        return copy;
    }

    private static void AssertIdentifyPayload(JObject fixture)
    {
        JObject v1 = ProtocolV1(fixture);
        JObject patterns = (JObject)v1["patterns"];
        JObject frame = SerializeFrame(
            WebSocketMessage.CreateIdentify("fixture-registration-token", "fixture-identity-token")
        );

        TokenEqual(
            WithSortedCapabilities((JObject)v1["identify"]),
            WithSortedCapabilities(frame),
            "identify frame matches the fixture"
        );
        Equal("identify", (string)frame["type"], "identify frame type");

        JObject payload = (JObject)frame["payload"];
        var keys = payload.Properties().Select(p => p.Name).OrderBy(n => n).ToArray();
        Equal(
            "capabilities,connector,game,identityToken,protocolVersions,registrationToken",
            string.Join(",", keys),
            "identify payload carries exactly the contract keys"
        );
        TokenEqual(
            new JArray(0, 1),
            payload["protocolVersions"],
            "identify offers protocol 0 and 1"
        );
        string game = (string)payload["game"];
        Equal("7d2d", game, "identify sends the game identifier");
        True(
            Regex.IsMatch(game, (string)patterns["game"])
                && game.Length <= (int)patterns["gameMaxLength"],
            "game identifier satisfies Takaro's pattern"
        );

        var capabilities = (JArray)payload["capabilities"];
        True(
            capabilities.Count <= (int)patterns["capabilityManifestMaxEntries"],
            "manifest is within Takaro's entry limit"
        );
        var names = new HashSet<string>();
        foreach (JObject capability in capabilities)
        {
            string name = (string)capability["name"];
            True(
                Regex.IsMatch(name, (string)patterns["capabilityName"])
                    && name.Length <= (int)patterns["capabilityNameMaxLength"],
                "capability name " + name + " satisfies Takaro's pattern"
            );
            True(names.Add(name), "capability " + name + " is declared once");
            if (
                name != "migration.native"
                && name != GameProfile.Capability
                && name != ProtocolHandshake.ProgressionCapability
                && name != "events.player-positions"
            )
                True(capability["parameters"] == null, name + " declares no parameters");
        }

        JObject migration = (JObject)
            capabilities.Single(c => (string)c["name"] == "migration.native");
        TokenEqual(
            JObject.Parse("{\"from\":\"7d2d\"}"),
            migration["parameters"],
            "migration.native names the 7d2d source and nothing else"
        );
        True(!names.Contains("map"), "map is not declared");
        True(names.Contains("locations.list"), "locations.list is declared");

        var declaredEvents = names
            .Where(n => n.StartsWith("events."))
            .Select(n => n.Substring("events.".Length))
            .OrderBy(n => n);
        Equal(
            string.Join(",", ((JArray)v1["eventTypes"]).Select(t => (string)t).OrderBy(n => n)),
            string.Join(",", declaredEvents),
            "manifest declares exactly the events the mod emits"
        );
    }

    // A header-only PNG: enough for the declaration, which never decodes the image.
    private static byte[] FixtureIcon()
    {
        var png = new List<byte> { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13 };
        var chunk = new List<byte>(Encoding.ASCII.GetBytes("IHDR"));
        chunk.AddRange(new byte[] { 0, 0, 1, 0, 0, 0, 1, 0, 8, 2, 0, 0, 0 });
        png.AddRange(chunk);
        png.AddRange(BigEndian(Crc32(chunk.ToArray())));
        return png.ToArray();
    }

    private static void ConfigureFixtureGameProfile(JObject fixture)
    {
        JObject profile = (JObject)ProtocolV1(fixture)["gameProfile"];
        GameProfile.Configure(
            (string)profile["connectorVersion"],
            (string)profile["gameVersion"],
            FixtureIcon()
        );
    }

    private static JObject IdentifyPayload()
    {
        return (JObject)
            SerializeFrame(WebSocketMessage.CreateIdentify("registration", "identity"))["payload"];
    }

    private static JObject ProfileParameters(JObject identifyPayload)
    {
        return (JObject)
            ((JArray)identifyPayload["capabilities"]).Single(c =>
                (string)c["name"] == GameProfile.Capability
            )["parameters"];
    }

    // The shipped sources: the version release-please stamps into ModInfo.xml is the one
    // the connector reports, and the committed icon is one Takaro accepts.
    private static void AssertShippedGameProfile(JObject fixture, string projectDir)
    {
        JObject limits = (JObject)ProtocolV1(fixture)["gameProfile"];
        string releaseVersion = File.ReadAllText(Path.Combine(projectDir, "version.txt")).Trim();
        string modInfoVersion = GameProfile.ReadModInfoVersion(
            File.ReadAllText(Path.Combine(projectDir, "mod", "ModInfo.xml"))
        );
        Equal(releaseVersion, modInfoVersion, "ModInfo.xml carries the release version");
        True(GameProfile.IsStrictSemver(releaseVersion), "the release version is strict semver");

        byte[] icon = File.ReadAllBytes(Path.Combine(projectDir, "assets", "icon-256.png"));
        True(icon.Length <= (int)limits["iconMaxBytes"], "the icon is at most 128 KiB");
        True(GameProfile.IsServableIcon(icon), "the icon is a 256 x 256 PNG");
        AssertWellFormedPng(icon);

        GameProfile.Configure(modInfoVersion, "V 3.3.0 (b18)", icon);
        JObject payload = IdentifyPayload();
        TokenEqual(
            new JObject
            {
                ["name"] = (string)limits["connectorName"],
                ["version"] = releaseVersion,
            },
            payload["connector"],
            "identify reports takaro-7d2d at the release version"
        );
        JObject parameters = ProfileParameters(payload);
        Equal((string)limits["displayName"], (string)parameters["name"], "profile name");
        Equal("V 3.3.0 (b18)", (string)parameters["version"], "profile game build");
        Equal(icon.Length, (int)parameters["icon"]["size"], "icon size is the shipped byte count");
        string sha;
        using (var hash = System.Security.Cryptography.SHA256.Create())
            sha = string.Concat(hash.ComputeHash(icon).Select(b => b.ToString("x2")));
        Equal(
            sha.Substring(0, 12),
            (string)parameters["icon"]["revision"],
            "icon revision is the first 12 hex characters of the shipped icon's sha256"
        );
        ConfigureFixtureGameProfile(fixture);
    }

    private static void AssertWellFormedPng(byte[] png)
    {
        int offset = 8;
        bool sawData = false;
        string last = null;
        while (offset + 12 <= png.Length)
        {
            int length = ReadBigEndian(png, offset);
            True(length >= 0 && offset + 12 + length <= png.Length, "PNG chunk fits the file");
            string type = Encoding.ASCII.GetString(png, offset + 4, 4);
            byte[] body = png.Skip(offset + 4).Take(4 + length).ToArray();
            Equal(
                ReadBigEndian(png, offset + 8 + length),
                ReadBigEndian(BigEndian(Crc32(body)), 0),
                "PNG chunk " + type + " CRC"
            );
            sawData |= type == "IDAT";
            last = type;
            offset += 12 + length;
        }
        True(sawData, "PNG carries image data");
        Equal("IEND", last, "PNG ends with IEND");
        Equal(png.Length, offset, "PNG has no trailing bytes");
    }

    private static void AssertGameProfileLimits(JObject fixture)
    {
        JObject limits = (JObject)ProtocolV1(fixture)["gameProfile"];
        byte[] icon = FixtureIcon();

        foreach (string version in new[] { "1.4.0", "2.0.0-beta.1", "0.8.1+abc1234", "10.20.30" })
            True(GameProfile.IsStrictSemver(version), version + " is strict semver");
        foreach (
            string version in new[] { null, "", "1.4", "v1.4.0", "01.4.0", "1.4.0-", "1.4.0 " }
        )
            True(!GameProfile.IsStrictSemver(version), "'" + version + "' is not strict semver");
        True(
            !GameProfile.IsStrictSemver("1.0.0-" + new string('a', 60)),
            "a version over 64 characters is refused"
        );

        GameProfile.Configure("0.5", "V 3.3.0 (b18)", icon);
        True(
            IdentifyPayload()["connector"] == null,
            "a non-semver mod version leaves the connector identity out"
        );

        Equal(
            "V 3.3.0 (b18)",
            GameProfile.NormalizeGameVersion("  V 3.3.0 (b18)\n"),
            "game build is trimmed"
        );
        Equal("Vab", GameProfile.NormalizeGameVersion("V\u0007a\u200Eb"), "non-printables dropped");
        string longBuild = GameProfile.NormalizeGameVersion(new string('9', 40));
        Equal((int)limits["versionMaxLength"], longBuild.Length, "game build is cut to 32");
        GameProfile.Configure("1.2.3", " \t ", icon);
        True(
            ProfileParameters(IdentifyPayload())["version"] == null,
            "an unknown game build is omitted"
        );

        byte[] small = FixtureIcon();
        small[19] = 128;
        small[23] = 128;
        GameProfile.Configure("1.2.3", "V 3.3.0 (b18)", small);
        True(GameProfile.Icon == null, "a 128 x 128 PNG is not declared");
        True(
            ProfileParameters(IdentifyPayload())["icon"] == null,
            "the profile declares no icon it cannot serve"
        );
        byte[] notPng = (byte[])icon.Clone();
        notPng[1] = (byte)'X';
        GameProfile.Configure("1.2.3", null, notPng);
        True(GameProfile.Icon == null, "a file without the PNG signature is not declared");
        byte[] huge = new byte[(int)limits["iconMaxBytes"] + 1];
        Array.Copy(icon, huge, icon.Length);
        GameProfile.Configure("1.2.3", null, huge);
        True(GameProfile.Icon == null, "an icon over 128 KiB is not declared");

        GameProfile.Configure("1.2.3", null, icon);
        JObject parameters = ProfileParameters(IdentifyPayload());
        Equal(
            "name,icon",
            string.Join(",", parameters.Properties().Select(p => p.Name)),
            "profile carries exactly name and icon when the build is unknown"
        );
        True(
            ((string)parameters["name"]).Length <= (int)limits["nameMaxLength"],
            "display name fits Takaro's limit"
        );
        ConfigureFixtureGameProfile(fixture);
    }

    private static void AssertGetGameIcon(JObject fixture, string projectDir)
    {
        byte[] icon = File.ReadAllBytes(Path.Combine(projectDir, "assets", "icon-256.png"));
        GameProfile.Configure("1.2.3", "V 3.3.0 (b18)", icon);
        JObject declared = (JObject)ProfileParameters(IdentifyPayload())["icon"];

        WebSocketTransport.Instance.ProtocolVersion = 1;
        WebSocketTransport.Instance.TerminalMessages.Clear();
        WebSocketTransport.Instance.ErrorCodes.Clear();
        RequestRouter.Route(
            "{\"type\":\"request\",\"requestId\":\"icon-1\","
                + "\"payload\":{\"action\":\"getGameIcon\",\"args\":\"{}\"}}"
        );
        JObject response = SerializeFrame(WebSocketTransport.Instance.TerminalMessages.Single());
        Equal("response", (string)response["type"], "getGameIcon answers with a response");
        Equal("icon-1", (string)response["requestId"], "getGameIcon keeps the request id");
        JObject payload = (JObject)response["payload"];
        Equal(
            "data,revision",
            string.Join(",", payload.Properties().Select(p => p.Name).OrderBy(n => n)),
            "getGameIcon carries exactly revision and data"
        );
        Equal(
            (string)declared["revision"],
            (string)payload["revision"],
            "getGameIcon serves the declared revision"
        );
        byte[] served = Convert.FromBase64String((string)payload["data"]);
        Equal((int)declared["size"], served.Length, "served bytes are exactly the declared size");
        True(served.SequenceEqual(icon), "getGameIcon serves the whole shipped PNG");

        GameProfile.Configure("1.2.3", "V 3.3.0 (b18)", null);
        WebSocketTransport.Instance.TerminalMessages.Clear();
        WebSocketTransport.Instance.ErrorCodes.Clear();
        RequestRouter.Route(
            "{\"type\":\"request\",\"requestId\":\"icon-2\","
                + "\"payload\":{\"action\":\"getGameIcon\",\"args\":\"{}\"}}"
        );
        Equal(
            ProtocolErrorCodes.GameError,
            WebSocketTransport.Instance.ErrorCodes.SingleOrDefault(),
            "an unreadable icon answers game_error"
        );
        WebSocketTransport.Instance.ProtocolVersion = 0;
        ConfigureFixtureGameProfile(fixture);
    }

    private static int ReadBigEndian(byte[] bytes, int offset)
    {
        return (bytes[offset] << 24)
            | (bytes[offset + 1] << 16)
            | (bytes[offset + 2] << 8)
            | bytes[offset + 3];
    }

    private static byte[] BigEndian(uint value)
    {
        return new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }

    private static void AssertManifestMatchesAnsweredActions(JObject fixture)
    {
        JObject table = (JObject)ProtocolV1(fixture)["actionCapabilities"];
        var expectedCapabilities = new HashSet<string>();
        foreach (string action in RequestRouter.SupportedActions)
        {
            True(table[action] != null, action + " has a capability decision in the fixture");
            string capability = (string)table[action]["capability"];
            if (capability != null)
                expectedCapabilities.Add(capability);
        }

        var declared = new HashSet<string>(
            ProtocolHandshake
                .BuildCapabilityManifest(RequestRouter.SupportedActions)
                .Select(c => (string)c["name"])
                .Where(n =>
                    !n.StartsWith("events.")
                    && n != "migration.native"
                    && n != GameProfile.Capability
                )
        );
        True(
            declared.SetEquals(expectedCapabilities),
            "manifest declares exactly the capabilities of the actions the mod answers"
        );

        foreach (KeyValuePair<string, string> entry in ProtocolHandshake.ActionCapabilities)
        {
            Equal(
                (string)table[entry.Key]["capability"],
                entry.Value,
                entry.Key + " capability agrees with Takaro"
            );
            True(
                RequestRouter.SupportedActions.Contains(entry.Key),
                entry.Key + " is declared only because the mod answers it"
            );
        }

        foreach (string action in RequestRouter.SupportedActions)
        {
            JToken args = new JObject();
            foreach (JObject function in (JArray)fixture["functions"])
            {
                if ((string)function["name"] == action)
                    args = function["args"];
            }
            HandlerProbe.Configure(JValue.CreateNull());
            WebSocketTransport.Instance.ErrorCodes.Clear();
            RequestRouter.Route(
                new JObject
                {
                    ["type"] = "request",
                    ["requestId"] = "fixture-request",
                    ["payload"] = new JObject { ["action"] = action, ["args"] = args.DeepClone() },
                }.ToString(Formatting.None)
            );
            True(
                !WebSocketTransport.Instance.ErrorCodes.Contains(ProtocolErrorCodes.Unsupported),
                action + " is routed, not refused as unsupported"
            );
        }

        foreach (string action in new[] { "getMapImage", "noSuchAction" })
        {
            HandlerProbe.Configure(JValue.CreateNull());
            WebSocketTransport.Instance.ErrorCodes.Clear();
            RequestRouter.Route(
                new JObject
                {
                    ["type"] = "request",
                    ["requestId"] = "fixture-request",
                    ["payload"] = new JObject { ["action"] = action, ["args"] = new JObject() },
                }.ToString(Formatting.None)
            );
            Equal(
                ProtocolErrorCodes.Unsupported,
                WebSocketTransport.Instance.ErrorCodes.SingleOrDefault(),
                action + " is refused as unsupported"
            );
        }
    }

    private static void AssertIdentifyResponsesAreParsed(JObject fixture)
    {
        foreach (JObject example in (JArray)ProtocolV1(fixture)["identifyResponses"])
        {
            string name = (string)example["name"];
            JObject expected = (JObject)example["expected"];
            IdentifyReply reply = ProtocolHandshake.ParseIdentifyResponse(
                example["frame"].ToString(Formatting.None)
            );
            Equal((bool)expected["accepted"], reply.Accepted, name + ": accepted");
            if (reply.Accepted)
            {
                Equal((int)expected["protocolVersion"], reply.ProtocolVersion, name + ": version");
                Equal("gs-1", reply.GameServerId, name + ": game server id");
            }
            else
            {
                Equal((string)expected["errorCode"], reply.ErrorCode, name + ": code");
                Equal((string)expected["reason"], reply.Reason, name + ": reason");
            }
        }

        True(
            ProtocolDiagnostics.TryGetIdentifyRejection(
                "{\"type\":\"identifyResponse\",\"payload\":null,\"error\":{\"code\":\"invalid_args\",\"message\":\"bad\"}}",
                out string code,
                out string reason
            )
                && code == "invalid_args"
                && reason == "bad",
            "a v1 top-level identify error is a rejection with its code"
        );
        True(
            !ProtocolDiagnostics.TryGetIdentifyRejection(
                "{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs-1\",\"protocolVersion\":1}}",
                out _
            ),
            "a v1 acceptance is not a rejection"
        );
    }

    private static void AssertV1EventFraming(JObject fixture)
    {
        JObject v1 = ProtocolV1(fixture);
        string streamPattern = (string)v1["patterns"]["streamId"];
        var ledger = new OutboundLedger(10, 10);
        True(Regex.IsMatch(ledger.StreamId, streamPattern), "stream id satisfies Takaro's pattern");
        True(
            ledger.StreamId != new OutboundLedger(10, 10).StreamId,
            "every ledger starts a new stream"
        );

        WebSocketTransport.Instance.TerminalMessages.Clear();
        GameEventPublisher.SendLogEvent("fixture");
        string eventJson = JsonConvert.SerializeObject(
            WebSocketTransport.Instance.TerminalMessages[0]
        );
        ledger.Enqueue(eventJson, true, false);
        ledger.Enqueue("{\"type\":\"ping\"}", false, true);
        ledger.Enqueue(eventJson, true, false);

        OutboundLedger.Entry first = ledger.PeekHead();
        Equal(1L, first.Seq, "first event is numbered 1");
        TokenEqual(
            v1["eventFrame"],
            JObject.Parse(
                ProtocolHandshake.WithStreamPosition(first.Json, "fixture-stream", first.Seq)
            ),
            "v1 event frame matches the fixture"
        );

        ledger.MarkHeadWritten();
        Equal(0L, ledger.PeekHead().Seq, "a ping is not part of the stream");
        ledger.MarkHeadWritten();
        Equal(2L, ledger.PeekHead().Seq, "numbering follows write order, skipping non-events");

        string withDate = ProtocolHandshake.WithStreamPosition(
            "{\"type\":\"gameEvent\",\"payload\":{\"type\":\"log\",\"data\":{\"at\":\"2030-01-01T00:00:00Z\",\"n\":1.50}}}",
            "s",
            7
        );
        JObject positioned = JsonConvert.DeserializeObject<JObject>(
            withDate,
            new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }
        );
        Equal(
            "2030-01-01T00:00:00Z",
            (string)positioned["payload"]["data"]["at"],
            "event data is not rewritten by numbering"
        );
        Equal(7L, (long)positioned["payload"]["seq"], "seq is a number");
    }

    private static void AssertLedgerAcknowledgesByStream()
    {
        var ledger = new OutboundLedger(10, 10, "stream-a");
        ledger.RequeueInFlight(1, false);
        for (int i = 0; i < 3; i++)
            ledger.Enqueue("e" + i, true, false);
        for (int i = 0; i < 3; i++)
            ledger.MarkHeadWritten();
        Equal(3, ledger.InFlightCount, "written events wait for an acknowledgement");
        True(!ledger.NeedsAckPing, "v1 needs no acknowledgement ping");

        ledger.Enqueue("ping", false, true);
        ledger.MarkHeadWritten();
        ledger.Enqueue("e3", true, false);
        ledger.Enqueue("e4", true, false);
        ledger.MarkHeadWritten();
        Equal(0, ledger.AcknowledgePong(), "a pong confirms nothing on v1");
        Equal(4, ledger.InFlightCount, "events stay in flight after a pong");

        Equal(0, ledger.AcknowledgeUpTo("stream-b", 99), "another stream's ack confirms nothing");
        Equal(4, ledger.InFlightCount, "events of this stream are untouched");
        Equal(2, ledger.AcknowledgeUpTo("stream-a", 2), "ack up to 2 confirms events 1 and 2");
        Equal(2, ledger.InFlightCount, "events 3 and 4 are still unconfirmed");

        // The socket dies; events 3 and 4 return to the backlog with their numbers.
        Equal(2, ledger.RequeueInFlight(2, false), "unconfirmed events are requeued");
        Equal(3L, ledger.PeekHead().Seq, "a requeued event keeps its number");
        Equal(
            2,
            ledger.AcknowledgeUpTo("stream-a", 99),
            "an ack covers requeued events but never one not yet written"
        );
        Equal(1, ledger.PendingCount, "the event not yet written stays to be sent");
        Equal(5L, ledger.PeekHead().Seq, "it is numbered 5 when it is picked to be written");

        var v0 = new OutboundLedger(10, 10, "stream-v0");
        v0.RequeueInFlight(1, true);
        v0.Enqueue("e", true, false);
        v0.MarkHeadWritten();
        True(v0.NeedsAckPing, "v0 still confirms by pong");
    }

    private static void AssertV1ErrorResponses(JObject fixture)
    {
        JObject v1 = ProtocolV1(fixture);
        TokenEqual(
            v1["errorResponse"],
            SerializeFrame(
                WebSocketMessage.CreateErrorResponse(
                    "fixture-request",
                    "Player not found",
                    ProtocolErrorCodes.NotFound,
                    1
                )
            ),
            "v1 error response matches the fixture"
        );
        string v1Json = JsonConvert.SerializeObject(
            WebSocketMessage.CreateErrorResponse("r", "m", ProtocolErrorCodes.Internal, 1)
        );
        True(v1Json.Contains("\"payload\":null"), "v1 error response serialises a null payload");

        JObject v0 = SerializeFrame(
            WebSocketMessage.CreateErrorResponse("r", "m", ProtocolErrorCodes.Internal, 0)
        );
        TokenEqual(
            JObject.Parse("{\"type\":\"error\",\"payload\":{\"error\":\"m\"},\"requestId\":\"r\"}"),
            v0,
            "v0 error response is unchanged"
        );

        WebSocketTransport.Instance.ProtocolVersion = 1;
        try
        {
            AssertRoutedErrorCode(
                "{\"type\":\"request\",\"requestId\":\"r\",\"payload\":{\"action\":\"nope\"}}",
                ProtocolErrorCodes.Unsupported
            );
            AssertRoutedErrorCode(
                "{\"type\":\"request\",\"requestId\":\"r\",\"payload\":{\"action\":\"getPlayer\",\"args\":{}}}",
                ProtocolErrorCodes.InvalidArgs
            );
            AssertRoutedErrorCode(
                "{\"type\":\"request\",\"requestId\":\"r\",\"payload\":{}}",
                ProtocolErrorCodes.InvalidArgs
            );
            AssertRoutedErrorCode(
                "{\"type\":\"request\",\"requestId\":\"r\",\"payload\":{\"action\":\"getPlayer\",\"args\":{\"gameId\":\"missing-player\"}}}",
                ProtocolErrorCodes.NotFound
            );
        }
        finally
        {
            WebSocketTransport.Instance.ProtocolVersion = 0;
        }
    }

    private static void AssertRoutedErrorCode(string request, string expectedCode)
    {
        HandlerProbe.Configure(JValue.CreateNull());
        WebSocketTransport.Instance.ErrorCodes.Clear();
        RequestRouter.Route(request);
        Equal(1, WebSocketTransport.Instance.TerminalMessages.Count, expectedCode + ": one reply");
        JObject frame = SerializeFrame(WebSocketTransport.Instance.TerminalMessages[0]);
        Equal("response", (string)frame["type"], expectedCode + ": v1 failures are responses");
        Equal(expectedCode, (string)frame["error"]["code"], expectedCode + ": code on the wire");
        Equal(JTokenType.Null, frame["payload"].Type, expectedCode + ": null payload");
    }

    private static void AssertListLocationsMatchesLocationDto()
    {
        var rectangular = new Takaro.TakaroLocation
        {
            Name = "Fort Camo",
            Code = "army_camp_01@100,50,200:r1",
            Position = new Takaro.TakaroPosition
            {
                X = 130,
                Y = 64,
                Z = 226,
            },
            SizeX = 61,
            SizeY = 28,
            SizeZ = 53,
            Metadata = new Dictionary<string, object> { { "prefab", "army_camp_01" } },
        };
        var circular = new Takaro.TakaroLocation
        {
            Name = "Spawn",
            Position = new Takaro.TakaroPosition(),
            Radius = 30,
        };

        // ILocationDTO: position {x,y,z}, name string, optional numeric radius and
        // sizes, optional string code, optional metadata object, nothing else.
        var allowed = new HashSet<string>
        {
            "position",
            "radius",
            "sizeX",
            "sizeY",
            "sizeZ",
            "name",
            "code",
            "metadata",
        };
        foreach (Takaro.TakaroLocation location in new[] { rectangular, circular })
        {
            JObject wire = SerializeFrame(location);
            foreach (JProperty property in wire.Properties())
                True(
                    allowed.Contains(property.Name),
                    "location property " + property.Name + " is in ILocationDTO"
                );
            Equal(JTokenType.String, wire["name"].Type, "location name is a string");
            foreach (string axis in new[] { "x", "y", "z" })
            {
                JTokenType type = wire["position"][axis].Type;
                True(
                    type == JTokenType.Integer || type == JTokenType.Float,
                    "location position " + axis + " is a number"
                );
            }
            foreach (string optional in new[] { "radius", "sizeX", "sizeY", "sizeZ" })
            {
                if (wire[optional] != null)
                    True(
                        wire[optional].Type == JTokenType.Integer
                            || wire[optional].Type == JTokenType.Float,
                        "location " + optional + " is a number"
                    );
            }
            if (wire["code"] != null)
                Equal(JTokenType.String, wire["code"].Type, "location code is a string");
            if (wire["metadata"] != null)
                Equal(JTokenType.Object, wire["metadata"].Type, "location metadata is an object");
        }
    }

    private static void AssertMissingLocalisationIsNotShown()
    {
        Equal<string>(
            null,
            Takaro.Shared.LocalizedOrNull("driftwoodDesc", "driftwoodDesc"),
            "untranslated key is hidden"
        );
        Equal<string>(
            null,
            Takaro.Shared.LocalizedOrNull("woodMaster", ""),
            "empty localisation is hidden"
        );
        Equal(
            "Steel Club",
            Takaro.Shared.LocalizedOrNull("meleeWpnClubT3SteelClub", "Steel Club"),
            "real name is kept"
        );
    }

    private static void AssertOutboundLedgerReplaysUnconfirmedEvents()
    {
        var ledger = new OutboundLedger(5, 4);
        ledger.RequeueInFlight(1);

        ledger.Enqueue("e1", true, false);
        ledger.Enqueue("ping1", false, true);
        ledger.Enqueue("e2", true, false);
        ledger.Enqueue("resp", false, false);
        for (int i = 0; i < 4; i++)
            ledger.MarkHeadWritten();
        Equal(2, ledger.InFlightCount, "written events stay in flight, responses and pings do not");

        Equal(1, ledger.AcknowledgePong(), "pong confirms only events written before its ping");
        Equal(1, ledger.InFlightCount, "event written after the ping is still unconfirmed");
        Equal(0, ledger.AcknowledgePong(), "a pong without an outstanding ping confirms nothing");

        // The socket dies: the unconfirmed event goes back in front of newer traffic.
        ledger.Enqueue("e3", true, false);
        Equal(1, ledger.RequeueInFlight(2), "unconfirmed event is requeued");
        Equal(2L, ledger.Generation, "requeue starts a new generation");
        Equal("e2", ledger.PeekHead().Json, "requeued event keeps its place before newer events");
        ledger.MarkHeadWritten();
        Equal("e3", ledger.PeekHead().Json, "newer event follows the requeued one");
        ledger.MarkHeadWritten();
        Equal(0, ledger.AcknowledgePong(), "pings from the dead socket do not confirm anything");
        Equal(2, ledger.InFlightCount, "events on the new socket wait for a new pong");

        var acked = new OutboundLedger(10, 10);
        acked.RequeueInFlight(1);
        True(!acked.NeedsAckPing, "nothing written needs no ack ping");
        acked.Enqueue("a", true, false);
        acked.MarkHeadWritten();
        True(acked.NeedsAckPing, "a written event needs an ack ping");
        acked.Enqueue("p", false, true);
        acked.MarkHeadWritten();
        True(!acked.NeedsAckPing, "a ping after the event covers it");
        Equal(1, acked.AcknowledgePong(), "its pong confirms the event");
        acked.Enqueue("r", false, false);
        acked.MarkHeadWritten();
        True(!acked.NeedsAckPing, "responses never need an ack ping");

        var capped = new OutboundLedger(3, 2);
        for (int i = 0; i < 4; i++)
            capped.Enqueue("x" + i, true, false);
        Equal(3, capped.PendingCount, "backlog is capped");
        Equal("x1", capped.PeekHead().Json, "oldest frame is dropped first");
        for (int i = 0; i < 3; i++)
            capped.MarkHeadWritten();
        Equal(2, capped.InFlightCount, "in-flight list is capped");
        Equal(2, capped.RequeueInFlight(1), "capped in-flight events are requeued");
        Equal("x2", capped.PeekHead().Json, "requeue keeps the newest unconfirmed events in order");
    }

    private static void AssertPositionSnapshotsStayCurrentAcrossReconnects()
    {
        long now = DateTime.UtcNow.Ticks;
        var ledger = new OutboundLedger(10, 10, utcTicks: () => now);
        ledger.RequeueInFlight(1, false);

        ledger.Enqueue(
            "old-position",
            true,
            false,
            isPosition: true,
            generation: 1,
            createdAtTicks: now
        );
        ledger.Enqueue(
            "new-position",
            true,
            false,
            isPosition: true,
            generation: 1,
            createdAtTicks: now
        );
        Equal(1, ledger.PendingCount, "new snapshot replaces an unsent position batch");
        Equal("new-position", ledger.PeekHead().Json, "latest position is sent");

        ledger.Enqueue("gameplay", true, false);
        ledger.MarkHeadWritten();
        ledger.MarkHeadWritten();
        Equal(2, ledger.InFlightCount, "position and gameplay await acknowledgement");
        Equal(1, ledger.RequeueInFlight(2, false), "only gameplay replays after reconnect");
        Equal("gameplay", ledger.PeekHead().Json, "durable gameplay keeps its order");

        ledger.Enqueue(
            "stale-position",
            true,
            false,
            isPosition: true,
            generation: 1,
            createdAtTicks: now
        );
        ledger.RequeueInFlight(3, false);
        Equal(1, ledger.PendingCount, "a queued position from the old socket is discarded");

        ledger.Enqueue(
            "expiring-position",
            true,
            false,
            isPosition: true,
            generation: 3,
            createdAtTicks: now
        );
        now += TimeSpan.FromSeconds(5).Ticks;
        Equal("gameplay", ledger.NextToSend().Json, "an expired snapshot never reaches the socket");
        Equal(1, ledger.PendingCount, "expired snapshot is removed without dropping gameplay");
    }

    private static void AssertPositionReceiptTimeout()
    {
        long now = 1000L * TimeSpan.TicksPerSecond;
        var ledger = new OutboundLedger(10, 10, "position-timeout", utcTicks: () => now);
        ledger.RequeueInFlight(1, false);
        ledger.Enqueue(
            "position",
            true,
            false,
            isPosition: true,
            generation: 1,
            createdAtTicks: now
        );
        ledger.MarkWritten(ledger.NextToSend());
        True(!ledger.PositionReceiptOverdue, "a newly sent position has its full receipt budget");
        now += TimeSpan.FromMilliseconds(29999).Ticks;
        True(!ledger.PositionReceiptOverdue, "the deadline does not fire early");
        now += TimeSpan.FromMilliseconds(1).Ticks;
        True(
            ledger.PositionReceiptOverdue,
            "a missing receipt expires even if ping traffic continues"
        );
        Equal(0, ledger.AcknowledgePong(), "v1 pong cannot acknowledge the position");
        True(
            ledger.PositionReceiptOverdue,
            "heartbeat traffic cannot suppress the receipt deadline"
        );
        Equal(
            1,
            ledger.AcknowledgeUpTo("position-timeout", 1),
            "matching receipt completes the batch"
        );
        True(!ledger.PositionReceiptOverdue, "a completed receipt clears the deadline");
        now += TimeSpan.FromSeconds(3).Ticks;
        ledger.Enqueue(
            "next-position",
            true,
            false,
            isPosition: true,
            generation: 1,
            createdAtTicks: now
        );
        ledger.MarkWritten(ledger.NextToSend());
        now += TimeSpan.FromSeconds(30).Ticks;
        True(ledger.PositionReceiptOverdue, "the next batch has an independent receipt deadline");
        ledger.RequeueInFlight(2, false);
        True(!ledger.PositionReceiptOverdue, "reconnect discards the old position deadline");
        Equal(0, ledger.InFlightCount, "an old position is never replayed after timeout recovery");
    }

    private static void AssertPositionReceiptScopedToSocket()
    {
        long now = 1000L * TimeSpan.TicksPerSecond;
        var ledger = new OutboundLedger(10, 10, "position-recovery", utcTicks: () => now);
        var session = new TransportSession(ledger, () => now);
        long oldSocket = session.BeginSocket();
        session.MarkOpened(oldSocket);
        session.MarkIdentifySent(oldSocket);
        session.HandleInbound(oldSocket, true, AcceptedV1);
        session.TryConfirm();
        session.ReplayUnconfirmedOnNewSocket();
        ledger.Enqueue(GameEventFrame, true, false);
        ledger.MarkWritten(ledger.NextToSend());
        ledger.Enqueue(
            "old-position",
            true,
            false,
            isPosition: true,
            generation: oldSocket,
            createdAtTicks: now
        );
        ledger.MarkWritten(ledger.NextToSend());
        now += TimeSpan.FromSeconds(30).Ticks;
        True(
            session.PositionReceiptOverdue,
            "a current identified socket expires its missing receipt"
        );

        session.MarkDetached();
        True(!session.PositionReceiptOverdue, "a detached socket cannot expire another connection");
        True(
            ledger.PositionReceiptOverdue,
            "old entries remain owned by the sender until replay processing"
        );
        long newSocket = session.BeginSocket();
        session.MarkOpened(newSocket);
        session.MarkIdentifySent(newSocket);
        True(
            !session.PositionReceiptOverdue,
            "the old receipt cannot abort a new identify attempt"
        );
        session.HandleInbound(newSocket, true, AcceptedV1);
        session.TryConfirm();
        True(
            !session.PositionReceiptOverdue,
            "the old receipt cannot abort the new socket before its first flush"
        );
        Equal(
            1,
            session.ReplayUnconfirmedOnNewSocket(),
            "recovery preserves the unacknowledged gameplay event"
        );
        True(!session.PositionReceiptOverdue, "recovery discards the expired transient position");
        Equal(GameEventFrame, ledger.NextToSend().Json, "gameplay is first after recovery");
        ledger.MarkWritten(ledger.NextToSend());
        True(ledger.NextToSend() == null, "the old position is never replayed");

        now += TimeSpan.FromSeconds(3).Ticks;
        ledger.Enqueue(
            "fresh-position",
            true,
            false,
            isPosition: true,
            generation: newSocket,
            createdAtTicks: now
        );
        OutboundLedger.Entry fresh = ledger.NextToSend();
        Equal("fresh-position", fresh.Json, "the new socket can send a fresh capture");
        ledger.MarkWritten(fresh);
        now += TimeSpan.FromSeconds(30).Ticks;
        True(session.PositionReceiptOverdue, "the new generation retains its own receipt watchdog");
        session.HandleInbound(
            newSocket,
            true,
            "{\"type\":\"eventAck\",\"payload\":{\"streamId\":\"position-recovery\",\"upTo\":"
                + fresh.Seq
                + "}}"
        );
        session.ApplyAcknowledgements();
        True(!session.PositionReceiptOverdue, "the new capture receipt clears its watchdog");
    }

    private static void AssertPositionBatchesWaitForAcknowledgement()
    {
        long now = 1000L * TimeSpan.TicksPerSecond;
        var ledger = new OutboundLedger(10, 10, "stream-a", utcTicks: () => now);
        var session = new TransportSession(ledger, () => now);
        long socket = session.BeginSocket();
        True(session.MarkOpened(socket), "position test socket opens");
        True(session.MarkIdentifySent(socket), "position test socket identifies");
        Equal(
            InboundKind.IdentifyAccepted,
            session.HandleInbound(socket, true, AcceptedV1).Kind,
            "position test negotiates v1"
        );
        True(session.TryConfirm(), "position test identifies fully");
        session.ReplayUnconfirmedOnNewSocket();

        ledger.Enqueue(
            "position-1",
            true,
            false,
            isPosition: true,
            generation: socket,
            createdAtTicks: now
        );
        OutboundLedger.Entry first = ledger.NextToSend();
        ledger.MarkWritten(first);
        ledger.Enqueue(
            "position-2",
            true,
            false,
            isPosition: true,
            generation: socket,
            createdAtTicks: now
        );
        ledger.Enqueue("gameplay", true, false);
        Equal(
            "gameplay",
            ledger.NextToSend().Json,
            "gameplay passes the position awaiting Takaro ack"
        );
        ledger.MarkWritten(ledger.NextToSend());
        True(ledger.NextToSend() == null, "only one position may be in flight");

        Equal(
            InboundKind.EventAck,
            session
                .HandleInbound(
                    socket,
                    true,
                    "{\"type\":\"eventAck\",\"payload\":{\"streamId\":\"stream-a\",\"upTo\":1}}"
                )
                .Kind,
            "Takaro acknowledges the first position"
        );
        session.ApplyAcknowledgements();
        now += TimeSpan.FromMilliseconds(2999).Ticks;
        True(ledger.NextToSend() == null, "second position stays parked before three seconds");
        now += TimeSpan.FromMilliseconds(1).Ticks;
        OutboundLedger.Entry second = ledger.NextToSend();
        Equal("position-2", second.Json, "fresh position releases three seconds after ack");
        Equal(3L, second.Seq, "gameplay and position sequence follow wire order");
        ledger.MarkWritten(second);

        ledger.Enqueue(
            "position-3",
            true,
            false,
            isPosition: true,
            generation: socket,
            createdAtTicks: now
        );
        Equal(
            InboundKind.EventError,
            session
                .HandleInbound(
                    socket,
                    true,
                    "{\"type\":\"eventError\",\"payload\":{\"streamId\":\"stream-a\",\"seq\":3},\"error\":{\"code\":\"invalid_args\",\"message\":\"too soon\"}}"
                )
                .Kind,
            "a rejected position has its own eventError"
        );
        session.ApplyAcknowledgements();
        True(ledger.NextToSend() == null, "rejected position also starts a three-second wait");
        now += TimeSpan.FromSeconds(3).Ticks;
        Equal(
            "position-3",
            ledger.NextToSend().Json,
            "the next current snapshot recovers after rejection"
        );
    }

    private static Takaro.Persistence.BanRecord BanRecordFor(
        string banId,
        string crossplatformId,
        string name = null
    )
    {
        return Takaro.Services.BanIdentity.ToRecord(
            banId,
            crossplatformId,
            null,
            name,
            "fixture",
            null
        );
    }

    private static void AssertBanCaptureKeepsOneRecordPerPlayer()
    {
        var captured = new List<Takaro.Persistence.BanRecord>
        {
            BanRecordFor("Steam_1", "EOS_abc", "first"),
            BanRecordFor("EOS_abc", "EOS_abc", "second"),
            BanRecordFor("XBL_9", "EOS_def"),
            BanRecordFor("Steam_7", null),
            BanRecordFor("EOS_ghi", "EOS_ghi"),
        };
        True(captured[3] == null, "a native ban of an unknown player has no EOS id");

        var distinct = Takaro.Services.BanIdentity.DistinctByGameId(captured);
        Equal(3, distinct.Count, "one record per player, unresolvable entries dropped");
        Equal("abc", distinct[0].GameId, "records keep the mirror order");
        Equal("Steam_1", distinct[0].Id, "the first entry of a doubly banned player wins");
        Equal("first", distinct[0].Name, "the winning entry carries its own metadata");
        Equal("def", distinct[1].GameId, "a native ban is reported under the EOS id");
        Equal("ghi", distinct[2].GameId, "a plain EOS ban is kept");
    }

    private static KeyValuePair<string, string> StoredBan(string banId, string eosId)
    {
        return new KeyValuePair<string, string>(banId, eosId);
    }

    private static string LiftedBy(string gameId, params KeyValuePair<string, string>[] entries)
    {
        List<int> selected = Takaro.Services.BanIdentity.SelectEntriesToLift(gameId, entries);
        var ids = new List<string>();
        foreach (int index in selected)
            ids.Add(entries[index].Key);
        return string.Join(",", ids);
    }

    // listBans reports a Steam_/XBL_ entry under the player's EOS id, so unban by that
    // id has to find the entry again or the 60 s resync brings the ban back.
    private static void AssertUnbanLiftsTheEntriesTheMirrorReports()
    {
        var entries = new[]
        {
            StoredBan("Steam_1", "EOS_abc"),
            StoredBan("EOS_abc", "EOS_abc"),
            StoredBan("XBL_9", "EOS_def"),
            StoredBan("EOS_ghi", null),
            StoredBan("Steam_7", null),
        };

        Equal(
            "Steam_1,EOS_abc",
            LiftedBy("abc", entries),
            "unban lifts the native and the EOS ban of the same player"
        );
        Equal("XBL_9", LiftedBy("def", entries), "unban lifts an XBL ban by EOS id");
        Equal("EOS_ghi", LiftedBy("ghi", entries), "unban still lifts a plain EOS ban");
        Equal("", LiftedBy("zzz", entries), "an unknown gameId lifts nothing");
        Equal("", LiftedBy("7", entries), "a native id is not a gameId");
        Equal(
            "Steam_1",
            LiftedBy("abc", StoredBan("Steam_1", "EOS_abc")),
            "a lone native ban is lifted by the EOS id listBans reported"
        );
        Equal(
            "",
            LiftedBy("abc", StoredBan("Steam_1", null)),
            "a native ban of a player the game cannot resolve is not reported, so not lifted"
        );

        Equal(
            "BlockedPlayerList+AdminTools.Blacklist",
            Takaro.Services.BanIdentity.UnbanMethod(true, 1),
            "a player in both stores is lifted from both"
        );
        Equal(
            "BlockedPlayerList",
            Takaro.Services.BanIdentity.UnbanMethod(true, 0),
            "a block alone is lifted"
        );
        Equal(
            "AdminTools.Blacklist",
            Takaro.Services.BanIdentity.UnbanMethod(false, 2),
            "Blacklist entries alone are lifted"
        );
        True(
            Takaro.Services.BanIdentity.UnbanMethod(false, 0) == null,
            "nothing lifted is not_found"
        );
    }

    private static void AssertBanCaptureMergesBothStores()
    {
        var skipped = new List<string>();
        var blacklist = new[]
        {
            new Takaro.Services.BanIdentity.BanSource
            {
                BanId = "Steam_1",
                CrossplatformId = "EOS_abc",
                NativeId = "Steam_1",
                Name = "timed",
                Reason = "griefing",
                ExpiresAt = "2030-01-01T00:00:00.000Z",
            },
            new Takaro.Services.BanIdentity.BanSource { BanId = "Steam_7" },
        };
        var blocked = new[]
        {
            new Takaro.Services.BanIdentity.BanSource
            {
                BanId = "EOS_abc",
                CrossplatformId = "EOS_abc",
                Name = "blocked",
                Reason = "Blocked",
            },
            new Takaro.Services.BanIdentity.BanSource
            {
                BanId = "EOS_def",
                CrossplatformId = "EOS_def",
                NativeId = "XBL_9",
                Name = "xbox",
                Reason = "Blocked",
            },
        };

        List<Takaro.Persistence.BanRecord> captured = Takaro.Services.BanIdentity.Capture(
            blacklist,
            blocked,
            skipped.Add
        );

        Equal(2, captured.Count, "both stores are merged into one record per player");
        Equal("abc", captured[0].GameId, "the Blacklist entry comes first");
        Equal("timed", captured[0].Name, "the Blacklist entry wins over the block");
        Equal("griefing", captured[0].Reason, "the Blacklist reason survives the merge");
        Equal("1", captured[0].SteamId, "the native id is reported");
        Equal("def", captured[1].GameId, "a block that only the BlockedPlayerList holds is kept");
        Equal("9", captured[1].XboxLiveId, "the block's native id is reported");
        Equal(
            "Steam_7",
            string.Join(",", skipped),
            "an entry without an EOS id is reported skipped"
        );
    }

    private static void AssertBanCaptureSendsOnlyRealNames()
    {
        var skipped = new List<string>();
        var blacklist = new[]
        {
            new Takaro.Services.BanIdentity.BanSource
            {
                BanId = "EOS_nameless",
                Reason = "unknown to this server",
            },
            new Takaro.Services.BanIdentity.BanSource
            {
                BanId = "EOS_label",
                Name = Takaro.Services.BanIdentity.AdminBanLabel,
                Reason = "label is not a name",
            },
            new Takaro.Services.BanIdentity.BanSource
            {
                BanId = "EOS_both",
                Name = "",
                Reason = "griefing",
                ExpiresAt = "2030-01-01T00:00:00.000Z",
            },
        };
        var blocked = new[]
        {
            new Takaro.Services.BanIdentity.BanSource
            {
                BanId = "EOS_both",
                CrossplatformId = "EOS_both",
                Name = "from the block",
                Reason = "Blocked",
            },
        };

        List<Takaro.Persistence.BanRecord> captured = Takaro.Services.BanIdentity.Capture(
            blacklist,
            blocked,
            skipped.Add
        );

        Equal(1, captured.Count, "a ban with no name in either store is not sent");
        Equal(
            "EOS_nameless,EOS_label",
            string.Join(",", skipped),
            "bans without a real name are reported skipped"
        );
        Equal("from the block", captured[0].Name, "the other store supplies a missing name");
        Equal("griefing", captured[0].Reason, "the Blacklist reason survives the name backfill");
        Equal(
            "2030-01-01T00:00:00.000Z",
            captured[0].ExpiresAt,
            "the Blacklist expiry survives the name backfill"
        );
        Equal(
            "EOS_nameless",
            LiftedBy("nameless", StoredBan("EOS_nameless", null)),
            "unban still lifts a ban that listBans leaves out for having no name"
        );
    }

    private static void AssertBanCaptureDropsWhiteSpaceNames()
    {
        var skipped = new List<string>();
        var blacklist = new[]
        {
            new Takaro.Services.BanIdentity.BanSource
            {
                BanId = "EOS_space",
                Name = " ",
                Reason = "Open a support ticket",
                ExpiresAt = "2034-10-19T00:13:35.0000000Z",
            },
            new Takaro.Services.BanIdentity.BanSource
            {
                BanId = "EOS_padded",
                Name = "  Padded  ",
                Reason = "griefing",
            },
        };

        List<Takaro.Persistence.BanRecord> captured = Takaro.Services.BanIdentity.Capture(
            blacklist,
            new Takaro.Services.BanIdentity.BanSource[0],
            skipped.Add
        );

        Equal(1, captured.Count, "a ban named only with white space is not sent");
        Equal("EOS_space", string.Join(",", skipped), "the white-space name is reported skipped");
        Equal("Padded", captured[0].Name, "a real name is sent without surrounding white space");
        True(
            !Takaro.Services.BanIdentity.IsRealName(null)
                && !Takaro.Services.BanIdentity.IsRealName("\u00a0\t")
                && !Takaro.Services.BanIdentity.IsRealName(" Admin Ban "),
            "null, white space and the ban label are not names"
        );
    }

    private static void AssertGameIdMustBeAnEosId()
    {
        True(
            Takaro.Services.BanIdentity.IsEosGameId("000213691caa4c17ab8134415efd0889"),
            "a 32 hex digit EOS id is accepted"
        );
        True(
            Takaro.Services.BanIdentity.IsEosGameId("000213691CAA4C17AB8134415EFD0889"),
            "upper case hex is accepted"
        );
        foreach (
            string bad in new[]
            {
                null,
                "",
                "<unknown/none>",
                "76561198000735875",
                "000213691caa4c17ab8134415efd088",
                "000213691caa4c17ab8134415efd088z",
            }
        )
        {
            True(
                !Takaro.Services.BanIdentity.IsEosGameId(bad),
                "a gameId that is not an EOS id is refused: " + (bad ?? "null")
            );
        }
    }

    private static void AssertGiveItemQualityOnlyForItemsWithQuality()
    {
        True(
            Takaro.Services.ItemQuality.TryResolve("250", false, 6, out ushort q1, out string e1)
                && e1 == null,
            "an item without quality ignores any requested quality"
        );
        Equal(6, (int)q1, "an item without quality gets the default");
        True(
            !Takaro.Services.ItemQuality.TryResolve("250", true, 6, out ushort q2, out string e2)
                && e2 != null
                && e2.Contains("250"),
            "an out of range quality is still refused for an item with quality"
        );
        True(
            Takaro.Services.ItemQuality.TryResolve("3", true, 6, out ushort q3, out string e3),
            "a valid quality is accepted"
        );
        Equal(3, (int)q3, "the requested quality is used");
        True(
            Takaro.Services.ItemQuality.TryResolve(null, true, 6, out ushort q4, out string e4),
            "no requested quality is accepted"
        );
        Equal(6, (int)q4, "no requested quality gives the default");
        True(
            !Takaro.Services.ItemQuality.TryResolve("abc", true, 6, out ushort q5, out string e5),
            "a quality that is not a number is refused for an item with quality"
        );
    }

    private const string AcceptedV1 =
        "{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs-1\",\"protocolVersion\":1}}";
    private const string AcceptedV0 =
        "{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs-1\"}}";
    private const string GameEventFrame =
        "{\"type\":\"gameEvent\",\"payload\":{\"type\":\"chat\",\"data\":{}}}";

    private sealed class SessionRig
    {
        public long Now = 1000L * TimeSpan.TicksPerSecond;
        public readonly OutboundLedger Ledger;
        public readonly TransportSession Session;
        public long Socket;

        public SessionRig(string streamId = "stream-a")
        {
            Ledger = new OutboundLedger(50, 50, streamId);
            Session = new TransportSession(Ledger, () => Now);
        }

        public void Advance(int seconds)
        {
            Now += seconds * TimeSpan.TicksPerSecond;
        }

        // A socket that has been opened and has written identify.
        public void OpenSocket()
        {
            Socket = Session.BeginSocket();
            True(Session.MarkOpened(Socket), "the current socket opens");
            True(Session.MarkIdentifySent(Socket), "the current socket identifies");
        }

        public InboundResult Receive(string frame)
        {
            return Session.HandleInbound(Socket, true, frame);
        }

        // Identify accepted and confirmed, then what the sender does first on a
        // confirmed socket: requeue the events the previous socket left unconfirmed.
        public int Accept(string identifyResponse)
        {
            Equal(
                InboundKind.IdentifyAccepted,
                Receive(identifyResponse).Kind,
                "identify is accepted"
            );
            True(Session.TryConfirm(), "an accepted identify confirms the connection");
            return Session.ReplayUnconfirmedOnNewSocket();
        }

        public void Write(int events, bool ping)
        {
            for (int i = 0; i < events; i++)
                Ledger.Enqueue(GameEventFrame, true, false);
            if (ping)
                Ledger.Enqueue("{\"type\":\"ping\"}", false, true);
            while (Ledger.PeekHead() != null)
                Ledger.MarkHeadWritten();
        }
    }

    private static void AssertConnectDeadline()
    {
        // One deadline from the start of the attempt to the identify answer:
        // a TCP connect, TLS handshake or upgrade that never finishes counts too.
        var stalled = new SessionRig();
        long attempt = stalled.Session.BeginSocket();
        stalled.Advance(14);
        True(
            !stalled.Session.AttemptOverdue(attempt, 15),
            "a connect is not overdue before the deadline"
        );
        True(!stalled.Session.HasOpened, "a stalled connect never opened");
        stalled.Advance(1);
        True(
            stalled.Session.AttemptOverdue(attempt, 15),
            "a connect that never opened is overdue at the deadline"
        );

        var rig = new SessionRig();
        rig.OpenSocket();
        rig.Advance(14);
        True(
            !rig.Session.AttemptOverdue(rig.Socket, 15),
            "identify is not overdue before the deadline"
        );
        rig.Advance(1);
        True(rig.Session.HasOpened, "the socket opened");
        True(
            rig.Session.AttemptOverdue(rig.Socket, 15),
            "an unanswered identify is overdue at the deadline"
        );

        rig.Session.DeadSocketClosing = true;
        True(
            !rig.Session.AttemptOverdue(rig.Socket, 15),
            "a socket already being closed is not closed twice"
        );

        var answered = new SessionRig();
        answered.OpenSocket();
        answered.Accept(AcceptedV1);
        answered.Advance(120);
        True(
            !answered.Session.AttemptOverdue(answered.Socket, 15),
            "a confirmed socket has no deadline"
        );

        var refused = new SessionRig();
        refused.OpenSocket();
        refused.Receive(
            "{\"type\":\"identifyResponse\",\"payload\":null,\"error\":{\"code\":\"unsupported\",\"message\":\"no\"}}"
        );
        refused.Advance(120);
        True(
            !refused.Session.AttemptOverdue(refused.Socket, 15),
            "a rejected socket is closed by the rejection"
        );

        var next = new SessionRig();
        next.OpenSocket();
        long old = next.Socket;
        next.Advance(40);
        True(next.Session.AttemptOverdue(old, 15), "the old socket is overdue");
        next.OpenSocket();
        True(
            !next.Session.AttemptOverdue(old, 15),
            "a replaced attempt's deadline no longer fires"
        );
        True(!next.Session.AttemptOverdue(next.Socket, 15), "a new socket gets a fresh deadline");
        Equal(0, next.Session.SecondsSinceOpened(), "uptime counts from the new socket");

        int uptime = next.Session.MarkClosed(out bool wasConfirmed);
        Equal(0, uptime, "closing reports the uptime");
        True(!wasConfirmed, "an unanswered socket closes unconfirmed");
        Equal(-1, next.Session.SecondsSinceInbound(), "no socket means no inbound clock");
        next.Advance(40);
        True(!next.Session.AttemptOverdue(next.Socket, 15), "a closed socket has no deadline");

        var detached = new SessionRig();
        long detachedAttempt = detached.Session.BeginSocket();
        detached.Session.MarkDetached();
        detached.Advance(40);
        True(
            !detached.Session.AttemptOverdue(detachedAttempt, 15),
            "a detached attempt has no deadline"
        );
    }

    private static void AssertAbandonedSocketCannotTouchTheSession()
    {
        // The connect runs off the lock, so an abandoned socket's OnOpen and
        // frames can arrive after the transport moved on.
        var detached = new SessionRig();
        long gone = detached.Session.BeginSocket();
        detached.Session.MarkDetached();
        True(!detached.Session.MarkOpened(gone), "a detached socket cannot open the session");
        True(
            !detached.Session.MarkIdentifySent(gone),
            "a detached socket cannot mark identify sent"
        );
        True(!detached.Session.IsConnected, "the session stays unconnected");
        Equal(-1, detached.Session.SecondsSinceOpened(), "no uptime clock is started");

        var closed = new SessionRig();
        closed.OpenSocket();
        closed.Session.MarkClosed(out _);
        True(!closed.Session.MarkOpened(closed.Socket), "a closed socket cannot open again");

        var replaced = new SessionRig();
        long old = replaced.Session.BeginSocket();
        long current = replaced.Session.BeginSocket();
        True(!replaced.Session.MarkOpened(old), "a replaced socket cannot open the session");
        True(
            !replaced.Session.MarkIdentifySent(old),
            "a replaced socket cannot mark identify sent"
        );
        True(
            !replaced.Session.IsConnected,
            "the replacement is not marked connected by the old socket"
        );
        True(replaced.Session.MarkOpened(current), "the replacement opens");
        True(replaced.Session.MarkIdentifySent(current), "the replacement identifies");
        Equal(
            InboundKind.Ignored,
            replaced.Session.HandleInbound(old, true, AcceptedV0).Kind,
            "an identify answer on the replaced socket is ignored"
        );
        Equal(-1, replaced.Session.ProtocolVersion, "and does not set the protocol version");
        Equal(
            InboundKind.IdentifyAccepted,
            replaced.Session.HandleInbound(current, true, AcceptedV1).Kind,
            "the replacement's own answer is accepted"
        );
        True(replaced.Session.TryConfirm(), "and confirms it");

        var reused = new SessionRig();
        reused.OpenSocket();
        reused.Accept(AcceptedV1);
        reused.Socket = reused.Session.BeginSocket();
        True(!reused.Session.IsConnected, "a new attempt starts unconnected");
        True(!reused.Session.IsConfirmed, "a new attempt starts unconfirmed");
        Equal(-1, reused.Session.SecondsSinceOpened(), "a new attempt has no uptime yet");
    }

    private static void AssertIdentifyAnswerSetsTheNegotiatedVersion()
    {
        var rig = new SessionRig();
        rig.OpenSocket();
        Equal(-1, rig.Session.ProtocolVersion, "no version before identify is answered");

        Equal(InboundKind.Welcome, rig.Receive("{\"type\":\"connected\"}").Kind, "welcome frame");
        True(!rig.Session.IsConfirmed, "the welcome frame is not an acknowledgement");
        Equal(InboundKind.Ignored, rig.Receive("{\"type\":\"pong\"}").Kind, "early pong");
        Equal(InboundKind.Ignored, rig.Receive("{\"type\":\"request\"}").Kind, "early request");
        Equal(
            InboundKind.Ignored,
            rig.Session.HandleInbound(rig.Socket, false, AcceptedV1).Kind,
            "binary frames never carry the identify answer"
        );
        True(!rig.Session.IsConfirmed, "nothing but identifyResponse confirms");

        Equal(InboundKind.IdentifyAccepted, rig.Receive(AcceptedV1).Kind, "v1 acceptance");
        Equal(1, rig.Session.ProtocolVersion, "the negotiated version is kept");
        True(!rig.Session.IsConfirmed, "the transport confirms after logging the acceptance");
        True(rig.Session.TryConfirm(), "first confirmation");
        True(!rig.Session.TryConfirm(), "a socket is confirmed once");
        Equal(InboundKind.Ignored, rig.Receive(AcceptedV1).Kind, "a second answer is ignored");

        var legacy = new SessionRig();
        legacy.OpenSocket();
        legacy.Accept(AcceptedV0);
        Equal(0, legacy.Session.ProtocolVersion, "an answer without a version means protocol 0");

        var unsent = new SessionRig();
        unsent.Socket = unsent.Session.BeginSocket();
        unsent.Session.MarkOpened(unsent.Socket);
        unsent.Receive(AcceptedV1);
        True(
            !unsent.Session.TryConfirm(),
            "a socket whose identify was not written is not confirmed"
        );

        rig.Session.BeginSocket();
        Equal(-1, rig.Session.ProtocolVersion, "a new socket renegotiates the version");
    }

    private static void AssertRefusedIdentifyIsNeverConfirmed()
    {
        string[] codes = { "unsupported", "no_shared_protocol_version", "invalid_args" };
        foreach (string code in codes)
        {
            var rig = new SessionRig();
            rig.OpenSocket();
            InboundResult result = rig.Receive(
                "{\"type\":\"identifyResponse\",\"payload\":null,\"error\":{\"code\":\""
                    + code
                    + "\",\"message\":\"refused\"}}"
            );
            Equal(InboundKind.IdentifyRejected, result.Kind, code + " is a rejection");
            Equal(code, result.Reply.ErrorCode, code + " keeps its code");
            True(rig.Session.IdentifyRejected, code + " marks the socket rejected");
            True(!rig.Session.IsConfirmed, code + " never confirms");
            Equal(-1, rig.Session.ProtocolVersion, code + " negotiates no version");
            Equal(
                InboundKind.Ignored,
                rig.Receive(AcceptedV1).Kind,
                code + " later answers are ignored"
            );
            Equal(InboundKind.Ignored, rig.Receive("{\"type\":\"pong\"}").Kind, code + " pongs");
            Equal(
                InboundKind.Ignored,
                rig.Receive("{\"type\":\"request\"}").Kind,
                code + " requests"
            );

            rig.OpenSocket();
            True(!rig.Session.IdentifyRejected, code + " does not poison the next socket");
        }

        True(
            TransportSession.RejectionAdvice("unsupported").Contains("Connector Migration"),
            "an unsupported refusal names the pending migration"
        );
        True(
            TransportSession.RejectionAdvice("no_shared_protocol_version").Contains("protocol"),
            "a version refusal says no protocol version is shared"
        );
        True(
            TransportSession.RejectionAdvice("invalid_args").Contains("RegistrationToken"),
            "other refusals point at the tokens"
        );
    }

    private static void AssertAcknowledgementsAreRoutedByVersion()
    {
        Func<string, long, string> ack = (stream, upTo) =>
            "{\"type\":\"eventAck\",\"payload\":{\"streamId\":\""
            + stream
            + "\",\"upTo\":"
            + upTo
            + "}}";
        const string eventError =
            "{\"type\":\"eventError\",\"payload\":{\"streamId\":\"stream-a\",\"seq\":1},\"error\":{\"code\":\"invalid_args\",\"message\":\"bad\"}}";

        var v1 = new SessionRig();
        v1.OpenSocket();
        v1.Accept(AcceptedV1);
        v1.Write(3, true);
        Equal(3, v1.Ledger.InFlightCount, "three events wait for an acknowledgement");

        Equal(InboundKind.EventAck, v1.Receive(ack("stream-a", 2)).Kind, "v1 eventAck");
        Equal(InboundKind.EventAck, v1.Receive(ack("stream-b", 3)).Kind, "foreign eventAck");
        Equal(
            InboundKind.EventAck,
            v1.Receive("{\"type\":\"eventAck\",\"payload\":{}}").Kind,
            "bad eventAck"
        );
        Equal(InboundKind.Pong, v1.Receive("{\"type\":\"pong\"}").Kind, "v1 pong");
        Equal(InboundKind.EventError, v1.Receive(eventError).Kind, "v1 eventError");
        Equal(InboundKind.Request, v1.Receive("{\"type\":\"request\"}").Kind, "request is routed");
        Equal(3, v1.Ledger.InFlightCount, "nothing is acknowledged until the sender applies it");
        v1.Session.ApplyAcknowledgements();
        Equal(1, v1.Ledger.InFlightCount, "ack up to 2 confirms two events, the pong none");

        var v0 = new SessionRig();
        v0.OpenSocket();
        v0.Accept(AcceptedV0);
        v0.Write(2, true);
        Equal(
            InboundKind.Request,
            v0.Receive(ack("stream-a", 2)).Kind,
            "v0 does not know eventAck"
        );
        Equal(InboundKind.Request, v0.Receive(eventError).Kind, "v0 does not know eventError");
        Equal(InboundKind.Pong, v0.Receive("{\"type\":\"pong\"}").Kind, "v0 pong");
        v0.Session.ApplyAcknowledgements();
        Equal(0, v0.Ledger.InFlightCount, "a pong confirms the events written before its ping");

        var stale = new SessionRig();
        stale.OpenSocket();
        stale.Accept(AcceptedV0);
        stale.Write(1, true);
        stale.Session.HandleInbound(stale.Socket - 1, true, "{\"type\":\"pong\"}");
        stale.Session.ApplyAcknowledgements();
        Equal(1, stale.Ledger.InFlightCount, "a pong from an older socket confirms nothing");
    }

    private static void AssertUnconfirmedEventsReplayOnTheNextSocket()
    {
        var v1 = new SessionRig();
        v1.OpenSocket();
        v1.Accept(AcceptedV1);
        v1.Write(2, false);
        Equal(2, v1.Ledger.InFlightCount, "two events are in flight");
        True(!v1.Ledger.ConfirmsByPong, "v1 events are not confirmed by pong");

        JObject first = JObject.Parse(
            v1.Session.WireFrame(
                new OutboundLedger.Entry
                {
                    Json = GameEventFrame,
                    Replayable = true,
                    Seq = 7,
                }
            )
        );
        Equal("stream-a", (string)first["payload"]["streamId"], "v1 events carry the stream");
        Equal(7L, (long)first["payload"]["seq"], "v1 events carry their number");
        Equal(
            "{\"type\":\"pong\"}",
            v1.Session.WireFrame(new OutboundLedger.Entry { Json = "{\"type\":\"pong\"}" }),
            "v1 leaves non-events as they are"
        );

        v1.Session.MarkClosed(out _);
        v1.OpenSocket();
        Equal(2, v1.Accept(AcceptedV1), "v1 replays both unconfirmed events");
        Equal(0, v1.Session.ReplayUnconfirmedOnNewSocket(), "replay happens once per socket");
        Equal(2, v1.Ledger.PendingCount, "the events are back in the backlog");
        Equal(1L, v1.Ledger.PeekHead().Seq, "the oldest event goes first, keeping its number");
        v1.Write(0, true);
        v1.Receive("{\"type\":\"pong\"}");
        v1.Session.ApplyAcknowledgements();
        Equal(2, v1.Ledger.InFlightCount, "a pong does not confirm v1 events");
        v1.Receive("{\"type\":\"eventAck\",\"payload\":{\"streamId\":\"stream-a\",\"upTo\":2}}");
        v1.Session.ApplyAcknowledgements();
        Equal(0, v1.Ledger.InFlightCount, "the eventAck confirms the replayed events");

        var v0 = new SessionRig();
        v0.OpenSocket();
        v0.Accept(AcceptedV0);
        v0.Write(1, false);
        Equal(
            GameEventFrame,
            v0.Session.WireFrame(
                new OutboundLedger.Entry
                {
                    Json = GameEventFrame,
                    Replayable = true,
                    Seq = 1,
                }
            ),
            "v0 events are written unnumbered"
        );
        v0.Session.MarkClosed(out _);
        v0.OpenSocket();
        Equal(1, v0.Accept(AcceptedV0), "v0 replays its unconfirmed event");
        True(v0.Ledger.ConfirmsByPong, "v0 keeps confirming by pong after a replay");
        v0.Write(0, true);
        v0.Receive("{\"type\":\"pong\"}");
        v0.Session.ApplyAcknowledgements();
        Equal(0, v0.Ledger.InFlightCount, "the pong of the new socket confirms the replayed event");
    }

    private static void AssertPublishedEvent(string expectedType, out JObject eventData)
    {
        Equal(
            1,
            WebSocketTransport.Instance.TerminalMessages.Count,
            expectedType + " publishes exactly one frame"
        );
        JObject frame = JObject.Parse(
            JsonConvert.SerializeObject(WebSocketTransport.Instance.TerminalMessages[0])
        );
        Equal("gameEvent", (string)frame["type"], expectedType + " frame type");
        Equal(expectedType, (string)frame["payload"]["type"], expectedType + " event type");
        eventData = (JObject)frame["payload"]["data"];
        True(eventData != null, expectedType + " has event data");
    }

    private static void AssertBanExpiryConversion()
    {
        TimeZoneInfo utcPlusTwo = TimeZoneInfo.CreateCustomTimeZone(
            "Fixture UTC+02",
            TimeSpan.FromHours(2),
            "Fixture UTC+02",
            "Fixture UTC+02"
        );
        DateTimeOffset utcNow = DateTimeOffset.Parse("2026-07-23T20:00:00Z");

        True(
            BanExpiry.TryCreateGameDeadline(
                "2026-07-23T20:15:00Z",
                utcNow,
                utcPlusTwo,
                out DateTime gameDeadline,
                out string error
            ),
            "future Takaro UTC expiry is accepted"
        );
        Equal(string.Empty, error, "accepted expiry has no error");
        Equal(
            new DateTime(2026, 7, 23, 22, 15, 0, DateTimeKind.Unspecified),
            gameDeadline,
            "UTC expiry becomes the game-local wall clock"
        );
        Equal(
            "2026-07-23T20:15:00.0000000Z",
            BanExpiry.ToTakaroUtc(gameDeadline, utcPlusTwo),
            "game-local deadline round-trips to canonical Takaro UTC"
        );

        True(
            !BanExpiry.TryCreateGameDeadline(
                "not-a-timestamp",
                utcNow,
                utcPlusTwo,
                out DateTime invalidDeadline,
                out string invalidError
            ),
            "invalid Takaro expiry is rejected"
        );
        True(!string.IsNullOrEmpty(invalidError), "invalid expiry returns an error");

        True(
            !BanExpiry.TryCreateGameDeadline(
                "2026-07-23T20:00:00Z",
                utcNow,
                utcPlusTwo,
                out DateTime currentDeadline,
                out string currentError
            ),
            "current Takaro expiry is rejected"
        );
        True(!string.IsNullOrEmpty(currentError), "current expiry returns an error");

        True(
            !BanExpiry.TryCreateGameDeadline(
                "2026-07-23T19:59:59Z",
                utcNow,
                utcPlusTwo,
                out DateTime pastDeadline,
                out string pastError
            ),
            "past Takaro expiry is rejected"
        );
        True(!string.IsNullOrEmpty(pastError), "past expiry returns an error");

        foreach (
            string bad in new[]
            {
                "",
                " ",
                "1735689600",
                "10:00",
                "Jan 5 2027",
                "2027-13-45T00:00:00Z",
            }
        )
        {
            True(
                !BanExpiry.TryCreateGameDeadline(
                    bad,
                    utcNow,
                    utcPlusTwo,
                    out DateTime badDeadline,
                    out string badError
                ) && !string.IsNullOrEmpty(badError),
                "expiry '" + bad + "' is rejected, never a permanent ban"
            );
        }

        True(
            BanExpiry.TryCreateGameDeadline(
                "2026-07-23T22:15:00+02:00",
                utcNow,
                utcPlusTwo,
                out DateTime offsetDeadline,
                out string offsetDeadlineError
            ),
            "an expiry with a UTC offset is accepted"
        );
        Equal(
            new DateTime(2026, 7, 23, 22, 15, 0, DateTimeKind.Unspecified),
            offsetDeadline,
            "the UTC offset is honoured"
        );
        True(
            BanExpiry.TryCreateGameDeadline(
                "2026-07-23T20:15:00",
                utcNow,
                utcPlusTwo,
                out DateTime bareDeadline,
                out string bareDeadlineError
            ),
            "an expiry without an offset is accepted"
        );
        Equal(
            new DateTime(2026, 7, 23, 22, 15, 0, DateTimeKind.Unspecified),
            bareDeadline,
            "an expiry without an offset is UTC, not server time"
        );
        True(
            BanExpiry.TryCreateGameDeadline(
                "3021-01-01T00:00:00.000Z",
                utcNow,
                utcPlusTwo,
                out DateTime farDeadline,
                out string farDeadlineError
            ),
            "Takaro's year-3021 permanent ban is accepted"
        );
        Equal(3021, farDeadline.Year, "the year-3021 ban keeps its year");
    }

    private static void AssertBanExpiryKeepsTheSentInstant()
    {
        foreach (string sent in new[] { "2027-01-01T00:00:00.000Z", "2027-01-01T01:00:00+01:00" })
        {
            HandlerProbe.Configure(JValue.CreateNull());
            RequestRouter.Route(
                new JObject
                {
                    ["type"] = "request",
                    ["requestId"] = "fixture-ban-expiry",
                    ["payload"] = new JObject
                    {
                        ["action"] = "banPlayer",
                        ["args"] = new JObject
                        {
                            ["player"] = new JObject { ["gameId"] = "abc" },
                            ["reason"] = "r",
                            ["expiresAt"] = sent,
                        },
                    },
                }.ToString(Formatting.None)
            );
            var parsed = HandlerProbe.ParsedArguments as TakaroBanPlayerArgs;
            True(parsed != null, "banPlayer reaches the handler");
            Equal(sent, parsed.ExpiresAt, "expiresAt reaches the handler as the text Takaro sent");
        }

        HandlerProbe.Configure(JValue.CreateNull());
        RequestRouter.Route(
            "{\"type\":\"request\",\"requestId\":\"fixture-ban-null\",\"payload\":{\"action\":\"banPlayer\",\"args\":{\"player\":{\"gameId\":\"abc\"},\"expiresAt\":null}}}"
        );
        True(
            (HandlerProbe.ParsedArguments as TakaroBanPlayerArgs)?.ExpiresAt == null,
            "a null expiresAt stays null (permanent)"
        );
    }

    private static void AssertLedgerResetForgetsTheOldAccount()
    {
        var ledger = new OutboundLedger(10, 10, "stream-old");
        ledger.RequeueInFlight(1, false);
        ledger.Enqueue("written", true, false);
        ledger.MarkHeadWritten();
        ledger.Enqueue("queued", true, false);
        Equal(1, ledger.InFlightCount, "one event waits for its acknowledgement");
        Equal(1, ledger.PendingCount, "one event waits to be written");

        Equal(2, ledger.Reset(), "a new account drops both");
        Equal(0, ledger.InFlightCount, "nothing stays in flight for the old account");
        Equal(0, ledger.PendingCount, "nothing stays queued for the old account");
        Equal(0, ledger.RequeueInFlight(2, false), "nothing is replayed on the new socket");
        True(ledger.StreamId != "stream-old", "the new account gets a new event stream");

        ledger.Enqueue("new", true, false);
        Equal(1L, ledger.PeekHead().Seq, "the new stream is numbered from 1");
    }

    private static void AssertConsoleCommandOutcomeClassification()
    {
        ConsoleCommandOutcome valid = ConsoleCommandOutcome.FromRawResult(
            "Game version: V3.0.1\nDay 4, 12:00"
        );
        True(valid.Success, "ordinary multiline console output succeeds");
        Equal(
            "Game version: V3.0.1\nDay 4, 12:00",
            valid.RawResult,
            "successful console output remains byte-for-byte unchanged"
        );
        True(valid.ErrorMessage == null, "successful console output omits error message");

        foreach (
            string rawResult in new[]
            {
                "*** ERROR: Unknown command",
                "Command preface\r\n*** ERROR: Native rejection\r\nCommand suffix",
                "Wrong number of arguments, expected 2, found 0.",
                "Invalid value for single argument variant: \"not-a-time\"",
            }
        )
        {
            ConsoleCommandOutcome rejected = ConsoleCommandOutcome.FromRawResult(rawResult);
            True(!rejected.Success, "native failure line rejects console command");
            Equal(rawResult, rejected.RawResult, "rejected console output remains unchanged");
            True(
                rawResult.Contains(rejected.ErrorMessage),
                "rejected console output exposes the first native failure line"
            );
        }

        foreach (
            string rawResult in new[]
            {
                " *** ERROR: indented text is not a native error line",
                "prefix *** ERROR: embedded text is not a native error line",
                "*** Error: matching is ordinal and case-sensitive",
            }
        )
        {
            True(
                ConsoleCommandOutcome.FromRawResult(rawResult).Success,
                "near-match console output remains successful"
            );
        }

        ConsoleCommandOutcome bounded = ConsoleCommandOutcome.FromRawResult(
            "*** ERROR: " + new string('x', 2048)
        );
        True(
            bounded.ErrorMessage.Length <= ConsoleCommandOutcome.MaxErrorMessageLength,
            "native error message is bounded"
        );
    }

    private static void AssertPlayerProximateItemDelivery()
    {
        GameManager.Instance.ResetItemDrops();
        var itemValue = new ItemValue(42, true) { Quality = 3 };
        var player = new EntityPlayer(73, new UnityEngine.Vector3(10.5f, 20.25f, 30.75f));
        var client = new ClientInfo { entityId = 73 };

        True(
            PlayerProximateItemDelivery.Deliver(itemValue, 7, player, client),
            "delivery to a connected player goes into the inventory"
        );

        World world = GameManager.Instance.World;
        Equal(0, GameManager.Instance.ItemDrops.Count, "inventory delivery leaves no ground drop");
        Equal(1, world.Spawned.Count, "delivery spawns exactly one item entity");
        EntityItem spawned = world.Spawned[0];
        EntityCreationData data = spawned.CreationData;
        Equal(42, data.itemStack.itemValue.type, "delivery preserves item type");
        Equal((ushort)3, data.itemStack.itemValue.Quality, "delivery preserves item quality");
        Equal(7, data.itemStack.count, "delivery creates one stack with the requested amount");
        Equal(73, data.belongsPlayerId, "the item entity belongs to the receiving player");
        Equal(10.5f, data.pos.x, "item entity spawns at the player x");
        Equal(30.75f, data.pos.z, "item entity spawns at the player z");
        Equal(1, client.SentPackages.Count, "exactly one package goes to the receiving client");
        var collect = client.SentPackages[0] as NetPackageEntityCollect;
        True(collect != null, "the package is an entity collect");
        Equal(spawned.entityId, collect.EntityId, "collect names the spawned item entity");
        Equal(73, collect.PlayerId, "collect is for the receiving player");
        Equal(1, world.Removed.Count, "the item entity is removed after the collect");
        Equal(spawned.entityId, world.Removed[0], "the removed entity is the spawned one");

        GameManager.Instance.ResetItemDrops();
        True(
            !PlayerProximateItemDelivery.Deliver(itemValue, 2, player, null),
            "without a client the delivery falls back"
        );
        Equal(1, GameManager.Instance.ItemDrops.Count, "fallback drops one stack at the player");
        Equal(2, GameManager.Instance.ItemDrops[0].Stack.count, "fallback keeps the amount");
        Equal(0, world.Spawned.Count, "fallback spawns no collect entity");
    }

    private static void AssertLegacyParityIdentities(JObject legacy)
    {
        foreach (JToken identityCase in (JArray)legacy["identities"])
        {
            string name = (string)identityCase["name"];
            JToken input = identityCase["input"];
            ClientInfo client = new ClientInfo
            {
                CrossplatformId = new PlatformUserIdentifierAbs
                {
                    CombinedString = (string)input["crossplatformId"],
                },
                PlatformId = new PlatformUserIdentifierAbs
                {
                    CombinedString = (string)input["platformId"],
                },
                playerName = (string)input["playerName"],
            };
            var shapes = new Dictionary<string, Takaro.TakaroPlayer>
            {
                { "connected", Takaro.Shared.TransformClientInfoToTakaroPlayer(client) },
                {
                    "event identity",
                    Takaro.Shared.TransformClientInfoToTakaroPlayerIdentity(client)
                },
                {
                    "mirror record",
                    Takaro.Shared.TransformPlayerRecordToTakaroPlayer(
                        Takaro.Shared.BuildPlayerRecord(client)
                    )
                },
            };
            foreach (KeyValuePair<string, Takaro.TakaroPlayer> shape in shapes)
                AssertMatchesLegacyPlayer(
                    JObject.Parse(JsonConvert.SerializeObject(shape.Value)),
                    identityCase,
                    name + " " + shape.Key
                );
        }
    }

    private static void AssertMatchesLegacyPlayer(JObject wire, JToken fixtureCase, string label)
    {
        var legacyKeys = new HashSet<string>();
        var dropped = new HashSet<string>(
            ((JArray)fixtureCase["modDrops"] ?? new JArray()).Select(key => (string)key)
        );
        foreach (JProperty expected in ((JObject)fixtureCase["legacy"]).Properties())
        {
            if (dropped.Contains(expected.Name))
            {
                True(wire[expected.Name] == null, label + " leaves out " + expected.Name);
                continue;
            }
            legacyKeys.Add(expected.Name);
            Equal((string)expected.Value, (string)wire[expected.Name], label + " " + expected.Name);
        }
        foreach (JProperty modOnly in ((JObject)fixtureCase["modOnly"]).Properties())
        {
            legacyKeys.Add(modOnly.Name);
            // The mirror record carries no platformId; only live shapes assert it.
            if (!label.EndsWith("mirror record"))
                Equal(
                    (string)modOnly.Value,
                    (string)wire[modOnly.Name],
                    label + " " + modOnly.Name
                );
        }
        foreach (
            string identityKey in new[]
            {
                "steamId",
                "xboxLiveId",
                "epicOnlineServicesId",
                "platformId",
            }
        )
        {
            if (!legacyKeys.Contains(identityKey))
                True(wire[identityKey] == null, label + " has no " + identityKey);
        }
    }

    private static void AssertLegacyParityBans(JObject legacy)
    {
        foreach (JToken banCase in (JArray)legacy["bans"]["cases"])
        {
            string name = "ban " + (string)banCase["name"];
            Takaro.Persistence.BanRecord record = Takaro.Services.BanIdentity.ToRecord(
                (string)banCase["banId"],
                (string)banCase["crossplatformId"],
                null,
                null,
                "fixture",
                null
            );
            if (banCase["expected"].Type == JTokenType.Null)
            {
                True(record == null, name + " is skipped, as the legacy integration did");
                continue;
            }

            True(record != null, name + " is sent");
            JObject wire = JObject.Parse(
                JsonConvert.SerializeObject(
                    Takaro.Shared.TransformBanRecordToTakaroBan(record).Player
                )
            );
            foreach (JProperty expected in ((JObject)banCase["expected"]).Properties())
                Equal(
                    (string)expected.Value,
                    (string)wire[expected.Name],
                    name + " " + expected.Name
                );
            foreach (
                string identityKey in new[] { "steamId", "xboxLiveId", "epicOnlineServicesId" }
            )
                if (banCase["expected"][identityKey] == null)
                    True(wire[identityKey] == null, name + " has no " + identityKey);
            True(
                !((string)wire["gameId"]).StartsWith("Steam_")
                    && !((string)wire["gameId"]).StartsWith("XBL_")
                    && !((string)wire["gameId"]).StartsWith("EOS_"),
                name + " gameId is a bare EOS id"
            );
            True(record.Name == null, name + " gets no invented name");
        }

        JToken legacyOnly = legacy["bans"]["legacyResult"][0];
        Takaro.Persistence.BanRecord eosRecord = Takaro.Services.BanIdentity.ToRecord(
            "EOS_" + (string)legacyOnly["gameId"],
            null,
            null,
            null,
            null,
            null
        );
        True(eosRecord.Name == null, "unnamed EOS ban keeps no name");
    }

    private static void AssertLegacyParityGiveQuality(JObject legacy)
    {
        foreach (JToken giveCase in (JArray)legacy["giveItem"]["cases"])
        {
            string name = "give " + (string)giveCase["name"];
            GameManager.Instance.ResetGiveItemFixture();
            AssertGiveItemTerminal(
                GiveItemArgs(
                    "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                    "resourceWood",
                    2,
                    (string)giveCase["quality"]
                ),
                WebSocketMessage.MessageTypes.Response,
                name
            );
            ushort delivered = GameManager
                .Instance
                .World
                .Spawned[0]
                .CreationData
                .itemStack
                .itemValue
                .Quality;
            Equal((ushort)(int)giveCase["expected"], delivered, name + " matches the legacy give");
        }

        foreach (string quality in new[] { null, "", "4" })
        {
            GameManager.Instance.ResetGiveItemFixture();
            ItemClass.list[42] = new ItemClass { HasSubItems = true };
            AssertGiveItemTerminal(
                GiveItemArgs("f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0", "resourceWood", 1, quality),
                WebSocketMessage.MessageTypes.Response,
                "give sub-item quality " + (quality ?? "absent")
            );
            ItemValue delivered = GameManager
                .Instance
                .World
                .Spawned[0]
                .CreationData
                .itemStack
                .itemValue;
            Equal(
                quality == "4" ? (ushort)4 : Constants.cItemMaxQuality,
                delivered.Modifications[0].Quality,
                "sub-item modification quality for " + (quality ?? "absent")
            );
        }
    }

    private static void AssertLegacyParityEntityKilled(JObject legacy)
    {
        Takaro.TakaroPlayer killer = new Takaro.TakaroPlayer
        {
            GameId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
        };
        foreach (JToken killCase in (JArray)legacy["entityKilled"])
        {
            string className = (string)killCase["entityClassName"];
            string name = Takaro.Shared.EntityKillName(className, "Zombie");
            Equal((string)killCase["expected"], name, "entity kill name for " + className);
            if (killCase["localizedName"] != null)
                True(
                    name != (string)killCase["localizedName"],
                    "entity kill is not the localized name"
                );

            WebSocketTransport.Instance.TerminalMessages.Clear();
            GameEventPublisher.SendEntityKilled(killer, name, null);
            AssertPublishedEvent("entity-killed", out JObject published);
            Equal(className, (string)published["entity"], "published entity for " + className);
        }

        Equal("zombie", Takaro.Shared.EntityKillName(null, "Zombie"), "unnamed zombie fallback");
        Equal("animal", Takaro.Shared.EntityKillName("", "Animal"), "unnamed animal fallback");
    }

    private static void AssertLegacyParityChatChannels(JObject legacy)
    {
        JObject expected = (JObject)legacy["chatChannels"]["expected"];
        var allowed = new HashSet<string>(legacy["chatChannels"]["allowed"].Values<string>());
        foreach (EChatType type in Enum.GetValues(typeof(EChatType)))
        {
            string channel = GameEventPublisher.ChatChannelFor(type);
            Equal((string)expected[type.ToString()], channel, "chat channel for " + type);
            True(allowed.Contains(channel), "chat channel " + channel + " is one Takaro accepts");
        }
        Equal(
            (string)expected["other"],
            GameEventPublisher.ChatChannelFor((EChatType)99),
            "unknown chat type maps to global"
        );

        WebSocketTransport.Instance.TerminalMessages.Clear();
        WebSocketTransport.Instance.ProtocolVersion = 1;
        GameEventPublisher.SendChatMessage(
            new ClientInfo
            {
                CrossplatformId = new PlatformUserIdentifierAbs
                {
                    CombinedString = "EOS_f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                },
                PlatformId = new PlatformUserIdentifierAbs
                {
                    CombinedString = "Steam_f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                },
                playerName = "Fixture Player",
            },
            (EChatType)99,
            1,
            "hello",
            null,
            new UnityEngine.Vector3(12.4f, 34.6f, -56.2f)
        );
        AssertPublishedEvent("chat-message", out JObject chat);
        Equal("global", (string)chat["channel"], "unknown chat type is published as global");
        Equal(12, (int)chat["position"]["x"], "chat carries the sender's live x position");
        Equal(35, (int)chat["position"]["y"], "chat carries the sender's live y position");
        Equal(-56, (int)chat["position"]["z"], "chat carries the sender's live z position");
        WebSocketTransport.Instance.ProtocolVersion = 0;

        WebSocketTransport.Instance.TerminalMessages.Clear();
        GameEventPublisher.SendChatMessage(
            new ClientInfo
            {
                CrossplatformId = new PlatformUserIdentifierAbs
                {
                    CombinedString = "EOS_fixture-player",
                },
                playerName = "Fixture Player",
            },
            EChatType.Global,
            1,
            "legacy",
            null,
            new UnityEngine.Vector3(12f, 34f, -56f)
        );
        AssertPublishedEvent("chat-message", out JObject legacyChat);
        True(legacyChat["position"] == null, "protocol v0 chat omits the new position field");
    }

    private static void AssertPushedPositions()
    {
        var capability = ProtocolHandshake
            .BuildCapabilityManifest(RequestRouter.SupportedActions)
            .Single(c => (string)c["name"] == "events.player-positions");
        Equal(
            3,
            (int)((Dictionary<string, object>)capability["parameters"])["intervalSeconds"],
            "position push interval matches the sampler"
        );

        var transport = WebSocketTransport.Instance;
        transport.TerminalMessages.Clear();
        transport.CanPushPositions = false;
        var positions = new List<PlayerPositionEntry>
        {
            new PlayerPositionEntry
            {
                GameId = "fixture-player",
                Position = new TakaroPosition
                {
                    X = 12,
                    Y = 34,
                    Z = -56,
                },
            },
        };
        GameEventPublisher.SendPlayerPositions(positions);
        Equal(
            0,
            transport.TerminalMessages.Count,
            "v0 or disconnected sessions do not queue positions"
        );

        transport.CanPushPositions = true;
        GameEventPublisher.SendPlayerPositions(positions);
        AssertPublishedEvent("player-positions", out JObject data);
        Equal(
            "fixture-player",
            (string)data["positions"][0]["gameId"],
            "position uses stable game id"
        );
        Equal(12, (int)data["positions"][0]["position"]["x"], "position x is sent");
        Equal(34, (int)data["positions"][0]["position"]["y"], "position y is sent");
        Equal(-56, (int)data["positions"][0]["position"]["z"], "position z is sent");
        True(DateTime.TryParse((string)data["timestamp"], out _), "batch carries an ISO timestamp");

        transport.TerminalMessages.Clear();
        GameEventPublisher.SendPlayerPositions(
            new List<PlayerPositionEntry>(new PlayerPositionEntry[1001])
        );
        Equal(0, transport.TerminalMessages.Count, "oversized batch is not emitted");
        transport.CanPushPositions = false;
    }

    private static void AssertGiveItemProductionValidationAndCardinality()
    {
        GameManager.Instance.ResetGiveItemFixture();

        AssertGiveItemTerminal(
            GiveItemArgs("missing-player", "resourceWood", 2, "1"),
            WebSocketMessage.MessageTypes.Error,
            "invalid player"
        );
        AssertGiveItemTerminal(
            GiveItemArgs("f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0", "missing-item", 2, "1"),
            WebSocketMessage.MessageTypes.Error,
            "invalid item"
        );
        AssertGiveItemTerminal(
            GiveItemArgs("f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0", "resourceWood", 0, "1"),
            WebSocketMessage.MessageTypes.Error,
            "invalid amount"
        );
        AssertGiveItemTerminal(
            GiveItemArgs("f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0", "resourceWood", 2, "999"),
            WebSocketMessage.MessageTypes.Error,
            "invalid quality"
        );
        AssertGiveItemTerminal(
            GiveItemArgs("f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0", "resourceWood", 2, "1"),
            WebSocketMessage.MessageTypes.Response,
            "valid giveItem"
        );
        Equal(0, GameManager.Instance.ItemDrops.Count, "valid giveItem leaves no ground drop");
        Equal(
            1,
            GameManager.Instance.World.Spawned.Count,
            "valid giveItem spawns one collect entity"
        );
        Equal(
            2,
            GameManager.Instance.World.Spawned[0].CreationData.itemStack.count,
            "valid giveItem preserves amount"
        );
        Equal(
            1,
            ConnectionManager.Instance.Clients.FixtureClient.SentPackages.Count,
            "valid giveItem tells the receiving client to collect it"
        );
    }

    private static TakaroGiveItemArgs GiveItemArgs(
        string gameId,
        string item,
        int amount,
        string quality
    )
    {
        return new TakaroGiveItemArgs
        {
            Player = new TakaroPlayerReference { GameId = gameId },
            Item = item,
            Amount = amount,
            Quality = quality,
        };
    }

    private static void AssertGiveItemTerminal(
        TakaroGiveItemArgs args,
        string expectedType,
        string description
    )
    {
        WebSocketTransport.Instance.TerminalMessages.Clear();
        GameManager.Instance.ResetItemDrops();
        string requestId = "give-item-" + description.Replace(" ", "-");

        GiveItemHandler.Handle(requestId, args).GetAwaiter().GetResult();

        Equal(
            1,
            WebSocketTransport.Instance.TerminalMessages.Count,
            description + " has exactly one terminal response"
        );
        WebSocketMessage terminal = WebSocketTransport.Instance.TerminalMessages[0];
        Equal(expectedType, terminal.Type, description + " terminal type");
        Equal(requestId, terminal.RequestId, description + " preserves requestId");
        if (expectedType == WebSocketMessage.MessageTypes.Response)
        {
            JObject serialized = JObject.Parse(JsonConvert.SerializeObject(terminal));
            True(serialized["payload"].Type == JTokenType.Null, description + " payload is null");
        }
    }

    private static void AssertResponseSerialization(JObject fixture)
    {
        JObject nullResponse = JObject.Parse(
            JsonConvert.SerializeObject(WebSocketMessage.CreateResponse("fixture-request", null))
        );
        Equal("response", (string)nullResponse["type"], "response type");
        Equal("fixture-request", (string)nullResponse["requestId"], "response requestId");
        True(nullResponse["payload"].Type == JTokenType.Null, "null payload stays JSON null");

        Takaro.TakaroPlayer player = Takaro.Shared.TransformPlayerRecordToTakaroPlayer(
            new Takaro.Persistence.PlayerRecord
            {
                GameId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                Name = "Fixture Player",
                Ping = 42,
                SteamId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                EpicOnlineServicesId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
            }
        );
        JToken playerResponse = JToken.Parse(
            JsonConvert.SerializeObject(WebSocketMessage.CreateResponse("fixture-request", player))
        );
        JToken expectedPlayerResponse = Function(fixture, "getPlayer")["response"];
        TokenEqual(expectedPlayerResponse, playerResponse, "complete getPlayer response fixture");

        Takaro.TakaroPlayer connectedPlayer = Takaro.Shared.TransformClientInfoToTakaroPlayer(
            new ClientInfo
            {
                CrossplatformId = new PlatformUserIdentifierAbs
                {
                    CombinedString = "EOS_f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                },
                PlatformId = new PlatformUserIdentifierAbs
                {
                    CombinedString = "Steam_f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                },
                playerName = "Fixture Player",
                ping = 42,
            }
        );
        JToken connectedPlayerResponse = JToken.Parse(
            JsonConvert.SerializeObject(
                WebSocketMessage.CreateResponse("fixture-request", connectedPlayer)
            )
        );
        TokenEqual(
            expectedPlayerResponse,
            connectedPlayerResponse,
            "complete connected-player response fixture"
        );

        Takaro.TakaroBan ban = Takaro.Shared.TransformBanRecordToTakaroBan(
            new Takaro.Persistence.BanRecord
            {
                GameId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                Name = "Fixture Player",
                SteamId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                EpicOnlineServicesId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                Reason = "qualification fixture",
                ExpiresAt = "2030-01-01T00:00:00Z",
            }
        );
        JToken banResponse = JToken.Parse(
            JsonConvert.SerializeObject(
                WebSocketMessage.CreateResponse("fixture-request", new[] { ban })
            )
        );
        JToken expectedBanResponse = Function(fixture, "listBans")["response"];
        TokenEqual(expectedBanResponse, banResponse, "complete nested ban response fixture");

        Equal(
            "steam:f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
            Takaro.Shared.PlatformIdFromIdentifiers(
                "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                null,
                "fixture-eos"
            ),
            "Steam native identifier has priority"
        );
        Equal(
            "xbox:f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
            Takaro.Shared.PlatformIdFromIdentifiers(
                null,
                "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                "fixture-eos"
            ),
            "Xbox native identifier is normalized"
        );
        Equal(
            "eos:fixture-eos",
            Takaro.Shared.PlatformIdFromIdentifiers(null, null, "fixture-eos"),
            "EOS cross-platform identifier is the fallback"
        );
        Equal(
            "steam:f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
            Takaro
                .Shared.TransformPlayerRecordToTakaroPlayer(
                    new Takaro.Persistence.PlayerRecord
                    {
                        GameId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                        Name = "Fixture Player",
                        SteamId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                        EpicOnlineServicesId = "fixture-eos",
                    }
                )
                .PlatformId,
            "PlayerRecord native identifier maps to platformId"
        );
        Equal(
            "steam:f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
            Takaro
                .Shared.TransformClientInfoToTakaroPlayer(
                    new ClientInfo
                    {
                        CrossplatformId = new PlatformUserIdentifierAbs
                        {
                            CombinedString = "EOS_fixture-eos",
                        },
                        PlatformId = new PlatformUserIdentifierAbs
                        {
                            CombinedString = "Steam_f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                        },
                        playerName = "Fixture Player",
                    }
                )
                .PlatformId,
            "ClientInfo native identifier maps to platformId"
        );
    }

    private static void AssertNestedArgumentParsing()
    {
        const string giveJson =
            "{\"player\":{\"gameId\":\"f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0\"},\"item\":\"resourceWood\",\"amount\":2,\"quality\":\"1\"}";
        TakaroGiveItemArgs give = WebSocketArgs<TakaroGiveItemArgs>.Parse(giveJson);
        Equal(
            "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
            give.Player.GameId,
            "giveItem nested player JSON string"
        );
        Equal("resourceWood", give.Item, "giveItem item JSON string");
        Equal(2, give.Amount, "giveItem amount JSON string");

        JObject messageObject = JObject.Parse(
            "{\"message\":\"fixture\",\"opts\":{\"recipient\":{\"gameId\":\"f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0\"},\"senderNameOverride\":\"Bot\"}}"
        );
        TakaroSendMessageArgs message = WebSocketArgs<TakaroSendMessageArgs>.Parse(messageObject);
        Equal(
            "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
            message.Opts.Recipient.GameId,
            "sendMessage nested recipient JObject"
        );
        Equal("Bot", message.Opts.SenderNameOverride, "sendMessage sender override JObject");

        var directUnban = new Dictionary<string, object>
        {
            { "gameId", "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0" },
        };
        TakaroUnbanPlayerArgs unban = WebSocketArgs<TakaroUnbanPlayerArgs>.Parse(directUnban);
        Equal("f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0", unban.GameId, "unban direct gameId dictionary");
    }

    private static void AssertProductionNotFoundReadSemantics()
    {
        AssertSingleTerminalError(
            () => ReadHandlers.GetPlayer("fixture-missing-player", "missing-player"),
            "missing getPlayer"
        );
        AssertSingleTerminalError(
            () => ReadHandlers.GetPlayerLocation("fixture-missing-location", "missing-player"),
            "missing getPlayerLocation"
        );
        AssertSingleTerminalPayload(
            () => ReadHandlers.GetPlayerInventory("fixture-missing-inventory", "missing-player"),
            new JArray(),
            "missing getPlayerInventory"
        );
        AssertSingleTerminalPayload(
            () => ReadHandlers.GetPlayerProgression("fixture-missing-tracks", "missing-player"),
            JValue.CreateNull(),
            "getPlayerProgression answers null for an unknown player"
        );
        AssertSingleTerminalPayload(
            () => ReadHandlers.GetPlayerProgression("fixture-no-tracks", "known-no-tracks"),
            new JArray(),
            "getPlayerProgression answers [] for a known player without tracks"
        );
    }

    // gettakaro/connectors#756: a V 3.2 zip on a V 3.4 server answered getPlayerInventory
    // with [] forever, and Takaro recorded every item of every player as removed.
    private static void AssertBuildTargetMatching()
    {
        Equal("3.4.0.b9", BuildTarget.ParseRuntime("V 3.4.0 (b9)"), "runtime build parses");
        Equal("3.2.0.b10", BuildTarget.ParseRuntime("V 3.2.0 (b10)"), "runtime build parses b10");
        Equal(null, BuildTarget.ParseRuntime("Alpha 21"), "an unknown build string is null");
        Equal(1, BuildTarget.ApiGeneration("3.2.0.b10"), "V 3.2 is the old player-data API");
        Equal(2, BuildTarget.ApiGeneration("3.3.0.b18"), "V 3.3 is the new player-data API");
        Equal(2, BuildTarget.ApiGeneration("4.0.0.b1"), "V 4 is the new player-data API");
        Equal(BuildTarget.Match.Exact, BuildTarget.Compare("3.4.0.b9", "3.4.0.b9"), "same build");
        Equal(
            BuildTarget.Match.SameApi,
            BuildTarget.Compare("3.4.0.b6", "3.4.0.b9"),
            "other build, same API"
        );
        Equal(
            BuildTarget.Match.WrongApi,
            BuildTarget.Compare("3.2.0.b10", "3.4.0.b9"),
            "V 3.2 build on V 3.4"
        );
        Equal(
            BuildTarget.Match.WrongApi,
            BuildTarget.Compare("3.3.0.b18", "3.2.0.b10"),
            "V 3.3 build on V 3.2"
        );
        Equal(BuildTarget.Match.Unknown, BuildTarget.Compare(null, "3.4.0.b9"), "unstamped build");

        BuildTarget.Configure("3.2.0.b10", "V 3.4.0 (b9)");
        Equal(BuildTarget.Match.WrongApi, BuildTarget.Result, "configured mismatch");
        Equal(
            "0.7.1+3.2.0.b10",
            BuildTarget.VersionWithBuild("0.7.1"),
            "version carries the build"
        );
        True(
            GameProfile.IsStrictSemver(BuildTarget.VersionWithBuild("0.7.1")),
            "version with build is semver"
        );
        Equal(
            "0.7.1+x",
            BuildTarget.VersionWithBuild("0.7.1+x"),
            "existing build metadata is kept"
        );
        string problem = BuildTarget.StartupProblem();
        True(
            problem.Contains("V 3.2.0 b10")
                && problem.Contains("V 3.4.0 b9")
                && problem.Contains("takaro-7d2d-mod-3.4.0.b9-"),
            "the startup error names both builds and the zip to install"
        );

        BuildTarget.Configure("3.4.0.b6", "V 3.4.0 (b9)");
        True(BuildTarget.StartupProblem().Contains("not checked"), "a same-API build only warns");
        BuildTarget.Configure("3.4.0.b9", "V 3.4.0 (b9)");
        Equal(null, BuildTarget.StartupProblem(), "the exact build is quiet");
        BuildTarget.Configure(null, "V 3.4.0 (b9)");
        Equal(
            "0.7.1",
            BuildTarget.VersionWithBuild("0.7.1"),
            "an unstamped build keeps the plain version"
        );
        Equal(
            null,
            BuildTarget.ReadStamp(typeof(BuildTarget).Assembly),
            "the harness assembly carries no stamp"
        );
    }

    private static void AssertWrongBuildInventoryFailsLoudly()
    {
        StateMirror.Instance.InventoryUnsupportedReason = "Wrong Takaro mod build: test";
        try
        {
            AssertSingleTerminalError(
                () =>
                    ReadHandlers.GetPlayerInventory(
                        "fixture-wrong-build-inventory",
                        "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0"
                    ),
                "getPlayerInventory on the wrong build"
            );
            JObject serialized = JObject.Parse(
                JsonConvert.SerializeObject(WebSocketTransport.Instance.TerminalMessages[0])
            );
            Equal(
                "Wrong Takaro mod build: test",
                (string)serialized["payload"]["error"],
                "the inventory error carries the reason"
            );
        }
        finally
        {
            StateMirror.Instance.InventoryUnsupportedReason = null;
        }
    }

    private static void AssertSingleTerminalError(Action invoke, string description)
    {
        HandlerProbe.Configure(JValue.CreateNull());
        invoke();
        Equal(
            1,
            WebSocketTransport.Instance.TerminalMessages.Count,
            description + " has exactly one terminal response"
        );
        WebSocketMessage terminal = WebSocketTransport.Instance.TerminalMessages[0];
        Equal(WebSocketMessage.MessageTypes.Error, terminal.Type, description + " is an error");
        JObject serialized = JObject.Parse(JsonConvert.SerializeObject(terminal));
        True(
            !string.IsNullOrEmpty((string)serialized["payload"]["error"]),
            description + " explains the failure"
        );
    }

    private static void AssertSingleTerminalPayload(
        Action invoke,
        JToken expectedPayload,
        string description
    )
    {
        HandlerProbe.Configure(JValue.CreateNull());
        invoke();
        Equal(
            1,
            WebSocketTransport.Instance.TerminalMessages.Count,
            description + " has exactly one terminal response"
        );
        WebSocketMessage terminal = WebSocketTransport.Instance.TerminalMessages[0];
        Equal(
            WebSocketMessage.MessageTypes.Response,
            terminal.Type,
            description + " is a response"
        );
        JObject serialized = JObject.Parse(JsonConvert.SerializeObject(terminal));
        TokenEqual(expectedPayload, serialized["payload"], description + " payload semantics");
    }

    private static void AssertWorldDtoSerialization(JObject fixture)
    {
        var entity = new Takaro.TakaroEntity
        {
            Code = "zombieArlene",
            Name = "Arlene",
            Description = "Hostile zombie",
            Type = "hostile",
            Metadata = new Dictionary<string, object> { { "source", "7d2d" } },
        };
        JToken entityResponse = JToken.Parse(
            JsonConvert.SerializeObject(
                WebSocketMessage.CreateResponse("fixture-request", new[] { entity })
            )
        );
        TokenEqual(
            Function(fixture, "listEntities")["response"],
            entityResponse,
            "complete listEntities response fixture"
        );

        var location = new Takaro.TakaroLocation
        {
            Code = "army_camp_01@100,50,200:r1",
            Name = "Fort Camo",
            Position = new Takaro.TakaroPosition
            {
                X = 130,
                Y = 64,
                Z = 226,
            },
            SizeX = 61,
            SizeY = 28,
            SizeZ = 53,
            Metadata = new Dictionary<string, object>
            {
                { "prefab", "army_camp_01" },
                { "rotation", 1 },
                { "positionAnchor", "centre" },
            },
        };
        JToken locationResponse = JToken.Parse(
            JsonConvert.SerializeObject(
                WebSocketMessage.CreateResponse("fixture-request", new[] { location })
            )
        );
        JToken expectedLocationResponse = Function(fixture, "listLocations")["response"];
        TokenEqual(
            expectedLocationResponse,
            locationResponse,
            "complete rectangular listLocations response fixture"
        );
        JObject locationPayload = (JObject)locationResponse["payload"][0];
        True(locationPayload["position"] != null, "location has nested position");
        True(locationPayload["radius"] == null, "rectangular location omits radius");
        True(locationPayload["sizeX"] != null, "rectangular location has sizeX");
        True(locationPayload["sizeY"] != null, "rectangular location has sizeY");
        True(locationPayload["sizeZ"] != null, "rectangular location has sizeZ");
    }

    private static void AssertRouterParsingAndCardinality(JObject fixture)
    {
        JArray functions = (JArray)fixture["functions"];
        Equal(18, functions.Count, "fixture function count");

        var successRoutes = new HashSet<string>();
        foreach (JObject function in functions)
        {
            string action = (string)function["name"];
            foreach (JObject argumentCase in (JArray)function["argumentCases"])
            {
                string caseName = (string)argumentCase["name"];
                if (caseName != "object" && caseName != "json-string")
                    continue;

                JToken expectedPayload =
                    argumentCase["responsePayload"] ?? function["response"]["payload"];
                HandlerProbe.Configure(expectedPayload);

                var request = new JObject
                {
                    ["type"] = "request",
                    ["requestId"] = "fixture-request",
                    ["payload"] = new JObject
                    {
                        ["action"] = action,
                        ["args"] = argumentCase["value"].DeepClone(),
                    },
                };
                RequestRouter.Route(request.ToString(Formatting.None));

                Equal(
                    1,
                    WebSocketTransport.Instance.TerminalMessages.Count,
                    action + "/" + caseName + " has exactly one terminal response"
                );
                if (HandlerProbe.Actions.Count == 0)
                {
                    Equal(
                        0,
                        HandlerProbe.Actions.Count,
                        action + "/" + caseName + " bypasses the fake action-handler probe"
                    );
                    Equal(
                        WebSocketMessage.MessageTypes.Response,
                        WebSocketTransport.Instance.TerminalMessages[0].Type,
                        action + "/" + caseName + " reaches the production read handler"
                    );
                    Equal(
                        "fixture-request",
                        WebSocketTransport.Instance.TerminalMessages[0].RequestId,
                        action + "/" + caseName + " preserves request correlation"
                    );
                    if (((JObject)function["args"]).Count > 0)
                    {
                        JObject terminal = JObject.Parse(
                            JsonConvert.SerializeObject(
                                WebSocketTransport.Instance.TerminalMessages[0]
                            )
                        );
                        True(
                            terminal["payload"].Type != JTokenType.Null,
                            action + "/" + caseName + " passes the fixture player argument"
                        );
                    }
                    successRoutes.Add(action);
                    continue;
                }

                Equal(1, HandlerProbe.Actions.Count, action + "/" + caseName + " delegates once");
                Equal(
                    action,
                    HandlerProbe.Actions[0],
                    action + "/" + caseName + " delegates correctly"
                );
                if (
                    ((JObject)function["args"]).Count > 0
                    && (caseName == "object" || caseName == "json-string")
                )
                {
                    True(
                        HandlerProbe.ParsedArguments != null,
                        action + "/" + caseName + " reaches the handler with parsed arguments"
                    );
                }
                Equal(
                    WebSocketMessage.MessageTypes.Response,
                    WebSocketTransport.Instance.TerminalMessages[0].Type,
                    action + "/" + caseName + " returns one response at the router seam"
                );

                if (caseName == "object" || caseName == "json-string")
                    successRoutes.Add(action);
            }
        }
        Equal(18, successRoutes.Count, "all 18 valid function routes exercise the router seam");

        foreach (
            string action in new[]
            {
                "getPlayer",
                "getPlayerLocation",
                "getPlayerInventory",
                "getPlayerProgression",
            }
        )
        {
            HandlerProbe.Configure(JValue.CreateNull());
            var invalidRequest = new JObject
            {
                ["type"] = "request",
                ["requestId"] = "fixture-request",
                ["payload"] = new JObject { ["action"] = action, ["args"] = new JObject() },
            };
            RequestRouter.Route(invalidRequest.ToString(Formatting.None));
            Equal(0, HandlerProbe.Actions.Count, action + " rejects a missing gameId");
            Equal(
                1,
                WebSocketTransport.Instance.TerminalMessages.Count,
                action + " emits exactly one terminal error"
            );
            Equal(
                WebSocketMessage.MessageTypes.Error,
                WebSocketTransport.Instance.TerminalMessages[0].Type,
                action + " emits an error response"
            );
        }
    }

    private static void AssertControlFramesDoNotEnterRequestDispatch()
    {
        HandlerProbe.Configure(JValue.CreateNull());
        RequestRouter.Route(
            "{\"type\":\"pong\",\"requestId\":\"fixture-heartbeat\",\"payload\":{\"timestamp\":\"2030-01-01T00:00:00Z\"}}"
        );
        Equal(0, HandlerProbe.Actions.Count, "pong does not dispatch an action");
        Equal(
            0,
            WebSocketTransport.Instance.TerminalMessages.Count,
            "pong does not emit a terminal response"
        );

        HandlerProbe.Configure(JValue.CreateNull());
        RequestRouter.Route(
            "{\"type\":\"request\",\"requestId\":\"fixture-malformed\",\"payload\":{}}"
        );
        Equal(0, HandlerProbe.Actions.Count, "malformed request does not dispatch an action");
        Equal(
            1,
            WebSocketTransport.Instance.TerminalMessages.Count,
            "malformed request emits exactly one terminal response"
        );
        Equal(
            WebSocketMessage.MessageTypes.Error,
            WebSocketTransport.Instance.TerminalMessages[0].Type,
            "malformed request emits an error response"
        );

        HandlerProbe.Configure(JValue.CreateNull());
        RequestRouter.Route(
            "{\"type\":\"request\",\"requestId\":\"fixture-valid\",\"payload\":{\"action\":\"testReachability\",\"args\":{}}}"
        );
        Equal(0, HandlerProbe.Actions.Count, "valid read request uses the production handler");
        Equal(
            1,
            WebSocketTransport.Instance.TerminalMessages.Count,
            "valid request emits exactly one terminal response"
        );
        Equal(
            WebSocketMessage.MessageTypes.Response,
            WebSocketTransport.Instance.TerminalMessages[0].Type,
            "valid request emits a response"
        );
    }

    private static void AssertProtocolErrorsAreBoundedAndSafe()
    {
        const string secret = "fixture-registration-secret";
        LogService.Instance.Messages.Clear();
        HandlerProbe.Configure(JValue.CreateNull());
        RequestRouter.Route(
            "{\"type\":\"error\",\"requestId\":\"fixture-error\",\"payload\":{\"message\":\"first\\nsecond\",\"registrationToken\":\""
                + secret
                + "\"}}"
        );

        Equal(0, HandlerProbe.Actions.Count, "protocol error does not dispatch an action");
        Equal(
            0,
            WebSocketTransport.Instance.TerminalMessages.Count,
            "protocol error does not emit a terminal response"
        );
        Equal(1, LogService.Instance.Messages.Count, "protocol error emits one diagnostic");
        string diagnostic = LogService.Instance.Messages[0];
        True(diagnostic.Contains("fixture-error"), "protocol diagnostic preserves correlation");
        True(diagnostic.Contains("first second"), "protocol diagnostic normalizes newlines");
        True(!diagnostic.Contains(secret), "protocol diagnostic omits token value");
        True(!diagnostic.Contains("registrationToken"), "protocol diagnostic omits payload fields");

        LogService.Instance.Messages.Clear();
        HandlerProbe.Configure(JValue.CreateNull());
        RequestRouter.Route(
            JsonConvert.SerializeObject(
                new { type = "error", payload = new { message = new string('x', 2048) } }
            )
        );
        Equal(1, LogService.Instance.Messages.Count, "uncorrelated protocol error is logged");
        True(
            LogService.Instance.Messages[0].Length <= ProtocolDiagnostics.MaxMessageLength + 64,
            "protocol diagnostic is bounded"
        );
    }

    private static void AssertRawRequestsAreNotLogged()
    {
        const string secret = "fixture-registration-secret";
        LogService.Instance.Messages.Clear();
        HandlerProbe.Configure(JValue.CreateNull());
        RequestRouter.Route(
            "{\"type\":\"request\",\"requestId\":\"fixture-request\",\"payload\":{\"action\":\"testReachability\",\"args\":\"{\\\"registrationToken\\\":\\\""
                + secret
                + "\\\"}\"}}"
        );
        foreach (string line in LogService.Instance.Messages)
        {
            True(!line.Contains(secret), "request log omits token value");
            True(!line.Contains("registrationToken"), "request log omits raw args");
        }
        True(LogService.Instance.Messages.Count > 0, "request emits metadata-only log");
        Equal(
            1,
            WebSocketTransport.Instance.TerminalMessages.Count,
            "metadata-only request has one terminal response"
        );
    }

    private static void AssertCorrelatedMalformedRequestsTerminate()
    {
        foreach (
            string request in new[]
            {
                "{\"type\":\"request\",\"requestId\":\"fixture-request\",\"payload\":null}",
                "{\"type\":\"request\",\"requestId\":\"fixture-request\",\"payload\":\"invalid\"}",
                "{\"type\":\"request\",\"requestId\":\"fixture-request\",\"payload\":{}}",
                "{\"type\":\"request\",\"requestId\":\"fixture-request\",\"payload\":{\"action\":\"\"}}",
            }
        )
        {
            HandlerProbe.Configure(JValue.CreateNull());
            RequestRouter.Route(request);
            Equal(
                1,
                WebSocketTransport.Instance.TerminalMessages.Count,
                "correlated malformed request has one terminal response"
            );
            Equal(
                WebSocketMessage.MessageTypes.Error,
                WebSocketTransport.Instance.TerminalMessages[0].Type,
                "correlated malformed request returns an error"
            );
        }
    }

    /// <summary>
    /// getMapInfo must always satisfy Takaro's MapInfoDTO. The shipped 0.1.3
    /// build had no handler at all, so Takaro validated the router's error reply
    /// and failed on "property enabled has failed ... isBoolean".
    /// </summary>
    private static void AssertMapCatalog()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "takaro-map-" + Guid.NewGuid().ToString("N")
        );

        // No tile cache at all (web dashboard disabled, the common case).
        Dictionary<string, object> disabled = MapCatalog.BuildMapInfo(
            Path.Combine(root, "missing"),
            6144,
            256,
            6144
        );
        AssertMapInfoShape(disabled, "map info without a tile cache");
        Equal(false, (bool)disabled["enabled"], "missing tile cache reports enabled=false");
        Equal(
            MapCatalog.FallbackMaxZoom,
            (int)disabled["maxZoom"],
            "missing tile cache still reports a usable maxZoom"
        );
        Equal(6144, (int)disabled["mapSizeX"], "map info echoes the world extent X");
        Equal(256, (int)disabled["mapSizeY"], "map info echoes the world extent Y");
        Equal(6144, (int)disabled["mapSizeZ"], "map info echoes the world extent Z");
        Equal(
            MapCatalog.TileBlockSize,
            (int)disabled["mapBlockSize"],
            "map info reports the tile block size"
        );

        Dictionary<string, object> nullRoot = MapCatalog.BuildMapInfo(null, -5, -5, -5);
        AssertMapInfoShape(nullRoot, "map info with an unresolved save directory");
        Equal(false, (bool)nullRoot["enabled"], "unresolved save dir reports enabled=false");
        Equal(0, (int)nullRoot["mapSizeX"], "negative world extent is clamped to zero");

        // A real tile cache.
        string mapRoot = Path.Combine(root, "map");
        Directory.CreateDirectory(Path.Combine(mapRoot, "3", "-2"));
        Directory.CreateDirectory(Path.Combine(mapRoot, "notazoom"));
        byte[] png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01 };
        File.WriteAllBytes(Path.Combine(mapRoot, "3", "-2", "7.png"), png);

        try
        {
            Dictionary<string, object> enabled = MapCatalog.BuildMapInfo(mapRoot, 8192, 256, 8192);
            AssertMapInfoShape(enabled, "map info with a tile cache");
            Equal(true, (bool)enabled["enabled"], "present tile cache reports enabled=true");
            Equal(3, (int)enabled["maxZoom"], "maxZoom is the highest numeric zoom directory");

            int discovered;
            True(
                MapCatalog.TryInspect(mapRoot, out discovered),
                "tile cache with numeric zoom directories is usable"
            );
            Equal(3, discovered, "non-numeric zoom directories are ignored");

            string tile = MapCatalog.TryReadTileBase64(mapRoot, 3, -2, 7);
            Equal(
                Convert.ToBase64String(png),
                tile,
                "an existing tile is returned as base64 PNG bytes"
            );
            True(
                MapCatalog.TryReadTileBase64(mapRoot, 3, -2, 8) == null,
                "an unrendered tile reads as null rather than throwing"
            );
            True(
                MapCatalog.TryReadTileBase64(null, 3, -2, 7) == null,
                "an unresolved tile root reads as null rather than throwing"
            );
            True(
                MapCatalog
                    .ResolveTilePath(mapRoot, 3, -2, 7)
                    .EndsWith(Path.Combine("3", "-2", "7.png")),
                "tile paths follow the <zoom>/<x>/<y>.png layout"
            );
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception) { }
        }
    }

    private static void AssertMapInfoShape(Dictionary<string, object> info, string description)
    {
        JObject json = JObject.Parse(JsonConvert.SerializeObject(info));
        True(json["enabled"] != null, description + ": enabled is present");
        Equal(
            JTokenType.Boolean,
            json["enabled"].Type,
            description + ": enabled serializes as a JSON boolean"
        );
        foreach (
            string numeric in new[]
            {
                "mapBlockSize",
                "maxZoom",
                "mapSizeX",
                "mapSizeY",
                "mapSizeZ",
            }
        )
        {
            True(json[numeric] != null, description + ": " + numeric + " is present");
            Equal(
                JTokenType.Integer,
                json[numeric].Type,
                description + ": " + numeric + " serializes as a JSON number"
            );
        }
    }

    /// <summary>
    /// The router must dispatch getMapInfo/getMapTile instead of falling through
    /// to "Unknown message type".
    /// </summary>
    private static void AssertMapRouting()
    {
        Takaro.Services.StateMirror.Instance.MapRoot = null;
        Takaro.Services.StateMirror.Instance.MapSizeX = 6144;
        Takaro.Services.StateMirror.Instance.MapSizeY = 256;
        Takaro.Services.StateMirror.Instance.MapSizeZ = 6144;

        WebSocketTransport.Instance.TerminalMessages.Clear();
        HandlerProbe.Configure(JValue.CreateNull());
        RouteMapRequest("getMapInfo", "map-info-1", null);
        Equal(
            1,
            WebSocketTransport.Instance.TerminalMessages.Count,
            "getMapInfo has exactly one terminal response"
        );
        WebSocketMessage mapInfoMessage = WebSocketTransport.Instance.TerminalMessages[0];
        Equal(
            WebSocketMessage.MessageTypes.Response,
            mapInfoMessage.Type,
            "getMapInfo is routed to a response, not Unknown message type"
        );
        Equal("map-info-1", mapInfoMessage.RequestId, "getMapInfo preserves request correlation");
        JObject info = (JObject)
            JObject.Parse(JsonConvert.SerializeObject(mapInfoMessage))["payload"];
        Equal(
            JTokenType.Boolean,
            info["enabled"].Type,
            "routed getMapInfo returns a boolean enabled"
        );
        Equal(false, info["enabled"].Value<bool>(), "routed getMapInfo reports disabled");
        Equal(
            6144,
            info["mapSizeX"].Value<int>(),
            "routed getMapInfo carries the captured world extent"
        );
        Equal(
            0,
            HandlerProbe.Actions.Count,
            "getMapInfo is answered by the production read handler"
        );

        WebSocketTransport.Instance.TerminalMessages.Clear();
        HandlerProbe.Configure(JValue.CreateNull());
        RouteMapRequest(
            "getMapTile",
            "map-tile-1",
            new JObject
            {
                ["x"] = 1,
                ["y"] = 2,
                ["z"] = 3,
            }
        );
        Equal(
            1,
            WebSocketTransport.Instance.TerminalMessages.Count,
            "getMapTile has exactly one terminal response"
        );
        WebSocketMessage tileMessage = WebSocketTransport.Instance.TerminalMessages[0];
        Equal(
            WebSocketMessage.MessageTypes.Error,
            tileMessage.Type,
            "getMapTile without a tile cache fails explicitly"
        );
        string tileError = (string)
            JObject.Parse(JsonConvert.SerializeObject(tileMessage))["payload"]["error"];
        True(
            !string.IsNullOrEmpty(tileError) && tileError.IndexOf("Unknown message type") < 0,
            "getMapTile error explains the missing tile cache instead of an unknown action"
        );

        WebSocketTransport.Instance.TerminalMessages.Clear();
    }

    /// <summary>
    /// The v1 frame must put every Takaro tile exactly on one game tile. The
    /// expected rectangles come from a port of Takaro's mapTileGameRect
    /// (lib-gameserver generic/map.ts); the game rectangle from the renderer's
    /// layout (tile (x, y) at game zoom g covers [x*s, (x+1)*s) on x and z).
    /// </summary>
    private static void AssertMapFrameV1()
    {
        MapFrame navezgane = MapFrame.ForWorld(128, 4, 3072);
        Equal(4096L, navezgane.HalfSize, "Navezgane (+-3072) fits the +-4096 frame");
        Equal(2, navezgane.MinZoom, "game zoom 0 is Takaro zoom 2 on a +-4096 frame");
        Equal(6, navezgane.MaxZoom, "game zoom 4 is Takaro zoom 6 on a +-4096 frame");

        MapFrame small = MapFrame.ForWorld(128, 4, 2000);
        Equal(2048L, small.HalfSize, "a small world uses the smallest frame");
        Equal(1, small.MinZoom, "the smallest frame still centres on a tile edge");
        Equal(
            8192L,
            MapFrame.ForWorld(128, 4, 0).HalfSize,
            "an unknown extent assumes the largest world, so nothing is cropped"
        );
        MapFrame rwg10k = MapFrame.ForWorld(128, 4, 5120);
        Equal(8192L, rwg10k.HalfSize, "a 10240 world fits the +-8192 frame");
        Equal(3, rwg10k.MinZoom, "a +-8192 frame starts at Takaro zoom 3");
        MapFrame exact = MapFrame.ForWorld(128, 4, 4096);
        Equal(4096L, exact.HalfSize, "a world edge on the frame edge needs no larger frame");

        foreach (MapFrame frame in new[] { navezgane, small, rwg10k })
        {
            for (int zoom = frame.MinZoom; zoom <= frame.MaxZoom; zoom++)
            {
                int perSide = 1 << zoom;
                int step = Math.Max(1, perSide / 16);
                bool allMatch = true;
                for (int x = 0; x < perSide; x += step)
                {
                    for (int y = 0; y < perSide; y += step)
                    {
                        int gz;
                        int gx;
                        int gy;
                        if (!frame.TryToGameTile(zoom, x, y, out gz, out gx, out gy))
                        {
                            allMatch = false;
                            continue;
                        }
                        double half = frame.HalfSize;
                        double side = 2 * half / perSide;
                        double takaroMinX = -half + x * side;
                        double takaroMinZ = half - (y + 1) * side;
                        long gameSide = (long)frame.TilePixels << (frame.GameMaxZoom - gz);
                        if (
                            gz != zoom - frame.MinZoom
                            || side != gameSide
                            || takaroMinX != (double)gx * gameSide
                            || takaroMinZ != (double)gy * gameSide
                        )
                            allMatch = false;
                    }
                }
                True(
                    allMatch,
                    $"every Takaro tile at zoom {zoom} of the +-{frame.HalfSize} frame is one game tile"
                );
            }
        }

        int gameZoom;
        int gameX;
        int gameY;
        True(
            navezgane.TryToGameTile(6, 32, 31, out gameZoom, out gameX, out gameY)
                && gameZoom == 4
                && gameX == 0
                && gameY == 0,
            "the tile north-east of the origin is game tile 4/0/0"
        );
        True(
            navezgane.TryToGameTile(6, 31, 32, out gameZoom, out gameX, out gameY)
                && gameZoom == 4
                && gameX == -1
                && gameY == -1,
            "the tile south-west of the origin is game tile 4/-1/-1 (signed, y flipped)"
        );
        True(
            navezgane.TryToGameTile(2, 0, 0, out gameZoom, out gameX, out gameY)
                && gameZoom == 0
                && gameX == -2
                && gameY == 1,
            "the north-west corner at the lowest zoom is game tile 0/-2/1"
        );
        True(
            !navezgane.TryToGameTile(1, 0, 0, out gameZoom, out gameX, out gameY),
            "a zoom below the declared minZoom is refused"
        );
        True(
            !navezgane.TryToGameTile(7, 0, 0, out gameZoom, out gameX, out gameY),
            "a zoom above the declared maxZoom is refused"
        );
        True(
            !navezgane.TryToGameTile(6, 64, 0, out gameZoom, out gameX, out gameY)
                && !navezgane.TryToGameTile(6, 0, 64, out gameZoom, out gameX, out gameY)
                && !navezgane.TryToGameTile(6, -1, 0, out gameZoom, out gameX, out gameY),
            "tile indices outside 0..2^zoom-1 are refused"
        );

        // A player at x -179, z 415 (the rig's spawn) is on game tile 4/-2/3.
        int takaroX = (int)Math.Floor((-179 + navezgane.HalfSize) / 128.0);
        int takaroY = (int)Math.Floor((navezgane.HalfSize - 415) / 128.0);
        True(
            navezgane.TryToGameTile(6, takaroX, takaroY, out gameZoom, out gameX, out gameY)
                && gameX == -2
                && gameY == 3,
            "a world position lands on the game tile the renderer draws it in"
        );
    }

    /// <summary>
    /// The map Capability must pass Takaro's parseMapParameters and be declared
    /// only when the server has a map.
    /// </summary>
    private static void AssertMapCapabilityDeclaration()
    {
        JObject capability = JObject.FromObject(
            MapFrame.ForWorld(128, 4, 3072).BuildCapability("Navezgane")
        );
        Equal("map", (string)capability["name"], "the capability is named map");
        JArray dimensions = (JArray)capability["parameters"]["dimensions"];
        Equal(1, dimensions.Count, "the map declares one Dimension");
        JObject dimension = (JObject)dimensions[0];
        Equal(MapFrame.DimensionId, (string)dimension["id"], "the Dimension id is stable");
        True(
            System.Text.RegularExpressions.Regex.IsMatch(
                (string)dimension["id"],
                "^[A-Za-z0-9][A-Za-z0-9_.:-]{0,63}$"
            ),
            "the Dimension id matches Takaro's pattern"
        );
        Equal("Navezgane", (string)dimension["name"], "the Dimension is named after the world");
        Equal("x", (string)dimension["axes"]["horizontal"]["field"], "x runs horizontally");
        Equal("right", (string)dimension["axes"]["horizontal"]["direction"], "+x is to the right");
        Equal("z", (string)dimension["axes"]["vertical"]["field"], "z runs vertically");
        Equal("up", (string)dimension["axes"]["vertical"]["direction"], "+z (north) is up");
        foreach (string axis in new[] { "horizontal", "vertical" })
        {
            Equal(
                -4096,
                dimension["bounds"][axis]["min"].Value<int>(),
                axis + " bounds start at -4096"
            );
            Equal(
                4096,
                dimension["bounds"][axis]["max"].Value<int>(),
                axis + " bounds end at 4096"
            );
        }
        JObject source = (JObject)dimension["source"];
        Equal("tiled", (string)source["type"], "the source is tiled");
        Equal(128, (int)source["tileSize"], "tiles are the game's 128 px tiles");
        Equal(2, (int)source["minZoom"], "minZoom is the frame's game zoom 0");
        Equal(6, (int)source["maxZoom"], "maxZoom is the frame's game zoom 4");
        Equal(
            "World",
            (string)
                JObject.FromObject(MapFrame.ForWorld(128, 4, 0).BuildCapability(" "))["parameters"][
                    "dimensions"
                ][0]["name"],
            "a blank world name falls back to World"
        );

        var withMap = ProtocolHandshake.BuildCapabilityManifest(
            RequestRouter.SupportedActions,
            MapFrame.ForWorld(128, 4, 3072).BuildCapability("Navezgane")
        );
        Equal(
            1,
            withMap.Count(c => (string)c["name"] == "map"),
            "a passed map Capability is declared once"
        );
        Equal(
            0,
            ProtocolHandshake
                .BuildCapabilityManifest(RequestRouter.SupportedActions)
                .Count(c => (string)c["name"] == "map"),
            "no map Capability is declared without one"
        );

        string root = Path.Combine(
            Path.GetTempPath(),
            "takaro-mapcap-" + Guid.NewGuid().ToString("N")
        );
        var mirror = Takaro.Services.StateMirror.Instance;
        try
        {
            mirror.MapRoot = Path.Combine(root, "map");
            mirror.MapHalfExtent = 3072;
            mirror.WorldName = "Navezgane";

            mirror.MapRenderingEnabled = false;
            True(
                ReadHandlers.CurrentMapCapability() == null,
                "no map is declared when rendering is off and no tiles exist"
            );
            True(!IdentifyDeclaresMap(), "identify carries no map when the server has none");

            mirror.MapRenderingEnabled = true;
            True(
                ReadHandlers.CurrentMapCapability() != null,
                "a map is declared when rendering is on, before the first tile exists"
            );
            True(IdentifyDeclaresMap(), "identify declares the map when rendering is on");

            mirror.MapRenderingEnabled = false;
            Directory.CreateDirectory(Path.Combine(mirror.MapRoot, "4", "0"));
            File.WriteAllText(
                Path.Combine(mirror.MapRoot, "mapinfo.json"),
                "{\"blockSize\":256,\"maxZoom\":3}"
            );
            JObject cached = JObject.FromObject(ReadHandlers.CurrentMapCapability());
            JObject cachedSource = (JObject)cached["parameters"]["dimensions"][0]["source"];
            Equal(256, (int)cachedSource["tileSize"], "tileSize follows mapinfo.json");
            Equal(
                (int)cachedSource["minZoom"] + 3,
                (int)cachedSource["maxZoom"],
                "the zoom range follows mapinfo.json's maxZoom"
            );
            True(IdentifyDeclaresMap(), "an existing tile cache is declared with rendering off");

            File.WriteAllText(
                Path.Combine(mirror.MapRoot, "mapinfo.json"),
                "{\"blockSize\":32,\"maxZoom\":4}"
            );
            True(
                ReadHandlers.CurrentMapCapability() == null,
                "a tile size Takaro would refuse is never declared"
            );

            File.WriteAllText(
                Path.Combine(mirror.MapRoot, "mapinfo.json"),
                "{\"blockSize\":256,\"maxZoom\":99999999999}"
            );
            int halfPixels;
            int halfZoom;
            MapCatalog.ReadTileLayout(mirror.MapRoot, out halfPixels, out halfZoom);
            True(
                halfPixels == 128 && halfZoom == 4,
                "a mapinfo.json with one unreadable field keeps both defaults"
            );

            File.WriteAllText(Path.Combine(mirror.MapRoot, "mapinfo.json"), "not json");
            int tilePixels;
            int gameMaxZoom;
            MapCatalog.ReadTileLayout(mirror.MapRoot, out tilePixels, out gameMaxZoom);
            True(
                tilePixels == 128 && gameMaxZoom == 4,
                "a damaged mapinfo.json falls back to the game defaults"
            );
        }
        finally
        {
            mirror.MapRoot = null;
            mirror.MapRenderingEnabled = false;
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception) { }
        }
    }

    private static bool IdentifyDeclaresMap()
    {
        var payload = ProtocolHandshake.BuildIdentifyPayload("registration", "identity");
        return ((List<Dictionary<string, object>>)payload["capabilities"]).Any(c =>
            (string)c["name"] == "map"
        );
    }

    /// <summary>
    /// On protocol v1 getMapTile is {dimension, zoom, x, y} -> {mimeType, data};
    /// the v0 {x, y, z} -> base64 string reply stays for v0 connections.
    /// </summary>
    private static void AssertMapTileV1Routing()
    {
        string root = Path.Combine(
            Path.GetTempPath(),
            "takaro-mapv1-" + Guid.NewGuid().ToString("N")
        );
        var mirror = Takaro.Services.StateMirror.Instance;
        byte[] png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x07 };
        byte[] southWest = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x09 };
        try
        {
            mirror.MapRoot = Path.Combine(root, "map");
            mirror.MapHalfExtent = 3072;
            mirror.MapRenderingEnabled = true;
            Directory.CreateDirectory(Path.Combine(mirror.MapRoot, "4", "0"));
            Directory.CreateDirectory(Path.Combine(mirror.MapRoot, "4", "-1"));
            File.WriteAllText(
                Path.Combine(mirror.MapRoot, "mapinfo.json"),
                "{\"blockSize\":128,\"maxZoom\":4}"
            );
            File.WriteAllBytes(Path.Combine(mirror.MapRoot, "4", "0", "0.png"), png);
            File.WriteAllBytes(Path.Combine(mirror.MapRoot, "4", "-1", "-1.png"), southWest);

            WebSocketTransport.Instance.ProtocolVersion = 1;
            True(ReadHandlers.CurrentMapCapability() != null, "identify declares the map");

            // Tile requests stay in the declared frame even if mapinfo.json changes later.
            File.WriteAllText(
                Path.Combine(mirror.MapRoot, "mapinfo.json"),
                "{\"blockSize\":256,\"maxZoom\":2}"
            );

            JObject reply = RouteV1Tile("world", 6, 32, 31);
            Equal("image/png", (string)reply?["mimeType"], "a v1 tile reply names its mime type");
            Equal(
                Convert.ToBase64String(png),
                (string)reply?["data"],
                "a v1 tile reply carries the game tile's PNG as base64"
            );
            Equal(
                Convert.ToBase64String(southWest),
                (string)RouteV1Tile("world", 6, 31, 32)?["data"],
                "the v1 tile south-west of the origin is the game's negative tile"
            );

            RouteV1Tile("world", 6, 0, 0);
            Equal(
                ProtocolErrorCodes.NotFound,
                WebSocketTransport.Instance.ErrorCodes.SingleOrDefault(),
                "an unrendered tile is not_found, shown transparent by Takaro"
            );
            RouteV1Tile("nether", 6, 32, 31);
            Equal(
                ProtocolErrorCodes.NotFound,
                WebSocketTransport.Instance.ErrorCodes.SingleOrDefault(),
                "an undeclared dimension is not_found"
            );
            RouteV1Tile("world", 9, 0, 0);
            Equal(
                ProtocolErrorCodes.InvalidArgs,
                WebSocketTransport.Instance.ErrorCodes.SingleOrDefault(),
                "a tile outside the declared pyramid is invalid_args"
            );
            WebSocketTransport.Instance.ErrorCodes.Clear();
            WebSocketTransport.Instance.TerminalMessages.Clear();
            RouteMapRequest(
                "getMapTile",
                "map-v1-bad",
                new JObject
                {
                    ["x"] = 1,
                    ["y"] = 2,
                    ["z"] = 3,
                }
            );
            Equal(
                ProtocolErrorCodes.InvalidArgs,
                WebSocketTransport.Instance.ErrorCodes.SingleOrDefault(),
                "v0-shaped args on a v1 connection are invalid_args"
            );

            mirror.MapRenderingEnabled = false;
            Directory.Delete(mirror.MapRoot, true);
            True(ReadHandlers.CurrentMapCapability() == null, "identify declares no map");
            RouteV1Tile("world", 6, 32, 31);
            Equal(
                ProtocolErrorCodes.Unsupported,
                WebSocketTransport.Instance.ErrorCodes.SingleOrDefault(),
                "a v1 tile request on a server without a map is unsupported"
            );

            // v0 keeps its own shape on the same tile cache.
            mirror.MapRenderingEnabled = true;
            Directory.CreateDirectory(Path.Combine(mirror.MapRoot, "4", "0"));
            File.WriteAllBytes(Path.Combine(mirror.MapRoot, "4", "0", "0.png"), png);
            WebSocketTransport.Instance.ProtocolVersion = 0;
            WebSocketTransport.Instance.TerminalMessages.Clear();
            RouteMapRequest(
                "getMapTile",
                "map-v0",
                new JObject
                {
                    ["x"] = 0,
                    ["y"] = 0,
                    ["z"] = 4,
                }
            );
            JToken v0 = JObject.Parse(
                JsonConvert.SerializeObject(WebSocketTransport.Instance.TerminalMessages.Single())
            )["payload"];
            Equal(
                Convert.ToBase64String(png),
                v0.Type == JTokenType.String ? (string)v0 : null,
                "a v0 tile reply stays a bare base64 string at the game's own index"
            );
        }
        finally
        {
            WebSocketTransport.Instance.ProtocolVersion = 0;
            WebSocketTransport.Instance.ErrorCodes.Clear();
            WebSocketTransport.Instance.TerminalMessages.Clear();
            mirror.MapRoot = null;
            mirror.MapRenderingEnabled = false;
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception) { }
        }
    }

    private static JObject RouteV1Tile(string dimension, int zoom, int x, int y)
    {
        WebSocketTransport.Instance.ErrorCodes.Clear();
        WebSocketTransport.Instance.TerminalMessages.Clear();
        RouteMapRequest(
            "getMapTile",
            "map-v1",
            new JObject
            {
                ["dimension"] = dimension,
                ["zoom"] = zoom,
                ["x"] = x,
                ["y"] = y,
            }
        );
        WebSocketMessage message = WebSocketTransport.Instance.TerminalMessages.Single();
        if (message.Type != WebSocketMessage.MessageTypes.Response)
            return null;
        return JObject.Parse(JsonConvert.SerializeObject(message))["payload"] as JObject;
    }

    private static void RouteMapRequest(string action, string requestId, JToken args)
    {
        var payload = new JObject { ["action"] = action };
        if (args != null)
            payload["args"] = args;

        var request = new JObject
        {
            ["type"] = "request",
            ["requestId"] = requestId,
            ["payload"] = payload,
        };
        RequestRouter.Route(request.ToString(Formatting.None));
    }

    private static void AssertConfigFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "takaro-config-" + Guid.NewGuid());
        string path = Path.Combine(dir, "Takaro", "Config.xml");
        int generated = 0;
        Func<string> newIdentity = () => "generated-" + ++generated;
        try
        {
            ConfigValues fresh = ConfigFiles.Load(
                path,
                newIdentity,
                out bool wrote,
                out Exception error
            );
            True(wrote && error == null && File.Exists(path), "a missing config is created");
            Equal(ConfigFiles.Render(fresh), File.ReadAllText(path), "the new file is rendered");
            Equal("generated-1", fresh.IdentityToken, "a new config gets a new identity");
            Equal("", fresh.RegistrationToken, "a new config waits for a registration token");
            Equal(ConfigFiles.DefaultUrl, fresh.Url, "a new config uses the production endpoint");
            True(
                fresh.Enabled
                    && fresh.ReconnectIntervalSeconds
                        == ConfigFiles.DefaultReconnectIntervalSeconds,
                "a new config spells out the defaults"
            );
            Equal("generated-1", ConfigFiles.Read(path).IdentityToken, "the identity is saved");
            Equal(
                "600",
                Shell("stat", "-c %a " + path),
                "a new config is readable by its owner only"
            );

            ConfigValues reread = ConfigFiles.Load(path, newIdentity, out wrote, out error);
            True(
                !wrote && reread.SameConnection(fresh),
                "re-reading an unchanged file writes nothing and is not a connection change"
            );

            File.WriteAllText(
                path,
                File.ReadAllText(path)
                    .Replace(
                        "<RegistrationToken></RegistrationToken>",
                        "<RegistrationToken>\n   pasted-token  \n</RegistrationToken>"
                    )
            );
            ConfigValues pasted = ConfigFiles.Load(path, newIdentity, out wrote, out error);
            Equal("pasted-token", pasted.RegistrationToken, "a pasted token is trimmed");
            True(!wrote, "pasting a token does not make the mod write the file");
            True(!pasted.SameConnection(fresh), "a pasted token is a connection change");
            Equal("generated-1", pasted.IdentityToken, "a pasted token keeps the identity");

            File.WriteAllText(path, File.ReadAllText(path).Replace("pasted-token", ""));
            ConfigValues emptied = ConfigFiles.Load(path, newIdentity, out _, out _);
            True(
                emptied.RegistrationToken == "" && !emptied.SameConnection(pasted),
                "emptying the token is a connection change (the mod disconnects)"
            );

            File.WriteAllText(path, File.ReadAllText(path).Replace("generated-1", ""));
            Shell("chmod", "640 " + path);
            ConfigValues reidentified = ConfigFiles.Load(path, newIdentity, out wrote, out _);
            True(
                wrote && reidentified.IdentityToken == "generated-2",
                "an empty identity gets a new one"
            );
            string text = File.ReadAllText(path);
            True(
                text.Contains("Paste the registration token"),
                "writing the identity keeps the comments"
            );
            Equal(
                "generated-2",
                ConfigFiles.Read(path).IdentityToken,
                "the new identity is written back"
            );
            True(!File.Exists(path + ".tmp"), "no temporary file is left behind");
            Equal("640", Shell("stat", "-c %a " + path), "writing the identity keeps the mode");

            File.WriteAllText(
                path,
                "<Takaro><WebSocket><RegistrationToken>reg</RegistrationToken>"
                    + "<Url>wss://takaro.example.org/</Url><Enabled>false</Enabled>"
                    + "<ReconnectIntervalSeconds>60</ReconnectIntervalSeconds>"
                    + "</WebSocket></Takaro>"
            );
            ConfigValues custom = ConfigFiles.Load(path, newIdentity, out wrote, out _);
            True(
                custom.Url == "wss://takaro.example.org/"
                    && !custom.Enabled
                    && custom.ReconnectIntervalSeconds == 60
                    && custom.RegistrationToken == "reg"
                    && custom.IdentityToken == "generated-3",
                "the file's settings are used as written"
            );
            True(
                File.ReadAllText(path).Contains("<IdentityToken>generated-3</IdentityToken>"),
                "a missing IdentityToken element is added"
            );

            File.WriteAllText(path, "<Takaro><WebSocket><RegistrationToken>half");
            bool threw = false;
            try
            {
                ConfigFiles.Load(path, newIdentity, out _, out _);
            }
            catch (System.Xml.XmlException)
            {
                threw = true;
            }
            True(threw, "a half-saved file is reported, not read as empty");
            Equal(
                "<Takaro><WebSocket><RegistrationToken>half",
                File.ReadAllText(path),
                "a half-saved file is left alone"
            );
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    private static string Shell(string command, string arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo(command, arguments)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        using (var process = System.Diagnostics.Process.Start(start))
        {
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return output;
        }
    }

    // Each tests/ContractHarness.<Family>.cs adds one `private static void Family<Name>()`;
    // they run in name order, so a new command family adds a file instead of editing this one.
    private static void RunFamilies()
    {
        foreach (
            System.Reflection.MethodInfo family in typeof(ContractHarness)
                .GetMethods(
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
                )
                .Where(method => method.Name.StartsWith("Family", StringComparison.Ordinal))
                .OrderBy(method => method.Name, StringComparer.Ordinal)
        )
        {
            try
            {
                family.Invoke(null, null);
            }
            catch (System.Reflection.TargetInvocationException ex)
            {
                System
                    .Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException)
                    .Throw();
            }
        }
    }

    private static void True(bool condition, string description)
    {
        _assertions++;
        if (!condition)
            throw new Exception("Assertion failed: " + description);
    }

    private static void Equal<T>(T expected, T actual, string description)
    {
        _assertions++;
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception(
                "Assertion failed: " + description + "; expected " + expected + ", got " + actual
            );
    }

    private static JObject Function(JObject fixture, string name)
    {
        foreach (JObject function in (JArray)fixture["functions"])
        {
            if ((string)function["name"] == name)
                return function;
        }
        throw new Exception("Missing fixture function " + name);
    }

    private static void TokenEqual(JToken expected, JToken actual, string description)
    {
        _assertions++;
        if (!JToken.DeepEquals(expected, actual))
            throw new Exception(
                "Assertion failed: " + description + "; expected " + expected + ", got " + actual
            );
    }
}

public static class HandlerProbe
{
    public static readonly List<string> Actions = new List<string>();
    public static object ParsedArguments { get; private set; }
    private static JToken _responsePayload;

    public static void Configure(JToken responsePayload)
    {
        Actions.Clear();
        ParsedArguments = null;
        _responsePayload = responsePayload.DeepClone();
        WebSocketTransport.Instance.TerminalMessages.Clear();
    }

    public static void Complete(string action, string requestId, object parsedArgs = null)
    {
        Actions.Add(action);
        ParsedArguments = parsedArgs;
        WebSocketTransport.Instance.Send(
            WebSocketMessage.CreateResponse(requestId, _responsePayload.ToObject<object>())
        );
    }
}

namespace Takaro.WebSocket
{
    public static class ActionHandlers
    {
        private static Task Done(string action, string requestId, object args = null)
        {
            HandlerProbe.Complete(action, requestId, args);
            return Task.CompletedTask;
        }

        public static Task GiveItem(string requestId, TakaroGiveItemArgs args)
        {
            return Done("giveItem", requestId, args);
        }

        public static Task ExecuteCommand(string requestId, TakaroExecuteCommandArgs args)
        {
            return Done("executeConsoleCommand", requestId, args);
        }

        public static Task SendChatMessage(string requestId, TakaroSendMessageArgs args)
        {
            return Done("sendMessage", requestId, args);
        }

        public static Task KickPlayer(string requestId, TakaroKickPlayerArgs args)
        {
            return Done("kickPlayer", requestId, args);
        }

        public static Task BanPlayer(string requestId, TakaroBanPlayerArgs args)
        {
            return Done("banPlayer", requestId, args);
        }

        public static Task UnbanPlayer(string requestId, TakaroUnbanPlayerArgs args)
        {
            return Done("unbanPlayer", requestId, args);
        }

        public static Task TeleportPlayer(string requestId, TakaroTeleportPlayerArgs args)
        {
            return Done("teleportPlayer", requestId, args);
        }

        public static Task Shutdown(string requestId)
        {
            return Done("shutdown", requestId);
        }
    }

    public sealed class WebSocketTransport
    {
        public static readonly WebSocketTransport Instance = new WebSocketTransport();
        public readonly List<WebSocketMessage> TerminalMessages = new List<WebSocketMessage>();
        public readonly List<string> ErrorCodes = new List<string>();
        public int ProtocolVersion;
        public bool CanPushPositions;

        public void Send(WebSocketMessage message)
        {
            TerminalMessages.Add(message);
        }

        public void SendPosition(WebSocketMessage message)
        {
            Send(message);
        }

        public void SendErrorResponse(
            string requestId,
            string message,
            string code = ProtocolErrorCodes.GameError
        )
        {
            ErrorCodes.Add(code);
            Send(WebSocketMessage.CreateErrorResponse(requestId, message, code, ProtocolVersion));
        }
    }
}

namespace Takaro.Services
{
    public sealed class MainThreadDispatcher
    {
        public static readonly MainThreadDispatcher Instance = new MainThreadDispatcher();

        public Task Run(Action fn)
        {
            fn();
            return Task.CompletedTask;
        }
    }

    public sealed class StateMirror
    {
        public static readonly StateMirror Instance = new StateMirror();

        public bool IsGameReady => true;

        public bool ReportsCharacters { get; set; }

        public TakaroCharacter CurrentCharacter(string gameId, string name) =>
            ReportsCharacters
                ? new TakaroCharacter { Id = PlayerCharacter.Id(gameId, 0), Name = name }
                : null;

        public string InventoryUnsupportedReason;

        public string MapRoot;
        public int MapSizeX;
        public int MapSizeY;
        public int MapSizeZ;
        public int MapHalfExtent;
        public bool MapRenderingEnabled;
        public string WorldName;

        public List<Takaro.TakaroPlayer> GetOnlinePlayers()
        {
            return new List<Takaro.TakaroPlayer>
            {
                Takaro.Shared.TransformPlayerRecordToTakaroPlayer(FixturePlayer()),
            };
        }

        public Takaro.Persistence.PlayerRecord GetOnlinePlayer(string gameId)
        {
            return gameId == "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0" ? FixturePlayer() : null;
        }

        public Takaro.Persistence.PlayerRecord GetPlayerLocationRecord(string gameId)
        {
            return gameId == "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0" ? FixturePlayer() : null;
        }

        public List<Takaro.TakaroItem> GetPlayerInventory(string gameId)
        {
            return new List<Takaro.TakaroItem>
            {
                new Takaro.TakaroItem
                {
                    Code = "resourceWood",
                    Name = "Wood",
                    Amount = 2,
                    Quality = "1",
                },
            };
        }

        public List<Takaro.Services.TakaroProgressionTrack> GetPlayerProgression(string gameId)
        {
            if (gameId == "known-no-tracks")
                return new List<Takaro.Services.TakaroProgressionTrack>();
            if (gameId != "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0")
                return null;
            return Takaro.Services.PlayerProgression.Build(
                13,
                48210,
                0.42,
                new[]
                {
                    new Takaro.Services.TakaroProgressionTrack
                    {
                        Key = "perkminer69r",
                        Name = "Miner 69'r",
                        Level = 2,
                    },
                }
            );
        }

        public List<Takaro.TakaroItem> GetItems()
        {
            return GetPlayerInventory("f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0");
        }

        public List<Takaro.TakaroEntity> GetEntities()
        {
            return new List<Takaro.TakaroEntity>();
        }

        public List<Takaro.TakaroLocation> GetLocations()
        {
            return new List<Takaro.TakaroLocation>();
        }

        public List<Takaro.TakaroBan> GetBans()
        {
            return new List<Takaro.TakaroBan>();
        }

        private static Takaro.Persistence.PlayerRecord FixturePlayer()
        {
            return new Takaro.Persistence.PlayerRecord
            {
                GameId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                Name = "Fixture Player",
                Ping = 42,
                SteamId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                EpicOnlineServicesId = "f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
                X = 10.5f,
                Y = 20.25f,
                Z = 30.75f,
            };
        }
    }

    public sealed class LogService
    {
        public static readonly LogService Instance = new LogService();
        public readonly List<string> Messages = new List<string>();

        public void Debug(string message)
        {
            Messages.Add(message);
        }

        public void Info(string message)
        {
            Messages.Add(message);
        }

        public void Warn(string message)
        {
            Messages.Add(message);
        }

        public void Error(string message)
        {
            Messages.Add(message);
        }
    }
}

public static class Log
{
    public static void Exception(Exception ex) { }
}

namespace Takaro.Persistence
{
    public sealed class PlayerRecord
    {
        public string GameId { get; set; }
        public string Name { get; set; }
        public string Ip { get; set; }
        public int Ping { get; set; }
        public int EntityId { get; set; }
        public string SteamId { get; set; }
        public string XboxLiveId { get; set; }
        public string EpicOnlineServicesId { get; set; }
        public string PlatformId { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public bool Online { get; set; }
        public DateTime LastSeenUtc { get; set; }
    }

    public sealed class BanRecord
    {
        public string Id { get; set; }
        public string GameId { get; set; }
        public string Name { get; set; }
        public string SteamId { get; set; }
        public string XboxLiveId { get; set; }
        public string EpicOnlineServicesId { get; set; }
        public string Reason { get; set; }
        public string ExpiresAt { get; set; }
    }
}

public sealed class PlatformUserIdentifierAbs
{
    public string CombinedString { get; set; }

    public static PlatformUserIdentifierAbs FromCombinedString(string value)
    {
        return new PlatformUserIdentifierAbs { CombinedString = value };
    }
}

public sealed class ClientInfo
{
    public PlatformUserIdentifierAbs CrossplatformId { get; set; }
    public PlatformUserIdentifierAbs PlatformId { get; set; }
    public string playerName { get; set; }
    public string ip { get; set; }
    public int ping { get; set; }
    public int entityId { get; set; }
    public readonly List<NetPackage> SentPackages = new List<NetPackage>();

    public void SendPackage(NetPackage package)
    {
        SentPackages.Add(package);
    }
}

public enum EChatType
{
    Global,
    Whisper,
    Friends,
    Party,
}

public sealed class ConnectionManager
{
    public static readonly ConnectionManager Instance = new ConnectionManager();
    public readonly ClientCollection Clients = new ClientCollection();
}

public sealed class ClientCollection
{
    public ClientInfo FixtureClient { get; set; }

    public ClientInfo ForUserId(PlatformUserIdentifierAbs userId)
    {
        return userId != null && userId.CombinedString == "EOS_f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0"
            ? FixtureClient
            : null;
    }
}

public sealed class ItemClass
{
    public static readonly Dictionary<int, ItemClass> list = new Dictionary<int, ItemClass>();
    public bool HasSubItems { get; set; }
    public bool HasQuality { get; set; }

    public static ItemValue GetItem(string code)
    {
        return code == "resourceWood" ? new ItemValue(42, true) : ItemValue.None;
    }

    public string GetItemName()
    {
        return "fixture";
    }

    public string GetLocalizedItemName()
    {
        return "Fixture";
    }
}

public sealed class ItemValue
{
    public int type;
    public ushort Quality;
    public ItemValue[] Modifications;
    public static readonly ItemValue None = new ItemValue(-1, false);

    public ItemValue(int type, bool useQuality)
    {
        this.type = type;
        Quality = 0;
        Modifications =
            ItemClass.list.TryGetValue(type, out ItemClass itemClass) && itemClass.HasSubItems
                ? new[] { new ItemValue(-2, false) }
                : new ItemValue[0];
    }

    // The V3.3.0 accessors that replaced the public Modifications array.
    public int ModificationCount => Modifications.Length;

    public ItemValue GetModification(int index) => Modifications[index];

    public void SetModification(int index, ItemValue mod) => Modifications[index] = mod;
}

public sealed class ItemStack
{
    public readonly ItemValue itemValue;
    public readonly int count;

    public ItemStack(ItemValue itemValue, int count)
    {
        this.itemValue = itemValue;
        this.count = count;
    }
}

public sealed class EntityPlayer
{
    private readonly UnityEngine.Vector3 _dropPosition;
    public readonly int entityId;
    public bool Spawned { get; set; } = true;
    public bool Dead { get; set; }

    public EntityPlayer(int entityId, UnityEngine.Vector3 dropPosition)
    {
        this.entityId = entityId;
        _dropPosition = dropPosition;
    }

    public UnityEngine.Vector3 GetDropPosition()
    {
        return _dropPosition;
    }

    public bool IsSpawned()
    {
        return Spawned;
    }

    public bool IsDead()
    {
        return Dead;
    }
}

public sealed class EntityPlayerCollection
{
    public readonly Dictionary<int, EntityPlayer> dict = new Dictionary<int, EntityPlayer>();
}

public sealed class World
{
    public readonly EntityPlayerCollection Players = new EntityPlayerCollection();
    public readonly List<EntityItem> Spawned = new List<EntityItem>();
    public readonly List<int> Removed = new List<int>();

    public void SpawnEntityInWorld(EntityItem entity)
    {
        Spawned.Add(entity);
    }

    public void RemoveEntity(int entityId, EnumRemoveEntityReason reason)
    {
        Removed.Add(entityId);
    }
}

public enum EnumRemoveEntityReason
{
    Killed,
}

public sealed class EntityCreationData
{
    public int entityClass;
    public int id;
    public ItemStack itemStack;
    public UnityEngine.Vector3 pos;
    public UnityEngine.Vector3 rot;
    public float lifetime;
    public int belongsPlayerId;
}

public class Entity
{
    public int entityId;
}

public sealed class EntityItem : Entity
{
    public EntityCreationData CreationData;
}

public static class EntityClass
{
    public static int FromString(string name)
    {
        return name == "item" ? 1 : -1;
    }
}

public static class EntityFactory
{
    public static int nextEntityID = 1000;

    public static Entity CreateEntity(EntityCreationData data)
    {
        return new EntityItem { entityId = data.id, CreationData = data };
    }
}

public abstract class NetPackage { }

public sealed class NetPackageEntityCollect : NetPackage
{
    public int EntityId;
    public int PlayerId;

    public NetPackageEntityCollect Setup(int entityId, int playerId)
    {
        EntityId = entityId;
        PlayerId = playerId;
        return this;
    }
}

public static class NetPackageManager
{
    public static T GetPackage<T>()
        where T : NetPackage, new()
    {
        return new T();
    }
}

public sealed class ItemDropCall
{
    public ItemStack Stack;
    public UnityEngine.Vector3 Position;
    public UnityEngine.Vector3 RandomPosition;
    public int BelongsPlayerId;
    public float Lifetime;
    public bool RelativeToHead;
}

public sealed class GameManager
{
    public static readonly GameManager Instance = new GameManager();
    public readonly List<ItemDropCall> ItemDrops = new List<ItemDropCall>();
    public readonly World World = new World();

    public void ResetItemDrops()
    {
        ItemDrops.Clear();
        World.Spawned.Clear();
        World.Removed.Clear();
    }

    public void ResetGiveItemFixture()
    {
        ResetItemDrops();
        World.Players.dict.Clear();
        ItemClass.list.Clear();
        var player = new EntityPlayer(73, new UnityEngine.Vector3(10.5f, 20.25f, 30.75f));
        World.Players.dict[player.entityId] = player;
        ConnectionManager.Instance.Clients.FixtureClient = new ClientInfo
        {
            CrossplatformId = new PlatformUserIdentifierAbs
            {
                CombinedString = "EOS_f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
            },
            PlatformId = new PlatformUserIdentifierAbs
            {
                CombinedString = "Steam_f1c7a2e0f1c7a2e0f1c7a2e0f1c7a2e0",
            },
            entityId = player.entityId,
            playerName = "Fixture Player",
        };
        ItemClass.list[42] = new ItemClass { HasQuality = true };
    }

    public void ItemDropServer(
        ItemStack itemStack,
        UnityEngine.Vector3 dropPosition,
        UnityEngine.Vector3 randomPosition,
        int belongsPlayerId = -1,
        float lifetime = 60f,
        bool dropPositionIsRelativeToHead = false
    )
    {
        ItemDrops.Add(
            new ItemDropCall
            {
                Stack = itemStack,
                Position = dropPosition,
                RandomPosition = randomPosition,
                BelongsPlayerId = belongsPlayerId,
                Lifetime = lifetime,
                RelativeToHead = dropPositionIsRelativeToHead,
            }
        );
    }
}

public static class Constants
{
    public const ushort cItemMaxQuality = 6;
}

public static class Localization
{
    public static string Get(string key, bool fallback)
    {
        return key;
    }
}

namespace UnityEngine
{
    public struct Vector3
    {
        public float x;
        public float y;
        public float z;

        public Vector3(float x, float y, float z)
        {
            this.x = x;
            this.y = y;
            this.z = z;
        }

        public static Vector3 zero => new Vector3(0f, 0f, 0f);
    }
}

public struct Vector3i
{
    public int x;
    public int y;
    public int z;

    public Vector3i(UnityEngine.Vector3 value)
    {
        x = (int)Math.Round(value.x);
        y = (int)Math.Round(value.y);
        z = (int)Math.Round(value.z);
    }
}
