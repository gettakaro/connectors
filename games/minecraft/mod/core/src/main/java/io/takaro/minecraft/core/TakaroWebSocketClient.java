package io.takaro.minecraft.core;

import com.google.gson.JsonArray;
import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import io.takaro.minecraft.core.icons.ItemIconCatalog;
import io.takaro.minecraft.core.map.WorldMap;
import io.takaro.minecraft.core.model.*;
import io.takaro.minecraft.core.pairing.Pairing;
import io.takaro.minecraft.core.target.RuntimeIdentity;
import org.java_websocket.client.WebSocketClient;
import org.java_websocket.handshake.ServerHandshake;

import java.net.URI;
import java.util.Base64;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.Executor;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.RejectedExecutionException;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.TimeUnit;
import java.util.regex.Pattern;
import java.util.function.LongSupplier;

public class TakaroWebSocketClient extends WebSocketClient implements EventEmitter {

    private final GameAdapter adapter;
    private final TakaroConfig config;
    private final ScheduledExecutorService scheduler = Executors.newSingleThreadScheduledExecutor(r -> {
        Thread t = new Thread(r, "takaro-reconnect");
        t.setDaemon(true);
        return t;
    });
    private final ReconnectPolicy reconnectPolicy;
    private final java.util.Random jitter = new java.util.Random();
    private volatile boolean shouldReconnect = true;
    private volatile boolean closed;
    private final String configPath;
    private final EventOutbox outbox;
    private String positionStreamId;
    private long positionSeq;
    private final LongSupplier positionClock;
    // Serialises and sends position snapshots, so the server thread that captured them only reads the game.
    private final Executor positionSender;
    private long waitingPositionSeq, positionQueuedAt, nextPositionAt, connectionOpenedAt;
    private static final long POSITION_ACK_TIMEOUT_NANOS = TimeUnit.SECONDS.toNanos(30);
    private final WorldMap worldMap;
    private final ItemIconCatalog itemIcons;
    // The protocol Takaro chose in the last identifyResponse; 0 until then and on every reconnect.
    private volatile int protocol;

    // Takaro answers every app-level ping with a pong, so an identified socket with no inbound
    // frame for this long is dead even though it still reads open: a blackholed path never sends
    // a reset, and Takaro can drop its side without a close frame (staging 2026-10-12).
    static final long SILENCE_LIMIT_MILLIS = ReconnectPolicy.INBOUND_TIMEOUT_MILLIS;
    private volatile long silenceLimitMillis = SILENCE_LIMIT_MILLIS;
    private volatile long pingIntervalMillis = ReconnectPolicy.PING_INTERVAL_MILLIS;
    private volatile long handshakeTimeoutMillis = ReconnectPolicy.HANDSHAKE_TIMEOUT_MILLIS;
    private volatile long lastInboundMillis = System.currentTimeMillis();
    private volatile long lastPingMillis = System.currentTimeMillis();
    // When the current attempt started, and when Takaro accepted identify on it (0 until then).
    private volatile long attemptStartedMillis = System.currentTimeMillis();
    private volatile long identifiedAtMillis;
    // Set once the current socket was dropped as dead, so the watchdog drops it only once.
    private volatile boolean droppedAsDead;
    // True from connect() until the socket opens or closes.
    private volatile boolean attemptInFlight;
    private volatile boolean watchdogStarted;

    // Null on the registration token path, which stays exactly as it was.
    private final Pairing pairing;
    // True while Takaro waits for a person to open the link; the socket is open but not identified.
    private volatile boolean waiting;
    private static final long NO_DECISION = -2;
    // What a refusal on this connection decided, so the close that follows it does not decide again.
    private volatile long refusalDelayMillis = NO_DECISION;
    private volatile boolean openedThisAttempt;
    private volatile String lastErrorReason = "connection failed";

    /** The v1 action capabilities this connector implements; testReachability needs none. */
    static final String[] ACTION_CAPABILITIES = {
            "players.list", "players.get", "players.location", "players.inventory", "players.teleport",
            "items.list", "items.give", "entities.list", "locations.list", "chat.send", "console.execute",
            "moderation.kick", "moderation.ban", "moderation.unban", "moderation.listBans", "server.shutdown"};
    static final String[] EVENT_TYPES = {
            "log", "player-connected", "player-disconnected", "chat-message", "player-death", "entity-killed"};
    static final int POSITION_INTERVAL_SECONDS = 3;
    // Takaro gives a connector 10 s per request; leave room for the round trip.
    static final long MAP_TILE_WAIT_MILLIS = 6000;
    // An Item sync replaces the reported hashes, so an early answer would drop icons Takaro has.
    static final long ITEM_ICONS_WAIT_MILLIS = 6000;
    private static final Pattern ITEM_ICON_HASH = Pattern.compile("[0-9a-f]{64}");

    public TakaroWebSocketClient(URI serverUri, GameAdapter adapter, TakaroConfig config) {
        this(serverUri, adapter, config, "the Takaro config file");
    }

    public TakaroWebSocketClient(URI serverUri, GameAdapter adapter, TakaroConfig config, String configPath) {
        this(serverUri, adapter, config, configPath, new EventOutbox(), null);
    }

    public TakaroWebSocketClient(URI serverUri, GameAdapter adapter, TakaroConfig config, String configPath,
                                 EventOutbox outbox, WorldMap worldMap) {
        this(serverUri, adapter, config, configPath, outbox, worldMap, null);
    }

    public TakaroWebSocketClient(URI serverUri, GameAdapter adapter, TakaroConfig config, String configPath,
                                 EventOutbox outbox, WorldMap worldMap, ItemIconCatalog itemIcons) {
        this(serverUri, adapter, config, configPath, outbox, worldMap, itemIcons, new ReconnectPolicy());
    }

    /** The policy outlives this client when a config change replaces it without a drop. */
    TakaroWebSocketClient(URI serverUri, GameAdapter adapter, TakaroConfig config, String configPath,
                          EventOutbox outbox, WorldMap worldMap, ItemIconCatalog itemIcons,
                          ReconnectPolicy reconnectPolicy) {
        this(serverUri, adapter, config, configPath, outbox, worldMap, itemIcons, reconnectPolicy,
                System::nanoTime);
    }

    TakaroWebSocketClient(URI serverUri, GameAdapter adapter, TakaroConfig config, String configPath,
                          EventOutbox outbox, WorldMap worldMap, ItemIconCatalog itemIcons,
                          ReconnectPolicy reconnectPolicy, LongSupplier positionClock) {
        this(serverUri, adapter, config, configPath, outbox, worldMap, itemIcons, reconnectPolicy,
                positionClock, Executors.newSingleThreadExecutor(r -> {
                    Thread t = new Thread(r, "takaro-positions");
                    t.setDaemon(true);
                    return t;
                }));
    }

    TakaroWebSocketClient(URI serverUri, GameAdapter adapter, TakaroConfig config, String configPath,
                          EventOutbox outbox, WorldMap worldMap, ItemIconCatalog itemIcons,
                          ReconnectPolicy reconnectPolicy, LongSupplier positionClock, Executor positionSender) {
        this(serverUri, adapter, config, configPath, outbox, worldMap, itemIcons, reconnectPolicy,
                positionClock, positionSender, null);
    }

