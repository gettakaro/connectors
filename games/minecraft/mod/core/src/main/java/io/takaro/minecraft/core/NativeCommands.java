package io.takaro.minecraft.core;

import com.google.gson.JsonArray;
import com.google.gson.JsonObject;
import io.takaro.minecraft.core.model.PlayerInfo;

import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;
import java.util.function.BiConsumer;
import java.util.function.Consumer;
import java.util.function.Function;
import java.util.function.Predicate;

/**
 * Silent native Takaro commands (capability {@code commands.native}, Takaro ADR 0066). Takaro pushes
 * its command catalog; the platform offers each command as a real game command; a use goes to
 * Takaro as a structured {@code commandInvocation}, never as a {@code chat-message}, so nobody else
 * sees it and no chat hook fires. Takaro sends every result to the player itself as a private
 * message; this class answers only when Takaro cannot.
 *
 * <p>One instance lives as long as the server: the catalog survives a reconnect, so a known command
 * never turns into public chat while Takaro is away.
 */
public final class NativeCommands {

    static final long DEFAULT_DEADLINE_MILLIS = 10_000;
    static final int MAX_PENDING = 32, MAX_PENDING_PER_PLAYER = 4;

    enum Failure { UNAVAILABLE, BUSY, TOO_LONG, REFUSED, CONNECTION_LOST, TIMEOUT }

    /** A connection that can carry invocations; false when the frame did not leave. */
    public interface Transport {
        boolean sendInvocation(JsonObject frame);
    }

    private record Pending(String gameId, String trigger, ScheduledFuture<?> deadline) {}

    private final Consumer<String> log;
    private final long deadlineMillis;
    private final ScheduledExecutorService timer = Executors.newSingleThreadScheduledExecutor(r -> {
        Thread t = new Thread(r, "takaro-native-commands");
        t.setDaemon(true);
        return t;
    });
    private final Map<String, Pending> pending = new ConcurrentHashMap<>();

    private volatile boolean enabled = true;
    private volatile CommandCatalog catalog = CommandCatalog.EMPTY;
    private volatile Consumer<CommandCatalog> listener = c -> {};
    private volatile Transport transport;
    private volatile Function<String, PlayerInfo> players = id -> null;
    private volatile BiConsumer<String, String> replies = (id, text) -> {};

    public NativeCommands(Consumer<String> log) {
        this(log, DEFAULT_DEADLINE_MILLIS);
    }

    NativeCommands(Consumer<String> log, long deadlineMillis) {
        this.log = log;
        this.deadlineMillis = deadlineMillis;
    }

    // ---- wiring ----

    /** Called on a socket thread whenever the catalog changes; the platform moves to its game thread. */
    public void onCatalogChange(Consumer<CommandCatalog> listener) {
        this.listener = listener == null ? c -> {} : listener;
    }

    /** {@code players} runs on the game thread; {@code replies} sends one private line to a player. */
    void bindGame(Function<String, PlayerInfo> players, BiConsumer<String, String> replies) {
        this.players = players;
        this.replies = replies;
    }

    public boolean enabled() { return enabled; }

    /** Off forgets the catalog, so every command leaves the game and chat is untouched. */
    void setEnabled(boolean on) {
        if (enabled == on) return;
        enabled = on;
        if (!on) setCatalog(CommandCatalog.EMPTY);
    }

    public CommandCatalog catalog() { return catalog; }

    void setCatalog(CommandCatalog next) {
        catalog = next;
        java.util.Set<String> link = new java.util.HashSet<>(java.util.Set.of("link"));
        next.names().forEach((name, entry) -> { if (entry.trigger().equals("link")) link.add(name); });
        ServerLogForwarder.secretCommands(link);
        log.accept(next.revision() == null ? "Native commands: catalog cleared"
                : "Native commands: catalog " + next.revision() + " with " + next.entries().size() + " command(s)");
        try {
            listener.accept(next);
        } catch (RuntimeException e) {
            log.accept("Native commands: applying the catalog failed: " + e);
        }
    }

    void attach(Transport t) { transport = t; }

    /** Only the connection that attached may detach, so an old socket closing late leaves a new one alone. */
    void detach(Transport t) {
        if (transport != t) return;
        transport = null;
        for (String id : List.copyOf(pending.keySet())) fail(id, Failure.CONNECTION_LOST);
    }

    void shutdown() {
        transport = null;
        pending.clear();
        timer.shutdownNow();
    }

    // ---- invocation, on the game thread ----

