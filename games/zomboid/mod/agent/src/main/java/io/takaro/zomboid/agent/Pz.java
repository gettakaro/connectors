package io.takaro.zomboid.agent;

import io.takaro.zomboid.core.model.BanEntry;
import io.takaro.zomboid.core.model.CommandResult;
import io.takaro.zomboid.core.model.GameEntity;
import io.takaro.zomboid.core.model.GameItem;
import io.takaro.zomboid.core.model.GameLocation;
import io.takaro.zomboid.core.model.PlayerInfo;
import io.takaro.zomboid.core.model.PlayerLocation;
import io.takaro.zomboid.core.model.ProgressionTrack;

import java.lang.reflect.Field;
import java.nio.file.Path;
import java.sql.Connection;
import java.sql.ResultSet;
import java.sql.Statement;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

import zombie.ZomboidFileSystem;
import zombie.characters.IsoGameCharacter;
import zombie.characters.IsoPlayer;
import zombie.characters.Role;
import zombie.characters.Roles;
import zombie.characters.skills.PerkFactory;
import zombie.chat.ChatMessage;
import zombie.chat.ChatUtility;
import zombie.chat.defaultChats.GeneralChat;
import zombie.core.Core;
import zombie.core.GameVersion;
import zombie.core.Translator;
import zombie.core.logger.LoggerManager;
import zombie.core.logger.ZLogger;
import zombie.core.raknet.UdpConnection;
import zombie.core.raknet.UdpEngine;
import zombie.core.znet.SteamUtils;
import zombie.inventory.InventoryItem;
import zombie.inventory.ItemContainer;
import zombie.inventory.types.HandWeapon;
import zombie.iso.areas.SafeHouse;
import zombie.network.DBBannedSteamID;
import zombie.network.GameServer;
import zombie.network.ServerWorldDatabase;
import zombie.network.chat.ChatServer;
import zombie.network.chat.ChatType;
import zombie.network.server.EventManager;
import zombie.network.server.IEventController;
import zombie.scripting.ScriptManager;
import zombie.scripting.entity.GameEntityTemplate;
import zombie.scripting.objects.Item;
import zombie.scripting.objects.VehicleScript;

/**
 * Typed facade over the Project Zomboid B42 (42.20.4) server classes.
 *
 * <p>Every method here links directly against the game classes (compiled
 * {@code compileOnly} against {@code projectzomboid.jar}); the only reflection
 * is {@link ServerWorldDatabase}'s package-private {@code conn} field, read to
 * list banned usernames for {@code listBans} completeness, {@code Core}'s private
 * {@code buildVersion} for {@link #gameVersion}, {@code ChatServer}'s private
 * {@code generalChat} for {@link #sendGeneralChat}, and {@code Translator}'s private
 * file loaders for {@link #loadItemNames}.
 *
 * <p>All methods that touch {@link GameServer} state MUST be called on the game
 * main thread. The call sequences for {@link #teleport} and {@link #giveItem}
 * mirror {@code TeleportToCommand.TeleportUserToCoords()} and
 * {@code AddItemCommand.Command()} respectively, pinned from the 42.20.4 jar.
 */
public final class Pz {

    private Pz() {
    }

    public static String serverName() {
        String n = GameServer.serverName;
        return (n != null && !n.isEmpty()) ? n : null;
    }

    /**
     * The running build as the game prints it, e.g. {@code 42.20.4}: {@link GameVersion} holds
     * major, minor and suffix; up to 42.22 the patch is {@code Core}'s private
     * {@code buildVersion} constant. From 42.23 that constant is gone and
     * {@link GameVersion#toString()} already prints major.minor.patch, which is what the
     * fallback returns.
     */
    public static String gameVersion() {
        GameVersion v = Core.getInstance().getGameVersion();
        if (v == null) {
            return null;
        }
        try {
            Field build = Core.class.getDeclaredField("buildVersion");
            build.setAccessible(true);
            String suffix = v.getSuffix() != null ? v.getSuffix().trim() : "";
            return v.getMajor() + "." + v.getMinor() + "." + build.getInt(null)
                    + (suffix.isEmpty() ? "" : " " + suffix);
        } catch (ReflectiveOperationException | RuntimeException e) {
            return v.toString();
        }
    }

    // --- lifecycle / reachability ---

    public static boolean reachable() {
        return GameServer.udpEngine != null && !GameServer.closed;
    }