    /** A client on the pairing path when {@code pairing} is not null. */
    TakaroWebSocketClient(URI serverUri, GameAdapter adapter, TakaroConfig config, String configPath,
                          EventOutbox outbox, WorldMap worldMap, ItemIconCatalog itemIcons, Pairing pairing) {
        this(serverUri, adapter, config, configPath, outbox, worldMap, itemIcons, new ReconnectPolicy(),
                System::nanoTime, Executors.newSingleThreadExecutor(r -> {
                    Thread t = new Thread(r, "takaro-positions");
                    t.setDaemon(true);
                    return t;
                }), pairing);
    }

    TakaroWebSocketClient(URI serverUri, GameAdapter adapter, TakaroConfig config, String configPath,
                          EventOutbox outbox, WorldMap worldMap, ItemIconCatalog itemIcons,
                          ReconnectPolicy reconnectPolicy, LongSupplier positionClock, Executor positionSender,
                          Pairing pairing) {
        super(serverUri, new org.java_websocket.drafts.Draft_6455(), null,
                (int) ReconnectPolicy.HANDSHAKE_TIMEOUT_MILLIS);
        this.positionClock = positionClock;
        this.positionSender = positionSender;
        this.adapter = adapter;
        this.config = config;
        this.configPath = configPath;
        this.outbox = outbox;
        this.worldMap = worldMap;
        this.itemIcons = itemIcons;
        this.reconnectPolicy = reconnectPolicy;
        this.pairing = pairing;
    }

    private synchronized void startWatchdog() {
        if (watchdogStarted) return;
        watchdogStarted = true;
        scheduler.scheduleWithFixedDelay(this::checkSilence, 1000, 1000, TimeUnit.MILLISECONDS);
    }

    /**
     * One watchdog tick: pings Takaro on an identified socket, and drops a socket that has been
     * silent past the inbound timeout or has not been identified within the handshake deadline.
     */
    void checkSilence() {
        try {
            if (closed || droppedAsDead) return;
            long now = System.currentTimeMillis();
            String why = null;
            if (!isOpen()) {
                // A TLS or HTTP upgrade that hangs (a blackholed path behind a TCP accept) would
                // otherwise never end: the library sets no read timeout before the socket opens.
                if (attemptInFlight && now - attemptStartedMillis > handshakeTimeoutMillis) {
                    droppedAsDead = true;
                    adapter.logWarning("Connecting to Takaro took more than " + handshakeTimeoutMillis / 1000
                            + " s; abandoning the attempt");
                    abortHandshake();
                }
                return;
            }
            if (!identified && !waiting) {
                if (now - attemptStartedMillis > handshakeTimeoutMillis) {
                    why = "Takaro did not accept identify within " + handshakeTimeoutMillis / 1000 + " s";
                }
            } else if (positionReceiptTimedOut()) {
                why = "No position acknowledgement from Takaro within 30 s";
            } else if (now - lastInboundMillis >= silenceLimitMillis) {
                why = "No message from Takaro for " + (now - lastInboundMillis) / 1000 + " s on an open connection";
            } else if (now - lastPingMillis >= pingIntervalMillis) {
                lastPingMillis = now;
                sendAppPing();
            }
            if (why == null) return;
            droppedAsDead = true;
            adapter.logWarning(why + "; treating the connection as dead and reconnecting");
            dropConnection();
        } catch (RuntimeException e) {
            adapter.logWarning("Connection watchdog failed: " + e);
        }
    }

    /** Closes the half-built socket; the read thread then fails and onClose schedules the next attempt. */
    private void abortHandshake() {
        try {
            java.net.Socket socket = getSocket();
            if (socket != null) socket.close();
        } catch (java.io.IOException e) {
            adapter.logWarning("Closing the stalled connection failed: " + e);
        }
    }

    @Override
    public void connect() {
        attemptStartedMillis = System.currentTimeMillis();
        droppedAsDead = false;
        attemptInFlight = true;
        startWatchdog();
        super.connect();
    }

    private void sendAppPing() {
        JsonObject payload = new JsonObject();
        payload.addProperty("timestamp", java.time.Instant.now().toString());
        JsonObject ping = new JsonObject();
        ping.addProperty("type", "ping");
        ping.add("payload", payload);
        send(ping.toString());
    }

    /** Closes the socket at once, without waiting for a close handshake a dead peer never sends. */
    void dropConnection() {
        getConnection().closeConnection(1001, "no traffic from Takaro");
    }

    void setSilenceLimitMillis(long millis) {
        this.silenceLimitMillis = millis;
    }

    void setPingIntervalMillis(long millis) {
        this.pingIntervalMillis = millis;
    }

    void setHandshakeTimeoutMillis(long millis) {
        this.handshakeTimeoutMillis = millis;
    }

    ReconnectPolicy reconnectPolicy() {
        return reconnectPolicy;
    }

    /** True once Takaro accepted protocol v1 on this connection. */
    boolean isV1() {
        return protocol >= 1;
    }

    boolean isIdentified() {
        return identified && isOpen();
    }

    /** The settings this connection uses; the connector updates the ones that need no reconnect. */
    TakaroConfig settings() {
        return config;
    }

    @Override
    public synchronized void onOpen(ServerHandshake handshake) {
        if (closed) {
            // A reconnect that was already under way when a config change replaced this client.
            close();
            return;
        }
        protocol = 0;
        identified = false;
        waiting = false;
        refusalDelayMillis = NO_DECISION;
        openedThisAttempt = true;
        positionStreamId = UUID.randomUUID().toString().replace("-", "");
        positionSeq = 0;
        waitingPositionSeq = 0;
        connectionOpenedAt = positionClock.getAsLong();
        nextPositionAt = connectionOpenedAt + TimeUnit.SECONDS.toNanos(POSITION_INTERVAL_SECONDS);
        identifiedAtMillis = 0;
        attemptInFlight = false;
        lastInboundMillis = System.currentTimeMillis();
        lastPingMillis = lastInboundMillis;
        startWatchdog();
        adapter.logInfo("WebSocket connected, sending identify...");
        sendIdentify();
    }

    @Override
    public void onMessage(String message) {
        if (closed) {
            return; // a replaced connection: its answers no longer describe the current settings
        }
        lastInboundMillis = System.currentTimeMillis();
        if (config.isDebugEnabled()) {
            // identify errors can embed Takaro's internal request, auth token included
            adapter.logDebug(message.contains("\"identifyResponse\"")
                    ? "WS RECV: identifyResponse (body not logged)" : "WS RECV: " + message);
        }
        try {
            JsonObject json = JsonParser.parseString(message).getAsJsonObject();
            String type = optString(json, "type", "");

            switch (type) {
                case "connected":
                    adapter.logInfo("Received server hello");
                    break;
                case "identifyResponse":
                    handleIdentifyResponse(json);
                    break;
                case "authenticated":
                    adapter.logInfo("Authentication confirmed");
                    break;
                case "pong":
                    break;
                case "request":
                    handleRequest(json);
                    break;
                case "eventAck": {
                    JsonObject ack = optObject(json, "payload");
                    if (ack != null && hasValue(ack, "upTo")) {
                        String streamId = optString(ack, "streamId", "");
                        long upTo = ack.get("upTo").getAsLong();
                        if (!acknowledgePosition(streamId, upTo)) outbox.ack(streamId, upTo);
                    }
                    break;
                }
                case "eventError": {
                    JsonObject err = optObject(json, "payload");
                    JsonObject detail = optObject(json, "error");
                    if (detail == null) detail = optObject(err, "error");
                    if (err != null && hasValue(err, "seq")) {
                        acknowledgePosition(optString(err, "streamId", ""), err.get("seq").getAsLong());
                    }
                    adapter.logWarning("Takaro rejected event seq " + optString(err, "seq", "?") + ": "
                            + optString(detail, "code", "?") + " " + optString(detail, "message", ""));
                    break;
                }
                case "capabilitiesResponse":
                    if (hasValue(json, "error")) {
                        adapter.logWarning("Takaro refused the capability update: " + json.get("error"));
                    } else {
                        adapter.logInfo("Takaro accepted the capability update");
                    }
                    break;
                case "error":
                    String errorMsg = "unknown";
                    JsonObject errorPayload = optObject(json, "payload");
                    if (errorPayload != null && hasValue(errorPayload, "message")) {
                        errorMsg = optString(errorPayload, "message", "unknown");
                    } else if (hasValue(json, "message")) {
                        errorMsg = optString(json, "message", "unknown");
                    }
                    String requestId = optString(json, "requestId", null);
                    adapter.logWarning("Server error: " + errorMsg + (requestId != null ? " (requestId=" + requestId + ")" : ""));
                    break;
                default:
                    adapter.logWarning("Unknown message type: " + type);
                    break;
            }
        } catch (Exception e) {
            adapter.logWarning("Failed to parse message: " + e.getMessage());
        }
    }

