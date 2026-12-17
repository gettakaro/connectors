package io.takaro.minecraft.core;

import io.takaro.minecraft.core.config.ConfigFile;
import io.takaro.minecraft.core.icons.ItemIconCatalog;
import io.takaro.minecraft.core.map.RegionRenderer;
import io.takaro.minecraft.core.map.WorldMap;
import io.takaro.minecraft.core.model.GameItem;
import io.takaro.minecraft.core.pairing.Pairing;
import io.takaro.minecraft.core.pairing.PairingBackoff;
import io.takaro.minecraft.core.pairing.PairingStore;
import io.takaro.minecraft.core.target.RuntimeIdentity;
import io.takaro.minecraft.core.target.TargetGuard;
import io.takaro.minecraft.core.target.TargetInfo;

import java.lang.management.ManagementFactory;
import java.net.URI;
import java.nio.file.Path;
import java.util.List;
import java.util.Optional;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.TimeUnit;
import java.util.function.Function;
import java.util.function.LongSupplier;

public class TakaroConnector {

    static final long CONFIG_POLL_SECONDS = 5;
    static final long MAP_REFRESH_SECONDS = 300;
    private static final String BANNER_RULE =
            "*************************************************************************";

    private final GameAdapter adapter;
    private final TakaroConfig config;
    private final ConfigFile configFile;
    private final Optional<TargetInfo> targetInfo;
    private final Function<String, String> env;
    // Null when the connector has nowhere to keep a pairing: it then only connects with a token.
    private final Pairing pairing;
    private boolean switchedOffLogged;

    // Guards wsClient, watcher and stopped: start, the config watcher and shutdown run on
    // different threads, and a config change replaces the client while shutdown may be closing it.
    private final Object lock = new Object();
    // Volatile as well: the log forwarder reads it from any thread and must never wait for the lock.
    private volatile TakaroWebSocketClient wsClient;
    private ScheduledExecutorService watcher;
    private boolean stopped;
    // These outlive a reconnect: the event stream must keep its id and sequence, and the map and icons their caches.
    private final EventOutbox outbox = new EventOutbox();
    private WorldMap worldMap;
    private ItemIconCatalog itemIcons;
    private boolean mapUnavailableLogged;
    private ServerLogForwarder logForwarder;

    public TakaroConnector(GameAdapter adapter, TakaroConfig config) {
        this(adapter, config, TargetInfo.load());
    }

    public TakaroConnector(GameAdapter adapter, TakaroConfig config, Optional<TargetInfo> targetInfo) {
        this(adapter, config, null, targetInfo, null, System::getenv, TakaroConnector::processUptimeSeconds,
                new PairingBackoff());
    }

    /** Reads {@code configFile} now and again every few seconds; see {@link #start()}. */
    public TakaroConnector(GameAdapter adapter, ConfigFile configFile) {
        this(adapter, configFile, TargetInfo.load());
    }

    public TakaroConnector(GameAdapter adapter, ConfigFile configFile, Optional<TargetInfo> targetInfo) {
        this(adapter, new TakaroConfig(), configFile, targetInfo, PairingStore.besideConfig(configFile.path()),
                System::getenv, TakaroConnector::processUptimeSeconds, new PairingBackoff());
    }

    /** For connectors without a config file: the pairing file is at {@code pairingPath}. */
    TakaroConnector(GameAdapter adapter, TakaroConfig config, Optional<TargetInfo> targetInfo, Path pairingPath,
                    Function<String, String> env, LongSupplier uptimeSeconds, PairingBackoff backoff) {
        this(adapter, config, null, targetInfo, pairingPath, env, uptimeSeconds, backoff);
    }

    TakaroConnector(GameAdapter adapter, ConfigFile configFile, Optional<TargetInfo> targetInfo, Path pairingPath,
                    Function<String, String> env, LongSupplier uptimeSeconds, PairingBackoff backoff) {
        this(adapter, new TakaroConfig(), configFile, targetInfo, pairingPath, env, uptimeSeconds, backoff);
    }

