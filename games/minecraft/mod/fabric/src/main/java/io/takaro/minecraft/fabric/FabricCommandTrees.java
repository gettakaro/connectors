package io.takaro.minecraft.fabric;

import com.mojang.brigadier.CommandDispatcher;
import com.mojang.brigadier.arguments.ArgumentType;
import io.takaro.minecraft.core.BrigadierCommands;
import net.minecraft.commands.CommandSourceStack;
import net.minecraft.commands.Commands;
import net.minecraft.server.MinecraftServer;
import net.minecraft.server.level.ServerPlayer;
import org.slf4j.Logger;

import java.lang.reflect.Field;
import java.lang.reflect.Method;

/**
 * Where a live server keeps its commands, which changed in Minecraft 26.4. The Fabric sources are
 * shared by every Fabric target, so the difference is found at runtime, not at compile time.
 * <ul>
 *   <li><b>Up to 26.3</b> {@code Commands.getDispatcher()} is the live tree: change it, resend.</li>
 *   <li><b>26.4 and later</b> {@code Commands} builds the full tree once, then copies it into a parse
 *       tree and a suggestion tree and drops the original. This keeps the full tree it was built
 *       from, changes that, and rebuilds both copies exactly as the {@code Commands} constructor
 *       does. If that is not possible the commands known when the tree was built stay, and
 *       {@code /takaro <command>} reaches every command at any time.</li>
 * </ul>
 * Game thread only, except {@link #registered}.
 */
final class FabricCommandTrees {

    private final BrigadierCommands<CommandSourceStack> commands;
    private final Logger log;
    private final Method getDispatcher = method(Commands.class, "getDispatcher");
    private volatile CommandDispatcher<CommandSourceStack> building;
    private CommandDispatcher<CommandSourceStack> live;
    private boolean rebuildBroken;

    FabricCommandTrees(BrigadierCommands<CommandSourceStack> commands, Logger log) {
        this.commands = commands;
        this.log = log;
    }

    /** From the registration callback (startup, or a /reload on a worker thread). */
    void registered(CommandDispatcher<CommandSourceStack> dispatcher) {
        commands.register(dispatcher);
        building = dispatcher;
    }

    /** The server started, or a /reload finished: the tree built last is the live one now. */
    void swapped(boolean success) {
        if (success && building != null) live = building;
    }

    /** Brings the live commands in line with the catalog and resends every player's tree. */
    void refresh(MinecraftServer server, boolean always) {
        try {
            Commands game = server.getCommands();
            boolean changed;
            if (getDispatcher != null) {
                @SuppressWarnings("unchecked")
                CommandDispatcher<CommandSourceStack> d = (CommandDispatcher<CommandSourceStack>) getDispatcher.invoke(game);
                changed = commands.reconcile(d);
            } else {
                if (live == null) return;
                changed = commands.reconcile(live);
                if (changed) rebuild(game, live);
            }
            if (!changed && !always) return;
            for (ServerPlayer player : server.getPlayerList().getPlayers()) game.sendCommands(player);
        } catch (ReflectiveOperationException | RuntimeException e) {
            log.warn("Updating Takaro's game commands failed: {}", e.toString());
        }
    }

    /** 26.4+: what {@code new Commands(...)} does after registration, on the changed full tree. */
    private void rebuild(Commands game, CommandDispatcher<CommandSourceStack> full) throws ReflectiveOperationException {
        if (rebuildBroken) return;
        try {
            Object parse = Class.forName("net.minecraft.commands.ParseBox").getMethod("fromFullTree", CommandDispatcher.class)
                    .invoke(null, full);
            Object suggest = Class.forName("net.minecraft.commands.SuggestionBox").getMethod("fromFullTree", CommandDispatcher.class)
                    .invoke(null, full);
            Field parseBox = Commands.class.getDeclaredField("parseBox");
            Field suggestionBox = Commands.class.getDeclaredField("suggestionBox");
            parseBox.setAccessible(true);
            suggestionBox.setAccessible(true);
            parseBox.set(game, parse);
            suggestionBox.set(game, suggest);
        } catch (ReflectiveOperationException | RuntimeException e) {
            rebuildBroken = true;
            log.warn("This Minecraft version does not let Takaro change commands while it runs ({}). New Takaro commands"
                    + " work as /takaro <command> until the next restart or /reload.", e.toString());
        }
    }

    /**
     * 26.4+ only serialises its own argument types ({@code StringArgument.word()} and so on) into the
     * command packet; Brigadier's {@code StringArgumentType} throws "Invalid argument type". Older
     * versions have no such class and take Brigadier's.
     */
    @SuppressWarnings("unchecked")
    static ArgumentType<String> stringArgument(String factory, ArgumentType<String> fallback) {
        try {
            return (ArgumentType<String>) Class.forName("net.minecraft.commands.arguments.StringArgument")
                    .getMethod(factory).invoke(null);
        } catch (ReflectiveOperationException | RuntimeException | LinkageError e) {
            return fallback;
        }
    }

    private static Method method(Class<?> type, String name) {
        try {
            return type.getMethod(name);
        } catch (NoSuchMethodException e) {
            return null;
        }
    }
}
