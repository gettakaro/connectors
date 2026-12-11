package io.takaro.zomboid.core;

import com.google.gson.JsonArray;
import com.google.gson.JsonObject;
import io.takaro.zomboid.core.model.MapDimension;
import io.takaro.zomboid.core.model.MapImageInfo;

import java.util.List;

/**
 * The protocol v1 Capability Manifest: the actions this connector really answers, the
 * events it emits, the {@code game.profile} capability, and the {@code map} capability when
 * the game has a map to declare.
 */
public final class Capabilities {

    public static final int POSITION_INTERVAL_SECONDS = 3;

    /** Action capabilities, in the protocol's order. testReachability is not a capability. */
    static final List<String> ACTIONS = List.of(
            "players.list",
            "players.get",
            "players.location",
            "players.inventory",
            "players.teleport",
            "items.list",
            "items.give",
            "entities.list",
            "locations.list",
            "chat.send",
            "console.execute",
            "moderation.kick",
            "moderation.ban",
            "moderation.unban",
            "moderation.listBans",
            "server.shutdown");

    /** Descriptive event entries: one per event type the connector emits. */
    static final List<String> EVENTS = List.of(
            "events.player-connected",
            "events.player-disconnected",
            "events.chat-message",
            "events.player-positions",
            "events.player-death",
            "events.entity-killed",
            "events.log");

    static final String GAME_PROFILE = "game.profile";
    static final String PROGRESSION = "players.progression";
    static final String CHARACTERS = "players.characters";
    static final String ITEM_ICONS = "items.icons";

    private Capabilities() {
    }

    public static JsonArray manifest(List<MapDimension> dimensions) {
        return manifest(dimensions, null);
    }

    public static JsonArray manifest(List<MapDimension> dimensions, String gameVersion) {
        return manifest(dimensions, gameVersion, true, false);
    }

    public static JsonArray manifest(List<MapDimension> dimensions, String gameVersion,
                                     boolean positionsAvailable, boolean itemIcons) {
        JsonArray out = new JsonArray();
        for (String name : ACTIONS) {
            out.add(named(name));
        }
        for (String name : EVENTS) {
            if (name.equals("events.player-positions") && !positionsAvailable) continue;
            JsonObject event = named(name);
            if (name.equals("events.player-positions")) {
                JsonObject parameters = new JsonObject();
                parameters.addProperty("intervalSeconds", POSITION_INTERVAL_SECONDS);
                event.add("parameters", parameters);
            }
            out.add(event);
        }
        // Perks are the server's: it awards the experience, and a client needs an admin
        // capability to overwrite it.
        JsonObject progression = named(PROGRESSION);
        JsonObject progressionParameters = new JsonObject();
        progressionParameters.addProperty("source", "server");
        progression.add("parameters", progressionParameters);
        out.add(progression);
        // The server keeps the survivor, and a dead survivor never comes back.
        JsonObject characters = named(CHARACTERS);
        JsonObject characterParameters = new JsonObject();
        characterParameters.addProperty("held", "server");
        JsonArray ends = new JsonArray();
        ends.add("death");
        characterParameters.add("ends", ends);
        characters.add("parameters", characterParameters);
        out.add(characters);
        JsonObject profile = named(GAME_PROFILE);
        profile.add("parameters", GameProfile.parameters(gameVersion));
        out.add(profile);
        if (itemIcons) {
            out.add(named(ITEM_ICONS));
        }
        if (dimensions != null && !dimensions.isEmpty()) {
            JsonObject map = named("map");
            JsonObject parameters = new JsonObject();
            JsonArray dims = new JsonArray();
            for (MapDimension d : dimensions) {
                dims.add(dimensionJson(d));
            }
            parameters.add("dimensions", dims);
            map.add("parameters", parameters);
            out.add(map);
        }
        return out;
    }

    static JsonObject dimensionJson(MapDimension d) {
        JsonObject dim = new JsonObject();
        dim.addProperty("id", d.id());
        dim.addProperty("name", d.name());

        JsonObject axes = new JsonObject();
        axes.add("horizontal", axis(d.horizontalField(), d.horizontalDirection()));
        axes.add("vertical", axis(d.verticalField(), d.verticalDirection()));
        dim.add("axes", axes);

        JsonObject bounds = new JsonObject();
        bounds.add("horizontal", range(d.horizontalMin(), d.horizontalMax()));
        bounds.add("vertical", range(d.verticalMin(), d.verticalMax()));
        dim.add("bounds", bounds);

        JsonObject source = new JsonObject();
        MapImageInfo image = d.image();
        if (image == null) {
            source.addProperty("type", "none");
        } else {
            source.addProperty("type", "image");
            source.addProperty("revision", image.revision());
            source.addProperty("size", image.size());
            source.addProperty("width", image.width());
            source.addProperty("height", image.height());
            source.addProperty("mimeType", image.mimeType());
        }
        dim.add("source", source);
        return dim;
    }

    private static JsonObject named(String name) {
        JsonObject capability = new JsonObject();
        capability.addProperty("name", name);
        return capability;
    }

    private static JsonObject axis(String field, String direction) {
        JsonObject axis = new JsonObject();
        axis.addProperty("field", field);
        axis.addProperty("direction", direction);
        return axis;
    }

    private static JsonObject range(double min, double max) {
        JsonObject range = new JsonObject();
        range.addProperty("min", min);
        range.addProperty("max", max);
        return range;
    }
}