    @Override
    public synchronized void onClose(int code, String reason, boolean remote) {
        long identifiedAt = identifiedAtMillis;
        long identifiedFor = identified && identifiedAt > 0 ? System.currentTimeMillis() - identifiedAt : -1;
        identifiedAtMillis = 0;
        attemptInFlight = false;
        identified = false;
        waiting = false;
        protocol = 0;
        waitingPositionSeq = 0;
        if (pairing != null) {
            onPairingClose(code, reason, remote);
            return;
        }
        adapter.logInfo("WebSocket closed (code=" + code + ", reason=" + reason + ", remote=" + remote + ")");

        if (!closed && (code == 1008 || code == 4001 || code == 4003) && !isTransientRefusal(reason)) {
            shouldReconnect = false;
            TakaroConnector.logBanner(adapter,
                    "Takaro refused the connection (" + (reason == null || reason.isEmpty() ? "code " + code : reason) + ").",
                    "Check registration_token and identity_token in " + configPath + ".",
                    "Saving a corrected token reconnects within a few seconds, no restart needed.");
        }

        if (shouldReconnect && config.isReconnectEnabled()) {
            scheduleReconnect(identifiedFor);
        }
    }

    /**
     * Takaro closes with 1008 after any failed identify and puts the error code in the reason.
     * A fault on Takaro's side passes, so those keep the backoff instead of waiting for a token edit.
     */
    static boolean isTransientRefusal(String reason) {
        if (reason == null) return false;
        return switch (reason.trim().toLowerCase(java.util.Locale.ROOT)) {
            case "internal", "timeout", "unavailable", "rate_limited" -> true;
            default -> false;
        };
    }

    /** The pairing path ignores the token path's "stop and show the token banner" rule: Takaro's answer decides. */
    private void onPairingClose(int code, String reason, boolean remote) {
        String closedLine = "WebSocket closed (code=" + code + ", reason=" + reason + ", remote=" + remote + ")";
        quietUnlessPaired(closedLine);
        boolean opened = openedThisAttempt;
        openedThisAttempt = false;
        if (closed || !shouldReconnect) return;

        long delay = refusalDelayMillis;
        refusalDelayMillis = NO_DECISION;
        if (delay == NO_DECISION) {
            if (code == 1008 && reason != null && !reason.isBlank()) {
                delay = pairing.onRefusal(reason.trim(), null, null);
            } else {
                if (!opened) pairing.onUnreachable(targetUrl(), lastErrorReason);
                delay = pairing.nextBackoffMillis();
            }
        }
        if (delay == Pairing.NO_RECONNECT || !pairing.mayConnect() || !config.isReconnectEnabled()) return;
        quietUnlessPaired("Reconnecting in " + delay + " ms");
        try {
            scheduler.schedule(this::attemptReconnect, delay, TimeUnit.MILLISECONDS);
        } catch (RejectedExecutionException e) {
            // shut down while the socket was closing
        }
    }

    /** A server that is not paired yet retries for as long as nobody opens the link; that stays out of the console. */
    private void quietUnlessPaired(String line) {
        if (pairing.isPaired()) {
            adapter.logInfo(line);
        } else if (config.isDebugEnabled()) {
            adapter.logDebug(line);
        }
    }

    private String targetUrl() {
        URI uri = getURI();
        return uri.getScheme() + "://" + uri.getHost() + (uri.getPort() > 0 ? ":" + uri.getPort() : "");
    }

    @Override
    public void onError(Exception ex) {
        if (pairing != null) {
            lastErrorReason = ex.getMessage() != null ? ex.getMessage() : ex.getClass().getSimpleName();
            if (!pairing.isPaired()) {
                if (config.isDebugEnabled()) adapter.logDebug("WebSocket error: " + lastErrorReason);
                return;
            }
        }
        adapter.logWarning("WebSocket error: " + ex.getMessage());
    }

    public void shutdown() {
        closed = true;
        shouldReconnect = false;
        scheduler.shutdownNow();
        if (positionSender instanceof ExecutorService sender) sender.shutdownNow();
        try {
            // sends are queued and written by the websocket writer thread; give any
            // pending frames (e.g. player-disconnected on server stop) a bounded
            // chance to leave the socket before we close it.
            long deadline = System.currentTimeMillis() + 2000L;
            while (isOpen() && hasBufferedData() && System.currentTimeMillis() < deadline) {
                Thread.sleep(20);
            }
            // Not closeBlocking(): it waits forever on a client that is between reconnect
            // attempts, which would hang the server stop or a config change.
            close();
            deadline = System.currentTimeMillis() + 2000L;
            while (!isClosed() && getReadyState() != org.java_websocket.enums.ReadyState.NOT_YET_CONNECTED
                    && System.currentTimeMillis() < deadline) {
                Thread.sleep(20);
            }
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        }
    }

    // --- EventEmitter implementation ---

    @Override
    public void emitPlayerConnected(PlayerInfo player) {
        JsonObject data = new JsonObject();
        data.add("player", playerInfoToJson(player));
        sendGameEvent("player-connected", data);
    }

    @Override
    public void emitPlayerDisconnected(String gameId, String playerName) {
        JsonObject data = new JsonObject();
        JsonObject player = new JsonObject();
        player.addProperty("gameId", gameId);
        player.addProperty("name", playerName);
        data.add("player", player);
        sendGameEvent("player-disconnected", data);
    }

    @Override
    public void emitChatMessage(String gameId, String playerName, String channel, String message) {
        emitChatMessage(gameId, playerName, channel, message, null);
    }

    @Override
    public void emitChatMessage(String gameId, String playerName, String channel, String message, PlayerLocation position) {
        JsonObject data = new JsonObject();
        // The server console has no player; Takaro takes a chat message without one.
        if (gameId != null) {
            JsonObject player = new JsonObject();
            player.addProperty("gameId", gameId);
            player.addProperty("name", playerName);
            data.add("player", player);
        }
        data.addProperty("channel", channel);
        data.addProperty("msg", message);
        if (position != null) data.add("position", GSON.toJsonTree(position));
        sendGameEvent("chat-message", data);
    }

