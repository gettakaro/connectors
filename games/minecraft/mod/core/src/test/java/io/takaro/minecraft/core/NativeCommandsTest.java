package io.takaro.minecraft.core;

import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import com.mojang.brigadier.CommandDispatcher;
import com.mojang.brigadier.ParseResults;
import com.mojang.brigadier.builder.LiteralArgumentBuilder;
import com.mojang.brigadier.exceptions.CommandSyntaxException;
import io.takaro.minecraft.core.model.PlayerInfo;
import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.Test;

import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;

import static org.junit.jupiter.api.Assertions.*;

class NativeCommandsTest {

    /** The catalog Takaro derives (commandCatalog.ts), trimmed to what matters here. */
    static final String CATALOG = """
            {"revision":"abc123","commands":[
              {"trigger":"ping","aliases":[],"helpText":"Replies pong","arguments":[]},
              {"trigger":"settp","aliases":["sethome"],"helpText":"Save a teleport","description":"Saves where you stand",
               "arguments":[{"name":"tp","type":"string","helpText":"Name","position":0}]},
              {"trigger":"transfer","aliases":[],"helpText":"Give currency",
               "arguments":[{"name":"amount","type":"number","helpText":"","position":1},
                            {"name":"receiver","type":"player","helpText":"","position":0}]},
              {"trigger":"nextdraw","aliases":["NextDraw"],"helpText":"","arguments":[]},
              {"trigger":"list","aliases":[],"helpText":"Takaro's own list","arguments":[]},
              {"trigger":"link","aliases":[],"helpText":"Link your account",
               "arguments":[{"name":"code","type":"string","helpText":"Link code","defaultValue":"","position":0}]}
            ]}""";

    record Player(String gameId) {}

    private final List<String> log = new CopyOnWriteArrayList<>();
    private final List<String> replies = new CopyOnWriteArrayList<>();
    private final List<JsonObject> frames = new CopyOnWriteArrayList<>();
    private volatile boolean transportUp = true;
    private NativeCommands natives;

    private final NativeCommands.Transport transport = frame -> {
        if (!transportUp) return false;
        frames.add(frame);
        return true;
    };

    private NativeCommands natives(long deadlineMillis) {
        natives = new NativeCommands(log::add, deadlineMillis);
        natives.bindGame(id -> new PlayerInfo(id, "Actor", null, null, null, PlayerInfo.buildPlatformId(id), "1.2.3.4", 5),
                (id, text) -> replies.add(id + ": " + text));
        return natives;
    }

    @AfterEach
    void stop() {
        if (natives != null) natives.shutdown();
    }

    static CommandCatalog catalog() {
        return CommandCatalog.parse(JsonParser.parseString(CATALOG).getAsJsonObject());
    }

    // ---- catalog ----

    @Test
    void catalogLowercasesNamesSortsArgumentsAndLetsTriggersWinOverAliases() {
        CommandCatalog c = catalog();
        assertEquals("abc123", c.revision());
        assertEquals(List.of("link", "list", "nextdraw", "ping", "settp", "transfer"),
                c.entries().stream().map(CommandCatalog.Entry::trigger).toList());
        assertSame(c.find("settp"), c.find("SetHome"));
        // "NextDraw" lower-cases to the trigger itself, so it is not kept as an alias.
        assertEquals(List.of(), c.find("nextdraw").aliases());
        CommandCatalog.Entry transfer = c.find("transfer");
        assertEquals("transfer <receiver> <amount>", transfer.usage());
        assertEquals("receiver amount", transfer.argumentHint());
        assertEquals("Saves where you stand", c.find("settp").help());
        assertEquals("Replies pong", c.find("ping").help());
    }

    @Test
    void malformedCatalogIsRefused() {
        assertThrows(IllegalArgumentException.class, () -> CommandCatalog.parse(
                JsonParser.parseString("{\"revision\":\"x\",\"commands\":[{\"trigger\":\"two words\"}]}").getAsJsonObject()));
        assertThrows(IllegalArgumentException.class, () -> CommandCatalog.parse(
                JsonParser.parseString("{\"commands\":[]}").getAsJsonObject()));
        assertThrows(IllegalArgumentException.class, () -> CommandCatalog.parse(
                JsonParser.parseString("{\"revision\":\"x\",\"commands\":[{\"trigger\":\"/ping\"}]}").getAsJsonObject()));
    }

