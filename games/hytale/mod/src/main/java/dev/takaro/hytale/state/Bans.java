package dev.takaro.hytale.state;

import com.google.gson.JsonElement;

import java.time.Instant;
import java.time.LocalDate;
import java.time.LocalDateTime;
import java.time.OffsetDateTime;
import java.time.ZoneOffset;
import java.time.format.DateTimeParseException;
import java.util.HashMap;
import java.util.Map;

/**
 * Pure mapping helpers between Hytale's ban model and Takaro's {@code IBan} shape.
 *
 * <p>Takaro expects {@code {player: {gameId, name, platformId}, reason, expiresAt}}, where
 * {@code expiresAt} is an ISO-8601 instant or null for a permanent ban.
 *
 * <p>No Hytale imports, so this is unit-testable without the server jar.
 */
public final class Bans {
    private Bans() {
    }

    /**
     * banPlayer's expiresAt: null when absent or JSON null (a permanent ban), else the moment the
     * ban ends. Anything else that is not an ISO 8601 date (blank text, a number, an object) is
     * refused, never read as permanent. A date without a zone is UTC.
     *
     * @throws IllegalArgumentException with an {@code invalid_args} message
     */
    public static Instant readExpiresAt(JsonElement value) {
        if (value == null || value.isJsonNull()) {
            return null;
        }
        Instant parsed = value.isJsonPrimitive() && value.getAsJsonPrimitive().isString()
            ? parseIso(value.getAsString().trim()) : null;
        if (parsed == null) {
            throw new IllegalArgumentException("invalid_args: Could not parse expiresAt: " + value);
        }
        return parsed;
    }

    private static Instant parseIso(String text) {
        try {
            return OffsetDateTime.parse(text).toInstant();
        } catch (DateTimeParseException e) {
            // no zone given
        }
        try {
            return LocalDateTime.parse(text).toInstant(ZoneOffset.UTC);
        } catch (DateTimeParseException e) {
            // not a date and time
        }
        try {
            return LocalDate.parse(text).atStartOfDay(ZoneOffset.UTC).toInstant();
        } catch (DateTimeParseException e) {
            return null;
        }
    }

    /**
     * Takaro sends a permanent ban as a far-future expiresAt (3021-01-01). Stored as a timed ban
     * the game shows its timed-ban text, which the 0.7.7 client cannot display, and lists it as
     * timed. Anything more than 100 years out is treated as permanent (null).
     */
    public static Instant gameExpiry(Instant expiresAt, Instant now) {
        if (expiresAt == null) {
            return null;
        }
        return expiresAt.isAfter(now.plus(java.time.Duration.ofDays(36500))) ? null : expiresAt;
    }

    /**
     * The disconnect text a banned online player sees. The 0.7.7 client shows "Lost connection to
     * the server." for the game's own timed-ban message, so the plugin disconnects with this
     * plain text before storing the ban.
     */
    public static String disconnectText(String reason, Instant expiresOn) {
        String why = reason == null || reason.isBlank() ? "No reason." : reason;
        if (expiresOn == null) {
            return "You are permanently banned! Reason: " + why;
        }
        String until = java.time.format.DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm 'UTC'")
            .withZone(java.time.ZoneOffset.UTC).format(expiresOn);
        return "You are banned until " + until + ". Reason: " + why;
    }

    /**
     * Build one row of Takaro's listBans response.
     *
     * @param gameId    banned player's game id (UUID string), never null
     * @param name      last known name, or null if the server has never seen the player
     * @param reason    ban reason, or null
     * @param expiresOn expiry instant, or null for a permanent ban
     */
    public static Map<String, Object> toIBan(String gameId, String name, String reason, Instant expiresOn) {
        Map<String, Object> player = new HashMap<>();
        player.put("gameId", gameId);
        // Takaro's BanDTO validates player.name with isString. A Hytale Ban carries no
        // name, so a target that is not in the known-players ledger (banned by UUID, or banned
        // before this build started keeping the ledger) used to send name:null - and Takaro
        // rejected the WHOLE listBans response with
        //   "An instance of BanDTO has failed the validation: property player.name ... isString".
        // The gameId is a truthful stand-in; it is never null.
        player.put("name", name == null || name.trim().isEmpty() ? gameId : name);
        player.put("platformId", "hytale:" + gameId);

        Map<String, Object> ban = new HashMap<>();
        ban.put("player", player);
        ban.put("reason", reason);
        ban.put("expiresAt", expiresOn == null ? null : expiresOn.toString());
        return ban;
    }
}
