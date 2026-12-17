package io.takaro.minecraft.core;

import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import io.takaro.minecraft.core.config.ConfigFile;
import io.takaro.minecraft.core.config.PropertiesConfigFormat;
import io.takaro.minecraft.core.pairing.Pairing;
import io.takaro.minecraft.core.pairing.PairingBackoff;
import io.takaro.minecraft.core.pairing.PairingStore;
import org.java_websocket.WebSocket;
import org.java_websocket.handshake.ClientHandshake;
import org.java_websocket.server.WebSocketServer;
import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.Assumptions;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.URI;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.attribute.PosixFilePermissions;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.Optional;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.function.BooleanSupplier;

import static org.junit.jupiter.api.Assertions.*;

/** The pairing path of the connector against a fake Takaro that speaks the documented frames. */
class PairingContractTest {

    private static final String URL_A = "http://link.test/pair/AAAAAAAAAAAA";
    private static final String URL_B = "http://link.test/pair/BBBBBBBBBBBB";
    private static final String IDENTITY = "identity-secret-xyz";

    interface Script {
        void onIdentify(WebSocket conn, JsonObject payload, int count);
    }

    static final class FakeTakaro extends WebSocketServer {
        final List<JsonObject> identifies = new CopyOnWriteArrayList<>();
        final List<Long> identifyTimes = new CopyOnWriteArrayList<>();
        final List<JsonObject> others = new CopyOnWriteArrayList<>();
        final List<WebSocket> conns = new CopyOnWriteArrayList<>();
        volatile int pings;
        volatile Script script = (conn, payload, count) -> required(conn, "A", URL_A);

        FakeTakaro(int port) {
            super(new InetSocketAddress("127.0.0.1", port));
            setReuseAddr(true);
        }

        @Override public void onOpen(WebSocket conn, ClientHandshake handshake) { conns.add(conn); }
        @Override public void onClose(WebSocket conn, int code, String reason, boolean remote) {}
        @Override public void onError(WebSocket conn, Exception ex) {}
        @Override public void onStart() {}

        @Override
        public void onMessage(WebSocket conn, String message) {
            JsonObject msg = JsonParser.parseString(message).getAsJsonObject();
            String type = msg.get("type").getAsString();
            if ("ping".equals(type)) {
                pings++;
                conn.send("{\"type\":\"pong\",\"payload\":null}");
            } else if ("identify".equals(type)) {
                JsonObject payload = msg.getAsJsonObject("payload");
                identifies.add(payload);
                identifyTimes.add(System.currentTimeMillis());
                script.onIdentify(conn, payload, identifies.size());
            } else {
                others.add(msg);
                if ("gameEvent".equals(type)) {
                    JsonObject payload = msg.getAsJsonObject("payload");
                    conn.send("{\"type\":\"eventAck\",\"payload\":{\"streamId\":\"" + payload.get("streamId").getAsString()
                            + "\",\"upTo\":" + payload.get("seq").getAsLong() + "}}");
                }
            }
        }

        WebSocket last() {
            return conns.get(conns.size() - 1);
        }

        static void required(WebSocket conn, String code, String url) {
            conn.send("{\"type\":\"identifyResponse\",\"payload\":{\"pairingRequired\":{\"code\":\"" + code
                    + "\",\"url\":\"" + url + "\",\"expiresAt\":\"2030-01-01T00:00:00.000Z\"},\"protocolVersion\":1}}");
        }

        static void paired(WebSocket conn, String domain) {
            conn.send("{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs-1\",\"protocolVersion\":1,"
                    + "\"identityToken\":\"" + IDENTITY + "\",\"domainName\":\"" + domain + "\"}}");
        }

        static void refuse(WebSocket conn, String code, String message, Integer retryAfter) {
            conn.send("{\"type\":\"identifyResponse\",\"payload\":null,\"error\":{\"code\":\"" + code
                    + "\",\"message\":\"" + message + "\""
                    + (retryAfter != null ? ",\"details\":{\"retryAfterSeconds\":" + retryAfter + "}" : "") + "}}");
            conn.close(1008, code);
        }

        static void tokenSuccess(WebSocket conn) {
            conn.send("{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs-9\",\"protocolVersion\":1}}");
        }
    }

    /** Collects every line at every level. */
    static final class Lines extends TakaroConnectorTestSupport.LogAdapter {
        final List<String> debugLines = new CopyOnWriteArrayList<>();