    public static Thread mainThread() {
        return GameServer.mainThread;
    }

    // --- player queries ---

    @SuppressWarnings("unchecked")
    /**
     * Online players, sourced from the connection list — NOT
     * {@code GameServer.getPlayers()} (the live-character list). A player who dies
     * is removed from the character list while still connected (respawn screen),
     * which would otherwise look like a disconnect to Takaro. The connection
     * persists until the player actually leaves, so this keeps a dead-but-connected
     * player online.
     */
    public static List<PlayerInfo> getPlayers() {
        List<PlayerInfo> out = new ArrayList<>();
        UdpEngine engine = GameServer.udpEngine;
        if (engine == null || engine.connections == null) {
            return out;
        }
        for (UdpConnection c : new ArrayList<>(engine.connections)) {
            if (c != null && c.isFullyConnected()) {
                PlayerInfo pi = toPlayerInfoFromConnection(c);
                if (pi != null) {
                    out.add(pi);
                }
            }
        }
        return out;
    }

    /**
     * The scope for {@link PlayerInfo#localAccountPlatformId}, or null on a Steam server. A Steam
     * server never hands out local ids, so a Steam player whose id reads 0 is not split off into a
     * second Takaro profile.
     */
    private static String localAccountScope() {
        return SteamUtils.isSteamModeEnabled() ? null : LocalAccounts.scope();
    }

    /** Build a player DTO from a connection; enriches name from the live character when present. */
    public static PlayerInfo toPlayerInfoFromConnection(UdpConnection c) {
        String username = c.getUserName();
        if (username == null || username.isEmpty()) {
            return null;
        }
        String name = username;
        IsoPlayer p = (c.players != null && c.players.length > 0) ? c.players[0] : null;
        if (p != null) {
            String dn = p.getDisplayName();
            if (dn != null && !dn.isEmpty()) {
                name = dn;
            }
        }
        return PlayerInfo.identify(username, name, c.getSteamId(), localAccountScope(), c.getIP(), c.getAveragePing());
    }

    public static PlayerInfo getPlayer(String username) {
        IsoPlayer p = findPlayer(username);
        return p != null ? toPlayerInfo(p) : null;
    }

    public static PlayerLocation getPlayerLocation(String username) {
        IsoPlayer p = findPlayer(username);
        if (p == null) {
            return null;
        }
        return new PlayerLocation(p.getX(), p.getY(), p.getZ(), null);
    }

    /**
     * Stores a reading for every spawned player. A dead character keeps its last reading until the
     * new one spawns, and a player on the loading or respawn screen has no character to read.
     */
    public static void readProgression(Progression progression, Characters characters) {
        UdpEngine engine = GameServer.udpEngine;
        if (engine == null || engine.connections == null) {
            return;
        }
        Set<String> connected = new HashSet<>();
        for (UdpConnection c : new ArrayList<>(engine.connections)) {
            String username = c == null ? null : c.getUserName();
            if (username == null || username.isEmpty() || !c.isFullyConnected()) {
                continue;
            }
            connected.add(username);
            IsoPlayer p = c.players != null && c.players.length > 0 ? c.players[0] : null;
            if (p == null || p.isDead() || characters.current(username) == null) {
                continue;
            }
            try {
                progression.put(username, perkTracks(p));
            } catch (RuntimeException e) {
                AgentLog.error("progression read failed for " + username, e);
            }
        }
        progression.retain(connected);
    }

    /**
     * Gives each living survivor without an id its id. The reading goes in first: Takaro asks for
     * the character and then the levels, so a new id must never be answered with the last
     * survivor's levels.
     */
    public static void observeCharacters(Characters characters, Progression progression) {
        UdpEngine engine = GameServer.udpEngine;
        if (engine == null || engine.connections == null) {
            return;
        }
        for (UdpConnection c : new ArrayList<>(engine.connections)) {
            String username = c == null ? null : c.getUserName();
            if (username == null || username.isEmpty() || !c.isFullyConnected()) {
                continue;
            }
            IsoPlayer p = c.players != null && c.players.length > 0 ? c.players[0] : null;
            if (p == null || p.isDead() || !characters.needsNew(username, p)) {
                continue;
            }
            try {
                progression.put(username, perkTracks(p));
            } catch (RuntimeException e) {
                progression.remove(username);
                AgentLog.error("progression read failed for " + username, e);
            }
            AgentLog.log("character: " + characters.begin(username, survivorName(p, username)).id()
                    + " for " + username);
        }
    }