    private TakaroConnector(GameAdapter adapter, TakaroConfig config, ConfigFile configFile,
                            Optional<TargetInfo> targetInfo, Path pairingPath, Function<String, String> env,
                            LongSupplier uptimeSeconds, PairingBackoff backoff) {
        this.adapter = adapter;
        this.config = config;
        this.configFile = configFile;
        this.targetInfo = targetInfo == null ? Optional.empty() : targetInfo;
        this.env = env;
        this.pairing = pairingPath == null ? null
                : new Pairing(adapter, new PairingStore(pairingPath), this::tokenConfigured,
                        this::switchToTokenSoon, uptimeSeconds, backoff, config::isDebugEnabled);
    }

    /** The game server process started when the JVM did; a plugin reload does not reset it. */
    private static long processUptimeSeconds() {
        return ManagementFactory.getRuntimeMXBean().getUptime() / 1000;
    }

    private boolean tokenConfigured() {
        String token = config.getRegistrationToken();
        return token != null && !token.isEmpty();
    }

    /** Called from a socket thread that learned the pairing is gone: connect again, now with the token. */
    private void switchToTokenSoon() {
        Thread t = new Thread(this::connect, "takaro-pairing-switch");
        t.setDaemon(true);
        t.start();
    }

    /** True, with one console line, when TAKARO_ENABLED switches the connector off. */
    private boolean switchedOffLocked() {
        if (!TakaroConfig.switchedOff(env)) return false;
        if (!switchedOffLogged) {
            switchedOffLogged = true;
            adapter.logInfo("Takaro is switched off (TAKARO_ENABLED=" + env.apply("TAKARO_ENABLED")
                    + "). This server does not connect to Takaro.");
        }
        return true;
    }

    /** Loads the config file, connects when it has a token, and watches the file for changes. */
    public void start() {
        synchronized (lock) {
            if (stopped || switchedOffLocked() || configFile == null) {
                return;
            }
            config.copyFrom(configFile.load());
            connectLocked();
            forwardServerLog();
            watcher = Executors.newSingleThreadScheduledExecutor(r -> {
                Thread t = new Thread(r, "takaro-config-watch");
                t.setDaemon(true);
                return t;
            });
            watcher.scheduleWithFixedDelay(this::checkConfig,
                    CONFIG_POLL_SECONDS, CONFIG_POLL_SECONDS, TimeUnit.SECONDS);
            watcher.scheduleWithFixedDelay(this::refreshMap,
                    MAP_REFRESH_SECONDS, MAP_REFRESH_SECONDS, TimeUnit.SECONDS);
        }
    }

    private void forwardServerLog() {
        try {
            logForwarder = ServerLogForwarder.attach(this::sendLogLine);
        } catch (LinkageError | ClassCastException e) {
            adapter.logWarning("This server's logging cannot be read, so log lines are not sent to Takaro: " + e);
        }
    }

    /** Lines from before the connection stay out: replaying a whole startup would only hit Takaro's rate limit. */
    private void sendLogLine(String line) {
        TakaroWebSocketClient client = wsClient;
        if (client != null && client.isIdentified()) {
            client.emitLog(line);
        }
    }

    public void connect() {
        synchronized (lock) {
            if (!stopped && !switchedOffLocked()) {
                connectLocked();
            }
        }
    }

    /** Re-declares the map when exploring the world grew it past its current frame. */
    void refreshMap() {
        try {
            synchronized (lock) {
                if (worldMap != null && worldMap.refreshFrames() && wsClient != null) {
                    adapter.logInfo("The world map grew; declaring the new map bounds to Takaro");
                    wsClient.sendCapabilities();
                }
            }
        } catch (Throwable t) {
            adapter.logWarning("Refreshing the world map failed: " + t);
        }
    }

