package io.takaro.minecraft.core.pairing;

import com.google.gson.Gson;
import com.google.gson.GsonBuilder;
import com.google.gson.JsonObject;
import com.google.gson.JsonParseException;
import com.google.gson.JsonParser;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.AccessDeniedException;
import java.nio.file.Files;
import java.nio.file.NoSuchFileException;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.nio.file.attribute.PosixFilePermission;
import java.nio.file.attribute.PosixFilePermissions;
import java.security.SecureRandom;
import java.util.Base64;
import java.util.Set;
import java.util.function.Supplier;
import java.util.regex.Pattern;

/**
 * The file that identifies this server to Takaro: a secret the connector makes once, and after
 * pairing the identity token and Domain name Takaro answered with. Deleting the file makes this a
 * new server. A file that cannot be read is never overwritten: that would make a new server of
 * one that may already be paired.
 */
public final class PairingStore {
    public static final String FILE_NAME = "takaro-pairing.json";

    public enum State { ABSENT, SECRET_ONLY, PAIRED, UNREADABLE }

    private static final Pattern SECRET_PATTERN = Pattern.compile("^[A-Za-z0-9_-]{43,128}$");
    private static final String NOTE = "Takaro connector: this file identifies this server to Takaro. "
            + "Keep it private. Do not copy it to another server. Delete it to connect this server as a new one.";
    private static final Set<PosixFilePermission> OWNER_ONLY =
            PosixFilePermissions.fromString("rw-------");
    private static final Gson GSON = new GsonBuilder().setPrettyPrinting().create();

    private final Path path;
    private final Supplier<String> secretGenerator;

    private State state = State.ABSENT;
    private String secret;
    private String identityToken;
    private String domainName;
    private String problem;

    public PairingStore(Path path) {
        this(path, PairingStore::newSecret);
    }

    PairingStore(Path path, Supplier<String> secretGenerator) {
        this.path = path.toAbsolutePath().normalize();
        this.secretGenerator = secretGenerator;
    }

    /** The pairing file that belongs next to a config file. */
    public static Path besideConfig(Path configPath) {
        return configPath.resolveSibling(FILE_NAME);
    }

    static String newSecret() {
        byte[] bytes = new byte[32];
        new SecureRandom().nextBytes(bytes);
        return Base64.getUrlEncoder().withoutPadding().encodeToString(bytes);
    }

    public Path path() {
        return path;
    }

    public synchronized State state() {
        return state;
    }

    public synchronized boolean isPaired() {
        return state == State.PAIRED;
    }

    /** Why the file could not be read, when {@link #state()} is UNREADABLE. */
    public synchronized String problem() {
        return problem;
    }

    public synchronized String secret() {
        return secret;
    }

    public synchronized String domainName() {
        return domainName;
    }

    /** Reads the file again. A file that is missing is a server that was never paired. */
    public synchronized State load() {
        String text;
        try {
            text = Files.readString(path, StandardCharsets.UTF_8);
        } catch (NoSuchFileException e) {
            return reset(State.ABSENT, null);
        } catch (AccessDeniedException e) {
            return reset(State.UNREADABLE, "permission denied");
        } catch (IOException e) {
            return reset(State.UNREADABLE, e.getClass().getSimpleName());
        }
        try {
            JsonObject json = JsonParser.parseString(text).getAsJsonObject();
            String storedSecret = string(json, "serverSecret");
            if (storedSecret == null || !SECRET_PATTERN.matcher(storedSecret).matches()) {
                return reset(State.UNREADABLE, "serverSecret is missing or not valid");
            }
            secret = storedSecret;
            identityToken = string(json, "identityToken");
            domainName = string(json, "domainName");
            problem = null;
            state = identityToken == null || identityToken.isEmpty() ? State.SECRET_ONLY : State.PAIRED;
        } catch (JsonParseException | IllegalStateException e) {
            return reset(State.UNREADABLE, "not valid JSON");
        }
        tightenPermissions();
        return state;
    }

    /** Makes the secret when there is no file yet. Throws when the file cannot be written. */
    public synchronized void ensureSecret() throws IOException {
        if (state == State.UNREADABLE) {
            throw new IllegalStateException("The pairing file is unreadable and must not be replaced");
        }
        if (state == State.ABSENT) {
            secret = secretGenerator.get();
            state = State.SECRET_ONLY;
            try {
                write();
            } catch (IOException e) {
                // A secret that is not stored would be lost at the next restart.
                reset(State.ABSENT, null);
                throw e;
            }
        }
    }

    /** Remembers the pairing. It stays remembered in memory even when the file cannot be written. */
    public synchronized void savePaired(String identityToken, String domainName) throws IOException {
        if (state == State.UNREADABLE || state == State.ABSENT) {
            throw new IllegalStateException("There is no secret to pair");
        }
        this.identityToken = identityToken;
        this.domainName = domainName;
        state = State.PAIRED;
        write();
    }

    /** Takaro no longer knows this server as paired; the secret stays. */
    public synchronized void forgetPairing() throws IOException {
        if (state != State.PAIRED) return;
        identityToken = null;
        domainName = null;
        state = State.SECRET_ONLY;
        write();
    }

    private State reset(State next, String why) {
        state = next;
        problem = why;
        secret = null;
        identityToken = null;
        domainName = null;
        return next;
    }

    private static String string(JsonObject json, String key) {
        return json.has(key) && json.get(key).isJsonPrimitive() ? json.get(key).getAsString() : null;
    }

    private boolean isPosix() {
        return path.getFileSystem().supportedFileAttributeViews().contains("posix");
    }

    private void tightenPermissions() {
        if (!isPosix()) return;
        try {
            if (!OWNER_ONLY.containsAll(Files.getPosixFilePermissions(path))) {
                Files.setPosixFilePermissions(path, OWNER_ONLY);
            }
        } catch (IOException | UnsupportedOperationException e) {
            // Best effort: the file is still read, and the next write replaces it with 0600.
        }
    }

    /** Replace the file in one step, created readable by its owner only, so a crash never leaves half a file. */
    private void write() throws IOException {
        JsonObject json = new JsonObject();
        json.addProperty("_note", NOTE);
        json.addProperty("serverSecret", secret);
        if (state == State.PAIRED) {
            json.addProperty("identityToken", identityToken);
            json.addProperty("domainName", domainName);
        }
        Path parent = path.getParent();
        if (parent != null) Files.createDirectories(parent);
        Path tmp = path.resolveSibling(path.getFileName() + ".tmp");
        try {
            Files.deleteIfExists(tmp);
            if (isPosix()) {
                Files.createFile(tmp, PosixFilePermissions.asFileAttribute(OWNER_ONLY));
            }
            Files.writeString(tmp, GSON.toJson(json) + "\n", StandardCharsets.UTF_8);
            try {
                Files.move(tmp, path, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE);
            } catch (IOException atomicFailed) {
                Files.move(tmp, path, StandardCopyOption.REPLACE_EXISTING);
            }
        } finally {
            Files.deleteIfExists(tmp);
        }
    }
}
