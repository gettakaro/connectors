#include "native/capabilities.h"

#include "native/game_profile.h"
#include "native/json_util.h"

namespace native {

namespace {

const char* const kActionCapabilities[] = {
    "players.list",  "players.get",   "players.location", "players.inventory",  "players.teleport",
    "items.list",    "items.give",    "entities.list",    "locations.list",     "chat.send",
    "console.execute", "moderation.kick", "moderation.ban", "moderation.unban", "moderation.listBans",
    "server.shutdown"};
const char* const kEventCapabilities[] = {"events.player-connected", "events.player-disconnected",
                                          "events.chat-message",     "events.player-death",
                                          "events.entity-killed",    "events.log"};

std::string Range(double min, double max) { return ObjBuilder().N("min", min).N("max", max).Done(); }

std::string MapDimensionJson() {
    return ObjBuilder()
        .S("id", kMapDimensionId)
        .S("name", kMapDimensionName)
        .Raw("axes", ObjBuilder()
                         .Raw("horizontal", ObjBuilder().S("field", "x").S("direction", "right").Done())
                         .Raw("vertical", ObjBuilder().S("field", "z").S("direction", "up").Done())
                         .Done())
        .Raw("bounds", ObjBuilder()
                           .Raw("horizontal", Range(kWorldMin, kWorldMax))
                           .Raw("vertical", Range(kWorldMin, kWorldMax))
                           .Done())
        .Raw("source", ObjBuilder().S("type", "none").Done())
        .Done();
}

}  // namespace

std::string CapabilityManifestJson(const std::string& gameVersion) {
    std::string out = "[";
    for (const char* name : kActionCapabilities) out += ObjBuilder().S("name", name).Done() + ",";
    for (const char* name : kEventCapabilities) out += ObjBuilder().S("name", name).Done() + ",";
    // The character travels with the client: the player brings it to the server, so the level is the client's word.
    out += ObjBuilder()
               .S("name", "players.progression")
               .Raw("parameters", ObjBuilder().S("source", "client-reported").Done())
               .Done() +
           ",";
    // Enshrouded lets a player keep several characters on their own PC and pick one at each join; death never ends one.
    out += ObjBuilder()
               .S("name", "players.characters")
               .Raw("parameters", ObjBuilder().S("held", "client").Done())
               .Done() +
           ",";
    out += ObjBuilder().S("name", "events.player-positions")
               .Raw("parameters", ObjBuilder().Raw("intervalSeconds", "3").Done()).Done() + ",";
    out += ObjBuilder()
               .S("name", "map")
               .Raw("parameters", ObjBuilder().Raw("dimensions", "[" + MapDimensionJson() + "]").Done())
               .Done();
    out += "," + GameProfileCapability(gameVersion);
    return out + "]";
}

}  // namespace native
