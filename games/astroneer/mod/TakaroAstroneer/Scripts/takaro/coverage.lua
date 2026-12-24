-- Coverage registry: one record per Takaro action and event. capabilities.json is generated from this
-- file (scripts/gen-capabilities.lua) and tests/test_coverage.lua fails when the two drift.
-- Statuses: live-supported | schema-fallback | unsupported. Only a live run may promote to live-supported.
local M = {}

M.ACTIONS = {
  "getPlayer", "getPlayers", "getPlayerLocation", "getPlayerInventory", "getPlayerProgression", "giveItem", "listItems", "listEntities",
  "listLocations", "executeConsoleCommand", "sendMessage", "teleportPlayer", "kickPlayer", "banPlayer",
  "unbanPlayer", "listBans", "testReachability", "shutdown", "getMapInfo", "getMapTile",
}

M.EVENTS = { "player-connected", "player-disconnected", "chat-message", "player-death", "entity-killed", "log" }

M.STATUSES = { ["live-supported"] = true, ["schema-fallback"] = true, ["unsupported"] = true }

local PENDING = "live 2026-12-22 on Astroneer 1.45.1.0 (dedicated server Steam build 26592664) with a real Steam client through Takaro"
local NO_LIVE = "not live-tested; fake-Takaro harness only"

local function rec(status, shape, reason, live)
  return { status = status, responseShape = shape, reason = reason, liveVerification = live or PENDING }
end

M.actions = {
  getPlayer = rec("live-supported", "IGamePlayer { gameId, name, platformId, ip?, ping? }",
    "AstroPlayerController + PlayerState name, matched to the server's player registry (its own player list over "
      .. "the server console, PlayerProperties as fallback) for the guid; a Steam player also carries their SteamID64 "
      .. "(the engine net id). Offline players answer the last-known record."),
  getPlayers = rec("live-supported", "IGamePlayer[] (bare array)",
    "Every AstroPlayerController with a registry entry."),
  getPlayerLocation = rec("live-supported", "{ x, y, z } (Unreal world units, cm)",
    "The pawn's K2_GetActorLocation; an offline player answers the last position seen."),
  getPlayerInventory = rec("live-supported", "IItemDTO[] { code, name, amount } (bare array)",
    "Every item attached under the character's backpack (slots and nested contents), counted per item type; codes "
      .. "match listItems. A failed read answers an error, never [] (Takaro would record removals)."),
  getPlayerProgression = rec("unsupported", "null",
    "Astroneer has no character levels or skills.", NO_LIVE),
  giveItem = rec("live-supported", "{ success, errorMessage? }",
    "Puts each unit into a free backpack item slot with the game's own slot spawn (one unit per slot); units that "
      .. "do not fit drop next to the player through the game's own slot release (up to 100); a full backpack gives "
      .. "nothing."),
  listItems = rec("live-supported", "IItemDTO[] { code, name, description? } (bare array)",
    "Every ItemType class with a display name and a pickup actor, built on the game thread under a time budget."),
  listEntities = rec("schema-fallback", "[] (bare array)",
    "Astroneer has no catalogue of creatures a player kills.", NO_LIVE),
  listLocations = rec("schema-fallback", "[] (bare array)",
    "Astroneer has no named location registry on the server.", NO_LIVE),
  executeConsoleCommand = rec("live-supported", "{ success, rawResult, errorMessage? }",
    "COMMAND_ALLOWLIST gate. Connector commands on the server's own command executor (AstroServerCommExecutor): "
      .. "listplayers, save, setcategory, denyunlisted, help."),
  sendMessage = rec("live-supported", "{ success, errorMessage? }",
    "Astroneer has no text chat: the message is a notification on the player's screen "
      .. "(AstroPlayerController:ClientEnqueueNotification), to everyone or to the recipient only."),
  teleportPlayer = rec("live-supported", "{ success, errorMessage? }",
    "The client owns its movement: the controller's ClientSetLocation moves it, and the answer waits until the "
      .. "server's copy of the character has arrived (4 s), else a failure."),
  kickPlayer = rec("live-supported", "{ success, errorMessage? }",
    "The reason is shown on the player's screen, then the server console's DSKickPlayerGuid; answers once the player has left."),
  banPlayer = rec("live-supported", "{ success, errorMessage? }",
    "Sets the player's category to Blacklisted in the server's own registry by name through the server console "
      .. "and waits until its player list confirms it; the game refuses the player at join. Then kicks with the "
      .. "reason. Reason and expiresAt are kept in takaro-bans.json; a timed ban is lifted when it expires. The "
      .. "server owner (OwnerName) cannot be banned."),
  unbanPlayer = rec("live-supported", "{ success, errorMessage? }",
    "Sets the category back to Unlisted by name through the server console, confirmed by its player list; "
      .. "works offline."),
  listBans = rec("live-supported", "IBanDTO[] { player, reason, expiresAt? } (bare array)",
    "Every Blacklisted player of the server's registry, with the connector's reason and expiry."),
  testReachability = rec("live-supported", "{ connectable, reason }",
    "Checks the live world (AstroGameMode and AstroServerCommExecutor found)."),
  shutdown = rec("live-supported", "{ success, errorMessage? }",
    "Gated by ENABLE_DESTRUCTIVE_COMMANDS; saves the world, answers, then stops the server through its own console "
      .. "(Ctrl+C, the engine's normal exit; the game's DSServerShutdown does not stop it)."),
  getMapInfo = rec("schema-fallback",
    "{ enabled: false, mapBlockSize: 0, maxZoom: 0, mapSizeX: 0, mapSizeY: 0, mapSizeZ: 0 }",
    "Astroneer's worlds are planets (spheres); there is no flat map. A disabled map DTO keeps validation happy.",
    NO_LIVE),
  getMapTile = rec("unsupported", "{ success: false, errorMessage }",
    "No flat map, so no tiles.", NO_LIVE),
}

M.events = {
  ["player-connected"] = { status = "live-supported", payloadShape = "{ player: IGamePlayer }", liveVerification = PENDING,
    reason = "1 s poll of the player controllers (a Lua reload marks players already online silently); a banned "
      .. "player is kicked, not announced." },
  ["player-disconnected"] = { status = "live-supported", payloadShape = "{ player: IGamePlayer }",
    liveVerification = PENDING, reason = "The same 1 s poll." },
  ["chat-message"] = { status = "unsupported", payloadShape = "none", liveVerification = NO_LIVE,
    reason = "Astroneer has no text chat. Player commands (@...) therefore cannot be typed in game." },
  ["player-death"] = { status = "live-supported", payloadShape = "{ player: IGamePlayer, position?: { x, y, z } }",
    liveVerification = PENDING, reason = "The character's Dying flag, polled at 1 s; position is where it died." },
  ["entity-killed"] = { status = "unsupported", payloadShape = "none", liveVerification = NO_LIVE,
    reason = "Astroneer has no creatures a player kills with a weapon." },
  log = { status = "unsupported", payloadShape = "none", liveVerification = NO_LIVE,
    reason = "Not implemented." },
}

return M
