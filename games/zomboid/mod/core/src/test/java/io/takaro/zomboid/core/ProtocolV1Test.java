package io.takaro.zomboid.core;

import com.google.gson.JsonArray;
import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import io.takaro.zomboid.core.model.*;
import org.junit.jupiter.api.BeforeEach;
import org.junit.jupiter.api.Test;

import java.net.URI;
import java.util.*;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicLong;

import static org.junit.jupiter.api.Assertions.*;

/** Protocol v1 against a fake Takaro: handshake, manifest, error shape, event stream, map image. */
class ProtocolV1Test {

    private static final String HASH = "ab".repeat(32);
    private static final MapDimension DIM = new MapDimension("knox-county", "Knox County",
            "x", "right", "y", "down", 0, 19968, 0, 16128,
            new MapImageInfo("rev-1", 10, 4992, 4032, "image/jpeg"));
    private static final byte[] IMAGE = {0, 1, 2, 3, 4, 5, 6, 7, 8, 9};

    private FakeAdapter adapter;
    private TakaroConfig config;
    private EventOutbox outbox;
    private List<String> sent;
    private boolean open;
    private AtomicLong nowNanos;
    private List<String> positionCloses;
    private TakaroWebSocketClient client;

    @BeforeEach
    void setUp() throws Exception {
        adapter = new FakeAdapter();
        config = new TakaroConfig();
        config.setIdentityToken("id");
        config.setRegistrationToken("reg");
        outbox = new EventOutbox("stream-1", 3);
        sent = new CopyOnWriteArrayList<>();
        open = true;
        nowNanos = new AtomicLong(TimeUnit.SECONDS.toNanos(100));
        positionCloses = new ArrayList<>();
        client = newClient();
    }

    private TakaroWebSocketClient newClient() throws Exception {
        return new TakaroWebSocketClient(new URI("ws://localhost:9999"), adapter, config, outbox, nowNanos::get) {
            @Override public void send(String text) { sent.add(text); }
            @Override public boolean isOpen() { return open; }
            @Override public void close() { }
            @Override public void close(int code, String reason) { positionCloses.add(reason); }
        };
    }

    @Test
    void identifyOffersBothVersionsAndTheManifest() {
        client.onOpen(null);
        JsonObject identify = frame(0);
        assertEquals("identify", identify.get("type").getAsString());
        JsonObject payload = identify.getAsJsonObject("payload");
        assertEquals("[0,1]", payload.get("protocolVersions").toString());
        Set<String> names = names(payload.getAsJsonArray("capabilities"));
        assertTrue(names.containsAll(Capabilities.ACTIONS));
        assertTrue(names.containsAll(Capabilities.EVENTS));
        assertTrue(names.contains("events.player-positions"));
        assertEquals(3, capability(payload.getAsJsonArray("capabilities"), "events.player-positions")
                .getAsJsonObject("parameters").get("intervalSeconds").getAsInt());
        assertFalse(names.contains("map"), "no map before the image is ready");
    }

    @Test
    void positionSnapshotIsCompleteAndNotQueuedWhileDisconnected() {
        var positions = List.of(
                new PlayerPositionSample("alice", new PlayerLocation(12, 34, 56, null)),
                new PlayerPositionSample("bob", new PlayerLocation(70, 80, 90, null)));
        client.onOpen(null);
        client.emitPlayerPositions(positions);
        assertEquals(0, outbox.size());

        identify(1);
        client.emitPlayerPositions(positions);
        List<JsonObject> events = events();
        assertEquals(1, events.size());
        JsonObject event = events.get(0).getAsJsonObject("payload");
        assertEquals("player-positions", event.get("type").getAsString());
        JsonArray batch = event.getAsJsonObject("data").getAsJsonArray("positions");
        assertEquals(2, batch.size());
        assertEquals("alice", batch.get(0).getAsJsonObject().get("gameId").getAsString());
        assertEquals(12, batch.get(0).getAsJsonObject().getAsJsonObject("position").get("x").getAsDouble());
        assertEquals("bob", batch.get(1).getAsJsonObject().get("gameId").getAsString());
        assertTrue(event.getAsJsonObject("data").has("timestamp"));

        client.emitPlayerPositions(positions);
        assertEquals(1, events().size(), "a second batch cannot pass without its receipt ACK");
        client.onClose(1006, "gone", true);
        client.emitPlayerPositions(positions);
        assertEquals(0, outbox.size(), "stale position snapshots are discarded on disconnect");
    }

    @Test
    void positionPacingStartsAfterItsMatchingReceiptAndNeverBuffersSamples() {
        client.onOpen(null);
        identify(1);
        client.emitPlayerPositions(List.of(new PlayerPositionSample("alice", new PlayerLocation(1, 2, 3, null))));
        JsonObject position = events().get(0).getAsJsonObject("payload");
        String stream = position.get("streamId").getAsString();
        assertNotEquals(outbox.streamId(), stream);
        assertEquals(0, outbox.size(), "transient positions never enter the durable gameplay outbox");

        nowNanos.addAndGet(TimeUnit.SECONDS.toNanos(20));
        client.emitPlayerPositions(List.of(new PlayerPositionSample("alice", new PlayerLocation(4, 5, 6, null))));
        assertEquals(1, events().size(), "a delayed ACK permits only one in-flight snapshot");
        client.emitLog("gameplay continues");
        assertEquals(2, events().size());
        ack("wrong-stream", 1);
        ack(stream, 2);
        assertFalse(client.canPushPositions());
        ack(stream, 1);
        assertFalse(client.canPushPositions());
        nowNanos.addAndGet(TimeUnit.SECONDS.toNanos(3) - 1);
        assertFalse(client.canPushPositions());
        nowNanos.incrementAndGet();
        ack(stream, 1); // A duplicate ACK must not postpone the next ready time.
        assertTrue(client.canPushPositions());
        client.emitPlayerPositions(List.of(new PlayerPositionSample("alice", new PlayerLocation(7, 8, 9, null))));
        JsonObject latest = events().get(2).getAsJsonObject("payload");
        assertEquals(2, latest.get("seq").getAsLong());
        assertEquals(7, latest.getAsJsonObject("data").getAsJsonArray("positions").get(0)
                .getAsJsonObject().getAsJsonObject("position").get("x").getAsDouble());
        assertEquals(1, outbox.size(), "only the gameplay log is retained for replay");
    }

