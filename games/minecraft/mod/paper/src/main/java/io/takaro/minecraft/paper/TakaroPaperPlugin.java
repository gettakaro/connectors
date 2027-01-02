package io.takaro.minecraft.paper;

import io.takaro.minecraft.core.EventEmitter;
import io.takaro.minecraft.core.GameAdapter;
import io.takaro.minecraft.core.NativeCommands;
import io.takaro.minecraft.core.PlayerNotOnlineException;
import io.takaro.minecraft.core.PlayerProgression;
import io.takaro.minecraft.core.PositionPublisher;
import io.takaro.minecraft.core.config.ConfigFile;
import io.takaro.minecraft.core.map.RegionRenderer;
import io.takaro.minecraft.core.map.WorldMap;
import io.takaro.minecraft.core.TakaroConnector;
import io.takaro.minecraft.core.model.*;
import io.takaro.minecraft.core.target.RuntimeIdentity;
import io.papermc.paper.ServerBuildInfo;
import net.kyori.adventure.text.Component;
import net.kyori.adventure.text.format.NamedTextColor;
import net.kyori.adventure.text.format.TextDecoration;
import net.kyori.adventure.text.serializer.plain.PlainTextComponentSerializer;
import org.bukkit.*;
import org.bukkit.ban.ProfileBanList;
import org.bukkit.entity.EntityType;
import org.bukkit.entity.Item;
import org.bukkit.entity.Player;
import org.bukkit.inventory.ItemStack;
import org.bukkit.plugin.java.JavaPlugin;

import java.time.Instant;
import java.util.*;
import java.util.concurrent.ConcurrentHashMap;
import java.util.stream.Collectors;

public class TakaroPaperPlugin extends JavaPlugin implements GameAdapter {

    private TakaroConnector connector;
    private volatile EventEmitter eventEmitter;
    private final PositionPublisher positionPublisher = new PositionPublisher();
    private final ConcurrentHashMap<String, PlayerLocation> lastKnownLocations = new ConcurrentHashMap<>();
    private final PlayerProgression progression = new PlayerProgression();
    private NativeCommands nativeCommands;
    private PaperNativeCommands paperCommands;

    @Override
    public void onEnable() {
        // Writes the commented config.yml from the jar when there is none yet.
        saveDefaultConfig();

        // Listeners first: a token pasted later connects without a restart, and the
        // listeners skip events while there is no connection.
        getServer().getPluginManager().registerEvents(new TakaroPaperEventListener(this), this);

        ConfigFile configFile = new ConfigFile(
                getDataFolder().toPath().resolve("config.yml"), new PaperYamlConfigFormat(), this);
        connector = new TakaroConnector(this, configFile);
        nativeCommands = new NativeCommands(this::logInfo);
        paperCommands = new PaperNativeCommands(nativeCommands, this::logInfo);
        paperCommands.enable();
        nativeCommands.onCatalogChange(catalog -> {
            if (isEnabled()) Bukkit.getScheduler().runTask(this, paperCommands::reconcile);
        });
        connector.useNativeCommands(nativeCommands);
        connector.start();

        Bukkit.getScheduler().runTaskTimer(this, () -> recordProgression(), 20L, 20L);
        // Check twice a second; the shared core waits for a receipt ACK before the next capture.
        Bukkit.getScheduler().runTaskTimer(this,
                () -> positionPublisher.capture(this, eventEmitter), 10L, 10L);
    }

    @Override
    public void onDisable() {
        emitDisconnectForOnlinePlayers();
        if (connector != null) {
            connector.shutdown();
        }
        if (paperCommands != null) {
            paperCommands.disable();
        }
    }

    /**
     * Paper disables plugins before it kicks the players still online at shutdown, so the quit
     * listener never reaches Takaro and Takaro would keep them marked online. Emit
     * player-disconnected for each of them before the connector shuts down.
     */
    private void emitDisconnectForOnlinePlayers() {
        EventEmitter emitter = eventEmitter;
        if (emitter == null) return;
        int emitted = 0;
        for (Player player : Bukkit.getOnlinePlayers()) {
            try {
                String gameId = player.getUniqueId().toString();
                getPlayerLocation(gameId); // warm cache before player is removed from list
                emitter.emitPlayerDisconnected(gameId, player.getName());
                emitted++;
            } catch (Exception e) {
                getLogger().warning("Failed to emit player-disconnected on shutdown: " + e.getMessage());
            }
        }
        if (emitted > 0) {
            // give the frames time to reach Takaro before the socket is torn down
            try {
                Thread.sleep(750);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            }
        }
    }