        @Override
        public void logDebug(String msg) { debugLines.add(msg); }

        List<String> all() {
            List<String> all = new ArrayList<>(infos);
            all.addAll(warnings);
            all.addAll(debugLines);
            return all;
        }

        long count(String text) {
            return all().stream().filter(l -> l.contains(text)).count();
        }
    }

    @TempDir
    Path dir;

    private FakeTakaro takaro;
    private TakaroConnector connector;
    private TakaroWebSocketClient directClient;
    private final Lines adapter = new Lines();
    private int port;

    @AfterEach
    void stop() throws Exception {
        if (directClient != null) directClient.shutdown();
        if (connector != null) connector.shutdown();
        if (takaro != null) takaro.stop(1000);
    }

    private static int freePort() throws Exception {
        try (ServerSocket s = new ServerSocket(0)) {
            return s.getLocalPort();
        }
    }

    private static void await(String what, long millis, BooleanSupplier condition) throws InterruptedException {
        long deadline = System.currentTimeMillis() + millis;
        while (!condition.getAsBoolean()) {
            if (System.currentTimeMillis() > deadline) fail("timed out waiting for " + what);
            Thread.sleep(20);
        }
    }

    private void await(String what, BooleanSupplier condition) throws InterruptedException {
        await(what, 10_000, condition);
    }

    private FakeTakaro startTakaro(Script script) throws Exception {
        port = freePort();
        takaro = new FakeTakaro(port);
        takaro.script = script;
        takaro.start();
        return takaro;
    }

    private Path pairingFile() {
        return dir.resolve(PairingStore.FILE_NAME);
    }

    private static PairingBackoff fastBackoff() {
        return new PairingBackoff(50, 400, 100, () -> 0);
    }

    private TakaroConfig config(String token) {
        TakaroConfig config = new TakaroConfig();
        config.setWsUrl("ws://127.0.0.1:" + port + "/");
        config.setRegistrationToken(token);
        config.setIdentityToken(token.isEmpty() ? "" : "id-1");
        return config;
    }

    private TakaroConnector connect(TakaroConfig config, Map<String, String> env) {
        connector = new TakaroConnector(adapter, config, Optional.empty(), pairingFile(), env::get, () -> 42, fastBackoff());
        connector.connect();
        return connector;
    }

    private TakaroConnector connect(TakaroConfig config) {
        return connect(config, Map.of());
    }

    private void pairInAdvance(String domain) throws Exception {
        PairingStore store = new PairingStore(pairingFile());
        store.load();
        store.ensureSecret();
        store.savePaired(IDENTITY, domain);
    }

    private static boolean isTheLink(String line, String url) {
        return line.equals(url);
    }

    @Test
    void identifyCarriesTheSecretAndNothingThatNamesAnotherPath() throws Exception {
        startTakaro((c, p, n) -> FakeTakaro.required(c, "A", URL_A));
        connect(config(""));
        await("identify", () -> takaro.identifies.size() == 1);

        JsonObject payload = takaro.identifies.get(0);
        assertTrue(payload.get("serverSecret").getAsString().matches("^[A-Za-z0-9_-]{43,128}$"));
        assertTrue(payload.get("uptimeSeconds").getAsJsonPrimitive().isNumber());
        assertEquals(42, payload.get("uptimeSeconds").getAsLong());
        assertEquals("[1]", payload.get("protocolVersions").toString());
        for (String key : List.of("registrationToken", "identityToken", "name", "referralPartnerId")) {
            assertFalse(payload.has(key), key);
        }
        assertEquals(PairingStore.State.SECRET_ONLY, new PairingStore(pairingFile()).load());
    }

    @Test
    void thePartnerIdIsSentOnBothPathsWhenSet() throws Exception {
        startTakaro((c, p, n) -> FakeTakaro.required(c, "A", URL_A));
        TakaroConfig pairing = config("");
        pairing.setPartnerId("host-7");
        connect(pairing);
        await("pairing identify", () -> takaro.identifies.size() == 1);
        assertEquals("host-7", takaro.identifies.get(0).get("referralPartnerId").getAsString());
        connector.shutdown();

        takaro.script = (c, p, n) -> FakeTakaro.tokenSuccess(c);
        TakaroConfig token = config("reg");
        token.setPartnerId("host-7");
        connector = new TakaroConnector(adapter, token, Optional.empty(), dir.resolve("other.json"), Map.<String, String>of()::get,
                () -> 1, fastBackoff());
        connector.connect();
        await("token identify", () -> takaro.identifies.size() == 2);
        assertEquals("host-7", takaro.identifies.get(1).get("referralPartnerId").getAsString());
    }