    // ---- arguments, split like Takaro's chat parser ----

    @Test
    void argumentsSplitLikeChat() {
        CommandCatalog c = catalog();
        assertEquals(List.of("my base"), CommandLine.split("my base", c.find("settp")));
        assertEquals(List.of("my base"), CommandLine.split("\"my base\"", c.find("settp")));
        assertEquals(List.of("Observer", "10"), CommandLine.split("Observer 10", c.find("transfer")));
        assertEquals(List.of("Big Bob", "10"), CommandLine.split("\"Big Bob\" 10", c.find("transfer")));
        assertEquals(List.of(), CommandLine.split("", c.find("ping")));
        assertEquals(List.of(), CommandLine.split("   ", c.find("ping")));
        assertEquals(List.of("a", "b"), CommandLine.split("a b", c.find("ping")));
        assertTrue(CommandLine.fits(List.of("x".repeat(256))));
        assertFalse(CommandLine.fits(List.of("x".repeat(257))));
    }

    // ---- invocation ----

    @Test
    void invocationCarriesThePlayerTriggerArgsAndRevision() {
        NativeCommands n = natives(5_000);
        n.setCatalog(catalog());
        n.attach(transport);
        assertTrue(n.invoke("uuid-1", "SetHome", "my base"));
        JsonObject frame = frames.get(0);
        assertEquals("commandInvocation", frame.get("type").getAsString());
        JsonObject p = frame.getAsJsonObject("payload");
        assertEquals(frame.get("requestId").getAsString(), p.get("invocationId").getAsString());
        assertEquals("sethome", p.get("trigger").getAsString());
        assertEquals("[\"my base\"]", p.get("args").toString());
        assertEquals("abc123", p.get("revision").getAsString());
        assertEquals("uuid-1", p.getAsJsonObject("player").get("gameId").getAsString());
        assertEquals("minecraft:uuid-1", p.getAsJsonObject("player").get("platformId").getAsString());
        assertFalse(p.has("rawInput"), "rawInput may hold a link code and Takaro never reads it");
        assertTrue(n.accepted(frame.get("requestId").getAsString()));
        assertEquals(0, n.pendingCount());
        assertEquals(List.of(), replies, "Takaro answers an accepted command itself");
        assertFalse(n.accepted(frame.get("requestId").getAsString()), "settles once");
    }

    @Test
    void linkCodeNeverReachesTheLog() {
        NativeCommands n = natives(5_000);
        n.setCatalog(catalog());
        n.attach(transport);
        n.invoke("uuid-1", "link", "SECRET42");
        assertTrue(log.stream().noneMatch(l -> l.contains("SECRET42")), log.toString());
    }

    @Test
    void withoutAConnectionThePlayerIsToldItDidNotRun() {
        NativeCommands n = natives(5_000);
        n.setCatalog(catalog());
        assertFalse(n.invoke("uuid-1", "ping", ""));
        assertEquals(List.of("uuid-1: " + NativeCommands.text(NativeCommands.Failure.UNAVAILABLE, "ping")), replies);
        n.attach(transport);
        transportUp = false;
        assertFalse(n.invoke("uuid-1", "ping", ""));
        assertEquals(0, n.pendingCount());
        assertTrue(replies.get(1).contains("was not run"));
    }

    @Test
    void refusedTimedOutAndDroppedEachAnswerOnceWithTheRightWording() throws Exception {
        NativeCommands n = natives(150);
        n.setCatalog(catalog());
        n.attach(transport);

        n.invoke("uuid-1", "ping", "");
        assertTrue(n.refused(frames.get(0).get("requestId").getAsString(), "boom"));
        assertEquals("uuid-1: Takaro could not run 'ping'.", replies.get(0));

        n.invoke("uuid-1", "ping", "");
        Thread.sleep(400);
        assertEquals("uuid-1: " + NativeCommands.text(NativeCommands.Failure.TIMEOUT, "ping"), replies.get(1));
        assertTrue(replies.get(1).contains("Check whether it ran"), "a timeout must not say it did not run");
        assertFalse(n.accepted(frames.get(1).get("requestId").getAsString()), "a late answer is dropped");

        n.invoke("uuid-1", "ping", "");
        n.detach(frame -> true);  // another connection: nothing happens
        assertEquals(1, n.pendingCount());
        n.detach(transport);
        assertEquals(0, n.pendingCount());
        assertTrue(replies.get(2).contains("connection to Takaro dropped"));
        assertEquals(3, replies.size());
    }