    /** The map when it is switched on and this platform can draw one, built once per process. */
    private WorldMap mapLocked() {
        if (!config.isMapEnabled()) return null;
        if (worldMap == null) {
            List<WorldMap.Dimension> dimensions = adapter.mapDimensions();
            RegionRenderer.BlockColors colors = adapter.mapColors();
            if (dimensions.isEmpty() || colors == null) {
                if (!mapUnavailableLogged) {
                    adapter.logWarning("map is switched on, but this platform cannot draw one; continuing without a map");
                    mapUnavailableLogged = true;
                }
                return null;
            }
            worldMap = new WorldMap(dimensions, colors, adapter::logInfo);
            worldMap.warm();
        }
        return worldMap;
    }

    /** The item icons when this platform has mods to read them from, hashed once per process. */
    private ItemIconCatalog itemIconsLocked() {
        if (itemIcons == null) {
            List<Path> roots = adapter.itemIconRoots();
            if (roots.isEmpty()) return null;
            ItemIconCatalog catalog = new ItemIconCatalog(roots, adapter::logInfo, adapter::logWarning);
            itemIcons = catalog;
            adapter.runOnMainThread(() -> {
                try {
                    catalog.buildInBackground(adapter.listItems().stream().map(GameItem::code).toList());
                } catch (RuntimeException e) {
                    catalog.abandon(e);
                }
            });
        }
        return itemIcons;
    }

    /** One watcher tick: re-read the file and apply what changed. */
    void checkConfig() {
        try {
            retryBlockedPairing();
            TakaroConfig next = configFile.poll();
            if (next != null) {
                applyConfig(next);
            }
        } catch (Throwable t) {
            // An exception would cancel the scheduled task and stop watching for good.
            adapter.logWarning("Checking the Takaro config failed: " + t);
        }
    }

    /** A pairing file that could not be read or written is tried again on every tick, quietly. */
    private void retryBlockedPairing() {
        if (pairing == null || !pairing.blockedByStore()) return;
        synchronized (lock) {
            if (!stopped && wsClient == null) {
                connectLocked();
            }
        }
    }

    /**
     * A new URL, token or identity drops the socket and connects at once, skipping any backoff a
     * rejected token built up. Other settings are taken over without touching the connection.
     */
    void applyConfig(TakaroConfig next) {
        synchronized (lock) {
            if (stopped || config.sameSettings(next)) {
                return;
            }
            boolean reconnect = !config.sameConnection(next);
            boolean tokenIgnored = reconnect && pairing != null && pairing.isPaired()
                    && config.sameConnectionIgnoringToken(next);
            config.copyFrom(next);
            if (tokenIgnored) {
                pairing.tokenIgnored(config.getRegistrationToken());
                reconnect = false;
            }
            if (!reconnect) {
                if (wsClient != null) {
                    wsClient.settings().copyFrom(next);
                }
                adapter.logInfo("Reloaded " + configPath() + "; the connection is unchanged");
                return;
            }
            adapter.logInfo(configPath() + " changed; reconnecting with the new settings");
            closeClientLocked();
            connectLocked();
        }
    }