    @Test
    void positionSnapshotRejectsExpiredAndFutureCapture() {
        client.onOpen(null);
        identify(1);
        long oldCapture = nowNanos.get();
        nowNanos.addAndGet(TimeUnit.SECONDS.toNanos(4));
        var sample = List.of(new PlayerPositionSample("alice", new PlayerLocation(1, 2, 3, null)));
        client.emitPlayerPositions(sample, oldCapture);
        client.emitPlayerPositions(sample, nowNanos.get() + 1);
        assertTrue(events().isEmpty());
        client.emitPlayerPositions(sample, nowNanos.get());
        assertEquals(1, events().size());
    }

    @Test
    void reconnectDropsOldCaptureAndPositionStreamAndTimesOutMissingReceipt() {
        client.onOpen(null);
        identify(1);
        long capturedBeforeReconnect = nowNanos.get();
        client.emitPlayerPositions(List.of(new PlayerPositionSample("alice", new PlayerLocation(1, 2, 3, null))));
        String oldStream = events().get(0).getAsJsonObject("payload").get("streamId").getAsString();
        nowNanos.addAndGet(TimeUnit.SECONDS.toNanos(30));
        assertFalse(client.canPushPositions());
        assertFalse(client.canPushPositions());
        assertEquals(List.of("position acknowledgement timed out"), positionCloses);
        client.onClose(1006, "gone", true);
        nowNanos.incrementAndGet();
        sent.clear();
        client.onOpen(null);
        identify(1);
        assertTrue(events().isEmpty(), "reconnect never replays positions");
        client.emitPlayerPositions(List.of(new PlayerPositionSample("alice", new PlayerLocation(1, 2, 3, null))),
                capturedBeforeReconnect);
        assertTrue(events().isEmpty(), "a capture from the old connection is rejected");
        client.emitPlayerPositions(List.of(new PlayerPositionSample("alice", new PlayerLocation(8, 9, 10, null))));
        JsonObject fresh = events().get(0).getAsJsonObject("payload");
        assertNotEquals(oldStream, fresh.get("streamId").getAsString());
        assertEquals(1, fresh.get("seq").getAsLong());
        ack(oldStream, 1);
        assertFalse(client.canPushPositions());
    }

    private void ack(String stream, long seq) {
        client.onMessage("{\"type\":\"eventAck\",\"payload\":{\"streamId\":\""
                + stream + "\",\"upTo\":" + seq + "}}");
    }

    @Test
    void chatCarriesCurrentPositionOnlyOnV1() {
        client.onOpen(null);
        identify(1);
        client.emitChatMessage(new PlayerInfo("alice", "Alice", null, null, null, null, null, 0),
                "global", "hello", new PlayerLocation(12, 34, 56, null));
        JsonObject data = events().get(0).getAsJsonObject("payload").getAsJsonObject("data");
        assertEquals(34, data.getAsJsonObject("position").get("y").getAsDouble());

        client.onClose(1006, "gone", true);
        sent.clear();
        client.onOpen(null);
        identify(0);
        client.emitChatMessage(new PlayerInfo("alice", "Alice", null, null, null, null, null, 0),
                "global", "hello", new PlayerLocation(12, 34, 56, null));
        List<JsonObject> v0Events = events();
        assertFalse(v0Events.get(v0Events.size() - 1).getAsJsonObject("payload")
                .getAsJsonObject("data").has("position"));
    }

    @Test
    void positionSnapshotRejectsDuplicatePlayers() {
        client.onOpen(null);
        identify(1);
        client.emitPlayerPositions(List.of(
                new PlayerPositionSample("alice", new PlayerLocation(1, 2, 3, null)),
                new PlayerPositionSample("alice", new PlayerLocation(4, 5, 6, null))));
        assertEquals(0, events().size());
    }

    @Test
    void outboxDropsSupersededPositionSnapshots() {
        outbox.add("player-positions", new JsonObject());
        outbox.add("chat-message", new JsonObject());
        outbox.add("player-positions", new JsonObject());
        outbox.discardType("player-positions");
        assertEquals(1, outbox.size());
        assertEquals("chat-message", outbox.unacknowledged().get(0).payload().get("type").getAsString());
    }

    @Test
    void protocolSwitchOffSendsTheVersion0Identify() {
        config.setProtocolV1Enabled(false);
        client.onOpen(null);
        JsonObject payload = frame(0).getAsJsonObject("payload");
        assertFalse(payload.has("protocolVersions"));
        assertFalse(payload.has("capabilities"));
    }

    @Test
    void manifestNamesPassTakarosValidation() {
        adapter.dimensions = List.of(DIM);
        for (String name : names(Capabilities.manifest(adapter.dimensions))) {
            assertTrue(name.matches("^[a-z][a-zA-Z0-9]*(\\.[a-z][a-zA-Z0-9-]*)*$"), name);
        }
    }