    @Test
    void theLinkIsPrintedOnceOnItsOwnLineAndAgainOnlyForANewCode() throws Exception {
        startTakaro((c, p, n) -> {
            FakeTakaro.required(c, "A", URL_A);
            if (n == 1) c.close(1006, "gone");
        });
        connect(config(""));
        await("second identify", () -> takaro.identifies.size() >= 2);
        Thread.sleep(200);
        assertEquals(1, adapter.infos.stream().filter(l -> isTheLink(l, URL_A)).count(), adapter.infos.toString());

        FakeTakaro.required(takaro.last(), "B", URL_B);
        await("new code", () -> adapter.infos.stream().anyMatch(l -> isTheLink(l, URL_B)));
        FakeTakaro.required(takaro.last(), "B", URL_B);
        Thread.sleep(200);
        assertEquals(1, adapter.infos.stream().filter(l -> isTheLink(l, URL_B)).count());
        assertEquals(2, adapter.infos.stream().filter(l -> l.contains("this server can be connected to Takaro")).count());
        assertTrue(adapter.warnings.isEmpty(), adapter.warnings.toString());
    }

    @Test
    void whileWaitingItPingsDoesNotTimeOutAndSendsNothingElse() throws Exception {
        startTakaro((c, p, n) -> FakeTakaro.required(c, "A", URL_A));
        Pairing pairing = new Pairing(adapter, new PairingStore(pairingFile()), () -> false, () -> {}, () -> 1,
                fastBackoff(), () -> false);
        assertTrue(pairing.readStore());
        assertTrue(pairing.prepareSecret());
        TakaroConfig settings = config("");
        directClient = new TakaroWebSocketClient(new URI("ws://127.0.0.1:" + port + "/"), adapter, settings, "config",
                new EventOutbox(), null, null, pairing);
        directClient.setPingIntervalMillis(100);
        directClient.setHandshakeTimeoutMillis(300);
        directClient.connect();
        await("link", () -> adapter.infos.stream().anyMatch(l -> isTheLink(l, URL_A)));

        directClient.emitPlayerDisconnected("1", "someone");
        Thread.sleep(3300); // the watchdog ticks once a second

        assertTrue(takaro.pings >= 3, "pings: " + takaro.pings);
        assertEquals(1, takaro.identifies.size(), "no handshake timeout while waiting");
        assertTrue(takaro.others.isEmpty(), "nothing but ping and identify while waiting: " + takaro.others);
    }

    @Test
    void aPairedAnswerOnTheWaitingSocketStoresThePairingAndSendsWhatWaited() throws Exception {
        startTakaro((c, p, n) -> FakeTakaro.required(c, "A", URL_A));
        connect(config(""));
        await("link", () -> adapter.infos.stream().anyMatch(l -> isTheLink(l, URL_A)));
        adapter.emitter.emitPlayerDisconnected("1", "someone");

        FakeTakaro.paired(takaro.last(), "My Community");
        await("paired block", () -> adapter.infos.stream()
                .anyMatch(l -> l.contains("this server is now connected to the Takaro Domain \"My Community\".")));
        await("queued event", () -> takaro.others.stream().anyMatch(m -> "gameEvent".equals(m.get("type").getAsString())));

        PairingStore stored = new PairingStore(pairingFile());
        assertEquals(PairingStore.State.PAIRED, stored.load());
        assertEquals("My Community", stored.domainName());
        assertTrue(adapter.infos.stream().anyMatch(l -> l.contains("Undo pairing on this server")));
        assertTrue(adapter.infos.stream().anyMatch(l -> l.contains("Identified successfully, server ID: gs-1, protocol v1")));
        assertEquals(1, takaro.identifies.size(), "no restart and no new identify");
    }

