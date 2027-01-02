package io.takaro.minecraft.paper;

import io.takaro.minecraft.core.CommandCatalog;
import io.takaro.minecraft.core.NativeCommands;
import net.kyori.adventure.text.Component;
import org.bukkit.Bukkit;
import org.bukkit.command.Command;
import org.bukkit.command.CommandMap;
import org.bukkit.command.CommandSender;
import org.bukkit.entity.Player;
import org.jetbrains.annotations.NotNull;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.function.Consumer;

/**
 * Takaro's commands as Bukkit commands on Paper: {@code /takaro <command>} always, and each command
 * and alias as its own command unless the name is taken. Commands can come and go at any time
 * through the command map, which Paper supports, followed by {@link Player#updateCommands()}.
 * Main thread only.
 *
 * <p>Paper logs every player command ("X issued server command: /ping") and shows it to other
 * plugins through PlayerCommandPreprocessEvent; it never reaches public chat or Takaro's chat.
 */
final class PaperNativeCommands {

    static final String ROOT = "takaro";
    static final String ROOT_FALLBACK = "takarocmd";
    private static final String PREFIX = "takaro";

    private final NativeCommands natives;
    private final Consumer<String> log;
    private final Map<String, TakaroCommand> owned = new LinkedHashMap<>();
    private final Set<String> collisions = new LinkedHashSet<>();
    private RootCommand root;

    PaperNativeCommands(NativeCommands natives, Consumer<String> log) {
        this.natives = natives;
        this.log = log;
    }

    void enable() {
        CommandMap map = Bukkit.getCommandMap();
        String name = taken(map, ROOT) ? ROOT_FALLBACK : ROOT;
        if (taken(map, name)) {
            log.accept("Native commands: /" + ROOT + " and /" + ROOT_FALLBACK + " are both taken; only top-level commands are offered");
        } else {
            if (!name.equals(ROOT)) log.accept("Native commands: /" + ROOT + " belongs to another plugin; Takaro's commands use /" + name);
            root = new RootCommand(name);
            map.register(name, PREFIX, root);
        }
        reconcile();
    }

    void disable() {
        CommandMap map = Bukkit.getCommandMap();
        for (var e : owned.entrySet()) unregister(map, e.getKey(), e.getValue());
        owned.clear();
        if (root != null) unregister(map, root.getName(), root);
        root = null;
    }

    /** Brings the command map in line with the catalog; resends trees when something changed. */
    void reconcile() {
        CommandMap map = Bukkit.getCommandMap();
        Map<String, Command> known = map.getKnownCommands();
        Map<String, CommandCatalog.Entry> wanted = natives.catalog().names();
        boolean changed = false;

        for (var it = owned.entrySet().iterator(); it.hasNext(); ) {
            var e = it.next();
            CommandCatalog.Entry want = wanted.get(e.getKey());
            boolean lost = known.get(e.getKey()) != e.getValue();
            if (want != null && !lost && want.argumentHint().equals(e.getValue().hint)) continue;
            unregister(map, e.getKey(), e.getValue());
            it.remove();
            changed = true;
        }
        collisions.clear();
        for (var e : wanted.entrySet()) {
            String name = e.getKey();
            if (owned.containsKey(name)) continue;
            if ((root != null && name.equals(root.getName())) || taken(map, name)) {
                collisions.add(name);
                continue;
            }
            TakaroCommand command = new TakaroCommand(name, e.getValue());
            map.register(name, PREFIX, command);
            owned.put(name, command);
            changed = true;
        }
        if (changed) {
            for (Player p : Bukkit.getOnlinePlayers()) p.updateCommands();
            log.accept("Native commands: " + (root == null ? "no root" : "/" + root.getName()) + " plus " + owned.size()
                    + " top-level command(s)" + (collisions.isEmpty() ? "" : "; taken by other commands, use /"
                    + (root == null ? ROOT : root.getName()) + " <name>: " + String.join(", ", collisions)));
        }
    }