    @Override
    public synchronized boolean acceptsPlayerPositions() {
        return !closed && isV1() && isOpen() && identified && waitingPositionSeq == 0
                && positionClock.getAsLong() - nextPositionAt >= 0;
    }

    private synchronized boolean positionReceiptTimedOut() {
        return waitingPositionSeq != 0 && positionClock.getAsLong() - positionQueuedAt >= POSITION_ACK_TIMEOUT_NANOS;
    }

    private synchronized boolean acknowledgePosition(String streamId, long seq) {
        if (!streamId.equals(positionStreamId)) return false;
        if (waitingPositionSeq != 0 && seq == waitingPositionSeq) {
            waitingPositionSeq = 0;
            nextPositionAt = positionClock.getAsLong() + TimeUnit.SECONDS.toNanos(POSITION_INTERVAL_SECONDS);
        }
        return true;
    }

    @Override
    public void emitPlayerPositions(List<PositionSample> positions) {
        emitPlayerPositions(positions, positionClock.getAsLong());
    }

    @Override
    public void emitPlayerPositions(List<PositionSample> positions, long capturedAtNanos) {
        // Keep observations outside the durable gameplay outbox. A reconnect starts a new
        // stream and the next tick supplies a fresh snapshot. The caller is the server thread:
        // it only reserves the seq here, and the sender thread builds and sends the frame.
        String streamId;
        long seq;
        synchronized (this) {
            long now = positionClock.getAsLong();
            if (!acceptsPlayerPositions() || capturedAtNanos < connectionOpenedAt || capturedAtNanos > now
                    || now - capturedAtNanos >= TimeUnit.SECONDS.toNanos(POSITION_INTERVAL_SECONDS)) return;
            streamId = positionStreamId;
            seq = ++positionSeq;
            waitingPositionSeq = seq;
            positionQueuedAt = now;
        }
        try {
            positionSender.execute(() -> sendPositions(positions, streamId, seq));
        } catch (RejectedExecutionException e) {
            releasePosition(streamId, seq);
        }
    }

    private void sendPositions(List<PositionSample> positions, String streamId, long seq) {
        JsonObject data = new JsonObject();
        data.add("positions", GSON.toJsonTree(positions));
        JsonObject payload = new JsonObject();
        payload.addProperty("type", "player-positions");
        payload.add("data", data);
        payload.addProperty("streamId", streamId);
        payload.addProperty("seq", seq);
        JsonObject msg = new JsonObject();
        msg.addProperty("type", "gameEvent");
        msg.add("payload", payload);
        String text = msg.toString();
        synchronized (this) {
            // A reconnect in between started a new stream: this snapshot belongs to the old one.
            if (!streamId.equals(positionStreamId) || waitingPositionSeq != seq) return;
            try {
                send(text);
            } catch (RuntimeException e) {
                releasePosition(streamId, seq);
                adapter.logWarning("Could not send player positions: " + e.getMessage());
                return;
            }
        }
        if (config.isDebugEnabled()) {
            adapter.logDebug("WS SEND gameEvent: " + text);
        }
    }

    /** Gives back a reserved seq that never left, so Takaro sees no gap in the stream. */
    private synchronized void releasePosition(String streamId, long seq) {
        if (!streamId.equals(positionStreamId) || waitingPositionSeq != seq) return;
        waitingPositionSeq = 0;
        if (positionSeq == seq) positionSeq--;
    }

    @Override
    public void emitPlayerDeath(String gameId, String playerName, String attackerGameId, String attackerName, double x, double y, double z, String dimension) {
        JsonObject data = new JsonObject();
        JsonObject player = new JsonObject();
        player.addProperty("gameId", gameId);
        player.addProperty("name", playerName);
        data.add("player", player);

        if (attackerGameId != null) {
            JsonObject attacker = new JsonObject();
            attacker.addProperty("gameId", attackerGameId);
            attacker.addProperty("name", attackerName);
            data.add("attacker", attacker);
        }

        JsonObject position = new JsonObject();
        position.addProperty("x", x);
        position.addProperty("y", y);
        position.addProperty("z", z);
        if (dimension != null) {
            position.addProperty("dimension", dimension);
        }
        data.add("position", position);
        sendGameEvent("player-death", data);
    }

    @Override
    public void emitEntityKilled(String gameId, String playerName, String entityCode, String weaponCode) {
        JsonObject data = new JsonObject();
        JsonObject player = new JsonObject();
        player.addProperty("gameId", gameId);
        player.addProperty("name", playerName);
        data.add("player", player);
        data.addProperty("entity", entityCode);
        data.addProperty("weapon", weaponCode != null ? weaponCode : "");
        sendGameEvent("entity-killed", data);
    }

    @Override
    public void emitLog(String message) {
        JsonObject data = new JsonObject();
        data.addProperty("msg", message);
        sendGameEvent("log", data);
    }

    // --- Private helpers ---

    private void sendGameEvent(String eventType, JsonObject data) {
        // v1 is always on offer: keep every event until Takaro acks it, and send it once identified.
        // Events come from several threads. Takaro drops a seq at or below one it has already
        // seen, so numbering and sending share one lock and leave in seq order.
        synchronized (outbox) {
            JsonObject payload = outbox.add(eventType, data);
            if (isV1() && isOpen()) {
                sendEventPayload(payload);
                return;
            }
            if (protocol == 0 && isOpen() && identified) {
                sendPlainEvent(payload);
            }
        }
    }

    /** Takaro chose v0: a plain event without stream fields, and nothing to wait an ack for. */
    private void sendPlainEvent(JsonObject payload) {
        outbox.ack(outbox.streamId(), payload.get("seq").getAsLong());
        JsonObject plain = new JsonObject();
        plain.add("type", payload.get("type"));
        plain.add("data", payload.get("data"));
        sendEventPayload(plain);
    }

    private void sendEventPayload(JsonObject payload) {
        JsonObject msg = new JsonObject();
        msg.addProperty("type", "gameEvent");
        msg.add("payload", payload);

        if (config.isDebugEnabled()) {
            adapter.logDebug("WS SEND gameEvent: " + msg);
        }
        send(msg.toString());
    }

    /** Replaces the capability manifest, for example when the map bounds grew. */
    void sendCapabilities() {
        if (!isV1() || !isOpen()) return;
        JsonObject msg = new JsonObject();
        msg.addProperty("type", "capabilities");
        msg.addProperty("requestId", java.util.UUID.randomUUID().toString());
        JsonObject payload = new JsonObject();
        payload.add("capabilities", capabilities());
        msg.add("payload", payload);
        if (config.isDebugEnabled()) {
            adapter.logDebug("WS SEND capabilities: " + msg);
        }
        send(msg.toString());
    }