    public EventEmitter getEventEmitter() {
        return eventEmitter;
    }

    /** What Paper itself says it is — the guard compares this with the jar's stamp. */
    @Override
    public RuntimeIdentity getRuntimeIdentity() {
        ServerBuildInfo info = ServerBuildInfo.buildInfo();
        // A locally built Paper jar carries no build number; null tells the guard "unknown" rather than naming a build.
        String build = info.buildNumber().isPresent() ? Integer.toString(info.buildNumber().getAsInt()) : null;
        return new RuntimeIdentity(info.minecraftVersionId(), "paper", build, Runtime.version().feature());
    }

    // --- GameAdapter: Logging ---

    @Override
    public void logInfo(String msg) {
        getLogger().info(msg);
    }

    @Override
    public void logWarning(String msg) {
        getLogger().warning(msg);
    }

    @Override
    public void logDebug(String msg) {
        getLogger().info("[DEBUG] " + msg);
    }

    @Override
    public void runOnMainThread(Runnable task) {
        Bukkit.getScheduler().runTask(this, task);
    }

    // --- GameAdapter: Player queries ---

    @Override
    public PlayerInfo getPlayer(String gameId) {
        Player player = Bukkit.getPlayer(UUID.fromString(gameId));
        return player != null ? toPlayerInfo(player) : null;
    }

    @Override
    public List<PlayerInfo> getPlayers() {
        return Bukkit.getOnlinePlayers().stream()
                .map(this::toPlayerInfo)
                .collect(Collectors.toList());
    }

    @Override
    public PlayerLocation getPlayerLocation(String gameId) {
        Player player = Bukkit.getPlayer(UUID.fromString(gameId));
        if (player == null) return lastKnownLocations.get(gameId);
        var playerLoc = player.getLocation();
        PlayerLocation loc = new PlayerLocation(playerLoc.getX(), playerLoc.getY(), playerLoc.getZ(), mapDimension(playerLoc.getWorld()));
        lastKnownLocations.put(gameId, loc);
        return loc;
    }

    @Override
    public List<InventoryItem> getPlayerInventory(String gameId) {
        Player player = Bukkit.getPlayer(UUID.fromString(gameId));
        if (player == null) return Collections.emptyList();
        List<InventoryItem> items = new ArrayList<>();
        for (ItemStack stack : player.getInventory().getContents()) {
            if (stack != null && stack.getType() != Material.AIR) {
                items.add(new InventoryItem(
                        stack.getType().getKey().toString(),
                        PaperNames.itemName(stack.getType()),
                        stack.getAmount(),
                        ""
                ));
            }
        }
        return items;
    }

    @Override
    public PlayerProgression progression() { return progression; }

    private void recordProgression() {
        Bukkit.getOnlinePlayers().forEach(this::recordProgression);
    }

    void recordProgression(Player player) {
        progression.record(player.getUniqueId().toString(),
                player.getLevel(), player.getExp(), player.getTotalExperience());
    }

    // --- GameAdapter: World queries ---

    @Override
    public List<GameItem> listItems() {
        List<GameItem> items = new ArrayList<>();
        for (Material mat : Material.values()) {
            if (mat.isItem() && !mat.isLegacy()) {
                items.add(new GameItem(
                        mat.getKey().toString(),
                        PaperNames.itemName(mat),
                        ""
                ));
            }
        }
        return items;
    }

    @Override
    public List<GameEntity> listEntities() {
        List<GameEntity> entities = new ArrayList<>();
        for (EntityType type : EntityType.values()) {
            if (type.isAlive() && type != EntityType.PLAYER) {
                String category = type.getEntityClass() != null
                        && org.bukkit.entity.Monster.class.isAssignableFrom(type.getEntityClass())
                        ? "hostile" : "friendly";
                entities.add(new GameEntity(
                        type.getKey().toString(),
                        PaperNames.entityName(type),
                        "",
                        category
                ));
            }
        }
        return entities;
    }

    @Override
    public List<GameLocation> listLocations() {
        return Collections.emptyList();
    }

    // --- GameAdapter: Player actions ---