    private static String survivorName(IsoPlayer p, String username) {
        String name = p.getDescriptor() != null ? p.getDescriptor().getFullname() : null;
        String chosen = name == null || name.isBlank() ? username : name.trim();
        // Takaro accepts character names of at most 255 characters.
        return chosen.length() > 255 ? chosen.substring(0, 255) : chosen;
    }

    /** Where {@link Characters} keeps its file: the current world's save folder. */
    public static Path characterFile() {
        return ZomboidFileSystem.instance.getFileInCurrentSave(Characters.FILE_NAME).toPath();
    }

    private static List<ProgressionTrack> perkTracks(IsoPlayer p) {
        IsoGameCharacter.XP xp = p.getXp();
        List<ProgressionTrack> tracks = new ArrayList<>();
        Set<String> keys = new HashSet<>();
        for (PerkFactory.Perk perk : PerkFactory.PerkList) {
            // A perk without a parent is a skill-screen category, not a skill.
            if (perk.getParent() == null || perk.getParent() == PerkFactory.Perks.None) {
                continue;
            }
            int level = p.getPerkLevel(perk);
            ProgressionTrack track = PerkTracks.track(perk.getId(), perk.getName(), level, xp.getXP(perk),
                    perk.getTotalXpForLevel(level), perk.getXpForLevel(level + 1));
            if (track != null && tracks.size() < PerkTracks.MAX_TRACKS && keys.add(track.key())) {
                tracks.add(track);
            }
        }
        return tracks;
    }

    public static PlayerInfo toPlayerInfo(IsoPlayer p) {
        String username = p.getUsername();
        String name = p.getDisplayName();
        if (name == null || name.isEmpty()) {
            name = username;
        }

        String ip = null;
        int ping = p.getPing();
        UdpConnection conn = GameServer.getConnectionFromPlayer(p);
        if (conn != null) {
            ip = conn.getIP();
            ping = conn.getAveragePing();
        }
        // gameId is the username in PZ; see PlayerInfo.identify for steamId/platformId.
        return PlayerInfo.identify(username, name, p.getSteamID(), localAccountScope(), ip, ping);
    }

    /** Resolve by username, falling back to a steamId scan for callers that pass a steam id. */
    public static IsoPlayer findPlayer(String gameId) {
        if (gameId == null) {
            return null;
        }
        IsoPlayer p = GameServer.getPlayerByUserName(gameId);
        if (p != null) {
            return p;
        }
        // fallback: gameId might be a steamId
        long wanted;
        try {
            wanted = Long.parseLong(gameId);
        } catch (NumberFormatException e) {
            return null;
        }
        List<IsoPlayer> players = GameServer.getPlayers();
        if (players != null) {
            for (IsoPlayer candidate : players) {
                if (candidate != null && candidate.getSteamID() == wanted) {
                    return candidate;
                }
            }
        }
        return null;
    }

    // --- messaging ---

    public static void sendMessageGlobal(String msg) {
        ChatServer cs = ChatServer.getInstance();
        if (cs != null) {
            cs.sendMessageToServerChat(msg);
        }
    }

    /** Targeted chat to a single player; returns false if the player/connection is gone. */
    public static boolean sendMessageTo(String username, String msg) {
        UdpConnection conn = connectionOf(username);
        ChatServer cs = ChatServer.getInstance();
        if (conn == null || cs == null) {
            return false;
        }
        cs.sendMessageToServerChat(conn, msg);
        return true;
    }

