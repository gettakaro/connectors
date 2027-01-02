package io.takaro.minecraft.core;

import com.mojang.brigadier.Command;
import com.mojang.brigadier.CommandDispatcher;
import com.mojang.brigadier.LiteralMessage;
import com.mojang.brigadier.arguments.ArgumentType;
import com.mojang.brigadier.arguments.StringArgumentType;
import com.mojang.brigadier.suggestion.SuggestionProvider;
import com.mojang.brigadier.builder.LiteralArgumentBuilder;
import com.mojang.brigadier.builder.RequiredArgumentBuilder;
import com.mojang.brigadier.context.CommandContext;
import com.mojang.brigadier.context.ParsedCommandNode;
import com.mojang.brigadier.tree.CommandNode;

import java.lang.reflect.Field;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.WeakHashMap;
import java.util.function.Consumer;

/**
 * Takaro's commands as Brigadier commands, for every platform whose commands are a vanilla
 * {@link CommandDispatcher} (Fabric, NeoForge). Two ways in:
 * <ul>
 *   <li>{@code /takaro <command> [arguments]}, always there, needs no node changes when the catalog moves;</li>
 *   <li>each command and alias as its own top-level command, {@code /ping}, unless that name is taken.</li>
 * </ul>
 * Rules from the #196 research, each one a bug it found:
 * <ul>
 *   <li>Never register a name that already exists: Brigadier merges literals, so that would replace
 *       or graft onto another command (vanilla {@code /list}, {@code /tp}, {@code /transfer}).</li>
 *   <li>No {@code requires} at all: one that touches the server NPEs the command-tree send and kicks
 *       the next joining player, and Minecraft 26.4 refuses any requirement that is not one of its own
 *       permission checks. Whether a command is still in the catalog is checked when it runs.</li>
 *   <li>{@code /reload} builds a new dispatcher on a worker thread and vanilla resends no trees, so
 *       the platform calls {@link #reconcile} on the live dispatcher after every reload and resends.</li>
 *   <li>Reply with a private system message, never a broadcast success.</li>
 * </ul>
 * A command that leaves the catalog is removed when the Brigadier internals allow it; if they do
 * not, it stays in the tree and answers that it is not a Takaro command.
 */
public final class BrigadierCommands<S> {

    public static final String ROOT = "takaro";
    static final String ROOT_FALLBACK = "takarocmd";
    static final String ARGUMENTS = "arguments";

    /** What differs between platforms: who the source is, and how to answer it. */
    public interface Platform<S> {
        /** The player's Takaro gameId, or null when the source is not a player. */
        String playerGameId(S source);
        /** One private line to the source. */
        void reply(S source, String text);

        /** A single-word argument; Minecraft 26.4+ only accepts its own wrapper types in command trees. */
        default ArgumentType<String> word() { return StringArgumentType.word(); }

        /** The rest of the line as one argument. */
        default ArgumentType<String> greedy() { return StringArgumentType.greedyString(); }

        /** A suggestion provider the game accepts in its command tree; 26.4+ wraps custom ones. */
        default SuggestionProvider<S> suggestions(SuggestionProvider<S> provider) { return provider; }
    }

    private record Owned(CommandNode<?> node, String shape, Command<?> command) {}

    private static final class State {
        final Map<String, Owned> owned = new LinkedHashMap<>();
        final Set<String> collisions = new LinkedHashSet<>();
        String root;
    }

    private final NativeCommands natives;
    private final Platform<S> platform;
    private final Consumer<String> log;
    // The registration callback runs on a worker thread during /reload, the rest on the game thread.
    private final Map<CommandDispatcher<S>, State> states = new WeakHashMap<>();
    private volatile boolean removalBroken;
    // Set when the game cannot take new top-level nodes while it runs (26.4+ without a rebuild).
    private volatile boolean topLevelOff;
    // From the latest reconcile of the live dispatcher, for the listing.
    private volatile Set<String> taken = Set.of();

    public BrigadierCommands(NativeCommands natives, Platform<S> platform, Consumer<String> log) {
        this.natives = natives;
        this.platform = platform;
        this.log = log;
    }

