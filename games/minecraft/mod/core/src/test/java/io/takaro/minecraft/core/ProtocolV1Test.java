package io.takaro.minecraft.core;

import com.google.gson.JsonArray;
import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import io.takaro.minecraft.core.icons.ItemIconCatalog;
import io.takaro.minecraft.core.map.PngWriter;
import io.takaro.minecraft.core.map.TestRegions;
import io.takaro.minecraft.core.map.WorldMap;
import io.takaro.minecraft.core.model.GameItem;
import io.takaro.minecraft.core.model.PlayerLocation;
import io.takaro.minecraft.core.model.PositionSample;
import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

import java.net.URI;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.Base64;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ConcurrentLinkedQueue;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicLong;
import java.util.stream.Collectors;

import static org.junit.jupiter.api.Assertions.*;

class ProtocolV1Test {

    @TempDir
    Path dir;

    private final List<String> sent = new CopyOnWriteArrayList<>();
    private volatile boolean open = true;
    private WorldMap worldMap;
    private final TakaroConnectorTest.TestAdapter adapter = new TakaroConnectorTest.TestAdapter();
    private final AtomicLong positionClock = new AtomicLong(TimeUnit.SECONDS.toNanos(100));
    // Position frames wait here until a test runs them, as the sender thread would.
    private final ConcurrentLinkedQueue<Runnable> positionSends = new ConcurrentLinkedQueue<>();
    private volatile boolean sendPositionsInline = true;
    private volatile boolean sendThrows;

    @AfterEach
    void tearDown() {
        if (worldMap != null) worldMap.close();
    }

    private TakaroWebSocketClient client(boolean mapEnabled, EventOutbox outbox) throws Exception {
        TakaroConfig config = new TakaroConfig();
        config.setMapEnabled(mapEnabled);
        config.setIdentityToken("id");
        config.setRegistrationToken("reg");
        if (mapEnabled) {
            Map<Integer, Map<String, Object>> chunks = new HashMap<>();
            chunks.put(0, TestRegions.chunk(0, 0, "minecraft:grass_block", (x, z) -> 64, false));
            TestRegions.writeRegion(dir.resolve("region/r.0.0.mca"), chunks);
            worldMap = new WorldMap(List.of(new WorldMap.Dimension("overworld", "Overworld", dir.resolve("region"), false)),
                    TestRegions.colors(), s -> {});
        }
        return new TakaroWebSocketClient(new URI("ws://localhost:9999"), adapter,
                config, "config", outbox, worldMap, null, new ReconnectPolicy(), positionClock::get,
                task -> { if (sendPositionsInline) task.run(); else positionSends.add(task); }) {
            @Override
            public void send(String text) {
                if (sendThrows) throw new org.java_websocket.exceptions.WebsocketNotConnectedException();
                sent.add(text);
            }

            @Override
            public boolean isOpen() { return open; }
        };
    }

    private static JsonObject json(String s) {
        return JsonParser.parseString(s).getAsJsonObject();
    }

    private List<JsonObject> sentOfType(String type) {
        return sent.stream().map(ProtocolV1Test::json).filter(m -> type.equals(m.get("type").getAsString()))
                .collect(Collectors.toList());
    }

    private static String identifyResponse(int protocol) {
        return "{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs-1\",\"protocolVersion\":" + protocol + "}}";
    }

    private static String request(String id, String action, String args) {
        JsonObject payload = new JsonObject();
        payload.addProperty("action", action);
        payload.addProperty("args", args);
        JsonObject msg = new JsonObject();
        msg.addProperty("type", "request");
        msg.addProperty("requestId", id);
        msg.add("payload", payload);
        return msg.toString();
    }

    private JsonObject awaitResponse(String requestId) throws InterruptedException {
        for (int i = 0; i < 200; i++) {
            for (String s : sent) {
                JsonObject m = json(s);
                if ("response".equals(m.get("type").getAsString()) && requestId.equals(m.get("requestId").getAsString())) {
                    return m;
                }
            }
            Thread.sleep(25);
        }
        fail("no response to " + requestId);
        return null;
    }

