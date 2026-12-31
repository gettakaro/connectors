package io.takaro.zomboid.agent;

import com.google.gson.Gson;
import com.google.gson.GsonBuilder;
import com.google.gson.reflect.TypeToken;

import java.io.IOException;
import java.lang.reflect.Type;
import java.nio.charset.StandardCharsets;
import java.nio.file.AtomicMoveNotSupportedException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.nio.file.StandardOpenOption;
import java.time.Instant;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * Persistent record of Takaro-issued bans, including timed-ban expiry times that
 * Project Zomboid's own ban tables cannot express, and the role a player held before the ban.
 *
 * <p>Stored as JSON in {@code bans.json} in the connector folder ({@link TakaroPaths}). Accessed on
 * the main thread (ban/unban actions and the reconciler's expiry sweep), but
 * guarded with {@code synchronized} so nothing can corrupt it.
 *
 * <p>A ban or unban is on disk or it did not happen: a failed save undoes the change and throws.
 * A file that cannot be read is copied aside and never overwritten; until it reads again (fixed
 * or removed by the operator) every change and every listing throws, so Takaro never sees a
 * short ban list.
 */
public final class BanStore {

    /** One banned player. {@code expiresAt} is an ISO-8601 instant, or null for a permanent ban. */
    public static final class Ban {
        public String gameId;    // username
        public String steamId;   // may be null for an offline ban
        public String name;
        public String reason;
        public String expiresAt; // ISO-8601, or null
        public String role;      // the player's role before the ban; null = the game's default

        Ban() {
        }

        Ban(String gameId, String steamId, String name, String reason, String expiresAt, String role) {
            this.gameId = gameId;
            this.steamId = steamId;
            this.name = name;
            this.reason = reason;
            this.expiresAt = expiresAt;
            this.role = role;
        }
    }

    private static final Gson GSON = new GsonBuilder().setPrettyPrinting().create();
    private static final Type LIST_TYPE = new TypeToken<List<Ban>>() {}.getType();

    private final Path file;
    private final Map<String, Ban> bans = new LinkedHashMap<>();
    private String problem;
    private String copiedContent;

    public BanStore() {
        this(TakaroPaths.bansFile());
    }

    public BanStore(Path file) {
        this.file = file;
        load();
    }

    private synchronized void load() {
        String json;
        try {
            if (!Files.exists(file)) {
                bans.clear();
                problem = null;
                return;
            }
            json = Files.readString(file, StandardCharsets.UTF_8);
        } catch (Exception e) {
            if (problem == null) {
                AgentLog.error("banstore: cannot read " + file + "; no ban is saved until it can", e);
            }
            problem = "cannot read " + file.getFileName() + ": " + e.getMessage();
            return;
        }
        try {
            Map<String, Ban> loaded = parse(json);
            bans.clear();
            bans.putAll(loaded);
            if (problem != null) {
                AgentLog.log("banstore: " + file + " is readable again");
            }
            problem = null;
            AgentLog.log("banstore: loaded " + bans.size() + " ban(s) from " + file);
        } catch (Exception e) {
            boolean firstTime = problem == null;
            problem = file.getFileName() + " is not valid ban data (" + e.getMessage() + ")";
            if (json.equals(copiedContent)) {
                return;
            }
            if (alreadyCopied(json)) {
                if (firstTime) {
                    AgentLog.log("WARN banstore: " + file + " cannot be read (a copy is already kept beside it)."
                            + " Bans cannot be changed or listed until it is fixed (or removed).");
                }
            } else {
                Path copy = file.resolveSibling(file.getFileName() + ".unreadable-" + System.currentTimeMillis());
                try {
                    Files.writeString(copy, json, StandardCharsets.UTF_8, StandardOpenOption.CREATE_NEW);
                    copiedContent = json;
                    AgentLog.log("WARN banstore: " + file + " cannot be read; copied it to " + copy
                            + ". Bans cannot be changed or listed until " + file.getFileName()
                            + " is fixed (or removed).");
                } catch (Exception copyError) {
                    AgentLog.error("banstore: could not copy the unreadable " + file + " aside", copyError);
                }
            }
        }
    }

    /** True when an earlier start (or the launcher JVM) already copied this exact content aside. */
    private boolean alreadyCopied(String json) {
        Path dir = file.toAbsolutePath().getParent();
        String prefix = file.getFileName() + ".unreadable-";
        try (var siblings = Files.list(dir)) {
            for (Path p : (Iterable<Path>) siblings::iterator) {
                if (p.getFileName().toString().startsWith(prefix)
                        && json.equals(Files.readString(p, StandardCharsets.UTF_8))) {
                    copiedContent = json;
                    return true;
                }
            }
        } catch (Exception e) {
            // cannot tell: make another copy
        }
        return false;
    }

    private static Map<String, Ban> parse(String json) {
        Map<String, Ban> out = new LinkedHashMap<>();
        if (json.isBlank()) {
            throw new IllegalStateException("the file is empty");
        }
        List<Ban> loaded = GSON.fromJson(json, LIST_TYPE);
        if (loaded == null) {
            throw new IllegalStateException("no ban list in the file");
        }
        for (Ban b : loaded) {
            if (b == null || b.gameId == null) {
                throw new IllegalStateException("an entry has no gameId");
            }
            out.put(b.gameId, b);
        }
        return out;
    }

    /** Throws while the file cannot be read; tries reading it again first. */
    public synchronized void requireUsable() {
        if (problem != null) {
            load();
        }
        if (problem != null) {
            throw new IllegalStateException("The stored Takaro bans cannot be read: " + problem);
        }
    }

    private void save() throws IOException {
        Path parent = file.getParent();
        if (parent != null) {
            Files.createDirectories(parent);
        }
        Path tmp = file.resolveSibling(file.getFileName() + ".tmp");
        Files.writeString(tmp, GSON.toJson(new ArrayList<>(bans.values()), LIST_TYPE), StandardCharsets.UTF_8);
        try {
            Files.move(tmp, file, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE);
        } catch (AtomicMoveNotSupportedException e) {
            Files.move(tmp, file, StandardCopyOption.REPLACE_EXISTING);
        }
    }

    /** Sets (or, with {@code ban} null, removes) one entry and saves; on a failed save undoes it and throws. */
    private Ban change(String gameId, Ban ban) {
        requireUsable();
        Ban previous = ban == null ? bans.remove(gameId) : bans.put(gameId, ban);
        try {
            save();
        } catch (Exception e) {
            if (previous == null) {
                bans.remove(gameId);
            } else {
                bans.put(gameId, previous);
            }
            AgentLog.error("banstore: failed to save " + file, e);
            throw new IllegalStateException("Could not save the Takaro bans to " + file.getFileName()
                    + ": " + e.getMessage(), e);
        }
        return previous;
    }

    public synchronized void put(String gameId, String steamId, String name, String reason, String expiresAt,
                                 String role) {
        change(gameId, new Ban(gameId, steamId, name, reason, expiresAt, role));
    }

    /** Puts back an entry exactly as it was (undoing a change whose game step failed). */
    public synchronized void restore(Ban ban) {
        change(ban.gameId, ban);
    }

    public synchronized Ban remove(String gameId) {
        requireUsable();
        if (!bans.containsKey(gameId)) {
            return null;
        }
        return change(gameId, null);
    }

    public synchronized Ban get(String gameId) {
        return bans.get(gameId);
    }

    public synchronized List<Ban> list() {
        requireUsable();
        return new ArrayList<>(bans.values());
    }

    /** Bans whose {@code expiresAt} is at or before {@code now}. */
    public synchronized List<Ban> expired(Instant now) {
        List<Ban> out = new ArrayList<>();
        if (problem != null) {
            return out;
        }
        for (Ban b : bans.values()) {
            if (b.expiresAt == null || b.expiresAt.isEmpty()) {
                continue;
            }
            try {
                if (!Instant.parse(b.expiresAt).isAfter(now)) {
                    out.add(b);
                }
            } catch (Exception e) {
                // unparseable expiry — leave it as a permanent ban
            }
        }
        return out;
    }
}