    @Test
    void busyPlayersAndLongLinesAreRefusedBeforeSending() {
        NativeCommands n = natives(5_000);
        n.setCatalog(catalog());
        n.attach(transport);
        for (int i = 0; i < NativeCommands.MAX_PENDING_PER_PLAYER; i++) assertTrue(n.invoke("uuid-1", "ping", ""));
        assertFalse(n.invoke("uuid-1", "ping", ""));
        assertTrue(replies.get(0).contains("Too many commands"));
        assertTrue(n.invoke("uuid-2", "ping", ""), "another player is not held up");
        assertFalse(n.invoke("uuid-3", "settp", "x".repeat(300)));
        assertTrue(replies.get(1).contains("too long"));
    }

    @Test
    void switchingOffForgetsTheCatalog() {
        NativeCommands n = natives(5_000);
        List<String> seen = new CopyOnWriteArrayList<>();
        n.onCatalogChange(c -> seen.add(String.valueOf(c.revision())));
        n.setCatalog(catalog());
        n.setEnabled(false);
        assertFalse(n.enabled());
        assertNull(n.catalog().revision());
        assertEquals(List.of("abc123", "null"), seen);
    }

    // ---- the Brigadier tree, against a real dispatcher ----

    private BrigadierCommands<Player> tree(NativeCommands n, List<String> sourceReplies) {
        return new BrigadierCommands<>(n, new BrigadierCommands.Platform<>() {
            @Override
            public String playerGameId(Player source) { return source.gameId(); }

            @Override
            public void reply(Player source, String text) { sourceReplies.add(text); }
        }, log::add);
    }

    private static int run(CommandDispatcher<Player> d, String line, Player who) throws CommandSyntaxException {
        ParseResults<Player> parsed = d.parse(line, who);
        return d.execute(parsed);
    }

    @Test
    void topLevelCommandsNeverClaimAnExistingNameAndTheRootReachesThem() throws Exception {
        NativeCommands n = natives(5_000);
        n.attach(transport);
        CommandDispatcher<Player> d = new CommandDispatcher<>();
        int[] vanillaList = {0};
        d.register(LiteralArgumentBuilder.<Player>literal("list").executes(ctx -> ++vanillaList[0]));
        List<String> said = new CopyOnWriteArrayList<>();
        BrigadierCommands<Player> tree = tree(n, said);
        tree.register(d);                 // startup: only the root, no catalog yet
        assertNotNull(d.getRoot().getChild("takaro"));
        assertNull(d.getRoot().getChild("ping"));

        n.setCatalog(catalog());
        assertTrue(tree.reconcile(d));
        Player actor = new Player("uuid-1");
        run(d, "ping", actor);
        run(d, "sethome my base", actor);
        run(d, "transfer Observer 5", actor);
        run(d, "list", actor);             // vanilla's /list, untouched (Brigadier would have merged)
        frames.forEach(f -> n.accepted(f.get("requestId").getAsString()));  // under the per-player limit
        run(d, "takaro list", actor);      // Takaro's list through the root
        run(d, "takaro SetTP \"my base\"", actor);
        assertEquals(1, vanillaList[0]);
        assertEquals(List.of("ping", "sethome", "transfer", "list", "settp"),
                frames.stream().map(f -> f.getAsJsonObject("payload").get("trigger").getAsString()).toList());
        assertEquals("[\"my base\"]", frames.get(1).getAsJsonObject("payload").get("args").toString());
        assertEquals("[\"Observer\",\"5\"]", frames.get(2).getAsJsonObject("payload").get("args").toString());
        assertEquals("[\"my base\"]", frames.get(4).getAsJsonObject("payload").get("args").toString());
        assertEquals(java.util.Set.of("list"), tree.collisions(d));

        run(d, "takaro", actor);
        assertTrue(said.contains(" /takaro list - Takaro's own list"), said.toString());
        assertTrue(said.contains(" /ping - Replies pong"), said.toString());
    }

