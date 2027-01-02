package io.takaro.minecraft.core;

import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import io.takaro.minecraft.core.model.PlayerInfo;
import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.Test;

import java.net.URI;
import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;

import static org.junit.jupiter.api.Assertions.*;

/** The commands.native wire contract (Takaro ADR 0066) through the real WebSocket client. */
class NativeCommandsWireTest {

    private final List<String> sent = new CopyOnWriteArrayList<>();
    private final List<String> replies = new CopyOnWriteArrayList<>();
    private final NativeCommands natives = new NativeCommands(s -> {}, 5_000);

    @AfterEach
    void stop() {
        natives.shutdown();
    }

    private TakaroWebSocketClient client() throws Exception {
        TakaroConfig config = new TakaroConfig();
        config.setIdentityToken("id");
        config.setRegistrationToken("reg");
        TakaroWebSocketClient client = new TakaroWebSocketClient(new URI("ws://localhost:9999"),
                new TakaroConnectorTest.TestAdapter(), config, "config", new EventOutbox(), null) {
            @Override
            public void send(String text) { sent.add(text); }

            @Override
            public boolean isOpen() { return true; }
        };
        natives.bindGame(id -> new PlayerInfo(id, "Actor", null, null, null, PlayerInfo.buildPlatformId(id), null, 0),
                (id, text) -> replies.add(text));
        client.useNativeCommands(natives);
        return client;
    }

    private JsonObject last(String type) {
        for (int i = sent.size() - 1; i >= 0; i--) {
            JsonObject m = JsonParser.parseString(sent.get(i)).getAsJsonObject();
            if (type.equals(m.get("type").getAsString())) return m;
        }
        fail("nothing of type " + type + " in " + sent);
        return null;
    }

    private static String request(String id, String action, String args) {
        return "{\"type\":\"request\",\"requestId\":\"" + id + "\",\"payload\":{\"action\":\"" + action + "\",\"args\":" + args + "}}";
    }

    @Test
    void theCapabilityIsDeclaredOnlyWhenSwitchedOn() throws Exception {
        TakaroWebSocketClient client = client();
        JsonObject cap = null;
        for (var el : client.capabilities()) {
            if (el.getAsJsonObject().get("name").getAsString().equals("commands.native")) cap = el.getAsJsonObject();
        }
        assertNotNull(cap);
        assertEquals("{\"root\":true,\"topLevel\":true,\"descriptions\":true}", cap.get("parameters").toString());
        natives.setEnabled(false);
        assertTrue(client.capabilities().asList().stream()
                .noneMatch(el -> el.getAsJsonObject().get("name").getAsString().equals("commands.native")));
    }

    @Test
    void catalogInvocationAndAnswerRoundTrip() throws Exception {
        TakaroWebSocketClient client = client();
        assertFalse(natives.invoke("u1", "ping", ""), "no catalog yet");
        replies.clear();
        client.onMessage("{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs\",\"protocolVersion\":1}}");

        client.onMessage(request("r1", "syncCommandCatalog", NativeCommandsTest.CATALOG));
        JsonObject ack = last("response");
        assertEquals("r1", ack.get("requestId").getAsString());
        assertTrue(ack.has("payload") && ack.get("payload").isJsonNull(), ack.toString());
        assertFalse(ack.has("error"));
        assertEquals("abc123", natives.catalog().revision());

        client.onMessage(request("r2", "syncCommandCatalog", "{\"revision\":\"x\",\"commands\":[{\"trigger\":\"a b\"}]}"));
        assertEquals("invalid_args", last("response").getAsJsonObject("error").get("code").getAsString());
        assertEquals("abc123", natives.catalog().revision(), "a bad snapshot leaves the last good one");

        assertTrue(natives.invoke("u1", "ping", ""));
        JsonObject inv = last("commandInvocation");
        String id = inv.get("requestId").getAsString();
        client.onMessage("{\"type\":\"commandInvocationResponse\",\"requestId\":\"" + id + "\",\"payload\":{\"outcome\":\"accepted\"}}");
        assertEquals(0, natives.pendingCount());

        assertTrue(natives.invoke("u1", "ping", ""));
        String id2 = last("commandInvocation").get("requestId").getAsString();
        client.onMessage("{\"type\":\"error\",\"requestId\":\"" + id2 + "\",\"payload\":{\"message\":\"nope\"}}");
        assertEquals(List.of("Takaro could not run 'ping'."), replies);

        assertTrue(natives.invoke("u1", "ping", ""));
        client.onClose(1006, "gone", true);
        assertEquals(0, natives.pendingCount());
        assertTrue(replies.get(1).contains("dropped"));
        assertFalse(natives.invoke("u1", "ping", ""), "closed: not sent");
        assertEquals("abc123", natives.catalog().revision(), "the catalog outlives the connection");
    }

    @Test
    void protocolV0NeverCarriesInvocations() throws Exception {
        TakaroWebSocketClient client = client();
        client.onMessage("{\"type\":\"identifyResponse\",\"payload\":{\"gameServerId\":\"gs\",\"protocolVersion\":0}}");
        natives.setCatalog(NativeCommandsTest.catalog());
        assertFalse(natives.invoke("u1", "ping", ""));
        assertTrue(sent.stream().noneMatch(s -> s.contains("commandInvocation")));
    }
}