    JsonArray capabilities() {
        JsonArray caps = new JsonArray();
        for (String name : ACTION_CAPABILITIES) {
            caps.add(capability(name));
        }
        for (String event : EVENT_TYPES) {
            caps.add(capability("events." + event));
        }
        JsonObject positions = capability("events.player-positions");
        JsonObject positionParameters = new JsonObject();
        positionParameters.addProperty("intervalSeconds", POSITION_INTERVAL_SECONDS);
        positions.add("parameters", positionParameters);
        caps.add(positions);
        JsonObject profile = capability("game.profile");
        profile.add("parameters", GameProfile.parameters(runningGameVersion()));
        caps.add(profile);
        JsonObject progression = capability("players.progression");
        JsonObject progressionParameters = new JsonObject();
        progressionParameters.addProperty("source", "server");
        progression.add("parameters", progressionParameters);
        caps.add(progression);
        if (worldMap != null) {
            JsonObject map = capability("map");
            JsonObject parameters = new JsonObject();
            parameters.add("dimensions", GSON.toJsonTree(worldMap.declaration()));
            map.add("parameters", parameters);
            caps.add(map);
        }
        if (itemIcons != null) {
            caps.add(capability("items.icons"));
        }
        return caps;
    }

    /** The game build the server reports, or null when the platform cannot say. */
    private String runningGameVersion() {
        try {
            RuntimeIdentity identity = adapter.getRuntimeIdentity();
            return identity != null ? identity.gameVersion() : null;
        } catch (RuntimeException e) {
            adapter.logWarning("Could not read the game version: " + e);
            return null;
        }
    }

    private static JsonObject capability(String name) {
        JsonObject cap = new JsonObject();
        cap.addProperty("name", name);
        return cap;
    }

    private static final com.google.gson.Gson GSON = new com.google.gson.Gson();
    private volatile boolean identified;

    private void sendIdentify() {
        if (pairing != null) {
            sendPairingIdentify();
            return;
        }
        JsonObject payload = new JsonObject();
        String identity = config.getIdentityToken();
        String registration = config.getRegistrationToken();
        payload.addProperty("identityToken", identity != null ? identity : "");
        payload.addProperty("registrationToken", registration != null ? registration : "");
        payload.addProperty("game", GameProfile.GAME);
        JsonObject connector = GameProfile.connectorJson();
        if (connector != null) {
            payload.add("connector", connector);
        }
        JsonArray versions = new JsonArray();
        versions.add(0);
        versions.add(1);
        payload.add("protocolVersions", versions);
        payload.add("capabilities", capabilities());
        addPartnerId(payload);
        sendIdentifyMessage(payload);
    }

    /** No registration token, no name: the secret identifies the server and Takaro names it. */
    private void sendPairingIdentify() {
        JsonObject payload = new JsonObject();
        payload.addProperty("serverSecret", pairing.store().secret());
        payload.addProperty("uptimeSeconds", pairing.uptimeSeconds());
        addPartnerId(payload);
        payload.addProperty("game", GameProfile.GAME);
        JsonObject connector = GameProfile.connectorJson();
        if (connector != null) {
            payload.add("connector", connector);
        }
        JsonArray versions = new JsonArray();
        versions.add(1);
        payload.add("protocolVersions", versions);
        payload.add("capabilities", capabilities());
        sendIdentifyMessage(payload);
    }

    private void addPartnerId(JsonObject payload) {
        String partnerId = config.getPartnerId();
        if (partnerId != null && !partnerId.isEmpty()) {
            payload.addProperty("referralPartnerId", partnerId);
        }
    }

    private void sendIdentifyMessage(JsonObject payload) {
        JsonObject msg = new JsonObject();
        msg.addProperty("type", "identify");
        msg.add("payload", payload);
        if (config.isDebugEnabled()) {
            adapter.logDebug("WS SEND identify (tokens redacted)");
        }
        send(msg.toString());
    }

    /**
     * Takaro's answers to a pairing identify. Returns true when the answer is dealt with (waiting for
     * a person, or a refusal), false for "paired", which continues as an ordinary successful identify.
     */
    private boolean handlePairingAnswer(JsonObject json, JsonObject payload) {
        JsonElement error = hasValue(payload, "error") ? payload.get("error")
                : hasValue(json, "error") ? json.get("error") : null;
        if (error != null) {
            handlePairingRefusal(error);
            return true;
        }
        JsonObject required = optObject(payload, "pairingRequired");
        if (required != null) {
            synchronized (outbox) {
                waiting = true;
                identified = false;
                identifiedAtMillis = 0;
                protocol = 0;
            }
            if (pairing.onPairingRequired(optString(required, "code", ""), optString(required, "url", ""))
                    == Pairing.Required.SWITCHED_TO_TOKEN) {
                shouldReconnect = false; // the connector replaces this client with a token one
            }
            return true;
        }
        if (hasValue(payload, "gameServerId")) {
            waiting = false;
            pairing.onPaired(optString(payload, "identityToken", ""), optString(payload, "domainName", ""));
            return false;
        }
        adapter.logWarning("Takaro sent an answer to identify that this connector does not understand");
        return true;
    }

    private void handlePairingRefusal(JsonElement error) {
        String code = "";
        String message = null;
        Long retryAfter = null;
        if (error.isJsonObject()) {
            JsonObject obj = error.getAsJsonObject();
            code = optString(obj, "code", "");
            message = optString(obj, "message", null);
            JsonObject details = optObject(obj, "details");
            if (details != null && hasValue(details, "retryAfterSeconds")
                    && details.get("retryAfterSeconds").getAsJsonPrimitive().isNumber()) {
                retryAfter = details.get("retryAfterSeconds").getAsLong();
            }
            if (code.isEmpty() && message != null && message.startsWith("Pairing requires")) {
                code = "pairing_requires_protocol_version";
            }
        } else {
            message = error.getAsString();
        }
        waiting = false;
        refusalDelayMillis = pairing.onRefusal(code.isEmpty() ? "unknown" : code, message, retryAfter);
        // Takaro closes after a refusal, but a version 0 refusal leaves the socket open.
        close();
    }

    private void handleIdentifyResponse(JsonObject json) {
        JsonObject payloadOrNull = optObject(json, "payload");
        JsonObject payload = payloadOrNull != null ? payloadOrNull : new JsonObject();

        if (pairing != null && handlePairingAnswer(json, payload)) {
            return;
        }

        // v0 puts the error in the payload; v1 sends a null payload and a top-level error.
        JsonElement errorElement = hasValue(payload, "error") ? payload.get("error")
                : hasValue(json, "error") ? json.get("error") : null;
        if (errorElement != null) {
            String errorMessage;
            if (errorElement.isJsonObject()) {
                // Only name, message and status: the full error can carry Takaro's request headers.
                JsonObject errorObj = errorElement.getAsJsonObject();
                String name = optString(errorObj, "name", "");
                errorMessage = optString(errorObj, "message", name.isEmpty() ? "unknown error" : name);
                JsonElement http = errorObj.get("http");
                if (http != null && http.isJsonPrimitive()) {
                    errorMessage += " (HTTP " + http.getAsString() + ")";
                }
            } else {
                errorMessage = errorElement.getAsString();
            }
            if (errorMessage.endsWith("(HTTP 409)")) {
                // Takaro names a new server after its identity, and names are unique per domain.
                TakaroConnector.logBanner(adapter,
                        "Identify failed: " + errorMessage,
                        "Takaro already has a game server with this name. Set a different",
                        "identity_token in " + configPath + " and save it, or remove the old server in Takaro.");
                close();
                return;
            }
            TakaroConnector.logBanner(adapter,
                    "Identify failed: " + errorMessage,
                    "Check registration_token in " + configPath + ". Saving a corrected",
                    "token reconnects within a few seconds; until then the connector retries with backoff.");
            // Close so the reconnect timer retries: a rejection can also be a passing Takaro outage.
            close();
            return;
        }

        JsonObject server = optObject(payload, "server");
        String serverId = server != null && hasValue(server, "id") ? optString(server, "id", "")
                : optString(payload, "gameServerId", null);
        // Switching protocol and resending the backlog under the outbox lock keeps a new event from
        // leaving ahead of older unacked ones.
        synchronized (outbox) {
            protocol = optInt(payload, "protocolVersion", 0);
            identifiedAtMillis = System.currentTimeMillis();
            identified = true;
            adapter.logInfo("Identified successfully" + (serverId != null ? ", server ID: " + serverId : "")
                    + ", protocol v" + protocol);
            List<JsonObject> backlog = outbox.unacked();
            if (!backlog.isEmpty()) {
                adapter.logInfo("Resending " + backlog.size() + " events Takaro has not acknowledged");
            }
            for (JsonObject event : backlog) {
                if (isV1()) {
                    sendEventPayload(event);
                } else {
                    sendPlainEvent(event);
                }
            }
        }
    }

