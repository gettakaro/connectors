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

M.PENDING = "not live-tested yet"
local function live(what) return "live 2026-11-29 on Palworld 1.0.5.102999 through Takaro: " .. what end

M.actions = {
  getPlayer = {
    status = "live-supported",
    responseShape = "IGamePlayer { gameId, name, steamId | xboxLiveId, platformId, ip?, ping? }",
    liveVerification = live("the tester by SteamID64 with steamId and platformId steam:<id>, merged into the long-lived Takaro player"),
    reason = "The online player from the server's REST player list; offline players answer the last-known record.",
  },
  getPlayers = {
    status = "live-supported",
    responseShape = "IGamePlayer[] (bare array)",
    liveVerification = live("[] while empty, then the tester with steamId, platformId, IP and ping; one player record across 30+ rejoins and restarts"),
    reason = "REST GET /v1/api/players (read every 3 s and on demand): the platform user id (steam_/gdk_/ps5_), name, "
      .. "IP and ping. The engine keeps the platform id only in unreflected native data, so the game's own REST API is "
      .. "the one server surface that has it.",
  },
  getPlayerLocation = {
    status = "live-supported",
    responseShape = "{ x, y, z } (UE world cm; protocol 1 adds dimension palpagos | worldtree)",
    liveVerification = live("positions match the engine after teleports to two spots (x/y exact, z on the ground), dimension palpagos"),
    reason = "The player's pawn K2_GetActorLocation (matched to the REST player by PlayerUId); while loading or after "
      .. "a leave the last position seen.",
  },
  getPlayerInventory = {
    status = "live-supported",
    responseShape = "IItemDTO[] { code, name, amount } (bare array)",
    liveVerification = live("Wood, Pal Sphere, Baked Berries, Wooden Club, Sword and crowns read back with the counts the client inventory screen shows"),
    reason = "PalPlayerInventoryData.MyInventoryInfo containers (items, key items, weapon loadout, armour, food), "
      .. "ItemSlotArray stacks merged per item. A failed read answers an error, never [] (Takaro would record removals); "
      .. "so does a player who is still loading in (no PlayerState yet, or an empty reading within 60 s of the spawn).",
  },
  getPlayerProgression = {
    status = "live-supported",
    responseShape = "null | ProgressionTrack[] { key = character, name = Level, level }",
    liveVerification = live("character level 1, 2, 3 earned by kills, matching the client level; no false level change over 4 rejoins"),
    reason = "The character's level (CharacterParameterComponent:GetLevel, server-owned), reported once the character "
      .. "has been in the world for 10 s: right after a spawn the game shows level 1 for about a second.",
  },
  giveItem = {
    status = "live-supported",
    responseShape = "{ success, rawResult }",
    liveVerification = live("Wood, Pal Sphere, Baked Berries, Wooden Club, Sword and 5 crowns landed in the client inventory; 4 of 4 gives right after a fresh start and join (the old call crashed there); refused while dead"),
    reason = "PalPlayerInventoryData:AddItem_ServerInternal(item id, amount), the game's own add-to-inventory, called "
      .. "through main.dll's ProcessEvent (UE4SS's Lua call path crashes on its enum return value); the item "
      .. "must be in the catalogue (code, or the exact display name). Refused while the player is dead or loading "
      .. "(the game crashes on an add to a dead player).",
  },
  listItems = {
    status = "live-supported",
    responseShape = "IItemDTO[] { code, name, description } (bare array)",
    liveVerification = live("2323 items in Takaro with the game names and descriptions (Wood, Pal Sphere, High Quality Cloth, Metal Bat), no placeholder names"),
    reason = "Every PalStaticItemDataBase (item definitions in memory), names and descriptions from the game's own text "
      .. "tables (PalMasterDataTablesUtility:GetLocalizedText). Entries without a player-facing name (test and dummy "
      .. "items) are left out; rarity variants that share a name get the rarity after it. Built at start under a 3 ms "
      .. "per tick game-thread budget.",
  },
  listEntities = {
    status = "live-supported",
    responseShape = "IEntityDTO[] { code, name, type } (bare array)",
    liveVerification = live("653 Pals in Takaro (Lamball, Cattiva, Skutlass (Alpha), Astralym (Tower Boss))"),
    reason = "The rows of the game's DT_PalMonsterParameter (every Pal species and variant), named by the game's Pal "
      .. "name texts; Alpha, tower, raid and predator variants carry that after the name and are hostile, the rest "
      .. "neutral. Rows without a player-facing name are left out.",
  },
  listLocations = {
    status = "schema-fallback",
    responseShape = "ILocationDTO[] (bare array, always [])",
    liveVerification = M.PENDING,
    reason = "Palworld has no named location list on the server; the connector answers [] and does not declare "
      .. "locations.list.",
  },
  executeConsoleCommand = {
    status = "live-supported",
    responseShape = "{ success, rawResult, errorMessage? }",
    liveVerification = live("players returns the online list; commands outside the allowlist are refused"),
    reason = "COMMAND_ALLOWLIST gate, then the connector's own verbs: announce <text> (red server notice banner, "
      .. "PalGameStateInGame:BroadcastServerNotice), broadcast <text> (system chat line), players, info, metrics, "
      .. "settings (passwords masked), save (REST). Palworld's own /admin chat commands need a player who logged in "
      .. "as admin and are not reachable from the server.",
  },
  sendMessage = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = live("global and whisper lines shown in the client chat as [SYSTEM] Takaro: ...; module replies and Discord relays rendered"),
    reason = "PalUtility:SendSystemToPlayerChat to every online player (global) or to the recipient only (directed), "
      .. "a [SYSTEM] chat line; senderNameOverride or SERVER_CHAT_NAME becomes a 'Name: ' prefix.",
  },
  teleportPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = live("two Takaro teleports and the teleports module @tp moved the player in the client, read back exactly"),
    reason = "PalUtility:Teleport(pawn, location): the game's own teleport (the client shows its loading screen).",
  },
  kickPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = live("the client was disconnected; player-disconnected and player-kicked stored"),
    reason = "REST POST /v1/api/kick with the player's user id and the reason (no reflected kick function exists).",
  },
  banPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = live("timed and permanent bans: the client is disconnected and a rejoin shows You are banned; the timed ban was lifted by the connector at expiry"),
    reason = "REST POST /v1/api/ban: the game's own ban list (banlist.txt), which the game enforces on join. Reason and "
      .. "expiresAt are kept in takaro-bans.json; the connector lifts timed bans itself, also ones that expired while "
      .. "the server was down.",
  },
  unbanPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = live("offline unban emptied the game ban list and the player rejoined"),
    reason = "REST POST /v1/api/unban by user id, also for offline players (the user id comes from the ban record or "
      .. "the known-player store).",
  },
  listBans = {
    status = "live-supported",
    responseShape = "IBanDTO[] { player, reason, expiresAt? } (bare array)",
    liveVerification = live("reason, expiresAt and the player while banned; [] after unban and after expiry"),
    reason = "The game's banlist.txt plus the connector's ban records (reason, expiry, last-known name).",
  },
  testReachability = {
    status = "live-supported",
    responseShape = "{ connectable, reason }",
    liveVerification = live("connectable true while up; Takaro reports not connected while the server is down"),
    reason = "World loaded (PalGameStateInGame) and the REST player list answers.",
  },
  shutdown = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = live("answered, saved and stopped the server; refused with the gate closed"),
    reason = "Off unless ENABLE_DESTRUCTIVE_COMMANDS=true. Answers first, then REST save and shutdown (5 s warning).",
  },
  getMapInfo = {
    status = "schema-fallback",
    responseShape = "MapInfoDTO with enabled=false",
    liveVerification = M.PENDING,
    reason = "Protocol 0 only; protocol 1 declares the map capability (Dimensions palpagos and worldtree) instead.",
  },
  getMapTile = {
    status = "unsupported",
    responseShape = "{ success: false, errorMessage }",
    liveVerification = M.PENDING,
    reason = "The server ships no map art; the operator uploads the in-game map in the dashboard.",
  },
}