    @Test
    void aCommandThatLeavesTheCatalogStopsWorkingAndCanComeBack() throws Exception {
        NativeCommands n = natives(5_000);
        n.attach(transport);
        CommandDispatcher<Player> d = new CommandDispatcher<>();
        BrigadierCommands<Player> tree = tree(n, new CopyOnWriteArrayList<>());
        n.setCatalog(catalog());
        tree.register(d);
        tree.reconcile(d);
        Player actor = new Player("uuid-1");
        run(d, "nextdraw", actor);

        n.setCatalog(CommandCatalog.parse(JsonParser.parseString(
                "{\"revision\":\"r2\",\"commands\":[{\"trigger\":\"ping\",\"aliases\":[],\"helpText\":\"\",\"arguments\":[]}]}")
                .getAsJsonObject()));
        assertTrue(tree.reconcile(d));
        assertNull(d.getRoot().getChild("nextdraw"), "removed from the dispatcher");
        assertThrows(CommandSyntaxException.class, () -> run(d, "nextdraw", actor));

        n.setCatalog(catalog());
        tree.reconcile(d);
        run(d, "nextdraw", actor);
        assertEquals(2, frames.size());
    }

    @Test
    void aReloadBuildsANewDispatcherWithTheLatestCatalog() throws Exception {
        NativeCommands n = natives(5_000);
        n.attach(transport);
        BrigadierCommands<Player> tree = tree(n, new CopyOnWriteArrayList<>());
        CommandDispatcher<Player> old = new CommandDispatcher<>();
        tree.register(old);
        CommandDispatcher<Player> rebuilt = new CommandDispatcher<>();
        tree.register(rebuilt);             // /reload, worker thread, before the catalog arrived
        n.setCatalog(catalog());
        tree.reconcile(old);                // the apply raced into the old dispatcher
        assertNull(rebuilt.getRoot().getChild("ping"));
        assertTrue(tree.reconcile(rebuilt), "the after-reload reconcile repairs the live one");
        run(rebuilt, "ping", new Player("uuid-1"));
        assertEquals(1, frames.size());
    }

    @Test
    void onlyAPlayerTypingItThemselvesCanRunACommand() throws Exception {
        NativeCommands n = natives(5_000);
        n.attach(transport);
        n.setCatalog(catalog());
        CommandDispatcher<Player> d = new CommandDispatcher<>();
        List<String> said = new CopyOnWriteArrayList<>();
        BrigadierCommands<Player> tree = tree(n, said);
        tree.register(d);
        tree.reconcile(d);
        // A stand-in for /execute: redirects to the root, so our node is not at the start of the line.
        d.register(LiteralArgumentBuilder.<Player>literal("execute").redirect(d.getRoot()));
        run(d, "execute ping", new Player("uuid-1"));
        run(d, "ping", new Player(null));    // the console
        assertEquals(0, frames.size());
        assertEquals(List.of("Takaro commands must be typed by the player themselves.",
                "Takaro commands can only be run by a player."), said);
    }

    @Test
    void theRootFallsBackWhenAnotherModOwnsIt() throws Exception {
        NativeCommands n = natives(5_000);
        n.attach(transport);
        n.setCatalog(catalog());
        CommandDispatcher<Player> d = new CommandDispatcher<>();
        int[] theirs = {0};
        d.register(LiteralArgumentBuilder.<Player>literal("takaro").executes(ctx -> ++theirs[0]));
        BrigadierCommands<Player> tree = tree(n, new CopyOnWriteArrayList<>());
        tree.register(d);
        assertEquals("takarocmd", tree.rootName(d));
        run(d, "takaro", new Player("uuid-1"));
        run(d, "takarocmd ping", new Player("uuid-1"));
        assertEquals(1, theirs[0]);
        assertEquals(1, frames.size());
    }

