package io.takaro.minecraft.core;

import java.util.ArrayList;
import java.util.List;

/**
 * Splits what a player typed after a command name the way Takaro's chat parser does, so a native
 * command gets the same arguments as the same line typed with the chat prefix: on whitespace, a
 * token that starts with a quote runs to the matching quote that ends a word, and a trailing
 * free-text argument keeps the rest of the line verbatim.
 */
public final class CommandLine {

    static final int MAX_ARGS = 32;
    static final int MAX_ARG_UNITS = 256;

    private CommandLine() {}

    private record Token(String value, int start) {}

    public static List<String> split(String text, CommandCatalog.Entry entry) {
        String line = text == null ? "" : text;
        List<Token> tokens = tokenize(line);
        List<String> out = new ArrayList<>();
        int expected = entry.arguments().size();
        for (int i = 0; i < tokens.size(); i++) {
            if (entry.lastArgumentTakesText() && expected == i + 1 && i + 1 < tokens.size()) {
                String rest = line.substring(tokens.get(i).start()).stripTrailing();
                // Over the limit for one argument: Takaro joins the separate tokens itself.
                if (rest.length() <= MAX_ARG_UNITS) {
                    out.add(rest);
                    return out;
                }
            }
            out.add(tokens.get(i).value());
        }
        return out;
    }

    /** Takaro accepts at most 32 arguments of 256 UTF-16 units each. */
    public static boolean fits(List<String> args) {
        if (args.size() > MAX_ARGS) return false;
        for (String a : args) if (a.length() > MAX_ARG_UNITS) return false;
        return true;
    }

    private static List<Token> tokenize(String s) {
        List<Token> out = new ArrayList<>();
        int i = 0;
        while (i < s.length()) {
            if (Character.isWhitespace(s.charAt(i))) { i++; continue; }
            int start = i;
            char c = s.charAt(i);
            if (c == '"' || c == '\'') {
                int close = i + 1;
                while (close < s.length()
                        && !(s.charAt(close) == c && (close + 1 == s.length() || Character.isWhitespace(s.charAt(close + 1))))) {
                    close++;
                }
                if (close < s.length()) {
                    out.add(new Token(s.substring(i + 1, close), start));
                    i = close + 1;
                    continue;
                }
            }
            while (i < s.length() && !Character.isWhitespace(s.charAt(i))) i++;
            out.add(new Token(s.substring(start, i), start));
        }
        return out;
    }
}