    @Test
    void manifestDeclaresProgressionAsServerOwned() {
        JsonObject progression = null;
        for (JsonElement e : Capabilities.manifest(List.of())) {
            if (e.getAsJsonObject().get("name").getAsString().equals("players.progression")) {
                progression = e.getAsJsonObject();
            }
        }
        assertNotNull(progression);
        assertEquals("server", progression.getAsJsonObject("parameters").get("source").getAsString());
    }

    private JsonObject askProgression() {
        client.onOpen(null);
        identify(1);
        sent.clear();
        client.onMessage("{\"type\":\"request\",\"requestId\":\"p1\",\"payload\":{\"action\":\"getPlayerProgression\","
                + "\"args\":\"{\\\"gameId\\\":\\\"bob\\\"}\"}}");
        return frame(0);
    }

    @Test
    void progressionOfAnUnknownPlayerIsNullNotAnError() {
        JsonObject response = askProgression();
        assertEquals("response", response.get("type").getAsString());
        assertTrue(response.get("payload").isJsonNull());
        assertFalse(response.has("error"));
    }

    @Test
    void progressionOfAKnownPlayerWithoutTracksIsAnEmptyList() {
        adapter.progression = List.of();
        assertEquals(0, askProgression().getAsJsonArray("payload").size());
    }

    @Test
    void progressionTrackLeavesOutFieldsItDoesNotHave() {
        adapter.progression = List.of(
                new ProgressionTrack("longBlade", "Long Blade", 3, 412.5, 0.25),
                new ProgressionTrack("axe", null, 10, null, null));
        JsonArray tracks = askProgression().getAsJsonArray("payload");
        JsonObject full = tracks.get(0).getAsJsonObject();
        assertEquals("longBlade", full.get("key").getAsString());
        assertEquals("Long Blade", full.get("name").getAsString());
        assertEquals(3, full.get("level").getAsInt());
        assertEquals(412.5, full.get("experience").getAsDouble());
        assertEquals(0.25, full.get("progress").getAsDouble());
        assertEquals(Set.of("key", "level"), tracks.get(1).getAsJsonObject().keySet());
    }

    @Test
    void mapDimensionCarriesAxesBoundsAndImageSource() {
        JsonObject dim = Capabilities.dimensionJson(DIM);
        assertEquals("knox-county", dim.get("id").getAsString());
        assertEquals("y", dim.getAsJsonObject("axes").getAsJsonObject("vertical").get("field").getAsString());
        assertEquals("down", dim.getAsJsonObject("axes").getAsJsonObject("vertical").get("direction").getAsString());
        assertEquals(19968, dim.getAsJsonObject("bounds").getAsJsonObject("horizontal").get("max").getAsDouble());
        JsonObject source = dim.getAsJsonObject("source");
        assertEquals("image", source.get("type").getAsString());
        assertEquals("rev-1", source.get("revision").getAsString());
        assertEquals(10, source.get("size").getAsLong());
        assertEquals("image/jpeg", source.get("mimeType").getAsString());
    }

    @Test
    void eventsBeforeIdentifyAreBufferedThenSentWithStreamAndSeq() {
        client.onOpen(null);
        client.emitLog("one");
        client.emitLog("two");
        assertEquals(1, sent.size(), "only identify before identifyResponse");

        identify(1);
        List<JsonObject> events = events();
        assertEquals(2, events.size());
        assertEquals("stream-1", events.get(0).getAsJsonObject("payload").get("streamId").getAsString());
        assertEquals(1, events.get(0).getAsJsonObject("payload").get("seq").getAsLong());
        assertEquals(2, events.get(1).getAsJsonObject("payload").get("seq").getAsLong());
        assertEquals("one", events.get(0).getAsJsonObject("payload").getAsJsonObject("data").get("msg").getAsString());
    }

    @Test
    void unacknowledgedEventsAreResentAfterReconnectAndAckedOnesAreNot() throws Exception {
        client.onOpen(null);
        identify(1);
        client.emitLog("a");
        client.emitLog("b");
        client.onMessage("{\"type\":\"eventAck\",\"payload\":{\"streamId\":\"stream-1\",\"upTo\":1},\"requestId\":\"x\"}");
        assertEquals(1, outbox.size());

        client.onClose(1006, "gone", true);
        client.emitLog("c"); // produced while down
        sent.clear();
        client.onOpen(null);
        identify(1);
        List<Long> seqs = new ArrayList<>();
        for (JsonObject e : events()) seqs.add(e.getAsJsonObject("payload").get("seq").getAsLong());
        assertEquals(List.of(2L, 3L), seqs);
    }

    @Test
    void outboxDropsTheOldestOnOverflow() {
        for (int i = 0; i < 5; i++) outbox.add("log", new JsonObject());
        assertEquals(3, outbox.size());
        assertEquals(2, outbox.dropped());
        assertEquals(3, outbox.unacknowledged().get(0).seq());
        assertEquals(0, outbox.acknowledge("other-stream", 99));
    }

    @Test
    void takaroPickingVersion0FlushesBufferedEventsInTheOldShape() {
        client.onOpen(null);
        client.emitLog("early");
        identify(0);
        client.emitLog("late");
        List<JsonObject> events = events();
        assertEquals(2, events.size());
        for (JsonObject e : events) {
            assertFalse(e.getAsJsonObject("payload").has("seq"));
            assertFalse(e.getAsJsonObject("payload").has("streamId"));
        }
        assertEquals(0, outbox.size());
    }