    @Test
    void aRestartedServerShowsOneLineAndNoLink() throws Exception {
        pairInAdvance("My Community");
        startTakaro((c, p, n) -> FakeTakaro.paired(c, "My Community"));
        connect(config(""));
        await("connected", () -> adapter.infos.stream().anyMatch(l -> l.startsWith("Takaro: connected to the Takaro Domain \"My Community\"")));

        PairingStore stored = new PairingStore(pairingFile());
        stored.load();
        assertEquals(stored.secret(), takaro.identifies.get(0).get("serverSecret").getAsString());
        assertTrue(adapter.infos.stream().noneMatch(l -> l.contains("can be connected to Takaro")));
        assertTrue(adapter.infos.stream().noneMatch(l -> l.contains("is now connected")));
    }

    @Test
    void aBusyTakaroIsWaitedForAsLongAsItAsks() throws Exception {
        for (String code : List.of("too_many_waiting", "rate_limited")) {
            takaro = null;
            startTakaro((c, p, n) -> {
                if (n == 1) FakeTakaro.refuse(c, code, "Takaro is full.", 1);
                else FakeTakaro.required(c, "A", URL_A);
            });
            connect(config(""));
            await("second identify", 5000, () -> takaro.identifies.size() == 2);
            long gap = takaro.identifyTimes.get(1) - takaro.identifyTimes.get(0);
            assertTrue(gap >= 1000, code + " retried after " + gap + " ms");
            assertEquals(1, adapter.warnings.stream().filter(l -> l.contains("Takaro is busy: Takaro is full.")).count());
            connector.shutdown();
            takaro.stop(1000);
            adapter.warnings.clear();
        }
    }

    @Test
    void aClosedWindowStopsConnectingUntilTheServerRestarts() throws Exception {
        startTakaro((c, p, n) -> FakeTakaro.refuse(c, "pairing_window_closed", "The window is closed.", null));
        TakaroConnector c = connect(config(""));
        await("refusal", () -> adapter.warnings.stream().anyMatch(l -> l.contains("nobody connected this server to Takaro within an hour")));
        Thread.sleep(800);
        c.connect();
        Thread.sleep(300);
        assertEquals(1, takaro.identifies.size());
        assertEquals(1, adapter.warnings.stream().filter(l -> l.contains("within an hour")).count());
    }

    @Test
    void aTokenPastedAfterTheWindowClosedStillConnects() throws Exception {
        startTakaro((c, p, n) -> {
            if (p.has("registrationToken")) FakeTakaro.tokenSuccess(c);
            else FakeTakaro.refuse(c, "pairing_window_closed", "The window is closed.", null);
        });
        TakaroConnector c = connect(config(""));
        await("refusal", () -> adapter.warnings.stream().anyMatch(l -> l.contains("within an hour")));

        c.applyConfig(config("reg"));
        await("token identify", () -> takaro.identifies.size() == 2);
        assertEquals("reg", takaro.identifies.get(1).get("registrationToken").getAsString());
    }

    @Test
    void aPairingFileThatCannotBeSavedIsRetriedQuietly() throws Exception {
        Assumptions.assumeTrue(posix());
        Assumptions.assumeFalse("root".equals(System.getProperty("user.name")));
        startTakaro((c, p, n) -> FakeTakaro.required(c, "A", URL_A));
        Path readOnly = Files.createDirectory(dir.resolve("read-only"));
        Files.setPosixFilePermissions(readOnly, PosixFilePermissions.fromString("r-x------"));
        try {
            connector = new TakaroConnector(adapter, config(""), Optional.empty(), readOnly.resolve(PairingStore.FILE_NAME),
                    Map.<String, String>of()::get, () -> 42, fastBackoff());
            connector.connect();
            connector.connect();
            connector.connect();

            assertEquals(1, adapter.warnings.stream().filter(l -> l.contains("could not save")).count(), adapter.warnings.toString());
            assertEquals(0, adapter.count("target-check"), adapter.infos.toString());
            assertEquals(0, takaro.conns.size());
        } finally {
            Files.setPosixFilePermissions(readOnly, PosixFilePermissions.fromString("rwx------"));
        }
    }