    private void connectLocked() {
        closeClientLocked();

        String url = config.getWsUrl();
        if (url == null || url.isEmpty()) {
            adapter.logWarning("No WebSocket URL configured, cannot connect");
            return;
        }

        SocketPath path = chooseSocketPathLocked();
        if (path == SocketPath.NONE || (path == SocketPath.TOKEN && !tokenPathReadyLocked())) {
            return;
        }
        boolean pairingPath = path == SocketPath.PAIRING;
        if (pairingPath && !pairing.prepareSecret()) {
            return;
        }

        // Check the build target before opening a socket: a mod built for another game
        // version half-works, and half-working looks like a Takaro outage.
        RuntimeIdentity identity = adapter.getRuntimeIdentity();
        TargetGuard.Policy policy = TargetGuard.Policy.parse(config.getTargetPolicy());
        TargetGuard.Decision decision = TargetGuard.evaluate(targetInfo, identity, policy);
        adapter.logInfo("Takaro target-check: "
                + TargetGuard.toJson(targetInfo.orElse(null), identity, decision));
        if (!decision.connect()) {
            String id = targetInfo.map(TargetInfo::target).orElse("unknown");
            adapter.logWarning("Takaro refuses to connect: target " + id
                    + " does not match this server (" + String.join("; ", decision.reasons())
                    + "). Set TAKARO_TARGET_POLICY=warn to override.");
            return;
        }

        adapter.logInfo("Connecting to Takaro at " + url);
        if (config.isDebugEnabled()) {
            adapter.logDebug("Config: wsUrl=" + url + ", reconnect=" + config.isReconnectEnabled()
                    + ", reconnectDelay=" + config.getReconnectDelay() + ", debug=true");
        }
        try {
            // Each client gets its own copy: a config change must never reach a socket that is
            // still identifying with the old settings.
            TakaroConfig settings = new TakaroConfig();
            settings.copyFrom(config);
            wsClient = pairingPath
                    ? new TakaroWebSocketClient(new URI(url), adapter, settings, configPath(), outbox, mapLocked(),
                            itemIconsLocked(), pairing)
                    : new TakaroWebSocketClient(new URI(url), adapter, settings, configPath(), outbox, mapLocked(),
                            itemIconsLocked());
            adapter.setEventEmitter(wsClient);
            wsClient.connect();
        } catch (Exception e) {
            wsClient = null;
            adapter.logWarning("Failed to create WebSocket connection: " + e.getMessage());
        }
    }

    private enum SocketPath { NONE, TOKEN, PAIRING }

    /**
     * Pairing when the server is paired or has no token, the registration token otherwise, and
     * nothing when the pairing file cannot be read or Takaro said to stop pairing until the next
     * start. A token pasted after that still connects.
     */
    private SocketPath chooseSocketPathLocked() {
        if (pairing == null) {
            return SocketPath.TOKEN;
        }
        if (!pairing.readStore()) {
            return SocketPath.NONE;
        }
        boolean hasToken = tokenConfigured();
        if (!pairing.isPaired() && hasToken) {
            return SocketPath.TOKEN;
        }
        if (!pairing.mayConnect()) {
            return SocketPath.NONE;
        }
        if (pairing.isPaired()) {
            pairing.tokenIgnored(hasToken ? config.getRegistrationToken() : null);
        }
        return SocketPath.PAIRING;
    }

    /** The token path needs a token and an identity; says what is missing when it does not have them. */
    private boolean tokenPathReadyLocked() {
        if (!tokenConfigured()) {
            adapter.logWarning("No registration token is configured and this connector has no pairing file, "
                    + "so it cannot connect to Takaro");
            return false;
        }
        String identityToken = config.getIdentityToken();
        if (identityToken == null || identityToken.isEmpty()) {
            logBanner(adapter,
                    "identity_token not set, the server is not connected to Takaro.",
                    "Fix " + configPath() + " so it can be read; the connector",
                    "fills in identity_token itself and connects within a few seconds.");
            return false;
        }
        return true;
    }

    private void closeClientLocked() {
        if (wsClient != null) {
            TakaroWebSocketClient old = wsClient;
            wsClient = null;
            adapter.setEventEmitter(null);
            old.shutdown();
        }
    }

    public void shutdown() {
        synchronized (lock) {
            stopped = true;
            if (logForwarder != null) {
                logForwarder.detach();
                logForwarder = null;
            }
            if (watcher != null) {
                watcher.shutdownNow();
                watcher = null;
            }
            if (wsClient != null) {
                adapter.logInfo("Shutting down Takaro connection");
                closeClientLocked();
            }
            if (worldMap != null) {
                worldMap.close();
                worldMap = null;
            }
        }
    }

    private String configPath() {
        return configFile != null ? configFile.path().toString() : "the Takaro config file";
    }

    /** Config problems stop the connection outright, so they must stand out in a busy server log. */
    static void logBanner(GameAdapter adapter, String... lines) {
        adapter.logWarning(BANNER_RULE);
        for (String line : lines) {
            adapter.logWarning("  " + line);
        }
        adapter.logWarning(BANNER_RULE);
    }
}