    @Override
    public void giveItem(String gameId, String itemCode, int amount, String quality) {
        Player player = Bukkit.getPlayer(UUID.fromString(gameId));
        if (player == null) throw new PlayerNotOnlineException(gameId);
        Material mat = Material.matchMaterial(itemCode);
        if (mat == null || !mat.isItem()) throw new IllegalArgumentException("unknown item: " + itemCode);
        // Like vanilla /give: what does not fit lands at the player's feet instead of being lost.
        for (ItemStack left : player.getInventory().addItem(new ItemStack(mat, amount)).values()) {
            int count = left.getAmount();
            while (count > 0) {
                int part = Math.min(count, mat.getMaxStackSize());
                Item dropped = player.getWorld().dropItem(player.getLocation(), new ItemStack(mat, part));
                dropped.setPickupDelay(0);
                dropped.setOwner(player.getUniqueId());
                count -= part;
            }
        }
    }

    @Override
    public void sendMessage(ChatLine line, String recipientGameId) {
        Component component = render(line);
        if (recipientGameId != null) {
            Player player = Bukkit.getPlayer(UUID.fromString(recipientGameId));
            if (player != null) {
                player.sendMessage(component);
            }
        } else {
            Bukkit.broadcast(component);
        }
    }

    private static Component render(ChatLine line) {
        if (!line.hasSender()) {
            return Component.text(line.message());
        }
        Component text = Component.translatable(line.translationKey(), line.plainText(),
                Component.text(line.sender()), Component.text(line.message()));
        return line.whisper() ? text.color(NamedTextColor.GRAY).decorate(TextDecoration.ITALIC) : text;
    }

    @Override
    public CommandResult executeConsoleCommand(String command) {
        try {
            StringBuilder output = new StringBuilder();
            var sender = Bukkit.createCommandSender(message -> {
                output.append(PlainTextComponentSerializer.plainText().serialize(message)).append('\n');
                Bukkit.getConsoleSender().sendMessage(message); // keep the line in the server log
            });
            boolean success = Bukkit.dispatchCommand(sender, command);
            return new CommandResult(success, output.toString().stripTrailing(), null);
        } catch (Exception e) {
            // Bukkit wraps the real failure in a CommandException that only names the command.
            Throwable cause = e.getCause() != null ? e.getCause() : e;
            return new CommandResult(false, "", cause.getMessage());
        }
    }

    @Override
    public void teleportPlayer(String gameId, double x, double y, double z, String dimension) {
        Player player = Bukkit.getPlayer(UUID.fromString(gameId));
        if (player == null) throw new PlayerNotOnlineException(gameId);
        if (player.isDead()) throw new IllegalStateException("player " + gameId + " is dead");
        org.bukkit.World world = dimension != null ? getWorldForDimension(dimension) : player.getWorld();
        if (world == null) world = player.getWorld();
        player.teleport(new Location(world, x, y, z));
    }

    @Override
    public void kickPlayer(String gameId, String reason) {
        Player player = Bukkit.getPlayer(UUID.fromString(gameId));
        if (player != null) {
            player.kick(Component.text(reason));
        }
    }

    @Override
    public void banPlayer(String gameId, String reason, String expiresAt) {
        ProfileBanList banList = Bukkit.getBanList(BanList.Type.PROFILE);
        UUID uuid = UUID.fromString(gameId);
        OfflinePlayer offlinePlayer = Bukkit.getOfflinePlayer(uuid);
        var profile = offlinePlayer.getPlayerProfile();

        Date expiry = null;
        if (expiresAt != null) {
            expiry = Date.from(Instant.parse(expiresAt));
        }
        banList.addBan(profile, reason, expiry, "Takaro");

        Player player = Bukkit.getPlayer(uuid);
        if (player != null) {
            player.kick(Component.text("Banned: " + reason));
        }
    }

    @Override
    public void unbanPlayer(String gameId) {
        ProfileBanList banList = Bukkit.getBanList(BanList.Type.PROFILE);
        OfflinePlayer offlinePlayer = Bukkit.getOfflinePlayer(UUID.fromString(gameId));
        banList.pardon(offlinePlayer.getPlayerProfile());
    }