    @Test
    void missingProtocolVersionMeansVersion0() {
        client.onOpen(null);
        client.onMessage("{\"type\":\"identifyResponse\",\"payload\":{\"server\":{\"id\":\"gs\"}}}");
        assertEquals(0, client.protocolVersion());
        assertTrue(client.isIdentified());
    }

    @Test
    void v1ErrorsUseTheCodeShape() throws Exception {
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("getMapInfo", "r1", "{}");
        JsonObject response = frame(0);
        assertEquals("unsupported", response.getAsJsonObject("error").get("code").getAsString());
        assertFalse(response.has("payload"));
    }

    @Test
    void v0KeepsTheStringError() {
        client.onOpen(null);
        identify(0);
        sent.clear();
        request("getMapInfo", "r1", "{}");
        assertEquals("Action not implemented: getMapInfo", frame(0).get("error").getAsString());
    }

    @Test
    void v1VoidActionAnswersPayloadNullAndUnknownLocationIsNull() throws Exception {
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("kickPlayer", "r1", "{\"gameId\":\"p\",\"reason\":\"x\"}");
        request("getPlayerLocation", "r2", "{\"gameId\":\"nobody\"}");
        Thread.sleep(200);
        for (String raw : sent) {
            JsonObject r = JsonParser.parseString(raw).getAsJsonObject();
            assertTrue(r.has("payload"), raw);
            assertTrue(r.get("payload").isJsonNull(), raw);
            assertFalse(r.has("error"), raw);
        }
        assertEquals(2, sent.size());
    }

    @Test
    void v1PositionsCarryTheSingleMapDimension() throws Exception {
        adapter.dimensions = List.of(DIM);
        adapter.location = new PlayerLocation(10893.5, 9938.2, 0.0, null);
        adapter.locations = List.of(new GameLocation("Home", "Home", 100, 200, 0, null, null, 10.0, 10.0, 0.0));
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("getPlayerLocation", "r1", "{\"gameId\":\"p\"}");
        request("listLocations", "r2", "{}");
        client.emitPlayerDeath(new PlayerInfo("p", "P", null, null, null, "steam:1", null, 0),
                null, 1, 2, 0, null);
        Thread.sleep(200);
        JsonObject location = response("r1").getAsJsonObject("payload");
        assertEquals("knox-county", location.get("dimension").getAsString());
        assertEquals(10893.5, location.get("x").getAsDouble());
        JsonObject home = response("r2").getAsJsonArray("payload").get(0).getAsJsonObject();
        assertEquals("knox-county", home.getAsJsonObject("position").get("dimension").getAsString());
        JsonObject death = events().get(0).getAsJsonObject("payload").getAsJsonObject("data");
        assertEquals("knox-county", death.getAsJsonObject("position").get("dimension").getAsString());
    }

    @Test
    void charactersAreDeclaredAsServerHeldAndEndedByDeath() {
        JsonObject parameters = null;
        for (JsonElement e : Capabilities.manifest(List.of())) {
            if (e.getAsJsonObject().get("name").getAsString().equals("players.characters")) {
                parameters = e.getAsJsonObject().getAsJsonObject("parameters");
            }
        }
        assertNotNull(parameters);
        assertEquals("server", parameters.get("held").getAsString());
        assertEquals("death", parameters.getAsJsonArray("ends").get(0).getAsString());
    }

    @Test
    void version1PlayersAndEventsCarryTheCharacter() throws Exception {
        PlayerInfo player = new PlayerInfo("p", "P", null, null, null, "steam:1", null, 0)
                .withCharacter(new GameCharacter("id-1", "Valencia Gregory"));
        client.onOpen(null);
        identify(1);
        sent.clear();
        client.emitPlayerConnected(player);
        client.emitChatMessage(player, "global", "hi");
        client.emitEntityKilled(player, "Zombie", null);
        client.emitPlayerDeath(player, null, 1, 2, 0, null);
        Thread.sleep(200);
        List<JsonObject> events = events();
        assertEquals(4, events.size());
        for (JsonObject event : events) {
            JsonObject character = event.getAsJsonObject("payload").getAsJsonObject("data")
                    .getAsJsonObject("player").getAsJsonObject("character");
            assertEquals("id-1", character.get("id").getAsString());
            assertEquals("Valencia Gregory", character.get("name").getAsString());
        }
        JsonObject death = events.get(3).getAsJsonObject("payload").getAsJsonObject("data");
        assertTrue(death.get("characterEnded").getAsBoolean());
    }

    @Test
    void aPlayerWithoutACharacterSendsNoCharacterField() throws Exception {
        client.onOpen(null);
        identify(1);
        sent.clear();
        client.emitChatMessage(new PlayerInfo("p", "P", null, null, null, "steam:1", null, 0), "global", "hi");
        Thread.sleep(200);
        assertFalse(events().get(0).getAsJsonObject("payload").getAsJsonObject("data")
                .getAsJsonObject("player").has("character"));
    }

    @Test
    void version0CarriesNoCharacterData() throws Exception {
        PlayerInfo player = new PlayerInfo("p", "P", null, null, null, "steam:1", null, 0)
                .withCharacter(new GameCharacter("id-1", "Valencia Gregory"));
        client.onOpen(null);
        identify(0);
        sent.clear();
        client.emitPlayerDeath(player, null, 1, 2, 0, null);
        Thread.sleep(200);
        JsonObject death = events().get(0).getAsJsonObject("payload").getAsJsonObject("data");
        assertFalse(death.has("characterEnded"));
        assertFalse(death.getAsJsonObject("player").has("character"));
    }

