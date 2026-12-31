package io.takaro.zomboid.agent;

import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.time.Instant;
import java.time.temporal.ChronoUnit;
import java.util.List;

import static org.junit.jupiter.api.Assertions.*;

class BanStoreTest {

    @Test
    void putListRemoveRoundTrips(@TempDir Path dir) {
        Path file = dir.resolve("bans.json");
        BanStore store = new BanStore(file);
        store.put("alice", "7656119", "Alice", "griefing", "2099-01-01T00:00:00Z", null);

        List<BanStore.Ban> bans = store.list();
        assertEquals(1, bans.size());
        assertEquals("alice", bans.get(0).gameId);
        assertEquals("7656119", bans.get(0).steamId);

        assertNotNull(store.remove("alice"));
        assertTrue(store.list().isEmpty());
    }

    @Test
    void persistsAcrossReload(@TempDir Path dir) {
        Path file = dir.resolve("bans.json");
        new BanStore(file).put("bob", null, "Bob", "cheating", null, null);

        BanStore reloaded = new BanStore(file);
        assertEquals(1, reloaded.list().size());
        assertEquals("bob", reloaded.get("bob").gameId);
        assertNull(reloaded.get("bob").expiresAt);
    }

    @Test
    void expiredReturnsOnlyPastTimedBans(@TempDir Path dir) {
        BanStore store = new BanStore(dir.resolve("bans.json"));
        Instant now = Instant.now();
        store.put("past", null, "Past", "x", now.minus(1, ChronoUnit.MINUTES).toString(), null);
        store.put("future", null, "Future", "x", now.plus(1, ChronoUnit.HOURS).toString(), null);
        store.put("permanent", null, "Perm", "x", null, null);

        List<BanStore.Ban> expired = store.expired(now);
        assertEquals(1, expired.size());
        assertEquals("past", expired.get(0).gameId);
    }

    @Test
    void unparseableExpiryIsTreatedAsPermanent(@TempDir Path dir) {
        BanStore store = new BanStore(dir.resolve("bans.json"));
        store.put("weird", null, "Weird", "x", "not-a-date", null);
        assertTrue(store.expired(Instant.now()).isEmpty());
    }

    @Test
    void keepsThePreviousRole(@TempDir Path dir) {
        Path file = dir.resolve("bans.json");
        new BanStore(file).put("staff", null, "Staff", "x", null, "admin");
        assertEquals("admin", new BanStore(file).get("staff").role);
    }

    @Test
    void unreadableFileIsCopiedAsideAndNeverOverwritten(@TempDir Path dir) throws Exception {
        Path file = dir.resolve("bans.json");
        String broken = "[{\"gameId\":\"alice\",\"expiresAt\":\"2099-01-01T00:00:00Z\"},{";
        Files.writeString(file, broken, StandardCharsets.UTF_8);

        BanStore store = new BanStore(file);

        assertThrows(IllegalStateException.class, () -> store.put("bob", null, "Bob", "x", null, null));
        assertThrows(IllegalStateException.class, store::list);
        assertThrows(IllegalStateException.class, () -> store.remove("alice"));
        assertEquals(broken, Files.readString(file, StandardCharsets.UTF_8));
        try (var files = Files.list(dir)) {
            List<Path> copies = files.filter(p -> p.getFileName().toString().startsWith("bans.json.unreadable-"))
                    .toList();
            assertEquals(1, copies.size());
            assertEquals(broken, Files.readString(copies.get(0), StandardCharsets.UTF_8));
        }

        // Once the operator fixes the file, the store works again with every ban in it.
        Files.writeString(file, "[{\"gameId\":\"alice\",\"expiresAt\":\"2099-01-01T00:00:00Z\"}]",
                StandardCharsets.UTF_8);
        store.put("bob", null, "Bob", "x", null, null);
        assertEquals(2, store.list().size());
    }

    @Test
    void failedSaveThrowsAndUndoesTheChange(@TempDir Path dir) throws Exception {
        Path file = dir.resolve("bans.json");
        BanStore store = new BanStore(file);
        store.put("alice", null, "Alice", "x", null, null);
        // A directory where the temp file goes makes every save fail.
        Files.createDirectory(dir.resolve("bans.json.tmp"));
        Files.writeString(dir.resolve("bans.json.tmp").resolve("x"), "x");

        assertThrows(IllegalStateException.class, () -> store.put("bob", null, "Bob", "x", null, null));
        assertNull(store.get("bob"));
        assertThrows(IllegalStateException.class, () -> store.remove("alice"));
        assertNotNull(store.get("alice"));
    }
}