    @Test
    void aRemovedServerWhosePairingCannotBeForgottenDoesNotLoopToTheToken() throws Exception {
        Assumptions.assumeTrue(posix());
        Assumptions.assumeFalse("root".equals(System.getProperty("user.name")));
        pairInAdvance("My Community");
        startTakaro((c, p, n) -> {
            if (p.has("registrationToken")) FakeTakaro.tokenSuccess(c);
            else FakeTakaro.required(c, "A", URL_A);
        });
        Files.setPosixFilePermissions(dir, PosixFilePermissions.fromString("r-x------"));
        try {
            connect(config("reg"));
            await("link", () -> adapter.infos.stream().anyMatch(l -> isTheLink(l, URL_A)));
            Thread.sleep(500);
            assertEquals(1, takaro.identifies.size(), "no reconnect loop");
            assertEquals(1, adapter.warnings.stream().filter(l -> l.contains("could not update")).count());
        } finally {
            Files.setPosixFilePermissions(dir, PosixFilePermissions.fromString("rwx------"));
        }
    }

    private boolean posix() {
        return dir.getFileSystem().supportedFileAttributeViews().contains("posix");
    }

    @Test
    void otherRefusalsReconnectAfterTheBackoffAndAreShownOncePerStreak() throws Exception {
        String[] codes = {"pairing_idle", "internal", "invalid_args", "something_new"};
        for (String code : codes) {
            takaro = null;
            adapter.warnings.clear();
            startTakaro((c, p, n) -> {
                if (n <= 3) FakeTakaro.refuse(c, code, "No luck.", null);
                else FakeTakaro.required(c, "A", URL_A);
            });
            connect(config(""));
            await(code + " retried", 8000, () -> takaro.identifies.size() >= 4);
            long shown = adapter.warnings.stream().filter(l -> l.contains("No luck.")).count();
            assertEquals("pairing_idle".equals(code) ? 0 : 1, shown, code + ": " + adapter.warnings);
            connector.shutdown();
            takaro.stop(1000);
        }
    }

    @Test
    void aDomainThatIsNotAvailableRecoversWhenPairedLater() throws Exception {
        pairInAdvance("My Community");
        startTakaro((c, p, n) -> {
            if (n == 1) FakeTakaro.refuse(c, "invalid_args", "This game server's Domain is not available.", null);
            else FakeTakaro.paired(c, "My Community");
        });
        connect(config(""));
        await("recovered", () -> adapter.infos.stream().anyMatch(l -> l.contains("Identified successfully")));
        assertEquals(1, adapter.warnings.stream().filter(l -> l.contains("Domain is not available")).count());
    }

    @Test
    void aRemovedServerForgetsItsPairingAndOffersALinkAgain() throws Exception {
        pairInAdvance("My Community");
        startTakaro((c, p, n) -> FakeTakaro.required(c, "A", URL_A));
        connect(config(""));
        await("link", () -> adapter.infos.stream().anyMatch(l -> isTheLink(l, URL_A)));

        assertTrue(adapter.infos.stream().anyMatch(l -> l.contains("this server was removed from Takaro")));
        PairingStore stored = new PairingStore(pairingFile());
        assertEquals(PairingStore.State.SECRET_ONLY, stored.load());
    }

    @Test
    void aRemovedServerWithATokenConnectsWithTheTokenInstead() throws Exception {
        pairInAdvance("My Community");
        startTakaro((c, p, n) -> {
            if (p.has("registrationToken")) FakeTakaro.tokenSuccess(c);
            else FakeTakaro.required(c, "A", URL_A);
        });
        connect(config("reg"));
        await("token identify", () -> takaro.identifies.size() == 2);

        JsonObject second = takaro.identifies.get(1);
        assertEquals("reg", second.get("registrationToken").getAsString());
        assertFalse(second.has("serverSecret"));
        assertTrue(adapter.infos.stream().noneMatch(l -> isTheLink(l, URL_A)));
    }

    @Test
    void aClosedWindowOnAPairedServerWithATokenConnectsWithTheToken() throws Exception {
        pairInAdvance("My Community");
        startTakaro((c, p, n) -> {
            if (p.has("registrationToken")) FakeTakaro.tokenSuccess(c);
            else FakeTakaro.refuse(c, "pairing_window_closed", "Closed.", null);
        });
        connect(config("reg"));
        await("token identify", () -> takaro.identifies.size() == 2);
        assertEquals("reg", takaro.identifies.get(1).get("registrationToken").getAsString());
        assertEquals(PairingStore.State.SECRET_ONLY, new PairingStore(pairingFile()).load());
    }

