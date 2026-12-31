package io.takaro.zomboid.core;

import io.takaro.zomboid.core.model.*;

import java.util.List;

public interface GameAdapter {
    void logInfo(String msg);
    void logWarning(String msg);
    default void logDebug(String msg) {}

    /** The game server's display name, used as the default chat sender name. */
    default String getServerName() { return null; }
    /** The running game build for {@code game.profile}, or {@code null} when unknown. */
    default String getGameVersion() { return null; }
    void runOnMainThread(Runnable task);

    /**
     * Called every time the Takaro WebSocket opens (initial connect and every
     * reconnect). Lets an adapter re-seed its player registry without emitting
     * connect/disconnect events, so a reconnect does not produce a duplicate
     * event storm. Default no-op keeps existing adapters source-compatible.
     */
    default void onConnectionEstablished() {}

    /**
     * Called when the connector switches to another Takaro gameserver (new URL, identity or
     * registration token): drop cached player state, such as last known positions, so none of
     * it is reported to the new gameserver.
     */
    default void forgetPlayerState() {}

    // Player queries
    PlayerInfo getPlayer(String gameId);
    List<PlayerInfo> getPlayers();
    PlayerLocation getPlayerLocation(String gameId);
    List<InventoryItem> getPlayerInventory(String gameId);
    /**
     * The player's Progression Tracks: {@code null} for a player the game does not know, empty for
     * a known player with no tracks. Takaro polls this on every player sync, so it is called off
     * the game thread and answers from cached values.
     */
    default List<ProgressionTrack> getPlayerProgression(String gameId) { return null; }

    // World queries
    List<GameItem> listItems();
    List<GameEntity> listEntities();
    List<GameLocation> listLocations();

    // Player actions
    void giveItem(String gameId, String itemCode, int amount, String quality);
    /**
     * Sends chat as the server. {@code senderName} is the resolved {@link ServerChatName}, or
     * {@code null} for the default rendering ({@link ServerChatName#render}); a {@code null}
     * recipient means everyone.
     */
    void sendMessage(String message, String senderName, String recipientGameId);
    CommandResult executeConsoleCommand(String command);
    void teleportPlayer(String gameId, double x, double y, double z, String dimension);
    void kickPlayer(String gameId, String reason);
    void banPlayer(String gameId, String reason, String expiresAt);
    void unbanPlayer(String gameId);
    List<BanEntry> listBans();
    void shutdownServer();

    // Map (protocol v1 only)

    /**
     * The map Dimensions to declare in the {@code map} capability. Empty (the default) declares
     * no map. May change at runtime; the adapter then calls
     * {@link EventEmitter#capabilitiesChanged()} so the manifest is sent again.
     */
    default List<MapDimension> getMapDimensions() { return List.of(); }

    /**
     * Bytes {@code offset..offset+length-1} (or up to the end) of a Dimension's map image. Throws
     * {@link ProtocolException} with {@code not_found} for an unknown Dimension and
     * {@code invalid_args} for an offset past the end. Called off the game thread.
     */
    default MapImageChunk readMapImage(String dimension, long offset, int length) {
        throw new ProtocolException(ProtocolException.NOT_FOUND, "No map image for dimension " + dimension);
    }

    // Item icons (protocol v1 only)

    /** Whether this adapter serves item art, which declares the {@code items.icons} capability. */
    default boolean supportsItemIcons() { return false; }

    /**
     * The icons for these hashes, in request order, within the {@code getItemIcons} response
     * bound. A hash that cannot be served is left out. Called off the game thread.
     */
    default List<ItemIcon> readItemIcons(List<String> hashes) { return List.of(); }

    // Event wiring
    void setEventEmitter(EventEmitter emitter);
}