    /**
     * From the platform's command registration callback: a new dispatcher is being built. Only the
     * root is added here; top-level names are claimed by {@link #reconcile} once every mod has
     * registered, so a name registered after Takaro's callback is never merged into.
     */
    public synchronized void register(CommandDispatcher<S> dispatcher) {
        State st = states.computeIfAbsent(dispatcher, k -> new State());
        if (st.root == null) registerRoot(dispatcher, st);
    }

    /** No new top-level commands from now on; the listing points every command at the root. */
    public void topLevelOff() {
        topLevelOff = true;
    }

    /**
     * On the game thread, with the live dispatcher, after a catalog change or a reload. Returns true
     * when the tree changed, so the platform resends command trees.
     */
    public synchronized boolean reconcile(CommandDispatcher<S> dispatcher) {
        return reconcileLocked(dispatcher);
    }

    /** The root name in use on this dispatcher, {@code takaro} unless another mod owns it. */
    public synchronized String rootName(CommandDispatcher<S> dispatcher) {
        State st = states.get(dispatcher);
        return st == null ? ROOT : st.root;
    }

    /** Catalog names another command already owns; reachable through the root. */
    public synchronized Set<String> collisions(CommandDispatcher<S> dispatcher) {
        State st = states.get(dispatcher);
        return st == null ? Set.of() : Set.copyOf(st.collisions);
    }

    private boolean reconcileLocked(CommandDispatcher<S> d) {
        State st = states.computeIfAbsent(d, k -> new State());
        boolean changed = false;
        if (st.root == null) {
            registerRoot(d, st);
            changed = true;
        }
        CommandCatalog catalog = natives.catalog();
        Map<String, CommandCatalog.Entry> wanted = catalog.names();

        for (var it = st.owned.entrySet().iterator(); it.hasNext(); ) {
            var e = it.next();
            CommandCatalog.Entry want = wanted.get(e.getKey());
            Owned mine = e.getValue();
            if (mine.node().getCommand() != mine.command()) {
                // Another command was merged into this node; it is theirs now, never remove it.
                it.remove();
                continue;
            }
            if (want != null && shape(e.getKey(), want).equals(mine.shape())) continue;
            changed = true;
            if (remove(d.getRoot(), e.getKey(), mine.node())) {
                it.remove();
            }
            // Not removable: it stays, and answers that the command is gone or runs the current entry.
        }

        st.collisions.clear();
        for (var e : wanted.entrySet()) {
            String name = e.getKey();
            Owned mine = st.owned.get(name);
            if (mine != null && mine.shape().equals(shape(name, e.getValue()))) continue;
            if (mine != null) continue;  // a stale node that could not be removed keeps its old shape
            if (!CommandCatalog.isCommandWord(name)) continue;  // chat-only name
            if (topLevelOff || name.equals(st.root) || d.getRoot().getChild(name) != null) {
                st.collisions.add(name);
                continue;
            }
            LiteralArgumentBuilder<S> built = topLevel(name, e.getValue());
            CommandNode<S> node = d.register(built);
            st.owned.put(name, new Owned(node, shape(name, e.getValue()), built.getCommand()));
            changed = true;
        }
        taken = Set.copyOf(st.collisions);
        if (changed) {
            log.accept("Native commands: /" + st.root + " plus " + st.owned.keySet().stream()
                    .filter(wanted::containsKey).count() + " top-level command(s)"
                    + (st.collisions.isEmpty() ? "" : "; taken by other commands, use /" + st.root + " <name>: "
                    + String.join(", ", st.collisions)));
        }
        return changed;
    }

    private static String shape(String name, CommandCatalog.Entry entry) {
        return name + "|" + entry.argumentHint();
    }

    private LiteralArgumentBuilder<S> topLevel(String name, CommandCatalog.Entry entry) {
        LiteralArgumentBuilder<S> literal = LiteralArgumentBuilder.<S>literal(name)
                .executes(ctx -> run(ctx, name, ""));
        if (!entry.arguments().isEmpty()) {
            literal.then(RequiredArgumentBuilder.<S, String>argument(entry.argumentHint(), platform.greedy())
                    .executes(ctx -> run(ctx, name, ctx.getArgument(entry.argumentHint(), String.class))));
        }
        return literal;
    }