M.events = {
  ["player-connected"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer }",
    liveVerification = live("one row per real join over 30+ joins, announced after the character spawned, with the tester's player"),
    reason = "A new user id in the REST player list, announced once the character has spawned (so the name is the "
      .. "character name) or after 30 s. The REST reading is the only owner of join and leave events.",
  },
  ["player-disconnected"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer }",
    liveVerification = live("rows for leaving to the title screen, kick and ban"),
    reason = "A user id gone from the REST player list (read every 3 s).",
  },
  ["chat-message"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer, channel: global|team, msg: string }",
    liveVerification = live("typed lines arrive with the exact text and channel global; the /AdminPassword line is never sent"),
    reason = "RegisterHook on PalPlayerController:EnterChat_Receive (what the client sent: text and chat category). "
      .. "Global and Say are global, Guild is team. Takaro's own messages are system lines, never player chat: no echo. "
      .. "The admin login line (/AdminPassword <password>) is never forwarded.",
  },
  ["player-death"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer, attacker?: IGamePlayer, position?: { x, y, z } }",
    liveVerification = live("deaths by a Pal, starvation and drowning, with position; one after a server restart"),
    reason = "RegisterHook on PalPlayerCharacter:OnDeadPlayer_Server; the attacker is set only when DeadInfo.LastAttacker "
      .. "is another player's character.",
  },
  ["entity-killed"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer, entity: string, weapon: string }",
    liveVerification = live("Lamball, Cattiva and Chikipi with Fists, Wooden Club and Sword; one after a server restart"),
    reason = "RegisterHook on PalUtility:DropItem_FromEnemyDeath(EnemyActor, LastAttacker), which the game calls for "
      .. "every enemy that dies. The entity is the Pal's species name (the entity catalogue's name), the weapon the item "
      .. "in the player's hands (Fists when empty). A partner Pal's kill is credited to its trainer, the weapon being "
      .. "that Pal's name. Kills by other Pals or NPCs are not sent.",
  },
  log = {
    status = "unsupported",
    payloadShape = "{ msg: string }",
    liveVerification = M.PENDING,
    reason = "No server log lines are forwarded.",
  },
}

return M