    @Test
    void identifyOffersV1WithTheCapabilityManifestAndTheMap() throws Exception {
        TakaroWebSocketClient client = client(true, new EventOutbox());
        client.onOpen(null);

        JsonObject identify = sentOfType("identify").get(0).getAsJsonObject("payload");
        assertEquals("[0,1]", identify.get("protocolVersions").toString());
        JsonArray caps = identify.getAsJsonArray("capabilities");
        List<String> names = new ArrayList<>();
        caps.forEach(c -> names.add(c.getAsJsonObject().get("name").getAsString()));
        for (String action : TakaroWebSocketClient.ACTION_CAPABILITIES) assertTrue(names.contains(action), action);
        assertTrue(names.contains("events.chat-message"));
        JsonObject positions = caps.asList().stream().map(JsonElement::getAsJsonObject)
                .filter(c -> c.get("name").getAsString().equals("events.player-positions")).findFirst().orElseThrow();
        assertEquals(3, positions.getAsJsonObject("parameters").get("intervalSeconds").getAsInt());
        JsonObject map = caps.asList().stream().map(JsonElement::getAsJsonObject)
                .filter(c -> c.get("name").getAsString().equals("map")).findFirst().orElseThrow();
        JsonObject dim = map.getAsJsonObject("parameters").getAsJsonArray("dimensions").get(0).getAsJsonObject();
        assertEquals("overworld", dim.get("id").getAsString());
        assertEquals("down", dim.getAsJsonObject("axes").getAsJsonObject("vertical").get("direction").getAsString());
        assertEquals(-512, dim.getAsJsonObject("bounds").getAsJsonObject("horizontal").get("min").getAsInt());
        assertEquals("tiled", dim.getAsJsonObject("source").get("type").getAsString());
    }

    @Test
    void identifyDeclaresProgressionAsServerOwned() throws Exception {
        TakaroWebSocketClient client = client(false, new EventOutbox());
        client.onOpen(null);

        JsonObject progression = sentOfType("identify").get(0).getAsJsonObject("payload")
                .getAsJsonArray("capabilities").asList().stream().map(JsonElement::getAsJsonObject)
                .filter(c -> c.get("name").getAsString().equals("players.progression")).findFirst().orElseThrow();
        assertEquals("server", progression.getAsJsonObject("parameters").get("source").getAsString());
    }

    @Test
    void progressionAnswersTheXpLevelBarAndPointsWithoutTheGameThread() throws Exception {
        TakaroWebSocketClient client = client(false, new EventOutbox());
        client.onMessage(identifyResponse(1));
        adapter.progression.record("uuid-1", 13, 0.42f, 512);

        client.onMessage(request("p1", "getPlayerProgression", "{\"gameId\":\"uuid-1\"}"));

        assertEquals("[{\"key\":\"character\",\"name\":\"Level\",\"level\":13,\"experience\":512,\"progress\":0.42}]",
                awaitResponse("p1").get("payload").toString());
        assertFalse(adapter.mainThreadUsed);
    }

    @Test
    void progressionKeepsAnUnreadablePlayerBarInsideZeroToOne() throws Exception {
        TakaroWebSocketClient client = client(false, new EventOutbox());
        client.onMessage(identifyResponse(1));

        adapter.progression.record("over", 1, 1.5f, 0);
        adapter.progression.record("under", 1, -0.5f, 0);
        adapter.progression.record("nan", 1, Float.NaN, 0);
        client.onMessage(request("over", "getPlayerProgression", "{\"gameId\":\"over\"}"));
        client.onMessage(request("under", "getPlayerProgression", "{\"gameId\":\"under\"}"));
        client.onMessage(request("nan", "getPlayerProgression", "{\"gameId\":\"nan\"}"));

        assertEquals(1, progress(awaitResponse("over")));
        assertEquals(0, progress(awaitResponse("under")));
        assertEquals(0, progress(awaitResponse("nan")));
    }

    private static double progress(JsonObject response) {
        return response.getAsJsonArray("payload").get(0).getAsJsonObject().get("progress").getAsDouble();
    }