    /**
     * General chat with {@code author} in the message's sender field, which the client prints
     * as {@code [author]: text}, the way it shows the game's own Discord relay. Server chat
     * cannot carry a sender (its client-side settings hide the author). Goes straight to each
     * member's connection: {@code ChatBase.sendMessageToChatMembers} drops a message whose author
     * is not an online player, and {@code ChatServer.sendMessage} would run the chat-message hook
     * (and, with the game's Discord bot on, post it there). {@code username} null sends to
     * everyone. Returns false when nothing was sent: general chat is off on this server, or the
     * recipient is gone or not in general chat.
     */
    public static boolean sendGeneralChat(String author, String text, String username) {
        if (!ChatUtility.chatStreamEnabled(ChatType.general)) {
            return false;
        }
        GeneralChat chat = generalChat();
        if (chat == null) {
            return false;
        }
        List<UdpConnection> targets = new ArrayList<>();
        if (username != null) {
            UdpConnection conn = connectionOf(username);
            if (conn == null) {
                return false;
            }
            targets.add(conn);
        } else {
            List<IsoPlayer> players = GameServer.getPlayers();
            if (players != null) {
                for (IsoPlayer p : players) {
                    UdpConnection conn = p != null ? GameServer.getConnectionFromPlayer(p) : null;
                    if (conn != null && !targets.contains(conn)) {
                        targets.add(conn);
                    }
                }
            }
        }
        ChatMessage message = chat.createMessage(text);
        message.setAuthor(author);
        int sent = 0;
        for (UdpConnection conn : targets) {
            try {
                chat.sendMessageToPlayer(conn, message);
                sent++;
            } catch (RuntimeException notAMember) {
                // the game throws when no player on this connection is in general chat
            }
        }
        return username == null || sent > 0;
    }

    private static UdpConnection connectionOf(String username) {
        IsoPlayer p = findPlayer(username);
        return p != null ? GameServer.getConnectionFromPlayer(p) : null;
    }

    private static GeneralChat generalChat() {
        try {
            Field f = ChatServer.class.getDeclaredField("generalChat");
            f.setAccessible(true);
            return (GeneralChat) f.get(null);
        } catch (Throwable t) {
            return null;
        }
    }

    // --- console ---

    public static CommandResult rcon(String command) {
        String raw = GameServer.rcon(command);
        if (raw == null) {
            raw = "";
        }
        boolean success = !raw.startsWith("Unknown command");
        return new CommandResult(success, raw, success ? null : raw);
    }

    // --- moderation ---

    /** kick + force-disconnect; mirrors KickUserCommand's effect. */
    public static boolean kick(String username, String reason) {
        IsoPlayer p = findPlayer(username);
        if (p == null) {
            return false;
        }
        UdpConnection conn = GameServer.getConnectionFromPlayer(p);
        if (conn == null) {
            return false;
        }
        String r = reason == null || reason.isEmpty() ? "Kicked by Takaro" : reason;
        GameServer.kick(conn, "You have been kicked from this server.", r);
        conn.forceDisconnect("kick");
        return true;
    }

    /**
     * Mirror of {@code TeleportToCommand.TeleportUserToCoords()}: resolve the
     * player by username, then {@code GameServer.sendTeleport(player, x, y, z)}
     * with raw float coords (the command only floors them for its log line).
     */
    public static boolean teleport(String username, double x, double y, double z) {
        IsoPlayer p = findPlayer(username);
        if (p == null) {
            return false;
        }
        GameServer.sendTeleport(p, (float) x, (float) y, (float) z);
        return true;
    }

    /**
     * Mirror of {@code AddItemCommand.Command()}: validate the item via
     * {@code ScriptManager.instance.FindItem(code)}, add it to the player's
     * inventory with {@code ItemContainer.AddItems(type, count)}, then sync to
     * the client with {@code GameServer.sendAddItemsToContainer}.
     */
    public static String giveItem(String username, String code, int amount) {
        Item item = ScriptManager.instance.FindItem(code);
        if (item == null) {
            return "No such item: " + code;
        }
        IsoPlayer p = findPlayer(username);
        if (p == null) {
            return "No such user: " + username;
        }
        ItemContainer inv = p.getInventory();
        if (inv == null) {
            return "Player has no inventory";
        }
        int count = Math.max(1, amount);
        ArrayList<?> added = inv.AddItems(item.getFullName(), count);
        GameServer.sendAddItemsToContainer(inv, (ArrayList) added);
        return null;
    }

    // --- bans (PZ has no native ban expiry; timed bans live in BanStore) ---

    /** The online player's steamId, 0 if offline/unknown, so BanStore can record it. */
    public static long onlineSteamId(String username) {
        IsoPlayer p = findPlayer(username);
        return p != null ? p.getSteamID() : 0L;
    }

    private static ServerWorldDatabase banDb() {
        ServerWorldDatabase db = ServerWorldDatabase.instance;
        if (db == null) {
            throw new IllegalStateException("The server's ban database is not ready yet");
        }
        return db;
    }

    private static boolean isBannedRole(Role role) {
        Role banned = Roles.getDefaultForBanned();
        return role != null && banned != null && role.getId() == banned.getId();
    }