    /**
     * A player ran {@code typed} (a trigger or alias) with {@code argumentText}. Returns true when the
     * invocation left for Takaro; every other outcome has already been answered privately.
     */
    public boolean invoke(String gameId, String typed, String argumentText) {
        CommandCatalog.Entry entry = catalog.find(typed);
        if (entry == null) {
            reply(gameId, "'" + typed + "' is not a Takaro command on this server.");
            return false;
        }
        List<String> args = CommandLine.split(argumentText, entry);
        if (!CommandLine.fits(args)) return answer(gameId, entry.trigger(), Failure.TOO_LONG);
        Transport t = transport;
        if (t == null) return answer(gameId, entry.trigger(), Failure.UNAVAILABLE);
        if (pending.size() >= MAX_PENDING || count(p -> p.gameId().equals(gameId)) >= MAX_PENDING_PER_PLAYER) {
            return answer(gameId, entry.trigger(), Failure.BUSY);
        }
        PlayerInfo player = players.apply(gameId);
        if (player == null) return answer(gameId, entry.trigger(), Failure.REFUSED);

        String id = UUID.randomUUID().toString();
        JsonObject payload = new JsonObject();
        payload.addProperty("invocationId", id);
        payload.add("player", TakaroWebSocketClient.playerJson(player));
        // The name goes out as typed (an alias stays an alias): Takaro resolves it.
        payload.addProperty("trigger", typed.toLowerCase(java.util.Locale.ROOT));
        JsonArray list = new JsonArray();
        args.forEach(list::add);
        payload.add("args", list);
        if (catalog.revision() != null) payload.addProperty("revision", catalog.revision());
        JsonObject frame = new JsonObject();
        frame.addProperty("type", "commandInvocation");
        frame.addProperty("requestId", id);
        frame.add("payload", payload);

        ScheduledFuture<?> deadline = timer.schedule(() -> fail(id, Failure.TIMEOUT), deadlineMillis, TimeUnit.MILLISECONDS);
        pending.put(id, new Pending(gameId, entry.trigger(), deadline));
        boolean sent;
        try {
            sent = t.sendInvocation(frame);
        } catch (RuntimeException e) {
            sent = false;
        }
        if (!sent) {
            Pending p = pending.remove(id);
            // Null: the connection closed meanwhile and already answered this player.
            if (p == null) return false;
            p.deadline().cancel(false);
            return answer(gameId, entry.trigger(), Failure.UNAVAILABLE);
        }
        // Only the name: the argument of /link is a live code.
        log.accept("Native commands: '" + entry.trigger() + "' from " + gameId + " sent to Takaro as " + id);
        return true;
    }

    // ---- Takaro's answers, on a socket thread ----

    /** {@code commandInvocationResponse}: Takaro took it and answers the player itself. */
    boolean accepted(String requestId) {
        Pending p = requestId == null ? null : pending.remove(requestId);
        if (p == null) return false;
        p.deadline().cancel(false);
        return true;
    }

    /** An {@code error} frame for one of ours: Takaro refused it, so it did not run. */
    boolean refused(String requestId, String detail) {
        if (requestId == null || !pending.containsKey(requestId)) return false;
        log.accept("Native commands: Takaro refused " + requestId + ": " + detail);
        fail(requestId, Failure.REFUSED);
        return true;
    }

    int pendingCount() { return pending.size(); }

    private void fail(String id, Failure failure) {
        Pending p = pending.remove(id);
        if (p == null) return;
        p.deadline().cancel(false);
        answer(p.gameId(), p.trigger(), failure);
    }

    private boolean answer(String gameId, String trigger, Failure failure) {
        String text = text(failure, trigger);
        log.accept("Native commands: answered " + gameId + " privately: " + text);
        reply(gameId, text);
        return false;
    }

    private void reply(String gameId, String text) {
        try {
            replies.accept(gameId, text);
        } catch (RuntimeException e) {
            log.accept("Native commands: could not answer " + gameId + ": " + e);
        }
    }

    private long count(Predicate<Pending> p) {
        return pending.values().stream().filter(p).count();
    }

    static String text(Failure failure, String trigger) {
        return switch (failure) {
            case UNAVAILABLE -> "Takaro is offline right now, so '" + trigger + "' was not run. Try again later.";
            case BUSY -> "Too many commands at once, so '" + trigger + "' was not run. Wait a moment and try again.";
            case TOO_LONG -> "That command is too long, so '" + trigger + "' was not run.";
            case REFUSED -> "Takaro could not run '" + trigger + "'.";
            case CONNECTION_LOST -> "The connection to Takaro dropped while sending '" + trigger
                    + "'. Check whether it ran before you repeat it.";
            case TIMEOUT -> "Takaro did not answer '" + trigger + "' in time. Check whether it ran before you repeat it.";
        };
    }
}
