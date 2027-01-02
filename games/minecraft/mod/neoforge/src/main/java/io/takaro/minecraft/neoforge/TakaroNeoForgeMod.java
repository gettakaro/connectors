package io.takaro.minecraft.neoforge;

import io.takaro.minecraft.core.BrigadierCommands;
import io.takaro.minecraft.core.ConsoleChat;
import io.takaro.minecraft.core.NativeCommands;
import io.takaro.minecraft.core.EventEmitter;
import io.takaro.minecraft.core.PositionPublisher;
import io.takaro.minecraft.core.config.ConfigFile;
import io.takaro.minecraft.core.config.PropertiesConfigFormat;
import io.takaro.minecraft.core.TakaroConnector;
import io.takaro.minecraft.core.model.PlayerInfo;
import net.minecraft.commands.CommandSourceStack;
import net.minecraft.network.chat.Component;
import net.minecraft.server.MinecraftServer;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.world.entity.LivingEntity;
import net.minecraft.world.entity.player.Player;
import net.neoforged.bus.api.EventPriority;
import net.neoforged.bus.api.SubscribeEvent;
import net.neoforged.fml.common.Mod;
import net.neoforged.neoforge.common.NeoForge;
import net.neoforged.neoforge.event.CommandEvent;
import net.neoforged.neoforge.event.OnDatapackSyncEvent;
import net.neoforged.neoforge.event.RegisterCommandsEvent;
import net.neoforged.neoforge.event.ServerChatEvent;
import net.neoforged.neoforge.event.entity.living.LivingDeathEvent;
import net.neoforged.neoforge.event.entity.player.PlayerEvent;
import net.neoforged.neoforge.event.server.ServerStartedEvent;
import net.neoforged.neoforge.event.server.ServerStoppingEvent;
import net.neoforged.neoforge.event.tick.ServerTickEvent;
import org.apache.logging.log4j.LogManager;
import org.apache.logging.log4j.Logger;

import java.nio.file.Path;

@Mod("takaro")
public class TakaroNeoForgeMod {

    private static final Logger LOGGER = LogManager.getLogger("Takaro");
    private volatile TakaroConnector connector;
    private volatile NeoForgeGameAdapter adapter;
    private final PositionPublisher positionPublisher = new PositionPublisher();
    private int ticks;
    private volatile MinecraftServer server;
    private final NativeCommands nativeCommands = new NativeCommands(LOGGER::info);
    private final BrigadierCommands<CommandSourceStack> commands = new BrigadierCommands<>(nativeCommands,
            new BrigadierCommands.Platform<>() {
                @Override
                public String playerGameId(CommandSourceStack source) {
                    ServerPlayer player = source.getPlayer();
                    return player != null ? player.getUUID().toString() : null;
                }

                @Override
                public void reply(CommandSourceStack source, String text) {
                    source.sendSystemMessage(Component.literal(text));
                }
            }, LOGGER::info);

    public TakaroNeoForgeMod() {
        NeoForge.EVENT_BUS.register(this);
        nativeCommands.onCatalogChange(catalog -> {
            MinecraftServer s = server;
            if (s != null) s.execute(() -> refreshCommands(s, false));
        });
    }

    /** Every dispatcher, the first one at startup and a new one on each /reload (worker thread). */
    @SubscribeEvent
    public void onRegisterCommands(RegisterCommandsEvent event) {
        commands.register(event.getDispatcher());
    }

    /**
     * With no player this is the end of a /reload, on the server thread with the new dispatcher
     * live: a catalog change during the reload went into the old one, so reconcile and resend.
     */
    @SubscribeEvent
    public void onDatapackSync(OnDatapackSyncEvent event) {
        MinecraftServer s = server;
        if (event.getPlayer() == null && s != null) refreshCommands(s, true);
    }

    /** On the server thread: bring the live dispatcher in line with the catalog and resend trees. */
    private void refreshCommands(MinecraftServer s, boolean always) {
        try {
            boolean changed = commands.reconcile(s.getCommands().getDispatcher());
            if (!changed && !always) return;
            for (ServerPlayer player : s.getPlayerList().getPlayers()) s.getCommands().sendCommands(player);
        } catch (RuntimeException e) {
            LOGGER.warn("Updating Takaro's game commands failed: {}", e.toString());
        }
    }

    @SubscribeEvent
    public void onServerStarted(ServerStartedEvent event) {
        MinecraftServer server = event.getServer();
        this.server = server;
        // Relative to the server directory, where NeoForge keeps config/.
        Path configPath = Path.of("config", "takaro.properties");
        adapter = new NeoForgeGameAdapter(LOGGER, server);
        connector = new TakaroConnector(adapter, new ConfigFile(configPath, new PropertiesConfigFormat(), adapter));
        connector.useNativeCommands(nativeCommands);
        connector.start();
    }

    @SubscribeEvent
    public void onServerStopping(ServerStoppingEvent event) {
        server = null;
        emitDisconnectForOnlinePlayers(event.getServer());
        if (connector != null) {
            connector.shutdown();
        }
    }