    private void handleRequest(JsonObject json) {
        String requestId = optString(json, "requestId", null);
        if (requestId == null) {
            adapter.logWarning("Received request without requestId");
            return;
        }

        JsonObject reqPayload = optObject(json, "payload");
        JsonObject payload = reqPayload != null ? reqPayload : new JsonObject();
        String action = optString(payload, "action", "");
        if (config.isDebugEnabled()) {
            adapter.logDebug("Request: action=" + action + ", requestId=" + requestId);
        }

        JsonObject args;
        try {
            args = parseArgs(hasValue(payload, "args") ? payload.get("args") : null);
        } catch (IllegalArgumentException e) {
            sendError(requestId, "invalid_args", e.getMessage());
            return;
        }

        if (action.equals("getMapTile") && isV1()) {
            handleGetMapTile(requestId, args);
            return;
        }
        if (action.equals("getItemIcons") && isV1()) {
            handleGetItemIcons(requestId, args);
            return;
        }

        if (action.equals("getPlayerProgression") && isV1()) {
            JsonArray tracks = adapter.progression().tracks(playerGameId(args));
            sendResponse(requestId, tracks != null ? tracks : com.google.gson.JsonNull.INSTANCE, null);
            return;
        }

        switch (action) {
            case "testReachability":
                handleTestReachability(requestId);
                break;
            case "getPlayer":
                handleOnMainThread(requestId, () -> handleGetPlayer(args));
                break;
            case "getPlayers":
                handleOnMainThread(requestId, () -> handleGetPlayers());
                break;
            case "getPlayerLocation":
                handleOnMainThread(requestId, () -> handleGetPlayerLocation(args));
                break;
            case "getPlayerInventory":
                handleOnMainThread(requestId, () -> handleGetPlayerInventory(args));
                break;
            case "giveItem":
                handleOnMainThread(requestId, () -> { handleGiveItem(args); return null; });
                break;
            case "listItems":
                whenItemIconsReady(() -> handleOnMainThread(requestId, this::handleListItems));
                break;
            case "listEntities":
                handleOnMainThread(requestId, () -> handleListEntities());
                break;
            case "listLocations":
                handleOnMainThread(requestId, () -> handleListLocations());
                break;
            case "executeConsoleCommand":
                handleOnMainThread(requestId, () -> handleExecuteConsoleCommand(args));
                break;
            case "sendMessage":
                handleOnMainThread(requestId, () -> { handleSendMessage(args); return null; });
                break;
            case "teleportPlayer":
                handleOnMainThread(requestId, () -> { handleTeleportPlayer(args); return null; });
                break;
            case "kickPlayer":
                handleOnMainThread(requestId, () -> { handleKickPlayer(args); return null; });
                break;
            case "banPlayer":
                handleOnMainThread(requestId, () -> { handleBanPlayer(args); return null; });
                break;
            case "unbanPlayer":
                handleOnMainThread(requestId, () -> { handleUnbanPlayer(args); return null; });
                break;
            case "listBans":
                handleOnMainThread(requestId, () -> handleListBans());
                break;
            case "shutdown":
                handleOnMainThread(requestId, () -> { adapter.shutdownServer(); return null; });
                break;
            case "getGameIcon":
                handleGetGameIcon(requestId);
                break;
            default:
                sendError(requestId, "unsupported", "Action not implemented: " + action);
                break;
        }
    }

    /** Takaro sends args as an object, an array when empty, or the same two encoded as a string. */
    private static JsonObject parseArgs(JsonElement args) {
        JsonElement parsed = args;
        if (args != null && args.isJsonPrimitive() && args.getAsJsonPrimitive().isString()) {
            String text = args.getAsString();
            try {
                parsed = text.isEmpty() ? null : JsonParser.parseString(text);
            } catch (com.google.gson.JsonParseException e) {
                throw new IllegalArgumentException("args is not valid JSON");
            }
        }
        return parsed != null && parsed.isJsonObject() ? parsed.getAsJsonObject() : new JsonObject();
    }

    /** The target player, from a flat gameId or a nested player object. */
    private static String playerGameId(JsonObject args) {
        return optString(args, "gameId", optString(optObject(args, "player"), "gameId", null));
    }

    private void handleGetMapTile(String requestId, JsonObject args) {
        if (worldMap == null) {
            sendError(requestId, "unsupported", "the world map is switched off");
            return;
        }
        String dimension = optString(args, "dimension", null);
        if (dimension == null || !hasValue(args, "zoom") || !hasValue(args, "x") || !hasValue(args, "y")) {
            sendError(requestId, "invalid_args", "getMapTile needs dimension, zoom, x and y");
            return;
        }
        int zoom = optInt(args, "zoom", -1), x = optInt(args, "x", -1), y = optInt(args, "y", -1);
        // Off the websocket thread: a cold tile reads region files for a few seconds.
        CompletableFuture.runAsync(() -> {
            try {
                byte[] png = worldMap.tile(dimension, zoom, x, y, MAP_TILE_WAIT_MILLIS);
                JsonObject tile = new JsonObject();
                tile.addProperty("mimeType", "image/png");
                tile.addProperty("data", Base64.getEncoder().encodeToString(png));
                sendResponse(requestId, tile, null);
            } catch (WorldMap.NotReadyException e) {
                sendError(requestId, "not_found", e.getMessage());
            } catch (IllegalArgumentException e) {
                sendError(requestId, "invalid_args", e.getMessage());
            } catch (RuntimeException e) {
                adapter.logWarning("Map tile failed: " + e);
                sendError(requestId, "game_error", "map tile failed: " + e.getMessage());
            }
        });
    }

    private void whenItemIconsReady(Runnable task) {
        if (itemIcons == null) {
            task.run();
            return;
        }
        itemIcons.ready().copy().completeOnTimeout(null, ITEM_ICONS_WAIT_MILLIS, TimeUnit.MILLISECONDS)
                .thenRun(task);
    }

