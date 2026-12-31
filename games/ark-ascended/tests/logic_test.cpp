// Rules and durable state that sit next to the game: console refusals, timestamps, log filtering, item codes,
#include <unistd.h>
// catalogue search, and that bans and known players survive a restart.
#include "../native/src/logic.h"

#include <cmath>
#include <cstdio>
#include <filesystem>
#include <string>
#include <vector>

using namespace takaro;
namespace fs = std::filesystem;

static int failures = 0;
#define CHECK(cond) do { if (!(cond)) { std::printf("FAIL %s:%d %s\n", __FILE__, __LINE__, #cond); ++failures; } } while (0)

static tj::Value Args(const char* text) { return *tj::parse(text); }

static void test_progression() {
    CHECK(!ProgressBetween(100, 200, 200));
    CHECK(!ProgressBetween(100, 300, 200));
    CHECK(!ProgressBetween(100, std::nan(""), 200));
    CHECK(*ProgressBetween(150, 100, 200) == 0.5);
    CHECK(*ProgressBetween(500, 100, 200) == 1.0);  // XP past the threshold until the point is spent
    CHECK(*ProgressBetween(50, 100, 200) == 0.0);

    CHECK(!MakeProgressReading(0, 10, 0, 20));
    CHECK(!MakeProgressReading(100001, 10, 0, 20));
    CHECK(!MakeProgressReading(5, -1, 0, 20));
    CHECK(!MakeProgressReading(5, std::nan(""), 0, 20));
    CHECK(!MakeProgressReading(5, INFINITY, 0, 20));
    const auto capped = MakeProgressReading(105, 1000, 900, 900);
    CHECK(capped && capped->level == 105 && !capped->progress);

    CHECK(ProgressionJson(false, std::nullopt).is_null());
    const tj::Value none = ProgressionJson(true, std::nullopt);
    CHECK(none.is_array() && none.as_array().empty());

    const tj::Value tracks = ProgressionJson(true, MakeProgressReading(12, 150, 100, 200));
    CHECK(tracks.is_array() && tracks.as_array().size() == 1);
    const tj::Value& track = tracks.as_array()[0];
    CHECK(track.get("key")->as_string() == "character");
    CHECK(track.get("level")->as_number() == 12);
    CHECK(track.get("experience")->as_number() == 150);
    CHECK(track.get("progress")->as_number() == 0.5);
    const tj::Value atCap = ProgressionJson(true, capped);
    CHECK(atCap.as_array()[0].get("progress") == nullptr);
}

static void test_position() {
    CHECK(!IsRealPosition(0, 0, 0));
    CHECK(IsRealPosition(-104786.5, 225978.5, -14316.1));
    CHECK(IsRealPosition(0, 0, 1));
}

static void test_survivor() {
    CHECK(!MakeSurvivor(0, "tester", "Limon"));
    const auto tester = MakeSurvivor(298275735, "tester", "Limon");
    CHECK(tester && tester->id == "298275735" && tester->name == "tester");
    CHECK(MakeSurvivor(1, "", "Limon")->name == "Limon");
    CHECK(MakeSurvivor(1, "", "")->name == "Survivor");
    CHECK(MakeSurvivor(1, std::string(300, 'x'), "")->name.size() == 255);

    const tj::Value json = SurvivorJson(*tester);
    CHECK(json.get("id")->as_string() == "298275735");
    CHECK(json.get("name")->as_string() == "tester");

    const auto second = MakeSurvivor(524693371, "second", "Limon");
    CHECK(!IsSurvivorSwitch(std::nullopt, *tester));
    CHECK(!IsSurvivorSwitch(tester, *tester));
    CHECK(!IsSurvivorSwitch(tester, *MakeSurvivor(298275735, "renamed", "Limon")));
    CHECK(IsSurvivorSwitch(tester, *second));
}

static void test_iso() {
    int64_t t = 0;
    CHECK(ParseIso8601("1970-01-01T00:00:00Z", t) && t == 0);
    CHECK(ParseIso8601("2026-11-06T04:00:00.123Z", t) && t == 1793937600 + 0);
    CHECK(ParseIso8601("2026-11-06T05:00:00+01:00", t) && t == 1793937600);
    CHECK(ParseIso8601("2026-11-06T03:00:00-01:00", t) && t == 1793937600);
    for (const char* bad : {"", "tomorrow", "2026-11-06", "2026-11-06T04:00:00", "2026-13-06T04:00:00Z", "2026-11-06T04:00:00Zjunk", "2026-11-06T04:00:00.Z"})
        CHECK(!ParseIso8601(bad, t));
}