    @Test
    void aNameAnotherModRegistersAfterTakarosCallbackIsNeverClaimed() throws Exception {
        NativeCommands n = natives(5_000);
        n.attach(transport);
        n.setCatalog(catalog());
        BrigadierCommands<Player> tree = tree(n, new CopyOnWriteArrayList<>());
        CommandDispatcher<Player> d = new CommandDispatcher<>();
        int[] theirs = {0};
        tree.register(d);                  // a /reload: Takaro's callback runs first, with a catalog
        assertNull(d.getRoot().getChild("ping"), "the callback adds only the root");
        d.register(LiteralArgumentBuilder.<Player>literal("ping").executes(ctx -> ++theirs[0]));
        tree.reconcile(d);
        run(d, "ping", new Player("uuid-1"));
        assertEquals(1, theirs[0], "their /ping stays theirs");
        assertTrue(tree.collisions(d).contains("ping"));
        assertEquals(0, frames.size());
    }

    @Test
    void aNodeSomeoneMergedIntoIsNotRemovedWithTheCatalogEntry() throws Exception {
        NativeCommands n = natives(5_000);
        n.attach(transport);
        n.setCatalog(catalog());
        BrigadierCommands<Player> tree = tree(n, new CopyOnWriteArrayList<>());
        CommandDispatcher<Player> d = new CommandDispatcher<>();
        tree.register(d);
        tree.reconcile(d);
        int[] theirs = {0};
        d.register(LiteralArgumentBuilder.<Player>literal("ping").executes(ctx -> ++theirs[0]));  // merges into ours
        n.setCatalog(CommandCatalog.parse(JsonParser.parseString("{\"revision\":\"r2\",\"commands\":[]}").getAsJsonObject()));
        tree.reconcile(d);
        assertNotNull(d.getRoot().getChild("ping"), "the merged node is theirs and stays");
        run(d, "ping", new Player("uuid-1"));
        assertEquals(1, theirs[0]);
    }

    @Test
    void aNameThatIsNotACommandWordStaysChatOnly() throws Exception {
        NativeCommands n = natives(5_000);
        n.attach(transport);
        n.setCatalog(CommandCatalog.parse(JsonParser.parseString(
                "{\"revision\":\"r\",\"commands\":[{\"trigger\":\"what?\",\"aliases\":[],\"helpText\":\"\",\"arguments\":[]},"
                        + "{\"trigger\":\"ping\",\"aliases\":[],\"helpText\":\"\",\"arguments\":[]}]}").getAsJsonObject()));
        assertNotNull(n.catalog().find("what?"), "kept in the catalog");
        List<String> said = new CopyOnWriteArrayList<>();
        BrigadierCommands<Player> tree = tree(n, said);
        CommandDispatcher<Player> d = new CommandDispatcher<>();
        tree.register(d);
        tree.reconcile(d);
        assertNull(d.getRoot().getChild("what?"));
        assertNotNull(d.getRoot().getChild("ping"));
        run(d, "takaro", new Player("uuid-1"));
        assertTrue(said.stream().noneMatch(l -> l.contains("what?")), String.valueOf(said));
    }

    @Test
    void whenTopLevelIsOffEveryCommandIsListedUnderTheRoot() throws Exception {
        NativeCommands n = natives(5_000);
        n.attach(transport);
        n.setCatalog(catalog());
        List<String> said = new CopyOnWriteArrayList<>();
        BrigadierCommands<Player> tree = tree(n, said);
        tree.topLevelOff();
        CommandDispatcher<Player> d = new CommandDispatcher<>();
        tree.register(d);
        tree.reconcile(d);
        assertNull(d.getRoot().getChild("ping"));
        run(d, "takaro", new Player("uuid-1"));
        assertTrue(said.stream().filter(l -> l.startsWith(" /")).allMatch(l -> l.startsWith(" /takaro ")), String.valueOf(said));
        run(d, "takaro ping", new Player("uuid-1"));
        assertEquals(1, frames.size());
    }

    @Test
    void aSendThatFailsBecauseTheConnectionClosedAnswersOnce() {
        NativeCommands n = natives(5_000);
        NativeCommands.Transport[] self = new NativeCommands.Transport[1];
        self[0] = frame -> {
            n.detach(self[0]);   // onClose on the socket thread, between the put and the send result
            return false;
        };
        n.attach(self[0]);
        n.setCatalog(catalog());
        n.invoke("uuid-1", "ping", "");
        assertEquals(1, replies.size(), String.valueOf(replies));
        assertTrue(replies.get(0).contains("Check whether it ran"), replies.get(0));
    }
}