    @Test
    void positionsStayWithoutDimensionOnVersion0OrWithoutAMap() throws Exception {
        adapter.location = new PlayerLocation(1, 2, 0, null);
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("getPlayerLocation", "r1", "{\"gameId\":\"p\"}");
        Thread.sleep(200);
        assertFalse(response("r1").getAsJsonObject("payload").has("dimension"));

        adapter.dimensions = List.of(DIM);
        client = newClient();
        client.onOpen(null);
        identify(0);
        sent.clear();
        request("getPlayerLocation", "r2", "{\"gameId\":\"p\"}");
        Thread.sleep(200);
        assertFalse(response("r2").getAsJsonObject("payload").has("dimension"));
    }

    @Test
    void v1ActionFailureMapsToAnErrorCode() throws Exception {
        client.onOpen(null);
        identify(1);
        sent.clear();
        adapter.failGiveWith = new IllegalArgumentException("bad item");
        request("giveItem", "r1", "{\"gameId\":\"p\",\"item\":\"Base.Axe\",\"amount\":1}");
        Thread.sleep(200);
        JsonObject error = frame(0).getAsJsonObject("error");
        assertEquals("invalid_args", error.get("code").getAsString());
        assertEquals("bad item", error.get("message").getAsString());
    }

    @Test
    void getMapImageServesTheRequestedChunk() {
        adapter.dimensions = List.of(DIM);
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("getMapImage", "r1", "{\"dimension\":\"knox-county\",\"offset\":4,\"length\":100}");
        JsonObject payload = frame(0).getAsJsonObject("payload");
        assertEquals("rev-1", payload.get("revision").getAsString());
        assertArrayEquals(new byte[] {4, 5, 6, 7, 8, 9}, Base64.getDecoder().decode(payload.get("data").getAsString()));
    }

    @Test
    void getMapImageRefusesBadArgsUnknownDimensionsAndOffsetsPastTheEnd() {
        adapter.dimensions = List.of(DIM);
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("getMapImage", "r1", "{\"dimension\":\"knox-county\",\"offset\":0,\"length\":0}");
        request("getMapImage", "r2", "{\"dimension\":\"moon\",\"offset\":0,\"length\":5}");
        request("getMapImage", "r3", "{\"dimension\":\"knox-county\",\"offset\":10,\"length\":5}");
        request("getMapImage", "r4", "{\"dimension\":\"knox-county\",\"offset\":0,\"length\":2097152}");
        assertEquals("invalid_args", frame(0).getAsJsonObject("error").get("code").getAsString());
        assertEquals("not_found", frame(1).getAsJsonObject("error").get("code").getAsString());
        assertEquals("invalid_args", frame(2).getAsJsonObject("error").get("code").getAsString());
        assertEquals("invalid_args", frame(3).getAsJsonObject("error").get("code").getAsString());
    }

    @Test
    void getMapImageIsRefusedOnVersion0() {
        adapter.dimensions = List.of(DIM);
        client.onOpen(null);
        identify(0);
        sent.clear();
        request("getMapImage", "r1", "{\"dimension\":\"knox-county\",\"offset\":0,\"length\":5}");
        assertEquals("Action not implemented: getMapImage", frame(0).get("error").getAsString());
    }

    @Test
    void capabilitiesChangedResendsTheManifestWithTheMap() {
        client.onOpen(null);
        identify(1);
        sent.clear();
        adapter.dimensions = List.of(DIM);
        client.capabilitiesChanged();
        JsonObject msg = frame(0);
        assertEquals("capabilities", msg.get("type").getAsString());
        assertTrue(msg.has("requestId"));
        assertTrue(names(msg.getAsJsonObject("payload").getAsJsonArray("capabilities")).contains("map"));
    }

    @Test
    void aMapThatLoadsDuringIdentifyIsDeclaredOnceIdentified() {
        client.onOpen(null);
        sent.clear();
        adapter.dimensions = List.of(DIM);
        identify(1);
        JsonObject msg = frame(0);
        assertEquals("capabilities", msg.get("type").getAsString());
        assertTrue(names(msg.getAsJsonObject("payload").getAsJsonArray("capabilities")).contains("map"));
    }

    @Test
    void anUnchangedMapSendsNoSecondManifest() {
        adapter.dimensions = List.of(DIM);
        client.onOpen(null);
        sent.clear();
        identify(1);
        assertTrue(sent.stream().noneMatch(raw -> raw.contains("\"type\":\"capabilities\"")));
    }

    @Test
    void capabilitiesChangedBeforeIdentifyOrOnVersion0SendsNothing() {
        client.onOpen(null);
        sent.clear();
        client.capabilitiesChanged();
        identify(0);
        client.capabilitiesChanged();
        assertTrue(sent.isEmpty());
    }

    @Test
    void identifyNamesTheGameAndTheConnectorOnBothVersions() {
        for (boolean v1 : new boolean[] {true, false}) {
            sent.clear();
            config.setProtocolV1Enabled(v1);
            client.onOpen(null);
            JsonObject payload = frame(0).getAsJsonObject("payload");
            assertEquals("zomboid", payload.get("game").getAsString());
            JsonObject connector = payload.getAsJsonObject("connector");
            assertEquals("takaro-zomboid", connector.get("name").getAsString());
            assertEquals(GameProfile.connectorVersion(), connector.get("version").getAsString());
        }
    }