    private void handleGetItemIcons(String requestId, JsonObject args) {
        if (itemIcons == null) {
            sendError(requestId, "unsupported", "this server has no item icons");
            return;
        }
        List<String> hashes = requestedIconHashes(args);
        if (hashes == null) {
            sendError(requestId, "invalid_args",
                    "getItemIcons takes 1 to " + ItemIconCatalog.MAX_BATCH_HASHES + " hashes of 64 lowercase hex characters");
            return;
        }
        // Off the websocket thread: this reads files out of mod jars.
        CompletableFuture.runAsync(() -> {
            try {
                JsonArray answer = new JsonArray();
                for (ItemIconCatalog.Icon icon : itemIcons.serve(hashes)) {
                    JsonObject entry = new JsonObject();
                    entry.addProperty("hash", icon.hash());
                    entry.addProperty("data", Base64.getEncoder().encodeToString(icon.png()));
                    answer.add(entry);
                }
                adapter.logInfo("getItemIcons: served " + answer.size() + " of " + hashes.size() + " requested icons");
                sendResponse(requestId, answer, null);
            } catch (RuntimeException e) {
                adapter.logWarning("getItemIcons failed: " + e);
                sendError(requestId, "game_error", "reading item icons failed: " + e.getMessage());
            }
        });
    }

    /** The requested hashes, or null when the request breaks the protocol's limits. */
    private static List<String> requestedIconHashes(JsonObject args) {
        JsonElement hashes = args.get("hashes");
        if (hashes == null || !hashes.isJsonArray()) return null;
        JsonArray array = hashes.getAsJsonArray();
        if (array.isEmpty() || array.size() > ItemIconCatalog.MAX_BATCH_HASHES) return null;
        List<String> out = new java.util.ArrayList<>(array.size());
        for (JsonElement hash : array) {
            if (!hash.isJsonPrimitive() || !hash.getAsJsonPrimitive().isString()
                    || !ITEM_ICON_HASH.matcher(hash.getAsString()).matches()) return null;
            out.add(hash.getAsString());
        }
        return out;
    }

    /** The whole declared icon in one response; Takaro checks the bytes against the declared size. */
    private void handleGetGameIcon(String requestId) {
        GameProfile.Icon icon = GameProfile.icon();
        if (icon == null) {
            sendError(requestId, "game_error", "the game icon could not be read from the connector jar");
            return;
        }
        JsonObject payload = new JsonObject();
        payload.addProperty("revision", icon.revision());
        payload.addProperty("data", Base64.getEncoder().encodeToString(icon.png()));
        sendResponse(requestId, payload, null);
    }

    private void handleOnMainThread(String requestId, java.util.function.Supplier<JsonElement> handler) {
        CompletableFuture<JsonElement> future = new CompletableFuture<>();
        try {
            adapter.runOnMainThread(() -> {
                try {
                    JsonElement result = handler.get();
                    future.complete(result);
                } catch (Exception e) {
                    future.completeExceptionally(e);
                }
            });
        } catch (RuntimeException e) {
            // Paper refuses new tasks once the plugin is disabled, while the socket is still open.
            future.completeExceptionally(e);
        }
        future.whenCompleteAsync((result, error) -> {
            if (error != null) {
                adapter.logWarning("Action failed: " + error.getMessage());
                Throwable cause = error instanceof java.util.concurrent.CompletionException && error.getCause() != null
                        ? error.getCause() : error;
                sendError(requestId, errorCode(cause), cause.getMessage());
            } else if (result != null) {
                sendResponse(requestId, result, null);
            } else if (isV1()) {
                sendResponse(requestId, com.google.gson.JsonNull.INSTANCE, null);
            } else {
                sendResponse(requestId, new JsonObject(), null);
            }
        });
    }

    private static String errorCode(Throwable cause) {
        if (cause instanceof PlayerNotOnlineException) return "not_found";
        if (cause instanceof IllegalArgumentException) return "invalid_args";
        return "game_error";
    }

    // --- Action handlers ---

    private void handleTestReachability(String requestId) {
        JsonObject responsePayload = new JsonObject();
        responsePayload.addProperty("connectable", true);
        responsePayload.addProperty("reason", (String) null);
        sendResponse(requestId, responsePayload, null);
    }

    private JsonElement handleGetPlayer(JsonObject args) {
        String gameId = playerGameId(args);
        if (gameId == null) return null;
        PlayerInfo player = adapter.getPlayer(gameId);
        return player != null ? playerInfoToJson(player) : null;
    }

    private JsonElement handleGetPlayers() {
        List<PlayerInfo> players = adapter.getPlayers();
        JsonArray arr = new JsonArray();
        for (PlayerInfo p : players) {
            arr.add(playerInfoToJson(p));
        }
        return arr;
    }

    private JsonElement handleGetPlayerLocation(JsonObject args) {
        String gameId = playerGameId(args);
        if (gameId == null) return null;
        PlayerLocation loc = adapter.getPlayerLocation(gameId);
        if (loc == null) return null;
        JsonObject obj = new JsonObject();
        obj.addProperty("x", loc.x());
        obj.addProperty("y", loc.y());
        obj.addProperty("z", loc.z());
        if (loc.dimension() != null) obj.addProperty("dimension", loc.dimension());
        return obj;
    }

    private JsonElement handleGetPlayerInventory(JsonObject args) {
        String gameId = playerGameId(args);
        if (gameId == null) return new JsonArray();
        List<InventoryItem> items = adapter.getPlayerInventory(gameId);
        JsonArray arr = new JsonArray();
        for (InventoryItem item : items) {
            JsonObject obj = new JsonObject();
            obj.addProperty("code", item.code());
            obj.addProperty("name", item.name());
            obj.addProperty("amount", item.amount());
            obj.addProperty("quality", item.quality());
            arr.add(obj);
        }
        return arr;
    }

    private void handleGiveItem(JsonObject args) {
        String gameId = playerGameId(args);
        String itemCode = optString(args, "item", null);
        int amount = optInt(args, "amount", 1);
        String quality = optString(args, "quality", "");
        if (gameId == null) throw new IllegalArgumentException("giveItem needs player.gameId");
        if (itemCode == null) throw new IllegalArgumentException("giveItem needs item");
        adapter.giveItem(gameId, itemCode, amount, quality);
    }

    private JsonElement handleListItems() {
        List<GameItem> items = adapter.listItems();
        JsonArray arr = new JsonArray();
        for (GameItem item : items) {
            JsonObject obj = new JsonObject();
            obj.addProperty("code", item.code());
            obj.addProperty("name", item.name());
            obj.addProperty("description", item.description());
            String iconHash = itemIcons != null && isV1() ? itemIcons.hashFor(item.code()) : null;
            if (iconHash != null) {
                obj.addProperty("iconHash", iconHash);
            }
            arr.add(obj);
        }
        return arr;
    }

    private JsonElement handleListEntities() {
        List<GameEntity> entities = adapter.listEntities();
        JsonArray arr = new JsonArray();
        for (GameEntity entity : entities) {
            JsonObject obj = new JsonObject();
            obj.addProperty("code", entity.code());
            obj.addProperty("name", entity.name());
            obj.addProperty("description", entity.description());
            obj.addProperty("type", entity.type());
            arr.add(obj);
        }
        return arr;
    }

    private JsonElement handleListLocations() {
        List<GameLocation> locations = adapter.listLocations();
        JsonArray arr = new JsonArray();
        for (GameLocation loc : locations) {
            JsonObject obj = new JsonObject();
            obj.addProperty("name", loc.name());
            obj.addProperty("code", loc.code());
            JsonObject position = new JsonObject();
            position.addProperty("x", loc.x());
            position.addProperty("y", loc.y());
            position.addProperty("z", loc.z());
            if (loc.dimension() != null) position.addProperty("dimension", loc.dimension());
            obj.add("position", position);
            if (loc.radius() != null) obj.addProperty("radius", loc.radius());
            if (loc.sizeX() != null) obj.addProperty("sizeX", loc.sizeX());
            if (loc.sizeY() != null) obj.addProperty("sizeY", loc.sizeY());
            if (loc.sizeZ() != null) obj.addProperty("sizeZ", loc.sizeZ());
            arr.add(obj);
        }
        return arr;
    }