    /**
     * The role the player holds now, by name, so an unban can give it back: PZ's own ban
     * replaces it with the banned role and its unban sets the default user role. Null when the
     * player has no whitelist row or is already banned.
     */
    public static String roleBeforeBan(String username) {
        ServerWorldDatabase db = banDb();
        if (!db.containsUser(username)) {
            return null;
        }
        Role role = db.getUserRoleNameByUsername(username);
        return role == null || isBannedRole(role) ? null : role.getName();
    }

    public static void banUser(String username, String reason, long steamId) {
        ServerWorldDatabase db = banDb();
        try {
            db.banUser(username, true);
            if (steamId != 0L) {
                db.banSteamID(Long.toString(steamId), reason == null ? "" : reason, true);
            }
        } catch (Exception e) {
            throw new IllegalStateException("ban DB write failed: " + e.getMessage(), e);
        }
    }

    /**
     * Lifts the ban. Only a player who holds the banned role gets a new role: {@code roleBefore}
     * when it still exists, else the game's default user role. Anyone else keeps their role.
     */
    public static void unbanUser(String username, String steamId, String roleBefore) {
        ServerWorldDatabase db = banDb();
        try {
            if (db.containsUser(username) && isBannedRole(db.getUserRoleNameByUsername(username))) {
                Role restore = roleBefore == null ? null : Roles.getRole(roleBefore);
                if (restore != null && !isBannedRole(restore)) {
                    db.setRole(username, restore);
                } else {
                    if (roleBefore != null) {
                        AgentLog.log("WARN unban: role " + roleBefore + " of " + username
                                + " no longer exists; the default user role is used");
                    }
                    db.banUser(username, false);
                }
            }
            if (steamId != null && !steamId.isEmpty() && !"0".equals(steamId)) {
                db.banSteamID(steamId, "", false);
            }
        } catch (Exception e) {
            throw new IllegalStateException("unban DB write failed: " + e.getMessage(), e);
        }
    }

    /** Banned steamId rows straight from the DB (bannedid table). */
    @SuppressWarnings("unchecked")
    public static List<BanEntry> bannedSteamIdRows() {
        List<BanEntry> out = new ArrayList<>();
        ServerWorldDatabase db = banDb();
        try {
            ArrayList<DBBannedSteamID> rows = db.getBannedSteamIDs();
            if (rows != null) {
                for (DBBannedSteamID row : rows) {
                    if (row != null) {
                        out.add(new BanEntry(row.getSteamID(), row.getSteamID(), row.getReason(), null, row.getSteamID()));
                    }
                }
            }
        } catch (Exception e) {
            // A short list would make Takaro forget bans: answer an error instead.
            throw new IllegalStateException("Could not read the banned Steam IDs: " + e.getMessage(), e);
        }
        return out;
    }

    /**
     * Banned usernames from the {@code whitelist} table, read through the
     * package-private {@code ServerWorldDatabase.conn} field. Best-effort: PZ has
     * no dedicated banned column, so we look for the banned-role marker and fall
     * back to an empty list if the schema differs.
     */
    public static List<String> bannedUsernamesViaConn() {
        List<String> out = new ArrayList<>();
        ServerWorldDatabase db = banDb();
        try {
            Field f = ServerWorldDatabase.class.getDeclaredField("conn");
            f.setAccessible(true);
            Connection conn = (Connection) f.get(db);
            if (conn == null) {
                return out;
            }
            // B42 has no whitelist.banned column — a ban sets the row's role to the
            // default "banned" role. Detect the schema and query accordingly so this
            // works on both B41 (banned column) and B42 (role id).
            java.util.Set<String> cols = new java.util.HashSet<>();
            try (Statement st = conn.createStatement();
                 ResultSet rs = st.executeQuery("PRAGMA table_info(whitelist)")) {
                while (rs.next()) {
                    cols.add(rs.getString("name").toLowerCase());
                }
            }
            String sql = null;
            if (cols.contains("banned")) {
                sql = "SELECT username FROM whitelist WHERE banned = 1";
            } else if (cols.contains("role")) {
                int bannedRoleId = Roles.getDefaultForBanned().getId();
                sql = "SELECT username FROM whitelist WHERE role = " + bannedRoleId;
            }
            if (sql != null) {
                try (Statement st = conn.createStatement();
                     ResultSet rs = st.executeQuery(sql)) {
                    while (rs.next()) {
                        out.add(rs.getString(1));
                    }
                }
            }
        } catch (java.sql.SQLException e) {
            // A short list would make Takaro forget bans: answer an error instead.
            throw new IllegalStateException("Could not read the banned usernames: " + e.getMessage(), e);
        } catch (ReflectiveOperationException | RuntimeException t) {
            // An unexpected game build without the conn field: BanStore remains the
            // authoritative record of Takaro-issued bans; steam/IP bans come from the DB API.
            AgentLog.log("bannedUsernamesViaConn: unavailable (" + t.getClass().getSimpleName() + ")");
        }
        return out;
    }