    /**
     * PlayerLoggedOutEvent fires for players still online only after ServerStoppingEvent has
     * closed the connection, so Takaro would keep them marked online. Emit player-disconnected
     * for each of them before the connector shuts down.
     */
    private void emitDisconnectForOnlinePlayers(MinecraftServer server) {
        if (adapter == null || server == null) return;
        EventEmitter emitter = adapter.getEventEmitter();
        if (emitter == null) return;
        if (server.getPlayerList() == null) return;
        int emitted = 0;
        for (ServerPlayer player : server.getPlayerList().getPlayers()) {
            if (player == null) continue;
            try {
                String gameId = player.getUUID().toString();
                adapter.getPlayerLocation(gameId); // warm cache before player is removed from list
                emitter.emitPlayerDisconnected(gameId, player.getName().getString());
                emitted++;
            } catch (Exception e) {
                LOGGER.warn("Failed to emit player-disconnected on shutdown: {}", e.getMessage());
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

    // --- Game Events ---

    @SubscribeEvent
    public void onPlayerLoggedIn(PlayerEvent.PlayerLoggedInEvent event) {
        if (adapter == null) return;
        if (!(event.getEntity() instanceof ServerPlayer player)) return;
        adapter.recordProgression(player);
        EventEmitter emitter = adapter.getEventEmitter();
        if (emitter == null) return;
        emitter.emitPlayerConnected(adapter.toPlayerInfo(player));
    }

    @SubscribeEvent
    public void onPlayerLoggedOut(PlayerEvent.PlayerLoggedOutEvent event) {
        if (adapter == null) return;
        ServerPlayer player = (ServerPlayer) event.getEntity();
        adapter.recordProgression(player);
        EventEmitter emitter = adapter.getEventEmitter();
        if (emitter == null) return;
        String gameId = player.getUUID().toString();
        adapter.getPlayerLocation(gameId); // warm cache before player is removed from list
        emitter.emitPlayerDisconnected(gameId, player.getName().getString());
    }

    @SubscribeEvent
    public void onServerChat(ServerChatEvent event) {
        if (adapter == null) return;
        EventEmitter emitter = adapter.getEventEmitter();
        if (emitter == null) return;
        ServerPlayer player = event.getPlayer();
        emitter.emitChatMessage(
                player.getUUID().toString(),
                player.getGameProfile().name(),
                "global",
                event.getRawText(),
                adapter.getPlayerLocation(player.getUUID().toString())
        );
    }

    /** Runs last, so a command another mod cancels is not reported. */
    @SubscribeEvent(priority = EventPriority.LOWEST)
    public void onCommand(CommandEvent event) {
        if (adapter == null || event.isCanceled()) return;
        if (event.getParseResults().getContext().getSource().getPlayer() != null) return;
        EventEmitter emitter = adapter.getEventEmitter();
        String text = ConsoleChat.sayText(event.getParseResults().getReader().getString());
        if (emitter == null || text == null) return;
        emitter.emitChatMessage(null, null, "global", text);
    }

    @SubscribeEvent
    public void onLivingDeath(LivingDeathEvent event) {
        if (adapter == null) return;
        EventEmitter emitter = adapter.getEventEmitter();
        if (emitter == null) return;
        LivingEntity entity = event.getEntity();

        if (entity instanceof ServerPlayer victim) {
            // Player death
            String attackerGameId = null;
            String attackerName = null;
            if (event.getSource().getEntity() instanceof Player attacker) {
                attackerGameId = attacker.getUUID().toString();
                attackerName = attacker.getGameProfile().name();
            }
            emitter.emitPlayerDeath(
                    victim.getUUID().toString(),
                    victim.getGameProfile().name(),
                    attackerGameId, attackerName,
                    victim.getX(), victim.getY(), victim.getZ(),
                    adapter.mapDimension(victim.level().dimension().identifier())
            );
        } else if (event.getSource().getEntity() instanceof ServerPlayer killer) {
            // Entity killed by player
            var entityKey = net.minecraft.core.registries.BuiltInRegistries.ENTITY_TYPE.getKey(entity.getType());
            String weaponCode = "";
            var mainHand = killer.getMainHandItem();
            if (!mainHand.isEmpty()) {
                var itemKey = net.minecraft.core.registries.BuiltInRegistries.ITEM.getKey(mainHand.getItem());
                weaponCode = itemKey != null ? itemKey.toString() : "";
            }
            emitter.emitEntityKilled(
                    killer.getUUID().toString(),
                    killer.getGameProfile().name(),
                    entityKey != null ? entityKey.toString() : "unknown",
                    weaponCode
            );
        }
    }

    @SubscribeEvent
    public void onServerTick(ServerTickEvent.Post event) {
        if (adapter == null) return;
        int tick = ++ticks;
        if (tick % 20 == 0) {
            adapter.liftExpiredBans();
            adapter.recordProgression();
        }
        if (tick % 10 == 0) positionPublisher.capture(adapter, adapter.getEventEmitter());
    }
}