    @Test
    void progressionAnswersNullForAPlayerTheServerHasNotSeen() throws Exception {
        TakaroWebSocketClient client = client(false, new EventOutbox());
        client.onMessage(identifyResponse(1));

        client.onMessage(request("p1", "getPlayerProgression", "{\"gameId\":\"nobody\"}"));
        client.onMessage(request("p2", "getPlayerProgression", "{\"gameId\":null}"));

        assertTrue(awaitResponse("p1").get("payload").isJsonNull());
        assertTrue(awaitResponse("p2").get("payload").isJsonNull());
    }

    @Test
    void progressionIsNotAnsweredOnVersionZero() throws Exception {
        TakaroWebSocketClient client = client(false, new EventOutbox());
        client.onMessage(identifyResponse(0));

        client.onMessage(request("p1", "getPlayerProgression", "{\"gameId\":\"uuid-1\"}"));

        assertTrue(awaitResponse("p1").has("error"));
    }

    @Test
    void positionSnapshotsUseV1AndDoNotQueueWhileDisconnected() throws Exception {
        EventOutbox outbox = new EventOutbox("stream-positions");
        TakaroWebSocketClient client = client(false, outbox);
        List<PositionSample> sample = List.of(new PositionSample("uuid-1",
                new PlayerLocation(1.25, 64, -8.5, "overworld")));

        client.emitPlayerPositions(sample);
        assertEquals(0, outbox.size());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));
        positionClock.addAndGet(TimeUnit.SECONDS.toNanos(3));
        client.emitPlayerPositions(sample);

        JsonObject payload = sentOfType("gameEvent").get(0).getAsJsonObject("payload");
        assertEquals("player-positions", payload.get("type").getAsString());
        String positionStream = payload.get("streamId").getAsString();
        assertNotEquals("stream-positions", positionStream);
        assertEquals(1, payload.get("seq").getAsLong());
        assertEquals(0, outbox.size());
        JsonObject row = payload.getAsJsonObject("data").getAsJsonArray("positions").get(0).getAsJsonObject();
        assertEquals("uuid-1", row.get("gameId").getAsString());
        assertEquals(-8.5, row.getAsJsonObject("position").get("z").getAsDouble());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));
        positionClock.addAndGet(TimeUnit.SECONDS.toNanos(3));
        client.emitPlayerPositions(sample);
        JsonObject afterReconnect = sentOfType("gameEvent").get(1).getAsJsonObject("payload");
        assertNotEquals(positionStream, afterReconnect.get("streamId").getAsString());
        assertEquals(1, afterReconnect.get("seq").getAsLong());
        assertEquals(0, outbox.size());
    }

    @Test
    void positionSnapshotIsBuiltAndSentOffTheCapturingThread() throws Exception {
        sendPositionsInline = false;
        TakaroWebSocketClient client = client(false, new EventOutbox());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));
        positionClock.addAndGet(TimeUnit.SECONDS.toNanos(3));
        List<PositionSample> sample = List.of(new PositionSample("uuid-1",
                new PlayerLocation(1, 64, 2, "overworld")));

        client.emitPlayerPositions(sample);
        assertTrue(sentOfType("gameEvent").isEmpty(), "the capturing thread does not serialise or send");
        assertFalse(client.acceptsPlayerPositions(), "the reserved snapshot counts as in flight");
        positionSends.poll().run();
        assertEquals(1, sentOfType("gameEvent").get(0).getAsJsonObject("payload").get("seq").getAsLong());
    }

    @Test
    void aPositionSnapshotThatCannotLeaveGivesItsSeqBack() throws Exception {
        TakaroWebSocketClient client = client(false, new EventOutbox());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));
        positionClock.addAndGet(TimeUnit.SECONDS.toNanos(3));
        List<PositionSample> sample = List.of(new PositionSample("uuid-1",
                new PlayerLocation(1, 64, 2, "overworld")));

        sendThrows = true;
        client.emitPlayerPositions(sample);
        assertTrue(sentOfType("gameEvent").isEmpty());
        assertTrue(client.acceptsPlayerPositions(), "a snapshot that never left does not wait for an ack");

        sendThrows = false;
        client.emitPlayerPositions(sample);
        assertEquals(1, sentOfType("gameEvent").get(0).getAsJsonObject("payload").get("seq").getAsLong(),
                "Takaro counts a seq gap as a dropped event");
    }

    @Test
    void aSnapshotQueuedBeforeAReconnectIsNotSentOnTheNewStream() throws Exception {
        sendPositionsInline = false;
        TakaroWebSocketClient client = client(false, new EventOutbox());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));
        positionClock.addAndGet(TimeUnit.SECONDS.toNanos(3));
        client.emitPlayerPositions(List.of(new PositionSample("uuid-1",
                new PlayerLocation(1, 64, 2, "overworld"))));
        Runnable stale = positionSends.poll();

        client.onOpen(null);
        client.onMessage(identifyResponse(1));
        stale.run();

        assertTrue(sentOfType("gameEvent").isEmpty(), "an old-stream snapshot never leaves on a new connection");
    }

    @Test
    void chatEventIncludesPositionWhenKnown() throws Exception {
        TakaroWebSocketClient client = client(false, new EventOutbox());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));
        client.emitChatMessage("uuid-1", "Steve", "global", "save here",
                new PlayerLocation(100, 70, 200, "nether"));
        JsonObject data = sentOfType("gameEvent").get(0).getAsJsonObject("payload").getAsJsonObject("data");
        assertEquals(100, data.getAsJsonObject("position").get("x").getAsDouble());
        assertEquals("nether", data.getAsJsonObject("position").get("dimension").getAsString());
    }

    @Test
    void withoutTheMapSettingIdentifyStillOffersV1WithoutTheMap() throws Exception {
        TakaroWebSocketClient client = client(false, new EventOutbox());
        client.onOpen(null);

        JsonObject identify = sentOfType("identify").get(0).getAsJsonObject("payload");
        assertEquals("[0,1]", identify.get("protocolVersions").toString());
        List<String> names = new ArrayList<>();
        identify.getAsJsonArray("capabilities").forEach(c -> names.add(c.getAsJsonObject().get("name").getAsString()));
        assertTrue(names.contains("game.profile"));
        assertTrue(names.contains("players.list"));
        assertFalse(names.contains("map"));
    }

    @Test
    void v0EventsRaisedBeforeIdentifyAreSentPlainAfterIt() throws Exception {
        EventOutbox outbox = new EventOutbox("stream-c");
        TakaroWebSocketClient client = client(false, outbox);
        client.onOpen(null);
        client.emitChatMessage("u1", "Steve", "global", "early");
        assertTrue(sentOfType("gameEvent").isEmpty());

        client.onMessage(identifyResponse(0));
        JsonObject payload = sentOfType("gameEvent").get(0).getAsJsonObject("payload");
        assertEquals("early", payload.getAsJsonObject("data").get("msg").getAsString());
        assertFalse(payload.has("seq"));
        assertEquals(0, outbox.size());
    }

    @Test
    void consoleChatIsSentWithoutAPlayer() throws Exception {
        TakaroWebSocketClient client = client(true, new EventOutbox("stream-d"));
        client.onOpen(null);
        client.onMessage(identifyResponse(1));
        client.emitChatMessage(null, null, "global", "server restart soon");
        JsonObject data = sentOfType("gameEvent").get(0).getAsJsonObject("payload").getAsJsonObject("data");
        assertEquals("server restart soon", data.get("msg").getAsString());
        assertFalse(data.has("player"));
    }

    @Test
    void eventsCarryStreamAndSeqAndAreResentUntilAcked() throws Exception {
        EventOutbox outbox = new EventOutbox("stream-a");
        TakaroWebSocketClient client = client(true, outbox);
        client.onOpen(null);

        // Raised before identify: held, not sent.
        client.emitChatMessage("u1", "Steve", "global", "early");
        assertTrue(sentOfType("gameEvent").isEmpty());

        client.onMessage(identifyResponse(1));
        client.emitChatMessage("u1", "Steve", "global", "late");
        List<JsonObject> events = sentOfType("gameEvent");
        assertEquals(2, events.size());
        JsonObject first = events.get(0).getAsJsonObject("payload");
        assertEquals("stream-a", first.get("streamId").getAsString());
        assertEquals(1, first.get("seq").getAsLong());
        assertEquals("early", first.getAsJsonObject("data").get("msg").getAsString());
        assertEquals(2, events.get(1).getAsJsonObject("payload").get("seq").getAsLong());

        client.onMessage("{\"type\":\"eventAck\",\"requestId\":\"r\",\"payload\":{\"streamId\":\"stream-a\",\"upTo\":1}}");
        assertEquals(1, outbox.size());

        // Reconnect: only the unacked event goes again, with its original seq.
        sent.clear();
        client.onOpen(null);
        client.onMessage(identifyResponse(1));
        List<JsonObject> resent = sentOfType("gameEvent");
        assertEquals(1, resent.size());
        assertEquals(2, resent.get(0).getAsJsonObject("payload").get("seq").getAsLong());
    }

    @Test
    void eventsFromManyThreadsLeaveInSeqOrder() throws Exception {
        // Takaro drops any seq at or below one it has seen, so an event that is overtaken is lost.
        TakaroConfig config = new TakaroConfig();
        config.setIdentityToken("id");
        config.setRegistrationToken("reg");
        TakaroWebSocketClient client = new TakaroWebSocketClient(new URI("ws://localhost:9999"), adapter,
                config, "config", new EventOutbox("stream-t"), null) {
            @Override
            public void send(String text) {
                Thread.yield();
                sent.add(text);
            }

            @Override
            public boolean isOpen() { return open; }
        };
        client.onOpen(null);
        client.onMessage(identifyResponse(1));
        int threads = 8;
        int each = 400;
        List<Thread> workers = new ArrayList<>();
        java.util.concurrent.CountDownLatch go = new java.util.concurrent.CountDownLatch(1);
        for (int t = 0; t < threads; t++) {
            Thread w = new Thread(() -> {
                try {
                    go.await();
                } catch (InterruptedException e) {
                    return;
                }
                for (int i = 0; i < each; i++) client.emitLog("line " + i);
            });
            workers.add(w);
            w.start();
        }
        go.countDown();
        for (Thread w : workers) w.join();
        List<JsonObject> events = sentOfType("gameEvent");
        assertEquals(threads * each, events.size());
        long last = 0;
        for (JsonObject e : events) {
            long seq = e.getAsJsonObject("payload").get("seq").getAsLong();
            assertTrue(seq > last, "seq " + seq + " sent after " + last);
            last = seq;
        }
    }

    @Test
    void anEventRaisedDuringIdentifyWaitsForTheBacklog() throws Exception {
        TakaroConfig config = new TakaroConfig();
        config.setIdentityToken("id");
        config.setRegistrationToken("reg");
        TakaroWebSocketClient[] holder = new TakaroWebSocketClient[1];
        TakaroConnectorTest.TestAdapter racing = new TakaroConnectorTest.TestAdapter() {
            @Override
            public void logInfo(String msg) {
                super.logInfo(msg);
                if (!msg.startsWith("Identified successfully")) return;
                // Another thread raises an event just as the protocol switches to v1.
                Thread other = new Thread(() -> holder[0].emitLog("raced"));
                other.start();
                try {
                    other.join(300);
                } catch (InterruptedException e) {
                    Thread.currentThread().interrupt();
                }
            }
        };
        TakaroWebSocketClient client = new TakaroWebSocketClient(new URI("ws://localhost:9999"), racing,
                config, "config", new EventOutbox("stream-r"), null) {
            @Override
            public void send(String text) { sent.add(text); }

            @Override
            public boolean isOpen() { return open; }
        };
        holder[0] = client;
        client.onOpen(null);
        client.emitLog("held 1");
        client.emitLog("held 2");
        client.onMessage(identifyResponse(1));
        long deadline = System.currentTimeMillis() + 5000;
        while (sentOfType("gameEvent").size() < 3 && System.currentTimeMillis() < deadline) Thread.sleep(10);
        List<Long> seqs = sentOfType("gameEvent").stream()
                .map(e -> e.getAsJsonObject("payload").get("seq").getAsLong()).collect(Collectors.toList());
        assertEquals(List.of(1L, 2L, 3L), seqs);
    }

    @Test
    void whenTakaroPicksV0EventsStayPlain() throws Exception {
        EventOutbox outbox = new EventOutbox("stream-b");
        TakaroWebSocketClient client = client(true, outbox);
        client.onOpen(null);
        client.onMessage(identifyResponse(0));

        client.emitChatMessage("u1", "Steve", "global", "hi");
        JsonObject payload = sentOfType("gameEvent").get(0).getAsJsonObject("payload");
        assertFalse(payload.has("seq"));
        assertFalse(payload.has("streamId"));
        assertEquals(0, outbox.size());
    }

    @Test
    void servesMapTilesAsBase64Png() throws Exception {
        TakaroWebSocketClient client = client(true, new EventOutbox());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));

        client.onMessage(request("t1", "getMapTile", "{\"dimension\":\"overworld\",\"zoom\":0,\"x\":0,\"y\":0}"));
        JsonObject tile = awaitResponse("t1").getAsJsonObject("payload");
        assertEquals("image/png", tile.get("mimeType").getAsString());
        byte[] png = Base64.getDecoder().decode(tile.get("data").getAsString());
        assertEquals((byte) 0x89, png[0]);
        assertEquals('P', png[1]);
    }

    private TakaroWebSocketClient iconClient(ItemIconCatalog catalog, TakaroConnectorTest.TestAdapter adapter) throws Exception {
        TakaroConfig config = new TakaroConfig();
        config.setIdentityToken("id");
        config.setRegistrationToken("reg");
        return new TakaroWebSocketClient(new URI("ws://localhost:9999"), adapter, config, "config",
                new EventOutbox(), null, catalog) {
            @Override
            public void send(String text) { sent.add(text); }

            @Override
            public boolean isOpen() { return open; }
        };
    }

    private ItemIconCatalog iconCatalog(String item, byte[] png) throws Exception {
        Path texture = dir.resolve("assets/mymod/textures/item/" + item + ".png");
        Files.createDirectories(texture.getParent());
        Files.write(texture, png);
        return new ItemIconCatalog(List.of(dir), s -> {}, System.err::println);
    }

    private static class ItemsAdapter extends TakaroConnectorTest.TestAdapter {
        @Override
        public List<GameItem> listItems() {
            return List.of(new GameItem("mymod:ruby", "Ruby", ""), new GameItem("minecraft:stick", "Stick", ""));
        }
    }

    @Test
    void itemIconsAreDeclaredOnlyWithACatalog() throws Exception {
        assertFalse(iconClient(null, new ItemsAdapter()).capabilities().toString().contains("items.icons"));
        ItemIconCatalog catalog = iconCatalog("ruby", PngWriter.write(new int[]{0xff112233}, 1, 1));
        assertTrue(iconClient(catalog, new ItemsAdapter()).capabilities().toString().contains("\"items.icons\""));
    }

    @Test
    void listItemsReportsTheHashOfTheBytesGetItemIconsServes() throws Exception {
        byte[] png = PngWriter.write(new int[]{0xff112233}, 1, 1);
        ItemIconCatalog catalog = iconCatalog("ruby", png);
        catalog.buildInBackground(List.of("mymod:ruby", "minecraft:stick"));
        TakaroWebSocketClient client = iconClient(catalog, new ItemsAdapter());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));

        client.onMessage(request("items", "listItems", "{}"));
        JsonArray items = awaitResponse("items").getAsJsonArray("payload");
        JsonObject ruby = items.get(0).getAsJsonObject();
        String hash = ruby.get("iconHash").getAsString();
        assertEquals(java.util.HexFormat.of().formatHex(java.security.MessageDigest.getInstance("SHA-256").digest(png)), hash);
        assertFalse(items.get(1).getAsJsonObject().has("iconHash"));

        client.onMessage(request("icons", "getItemIcons", "{\"hashes\":[\"" + hash + "\"]}"));
        JsonArray icons = awaitResponse("icons").getAsJsonArray("payload");
        assertEquals(1, icons.size());
        assertEquals(hash, icons.get(0).getAsJsonObject().get("hash").getAsString());
        assertArrayEquals(png, Base64.getDecoder().decode(icons.get(0).getAsJsonObject().get("data").getAsString()));
    }

    @Test
    void getItemIconsRefusesARequestOutsideTheLimits() throws Exception {
        ItemIconCatalog catalog = iconCatalog("ruby", PngWriter.write(new int[]{0xff112233}, 1, 1));
        catalog.build(List.of("mymod:ruby"));
        TakaroWebSocketClient client = iconClient(catalog, new ItemsAdapter());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));

        String hash = "a".repeat(64);
        String tooMany = "[" + String.join(",", java.util.Collections.nCopies(101, "\"" + hash + "\"")) + "]";
        for (String[] bad : new String[][]{{"n1", "{\"hashes\":[]}"}, {"n2", "{\"hashes\":" + tooMany + "}"},
                {"n3", "{\"hashes\":[\"ABC\"]}"}, {"n4", "{}"}}) {
            client.onMessage(request(bad[0], "getItemIcons", bad[1]));
            assertEquals("invalid_args", awaitResponse(bad[0]).getAsJsonObject("error").get("code").getAsString());
        }

        String exactly100 = "[" + String.join(",", java.util.Collections.nCopies(100, "\"" + hash + "\"")) + "]";
        client.onMessage(request("ok", "getItemIcons", "{\"hashes\":" + exactly100 + "}"));
        assertEquals(0, awaitResponse("ok").getAsJsonArray("payload").size());
    }

    @Test
    void v0HasNoIconHashAndNoGetItemIcons() throws Exception {
        ItemIconCatalog catalog = iconCatalog("ruby", PngWriter.write(new int[]{0xff112233}, 1, 1));
        catalog.build(List.of("mymod:ruby"));
        TakaroWebSocketClient client = iconClient(catalog, new ItemsAdapter());
        client.onOpen(null);
        client.onMessage(identifyResponse(0));

        client.onMessage(request("items", "listItems", "{}"));
        assertFalse(awaitResponse("items").getAsJsonArray("payload").get(0).getAsJsonObject().has("iconHash"));
    }

    @Test
    void anAbandonedIconBuildStillAnswersListItems() throws Exception {
        ItemIconCatalog catalog = iconCatalog("ruby", PngWriter.write(new int[]{0xff112233}, 1, 1));
        TakaroWebSocketClient client = iconClient(catalog, new ItemsAdapter());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));

        catalog.abandon(new IllegalStateException("registry unavailable"));
        client.onMessage(request("items", "listItems", "{}"));
        assertFalse(awaitResponse("items").getAsJsonArray("payload").get(0).getAsJsonObject().has("iconHash"));
    }

    @Test
    void v1ErrorsCarryProtocolCodes() throws Exception {
        TakaroWebSocketClient client = client(true, new EventOutbox());
        client.onOpen(null);
        client.onMessage(identifyResponse(1));

        client.onMessage(request("e1", "getMapTile", "{\"dimension\":\"overworld\",\"zoom\":9,\"x\":0,\"y\":0}"));
        assertEquals("invalid_args", awaitResponse("e1").getAsJsonObject("error").get("code").getAsString());

        client.onMessage(request("e2", "getMapTile", "{\"x\":0,\"y\":0,\"z\":0}"));
        assertEquals("invalid_args", awaitResponse("e2").getAsJsonObject("error").get("code").getAsString());

        client.onMessage(request("e3", "getMapImage", "{}"));
        assertEquals("unsupported", awaitResponse("e3").getAsJsonObject("error").get("code").getAsString());

        // An unknown player is a null payload on v1, not {}.
        client.onMessage(request("e4", "getPlayerLocation", "{\"gameId\":\"nobody\"}"));
        JsonObject r = awaitResponse("e4");
        assertTrue(r.has("payload"));
        assertTrue(r.get("payload").isJsonNull());
        assertFalse(r.has("error"));
    }

    @Test
    void aGiveOrTeleportThatChangedNothingIsAnError() throws Exception {
        TakaroConnectorTest.TestAdapter adapter = new TakaroConnectorTest.TestAdapter() {
            @Override
            public void giveItem(String gameId, String itemCode, int amount, String quality) {
                if (!"online".equals(gameId)) throw new PlayerNotOnlineException(gameId);
                throw new IllegalArgumentException("unknown item: " + itemCode);
            }

            @Override
            public void teleportPlayer(String gameId, double x, double y, double z, String dimension) {
                throw new PlayerNotOnlineException(gameId);
            }
        };
        TakaroConfig config = new TakaroConfig();
        TakaroWebSocketClient client = new TakaroWebSocketClient(new URI("ws://localhost:9999"), adapter, config) {
            @Override
            public void send(String text) { sent.add(text); }

            @Override
            public boolean isOpen() { return open; }
        };
        client.onOpen(null);
        client.onMessage(identifyResponse(1));

        client.onMessage(request("g1", "giveItem", "{\"player\":{\"gameId\":\"online\"},\"item\":\"minecraft:nope\",\"amount\":1}"));
        assertEquals("invalid_args", awaitResponse("g1").getAsJsonObject("error").get("code").getAsString());

        client.onMessage(request("g2", "giveItem", "{\"player\":{\"gameId\":\"gone\"},\"item\":\"minecraft:stone\",\"amount\":1}"));
        assertEquals("not_found", awaitResponse("g2").getAsJsonObject("error").get("code").getAsString());

        client.onMessage(request("g3", "giveItem", "{\"item\":\"minecraft:stone\",\"amount\":1}"));
        assertEquals("invalid_args", awaitResponse("g3").getAsJsonObject("error").get("code").getAsString());

        client.onMessage(request("t1", "teleportPlayer", "{\"player\":{\"gameId\":\"gone\"},\"x\":1,\"y\":2,\"z\":3}"));
        assertEquals("not_found", awaitResponse("t1").getAsJsonObject("error").get("code").getAsString());
    }

    @Test
    void aV1IdentifyErrorIsNotTakenForSuccess() throws Exception {
        TakaroConnectorTest.TestAdapter adapter = new TakaroConnectorTest.TestAdapter();
        TakaroConfig config = new TakaroConfig();
        config.setMapEnabled(true);
        TakaroWebSocketClient client = new TakaroWebSocketClient(new URI("ws://localhost:9999"), adapter, config) {
            @Override
            public void send(String text) { sent.add(text); }

            @Override
            public boolean isOpen() { return false; }
        };
        client.onMessage("{\"type\":\"identifyResponse\",\"payload\":null,"
                + "\"error\":{\"code\":\"no_shared_protocol_version\",\"message\":\"no shared protocol version\"}}");
        assertTrue(adapter.infos.stream().noneMatch(s -> s.startsWith("Identified")));
        assertTrue(adapter.warnings.stream().anyMatch(s -> s.contains("no shared protocol version")));
        assertFalse(client.isV1());
    }

    @Test
    void aSilentOpenConnectionIsDroppedSoItReconnects() throws Exception {
        java.util.concurrent.atomic.AtomicInteger drops = new java.util.concurrent.atomic.AtomicInteger();
        TakaroConfig config = new TakaroConfig();
        TakaroWebSocketClient client = new TakaroWebSocketClient(new URI("ws://localhost:9999"),
                new TakaroConnectorTest.TestAdapter(), config, "config", new EventOutbox(), null) {
            @Override
            public void send(String text) { sent.add(text); }

            @Override
            public boolean isOpen() { return open; }

            @Override
            void dropConnection() { drops.incrementAndGet(); }
        };
        client.setSilenceLimitMillis(200);
        client.onMessage(identifyResponse(0));

        // Takaro keeps talking: no drop.
        client.onMessage("{\"type\":\"connected\",\"payload\":{}}");
        client.checkSilence();
        assertEquals(0, drops.get());

        Thread.sleep(300);
        client.checkSilence();
        assertEquals(1, drops.get());
        // Not identified any more: a second tick does not drop again.
        client.checkSilence();
        assertEquals(1, drops.get());
    }
}