    private static boolean taken(CommandMap map, String label) {
        return map.getKnownCommands().containsKey(label) || map.getCommand(label) != null;
    }

    /** Only our own labels leave the map; another plugin's command is never evicted. */
    private static void unregister(CommandMap map, String name, Command command) {
        Map<String, Command> known = map.getKnownCommands();
        if (known.get(name) == command) known.remove(name);
        if (known.get(PREFIX + ":" + name) == command) known.remove(PREFIX + ":" + name);
        command.unregister(map);
    }

    private void run(CommandSender sender, String typed, String[] args) {
        // A proxied sender (/execute as ...) is not a Player: only the player speaks for themselves.
        if (!(sender instanceof Player player)) {
            sender.sendMessage(Component.text("Takaro commands can only be typed by a player."));
            return;
        }
        natives.invoke(player.getUniqueId().toString(), typed.toLowerCase(Locale.ROOT), String.join(" ", args));
    }

    private final class TakaroCommand extends Command {
        final String hint;

        TakaroCommand(String name, CommandCatalog.Entry entry) {
            super(name, entry.help(), "/" + name + (entry.arguments().isEmpty() ? "" : " <" + entry.argumentHint() + ">"),
                    List.of());
            this.hint = entry.argumentHint();
        }

        @Override
        public boolean execute(@NotNull CommandSender sender, @NotNull String label, @NotNull String[] args) {
            if (natives.catalog().find(getName()) == null) {
                sender.sendMessage(Component.text("Unknown command. Type /help for help."));
                return true;
            }
            run(sender, getName(), args);
            return true;
        }

        @Override
        public @NotNull List<String> tabComplete(@NotNull CommandSender sender, @NotNull String alias, @NotNull String[] args) {
            return onlinePlayers(args.length == 0 ? "" : args[args.length - 1]);
        }
    }

    private final class RootCommand extends Command {
        RootCommand(String name) {
            super(name, "Takaro commands", "/" + name + " <command> [arguments]", List.of());
        }

        @Override
        public boolean execute(@NotNull CommandSender sender, @NotNull String label, @NotNull String[] args) {
            if (!natives.enabled()) {
                sender.sendMessage(Component.text("Takaro commands are switched off on this server."));
                return true;
            }
            if (args.length == 0) {
                list(sender);
                return true;
            }
            String[] rest = new String[args.length - 1];
            System.arraycopy(args, 1, rest, 0, rest.length);
            run(sender, args[0], rest);
            return true;
        }

        private void list(CommandSender sender) {
            CommandCatalog catalog = natives.catalog();
            if (catalog.revision() == null) {
                sender.sendMessage(Component.text("Takaro has not sent its commands yet."));
                return;
            }
            sender.sendMessage(Component.text("Takaro commands (also /" + getName() + " <command>):"));
            for (CommandCatalog.Entry e : catalog.entries()) {
                String help = e.help();
                String path = collisions.contains(e.trigger()) ? "/" + getName() + " " : "/";
                sender.sendMessage(Component.text(" " + path + e.usage() + (help.isEmpty() ? "" : " - " + help)));
            }
        }

        @Override
        public @NotNull List<String> tabComplete(@NotNull CommandSender sender, @NotNull String alias, @NotNull String[] args) {
            if (args.length <= 1) {
                String typed = args.length == 0 ? "" : args[0].toLowerCase(Locale.ROOT);
                List<String> out = new ArrayList<>();
                for (CommandCatalog.Entry e : natives.catalog().entries()) {
                    if (e.trigger().startsWith(typed)) out.add(e.trigger());
                }
                return out;
            }
            return onlinePlayers(args[args.length - 1]);
        }
    }

    private static List<String> onlinePlayers(String typed) {
        String lower = typed.toLowerCase(Locale.ROOT);
        List<String> out = new ArrayList<>();
        for (Player p : Bukkit.getOnlinePlayers()) {
            if (p.getName().toLowerCase(Locale.ROOT).startsWith(lower)) out.add(p.getName());
        }
        return out;
    }
}