static void test_console() {
    CHECK(ConsoleRefusal("ListPlayers").empty());
    CHECK(ConsoleRefusal("cheat SetTimeOfDay 12:00").empty());
    CHECK(ConsoleRefusal("  Broadcast exit now ").empty());
    for (const char* stop : {"DoExit", "doexit", " quit", "exit", "cheat DoExit", "admincheat   QUIT now"})
        CHECK(ConsoleRefusal(stop) == "Use the dedicated shutdown action");
    CHECK(!ConsoleRefusal("debug crash").empty());
    CHECK(!ConsoleRefusal("").empty());
    CHECK(!ConsoleRefusal("   ").empty());
    CHECK(!ConsoleRefusal("cheat").empty());
    CHECK(!ConsoleRefusal("say a\nDoExit").empty());
    CHECK(!ConsoleRefusal(std::string(1025, 'a')).empty());
}

static void test_log_filter() {
    CHECK(LogLineAllowed("Server: Tribe Example was destroyed"));
    CHECK(!LogLineAllowed(""));
    CHECK(!LogLineAllowed("   "));
    CHECK(!LogLineAllowed("{"));
    CHECK(!LogLineAllowed("\\"));
    CHECK(!LogLineAllowed("},"));
    CHECK(LogLineAllowed("Server: \\"));
    CHECK(LogLineAllowed("\xd0\x9f\xd1\x80\xd0\xb8\xd0\xb2\xd0\xb5\xd1\x82"));
    CHECK(!LogLineAllowed("ServerAdminPassword=abc"));
    CHECK(!LogLineAllowed("connect from 10.0.0.5:7777"));
    CHECK(!LogLineAllowed("Commandline: TheIsland_WP?listen"));
    CHECK(!LogLineAllowed("RCON client connected"));
    CHECK(!LogLineAllowed("line\twith tab"));
    CHECK(!LogLineAllowed(std::string(513, 'a')));
    CHECK(LogLineAllowed("ARK Version: 96.9"));
}

static void test_item_code() {
    const char* quoted = "Blueprint'/Game/PrimalEarth/CoreBlueprints/Resources/PrimalItemResource_Wood.PrimalItemResource_Wood'";
    {
        const std::vector<CatalogRow> rows{{"Blueprint'/Game/S/Stone.Stone'", "Stone"}, {"Blueprint'/Game/W/Wood.Wood'", "Wood"},
                                           {"Blueprint'/Game/H/H1.H1'", "Hide"}, {"Blueprint'/Game/H/H2.H2'", "hide"}};
        size_t n = 0;
        CHECK(ItemCodeByName(Args("{\"name\":\"stone\"}"), rows, n) == "Blueprint'/Game/S/Stone.Stone'" && n == 1);
        CHECK(ItemCodeByName(Args("{\"item\":\" Wood \"}"), rows, n) == "Blueprint'/Game/W/Wood.Wood'" && n == 1);
        CHECK(ItemCodeByName(Args("{\"name\":\"Hide\"}"), rows, n).empty() && n == 2);
        CHECK(ItemCodeByName(Args("{\"name\":\"Metal\"}"), rows, n).empty() && n == 0);
        CHECK(ItemCodeByName(Args("{}"), rows, n).empty() && n == 0);
    }
    CHECK(ItemCodeOf(Args("{\"item\":\"/Game/A/B.B\"}")) == "Blueprint'/Game/A/B.B'");
    CHECK(ItemCodeOf(tj::obj({{"item", tj::str(quoted)}})) == quoted);
    CHECK(ItemCodeOf(Args("{\"itemCode\":\"/Game/A/B.B\"}")) == "Blueprint'/Game/A/B.B'");
    CHECK(ItemCodeOf(Args("{\"item\":{\"code\":\"/Game/A/B.B\"}}")) == "Blueprint'/Game/A/B.B'");
    CHECK(ItemCodeOf(Args("{\"item\":null,\"name\":\"/Game/A/B.B\"}")) == "Blueprint'/Game/A/B.B'");
    CHECK(ItemCodeOf(Args("{}")).empty());
    CHECK(ItemCodeOf(Args("{\"item\":\"wood\"}")).empty());
    CHECK(ItemCodeOf(Args("{\"item\":\"Blueprint'/Game/A/B.B\"}")).empty());
    CHECK(ItemCodeOf(Args("{\"item\":\"/Game/A B\"}")).empty());
    CHECK(ItemCodeOf(Args("{\"item\":\"/Game/A';DoExit\"}")).empty());
}

