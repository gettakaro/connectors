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

M.actions = {
  getPlayer = {
    status = "live-supported",
    responseShape = "IGamePlayer { gameId, name, steamId, platformId, ping? }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: gameId, steamId and platformId match the Steam account.",
    reason = "An online player from the engine (a MistOasisPlayerState with bOnline and a controller); offline players answer the last-known record.",
  },
  getPlayers = {
    status = "live-supported",
    responseShape = "IGamePlayer[] (bare array)",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: online list with SteamID64, platformId, name and ping across 8 joins and 4 restarts.",
    reason = "Every MistOasisPlayerState with bOnline and a player controller. gameId is the SteamID64 from PlayerState.SavedNetworkAddress (Steam mode), the name GetPlayerName(), the ping GetPingInMilliseconds().",
  },
  getPlayerLocation = {
    status = "live-supported",
    responseShape = "{ x, y, z } (UE world cm)",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: positions match the server character at two teleport targets.",
    reason = "The character's K2_GetActorLocation; right after a join or leave the last position seen.",
  },
  getPlayerInventory = {
    status = "live-supported",
    responseShape = "IItemDTO[] { code, name, amount } (bare array)",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: bag items plus worn gear (club, torch, clothes) with display names; shop deliveries seen.",
    reason = "The character's bag (InventoryContainerComponent), the equipment container and the worn gear slots (EquipmentComponent:GetItemForSlot): each item's class and count, summed per class, with the catalogue name.",
  },
  getPlayerProgression = {
    status = "unsupported",
    responseShape = "null",
    liveVerification = "not live-tested (not declared).",
    reason = "Not built yet: Bellwright has per-character skills, but the connector does not read them.",
  },
  giveItem = {
    status = "live-supported",
    responseShape = "{ success, rawResult }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: Short Sword and shop deliveries seen in the client bag; 5 Ink seen by Takaro's inventory tracking.",
    reason = "MistCharacter:AddItemOfClass(item class, amount, bag). The class is looked up by its full path and checked to be a MistItemTemplate first (a tech-tree class of the same name crashes the server). The result is checked in the bag: nothing added, or fewer than asked (bag full), is a failure that says how many arrived.",
  },
  listItems = {
    status = "live-supported",
    responseShape = "IItemDTO[] { code, name, description } (bare array)",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: 1369 items with human names synced by Takaro on a fresh server.",
    reason = "Every Blueprint item class (derived from MistItemTemplate) whose default object has a player-facing Name. code = the class name without _C. Names shared by several classes get the code after them.",
  },
  listEntities = {
    status = "live-supported",
    responseShape = "IEntityDTO[] { code, name, type } (bare array)",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: 40 creatures with human names synced by Takaro on a fresh server.",
    reason = "Every Blueprint creature class (derived from MistCharacter) whose default object has a Name. Human NPCs are named per spawn and have no class name, so they are not listed.",
  },
  listLocations = {
    status = "schema-fallback",
    responseShape = "ILocationDTO[] (bare array, always [])",
    liveVerification = "not live-tested (always []).",
    reason = "Bellwright has no named location list on the server.",
  },
  executeConsoleCommand = {
    status = "live-supported",
    responseShape = "{ success, rawResult, errorMessage? }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: say (seen in game with sender), players, status and save answered; kill refused by the allowlist.",
    reason = "Allowlisted connector commands only: say/broadcast <text>, players, save (saveworld on the server's admin port), status (the admin port's status). The admin port is the game's own loopback port, enabled with MIST_ADMIN_PORT and MIST_ADMIN_SECRET; save and status are refused without it.",
  },
  sendMessage = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: global and directed lines seen in the client with the sender name.",
    reason = "MistPlayerMessengerComponent:ClientAddTextChatMessage on each recipient's controller (everyone, or opts.recipient only), Global channel, with the sender name as the line's name.",
  },
  teleportPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: round trip A to B to A: the client moves and keeps walking from the target; a spot inside rock is refused.",
    reason = "K2_TeleportTo on the player's character (refused into geometry), then ClientTeleport so the owning client moves too.",
  },
  kickPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: the client shows the reason line, then drops.",
    reason = "The reason as a chat line first (the game itself shows only 'connection lost'), then MistOasisPlayerController:ServerKickPlayer(PlayerState) 1.5 s later; the answer waits until the player is gone.",
  },
  banPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: timed and permanent bans kick at once; rejoin refused, also after a server restart.",
    reason = "The connector's own ban list (takaro-bans.json, keyed on the SteamID64, with reason and expiry): an online player is kicked, a banned player who joins is kicked at once. The game has no ban list a mod can read or lift.",
  },
  unbanPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: unban while offline; the rejoin works.",
    reason = "Removes the entry from the connector's ban list, also for offline players.",
  },
  listBans = {
    status = "live-supported",
    responseShape = "IBanDTO[] { player, reason, expiresAt? } (bare array)",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: player, reason and expiresAt returned; empty after unban.",
    reason = "The connector's ban list. Expired timed bans are dropped.",
  },
  testReachability = {
    status = "live-supported",
    responseShape = "{ connectable, reason }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: connectable once the world is loaded.",
    reason = "World loaded (game mode and game state found).",
  },
  shutdown = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: saves and exits in 8 s with the gate open; refused with the gate closed.",
    reason = "Off unless ENABLE_DESTRUCTIVE_COMMANDS=true. The server's own shutdown command on its admin port (saves, then exits); refused without the admin port.",
  },
  getMapInfo = {
    status = "schema-fallback",
    responseShape = "MapInfoDTO with enabled=false",
    liveVerification = "not live-tested (enabled=false).",
    reason = "No map tiles are rendered for Bellwright.",
  },
  getMapTile = {
    status = "unsupported",
    responseShape = "{ success: false, errorMessage }",
    liveVerification = "not live-tested (not declared).",
    reason = "The server ships no map art.",
  },
}

M.events = {
  ["player-connected"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: real joins, one event each; a banned player's refused visit sends none.",
    reason = "A new account among the online MistOasisPlayerStates (checked every second), announced once the character exists or after 30 s.",
  },
  ["player-disconnected"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: real leaves, kicks, bans and shutdown, one event each.",
    reason = "An account gone from the online PlayerStates (gone or bOnline false; checked every second).",
  },
  ["chat-message"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer, channel: global|team, msg: string }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: real client chat in Takaro; chats typed during a Takaro outage delivered once after the reconnect.",
    reason = "RegisterHook on MistPlayerMessengerComponent:ServerTextChat (Global and Local chat, both reported as global). Takaro's messages are server-side lines, never player chat: no echo. Lines that start with a password are never forwarded.",
  },
  ["player-death"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer, attacker?: IGamePlayer, position?: { x, y, z } }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: real fall death with position. The attacker field needs a second player and is not live-tested.",
    reason = "The State of the player's character becoming Dead (4), polled every 250 ms; position from the character. The attacker is set when the character's LastHitInfo names another player.",
  },
  ["entity-killed"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer, entity: string, weapon: string }",
    liveVerification = "live 2026-12-14 on Bellwright build 27321486 through Takaro with a real Windows client: real club kill of a goose: entity Goose, weapon Primitive Club.",
    reason = "MistCharacter:ReceiveStateChanged with NewState = Dead on a creature or NPC (seen through a native ProcessEvent watch), when its LastHitInfo (or KillInstigator) names a player. entity = the creature's name, weapon = the item in the killer's hand (Fists when empty).",
  },
  log = {
    status = "unsupported",
    payloadShape = "{ msg: string }",
    liveVerification = "not live-tested (nothing sent).",
    reason = "No server log lines are forwarded.",
  },
}

return M
