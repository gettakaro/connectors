// Matching, Takaro-compatible argument splitting, catalog parsing and the pending table.
#include "native_commands.h"

#include <cstdio>
using namespace NativeCommands;
static int failed = 0, ran = 0;
#define CHECK(c) do { ++ran; if (!(c)) { ++failed; printf("FAIL %s:%d %s\n", __FILE__, __LINE__, #c); } } while (0)
using V = std::vector<std::string>;

int main() {
    CHECK(ParsePrefixes("") == V{"/"});
    CHECK(ParsePrefixes("  / !  / ") == (V{"/", "!"}));
    CHECK(ParsePrefixes("/ //") == (V{"//", "/"}));
    CHECK(ParsePrefixes("none").empty() && ParsePrefixes("/ NONE").empty());

    std::string error;
    auto catalog = ParseCatalog(R"({"revision":"r","commands":[
        {"trigger":"Shop","aliases":["buy","ping"],"arguments":[{"type":"number","position":1},{"type":"string","position":0}]},
        {"trigger":"ping","arguments":[]},
        {"trigger":"tell","arguments":[{"type":"player","position":0},{"type":"string","position":1}]}]})", error);
    CHECK(catalog && catalog->commands == 3 && catalog->revision == "r");
    CHECK(!catalog->names.at("shop")->trailingText);             // the last position decides, not the order
    CHECK(catalog->names.at("tell")->trailingText);
    CHECK(catalog->names.at("ping")->trigger == "ping");         // a trigger wins over an alias
    for (const char* bad : {"", "[]", "{}", R"({"revision":"r"})", R"({"revision":1,"commands":[]})",
                            R"({"revision":"r","commands":[{"trigger":""}]})", R"({"revision":"r","commands":[{"trigger":"a b"}]})",
                            R"({"revision":"r","commands":[7]})"})
        CHECK(!ParseCatalog(bad, error));

    Match m;
    const V slash{"/"};
    CHECK(MatchLine(slash, *catalog, "/BUY 1 2", m) && m.command->trigger == "shop" && m.trigger == "BUY" && m.arguments == " 1 2");
    for (const char* chat : {"", "/", "/ ping", " /ping", "ping", "@ping", "//ping", "/pingx", "/shop,", "hey /ping"})
        CHECK(!MatchLine(slash, *catalog, chat, m));
    CHECK(MatchLine({"//", "/"}, *catalog, "//ping", m));

    Command none, two;
    two.arguments = 2; two.trailingText = true;
    CHECK(Arguments("", none).empty() && Arguments("   ", none).empty());
    CHECK(Arguments(" a  b\tc ", none) == (V{"a", "b", "c"}));
    CHECK(Arguments(" \"big stone\" 'x y' z", none) == (V{"big stone", "x y", "z"}));
    CHECK(Arguments(" \"open it's a\"b", none) == (V{"\"open", "it's", "a\"b"}));
    CHECK(Arguments(" \"\"", none) == V{""});
    CHECK(Arguments(" bob  hi  \"you two\" ", two) == (V{"bob", "hi  \"you two\""}));
    CHECK(Arguments(" bob \"one token\"", two) == (V{"bob", "one token"}));
    CHECK(Arguments(" bob " + std::string(200, 'a') + " " + std::string(200, 'b'), two).size() == 3);
    CHECK(ArgumentsFit(V(32, "x")) && !ArgumentsFit(V(33, "x")));
    std::string umlauts, emoji;
    for (int i = 0; i < 256; i++) umlauts += "\xC3\xBC";
    for (int i = 0; i < 129; i++) emoji += "\xF0\x9F\x98\x80";
    CHECK(ArgumentsFit({umlauts}) && !ArgumentsFit({emoji}));

    Configure({"/"});
    auto player = [] { return std::string("{}"); };
    CHECK(Enabled() && !TakeLine("/ping", "p1", player));        // no catalog yet
    SetCatalog(catalog);
    CHECK(TakeLine("/ping", "p1", player) && !TakeLine("hello", "p1", player));
    CHECK(TakeLine("/ping", "", player));                        // unreadable sender: suppressed, not sent
    auto lines = Drain();
    CHECK(lines.size() == 1 && lines[0].gameId == "p1" && lines[0].revision == "r" && Drain().empty());
    for (int i = 0; i < 70; i++) CHECK(TakeLine("/ping", "p1", player));
    CHECK(Drain().size() == 64);
    SetCatalog(nullptr);
    CHECK(!TakeLine("/ping", "p1", player));
    Configure({});
    SetCatalog(catalog);
    CHECK(!Enabled() && !TakeLine("/ping", "p1", player));

    Pending pending;
    for (int i = 0; i < 4; i++) pending.Add({"a" + std::to_string(i), "p1", "ping", 1, 100});
    CHECK(!pending.HasRoom("p1") && pending.HasRoom("p2"));
    Pending::Entry e;
    CHECK(pending.Settle("a0", e) && !pending.Settle("a0", e) && pending.HasRoom("p1"));
    CHECK(pending.TakeExpired(99).empty() && pending.TakeExpired(100).size() == 3 && pending.Size() == 0);
    for (int i = 0; i < 32; i++) pending.Add({std::to_string(i), "q" + std::to_string(i), "ping", 1, 100});
    CHECK(!pending.HasRoom("new") && pending.TakeAll().size() == 32);

    printf("native commands: %d checks, %d failed\n", ran, failed);
    return failed ? 1 : 0;
}
