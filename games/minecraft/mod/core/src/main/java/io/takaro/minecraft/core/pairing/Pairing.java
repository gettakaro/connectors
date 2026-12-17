package io.takaro.minecraft.core.pairing;

import io.takaro.minecraft.core.GameAdapter;

import java.io.IOException;
import java.util.HashSet;
import java.util.Set;
import java.util.function.BooleanSupplier;
import java.util.function.LongSupplier;

/**
 * Pairing state that outlives a socket, the decisions the connector makes from Takaro's answers,
 * and every console message about pairing.
 */
public final class Pairing {
    /** Returned by {@link #onRefusal} when the connector must not reconnect. */
    public static final long NO_RECONNECT = -1;

    private static final String BANNER_RULE =
            "*************************************************************************";
    private static final String UNDO = "To undo this, open the server list in the Takaro dashboard and choose "
            + "Undo pairing on this server.";

    /** What the client does after a pairing-required answer. */
    public enum Required { PRINTED, QUIET, SWITCHED_TO_TOKEN }

    private final GameAdapter adapter;
    private final PairingStore store;
    private final BooleanSupplier tokenConfigured;
    private final Runnable switchToToken;
    private final LongSupplier uptimeSeconds;
    private final PairingBackoff backoff;
    private final BooleanSupplier debugEnabled;

    private final Set<String> shownRefusals = new HashSet<>();
    private final Set<String> shownProblems = new HashSet<>();
    private String lastCode;
    private String lastIgnoredToken;
    private boolean windowClosed;
    private boolean refusedForGood;
    private boolean connectedShown;
    private boolean unreachableShown;
    private boolean blocked;

    public Pairing(GameAdapter adapter, PairingStore store, BooleanSupplier tokenConfigured,
                   Runnable switchToToken, LongSupplier uptimeSeconds, PairingBackoff backoff,
                   BooleanSupplier debugEnabled) {
        this.adapter = adapter;
        this.store = store;
        this.tokenConfigured = tokenConfigured;
        this.switchToToken = switchToToken;
        this.uptimeSeconds = uptimeSeconds;
        this.backoff = backoff;
        this.debugEnabled = debugEnabled;
    }

    public PairingStore store() {
        return store;
    }

    public long uptimeSeconds() {
        return uptimeSeconds.getAsLong();
    }

    public synchronized boolean isPaired() {
        return store.isPaired();
    }

    /** True while the file or the connection process rules out a connection until something changes. */
    public synchronized boolean blockedByStore() {
        return blocked;
    }

    /** False after Takaro said to stop until the game server restarts. */
    public synchronized boolean mayConnect() {
        return !windowClosed && !refusedForGood;
    }

    // --- The pairing file ---

    /** Reads the file; false (with one warning per distinct problem) when it cannot be read. */
    public synchronized boolean readStore() {
        if (store.load() != PairingStore.State.UNREADABLE) {
            blocked = false;
            return true;
        }
        blocked = true;
        warnOnce("read:" + store.problem(), String.join("\n",
                "Takaro: could not read " + store.path() + " (" + store.problem() + ").",
                "This file identifies this server to Takaro. Fix its permissions, or delete it",
                "to connect this server to Takaro as a new server. Not connecting until then."));
        return false;
    }

    /** Makes sure there is a stored secret; false (with one warning per distinct problem) when there cannot be. */
    public synchronized boolean prepareSecret() {
        try {
            store.ensureSecret();
            blocked = false;
            return true;
        } catch (IOException e) {
            blocked = true;
            String reason = e.getClass().getSimpleName() + (e.getMessage() == null ? "" : ": " + e.getMessage());
            warnOnce("save:" + reason, "Takaro: could not save " + store.path() + " (" + reason
                    + "), so this server cannot be connected to Takaro with a link.\n"
                    + "Make sure the server can write to " + store.path().getParent() + ".");
            return false;
        }
    }

    // --- Answers from Takaro ---

    public synchronized Required onPairingRequired(String code, String url) {
        answered();
        if (store.isPaired()) {
            if (saveOrWarn(PairingStore::forgetPairing) && tokenConfigured.getAsBoolean()) {
                switchToToken.run();
                return Required.SWITCHED_TO_TOKEN;
            }
            adapter.logInfo("Takaro: this server was removed from Takaro. Open the link below to connect it again.");
        }
        if (code.equals(lastCode)) return Required.QUIET;
        lastCode = code;
        logBlock("  Takaro: this server can be connected to Takaro, a web dashboard for",
                "  game servers (players, chat, moderation and automation).",
                "  To connect it, open this link and sign in or create an account:",
                url,
                "  The link works once. When it expires, a new one appears here.",
                "  Links are offered for one hour after the server starts.",
                "  Not interested? Set TAKARO_ENABLED=false (on a hosting panel this is",
                "  usually a switch on the server's Startup page) and restart.");
        return Required.PRINTED;
    }

    public synchronized void onPaired(String identityToken, String domainName) {
        answered();
        boolean wasPaired = store.isPaired();
        boolean domainChanged = wasPaired && !String.valueOf(domainName).equals(store.domainName());
        if (!wasPaired || domainChanged) {
            saveOrWarn(s -> s.savePaired(identityToken, domainName));
        }
        if (!wasPaired) {
            logBlock("  Takaro: this server is now connected to the Takaro Domain \"" + domainName + "\".",
                    "  To undo this, open the server list in the Takaro dashboard and choose",
                    "  Undo pairing on this server.");
        } else if (!connectedShown) {
            adapter.logInfo("Takaro: connected to the Takaro Domain \"" + domainName + "\". " + UNDO);
        }
        connectedShown = true;
    }

