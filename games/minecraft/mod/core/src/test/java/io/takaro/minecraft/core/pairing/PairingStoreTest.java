package io.takaro.minecraft.core.pairing;

import org.junit.jupiter.api.Assumptions;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.api.io.TempDir;

import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.attribute.PosixFilePermissions;
import java.util.regex.Pattern;
import java.util.stream.Stream;

import static org.junit.jupiter.api.Assertions.*;

class PairingStoreTest {

    private static final Pattern SECRET = Pattern.compile("^[A-Za-z0-9_-]{43,128}$");

    @TempDir
    Path dir;

    private Path file() {
        return dir.resolve(PairingStore.FILE_NAME);
    }

    private boolean posix() {
        return file().getFileSystem().supportedFileAttributeViews().contains("posix");
    }

    @Test
    void aNewStoreHasNoFileUntilTheSecretIsMade() throws Exception {
        PairingStore store = new PairingStore(file());
        assertEquals(PairingStore.State.ABSENT, store.load());
        assertFalse(Files.exists(file()));
        store.ensureSecret();
        assertEquals(PairingStore.State.SECRET_ONLY, store.state());
        assertTrue(Files.exists(file()));
    }

    @Test
    void theSecretIsMadeOnceHasTheRightShapeAndSurvivesAReload() throws Exception {
        PairingStore first = new PairingStore(file());
        first.load();
        first.ensureSecret();
        String secret = first.secret();
        assertEquals(43, secret.length());
        assertTrue(SECRET.matcher(secret).matches(), secret);

        first.ensureSecret();
        assertEquals(secret, first.secret(), "never regenerated while a file exists");

        PairingStore second = new PairingStore(file());
        assertEquals(PairingStore.State.SECRET_ONLY, second.load());
        assertEquals(secret, second.secret());
        second.ensureSecret();
        assertEquals(secret, second.secret());
    }

    @Test
    void theFileIsReadableByItsOwnerOnly() throws Exception {
        Assumptions.assumeTrue(posix());
        PairingStore store = new PairingStore(file());
        store.load();
        store.ensureSecret();
        assertEquals("rw-------", PosixFilePermissions.toString(Files.getPosixFilePermissions(file())));
        store.savePaired("token", "Domain");
        assertEquals("rw-------", PosixFilePermissions.toString(Files.getPosixFilePermissions(file())));
    }

    @Test
    void widerPermissionsAreTightenedOnLoad() throws Exception {
        Assumptions.assumeTrue(posix());
        PairingStore store = new PairingStore(file());
        store.load();
        store.ensureSecret();
        Files.setPosixFilePermissions(file(), PosixFilePermissions.fromString("rw-r--r--"));
        new PairingStore(file()).load();
        assertEquals("rw-------", PosixFilePermissions.toString(Files.getPosixFilePermissions(file())));
    }

    @Test
    void savedPairingIsPairedAfterAReload() throws Exception {
        PairingStore store = new PairingStore(file());
        store.load();
        store.ensureSecret();
        store.savePaired("identity-1", "My Community");
        assertTrue(store.isPaired());

        PairingStore reloaded = new PairingStore(file());
        assertEquals(PairingStore.State.PAIRED, reloaded.load());
        assertEquals("My Community", reloaded.domainName());
        assertEquals(store.secret(), reloaded.secret());
    }

    @Test
    void forgettingAPairingKeepsTheSecret() throws Exception {
        PairingStore store = new PairingStore(file());
        store.load();
        store.ensureSecret();
        String secret = store.secret();
        store.savePaired("identity-1", "My Community");
        store.forgetPairing();

        PairingStore reloaded = new PairingStore(file());
        assertEquals(PairingStore.State.SECRET_ONLY, reloaded.load());
        assertEquals(secret, reloaded.secret());
        assertNull(reloaded.domainName());
    }

    @Test
    void aFileThatDoesNotReadIsNeverReplaced() throws Exception {
        String[] broken = {"not json", "[]", "{\"serverSecret\":\"short\"}", "{}", "{\"serverSecret\":5}"};
        for (String content : broken) {
            Files.writeString(file(), content, StandardCharsets.UTF_8);
            byte[] before = Files.readAllBytes(file());
            PairingStore store = new PairingStore(file());
            assertEquals(PairingStore.State.UNREADABLE, store.load(), content);
            assertNotNull(store.problem());
            assertThrows(IllegalStateException.class, store::ensureSecret);
            assertArrayEquals(before, Files.readAllBytes(file()), content);
        }
    }

    @Test
    void aFileThatCannotBeOpenedIsUnreadable() throws Exception {
        Assumptions.assumeTrue(posix());
        Assumptions.assumeFalse("root".equals(System.getProperty("user.name")));
        PairingStore store = new PairingStore(file());
        store.load();
        store.ensureSecret();
        Files.setPosixFilePermissions(file(), PosixFilePermissions.fromString("---------"));
        try {
            PairingStore blocked = new PairingStore(file());
            assertEquals(PairingStore.State.UNREADABLE, blocked.load());
            assertEquals("permission denied", blocked.problem());
        } finally {
            Files.setPosixFilePermissions(file(), PosixFilePermissions.fromString("rw-------"));
        }
    }

    @Test
    void noTemporaryFileIsLeftBehind() throws Exception {
        PairingStore store = new PairingStore(file());
        store.load();
        store.ensureSecret();
        store.savePaired("identity-1", "My Community");
        store.forgetPairing();
        try (Stream<Path> files = Files.list(dir)) {
            assertEquals(1, files.count());
        }
    }

    @Test
    void aSecretThatCannotBeStoredIsNotKept() throws Exception {
        Path blocker = dir.resolve("a-file");
        Files.writeString(blocker, "x");
        PairingStore store = new PairingStore(blocker.resolve(PairingStore.FILE_NAME));
        assertThrows(java.io.IOException.class, store::ensureSecret);
        assertEquals(PairingStore.State.ABSENT, store.state());
        assertNull(store.secret());
    }
}
