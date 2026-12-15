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
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: gameId, steamId and platformId match the Steam account; every join merges into one Takaro player.",
    reason = "An online player from the engine (HPlayerState with a controller); offline players answer the last-known record.",
  },
  getPlayers = {
    status = "live-supported",
    responseShape = "IGamePlayer[] (bare array)",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: online list with SteamID64, platformId, name and ping across joins, a kick and a restart.",
    reason = "Every HPlayerState that has a player controller. gameId is the account from HBlueprintUtils:GetAccountFromPlayerState (the SteamID64 on Steam), the name PlayerState.PlayerName, the ping PlayerState.Ping x 4.",
  },
  getPlayerLocation = {
    status = "live-supported",
    responseShape = "{ x, y, z } (UE world cm)",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: positions match the character at two teleport targets.",
    reason = "The character's K2_GetActorLocation; right after a join or leave the last position seen.",
  },
  getPlayerInventory = {
    status = "live-supported",
    responseShape = "IItemDTO[] { code, name, amount } (bare array)",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: stack and weapon gives seen in the client inventory and in Takaro.",
    reason = "The character's bag, equipment slots and shortcut bar (GetBagComponet, GetAllDaoJu): item class and Amount, summed per class.",
  },
  getPlayerProgression = {
    status = "live-supported",
    responseShape = "null | ProgressionTrack[] { key = character, name = Level, level }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: the character level read back.",
    reason = "HPlayerState.Level, reported once the character has been in the world 10 s.",
  },
  giveItem = {
    status = "live-supported",
    responseShape = "{ success, rawResult }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: a stack and a weapon arrived in the client inventory; shop deliveries seen.",
    reason = "The server console's CreateItemForPlayer(account, item class path, amount, quality) on the game mode's ServerRCON object, called in-process. The result is checked in the inventory: nothing added is a failure. Quality 1..6, default 1.",
  },
  listItems = {
    status = "live-supported",
    responseShape = "IItemDTO[] { code, name, description } (bare array)",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: catalogue with human names synced by Takaro.",
    reason = "Every Blueprint item class (derived from HDaoJuBase) whose default object has a player-facing Name; test items (IsSpecialTestDaoJu) are left out. code = the class name without _C. Names shared by several classes get the code after them.",
  },
  listEntities = {
    status = "live-supported",
    responseShape = "IEntityDTO[] { code, name, type } (bare array)",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: creature and NPC catalogue with human names synced by Takaro.",
    reason = "Every Blueprint character class (derived from HCharacterBase) whose default object has a name (MoRenMingZi).",
  },
  listLocations = {
    status = "schema-fallback",
    responseShape = "ILocationDTO[] (bare array, always [])",
    liveVerification = M.PENDING,
    reason = "Soulmask has no named location list on the server.",
  },
  executeConsoleCommand = {
    status = "live-supported",
    responseShape = "{ success, rawResult, errorMessage? }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: allowlisted commands ran, others were refused.",
    reason = "Allowlisted connector commands only: say/broadcast <text> (system channel), players, save (SaveWorld 1 on the server's own echo console, 127.0.0.1:-EchoPort, answered with the game's confirmation, or 'save started' when the write outlasts Takaro's 10 s; refused without -EchoPort). The game's console functions print to a console connection only, so they cannot return output here.",
  },
  sendMessage = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: global and directed messages seen in the client chat.",
    reason = "HBlueprintUtils:SendChatToXiTong (everyone) or SendChatToXiTongToPlayer (opts.recipient), system channel, with the sender name as the line's name.",
  },
  teleportPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: two teleports read back at the target positions.",
    reason = "The server console's GotoPostion(account, x, y, z), in-process.",
  },
  kickPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: the player was removed and rejoined right away.",
    reason = "Puts the account on the game's blocked-account list, which the server enforces at once (the player is dropped and saved as on a normal leave), then lifts it as soon as the player is gone; the answer waits for that (5 s). The player can rejoin right away.",
  },
  banPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: a timed ban refused the rejoin and ended by itself; a permanent ban held.",
    reason = "The game's blocked-account list (console Update_ServerPermissionList 1 1 <account>, list switched on), which the game enforces on join; an online player is kicked. Reason and expiry are kept in takaro-bans.json; the connector lifts timed bans itself.",
  },
  unbanPlayer = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: unban while offline, then the player rejoined.",
    reason = "Update_ServerPermissionList 1 0 <account>, also for offline players (the account is the SteamID64).",
  },
  listBans = {
    status = "live-supported",
    responseShape = "IBanDTO[] { player, reason, expiresAt? } (bare array)",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: timed and permanent bans listed with names and expiry.",
    reason = "The bans this connector placed. The game's console prints its own list only to a console connection, so bans made in the game console are not listed.",
  },
  testReachability = {
    status = "live-supported",
    responseShape = "{ connectable, reason }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: reachable from Takaro.",
    reason = "World loaded (HGameModeBase) and the game mode's server console object found.",
  },
  shutdown = {
    status = "live-supported",
    responseShape = "{ success }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: the server saved and stopped; refused while disabled.",
    reason = "Off unless ENABLE_DESTRUCTIVE_COMMANDS=true. Answers first, then the console SaveAndExit(5).",
  },
  getMapInfo = {
    status = "schema-fallback",
    responseShape = "MapInfoDTO with enabled=false",
    liveVerification = M.PENDING,
    reason = "No map tiles are rendered for Soulmask.",
  },
  getMapTile = {
    status = "unsupported",
    responseShape = "{ success: false, errorMessage }",
    liveVerification = M.PENDING,
    reason = "The server ships no map art.",
  },
}

M.events = {
  ["player-connected"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: every join with the Steam id.",
    reason = "A new account among the HPlayerStates (checked every second), announced once the character exists or after 30 s.",
  },
  ["player-disconnected"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: every leave, kick and shutdown.",
    reason = "An account gone from the HPlayerStates (checked every second).",
  },
  ["chat-message"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer, channel: global|team, msg: string }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: world chat from the client, before and after an outage.",
    reason = "RegisterHook on the HPlayerController chat server RPCs: SendWorldChatMessage and SendFuJinChatMessage (nearby) are global, SendGongHuiChatMessage (guild) and SendZuRenChatMessage are team. Takaro's messages are system lines, never player chat: no echo. Lines that carry a password or a gm command are never forwarded.",
  },
  ["player-death"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer, attacker?: IGamePlayer, position?: { x, y, z } }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: a fall death with the place of death.",
    reason = "The death flag (HCharacterBase.SiWang) of the player's character going up, polled every 250 ms; position from the character. The attacker is set when the last hit within 10 s (OnHandleDamageOnServer, watched for player characters) came from another player.",
  },
  ["entity-killed"] = {
    status = "live-supported",
    payloadShape = "{ player: IGamePlayer, entity: string, weapon: string }",
    liveVerification = "live 2026-12-14 on Soulmask build 27311046 through Takaro with a real Windows client: a creature killed with a spear in hand.",
    reason = "K2_OnBeforeOutOfHealthOnServer on a creature whose damage instigator is a player (seen through a native ProcessEvent watch). entity = the creature's name, weapon = the main-hand weapon item (Fists when empty).",
  },
  log = {
    status = "unsupported",
    payloadShape = "{ msg: string }",
    liveVerification = M.PENDING,
    reason = "No server log lines are forwarded.",
  },
}

return M
