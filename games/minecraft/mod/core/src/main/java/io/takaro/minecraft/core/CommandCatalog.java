package io.takaro.minecraft.core;

import com.google.gson.JsonArray;
import com.google.gson.JsonElement;
import com.google.gson.JsonObject;

import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.regex.Pattern;

/**
 * One full snapshot of the commands Takaro wants the game to offer ({@code syncCommandCatalog},
 * Takaro ADR 0066). Immutable, so the game thread and the socket threads can share it freely.
 */
public final class CommandCatalog {

    static final int MAX_COMMANDS = 1000;
    // A Brigadier literal matches character for character up to the next space, so a name only
    // needs to be non-empty and free of whitespace; the slash would make it untypeable.
    private static final Pattern NAME = Pattern.compile("[^\\s\\p{Cc}/]{1,64}", Pattern.UNICODE_CHARACTER_CLASS);
    // What a Brigadier word argument accepts: only such names can be slash commands.
    private static final Pattern WORD = Pattern.compile("[0-9a-z_.+-]{1,64}");

    /** True when the name can be typed as a slash command; other names stay chat-only. */
    public static boolean isCommandWord(String name) {
        return name != null && WORD.matcher(name).matches();
    }

    public record Argument(String name, String type, String helpText, int position) {
        /** A free-text argument takes the rest of the line when it is the last one, as in chat. */
        boolean takesText() {
            return type.equals("string") || type.equals("player") || type.equals("onlinePlayer");
        }
    }

    public record Entry(String trigger, List<String> aliases, String helpText, String description,
                        List<Argument> arguments) {
        /** {@code trigger <a> <b>}. */
        public String usage() {
            StringBuilder sb = new StringBuilder(trigger);
            for (Argument a : arguments) sb.append(" <").append(a.name()).append('>');
            return sb.toString();
        }

        /** What a player reads next to the command: the description, else the help text. */
        public String help() {
            String text = description != null && !description.isBlank() ? description : helpText;
            return text == null ? "" : text.strip();
        }

        /** The Brigadier argument name that shows the expected arguments as one hint. */
        public String argumentHint() {
            List<String> names = new ArrayList<>();
            for (Argument a : arguments) names.add(a.name());
            return String.join(" ", names);
        }

        boolean lastArgumentTakesText() {
            return !arguments.isEmpty() && arguments.get(arguments.size() - 1).takesText();
        }
    }

    public static final CommandCatalog EMPTY = new CommandCatalog(null, List.of(), Map.of());

    private final String revision;
    private final List<Entry> entries;
    private final Map<String, Entry> names;

    private CommandCatalog(String revision, List<Entry> entries, Map<String, Entry> names) {
        this.revision = revision;
        this.entries = entries;
        this.names = names;
    }

    /** Null until Takaro has sent a catalog. */
    public String revision() { return revision; }

    public List<Entry> entries() { return entries; }

    /** Every trigger and alias, lower case; a trigger wins over another command's alias. */
    public Map<String, Entry> names() { return names; }

    public Entry find(String typed) {
        return typed == null ? null : names.get(typed.toLowerCase(Locale.ROOT));
    }

    /** Parses the arguments of {@code syncCommandCatalog}; throws on a malformed snapshot. */
    public static CommandCatalog parse(JsonObject args) {
        if (args == null || !args.has("revision") || !args.get("revision").isJsonPrimitive()
                || !args.has("commands") || !args.get("commands").isJsonArray()) {
            throw new IllegalArgumentException("syncCommandCatalog requires 'revision' and 'commands'");
        }
        JsonArray rows = args.getAsJsonArray("commands");
        if (rows.size() > MAX_COMMANDS) {
            throw new IllegalArgumentException("syncCommandCatalog allows at most " + MAX_COMMANDS + " commands");
        }
        List<Entry> entries = new ArrayList<>();
        Map<String, Entry> names = new LinkedHashMap<>();
        List<Map.Entry<String, Entry>> aliases = new ArrayList<>();
        for (JsonElement el : rows) {
            if (!el.isJsonObject()) throw new IllegalArgumentException("syncCommandCatalog: a command is not an object");
            JsonObject row = el.getAsJsonObject();
            String trigger = name(row.get("trigger"));
            if (trigger == null) {
                throw new IllegalArgumentException("syncCommandCatalog requires a 'trigger' without spaces for every command");
            }
            List<Argument> arguments = new ArrayList<>();
            if (row.has("arguments") && row.get("arguments").isJsonArray()) {
                for (JsonElement a : row.getAsJsonArray("arguments")) {
                    if (!a.isJsonObject()) continue;
                    JsonObject ao = a.getAsJsonObject();
                    String argName = text(ao, "name");
                    if (argName.isBlank()) continue;
                    int position = ao.has("position") && ao.get("position").isJsonPrimitive()
                            ? ao.get("position").getAsInt() : arguments.size();
                    arguments.add(new Argument(argName.strip(), text(ao, "type"), text(ao, "helpText"), position));
                }
                arguments.sort(Comparator.comparingInt(Argument::position));
            }
            List<String> rowAliases = new ArrayList<>();
            if (row.has("aliases") && row.get("aliases").isJsonArray()) {
                for (JsonElement raw : row.getAsJsonArray("aliases")) {
                    String alias = name(raw);
                    if (alias != null && !alias.equals(trigger) && !rowAliases.contains(alias)) rowAliases.add(alias);
                }
            }
            String description = row.has("description") && row.get("description").isJsonPrimitive()
                    ? row.get("description").getAsString() : null;
            Entry entry = new Entry(trigger, List.copyOf(rowAliases), text(row, "helpText"), description,
                    List.copyOf(arguments));
            entries.add(entry);
            names.put(trigger, entry);
            for (String alias : rowAliases) aliases.add(Map.entry(alias, entry));
        }
        for (Map.Entry<String, Entry> alias : aliases) names.putIfAbsent(alias.getKey(), alias.getValue());
        entries.sort(Comparator.comparing(Entry::trigger));
        return new CommandCatalog(args.get("revision").getAsString(), List.copyOf(entries),
                Collections.unmodifiableMap(names));
    }

    private static String name(JsonElement v) {
        if (v == null || !v.isJsonPrimitive()) return null;
        String s = v.getAsString().strip().toLowerCase(Locale.ROOT);
        return NAME.matcher(s).matches() ? s : null;
    }

    private static String text(JsonObject o, String key) {
        JsonElement v = o.get(key);
        return v != null && v.isJsonPrimitive() ? v.getAsString() : "";
    }
}