    @Override
    public List<io.takaro.minecraft.core.model.BanEntry> listBans() {
        ProfileBanList banList = Bukkit.getBanList(BanList.Type.PROFILE);
        List<io.takaro.minecraft.core.model.BanEntry> bans = new ArrayList<>();
        for (org.bukkit.BanEntry<?> entry : banList.getEntries()) {
            // getBanTarget() returns PlayerProfile for ProfileBanList
            Object target = entry.getBanTarget();
            String uuid = "";
            String name = "";
            if (target instanceof com.destroystokyo.paper.profile.PlayerProfile profile) {
                uuid = profile.getId() != null ? profile.getId().toString() : "";
                name = profile.getName() != null ? profile.getName() : "";
                // A ban placed while the player was offline stores the profile without a name.
                if (name.isEmpty() && profile.getId() != null) {
                    String known = Bukkit.getOfflinePlayer(profile.getId()).getName();
                    name = known != null ? known : "";
                }
            }
            String expiresAt = entry.getExpiration() != null ? entry.getExpiration().toInstant().toString() : null;
            bans.add(new io.takaro.minecraft.core.model.BanEntry(uuid, name, entry.getReason(), expiresAt));
        }
        return bans;
    }

    @Override
    public void shutdownServer() {
        Bukkit.shutdown();
    }

    @Override
    public void setEventEmitter(EventEmitter emitter) {
        this.eventEmitter = emitter;
    }

    // --- Helpers ---

    PlayerInfo toPlayerInfo(Player player) {
        return PlayerInfo.of(
                player.getUniqueId().toString(),
                player.getName(),
                player.getAddress() != null ? player.getAddress().getAddress().getHostAddress() : "",
                player.getPing()
        );
    }

    // --- GameAdapter: World map ---

    @Override
    public List<WorldMap.Dimension> mapDimensions() {
        List<WorldMap.Dimension> out = new ArrayList<>();
        Set<String> seen = new HashSet<>();
        for (org.bukkit.World world : Bukkit.getWorlds()) {
            String id = mapDimension(world);
            if (!seen.add(id)) continue; // extra worlds of the same kind: the first one is the map
            java.nio.file.Path folder = world.getWorldFolder().toPath();
            switch (world.getEnvironment()) {
                case NETHER -> out.add(new WorldMap.Dimension(id, "Nether", folder.resolve("DIM-1").resolve("region"), true));
                case THE_END -> out.add(new WorldMap.Dimension(id, "The End", folder.resolve("DIM1").resolve("region"), false));
                case NORMAL -> out.add(0, new WorldMap.Dimension(id, "Overworld", folder.resolve("region"), false));
                default -> out.add(new WorldMap.Dimension(id, world.getName(), folder.resolve("region"), false));
            }
        }
        return out;
    }

    @Override
    public RegionRenderer.BlockColors mapColors() {
        // Vanilla's own map colours (MapColor), the ones an in-game filled map uses.
        Map<String, Integer> colors = new HashMap<>();
        for (Material material : Material.values()) {
            if (material.isLegacy() || !material.isBlock()) continue;
            try {
                int rgb = material.createBlockData().getMapColor().asRGB();
                colors.put(material.getKey().toString(), rgb == 0 ? RegionRenderer.BlockColors.NONE : rgb);
            } catch (RuntimeException e) {
                // a block without block data; the map shows through it
            }
        }
        return name -> colors.getOrDefault(name, RegionRenderer.BlockColors.NONE);
    }

    String mapDimension(org.bukkit.World world) {
        if (world == null) return "overworld";
        return switch (world.getEnvironment()) {
            case NORMAL -> "overworld";
            case NETHER -> "nether";
            case THE_END -> "the_end";
            default -> world.getName();
        };
    }

    private org.bukkit.World getWorldForDimension(String dimension) {
        return switch (dimension) {
            case "overworld" -> Bukkit.getWorlds().stream()
                    .filter(w -> w.getEnvironment() == org.bukkit.World.Environment.NORMAL)
                    .findFirst().orElse(null);
            case "nether" -> Bukkit.getWorlds().stream()
                    .filter(w -> w.getEnvironment() == org.bukkit.World.Environment.NETHER)
                    .findFirst().orElse(null);
            case "the_end" -> Bukkit.getWorlds().stream()
                    .filter(w -> w.getEnvironment() == org.bukkit.World.Environment.THE_END)
                    .findFirst().orElse(null);
            default -> Bukkit.getWorld(dimension);
        };
    }
}