    // --- M2: shutdown ---

    /** Graceful server shutdown — mirrors the {@code QuitCommand} path via {@code GameServer.rcon}. */
    public static void shutdown() {
        GameServer.rcon("quit");
    }

    // --- M2: item catalogue ---

    private static volatile java.util.Map<String, String> itemNames = java.util.Map.of();

    /**
     * Reads the item names a client shows: {@code Translate/<lang>/ItemName.json} of the game
     * and then of the enabled mods, per language. A dedicated server loads its translations
     * before its mods, so {@code Translator} never holds the mods' names. Uses the game's own
     * loader, into a map of our own. Reads files: call it once, at start.
     */
    public static void loadItemNames() {
        java.util.Map<String, String> names = new java.util.HashMap<>();
        try {
            java.lang.reflect.Method fromFile = Translator.class.getDeclaredMethod("tryFillMapFromFile",
                    String.class, String.class, java.util.Map.class, zombie.core.Language.class,
                    java.util.function.Function.class);
            java.lang.reflect.Method fromMods = Translator.class.getDeclaredMethod("tryFillMapFromMods",
                    String.class, java.util.Map.class, zombie.core.Language.class);
            fromFile.setAccessible(true);
            fromMods.setAccessible(true);
            String gameDir = ZomboidFileSystem.instance.base.canonicalFile.getPath();
            Translator.forLanguageStack(language -> {
                try {
                    fromFile.invoke(null, gameDir, "ItemName", names, language,
                            java.util.function.Function.<String>identity());
                    fromMods.invoke(null, "ItemName", names, language);
                } catch (ReflectiveOperationException e) {
                    AgentLog.error("some item names are unavailable", e);
                }
            });
        } catch (Throwable t) {
            AgentLog.error("item names from mods are unavailable", t);
        }
        itemNames = names;
        AgentLog.log("Item names: " + names.size() + " translated");
    }

    private static String itemName(Item item) {
        return Catalog.itemName(item.getFullName(), item.getDisplayName(), itemNames);
    }

    /** Raw rows from {@code ScriptManager.instance.getAllItems()} for {@link Catalog#buildItems}. */
    @SuppressWarnings("unchecked")
    public static List<Catalog.ItemRow> itemRows() {
        List<Catalog.ItemRow> rows = new ArrayList<>();
        ScriptManager sm = ScriptManager.instance;
        if (sm == null) {
            return rows;
        }
        ArrayList<Item> items = sm.getAllItems();
        if (items == null) {
            return rows;
        }
        for (Item it : items) {
            if (it == null) {
                continue;
            }
            rows.add(new Catalog.ItemRow(it.getFullName(), itemName(it), it.getDisplayCategory(), it.getIcon(),
                    it.isHidden()));
        }
        return rows;
    }

    public static List<GameItem> listItems() {
        return listItems(icon -> null);
    }

    public static List<GameItem> listItems(java.util.function.Function<String, String> iconHash) {
        return Catalog.buildItems(itemRows(), iconHash);
    }

    /**
     * Where each item's art lives on disk, by icon name. The game's own file map decides, so
     * a mod's art wins over vanilla and a later mod's over an earlier one, as in the client.
     */
    public static java.util.Map<String, String> itemIconFiles() {
        java.util.Map<String, String> files = new java.util.HashMap<>();
        java.util.Map<String, String> active = ZomboidFileSystem.instance.activeFileMap;
        for (Catalog.ItemRow row : itemRows()) {
            String icon = row.icon();
            if (icon == null || icon.isEmpty()) {
                continue;
            }
            String file = active.get(("media/textures/Item_" + icon + ".png").toLowerCase(java.util.Locale.ROOT));
            if (file != null) {
                files.put(icon, file);
            }
        }
        return files;
    }