static void test_catalog() {
    const std::vector<CatalogRow> rows{{"/Game/Wood.Wood", "Wood"}, {"/Game/Stone.Stone", "Stone"}, {"/Game/Pick.Pick", "Stone Pick"}};
    CHECK(CatalogJson(rows).as_array().size() == 3);
    CHECK(CatalogSearch(rows, " STONE ").as_array().size() == 2);
    CHECK(CatalogSearch(rows, "game/wood").as_array().size() == 1);
    CHECK(CatalogSearch(rows, "nope").as_array().empty());
}

static void test_cosmetics() {
    CHECK(IsCosmeticCode("Blueprint'/Game/Packs/AAA/Skins/PrimalItemCostume_AAA_Achatina.PrimalItemCostume_AAA_Achatina'"));
    CHECK(!IsCosmeticCode("Blueprint'/Game/PrimalEarth/CoreBlueprints/Weapons/PrimalItemAmmo_SimpleBullet.PrimalItemAmmo_SimpleBullet'"));
}

static void test_ban_list() {
    const auto rows = ParseBanList("00029a9c,Limon,0\r\n\n  \nabc\nxyz,Two Words,15\n");
    CHECK(rows.size() == 3);
    CHECK(rows[0].id == "00029a9c" && rows[0].name == "Limon");
    CHECK(rows[1].id == "abc" && rows[1].name.empty());
    CHECK(rows[2].id == "xyz" && rows[2].name == "Two Words");
    CHECK(ParseBanList("").empty());
}

static void test_persistence(const fs::path& dir) {
    const fs::path bans = dir / "state" / "bans.json", known = dir / "state" / "known-players.json";
    {
        BanStore store(bans);
        Ban timed;
        timed.reason = "cheating \"hard\"";
        timed.expiresAt = "2026-11-06T04:00:00Z";
        CHECK(ParseIso8601(timed.expiresAt, timed.expiresEpoch));
        store.Set("a", timed);
        store.Set("b", Ban{"forever", "", 0});
        store.Set("c", Ban{"gone", "", 0});
        store.Erase("c");
        KnownPlayers players(known);
        CHECK(players.Remember("a", "Alice"));
        CHECK(!players.Remember("a", "Alice"));
        CHECK(players.Remember("a", "Alice2"));
        CHECK(!players.Remember("", "x"));
        CHECK(!players.Remember("b", ""));
    }
    BanStore store(bans);
    const auto rows = store.Rows();
    CHECK(rows.size() == 2);
    CHECK(rows.at("a").reason == "cheating \"hard\"");
    CHECK(rows.at("b").expiresAt.empty());
    CHECK(store.Expired(rows.at("a").expiresEpoch - 1).empty());
    const auto expired = store.Expired(rows.at("a").expiresEpoch);
    CHECK(expired.size() == 1 && expired[0] == "a");
    CHECK(KnownPlayers(known).Name("a") == "Alice2");
    CHECK(KnownPlayers(known).Name("nobody").empty());
    CHECK(!fs::exists(fs::path(bans) += ".tmp"));
}

static void test_unwritable_ban_store(const fs::path& dir) {
    // A directory where the file belongs: the temporary file writes but cannot replace it.
    const fs::path blocked = dir / "blocked.json";
    fs::create_directories(blocked / "child");
    BanStore store(blocked);
    CHECK(!store.Set("a", Ban{"x", "", 0}));
    CHECK(store.Rows().empty());
}

static void test_corrupt_files(const fs::path& dir) {
    const fs::path file = dir / "broken.json";
    WriteFileAtomic(file, "{not json");
    CHECK(BanStore(file).Rows().empty());
    CHECK(KnownPlayers(file).Name("a").empty());
}

static std::string Slurp(const fs::path& file) {
    std::FILE* f = std::fopen(file.string().c_str(), "rb");
    if (f == nullptr) return {};
    std::string out;
    char buf[4096];
    for (size_t n; (n = std::fread(buf, 1, sizeof buf, f)) > 0;) out.append(buf, n);
    std::fclose(f);
    return out;
}

static std::vector<fs::path> Copies(const fs::path& folder) {
    std::vector<fs::path> out;
    for (const auto& entry : fs::directory_iterator(folder))
        if (entry.path().filename().string().rfind("bans.unreadable-", 0) == 0) out.push_back(entry.path());
    return out;
}