    @Test
    void aClosedWindowOnAPairedServerWithoutATokenSaysItWasRemoved() throws Exception {
        pairInAdvance("My Community");
        startTakaro((c, p, n) -> FakeTakaro.refuse(c, "pairing_window_closed", "Closed.", null));
        connect(config(""));
        await("message", () -> adapter.warnings.stream().anyMatch(l -> l.contains("this server was removed from Takaro, and links")));
        Thread.sleep(400);
        assertEquals(1, takaro.identifies.size());
    }

    @Test
    void aTokenOnAnUnpairedServerWorksAsBefore() throws Exception {
        startTakaro((c, p, n) -> FakeTakaro.tokenSuccess(c));
        TakaroConfig token = config("reg");
        token.setPartnerId("host-7");
        connect(token);
        await("identified", () -> adapter.infos.stream().anyMatch(l -> l.contains("Identified successfully, server ID: gs-9")));

        JsonObject payload = takaro.identifies.get(0);
        assertEquals(List.of("identityToken", "registrationToken", "game", "connector", "protocolVersions",
                "capabilities", "referralPartnerId"), new ArrayList<>(payload.keySet()));
        assertEquals("id-1", payload.get("identityToken").getAsString());
        assertEquals("reg", payload.get("registrationToken").getAsString());
        assertEquals(GameProfile.GAME, payload.get("game").getAsString());
        assertEquals("[0,1]", payload.get("protocolVersions").toString());
        assertFalse(Files.exists(pairingFile()), "a token install never gets a pairing file");
    }

    @Test
    void aRefusedTokenStillStopsWithTheTokenBanner() throws Exception {
        startTakaro((c, p, n) -> c.close(1008, "unauthorized"));
        connect(config("bad"));
        await("banner", () -> adapter.warnings.stream().anyMatch(l -> l.contains("Takaro refused the connection (unauthorized)")));
        Thread.sleep(600);
        assertEquals(1, takaro.identifies.size());
        assertFalse(Files.exists(pairingFile()));
    }

    @Test
    void aTokenAddedToAPairedServerIsIgnoredAndTheConsoleSaysSo() throws Exception {
        pairInAdvance("My Community");
        port = freePort();
        takaro = new FakeTakaro(port);
        takaro.script = (c, p, n) -> FakeTakaro.paired(c, "My Community");
        takaro.start();
        Path file = dir.resolve("takaro.properties");
        Files.writeString(file, "takaro.websocket.url=ws://127.0.0.1:" + port + "/\n"
                + "takaro.authentication.identity_token=\n"
                + "takaro.authentication.registration_token=first\n");
        ConfigFile cf = new ConfigFile(file, new PropertiesConfigFormat(), adapter, Map.<String, String>of()::get, () -> "uuid-1");
        connector = new TakaroConnector(adapter, cf, Optional.empty());
        connector.start();
        await("connected", () -> adapter.infos.stream().anyMatch(l -> l.contains("Identified successfully")));

        JsonObject identify = takaro.identifies.get(0);
        assertTrue(identify.has("serverSecret"));
        assertFalse(identify.has("registrationToken"));
        assertEquals(1, adapter.infos.stream().filter(l -> l.contains("the registration token is ignored")).count());

        Files.writeString(file, Files.readString(file).replace("registration_token=first", "registration_token=second"));
        connector.checkConfig();
        Thread.sleep(300);
        assertEquals(1, takaro.identifies.size(), "a token change on a paired server does not reconnect");
        assertEquals(2, adapter.infos.stream().filter(l -> l.contains("the registration token is ignored")).count());
    }

    @Test
    void theOffSwitchMeansNoConnectionAndExactlyOneLine() throws Exception {
        startTakaro((c, p, n) -> FakeTakaro.required(c, "A", URL_A));
        Path file = dir.resolve("takaro.properties");
        ConfigFile cf = new ConfigFile(file, new PropertiesConfigFormat(), adapter, Map.<String, String>of()::get, () -> "uuid-1");
        connector = new TakaroConnector(adapter, cf, Optional.empty(), pairingFile(),
                Map.of("TAKARO_ENABLED", "false")::get, () -> 1, fastBackoff());
        connector.start();
        connector.connect();
        Thread.sleep(500);
        connector.checkConfig();

        assertEquals(0, takaro.conns.size());
        assertEquals(List.of("Takaro is switched off (TAKARO_ENABLED=false). This server does not connect to Takaro."),
                adapter.all());
        assertFalse(Files.exists(file), "the connector creates no config file");
        assertFalse(Files.exists(pairingFile()));
    }