    // --- M2: player inventory ---

    @SuppressWarnings("unchecked")
    public static List<io.takaro.zomboid.core.model.InventoryItem> getPlayerInventory(String username) {
        IsoPlayer p = findPlayer(username);
        if (p == null) {
            return null;
        }
        ItemContainer inv = p.getInventory();
        List<Catalog.InvRow> rows = new ArrayList<>();
        if (inv != null) {
            ArrayList<InventoryItem> items = inv.getItems();
            if (items != null) {
                for (InventoryItem it : items) {
                    if (it == null) {
                        continue;
                    }
                    Item script = it.getScriptItem();
                    // An item can carry its own name (a labelled bag, a titled magazine).
                    String name = script == null || !script.getDisplayName().equals(it.getDisplayName())
                            ? it.getDisplayName() : itemName(script);
                    rows.add(new Catalog.InvRow(it.getFullType(), name,
                            it.getCondition(), it.getConditionMax(), script != null && script.isHidden()));
                }
            }
        }
        return Catalog.groupInventory(rows);
    }

    // --- M2: entities (static Zombie + entity templates + vehicle scripts) ---

    public static List<GameEntity> listEntities() {
        List<GameEntity> out = new ArrayList<>();
        out.add(new GameEntity("Zombie", "Zombie", "The Project Zomboid infected", "hostile"));
        ScriptManager sm = ScriptManager.instance;
        if (sm == null) {
            return out;
        }
        ArrayList<?> templates = sm.getAllGameEntityTemplates();
        if (templates != null) {
            for (Object obj : templates) {
                if (obj instanceof GameEntityTemplate g) {
                    String code = g.name; // GameEntityTemplate exposes a public `name` field
                    if (code == null || code.isEmpty()) {
                        continue;
                    }
                    out.add(new GameEntity(code, code, "Game entity template", "neutral"));
                }
            }
        }
        ArrayList<?> vehicles = sm.getAllVehicleScripts();
        if (vehicles != null) {
            for (Object obj : vehicles) {
                if (obj instanceof VehicleScript v) {
                    String code = v.getFullName();
                    if (code == null || code.isEmpty()) {
                        code = v.getName();
                    }
                    if (code == null || code.isEmpty()) {
                        continue;
                    }
                    String name = Catalog.vehicleDisplayName(v.getName(), v.getCarModelName(),
                            (key, arg) -> arg == null ? Translator.getTextOrNull(key)
                                    : Translator.getTextOrNull(key, arg));
                    out.add(new GameEntity(code, name != null ? name : code, "Vehicle", "neutral"));
                }
            }
        }
        return out;
    }

    // --- M2: locations (safehouses) ---

    /**
     * Safehouses, read from the package-private static {@code SafeHouse.safehouseList}
     * (PZ exposes no public full-list accessor — only per-owner / per-square
     * lookups). An empty world has no safehouses, so this is normally {@code []}.
     */
    @SuppressWarnings("unchecked")
    public static List<GameLocation> listLocations() {
        List<GameLocation> out = new ArrayList<>();
        try {
            Field f = SafeHouse.class.getDeclaredField("safehouseList");
            f.setAccessible(true);
            Object raw = f.get(null);
            if (raw instanceof ArrayList<?> list) {
                for (Object o : list) {
                    if (o instanceof SafeHouse sh) {
                        int x = sh.getX();
                        int y = sh.getY();
                        int w = sh.getW();
                        int h = sh.getH();
                        String title = sh.getTitle();
                        String owner = sh.getOwner();
                        String name = title != null && !title.isEmpty() ? title
                                : (owner != null && !owner.isEmpty() ? owner + "'s safehouse" : "Safehouse");
                        // centre of the claimed rectangle
                        double cx = x + w / 2.0;
                        double cy = y + h / 2.0;
                        out.add(new GameLocation(name, name, cx, cy, 0.0, null, null,
                                (double) w, (double) h, 0.0));
                    }
                }
            }
        } catch (Throwable t) {
            AgentLog.log("listLocations: safehouse list unavailable (" + t.getClass().getSimpleName() + ")");
        }
        return out;
    }

    // --- M2: entity-killed weapon decode ---

    /** {@code weapon.getFullType()} for the entity-killed event; "" when no weapon. */
    public static String weaponFullType(Object weapon) {
        return weaponFromKill(weapon, null);
    }

