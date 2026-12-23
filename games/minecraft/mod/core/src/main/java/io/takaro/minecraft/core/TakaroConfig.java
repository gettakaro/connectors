package io.takaro.minecraft.core;

import java.util.Objects;
import java.util.function.Function;

/**
 * The settings in use. Fields are volatile because the config watcher replaces them while the
 * websocket threads read them.
 */
public class TakaroConfig {
    /** The URL a new config file is written with. */
    public static final String DEFAULT_WS_URL = "wss://connect.takaro.io/";

    private volatile String wsUrl;
    private volatile String identityToken;
    private volatile String registrationToken;
    private volatile boolean reconnectEnabled = true;
    private volatile long reconnectDelay = 1000;
    private volatile long maxReconnectDelay = 60000;
    private volatile double backoffMultiplier = 2.0;
    private volatile boolean debugEnabled = false;
    private volatile String targetPolicy = "enforce";
    private volatile boolean mapEnabled = false;
    private volatile String serverChatName = "";
    private volatile String partnerId = "";

    public String getWsUrl() { return wsUrl; }
    public void setWsUrl(String wsUrl) { this.wsUrl = wsUrl; }

    public String getIdentityToken() { return identityToken; }
    public void setIdentityToken(String identityToken) { this.identityToken = identityToken; }

    public String getRegistrationToken() { return registrationToken; }
    public void setRegistrationToken(String registrationToken) { this.registrationToken = registrationToken; }

    public boolean isReconnectEnabled() { return reconnectEnabled; }
    public void setReconnectEnabled(boolean reconnectEnabled) { this.reconnectEnabled = reconnectEnabled; }

    public long getReconnectDelay() { return reconnectDelay; }
    public void setReconnectDelay(long reconnectDelay) { this.reconnectDelay = reconnectDelay; }

    public long getMaxReconnectDelay() { return maxReconnectDelay; }
    public void setMaxReconnectDelay(long maxReconnectDelay) { this.maxReconnectDelay = maxReconnectDelay; }

    public double getBackoffMultiplier() { return backoffMultiplier; }
    public void setBackoffMultiplier(double backoffMultiplier) { this.backoffMultiplier = backoffMultiplier; }

    public boolean isDebugEnabled() { return debugEnabled; }
    public void setDebugEnabled(boolean debugEnabled) { this.debugEnabled = debugEnabled; }

    /** enforce (default), warn or off — how strictly the build target must match this server. */
    public String getTargetPolicy() { return targetPolicy; }
    public void setTargetPolicy(String targetPolicy) { this.targetPolicy = targetPolicy; }

    /**
     * Serve the world map. The map needs Takaro protocol v1, which the connector always offers;
     * this only adds the {@code map} capability.
     */
    public boolean isMapEnabled() { return mapEnabled; }
    public void setMapEnabled(boolean mapEnabled) { this.mapEnabled = mapEnabled; }

    /**
     * The sender name for Takaro's messages when Takaro sends none of its own. Empty means no
     * sender. A change applies to the next message, without a reconnect.
     */
    public String getServerChatName() { return serverChatName; }
    public void setServerChatName(String serverChatName) {
        this.serverChatName = serverChatName == null ? "" : serverChatName;
    }

    /** An ID a hosting provider sets in the environment; sent with every identify. Empty means none. */
    public String getPartnerId() { return partnerId; }
    public void setPartnerId(String partnerId) {
        this.partnerId = partnerId == null ? "" : partnerId.trim();
    }

    /** TAKARO_ENABLED set to false, 0, no or off (any case) switches the connector off. */
    public static boolean switchedOff(Function<String, String> env) {
        String enabled = env.apply("TAKARO_ENABLED");
        if (enabled == null) return false;
        return switch (enabled.trim().toLowerCase(java.util.Locale.ROOT)) {
            case "false", "0", "no", "off" -> true;
            default -> false;
        };
    }

    public void applyEnvOverrides() {
        applyEnvOverrides(System::getenv);
    }

    /** A TAKARO_* variable that is set and not empty wins over the file. */
    public void applyEnvOverrides(Function<String, String> env) {
        String wsUrlEnv = env.apply("TAKARO_WS_URL");
        if (wsUrlEnv != null && !wsUrlEnv.isEmpty()) {
            this.wsUrl = wsUrlEnv;
        }
        String identityEnv = env.apply("TAKARO_IDENTITY_TOKEN");
        if (identityEnv != null && !identityEnv.isEmpty()) {
            this.identityToken = identityEnv;
        }
        String registrationEnv = env.apply("TAKARO_REGISTRATION_TOKEN");
        if (registrationEnv != null && !registrationEnv.isEmpty()) {
            this.registrationToken = registrationEnv;
        }
        String policyEnv = env.apply("TAKARO_TARGET_POLICY");
        if (policyEnv != null && !policyEnv.isEmpty()) {
            this.targetPolicy = policyEnv;
        }
        String debugEnv = env.apply("TAKARO_DEBUG");
        if (debugEnv != null && !debugEnv.isEmpty()) {
            this.debugEnabled = "true".equalsIgnoreCase(debugEnv) || "1".equals(debugEnv);
        }
        String mapEnv = env.apply("TAKARO_MAP");
        if (mapEnv != null && !mapEnv.isEmpty()) {
            this.mapEnabled = "true".equalsIgnoreCase(mapEnv) || "1".equals(mapEnv);
        }
        String partnerEnv = env.apply("TAKARO_PARTNER_ID");
        if (partnerEnv != null && !partnerEnv.trim().isEmpty()) {
            setPartnerId(partnerEnv);
        }
        String chatNameEnv = env.apply("TAKARO_SERVER_CHAT_NAME");
        if (chatNameEnv != null && !chatNameEnv.isEmpty()) {
            this.serverChatName = chatNameEnv;
        }
    }

    /** True when switching from this config to {@code other} needs a new connection. */
    public boolean sameConnection(TakaroConfig other) {
        return Objects.equals(wsUrl, other.wsUrl)
                && Objects.equals(identityToken, other.identityToken)
                && Objects.equals(registrationToken, other.registrationToken)
                && Objects.equals(targetPolicy, other.targetPolicy)
                && reconnectEnabled == other.reconnectEnabled
                && mapEnabled == other.mapEnabled;
    }

    public boolean sameSettings(TakaroConfig other) {
        return sameConnection(other)
                && reconnectDelay == other.reconnectDelay
                && maxReconnectDelay == other.maxReconnectDelay
                && backoffMultiplier == other.backoffMultiplier
                && debugEnabled == other.debugEnabled
                && Objects.equals(serverChatName, other.serverChatName);
    }

    public void copyFrom(TakaroConfig other) {
        wsUrl = other.wsUrl;
        identityToken = other.identityToken;
        registrationToken = other.registrationToken;
        reconnectEnabled = other.reconnectEnabled;
        reconnectDelay = other.reconnectDelay;
        maxReconnectDelay = other.maxReconnectDelay;
        backoffMultiplier = other.backoffMultiplier;
        debugEnabled = other.debugEnabled;
        targetPolicy = other.targetPolicy;
        mapEnabled = other.mapEnabled;
        serverChatName = other.serverChatName;
        partnerId = other.partnerId;
    }

    /** Like {@link #sameConnection}, but a different registration token does not count. */
    public boolean sameConnectionIgnoringToken(TakaroConfig other) {
        return Objects.equals(wsUrl, other.wsUrl)
                && Objects.equals(identityToken, other.identityToken)
                && Objects.equals(targetPolicy, other.targetPolicy)
                && reconnectEnabled == other.reconnectEnabled
                && mapEnabled == other.mapEnabled;
    }
}