    @Test
    void manifestDeclaresTheGameProfileWithVersionAndIcon() {
        client.onOpen(null);
        JsonObject profile = capability(frame(0).getAsJsonObject("payload").getAsJsonArray("capabilities"),
                "game.profile");
        JsonObject parameters = profile.getAsJsonObject("parameters");
        assertEquals("Project Zomboid", parameters.get("name").getAsString());
        assertEquals("42.20.4", parameters.get("version").getAsString());
        JsonObject icon = parameters.getAsJsonObject("icon");
        assertEquals(GameProfile.iconRevision(), icon.get("revision").getAsString());
        assertEquals(GameProfile.icon().length, icon.get("size").getAsInt());
    }

    @Test
    void unknownGameVersionIsOmittedNotSentEmpty() {
        adapter.gameVersion = null;
        client.onOpen(null);
        JsonObject parameters = capability(frame(0).getAsJsonObject("payload").getAsJsonArray("capabilities"),
                "game.profile").getAsJsonObject("parameters");
        assertFalse(parameters.has("version"));
    }

    @Test
    void getGameIconServesTheDeclaredRevisionAndAllItsBytes() {
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("getGameIcon", "g1", "{}");
        JsonObject response = frame(0);
        assertEquals("response", response.get("type").getAsString());
        assertEquals("g1", response.get("requestId").getAsString());
        JsonObject payload = response.getAsJsonObject("payload");
        assertEquals(GameProfile.iconRevision(), payload.get("revision").getAsString());
        assertArrayEquals(GameProfile.icon(), Base64.getDecoder().decode(payload.get("data").getAsString()));
    }

    @Test
    void getGameIconIsRefusedOnVersion0() {
        client.onOpen(null);
        identify(0);
        sent.clear();
        request("getGameIcon", "g1", "{}");
        assertEquals("Action not implemented: getGameIcon", frame(0).get("error").getAsString());
    }

    @Test
    void itemIconsAreDeclaredOnlyWhenTheAdapterServesThem() {
        client.onOpen(null);
        assertFalse(names(frame(0).getAsJsonObject("payload").getAsJsonArray("capabilities")).contains("items.icons"));
        sent.clear();
        adapter.supportsItemIcons = true;
        client.onOpen(null);
        assertTrue(names(frame(0).getAsJsonObject("payload").getAsJsonArray("capabilities")).contains("items.icons"));
    }

    @Test
    void listItemsReportsNoIconHashOnVersion0() throws Exception {
        adapter.supportsItemIcons = true;
        adapter.items = List.of(new GameItem("Mod.Sword", "Sword", "Weapon", HASH));
        client.onOpen(null);
        identify(0);
        sent.clear();
        request("listItems", "l1", "{}");
        assertFalse(awaitResponse("l1").getAsJsonArray("payload").get(0).getAsJsonObject().has("iconHash"));
    }

    @Test
    void getItemIconsRefusesANumericHash() {
        adapter.supportsItemIcons = true;
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("getItemIcons", "i1", "{\"hashes\":[" + "1".repeat(64) + "]}");
        assertEquals("invalid_args", response("i1").getAsJsonObject("error").get("code").getAsString());
    }

    @Test
    void listItemsReportsIconHashOnlyForItemsWithArt() throws Exception {
        adapter.supportsItemIcons = true;
        adapter.items = List.of(new GameItem("Mod.Sword", "Sword", "Weapon", HASH), new GameItem("Base.Axe", "Axe", "Weapon"));
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("listItems", "l1", "{}");
        JsonArray items = awaitResponse("l1").getAsJsonArray("payload");
        assertEquals(HASH, items.get(0).getAsJsonObject().get("iconHash").getAsString());
        assertFalse(items.get(1).getAsJsonObject().has("iconHash"));
    }

    @Test
    void getItemIconsAnswersTheBase64PngsInOrder() throws Exception {
        adapter.supportsItemIcons = true;
        adapter.icons = List.of(new ItemIcon(HASH, new byte[] {1, 2, 3}));
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("getItemIcons", "i1", "{\"hashes\":[\"" + HASH + "\"]}");
        adapter.iconsServed.await(5, java.util.concurrent.TimeUnit.SECONDS);
        JsonArray payload = awaitResponse("i1").getAsJsonArray("payload");
        assertEquals(HASH, payload.get(0).getAsJsonObject().get("hash").getAsString());
        assertArrayEquals(new byte[] {1, 2, 3}, Base64.getDecoder().decode(payload.get(0).getAsJsonObject().get("data").getAsString()));
    }

    @Test
    void getItemIconsRefusesMoreThanOneHundredHashes() {
        adapter.supportsItemIcons = true;
        client.onOpen(null);
        identify(1);
        sent.clear();
        JsonArray hashes = new JsonArray();
        for (int i = 0; i < 101; i++) hashes.add(HASH);
        JsonObject args = new JsonObject();
        args.add("hashes", hashes);
        request("getItemIcons", "i1", args.toString());
        assertEquals("invalid_args", response("i1").getAsJsonObject("error").get("code").getAsString());
    }

    @Test
    void getItemIconsAcceptsExactlyOneHundredHashes() throws Exception {
        adapter.supportsItemIcons = true;
        client.onOpen(null);
        identify(1);
        sent.clear();
        JsonArray hashes = new JsonArray();
        for (int i = 0; i < 100; i++) hashes.add(HASH);
        JsonObject args = new JsonObject();
        args.add("hashes", hashes);
        request("getItemIcons", "i1", args.toString());
        assertEquals(0, awaitResponse("i1").getAsJsonArray("payload").size());
    }

