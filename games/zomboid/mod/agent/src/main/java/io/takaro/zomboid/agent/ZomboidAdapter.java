package io.takaro.zomboid.agent;

import io.takaro.zomboid.core.EventEmitter;
import io.takaro.zomboid.core.GameAdapter;
import io.takaro.zomboid.core.ServerChatName;
import io.takaro.zomboid.core.model.BanEntry;
import io.takaro.zomboid.core.model.CommandResult;
import io.takaro.zomboid.core.model.GameEntity;
import io.takaro.zomboid.core.model.GameItem;
import io.takaro.zomboid.core.model.GameLocation;
import io.takaro.zomboid.core.model.InventoryItem;
import io.takaro.zomboid.core.model.ItemIcon;
import io.takaro.zomboid.core.model.MapDimension;
import io.takaro.zomboid.core.model.MapImageChunk;
import io.takaro.zomboid.core.model.PlayerInfo;
import io.takaro.zomboid.core.model.PlayerLocation;
import io.takaro.zomboid.core.model.ProgressionTrack;

import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * The Project Zomboid {@link GameAdapter}. Every query/action runs on the game
 * main thread (the core wraps them through {@link #runOnMainThread}); M1 actions
 * delegate to {@link Pz}. Actions slated for M2 throw
 * {@link UnsupportedOperationException}, which the core turns into a clean
 * protocol error rather than a hang or crash.
 */
public final class ZomboidAdapter implements GameAdapter {

    private final MainThreadQueue queue;
    private final PlayerRegistry registry;
    private final Reconciler reconciler;
    private final BanStore banStore;
    private final Progression progression;
    private final Characters characters;
    private final boolean debug;
    private final MapService map = new MapService();
    private final AtomicBoolean mapStarted = new AtomicBoolean();
    private final ItemIconCatalog itemIcons = new ItemIconCatalog(AgentLog::log);
    private volatile EventEmitter emitter;

    public ZomboidAdapter(MainThreadQueue queue, PlayerRegistry registry,
                          Reconciler reconciler, BanStore banStore, Progression progression,
                          Characters characters, boolean debug) {
        this.queue = queue;
        this.registry = registry;
        this.reconciler = reconciler;
        this.banStore = banStore;
        this.progression = progression;
        this.characters = characters;
        this.debug = debug;
    }

    // --- logging / threading ---

    @Override
    public void logInfo(String msg) {
        AgentLog.log(msg);
    }

    @Override
    public void logWarning(String msg) {
        AgentLog.log("WARN " + msg);
    }

    @Override
    public void logDebug(String msg) {
        if (debug) {
            AgentLog.log("DEBUG " + msg);
        }
    }

    @Override
    public void runOnMainThread(Runnable task) {
        queue.runOnMainThread(task);
    }

    @Override
    public void onConnectionEstablished() {
        // Re-seed the registry on the main thread, silently (no event storm).
        queue.runOnMainThread(reconciler::reseed);
    }

    @Override
    public void forgetPlayerState() {
        lastLocations.clear();
    }

    @Override
    public void setEventEmitter(EventEmitter emitter) {
        this.emitter = emitter;
        reconciler.setEmitter(emitter);
        // Chat/death advice emit directly through the Bridge, so it needs the
        // emitter too. It is stable across reconnects and null while no registration
        // token is set, so events are dropped rather than kept for an unknown gameserver.
        io.takaro.zomboid.agent.hooks.Bridge.setEmitter(emitter);
    }

    // --- game profile ---

    private volatile String gameVersion;

    /** {@code Core}'s version is fixed for the process, so it is read once and cached. */
    @Override
    public String getGameVersion() {
        String version = gameVersion;
        if (version == null) {
            version = Pz.gameVersion();
            gameVersion = version;
        }
        return version;
    }

    // --- map (protocol v1) ---

    /**
     * Builds the world map in the background (once per process, so a reload that turns
     * protocol v1 on starts it); once ready the manifest is sent again.
     */
    public void startMap() {
        if (!mapStarted.compareAndSet(false, true)) {
            return;
        }
        map.startAsync(() -> {
            EventEmitter current = emitter;
            if (current != null) {
                current.capabilitiesChanged();
            }
        });
    }

    @Override
    public List<MapDimension> getMapDimensions() {
        return map.dimensions();
    }

    @Override
    public MapImageChunk readMapImage(String dimension, long offset, int length) {
        return map.read(dimension, offset, length);
    }

    // --- player queries (M1) ---

    @Override
    public PlayerInfo getPlayer(String gameId) {
        PlayerInfo player = Pz.getPlayer(gameId);
        return player != null ? player.withCharacter(characters.current(player.gameId())) : null;
    }

    @Override
    public List<PlayerInfo> getPlayers() {
        return Pz.getPlayers().stream().map(p -> p.withCharacter(characters.current(p.gameId()))).toList();
    }

    @Override
    public PlayerLocation getPlayerLocation(String gameId) {
        PlayerLocation loc = Pz.getPlayerLocation(gameId);
        if (loc != null) {
            lastLocations.put(gameId, loc);
            return loc;
        }
        // Takaro's player-disconnected handling asks for the location of the
        // player who just left; an error there drops the event, so answer with
        // the last known position.
        return lastLocations.get(gameId);
    }

    private final Map<String, PlayerLocation> lastLocations = new ConcurrentHashMap<>();

    // --- M2 queries ---

    /** The full item catalogue is large (>1000) and static, so it is cached ~10 min. */
    private static final long ITEM_CACHE_TTL_MS = 10 * 60 * 1000L;
    private volatile List<GameItem> itemCache;
    private volatile long itemCacheAtMs;

    @Override
    public List<InventoryItem> getPlayerInventory(String gameId) {
        List<InventoryItem> items = Pz.getPlayerInventory(gameId);
        if (items == null) {
            throw new IllegalStateException("Player not online: " + gameId);
        }
        return items;
    }

    @Override
    public List<ProgressionTrack> getPlayerProgression(String gameId) {
        return progression.get(gameId);
    }

    @Override
    public List<GameItem> listItems() {
        List<GameItem> cached = itemCache;
        if (cached != null && System.currentTimeMillis() - itemCacheAtMs < ITEM_CACHE_TTL_MS) {
            return cached;
        }
        List<GameItem> built = Pz.listItems(itemIcons::hashFor);
        itemCache = built;
        itemCacheAtMs = System.currentTimeMillis();
        return built;
    }

    /**
     * Reads the item names and which art the items use (main thread), hashes the art on its
     * own thread, then runs {@code then}, so the first Item sync after connecting already
     * reports every name and hash.
     */
    public void buildItemIconsThen(Runnable then) {
        Pz.loadItemNames();
        Map<String, String> files;
        try {
            files = Pz.itemIconFiles();
        } catch (Throwable t) {
            AgentLog.error("item icons unavailable", t);
            then.run();
            return;
        }
        Thread thread = new Thread(() -> {
            try {
                itemIcons.build(files);
            } catch (Throwable t) {
                AgentLog.error("item icons unavailable", t);
            } finally {
                then.run();
            }
        }, "takaro-item-icons");
        thread.setDaemon(true);
        thread.start();
    }

    @Override
    public boolean supportsItemIcons() {
        return true;
    }

    @Override
    public List<ItemIcon> readItemIcons(List<String> hashes) {
        return itemIcons.serve(hashes);
    }

    @Override
    public List<GameEntity> listEntities() {
        return Pz.listEntities();
    }

    @Override
    public List<GameLocation> listLocations() {
        return Pz.listLocations();
    }

    @Override
    public void shutdownServer() {
        Pz.shutdown();
    }

    // --- player actions (M1) ---

    @Override
    public void giveItem(String gameId, String itemCode, int amount, String quality) {
        String error = Pz.giveItem(gameId, itemCode, amount);
        if (error != null) {
            throw new IllegalStateException(error);
        }
    }

    @Override
    public String getServerName() {
        return Pz.serverName();
    }

    @Override
    public void sendMessage(String message, String senderName, String recipientGameId) {
        String recipient = recipientGameId == null || recipientGameId.isEmpty() ? null : recipientGameId;
        if (senderName != null && Pz.sendGeneralChat(senderName, message, recipient)) {
            logDebug("sendMessage: General chat from " + senderName);
            return;
        }
        String text = ServerChatName.render(senderName, getServerName(), message);
        logDebug("sendMessage: server chat \"" + text + "\"");
        if (recipient == null) {
            Pz.sendMessageGlobal(text);
        } else if (!Pz.sendMessageTo(recipient, text)) {
            throw new IllegalStateException("Recipient not online: " + recipient);
        }
    }

    @Override
    public CommandResult executeConsoleCommand(String command) {
        return Pz.rcon(command);
    }

    @Override
    public void teleportPlayer(String gameId, double x, double y, double z, String dimension) {
        if (!Pz.teleport(gameId, x, y, z)) {
            throw new IllegalStateException("No such user: " + gameId);
        }
    }

    @Override
    public void kickPlayer(String gameId, String reason) {
        if (!Pz.kick(gameId, reason)) {
            throw new IllegalStateException("Player not online: " + gameId);
        }
    }

    @Override
    public void banPlayer(String gameId, String reason, String expiresAt) {
        // The expiry and the role to give back are saved before the game bans the player, so a
        // ban never exists without them; if the game step fails the saved entry is undone.
        banStore.requireUsable();
        BanStore.Ban existing = banStore.get(gameId);
        String roleBefore = existing != null ? existing.role : Pz.roleBeforeBan(gameId);
        long steamId = Pz.onlineSteamId(gameId);
        String storedSteamId = steamId != 0L ? Long.toString(steamId) : existing != null ? existing.steamId : null;
        String name = gameId;
        PlayerInfo known = registry.get(gameId);
        if (known != null) {
            name = known.name();
        }
        banStore.put(gameId, storedSteamId, name, reason, expiresAt, roleBefore);
        try {
            Pz.banUser(gameId, reason, steamId);
        } catch (RuntimeException e) {
            undo(gameId, existing);
            throw e;
        }
        // kick if currently online; ignore failure (offline ban is fine)
        Pz.kick(gameId, reason == null || reason.isEmpty() ? "Banned by Takaro" : reason);
    }

    @Override
    public void unbanPlayer(String gameId) {
        banStore.requireUsable();
        BanStore.Ban existing = banStore.remove(gameId);
        try {
            Pz.unbanUser(gameId, existing != null ? existing.steamId : null, existing != null ? existing.role : null);
        } catch (RuntimeException e) {
            undo(gameId, existing);
            throw e;
        }
    }

    private void undo(String gameId, BanStore.Ban previous) {
        try {
            if (previous != null) {
                banStore.restore(previous);
            } else {
                banStore.remove(gameId);
            }
        } catch (RuntimeException e) {
            AgentLog.error("banstore: could not undo the entry for " + gameId, e);
        }
    }

    @Override
    public List<BanEntry> listBans() {
        List<BanEntry> out = new ArrayList<>();
        Set<String> seen = new HashSet<>();
        for (BanStore.Ban b : banStore.list()) {
            out.add(new BanEntry(b.gameId, b.name, b.reason, b.expiresAt, b.steamId));
            seen.add(b.gameId);
            if (b.steamId != null) {
                seen.add(b.steamId);
            }
        }
        for (BanEntry row : Pz.bannedSteamIdRows()) {
            if (seen.add(row.gameId())) {
                out.add(row);
            }
        }
        for (String username : Pz.bannedUsernamesViaConn()) {
            if (seen.add(username)) {
                out.add(new BanEntry(username, username, null, null));
            }
        }
        return out;
    }
}
