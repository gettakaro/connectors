package io.takaro.zomboid.agent;

import io.takaro.zomboid.agent.hooks.Bridge;
import io.takaro.zomboid.agent.research.CommandProbeRuntime;
import io.takaro.zomboid.core.TakaroConfig;
import io.takaro.zomboid.core.TakaroConnector;

import java.lang.instrument.Instrumentation;
import java.lang.management.ManagementFactory;

/**
 * Project Zomboid Takaro connector agent ({@code Premain-Class}).
 *
 * <p>The connector is injected through {@code JAVA_TOOL_OPTIONS}, so
 * {@code premain} runs in every JVM the image's launch chain spawns (three of
 * them). It therefore does NOT open the Takaro WebSocket here — it only wires up
 * the runtime and installs the hooks. The connector is started from the FIRST
 * {@code RCONServer.update()} tick, which is guaranteed to be the real server
 * JVM, on its main thread, with the game classes loaded (see {@link Bridge}).
 */
public final class TakaroAgent {

    /** Seconds after the tick target is transformed before we WARN about a dead tick hook. */
    private static final long TICK_WATCHDOG_SECONDS = 180L;

    private TakaroAgent() {
    }

    public static void premain(String args, Instrumentation inst) {
        try {
            AgentLog.log("premain: Takaro Project Zomboid connector (M2)");

            // Before anything is instrumented: is this the server build the hooks were
            // pinned to? A refusal installs nothing rather than binding the wrong methods.
            if (!TargetGuard.check()) {
                return;
            }
            // The launcher's probe JVMs (start-server.sh's `java -version`, pzexe's
            // libjvm locator) never load the game, so no hook can bind in them. Installing
            // ByteBuddy there anyway cost each about 1.5 s of the image's 60 s first boot,
            // which a fresh world on 42.23 needs nearly all of to write its role tables.
            if (!gameClassesVisible()) {
                AgentLog.log("premain: no game classes on this JVM's class path (a launcher probe JVM);"
                        + " nothing to install");
                return;
            }
            AgentLog.log("premain: java.version=" + System.getProperty("java.version")
                    + " vendor=" + System.getProperty("java.vm.vendor"));
            AgentLog.log("premain: jvm input args = "
                    + ManagementFactory.getRuntimeMXBean().getInputArguments());
            AgentLog.log("premain: instrumentation retransform=" + inst.isRetransformClassesSupported()
                    + " redefine=" + inst.isRedefineClassesSupported());

            // --- load config (file + env overrides; env wins). Read-only here: premain
            // also runs in the launcher JVMs, so writing waits for the first tick. ---
            ConfigLoader loader = new ConfigLoader();
            TakaroConfig config = loader.load();
            AgentLog.log("premain: wsUrl=" + config.getWsUrl()
                    + " identity=" + (TakaroConfig.isSet(config.getIdentityToken()) ? "set" : "not set yet")
                    + " registration=" + (TakaroConfig.isSet(config.getRegistrationToken()) ? "set" : "MISSING")
                    + " debug=" + config.isDebugEnabled()
                    + " logEvents=" + loader.isLogEvents()
                    + " debugCatalog=" + loader.isDebugCatalog()
                    + " config=" + loader.configFile());

            LocalAccounts.setScope(config.getIdentityToken());

            // --- build the runtime graph ---
            MainThreadQueue queue = new MainThreadQueue();
            PlayerRegistry registry = new PlayerRegistry();
            BanStore banStore = new BanStore();
            Progression progression = new Progression();
            Characters characters = new Characters(() -> Pz.characterFile());
            Reconciler reconciler = new Reconciler(registry, banStore, progression, characters);
            ZomboidAdapter adapter = new ZomboidAdapter(queue, registry, reconciler, banStore, progression,
                    characters, config.isDebugEnabled());
            TakaroConnector connector = new TakaroConnector(adapter, config);

            // Connector is started from the first tick (right JVM + main thread). Only
            // then does the loader create the config file or give it an identity, and
            // start watching it for a new token.
            Runnable starter = () -> {
                ConfigFiles.Resolved ready = loader.prepareForStart();
                config.copyFrom(ready.config);
                LocalAccounts.setScope(config.getIdentityToken());
                adapter.buildItemIconsThen(connector::connect);
                if (CommandProbeRuntime.enabled()) {
                    CommandProbeRuntime.start(queue);
                }
                if (config.isProtocolV1Enabled()) {
                    adapter.startMap();
                }
                loader.startWatching(changed -> {
                    LocalAccounts.setScope(changed.config.getIdentityToken());
                    connector.applyConfig(changed.config);
                    if (config.isProtocolV1Enabled()) {
                        adapter.startMap();
                    }
                });
            };
            Bridge.configure(queue, reconciler, registry, progression, characters, starter,
                    loader.isLogEvents(), loader.isDebugCatalog());

            // --- install hooks (binds only in the JVM that loads the game classes) ---
            HookInstaller.install(inst);
            var unbound = HookInstaller.unboundHooks();
            AgentLog.log(unbound.isEmpty()
                    ? "premain: hooks installed"
                    : "premain: hooks installed; unbound: " + unbound);

            startTickWatchdog();

            Runtime.getRuntime().addShutdownHook(new Thread(() -> {
                try {
                    loader.stopWatching();
                    connector.shutdown();
                } catch (Throwable ignored) {
                    // best effort on JVM shutdown
                }
            }, "takaro-shutdown"));
        } catch (Throwable t) {
            AgentLog.error("premain failed", t);
        }
    }

    /** True when this JVM can load the game's server classes, i.e. it is the server JVM. */
    static boolean gameClassesVisible() {
        return ClassLoader.getSystemResource("zombie/network/GameServer.class") != null;
    }

    /** Entry point for dynamic attach; handy for debugging. */
    public static void agentmain(String args, Instrumentation inst) {
        premain(args, inst);
    }

    /**
     * Loud failure if the tick hook never fires even though its carrier class
     * ({@code RCONServer}) was transformed — i.e. the matcher bound nothing. In
     * the probe JVMs the game classes are never loaded, so the watchdog stays
     * silent there and only speaks in the real server JVM.
     */
    private static void startTickWatchdog() {
        Thread t = new Thread(() -> {
            long deadlineHit = 0L;
            try {
                while (true) {
                    Thread.sleep(5000L);
                    if (Bridge.tickCount() > 0L) {
                        return; // tick hook confirmed — nothing to warn about
                    }
                    if (HookInstaller.sawTickTarget()) {
                        if (deadlineHit == 0L) {
                            deadlineHit = System.currentTimeMillis() + TICK_WATCHDOG_SECONDS * 1000L;
                        } else if (System.currentTimeMillis() >= deadlineHit) {
                            AgentLog.log("WARN ***** tick hook on RCONServer.update() has NOT fired "
                                    + TICK_WATCHDOG_SECONDS + "s after the class was transformed. "
                                    + "The matcher likely bound nothing — the connector will NOT start. "
                                    + "Re-pin the hook with dump-signatures.py. *****");
                            return;
                        }
                    }
                }
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            }
        }, "takaro-tick-watchdog");
        t.setDaemon(true);
        t.start();
    }
}