    @Test
    void getItemIconsRefusesAMalformedHash() {
        adapter.supportsItemIcons = true;
        client.onOpen(null);
        identify(1);
        sent.clear();
        request("getItemIcons", "i1", "{\"hashes\":[\"ABC\"]}");
        assertEquals("invalid_args", response("i1").getAsJsonObject("error").get("code").getAsString());
    }

    @Test
    void getItemIconsIsRefusedOnVersion0() {
        adapter.supportsItemIcons = true;
        client.onOpen(null);
        identify(0);
        sent.clear();
        request("getItemIcons", "i1", "{\"hashes\":[\"" + HASH + "\"]}");
        assertEquals("Action not implemented: getItemIcons", frame(0).get("error").getAsString());
    }

    // --- helpers ---

    private static JsonObject capability(JsonArray manifest, String name) {
        for (JsonElement e : manifest) {
            if (name.equals(e.getAsJsonObject().get("name").getAsString())) return e.getAsJsonObject();
        }
        throw new AssertionError("no " + name + " in the manifest");
    }

    @Test
    void takaroSideRefusalsAreTransient() {
        for (String reason : List.of("internal", "timeout", "unavailable", "rate_limited", " Internal ")) {
            assertTrue(TakaroWebSocketClient.isTransientRefusal(reason), reason);
        }
        for (String reason : Arrays.asList("invalid_args", "unauthorized", "", null)) {
            assertFalse(TakaroWebSocketClient.isTransientRefusal(reason), String.valueOf(reason));
        }
    }

    @Test
    void anInternalIdentifyErrorKeepsTheBackoff() {
        config.setReconnectDelay(60_000);
        client.onOpen(null);
        client.onMessage("{\"type\":\"identifyResponse\",\"error\":{\"code\":\"internal\","
                + "\"message\":\"Internal error identifying game server.\"},\"requestId\":\"i\"}");
        client.onClose(1008, "internal", true);
        assertTrue(adapter.logs.stream().anyMatch(l -> l.startsWith("Reconnecting in")), adapter.logs.toString());
        assertTrue(adapter.logs.stream().noneMatch(l -> l.contains("registrationToken")), adapter.logs.toString());
        client.retire();
    }

    @Test
    void aRejectedTokenWaitsForAConfigEdit() {
        config.setReconnectDelay(60_000);
        client.onOpen(null);
        client.onMessage("{\"type\":\"identifyResponse\",\"error\":{\"code\":\"invalid_args\","
                + "\"message\":\"Invalid registrationToken provided.\"},\"requestId\":\"i\"}");
        client.onClose(1008, "invalid_args", true);
        assertTrue(adapter.logs.stream().noneMatch(l -> l.startsWith("Reconnecting in")), adapter.logs.toString());
        assertTrue(adapter.logs.stream().anyMatch(l -> l.contains("registrationToken")), adapter.logs.toString());
    }