    /**
     * Resolve the weapon used in a zombie kill. On a dedicated server the
     * {@code weapon} arg passed to {@code IsoZombie.onKilled} is usually null
     * (the hit is computed client-side), so fall back to the killer's in-hand
     * weapon: {@code getUseHandWeapon()} then {@code getPrimaryHandItem()}.
     */
    public static String weaponFromKill(Object weapon, Object killer) {
        if (weapon instanceof HandWeapon hw) {
            String t = hw.getFullType();
            if (t != null && !t.isEmpty()) {
                return t;
            }
        }
        if (killer instanceof IsoGameCharacter c) {
            HandWeapon used = c.getUseHandWeapon();
            if (used != null) {
                String t = used.getFullType();
                if (t != null && !t.isEmpty()) {
                    return t;
                }
            }
            InventoryItem prim = c.getPrimaryHandItem();
            if (prim != null) {
                String t = prim.getFullType();
                if (t != null && !t.isEmpty()) {
                    return t;
                }
            }
        }
        return "";
    }

    // --- M2: log event plumbing ---

    /** Register a text-only server report callback on the EventManager (for the {@code log} event). */
    public static boolean registerLogCallback(Object controller) {
        EventManager em = EventManager.instance();
        if (em == null) {
            return false;
        }
        em.registerCallback((IEventController) controller);
        return true;
    }

    /** Lazily-resolved {@code user} logger, cached, for filtering {@code ZLogger.write}. */
    private static volatile ZLogger userLogger;
    private static volatile boolean userLoggerResolved;

    public static boolean isUserLogger(Object zlogger) {
        if (!(zlogger instanceof ZLogger)) {
            return false;
        }
        ZLogger target = userLogger;
        if (!userLoggerResolved) {
            try {
                target = LoggerManager.getLogger("user");
            } catch (Throwable t) {
                target = null;
            }
            userLogger = target;
            userLoggerResolved = true;
        }
        return target != null && zlogger == target;
    }

    // --- chat message decode (safe to read off the main thread) ---

    public static boolean chatIsServerAuthor(Object chatMessage) {
        return ((ChatMessage) chatMessage).isServerAuthor();
    }

    public static boolean chatIsFromDiscord(Object chatMessage) {
        try {
            return ((ChatMessage) chatMessage).isFromDiscord();
        } catch (Throwable t) {
            return false;
        }
    }

    public static String chatAuthor(Object chatMessage) {
        return ((ChatMessage) chatMessage).getAuthor();
    }

    public static String chatText(Object chatMessage) {
        return ((ChatMessage) chatMessage).getText();
    }

    public static String chatChannel(Object chatMessage) {
        try {
            ChatMessage m = (ChatMessage) chatMessage;
            if (m.getChat() != null && m.getChat().getType() != null) {
                return mapChatChannel(m.getChat().getType().name());
            }
        } catch (Throwable t) {
            // fall through
        }
        return "global";
    }

    /**
     * Map a Project Zomboid {@code ChatType} (say, general, shout, radio, server,
     * admin, faction, safehouse, whisper, notDefined) onto the channel enum Takaro
     * accepts for chat-message events (global | team | friends | whisper). PZ has
     * more channels than Takaro, so proximity/broadcast channels collapse to
     * global, group channels to team, and whisper stays whisper.
     */
    static String mapChatChannel(String pzType) {
        if (pzType == null) {
            return "global";
        }
        switch (pzType.toLowerCase()) {
            case "whisper":
                return "whisper";
            case "faction":
            case "safehouse":
                return "team";
            case "say":
            case "general":
            case "shout":
            case "radio":
            case "server":
            case "admin":
            case "notdefined":
            default:
                return "global";
        }
    }

    // --- death decode ---

    public static boolean isIsoPlayer(Object o) {
        return o instanceof IsoPlayer;
    }

    public static String playerUsername(Object isoPlayer) {
        return ((IsoPlayer) isoPlayer).getUsername();
    }

    public static String playerDisplayName(Object isoPlayer) {
        IsoPlayer p = (IsoPlayer) isoPlayer;
        String name = p.getDisplayName();
        return name == null || name.isEmpty() ? p.getUsername() : name;
    }

    public static double[] playerPos(Object isoPlayer) {
        IsoPlayer p = (IsoPlayer) isoPlayer;
        return new double[] {p.getX(), p.getY(), p.getZ()};
    }
}