    @Test
    void anUnreachableTakaroDoesNotDelayStartAndIsReportedOnce() throws Exception {
        port = freePort();
        Path file = dir.resolve("takaro.properties");
        Files.writeString(file, "takaro.websocket.url=ws://127.0.0.1:" + port + "/\n"
                + "takaro.authentication.identity_token=\n"
                + "takaro.authentication.registration_token=\n");
        ConfigFile cf = new ConfigFile(file, new PropertiesConfigFormat(), adapter, Map.<String, String>of()::get, () -> "uuid-1");
        connector = new TakaroConnector(adapter, cf, Optional.empty(), pairingFile(), Map.<String, String>of()::get,
                () -> 1, fastBackoff());

        long began = System.nanoTime();
        connector.start();
        long tookMillis = (System.nanoTime() - began) / 1_000_000;
        assertTrue(tookMillis < 1000, "start took " + tookMillis + " ms");

        await("report", () -> adapter.warnings.stream().anyMatch(l -> l.contains("could not reach ws://127.0.0.1:" + port)));
        Thread.sleep(800);
        assertEquals(1, adapter.warnings.stream().filter(l -> l.contains("could not reach")).count(), adapter.warnings.toString());
        assertTrue(adapter.warnings.stream().noneMatch(l -> l.startsWith("WebSocket error")));
        assertTrue(adapter.infos.stream().noneMatch(l -> l.startsWith("Reconnecting in")));

        takaro = new FakeTakaro(port);
        takaro.start();
        await("it keeps trying", () -> takaro.identifies.size() >= 1);
    }

    @Test
    void anUnreadablePairingFileStopsEverythingUntilItIsFixed() throws Exception {
        startTakaro((c, p, n) -> FakeTakaro.required(c, "A", URL_A));
        Files.writeString(pairingFile(), "garbage");
        Path file = dir.resolve("takaro.properties");
        Files.writeString(file, "takaro.websocket.url=ws://127.0.0.1:" + port + "/\n"
                + "takaro.authentication.identity_token=\n"
                + "takaro.authentication.registration_token=tok\n");
        ConfigFile cf = new ConfigFile(file, new PropertiesConfigFormat(), adapter, Map.<String, String>of()::get, () -> "uuid-1");
        connector = new TakaroConnector(adapter, cf, Optional.empty());
        connector.start();
        connector.checkConfig();
        connector.checkConfig();
        Thread.sleep(300);

        assertEquals(0, takaro.conns.size(), "not even with a token");
        assertEquals(1, adapter.warnings.stream().filter(l -> l.contains("could not read")).count(), adapter.warnings.toString());
        assertEquals("garbage", Files.readString(pairingFile()));

        Files.delete(pairingFile());
        connector.checkConfig();
        await("connects once the file is fixed", () -> takaro.identifies.size() == 1);
        assertEquals("tok", takaro.identifies.get(0).get("registrationToken").getAsString());
    }

    @Test
    void noLogLineEverHoldsTheSecretOrThePairedIdentity() throws Exception {
        startTakaro((c, p, n) -> FakeTakaro.required(c, "A", URL_A));
        TakaroConfig config = config("");
        config.setDebugEnabled(true);
        config.setPartnerId("partner-secret-id");
        connect(config);
        await("link", () -> adapter.infos.stream().anyMatch(l -> isTheLink(l, URL_A)));
        FakeTakaro.paired(takaro.last(), "My Community");
        await("paired", () -> adapter.infos.stream().anyMatch(l -> l.contains("is now connected")));
        takaro.script = (c, p, n) -> FakeTakaro.paired(c, "My Community");
        takaro.last().close();
        await("reconnect", () -> takaro.identifies.size() >= 2);
        Thread.sleep(300);

        String secret = takaro.identifies.get(0).get("serverSecret").getAsString();
        assertFalse(adapter.debugLines.isEmpty(), "debug lines were captured");
        for (String line : adapter.all()) {
            assertFalse(line.contains(secret), line);
            assertFalse(line.contains(IDENTITY), line);
            assertFalse(line.contains("partner-secret-id"), line);
        }
        assertEquals(1, adapter.all().stream().filter(l -> isTheLink(l, URL_A)).count());
    }
}