// A bans file that cannot be read in full is copied aside and never written over; nothing is saved until the bans
// are back and the copy is gone.
static void test_unreadable_bans_kept(const fs::path& dir) {
    const fs::path folder = dir / "unreadable", file = folder / "bans.json";
    const std::string broken = "{\"a\":{\"reason\":\"timed\",\"expiresAt\":\"2030-01-01T00:00:00Z\"},\"b\":{\"rea";
    WriteFileAtomic(file, broken);
    {
        BanStore store(file);
        CHECK(!store.Problem().empty());
        CHECK(!store.Set("c", Ban{"new", "", 0}));
        CHECK(!store.Erase("a"));
        CHECK(store.Expired(4102444800).empty());
        CHECK(Slurp(file) == broken);
        const auto copies = Copies(folder);
        CHECK(copies.size() == 1 && Slurp(copies[0]) == broken);
    }
    BanStore again(file);  // the same broken file again keeps one copy
    CHECK(Copies(folder).size() == 1);
    // Restored by hand, copy deleted: the store works again without a restart.
    WriteFileAtomic(file, "{\"a\":{\"reason\":\"timed\",\"expiresAt\":\"2030-01-01T00:00:00Z\"}}");
    CHECK(!again.Problem().empty());
    for (const auto& copy : Copies(folder)) fs::remove(copy);
    CHECK(again.Problem().empty());
    CHECK(again.Set("c", Ban{"new", "", 0}));
    CHECK(again.Rows().size() == 2);

    // Empty file: cut off, so also kept.
    const fs::path emptyFolder = dir / "empty", empty = emptyFolder / "bans.json";
    WriteFileAtomic(empty, "");
    CHECK(!BanStore(empty).Problem().empty());
    CHECK(Copies(emptyFolder).size() == 1);

    // No file at all is an empty, working store.
    CHECK(BanStore(dir / "fresh" / "bans.json").Problem().empty());
}

// A row whose end cannot be read is not loaded as a permanent ban.
static void test_unreadable_expiry_not_permanent(const fs::path& dir) {
    const fs::path folder = dir / "bad-expiry", file = folder / "bans.json";
    for (const char* text : {"{\"a\":{\"reason\":\"x\",\"expiresAt\":\"garbage\"},\"b\":{\"reason\":\"y\"}}",
                             "{\"a\":{\"reason\":\"x\",\"expiresAt\":12},\"b\":{\"reason\":\"y\"}}",
                             "{\"a\":\"x\",\"b\":{\"reason\":\"y\"}}"}) {
        fs::remove_all(folder);
        WriteFileAtomic(file, text);
        BanStore store(file);
        const auto rows = store.Rows();
        CHECK(rows.count("a") == 0 && rows.count("b") == 1);
        CHECK(!store.Problem().empty());
        CHECK(Slurp(file) == text);
    }
}

// A removal that cannot be written is reported, and the ban stays.
static void test_failed_erase(const fs::path& dir) {
    const fs::path folder = dir / "readonly", file = folder / "bans.json";
    BanStore store(file);
    CHECK(store.Set("a", Ban{"x", "", 0}));
    fs::permissions(folder, fs::perms::owner_read | fs::perms::owner_exec);
    const bool writable = WriteFileAtomic(folder / "probe", "x");  // root ignores the mode
    if (!writable) {
        CHECK(!store.Erase("a"));
        CHECK(store.Rows().count("a") == 1);
    }
    fs::permissions(folder, fs::perms::owner_all);
    CHECK(store.Erase("a"));
    CHECK(BanStore(file).Rows().empty());
}

int main() {
    const fs::path dir = fs::temp_directory_path() / ("logic-test-" + std::to_string(::getpid()));
    test_iso();
    test_progression();
    test_survivor();
    test_position();
    test_console();
    test_log_filter();
    test_item_code();
    test_catalog();
    test_cosmetics();
    test_ban_list();
    test_persistence(dir);
    test_unwritable_ban_store(dir);
    test_corrupt_files(dir);
    test_unreadable_bans_kept(dir);
    test_unreadable_expiry_not_permanent(dir);
    test_failed_erase(dir);
    fs::remove_all(dir);
    if (failures) { std::printf("%d check(s) failed\n", failures); return 1; }
    std::printf("logic tests passed\n");
    return 0;
}