    /**
     * Takaro refused this server. Shows the refusal once, and returns how long to wait before the
     * next attempt in milliseconds, or {@link #NO_RECONNECT}. {@code message} may be null (a refusal
     * that only came as a close reason).
     */
    public synchronized long onRefusal(String code, String message, Long retryAfterSeconds) {
        String text = message == null || message.isBlank() ? "" : message.trim() + " ";
        switch (code) {
            case "too_many_waiting", "rate_limited": {
                long delay = retryAfterSeconds != null ? backoff.retryAfterMillis(retryAfterSeconds)
                        : backoff.nextMillis();
                long minutes = Math.max(1, Math.round(delay / 60_000.0));
                showRefusal(code, message, "Takaro is busy: " + text + "Trying again in about " + minutes
                        + (minutes == 1 ? " minute." : " minutes."));
                return delay;
            }
            case "pairing_window_closed": {
                boolean wasPaired = store.isPaired();
                if (wasPaired && saveOrWarn(PairingStore::forgetPairing) && tokenConfigured.getAsBoolean()) {
                    switchToToken.run();
                    return NO_RECONNECT;
                }
                if (!windowClosed) {
                    adapter.logWarning(wasPaired
                            ? "Takaro: this server was removed from Takaro, and links are only offered in the first hour "
                              + "after a start. Restart the server to get a new link, or set TAKARO_ENABLED=false "
                              + "to switch Takaro off."
                            : "Takaro: nobody connected this server to Takaro within an hour of starting, so no new link "
                              + "is offered and the connector has stopped trying. Restart the server to get a new link, "
                              + "or set TAKARO_ENABLED=false to switch Takaro off.");
                }
                windowClosed = true;
                return NO_RECONNECT;
            }
            case "pairing_idle":
                debug("Takaro closed the waiting connection as idle");
                return backoff.nextMillis();
            case "no_shared_protocol_version":
                showRefusal(code, message, "Takaro refused this server: " + text + "Update the Takaro connector.");
                refusedForGood = true;
                return NO_RECONNECT;
            case "pairing_requires_protocol_version":
                showRefusal(code, message, "Takaro refused this server: " + (message == null ? "" : message.trim()));
                return backoff.nextMillis();
            case "internal": {
                long delay = backoff.nextMillis();
                showRefusal(code, message, "Takaro could not handle this server right now: " + text
                        + "Trying again in " + seconds(delay) + " s.");
                return delay;
            }
            default: {
                long delay = backoff.nextMillis();
                showRefusal(code, message, "Takaro refused this server: " + text
                        + "Trying again in " + seconds(delay) + " s.");
                return delay;
            }
        }
    }

    /** The wait after a close that came with no refusal. */
    public synchronized long nextBackoffMillis() {
        return backoff.nextMillis();
    }

    /** The first failed attempt of a streak says so once; the rest stay at debug level. */
    public synchronized void onUnreachable(String target, String reason) {
        if (unreachableShown) {
            debug("Still cannot reach " + target + " (" + reason + ")");
            return;
        }
        unreachableShown = true;
        adapter.logWarning("Takaro: could not reach " + target + " (" + reason
                + "). The server runs normally; the connector keeps trying in the background.");
    }

    // --- Token on a paired server ---

    /** The token is ignored on a paired server; says so once per token. */
    public synchronized void tokenIgnored(String token) {
        if (token == null || token.isEmpty()) {
            lastIgnoredToken = null;
            return;
        }
        if (token.equals(lastIgnoredToken)) return;
        lastIgnoredToken = token;
        adapter.logInfo("Takaro: the registration token is ignored because this server is already connected to "
                + "Takaro with a link. To use the token instead, open the server list in the Takaro dashboard "
                + "and choose Undo pairing on this server.");
    }

    // --- Internals ---

    private interface StoreAction {
        void run(PairingStore store) throws IOException;
    }

    /**
     * False when the file could not be written. Switching to the token then would read the old
     * pairing back from the file and land on the pairing path again, in a loop.
     */
    private boolean saveOrWarn(StoreAction action) {
        try {
            action.run(store);
            return true;
        } catch (IOException e) {
            String reason = e.getClass().getSimpleName() + (e.getMessage() == null ? "" : ": " + e.getMessage());
            warnOnce("update:" + reason, "Takaro: could not update " + store.path() + " (" + reason + ").");
            return false;
        }
    }

    /** Any real answer ends the streak of failed attempts. */
    private void answered() {
        backoff.reset();
        shownRefusals.clear();
        unreachableShown = false;
    }

    private void showRefusal(String code, String message, String line) {
        if (shownRefusals.add(code + "|" + message)) {
            adapter.logWarning(line);
        } else {
            debug(line);
        }
    }

    private void warnOnce(String key, String text) {
        if (!shownProblems.add(key)) return;
        for (String line : text.split("\n")) {
            adapter.logWarning(line);
        }
    }

    private void debug(String line) {
        if (debugEnabled.getAsBoolean()) adapter.logDebug(line);
    }

    private static long seconds(long millis) {
        return Math.max(1, Math.round(millis / 1000.0));
    }

    /** Lines with two leading spaces sit inside the frame; the link line is the URL alone. */
    private void logBlock(String... lines) {
        adapter.logInfo(BANNER_RULE);
        for (String line : lines) {
            adapter.logInfo(line);
        }
        adapter.logInfo(BANNER_RULE);
    }
}