    @Test
    void receiptTimeoutCannotDeadlockPinnedSocketTeardown() throws Exception {
        config.setReconnectEnabled(false);
        // Send/isOpen are faked; close and teardown use the pinned Java-WebSocket engine.
        client = new TakaroWebSocketClient(new URI("ws://localhost:9999"), adapter, config, outbox, nowNanos::get) {
            @Override public void send(String text) { sent.add(text); }
            @Override public boolean isOpen() { return true; }
        };
        client.onOpen(null);
        identify(1);
        client.emitPlayerPositions(List.of(new PlayerPositionSample("alice", new PlayerLocation(1, 2, 3, null))));
        nowNanos.addAndGet(TimeUnit.SECONDS.toNanos(30));
        var engine = (org.java_websocket.WebSocketImpl) client.getConnection();
        var held = new java.util.concurrent.CountDownLatch(1);
        var tearDown = new java.util.concurrent.CountDownLatch(1);
        var failures = new java.util.concurrent.atomic.AtomicReference<Throwable>();
        Thread reader = new Thread(() -> {
            try {
                synchronized (engine) {
                    held.countDown();
                    if (!tearDown.await(2, TimeUnit.SECONDS)) throw new AssertionError("watchdog not started");
                    engine.closeConnection(1006, "peer gone", true);
                }
            } catch (Throwable t) { failures.set(t); }
        }, "test-socket-reader");
        Thread watchdog = new Thread(() -> {
            try { client.canPushPositions(); } catch (Throwable t) { failures.set(t); }
        }, "test-game-watchdog");
        reader.setDaemon(true);
        watchdog.setDaemon(true);
        reader.start();
        assertTrue(held.await(2, TimeUnit.SECONDS));
        watchdog.start();
        long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2);
        while (watchdog.getState() != Thread.State.BLOCKED && watchdog.isAlive() && System.nanoTime() < deadline)
            Thread.onSpinWait();
        boolean blockedOnSocket = watchdog.getState() == Thread.State.BLOCKED;
        tearDown.countDown();
        reader.join(2000);
        watchdog.join(2000);
        assertTrue(blockedOnSocket, "watchdog must reach the real socket monitor");
        assertFalse(reader.isAlive(), "socket onClose must acquire positionLock without inversion");
        assertFalse(watchdog.isAlive(), "game-thread timeout must finish");
        assertNull(failures.get());
        assertFalse(client.isIdentified());
        client.retire();
    }

    @Test
    void unreadableRosterWithdrawsAndRestoresPushInIdentifyAndCapabilityUpdates() {
        client.onOpen(null);
        identify(1);
        sent.clear();
        client.setPositionPushAvailable(false);
        assertFalse(names(frame(0).getAsJsonObject("payload").getAsJsonArray("capabilities"))
                .contains("events.player-positions"));
        assertFalse(client.canPushPositions());
        client.setPositionPushAvailable(false);
        assertEquals(1, sent.size(), "unchanged unreadability does not spam manifests");
        client.onOpen(null);
        assertFalse(names(frame(1).getAsJsonObject("payload").getAsJsonArray("capabilities"))
                .contains("events.player-positions"), "reconnect keeps the withdrawn capability");
        identify(1);
        sent.clear();
        client.setPositionPushAvailable(true);
        assertTrue(names(frame(0).getAsJsonObject("payload").getAsJsonArray("capabilities"))
                .contains("events.player-positions"));
        assertTrue(client.canPushPositions());
    }

    private void identify(int version) {
        client.onMessage("{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs\",\"protocolVersion\":"
                + version + "},\"requestId\":\"i\"}");
    }

    private void request(String action, String requestId, String args) {
        JsonObject request = new JsonObject();
        request.addProperty("type", "request");
        request.addProperty("requestId", requestId);
        JsonObject payload = new JsonObject();
        payload.addProperty("action", action);
        payload.addProperty("args", args);
        request.add("payload", payload);
        client.onMessage(request.toString());
    }

    private JsonObject frame(int i) {
        return JsonParser.parseString(sent.get(i)).getAsJsonObject();
    }

    private JsonObject awaitResponse(String requestId) throws InterruptedException {
        for (int i = 0; i < 500; i++) {
            for (String raw : new ArrayList<>(sent)) {
                JsonObject f = JsonParser.parseString(raw).getAsJsonObject();
                if (f.has("requestId") && requestId.equals(f.get("requestId").getAsString())) return f;
            }
            Thread.sleep(10);
        }
        throw new AssertionError("no response to " + requestId + " in " + sent);
    }

    private JsonObject response(String requestId) {
        for (String raw : sent) {
            JsonObject f = JsonParser.parseString(raw).getAsJsonObject();
            if (f.has("requestId") && requestId.equals(f.get("requestId").getAsString())) return f;
        }
        throw new AssertionError("no response to " + requestId + " in " + sent);
    }

    private List<JsonObject> events() {
        List<JsonObject> out = new ArrayList<>();
        for (String raw : sent) {
            JsonObject f = JsonParser.parseString(raw).getAsJsonObject();
            if ("gameEvent".equals(f.get("type").getAsString())) out.add(f);
        }
        return out;
    }

    private static Set<String> names(JsonArray manifest) {
        Set<String> out = new HashSet<>();
        for (JsonElement e : manifest) out.add(e.getAsJsonObject().get("name").getAsString());
        return out;
    }

    private static class FakeAdapter implements GameAdapter {
        List<MapDimension> dimensions = List.of();
        List<ProgressionTrack> progression = null;
        PlayerLocation location;
        List<GameLocation> locations = List.of();
        RuntimeException failGiveWith;
        String gameVersion = "42.20.4";
        boolean supportsItemIcons;
        List<GameItem> items = List.of();
        List<ItemIcon> icons = List.of();
        final java.util.concurrent.CountDownLatch iconsServed = new java.util.concurrent.CountDownLatch(1);

        @Override public boolean supportsItemIcons() { return supportsItemIcons; }
        @Override public List<ItemIcon> readItemIcons(List<String> hashes) { iconsServed.countDown(); return icons; }

        @Override public String getGameVersion() { return gameVersion; }

        final List<String> logs = new CopyOnWriteArrayList<>();

        @Override public void logInfo(String msg) { logs.add(msg); }
        @Override public void logWarning(String msg) { logs.add(msg); }
        @Override public void runOnMainThread(Runnable task) { task.run(); }
        @Override public void setEventEmitter(EventEmitter emitter) { }
        @Override public PlayerInfo getPlayer(String gameId) { return null; }
        @Override public List<PlayerInfo> getPlayers() { return List.of(); }
        @Override public PlayerLocation getPlayerLocation(String gameId) { return location; }
        @Override public List<InventoryItem> getPlayerInventory(String gameId) { return List.of(); }
        @Override public List<ProgressionTrack> getPlayerProgression(String gameId) { return progression; }
        @Override public List<GameItem> listItems() { return items; }
        @Override public List<GameEntity> listEntities() { return List.of(); }
        @Override public List<GameLocation> listLocations() { return locations; }
        @Override public void giveItem(String gameId, String itemCode, int amount, String quality) {
            if (failGiveWith != null) throw failGiveWith;
        }
        @Override public void sendMessage(String message, String senderName, String recipientGameId) { }
        @Override public CommandResult executeConsoleCommand(String command) { return new CommandResult(true, "", null); }
        @Override public void teleportPlayer(String gameId, double x, double y, double z, String dimension) { }
        @Override public void kickPlayer(String gameId, String reason) { }
        @Override public void banPlayer(String gameId, String reason, String expiresAt) { }
        @Override public void unbanPlayer(String gameId) { }
        @Override public List<BanEntry> listBans() { return List.of(); }
        @Override public void shutdownServer() { }
        @Override public List<MapDimension> getMapDimensions() { return dimensions; }

        @Override
        public MapImageChunk readMapImage(String dimension, long offset, int length) {
            if (dimensions.isEmpty() || !dimensions.get(0).id().equals(dimension)) {
                throw new ProtocolException(ProtocolException.NOT_FOUND, "no " + dimension);
            }
            if (offset >= IMAGE.length) throw new ProtocolException(ProtocolException.INVALID_ARGS, "past end");
            return new MapImageChunk("rev-1", Arrays.copyOfRange(IMAGE, (int) offset,
                    (int) Math.min(IMAGE.length, offset + length)));
        }
    }
}