    private JsonElement handleExecuteConsoleCommand(JsonObject args) {
        String command = optString(args, "command", "");
        CommandResult result = adapter.executeConsoleCommand(command);
        JsonObject obj = new JsonObject();
        obj.addProperty("success", result.success());
        obj.addProperty("rawResult", result.rawResult());
        obj.addProperty("errorMessage", result.errorMessage());
        return obj;
    }

    private void handleSendMessage(JsonObject args) {
        String message = optString(args, "message", "");
        String recipientGameId = null;
        String senderOverride = null;
        JsonObject opts = optObject(args, "opts");
        if (opts != null) {
            JsonObject recipient = optObject(opts, "recipient");
            if (recipient != null) {
                recipientGameId = optString(recipient, "gameId", null);
            }
            senderOverride = optString(opts, "senderNameOverride", null);
        }
        adapter.sendMessage(ServerChat.line(message, recipientGameId, senderOverride, config.getServerChatName()),
                recipientGameId);
    }

    private void handleTeleportPlayer(JsonObject args) {
        String gameId = playerGameId(args);
        double x = optDouble(args, "x", 0);
        double y = optDouble(args, "y", 0);
        double z = optDouble(args, "z", 0);
        String dimension = optString(args, "dimension", null);
        if (gameId == null) throw new IllegalArgumentException("teleportPlayer needs player.gameId");
        adapter.teleportPlayer(gameId, x, y, z, dimension);
    }

    private void handleKickPlayer(JsonObject args) {
        String gameId = playerGameId(args);
        String reason = optString(args, "reason", "");
        if (gameId != null) {
            adapter.kickPlayer(gameId, reason);
        }
    }

    private void handleBanPlayer(JsonObject args) {
        String gameId = playerGameId(args);
        String reason = optString(args, "reason", "");
        String expiresAt = optString(args, "expiresAt", null);
        if (gameId != null) {
            adapter.banPlayer(gameId, reason, expiresAt);
        }
    }

    private void handleUnbanPlayer(JsonObject args) {
        String gameId = playerGameId(args);
        if (gameId != null) {
            adapter.unbanPlayer(gameId);
        }
    }

    private JsonElement handleListBans() {
        List<BanEntry> bans = adapter.listBans();
        JsonArray arr = new JsonArray();
        for (BanEntry ban : bans) {
            JsonObject obj = new JsonObject();
            JsonObject player = new JsonObject();
            player.addProperty("gameId", ban.gameId());
            player.addProperty("name", ban.name());
            obj.add("player", player);
            obj.addProperty("reason", ban.reason());
            obj.addProperty("expiresAt", ban.expiresAt());
            arr.add(obj);
        }
        return arr;
    }

    // --- Null-safe argument accessors ---
    // Takaro may send optional fields as JSON null (e.g. shop deliveries send
    // "quality": null); getAsString() on JsonNull throws, so always go through these.

    private static boolean hasValue(JsonObject obj, String key) {
        return obj != null && obj.has(key) && !obj.get(key).isJsonNull();
    }

    private static JsonObject optObject(JsonObject obj, String key) {
        if (!hasValue(obj, key)) return null;
        JsonElement el = obj.get(key);
        return el.isJsonObject() ? el.getAsJsonObject() : null;
    }

    private static String optString(JsonObject obj, String key, String fallback) {
        if (!hasValue(obj, key)) return fallback;
        JsonElement el = obj.get(key);
        return el.isJsonPrimitive() ? el.getAsString() : el.toString();
    }

    private static int optInt(JsonObject obj, String key, int fallback) {
        if (!hasValue(obj, key)) return fallback;
        try {
            return obj.get(key).getAsInt();
        } catch (RuntimeException e) {
            return fallback;
        }
    }

    private static double optDouble(JsonObject obj, String key, double fallback) {
        if (!hasValue(obj, key)) return fallback;
        try {
            return obj.get(key).getAsDouble();
        } catch (RuntimeException e) {
            return fallback;
        }
    }

    // --- JSON helpers ---

    private JsonObject playerInfoToJson(PlayerInfo p) {
        JsonObject obj = new JsonObject();
        obj.addProperty("gameId", p.gameId());
        obj.addProperty("name", p.name());
        obj.addProperty("steamId", p.steamId());
        obj.addProperty("epicOnlineServicesId", p.epicOnlineServicesId());
        obj.addProperty("xboxLiveId", p.xboxLiveId());
        obj.addProperty("platformId", p.platformId());
        obj.addProperty("ip", p.ip());
        obj.addProperty("ping", p.ping());
        return obj;
    }

    // --- Response helpers ---

    /** v1 errors carry a code Takaro understands; v0 keeps its free-text error. */
    private void sendError(String requestId, String code, String message) {
        if (!isV1()) {
            sendResponse(requestId, null, message);
            return;
        }
        JsonObject msg = new JsonObject();
        msg.addProperty("type", "response");
        msg.addProperty("requestId", requestId);
        JsonObject error = new JsonObject();
        error.addProperty("code", code);
        error.addProperty("message", message == null || message.isEmpty() ? code : message);
        msg.add("error", error);
        if (config.isDebugEnabled()) {
            adapter.logDebug("WS SEND response (requestId=" + requestId + "): " + msg);
        }
        send(msg.toString());
    }

    private void sendResponse(String requestId, JsonElement payload, String error) {
        JsonObject msg = new JsonObject();
        msg.addProperty("type", "response");
        msg.addProperty("requestId", requestId);

        if (error != null) {
            msg.addProperty("error", error);
        } else if (payload != null) {
            msg.add("payload", payload);
        }

        if (config.isDebugEnabled()) {
            adapter.logDebug("WS SEND response (requestId=" + requestId + "): " + msg);
        }
        send(msg.toString());
    }

    private void scheduleReconnect(long identifiedForMillis) {
        double r;
        synchronized (jitter) {
            r = jitter.nextDouble();
        }
        long delay = reconnectPolicy.onConnectionEnded(identifiedForMillis, config.getReconnectDelay(),
                config.getBackoffMultiplier(), config.getMaxReconnectDelay(), r);
        int failures = reconnectPolicy.failures();
        adapter.logInfo("Reconnecting in " + delay + " ms ("
                + (failures <= 1 ? "fast retry" : "failure streak " + (failures - 1)) + ")");
        try {
            scheduler.schedule(this::attemptReconnect, delay, TimeUnit.MILLISECONDS);
        } catch (java.util.concurrent.RejectedExecutionException e) {
            // shut down while the socket was closing
        }
    }

    /**
     * Not reconnectBlocking(): it waits without a limit, and a blackholed TLS handshake would then
     * stall the watchdog that shares this thread. connect() returns at once; the watchdog enforces
     * the handshake deadline and a failed attempt closes, which schedules the next one.
     */
    private void attemptReconnect() {
        if (!shouldReconnect || closed) return;
        try {
            reconnect();
        } catch (RuntimeException e) {
            adapter.logWarning("Reconnect attempt failed to start: " + e);
        }
    }
}