    private void registerRoot(CommandDispatcher<S> d, State st) {
        String name = d.getRoot().getChild(ROOT) == null ? ROOT : ROOT_FALLBACK;
        if (!name.equals(ROOT)) {
            log.accept("Native commands: /" + ROOT + " belongs to another command; Takaro's commands use /" + name);
        }
        if (d.getRoot().getChild(name) != null) {
            log.accept("Native commands: /" + ROOT + " and /" + ROOT_FALLBACK + " are both taken; only top-level commands are offered");
            st.root = "";
            return;
        }
        st.root = name;
        d.register(LiteralArgumentBuilder.<S>literal(name)
                .executes(ctx -> list(ctx.getSource(), name))
                .then(RequiredArgumentBuilder.<S, String>argument("command", platform.word())
                        .suggests(platform.suggestions((ctx, builder) -> {
                            String typed = builder.getRemainingLowerCase();
                            for (CommandCatalog.Entry e : natives.catalog().entries()) {
                                if (e.trigger().startsWith(typed) && CommandCatalog.isCommandWord(e.trigger())) {
                                    String help = e.help();
                                    builder.suggest(e.trigger(), new LiteralMessage(help.isEmpty() ? e.usage() : e.usage() + " - " + help));
                                }
                            }
                            return builder.buildFuture();
                        }))
                        .executes(ctx -> run(ctx, ctx.getArgument("command", String.class), ""))
                        .then(RequiredArgumentBuilder.<S, String>argument(ARGUMENTS, platform.greedy())
                                .executes(ctx -> run(ctx, ctx.getArgument("command", String.class),
                                        ctx.getArgument(ARGUMENTS, String.class))))));
    }

    private int list(S source, String root) {
        if (!natives.enabled()) {
            platform.reply(source, "Takaro commands are switched off on this server.");
            return 0;
        }
        CommandCatalog catalog = natives.catalog();
        if (catalog.revision() == null) {
            platform.reply(source, "Takaro has not sent its commands yet.");
            return 0;
        }
        platform.reply(source, "Takaro commands (also /" + root + " <command>):");
        for (CommandCatalog.Entry e : catalog.entries()) {
            if (!CommandCatalog.isCommandWord(e.trigger())) continue;
            String help = e.help();
            String path = topLevelOff || taken.contains(e.trigger()) ? "/" + root + " " : "/";
            platform.reply(source, " " + path + e.usage() + (help.isEmpty() ? "" : " - " + help));
        }
        return 1;
    }

    private int run(CommandContext<S> ctx, String typed, String argumentText) {
        S source = ctx.getSource();
        String gameId = platform.playerGameId(source);
        if (gameId == null) {
            platform.reply(source, "Takaro commands can only be run by a player.");
            return 0;
        }
        // "/execute as <player> run ping" borrows the player's identity; only the player may speak for
        // themselves, so a command that is not the start of the typed line is refused.
        List<ParsedCommandNode<S>> nodes = ctx.getNodes();
        if (nodes.isEmpty() || nodes.get(0).getRange().getStart() != 0) {
            platform.reply(source, "Takaro commands must be typed by the player themselves.");
            return 0;
        }
        return natives.invoke(gameId, typed.toLowerCase(Locale.ROOT), argumentText) ? 1 : 0;
    }

    /** Brigadier has no removal API; its three private maps are unchanged from 1.0 to 1.3.10. */
    @SuppressWarnings("unchecked")
    private boolean remove(CommandNode<S> parent, String name, CommandNode<?> expected) {
        if (removalBroken || parent.getChild(name) != expected) return false;
        try {
            boolean removed = false;
            for (String field : new String[] {"children", "literals", "arguments"}) {
                Field f = CommandNode.class.getDeclaredField(field);
                f.setAccessible(true);
                removed |= ((Map<String, ?>) f.get(parent)).remove(name) != null;
            }
            return removed;
        } catch (ReflectiveOperationException | RuntimeException e) {
            removalBroken = true;
            log.accept("Native commands: removed commands stay hidden instead of removed (" + e + ")");
            return false;
        }
    }
}
