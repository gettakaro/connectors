-- Palworld game adapter. Every call into the engine goes through the UE4SS globals in `env`, so tests run this
-- file against a fake engine. Runs on the game thread only (see main.lua); every engine read is wrapped in pcall.
--
-- Surfaces (dedicated server, UE4SS reflection of /Script/Pal):
--   players        REST /v1/api/players (user id, name, IP, ping, level) + PalPlayerState (PlayerUId, pawn)
--   chat           RegisterHook PalPlayerController:EnterChat_Receive(Message, Category) = what a player typed
--   deaths         RegisterHook PalPlayerCharacter:OnDeadPlayer_Server(DeadInfo)
--   kills          RegisterHook PalUtility:DropItem_FromEnemyDeath(EnemyActor, LastAttacker) (object params only:
--                  every hook whose parameter is the FPalDeadInfo struct crashed UE4SS on a Pal's death)
--   messages       PalUtility:SendSystemToPlayerChat (chat line), PalGameStateInGame:BroadcastServerNotice (banner)
--   location       pawn K2_GetActorLocation; teleport PalUtility:Teleport
--   inventory      PalPlayerInventoryData containers; give PalPlayerInventoryData:AddItem_ServerInternal
--   catalogue      PalStaticItemDataBase objects, names from PalMasterDataTablesUtility:GetLocalizedText
--   moderation     REST kick/ban/unban (the game keeps its ban list itself; no reflected function writes it)
--   save/shutdown  REST save, shutdown
local json = require("takaro.json")
local util = require("takaro.util")
local players = require("takaro.players")
local chatname = require("takaro.chatname")
local rest = require("takaro.rest")
local sha256 = require("takaro.sha256")

local M = {}

M.UE = {
  GameState = "PalGameStateInGame",
  PlayerState = "PalPlayerState",
  ItemContainer = "PalItemContainer",
  StaticItem = "PalStaticItemDataBase",
  CharacterDatabase = "PalDatabaseCharacterParameter",
  DataTableLibrary = "/Script/Engine.Default__DataTableFunctionLibrary",
  PalUtility = "/Script/Pal.Default__PalUtility",
  TextUtility = "/Script/Pal.Default__PalMasterDataTablesUtility",
  ChatHook = "/Script/Pal.PalPlayerController:EnterChat_Receive",
  DeathHook = "/Script/Pal.PalPlayerCharacter:OnDeadPlayer_Server",
  KillHook = "/Script/Pal.PalUtility:DropItem_FromEnemyDeath",
  AddItem = "/Script/Pal.PalPlayerInventoryData:AddItem_ServerInternal",
  PlayerCharacter = "/Script/Pal.PalPlayerCharacter",
}

-- EPalLocalizeTextCategory values and their row prefixes (read live from the server's text tables).
M.TEXT_PAL_NAME = 4
M.TEXT_ITEM_NAME = 11
M.TEXT_ITEM_DESC = 12
M.TEXT_MAPOBJECT_NAME = 13
M.TEXT_PREFIX = { [4] = "PAL_NAME_", [11] = "ITEM_NAME_", [12] = "ITEM_DESC_", [13] = "MAPOBJECT_NAME_" }
-- Rich-text tags in item descriptions and the text category that names their id.
M.TAG_CATEGORY = { itemName = 11, mapObjectName = 13, characterName = 4, palName = 4 }
-- DT_PalMonsterParameter row prefixes of special variants of a Pal species, and what the entity name says about them.
-- Lower case: the spelling of a row differs between starts (see Game:code_of).
M.VARIANTS = { { "^boss_", "Alpha" }, { "^gym_", "Tower Boss" }, { "^raid_", "Raid Boss" },
  { "^predator_", "Predator" }, { "^summon_", "Summoned" } }
M.RARITY = { [1] = "Uncommon", [2] = "Rare", [3] = "Epic", [4] = "Legendary" }
-- Inventory containers of PalPlayerDataInventoryInfo, in the order the game's inventory screen shows them.
M.CONTAINERS = { "CommonContainerId", "EssentialContainerId", "WeaponLoadOutContainerId", "PlayerEquipArmorContainerId",
  "FoodEquipContainerId" }
-- EPalChatCategory as the client sends it in EnterChat_Receive: 1 global, 2 guild, 3 say (nearby).
M.CHAT_TO_TAKARO = { [1] = "global", [2] = "team", [3] = "global" }

-- PalServer prints a console line for every REST call, so REST is read only when needed: when the engine's set of
-- PlayerStates changes (checked at 1 Hz, no REST), while a joining player is still loading, when Takaro asks, and
-- once a minute as a safety net.
M.PRESENCE_MS = 1000           -- engine PlayerState set check (join/leave detection)
M.PENDING_POLL_MS = 3000       -- REST reading while a joined player has not spawned yet
M.REST_POLL_MS = 60000         -- safety-net REST reading
M.BARE_HANDS = "Fists"         -- entity-killed weapon of a kill without a weapon in hand
-- A character reports level 1 for about a second after it spawns, before its save is applied (seen on every join),
-- and Takaro records any change as a level-up or level-down. The level is reported only once the character has been
-- in the world this long.
M.LEVEL_SETTLE_MS = 10000
M.FRESH_MS = 2000              -- a reading this young is always fresh
M.STABLE_FRESH_MS = 30000      -- a reading is fresh this long while the engine's player set has not changed
M.LOADING_POLL_MS = 120000     -- a player without a character id is read at the fast rate for at most this long
M.DEATH_WAIT_MS = 60000        -- how long a death waits for its player to appear in the REST list
M.ATTACKER_WAIT_MS = 8000      -- how long it waits for its attacker, once the player is known
M.ANNOUNCE_GRACE_MS = 30000    -- a joining player is announced once spawned, or after this long
M.INVENTORY_SETTLE_MS = 60000 -- an empty inventory this soon after the spawn is "not loaded yet"
M.CATALOG_BUDGET_US = 3000     -- game-thread time per 100 ms tick for building the item catalogue
M.BAN_CHECK_EVERY_MS = 10000
M.MAX_GIVE = 9999
M.SHUTDOWN_WAIT_S = 5
-- Online readings are ignored this long after an accepted shutdown; a server that is still up then is read again.
M.SHUTDOWN_IGNORE_MS = 60000
M.BANS_FILE = "takaro-bans.json"
-- Who Takaro was told is online. The connector stops with the server, so a stop from outside Takaro (REST or admin
-- shutdown, hosting panel, crash) is only noticed at the next start, which reports these players as gone.
M.ONLINE_FILE = "takaro-online.json"
M.CODES_FILE = "takaro-codes.txt"
M.CODES_SAVE_MS = 10000
-- Every item code that connector 0.2.2 and older reported in two spellings, depending on the start. Shop listings may
-- hold either one, and Takaro refuses to sell an item whose code is no longer reported (see Game:old_items).
M.OLD_ITEM_CODES = { "Bow_Triple", "Bow_triple", "CheeseBurger", "CheeseBurger_2", "Cheeseburger", "Cheeseburger_2",
  "GunPowder", "GunPowder2", "Gunpowder", "Gunpowder2", "Poppy", "poppy", "Potion", "potion", "SkillCard_StoneShotGun",
  "SkillCard_StoneShotgun" }
M.REGISTERED_FILE = "TakaroRegistered.txt" -- written by app.lua once Takaro accepted the registration
M.BANLIST_FILE = "Pal/Saved/SaveGames/banlist.txt"

local Game = {}
Game.__index = Game

local function valid(o)
  if o == nil then return false end
  local ok, v = pcall(function() return o:IsValid() end)
  return ok and v == true
end
M.valid = valid

local function str(v)
  if v == nil then return nil end
  if type(v) == "string" then return v end
  local ok, s = pcall(function() return v:ToString() end)
  if ok and type(s) == "string" then return s end
  return nil
end
M.str = str

-- FGuid (A, B, C, D as signed int32 through UE4SS) -> the 32-hex-digit id the REST API prints as playerId.
function M.guid_hex(g)
  local ok, s = pcall(function()
    return string.format("%08X%08X%08X%08X", g.A & 0xffffffff, g.B & 0xffffffff, g.C & 0xffffffff, g.D & 0xffffffff)
  end)
  return ok and s or nil
end

-- "Factory_Hard_04" -> "Factory Hard 04": for an id the game has no text for, and for item names written like an id.
function M.humanize(id)
  return util.trim((tostring(id or ""):gsub("_", " ")))
end

-- Item description text without the game's rich-text tags: "<itemName id=|Fiber|/>" -> the name resolve(tag, id)
-- gives (the game's own text), else the id humanized; other tags are dropped.
function M.plain_text(s, resolve)
  s = tostring(s or "")
  s = s:gsub("<([%w_]+)%s+id=|([^|]*)|%s*/>", function(tag, id)
    return (resolve and resolve(tag, id)) or M.humanize(id)
  end)
  s = s:gsub("<[^>]*>", ""):gsub("[\r\n]+", " "):gsub("%s+", " ")
  return util.trim(s)
end

-- opts: mod_dir, config (TakaroConfig), fs ({ read, write })
function M.new(env, log, opts)
  opts = opts or {}
  local g = setmetatable({}, Game)
  g.env, g.log = env or {}, log
  g.dir = opts.mod_dir or "."
  g.cfg = opts.config or {}
  g.fs = opts.fs
  g.account = opts.account -- the Takaro server player events are for (app.lua); nil = no registration token
  g.root = rest.server_root(g.dir)
  g.online = {}        -- gameId -> { player, userId, uid, level, announced, firstSeen }
  g.byUid = {}         -- PlayerUId hex -> gameId
  g.pendingDeaths = {} -- deaths of players the REST list does not name yet: { uid, position, attackerUid, at }
  g.lastPos = {}       -- gameId -> { x, y, z }
  g.restReadAt = nil
  g.restWaiters = {}
  g.nextPoll = 0
  g.nextPresence = 0
  g.presence = nil       -- engine PlayerState signature at the last check
  g.readPresence = nil   -- the signature when the last REST reading was taken
  g.seeded = false
  g.catalog = nil      -- { state = "building"|"done", items = {...}, byCode = { [lower-case code] = item } }
  g.stats = { gameThreadUs = 0, ticks = 0, maxTickUs = 0, chat = 0, deaths = 0, kills = 0 }
  g:init_rest()
  g:load_bans()
  g:load_online()
  g:load_codes()
  return g
end

function Game:now_ms()
  if self.env.now_ms then return self.env.now_ms() end
  return math.floor(os.clock() * 1000)
end

function Game:now_us()
  if self.env.now_us then return self.env.now_us() end
  return math.floor(os.clock() * 1000000)
end

function Game:read_file(rel)
  if not self.fs then return nil end
  return self.fs.read(self.root .. "/" .. rel)
end

function Game:init_rest()
  local url, password = util.trim(self.cfg.restUrl or ""), self.cfg.adminPassword or ""
  if url == "" or password == "" then
    local s = rest.parse_settings(self:read_file(rest.SETTINGS_FILE))
    if s then
      if url == "" and s.enabled then url = "http://127.0.0.1:" .. tostring(s.port) end
      if password == "" then password = s.adminPassword end
      if not s.enabled and self.log then
        self.log:warn("RESTAPIEnabled is not True in %s; players, kick and ban need it", rest.SETTINGS_FILE)
      end
    elseif self.log then
      self.log:warn("cannot read %s; set PALWORLD_REST_URL and PALWORLD_ADMIN_PASSWORD in TakaroConfig.txt",
        rest.SETTINGS_FILE)
    end
  end
  if self.log and self.log.add_secret then self.log:add_secret(password) end
  self.rest = rest.new({ request = self.env.http_request, poll = self.env.http_poll, now = function() return self:now_ms() end,
    log = self.log, url = url, password = password })
  if self.log then
    self.log:info("REST API %s (password %s)", url ~= "" and url or "not configured", password ~= "" and "set" or "MISSING")
  end
end

-- ---------------------------------------------------------------- engine helpers

function Game:static(path)
  self.statics = self.statics or {}
  local o = self.statics[path]
  if valid(o) then return o end
  local ok, found = pcall(self.env.StaticFindObject, path)
  if ok and valid(found) then
    self.statics[path] = found
    return found
  end
  return nil
end

function Game:game_state()
  if valid(self.gs) then return self.gs end
  local ok, gs = pcall(self.env.FindFirstOf, M.UE.GameState)
  if ok and valid(gs) then self.gs = gs return gs end
  return nil
end

function Game:world_loaded()
  return self:game_state() ~= nil
end

-- All PalPlayerStates by PlayerUId hex.
function Game:player_states()
  local out = {}
  local ok, list = pcall(self.env.FindAllOf, M.UE.PlayerState)
  if not ok or type(list) ~= "table" then return out end
  for _, ps in ipairs(list) do
    if valid(ps) then
      local okU, uid = pcall(function() return M.guid_hex(ps.PlayerUId) end)
      if okU and uid then out[uid] = ps end
    end
  end
  return out
end

function Game:state_of(gameId)
  local rec = self.online[gameId]
  if not rec or not rec.uid then return nil end
  local ps = self:player_states()[rec.uid]
  return ps
end

function Game:pawn_of(ps)
  if not valid(ps) then return nil end
  local ok, pawn = pcall(function()
    local pc = ps:GetOwner()
    if not valid(pc) then return nil end
    return pc.Pawn
  end)
  if ok and valid(pawn) then return pawn end
  return nil
end

function Game:actor_location(actor)
  local ok, v = pcall(function()
    local l = actor:K2_GetActorLocation()
    return { x = l.X, y = l.Y, z = l.Z }
  end)
  if ok and type(v) == "table" and type(v.x) == "number" then return v end
  return nil
end

-- The gameId of a PalPlayerState (through the REST online list), or nil.
function Game:game_id_of_state(ps)
  local uid = valid(ps) and M.guid_hex(ps.PlayerUId)
  return uid and self.byUid[uid] or nil
end

-- ---------------------------------------------------------------- players (REST)

-- Kept per Takaro server (opts.account): players another server was told about are never reported to this one.
function Game:load_online()
  local text = self.account and self.fs and self.fs.read(self.dir .. "/" .. M.ONLINE_FILE)
  if not text then return end
  local ok, file = pcall(json.decode, text)
  if ok and type(file) == "table" and file.account == self.account and type(file.players) == "table" then
    self.wasOnline, self.onlineSaved = file.players, text
  end
end

function Game:save_online()
  if not (self.fs and self.account) then return end
  local list = self:online_list()
  for _, p in ipairs(list) do p.ping = nil end
  local ok, text = pcall(json.encode, { account = self.account, players = list })
  if ok and text ~= self.onlineSaved and self.fs.write(self.dir .. "/" .. M.ONLINE_FILE, text) then
    self.onlineSaved = text
  end
end

local function rest_player(raw)
  if type(raw) ~= "table" then return nil end
  local userId = util.opt_string(raw.userId)
  local p = players.to_player({ userId = userId, name = util.opt_string(raw.name), ip = util.opt_string(raw.ip or raw.iP),
    ping = util.opt_number(raw.ping) })
  if not p then return nil end
  local uid = util.opt_string(raw.playerId)
  -- Joined, not spawned yet: the id is all zeros or the text "None", for about 5 seconds.
  if uid and (uid:match("^0+$") or not uid:match("^%x+$")) then uid = nil end
  return {
    player = p, userId = userId, uid = uid and uid:upper() or nil, level = util.opt_number(raw.level),
    x = util.opt_number(raw.location_x), y = util.opt_number(raw.location_y),
  }
end
M.rest_player = rest_player

-- Starts a REST read of the online list unless one is running; cb (optional) runs when it is done.
function Game:poll_players(cb)
  if cb then self.restWaiters[#self.restWaiters + 1] = cb end
  if self.polling then return end
  self.polling = true
  local sig = self.presence
  self.rest:get("/v1/api/players", function(ok, value)
    self.polling = false
    local waiters = self.restWaiters
    self.restWaiters = {}
    if ok and type(value) == "table" and type(value.players) == "table" then
      self.restError = nil
      self.readPresence = sig
      self:apply_players(value.players)
      for _, w in ipairs(waiters) do pcall(w, true) end
    else
      self.restError = tostring(value)
      self:report_deaths()
      for _, w in ipairs(waiters) do pcall(w, false, self.restError) end
    end
  end)
end

-- Reconciles the online list with a REST reading: one player-connected per join (once the player has spawned, so
-- the name is the character name), one player-disconnected per leave. REST is the only owner of both events.
function Game:apply_players(list)
  local now = self:now_ms()
  -- The leaves are already sent; the players still standing in the shutdown wait must not count as new joins.
  if self.stoppingUntil and now < self.stoppingUntil then return end
  self.restReadAt = now
  local seen = {}
  for _, raw in ipairs(list) do
    local r = rest_player(raw)
    if r then
      local id = r.player.gameId
      seen[id] = true
      local rec = self.online[id]
      if not rec then
        rec = { firstSeen = now, announced = not self.seeded }
        self.online[id] = rec
      end
      rec.player, rec.userId, rec.level = r.player, r.userId, r.level
      if r.uid then
        if rec.uid ~= r.uid then rec.spawnedAt = now end
        rec.uid = r.uid
        self.byUid[r.uid] = id
      end
      if r.x and r.y and not self.lastPos[id] then self.lastPos[id] = { x = r.x, y = r.y, z = 0 } end
      if not rec.announced and (rec.uid or now - rec.firstSeen >= M.ANNOUNCE_GRACE_MS) then
        rec.announced = true
        self:check_ban_on_join(id)
        if self.events then self.events:player_connected(r.player) end
      end
    end
  end
  self:report_deaths() -- before the leaves: a player may die and leave between two readings
  for id, rec in pairs(self.online) do
    if not seen[id] then
      self.online[id] = nil
      if rec.uid then self.byUid[rec.uid] = nil end
      if rec.announced and self.seeded and self.events then self.events:player_disconnected(rec.player) end
    end
  end
  -- First reading after a start: whoever was online when the server stopped and is not here now has left.
  if not self.seeded and self.events then
    for _, p in ipairs(self.wasOnline or {}) do
      if type(p) == "table" and p.gameId and not seen[p.gameId] then self.events:player_disconnected(p) end
    end
    self.wasOnline = nil
  end
  self.seeded = true
  self:save_online()
  -- A player still loading is read again soon, so the join is announced right after the character spawns.
  if self:any_pending() then self.nextPoll = math.min(self.nextPoll, now + M.PENDING_POLL_MS) end
end

function Game:online_list()
  local out = {}
  for _, rec in pairs(self.online) do
    if rec.announced then out[#out + 1] = util.shallow_copy(rec.player) end
  end
  table.sort(out, function(a, b) return a.gameId < b.gameId end)
  return out
end

-- The engine's player set: sorted PlayerUIds of every PalPlayerState (a joining player shows up with an all-zero id).
function Game:presence_signature()
  local ok, list = pcall(self.env.FindAllOf, M.UE.PlayerState)
  if not ok or type(list) ~= "table" then return "" end
  local ids = {}
  for _, ps in ipairs(list) do
    -- A PlayerState without a controller is a player who left (the engine keeps it a while, e.g. after a ban kick).
    if valid(ps) then
      local okO, owner = pcall(function() return ps:GetOwner() end)
      if okO and valid(owner) then ids[#ids + 1] = M.guid_hex(ps.PlayerUId) or "?" end
    end
  end
  table.sort(ids)
  return table.concat(ids, ",")
end

function Game:reading_fresh()
  if not self.restReadAt then return false end
  local age = self:now_ms() - self.restReadAt
  if age <= M.FRESH_MS then return true end
  return age <= M.STABLE_FRESH_MS and self.presence ~= nil and self.presence == self.readPresence
end

-- Is a player still loading, or a death still waiting for its player?
function Game:any_pending()
  if #self.pendingDeaths > 0 then return true end
  local now = self:now_ms()
  for _, rec in pairs(self.online) do
    if not rec.announced or (not rec.uid and now - rec.firstSeen < M.LOADING_POLL_MS) then return true end
  end
  return false
end

-- Answers from a fresh reading, else reads first.
function Game:with_players(done, fn)
  if self:reading_fresh() then return done(fn()) end
  self:poll_players(function(ok, why)
    if ok then done(fn()) else done({ ok = false, reason = why }) end
  end)
  return nil
end

function Game:reachability(_params, done)
  if not self:world_loaded() then return { ok = true, value = { connectable = false, reason = "world is not loaded yet" } } end
  return self:with_players(done, function()
    return { ok = true, value = { connectable = true } }
  end) or nil
end

function Game:list_players(_params, done)
  return self:with_players(done, function() return { ok = true, value = self:online_list() } end)
end

function Game:get_player(params, done)
  return self:with_players(done, function()
    local rec = self.online[params.gameId]
    if rec then return { ok = true, value = util.shallow_copy(rec.player) } end
    return { ok = false, reason = "player is offline" }
  end)
end

-- ---------------------------------------------------------------- location / teleport

function Game:get_player_location(params)
  local id = params.gameId
  local ps = self.online[id] and self:state_of(id)
  local pawn = ps and self:pawn_of(ps)
  local pos = pawn and self:actor_location(pawn)
  if pos then
    self.lastPos[id] = pos
    return { ok = true, value = pos }
  end
  -- Takaro reads the position right after a join or leave: answer the last one seen (REST has x/y while loading).
  if self.lastPos[id] then return { ok = true, value = util.shallow_copy(self.lastPos[id]) } end
  return { ok = false, reason = "player is offline" }
end

function Game:teleport_player(params)
  local ps = self.online[params.gameId] and self:state_of(params.gameId)
  if not ps then return { ok = false, reason = "player is offline" } end
  local pawn = self:pawn_of(ps)
  if not pawn then return { ok = false, reason = "player has no character in the world (loading or dead)" } end
  local okD, dead = pcall(function() return ps:IsPlayerDead() end)
  if not okD or dead ~= false then return { ok = false, reason = "game_error: player is dead" } end
  local U = self:static(M.UE.PalUtility)
  if not U then return { ok = false, reason = "game_error: PalUtility not found" } end
  local ok, res = pcall(function()
    return U:Teleport(pawn, { X = params.x, Y = params.y, Z = params.z }, { X = 0, Y = 0, Z = 0, W = 1 }, true, false)
  end)
  if not ok then return { ok = false, reason = "game_error: teleport failed: " .. tostring(res) } end
  if res == false then return { ok = false, reason = "game_error: the game refused the teleport" } end
  self.lastPos[params.gameId] = { x = params.x, y = params.y, z = params.z }
  return { ok = true }
end

-- ---------------------------------------------------------------- messages

function Game:all_uids(onlyGameId)
  local out = {}
  for uid, ps in pairs(self:player_states()) do
    local id = self.byUid[uid]
    if not onlyGameId or id == onlyGameId then
      local ok, g = pcall(function() return ps.PlayerUId end)
      if ok and g then out[#out + 1] = g end
    end
  end
  return out
end

function Game:system_chat(text, recipientGameId)
  local U, gs = self:static(M.UE.PalUtility), self:game_state()
  if not U or not gs then return false, "world is not loaded" end
  local uids = self:all_uids(recipientGameId)
  if recipientGameId and #uids == 0 then return false, "player is offline" end
  if #uids == 0 then return true end -- nobody online: nothing to deliver
  local ok, err = pcall(function() U:SendSystemToPlayerChat(gs, text, uids) end)
  if not ok then return false, "game_error: " .. tostring(err) end
  return true
end

function Game:send_message(params)
  local text = chatname.render(params.senderName, params.message)
  local ok, why = self:system_chat(text, params.recipientGameId)
  if not ok then return { ok = false, reason = why } end
  return { ok = true }
end

-- ---------------------------------------------------------------- codes

-- FNames ignore case, and a name reads back in the spelling that was loaded first in this process, so the same item
-- or Pal can be "Cheeseburger" on one start and "CheeseBurger" on the next. Takaro compares codes exactly and would
-- store both. The first spelling seen on this server is kept in CODES_FILE and sent from then on. Further lines with
-- the same code in another spelling are old spellings: items are listed under those too, so that shop listings made
-- with them can still be bought.
function Game:load_codes()
  self.codes, self.codesDirty = {}, false
  self.oldCodes = {}  -- lower-case code -> its old spellings
  self.respelled = {} -- lower-case codes this start spells differently; only counted for the log
  local text = self.fs and self.fs.read(self.dir .. "/" .. M.CODES_FILE)
  -- Registered before but no codes file yet: an upgrade from 0.2.2 or older.
  self.upgraded = not text and self.fs ~= nil and self.fs.read(self.dir .. "/" .. M.REGISTERED_FILE) ~= nil
  -- A last line without its line end was cut off while writing: not a code.
  for code in tostring(text or ""):gmatch("([^\r\n]+)\r?\n") do
    local key = code:lower()
    if not self.codes[key] then self.codes[key] = code else self:add_old_code(code) end
  end
end

function Game:add_old_code(code)
  local key = code:lower()
  if self.codes[key] == code then return false end
  local old = self.oldCodes[key] or {}
  for _, c in ipairs(old) do if c == code then return false end end
  old[#old + 1] = code
  self.oldCodes[key] = old
  return true
end

-- Catalogue entries for the old spellings of the given items.
function Game:old_items(items)
  if self.upgraded then
    for _, code in ipairs(M.OLD_ITEM_CODES) do
      if self.catalog.byCode[code:lower()] and self:add_old_code(code) then self.codesDirty = true end
    end
  end
  local out = {}
  for _, it in ipairs(items) do
    for _, code in ipairs(self.oldCodes[it.code:lower()] or {}) do
      local e = util.shallow_copy(it)
      e.code = code
      out[#out + 1] = e
    end
  end
  return out
end

function Game:save_codes()
  if not self.codesDirty or not self.fs then return end
  -- The file ends the upgrade: it must not exist before the old spellings are in it.
  if self.upgraded and not self:items_done() then return end
  local list = {}
  for key in pairs(self.codes) do list[#list + 1] = key end
  table.sort(list)
  for i, key in ipairs(list) do -- the spelling in use comes first
    list[i] = table.concat({ self.codes[key], table.unpack(self.oldCodes[key] or {}) }, "\n")
  end
  if self.fs.write(self.dir .. "/" .. M.CODES_FILE, table.concat(list, "\n") .. "\n") then
    self.codesDirty = false
  elseif self.log and not self.codesWarned then
    self.codesWarned = true
    self.log:warn("cannot write %s; item and Pal codes can change letter case on the next start", M.CODES_FILE)
  end
end

-- The spelling of an engine name that Takaro gets on every start.
function Game:code_of(raw)
  if not raw or raw == "None" then return raw end
  local key = raw:lower()
  local code = self.codes[key]
  if not code then
    code = raw
    self.codes[key] = code
    self.codesDirty = true
  elseif code ~= raw then
    self.respelled[key] = true
  end
  return code
end

-- ---------------------------------------------------------------- catalogue

-- The game ships placeholder texts for unused rows ("en Text", "en_text", "-"); those are not names.
function M.real_text(text)
  if type(text) ~= "string" then return false end
  local t = util.trim(text)
  if t == "" or not t:find("%a") then return false end
  if t:lower():find("^en[ _]text") then return false end
  return true
end

-- Item codes that are not player items even when the game names them (debug and test copies).
M.NOT_ITEM_CODE = { "debug", "test", "dummy" }

function Game:localized(category, id)
  local U, gs = self:static(M.UE.TextUtility), self:game_state()
  if not U or not gs then return nil end
  local key = (M.TEXT_PREFIX[category] or "") .. id
  local ok, text = pcall(function() return U:GetLocalizedText(gs, category, self.env.FName(key)):ToString() end)
  -- A missing text comes back as its key. FNames ignore case, so the key can return in another spelling.
  if not ok or type(text) ~= "string" or text:lower() == key:lower() or not M.real_text(text) then return nil end
  return text
end

function Game:catalog_start()
  local ok, list = pcall(self.env.FindAllOf, M.UE.StaticItem)
  if not ok or type(list) ~= "table" or #list == 0 then return false end
  self.catalog = { state = "building", objects = list, i = 1, items = {}, byCode = {}, skipped = 0,
    startedAt = self:now_ms() }
  return true
end

function Game:catalog_entry(o)
  local okId, id = pcall(function() return str(o.ID) end)
  if not okId or not id or id == "None" or self.catalog.byCode[id:lower()] then return nil end
  for _, bad in ipairs(M.NOT_ITEM_CODE) do
    if id:lower():find(bad, 1, true) then return false end
  end
  local okB, base = pcall(function() return str(o.ItemBaseName) end)
  base = okB and base or nil
  local name = self:localized(M.TEXT_ITEM_NAME, id)
  local descId = id
  if not name and base and base ~= "None" then
    name = self:localized(M.TEXT_ITEM_NAME, base)
    descId = base
  end
  if not name then return false end -- test, dummy and internal entries have no player-facing name
  local desc = self:localized(M.TEXT_ITEM_DESC, descId)
  local okR, rarity = pcall(function() return o.Rarity end)
  local function resolve(tag, ref)
    local cat = M.TAG_CATEGORY[tag]
    return cat and self:localized(cat, ref) or nil
  end
  name = M.humanize(M.plain_text(name, resolve)) -- unreleased items have texts like "Antibiotic_Good"
  if not M.real_text(name) then return false end
  return { code = self:code_of(id), name = name, description = desc and M.plain_text(desc, resolve) or nil,
    rarity = okR and tonumber(rarity) or 0 }
end

-- Rarity variants share the game's name ("Monarch's Crown" 1..5): the variant's rarity goes after the name.
function M.disambiguate(items)
  local count = {}
  for _, it in ipairs(items) do count[it.name] = (count[it.name] or 0) + 1 end
  for _, it in ipairs(items) do
    if count[it.name] > 1 and M.RARITY[it.rarity] then it.name = it.name .. " (" .. M.RARITY[it.rarity] .. ")" end
  end
  -- Still the same name (same rarity too): the shortest code keeps the plain name, the others get their code.
  local groups = {}
  for _, it in ipairs(items) do
    groups[it.name] = groups[it.name] or {}
    table.insert(groups[it.name], it)
  end
  for _, g in pairs(groups) do
    if #g > 1 then
      table.sort(g, function(a, b) if #a.code ~= #b.code then return #a.code < #b.code end return a.code < b.code end)
      for i = 2, #g do g[i].name = g[i].name .. " [" .. g[i].code .. "]" end
    end
  end
  table.sort(items, function(a, b) return a.code < b.code end)
  return items
end

function Game:catalog_step(budgetUs)
  local c = self.catalog
  if not c or c.state ~= "building" then return end
  local t0 = self:now_us()
  while not c.itemsDone and c.i <= #c.objects do
    local o = c.objects[c.i]
    c.i = c.i + 1
    local e = valid(o) and self:catalog_entry(o)
    if e then
      c.items[#c.items + 1] = e
      c.byCode[e.code:lower()] = e
    elseif e == false then
      c.skipped = c.skipped + 1
    end
    if self:now_us() - t0 >= budgetUs then return end
  end
  if not c.itemsDone then
    c.itemsDone = true
    M.disambiguate(c.items)
    for _, it in ipairs(c.items) do it.rarity = nil end
    local old = self:old_items(c.items)
    for _, it in ipairs(old) do c.items[#c.items + 1] = it end
    self:save_codes()
    if self.log then
      self.log:info("item catalogue: %d items, %d of them old spellings kept for shop listings, %d entries without a "
        .. "player-facing name left out, %d ms", #c.items, #old, c.skipped, self:now_ms() - c.startedAt)
    end
    c.objects = self:entity_rows() or {}
    c.i = 1
    c.entities, c.seenEntity, c.entitySkipped = {}, {}, 0
    if self:now_us() - t0 >= budgetUs then return end
  end
  while c.i <= #c.objects do
    local row = c.objects[c.i]
    c.i = c.i + 1
    local e = self:entity_entry(row)
    if e and not c.seenEntity[e.name] then
      c.seenEntity[e.name] = true
      c.entities[#c.entities + 1] = e
    elseif not e then
      c.entitySkipped = c.entitySkipped + 1
    end
    if self:now_us() - t0 >= budgetUs then return end
  end
  table.sort(c.entities, function(a, b) return a.code < b.code end)
  c.entityByCode = {}
  for _, e in ipairs(c.entities) do c.entityByCode[e.code:lower()] = e end
  c.state, c.objects, c.seenEntity = "done", nil, nil
  self:save_codes()
  if self.log then
    self.log:info("entity catalogue: %d Pals, %d rows without a player-facing name left out; catalogues done in %d ms",
      #c.entities, c.entitySkipped, self:now_ms() - c.startedAt)
    local n = 0
    for _ in pairs(self.respelled) do n = n + 1 end
    self.log:info("codes: %d come back in another letter case on this start; Takaro gets the spelling in %s", n,
      M.CODES_FILE)
  end
end

-- The row names of DT_PalMonsterParameter (every Pal species and its variants), or nil.
function Game:entity_rows()
  local ok, rows = pcall(function()
    local db = self.env.FindFirstOf(M.UE.CharacterDatabase)
    if not valid(db) then return nil end
    local lib = self:static(M.UE.DataTableLibrary)
    if not lib then return nil end
    local out = {}
    lib:GetDataTableRowNames(db.MonsterParameterDataTable, out)
    local names = {}
    for i, v in ipairs(out) do
      local okV, name = pcall(function() return str(v:get()) end)
      names[i] = okV and name or nil
    end
    return names
  end)
  if ok then return rows end
  if self.log then self.log:warn("entity catalogue unavailable: %s", tostring(rows)) end
  return nil
end

-- One IEntityDTO for a monster row, or nil when the game has no player-facing name for it.
function Game:entity_entry(row)
  if type(row) ~= "string" or row == "" then return nil end
  local base, variant = row, nil
  for _, v in ipairs(M.VARIANTS) do
    local _, last = base:lower():find(v[1])
    if last then base, variant = base:sub(last + 1), v[2] break end
  end
  local name = self:localized(M.TEXT_PAL_NAME, base) or self:localized(M.TEXT_PAL_NAME, (base:gsub("_%d+$", "")))
  if not name or name == "Unidentified Pal" then return nil end
  if variant then name = name .. " (" .. variant .. ")" end
  return { code = self:code_of(row), name = name, type = variant and "hostile" or "neutral" }
end

function Game:catalogs_done()
  return self.catalog ~= nil and self.catalog.state == "done"
end

function Game:items_done()
  return self.catalog ~= nil and self.catalog.itemsDone == true
end

function Game:list_items()
  if not self:items_done() then return { ok = false, reason = "item catalogue is still being built" } end
  local out = {}
  for i, it in ipairs(self.catalog.items) do out[i] = util.shallow_copy(it) end
  return { ok = true, value = out }
end

function Game:list_entities()
  if not self:catalogs_done() then return { ok = false, reason = "entity catalogue is still being built" } end
  local out = {}
  for i, e in ipairs(self.catalog.entities) do out[i] = util.shallow_copy(e) end
  return { ok = true, value = out }
end
function Game:list_locations() return { ok = false, reason = "Palworld has no named location list on the server" } end

-- ---------------------------------------------------------------- inventory / give

function M.to_hex(bytes) return (bytes:gsub(".", function(c) return string.format("%02x", c:byte()) end)) end
function M.from_hex(hex)
  if #hex % 2 ~= 0 or hex:find("[^%x]") then return nil end
  return (hex:gsub("%x%x", function(h) return string.char(tonumber(h, 16)) end))
end

-- An FName as Unreal stores it: "Head001_2" is the name "Head001" with number 3 (a trailing _<digits> without a
-- leading zero is split off and stored plus one). Returns base, number.
function M.split_fname(s)
  local base, digits = tostring(s):match("^(.+)_(%d+)$")
  if not base or (#digits > 1 and digits:sub(1, 1) == "0") or #digits > 9 then return s, 0 end
  return base, tonumber(digits) + 1
end

-- AddItem_ServerInternal(FName StaticItemId, int32 Count, bool IsAssignPassive, float LogDelay, bool bNotifyLog)
-- -> EPalItemOperationResult (uint8). Called through main.dll's ProcessEvent (takaro_process_event): UE4SS's Lua
-- call path crashes converting this enum return value (UEnum::ForEachName in call_ufunction_from_lua, about every
-- second call right after a join). The parameter offsets are read from the UFunction and checked once.
M.ADD_ITEM_LAYOUT = { StaticItemId = 0, Count = 8, IsAssignPassive = 12, LogDelay = 16, bNotifyLog = 20, ReturnValue = 21 }

function Game:add_item_function()
  if self.addItemFn ~= nil then return self.addItemFn or nil, self.addItemWhy end
  local fn = self:static(M.UE.AddItem)
  if not fn then self.addItemWhy = "AddItem_ServerInternal not found" self.addItemFn = false return nil, self.addItemWhy end
  local seen = {}
  local ok = pcall(function()
    fn:ForEachProperty(function(p) seen[p:GetFName():ToString()] = p:GetOffset_Internal() end)
  end)
  for k, v in pairs(M.ADD_ITEM_LAYOUT) do
    if not ok or seen[k] ~= v then
      self.addItemWhy = "AddItem_ServerInternal parameter layout changed (" .. k .. ")"
      self.addItemFn = false
      if self.log then self.log:error("giveItem disabled: %s", self.addItemWhy) end
      return nil, self.addItemWhy
    end
  end
  self.addItemFn = fn
  return fn
end

-- Calls AddItem_ServerInternal for `code` through ProcessEvent; returns the EPalItemOperationResult or nil, why.
function Game:add_item(inv, code, amount)
  local fn, why = self:add_item_function()
  if not fn then return nil, why end
  if type(self.env.process_event) ~= "function" then return nil, "native ProcessEvent is missing (old dlls/main.dll)" end
  local base, number = M.split_fname(code)
  local okN, index, check = pcall(function()
    return self.env.FName(base):GetComparisonIndex(), self.env.FName(code):GetComparisonIndex()
  end)
  -- UE4SS splits names the same way: the full name and its base must share the comparison index.
  if not okN or type(index) ~= "number" or index ~= check then return nil, "cannot resolve the item name " .. code end
  local okA, objAddr, fnAddr = pcall(function() return inv:GetAddress(), fn:GetAddress() end)
  if not okA or type(objAddr) ~= "number" or type(fnAddr) ~= "number" then return nil, "cannot address the inventory" end
  local params = string.pack("<I4I4i4BxxxfBBxx", index, number, amount, 0, 0.0, 1, 0xFF)
  local out = self.env.process_event(objAddr, fnAddr, M.to_hex(params))
  out = type(out) == "string" and M.from_hex(out) or nil
  if not out or #out ~= #params then return nil, "ProcessEvent refused the call" end
  return out:byte(M.ADD_ITEM_LAYOUT.ReturnValue + 1)
end

function Game:item_name(code)
  local e = self.catalog and self.catalog.byCode[code:lower()]
  return e and e.name or code
end

function Game:containers_of(ps)
  local ok, info = pcall(function() return ps.InventoryData.MyInventoryInfo end)
  if not ok or not info then return nil end
  local want, order = {}, {}
  for i, key in ipairs(M.CONTAINERS) do
    local okI, hex = pcall(function() return M.guid_hex(info[key].ID) end)
    if okI and hex then want[hex] = i end
  end
  local okC, list = pcall(self.env.FindAllOf, M.UE.ItemContainer)
  if not okC or type(list) ~= "table" then return nil end
  for _, c in ipairs(list) do
    local okH, hex = pcall(function() return M.guid_hex(c.ID.ID) end)
    if okH and hex and want[hex] then order[want[hex]] = c end
  end
  return order
end

-- How many of `code` the player carries (every inventory container), or nil when unreadable.
function Game:count_item(ps, code)
  local containers = self:containers_of(ps)
  if not containers then return nil end
  local n, want = 0, code:lower()
  for i = 1, #M.CONTAINERS do
    local c = containers[i]
    if c then
      local ok = pcall(function()
        local slots = c.ItemSlotArray
        for sIdx = 1, #slots do
          if (str(slots[sIdx].ItemId.StaticId) or ""):lower() == want then n = n + (tonumber(slots[sIdx].StackCount) or 0) end
        end
      end)
      if not ok then return nil end
    end
  end
  return n
end

function Game:get_player_inventory(params)
  local rec = self.online[params.gameId]
  if not rec then return { ok = false, reason = "player is offline" } end
  -- Online on REST but no PlayerState yet (joining, or between pawns): the inventory is unknown, not empty.
  local ps = self:state_of(params.gameId)
  if not ps then return { ok = false, reason = "inventory is not loaded" } end
  local containers = self:containers_of(ps)
  if not containers or next(containers) == nil then return { ok = false, reason = "inventory is not loaded" } end
  local out, byCode = {}, {}
  for i = 1, #M.CONTAINERS do
    local c = containers[i]
    if c then
      local ok, err = pcall(function()
        local slots = c.ItemSlotArray
        for s = 1, #slots do
          local slot = slots[s]
          local code = self:code_of(str(slot.ItemId.StaticId))
          local n = tonumber(slot.StackCount) or 0
          if code and code ~= "None" and n > 0 then
            local e = byCode[code]
            if e then e.amount = e.amount + n else
              e = { code = code, name = self:item_name(code), amount = n }
              byCode[code] = e
              out[#out + 1] = e
            end
          end
        end
      end)
      if not ok then return { ok = false, reason = "inventory read failed: " .. tostring(err) } end
    end
  end
  -- Right after a join the containers exist before the server fills them, so an empty reading of a character that
  -- has not been in the world for INVENTORY_SETTLE_MS yet is "not loaded": answering [] would make Takaro record
  -- "removed" for every item the player carries, then "added" on the next sync.
  if #out == 0 and (not rec.spawnedAt or self:now_ms() - rec.spawnedAt < M.INVENTORY_SETTLE_MS) then
    return { ok = false, reason = "inventory is not loaded" }
  end
  return { ok = true, value = out }
end

function Game:give_item(params)
  if not self:items_done() then return { ok = false, reason = "item catalogue is still being built" } end
  local e = self.catalog.byCode[params.item:lower()] -- a shop listing may hold another spelling
  if not e then
    -- Takaro may send the display name; match it exactly (case-insensitive) as a fallback.
    local want = params.item:lower()
    for _, it in ipairs(self.catalog.items) do
      if it.name:lower() == want then e = it break end
    end
  end
  if not e then return { ok = false, reason = "not_found: unknown item '" .. params.item .. "'" } end
  if params.amount > M.MAX_GIVE then return { ok = false, reason = "invalid_args: amount is above " .. M.MAX_GIVE } end
  local ps = self.online[params.gameId] and self:state_of(params.gameId)
  if not ps then return { ok = false, reason = "player is offline" } end
  -- Only into a living, loaded character: AddItem_ServerInternal on a dead player (death screen, or until the
  -- respawn completes) crashes the server inside the game (reproduced 2026-11-29). The character must be in the
  -- world, alive, and its inventory containers must exist.
  local okD, dead = pcall(function() return ps:IsPlayerDead() end)
  if not okD or dead ~= false then
    return { ok = false, reason = "game_error: player is dead; give the item after the respawn" }
  end
  local containers = self.online[params.gameId].uid and self:pawn_of(ps) and self:containers_of(ps)
  if not containers or not containers[1] then
    return { ok = false, reason = "game_error: player is still loading; try again in a few seconds" }
  end
  -- The game can answer success and add nothing (seen for a stack of armour right after a join), so the result is
  -- what the inventory shows afterwards, not the return value alone.
  local before = self:count_item(ps, e.code)
  local ok, res, why = pcall(function() return self:add_item(ps.InventoryData, e.code, params.amount) end)
  if not ok then return { ok = false, reason = "game_error: " .. tostring(res) } end
  if res == nil then return { ok = false, reason = "game_error: " .. tostring(why) } end
  -- EPalItemOperationResult: 0 = Success (0xFF = the game did not write a result)
  if res ~= 0 then
    return { ok = false, reason = "game_error: the game refused the item (result " .. tostring(res) .. ", inventory full?)" }
  end
  local after = self:count_item(ps, e.code)
  if before and after then
    local landed = after - before
    if landed <= 0 then
      return { ok = false, reason = "game_error: the game accepted the item but added nothing (inventory full?)" }
    end
    if landed < params.amount then
      return { ok = true, value = string.format("gave %d of %d x %s (inventory full)", landed, params.amount, e.name) }
    end
  end
  return { ok = true, value = string.format("gave %d x %s", params.amount, e.name) }
end

-- ---------------------------------------------------------------- moderation (REST) and bans

-- takaro-bans.json holds the only record of when a timed ban ends (banlist.txt has no expiry). A file that cannot be
-- read is copied aside and left untouched: bans, unbans and listBans answer an error until it is repaired or removed,
-- so a timed ban never silently turns permanent and Takaro never prunes its bans on an empty list.
function Game:load_bans()
  self.bans, self.bansBroken = {}, nil
  local path = self.dir .. "/" .. M.BANS_FILE
  local text = self.fs and self.fs.read(path)
  if not text then return end
  local ok, list = pcall(json.decode, text)
  local good = ok and util.is_array(list)
  local bans = {}
  if good then
    for _, b in ipairs(list) do
      if type(b) == "table" and util.opt_string(b.gameId) and util.opt_string(b.userId) then
        bans[b.gameId] = b
      else
        good = false
      end
    end
  end
  if good then
    self.bans = bans
    return
  end
  local copy = M.BANS_FILE:gsub("%.json$", "") .. ".unreadable-" .. sha256.hex(text):sub(1, 12) .. ".json"
  local saved = self.fs.read(self.dir .. "/" .. copy) == text or self.fs.write(self.dir .. "/" .. copy, text) == true
  self.bansBroken = string.format("game_error: %s cannot be read%s; repair or remove it, then restart the server",
    M.BANS_FILE, saved and (" (copy kept as " .. copy .. ")") or "")
  if self.log then self.log:error("%s", self.bansBroken) end
end

-- Writes the ban records; false when the file could not be written.
function Game:save_bans()
  if not self.fs then return true end
  local list = {}
  for _, b in pairs(self.bans) do list[#list + 1] = b end
  table.sort(list, function(a, b) return a.gameId < b.gameId end)
  local ok, text = pcall(json.encode, list)
  return ok and self.fs.write(self.dir .. "/" .. M.BANS_FILE, text) == true
end

-- Changes one ban record (nil removes it) and saves; on a failed save the old record is put back.
function Game:set_ban(gameId, record)
  local before = self.bans[gameId]
  self.bans[gameId] = record
  if self:save_bans() then return true end
  self.bans[gameId] = before
  if self.log then self.log:error("cannot write %s; ban of %s not changed", M.BANS_FILE, gameId) end
  return false
end

-- The Palworld user id of a player: online, known (stored) or from a ban record; Steam ids are recognisable alone.
function Game:user_id_of(gameId, known)
  local rec = self.online[gameId]
  if rec and rec.userId then return rec.userId end
  local b = self.bans[gameId]
  if b and b.userId then return b.userId end
  local k = known and known:get(gameId)
  local u = k and players.user_id(k)
  if u then return u end
  if players.is_steam64(gameId) then return "steam_" .. gameId end
  return nil
end

function Game:kick_player(params, done)
  local userId = self:user_id_of(params.gameId, self.known)
  if not self.online[params.gameId] or not userId then
    return { ok = false, reason = "player is offline" }
  end
  self.rest:post("/v1/api/kick", { userid = userId, message = params.reason }, function(ok, why)
    if ok then done({ ok = true }) else done({ ok = false, reason = "game_error: " .. tostring(why) }) end
  end)
end

function Game:ban_player(params, done)
  if self.bansBroken then return { ok = false, reason = self.bansBroken } end
  local userId = self:user_id_of(params.gameId, self.known)
  if not userId then return { ok = false, reason = "not_found: no Palworld user id known for " .. params.gameId } end
  -- The record is saved before the game bans, so a timed ban never exists without its expiry.
  local before, rec = self.bans[params.gameId], self.online[params.gameId]
  if not self:set_ban(params.gameId, { gameId = params.gameId, userId = userId, reason = params.reason,
    expiresAt = params.expiresAt, name = (rec and rec.player.name) or params.name }) then
    return { ok = false, reason = "game_error: cannot write " .. M.BANS_FILE .. "; nobody was banned" }
  end
  self.rest:post("/v1/api/ban", { userid = userId, message = params.reason }, function(ok, why)
    if not ok then
      self:set_ban(params.gameId, before)
      return done({ ok = false, reason = "game_error: " .. tostring(why) })
    end
    done({ ok = true })
  end)
end

function Game:unban_player(params, done)
  if self.bansBroken then return { ok = false, reason = self.bansBroken } end
  local userId = self:user_id_of(params.gameId, self.known)
  if not userId then return { ok = false, reason = "not_found: no Palworld user id known for " .. params.gameId } end
  local before = self.bans[params.gameId]
  if before and not self:set_ban(params.gameId, nil) then
    return { ok = false, reason = "game_error: cannot write " .. M.BANS_FILE .. "; the ban stays" }
  end
  self.rest:post("/v1/api/unban", { userid = userId }, function(ok, why)
    if not ok then
      if before then self:set_ban(params.gameId, before) end
      return done({ ok = false, reason = "game_error: " .. tostring(why) })
    end
    done({ ok = true })
  end)
end

-- The game's own ban list (banlist.txt, one ban per line) plus the reasons and expiries this connector keeps.
function Game:list_bans()
  if self.bansBroken then return { ok = false, reason = self.bansBroken } end
  local out, seen = {}, {}
  for id, b in pairs(self.bans) do
    seen[b.userId] = true
    out[#out + 1] = { player = { userId = b.userId, name = b.name or id }, reason = b.reason, expiresAt = b.expiresAt }
  end
  local text = self:read_file(M.BANLIST_FILE)
  -- banlist.txt lines are "<user id>,<PlayerUId hex>" (Palworld 1.0.5); older files carry the user id alone.
  for line in tostring(text or ""):gmatch("[^\r\n]+") do
    local u = util.trim((line:match("^([^,]*)")))
    if u ~= "" and not seen[u] and players.parse_user_id(u) then
      seen[u] = true
      out[#out + 1] = { player = { userId = u } }
    end
  end
  return { ok = true, value = out }
end

M.iso_to_epoch = util.iso_to_epoch

-- Timed bans: the game's ban list has no expiry, so the connector lifts expired bans itself (also ones that expired
-- while the server was down).
function Game:expire_bans(nowEpoch)
  if self.bansBroken then return end
  for id, b in pairs(self.bans) do
    local at = b.expiresAt and M.iso_to_epoch(b.expiresAt)
    if at and at <= nowEpoch and not b.unbanning then
      b.unbanning = true
      self.rest:post("/v1/api/unban", { userid = b.userId }, function(ok, why)
        b.unbanning = nil
        if ok then
          if self.bans[id] == b then self:set_ban(id, nil) end
          if self.log then self.log:info("ban of %s expired; lifted", id) end
        elseif self.log then
          self.log:warn("could not lift the expired ban of %s: %s", id, tostring(why))
        end
      end)
    end
  end
end

function Game:check_ban_on_join(_id) end -- the game itself refuses players on its ban list

-- ---------------------------------------------------------------- console / shutdown

function Game:execute_command(params, done)
  local cmd = util.trim(params.command)
  local verb, rest_ = cmd:match("^(%S+)%s*(.-)$")
  verb = (verb or ""):lower()
  if verb == "announce" then
    if rest_ == "" then return { ok = false, reason = "invalid_args: announce <message>" } end
    local gs = self:game_state()
    if not gs then return { ok = false, reason = "world is not loaded" } end
    local ok, err = pcall(function() gs:BroadcastServerNotice(rest_) end)
    if not ok then return { ok = false, reason = "game_error: " .. tostring(err) } end
    return { ok = true, value = "announced: " .. rest_ }
  elseif verb == "broadcast" then
    if rest_ == "" then return { ok = false, reason = "invalid_args: broadcast <message>" } end
    local ok, why = self:system_chat(rest_)
    if not ok then return { ok = false, reason = why } end
    return { ok = true, value = "sent: " .. rest_ }
  elseif verb == "players" then
    return self:with_players(done, function()
      local lines = {}
      for _, p in ipairs(self:online_list()) do lines[#lines + 1] = p.name .. " (" .. (p.platformId or p.gameId) .. ")" end
      return { ok = true, value = #lines == 0 and "no players online" or table.concat(lines, "\n") }
    end)
  elseif verb == "info" or verb == "metrics" or verb == "settings" then
    self.rest:get("/v1/api/" .. verb, function(ok, value)
      if not ok then return done({ ok = false, reason = "game_error: " .. tostring(value) }) end
      local text = type(value) == "table" and json.encode(value) or tostring(value)
      if verb == "settings" then text = text:gsub('"AdminPassword":"[^"]*"', '"AdminPassword":"***"')
        :gsub('"ServerPassword":"[^"]*"', '"ServerPassword":"***"') end
      done({ ok = true, value = text })
    end)
    return nil
  elseif verb == "save" then
    self.rest:post("/v1/api/save", nil, function(ok, why)
      if ok then done({ ok = true, value = "world saved" }) else done({ ok = false, reason = "game_error: " .. tostring(why) }) end
    end)
    return nil
  end
  return { ok = false, reason = "unsupported: '" .. verb .. "' is not a connector command (announce, broadcast, players, "
    .. "info, metrics, settings, save)" }
end

function Game:shutdown(_params, done)
  self.rest:post("/v1/api/save", nil, function()
    self.rest:post("/v1/api/shutdown", { waittime = M.SHUTDOWN_WAIT_S, message = "Server shutting down" }, function(ok, why)
      if not ok then return done({ ok = false, reason = "game_error: " .. tostring(why) }) end
      -- The connector stops with the server, so the leaves are sent now, inside the shutdown wait.
      self.stoppingUntil = self:now_ms() + M.SHUTDOWN_IGNORE_MS
      for id, rec in pairs(self.online) do
        if rec.announced and self.events then self.events:player_disconnected(rec.player) end
        self.online[id] = nil
        if rec.uid then self.byUid[rec.uid] = nil end
      end
      self:save_online()
      done({ ok = true })
    end)
  end)
end

function Game:game_version()
  if self.versionAsked then return { ok = self.gameVersion ~= nil, value = self.gameVersion } end
  self.versionAsked = true
  self.rest:get("/v1/api/info", function(ok, value)
    if ok and type(value) == "table" then self.gameVersion = util.opt_string(value.version) else self.versionAsked = false end
  end)
  return { ok = false }
end

-- ---------------------------------------------------------------- progression

function Game:get_player_progression(params)
  local rec = self.online[params.gameId]
  if not rec then return { ok = false, reason = "player is offline" } end
  if not rec.uid or not rec.spawnedAt or self:now_ms() - rec.spawnedAt < M.LEVEL_SETTLE_MS then
    return { ok = true, value = {} } -- no reading yet: Takaro keeps the stored level
  end
  -- The live level from the character; the REST reading only when the character cannot be read.
  local level
  local ps = self:state_of(params.gameId)
  local pawn = ps and self:pawn_of(ps)
  if pawn then
    local ok, v = pcall(function() return pawn.CharacterParameterComponent:GetLevel() end)
    if ok then level = tonumber(v) end
  end
  level = level or rec.level
  if not level or level < 1 then return { ok = true, value = {} } end
  return { ok = true, value = { { key = "character", name = "Level", level = math.floor(level) } } }
end

-- ---------------------------------------------------------------- events

function Game:player_of_state(ps)
  local id = self:game_id_of_state(ps)
  return id and self.online[id] and self.online[id].player or nil
end

-- Chat lines that carry a secret: Palworld's admin login is "/AdminPassword <password>" typed in chat, and the hook
-- sees every line a client sends. Such a line is never forwarded (Takaro would store it and chatBridge would post it
-- to Discord) and never logged.
function M.secret_chat(text)
  local first = (util.trim(tostring(text or "")):match("^(%S+)") or ""):lower()
  return first == "/adminpassword"
end

function Game:on_chat(ctx, message, category)
  local ok, err = pcall(function()
    local pc = ctx:get()
    local ps = pc.PlayerState
    local text = str(message:get())
    local cat = tonumber(category:get()) or 1
    if not text or util.trim(text) == "" then return end
    if M.secret_chat(text) then return end
    local p = self:player_of_state(ps)
    if not p then
      -- A player whose REST id is not known yet (just joined): read the list, then report.
      local uid = M.guid_hex(ps.PlayerUId)
      self:poll_players(function()
        local id = uid and self.byUid[uid]
        local rec = id and self.online[id]
        if rec and self.events then self.events:chat_message({ player = rec.player, msg = text,
          channel = M.CHAT_TO_TAKARO[cat] or "global" }) end
      end)
      return
    end
    self.stats.chat = self.stats.chat + 1
    if self.events then self.events:chat_message({ player = p, msg = text, channel = M.CHAT_TO_TAKARO[cat] or "global" }) end
  end)
  if not ok and self.log then self.log:error("chat hook: %s", tostring(err)) end
end

-- The player behind an actor: a PalPlayerCharacter's controller's PlayerState.
function Game:player_of_actor(actor)
  if not valid(actor) then return nil end
  local ok, ps = pcall(function()
    local c = actor:GetController()
    return valid(c) and c.PlayerState or nil
  end)
  if ok and valid(ps) then return self:player_of_state(ps), ps end
  return nil
end

-- The PlayerUId of a player character: from its controller, or from its own PlayerState when the controller is gone.
function Game:uid_of_actor(actor)
  if not valid(actor) then return nil end
  local _, ps = self:player_of_actor(actor)
  if not ps then
    local ok, own = pcall(function() return actor.PlayerState end)
    if ok and valid(own) then ps = own end
  end
  local uid = ps and M.guid_hex(ps.PlayerUId) or nil
  return uid and not uid:match("^0+$") and uid or nil
end

function Game:player_of_uid(uid)
  local rec = self.online[uid and self.byUid[uid] or ""]
  return rec and rec.player or nil
end

-- The REST list may not name the player yet (just joined), so a death waits in pendingDeaths, with the place it
-- happened at and its attacker, until a reading does. Giving up is logged.
function Game:on_death(ctx, info)
  local ok, err = pcall(function()
    local victim = ctx:get()
    local uid = self:uid_of_actor(victim)
    if not uid then
      if self.log then self.log:warn("death hook: a character without a player state died; not reported") end
      return
    end
    local d = info:get()
    local okA, a = pcall(function() return d.LastAttacker end)
    local attackerUid = okA and self:uid_of_actor(a) or nil
    if attackerUid == uid then attackerUid = nil end
    local death = { uid = uid, position = self:actor_location(victim), attackerUid = attackerUid,
      attacker = self:player_of_uid(attackerUid), at = self:now_ms() }
    if self:report_death(death) then return end
    self.pendingDeaths[#self.pendingDeaths + 1] = death
    self.nextPoll = math.min(self.nextPoll, death.at + M.PENDING_POLL_MS)
    self:poll_players()
  end)
  if not ok and self.log then self.log:error("death hook: %s", tostring(err)) end
end

-- Sends the death if its player is known. An attacker who is not known yet is waited for a short while only.
function Game:report_death(death)
  death.attacker = death.attacker or self:player_of_uid(death.attackerUid)
  death.player = death.player or self:player_of_uid(death.uid)
  if not death.player then return false end
  if death.attackerUid and not death.attacker and self:now_ms() - death.at < M.ATTACKER_WAIT_MS then return false end
  self.stats.deaths = self.stats.deaths + 1
  if self.events then
    self.events:player_death({ player = death.player, position = death.position, attacker = death.attacker })
  end
  return true
end

-- After every REST reading, also a failed one.
function Game:report_deaths()
  local waiting = self.pendingDeaths
  self.pendingDeaths = {}
  for _, death in ipairs(waiting) do
    if not self:report_death(death) then
      if self:now_ms() - death.at < M.DEATH_WAIT_MS then
        self.pendingDeaths[#self.pendingDeaths + 1] = death
      elseif self.log then
        self.log:warn("death hook: player %s never appeared in the player list; death not reported", death.uid)
      end
    end
  end
end

-- The species code of a Pal or NPC character (its DT_PalMonsterParameter row, e.g. "PinkCat", "BOSS_PinkCat").
function Game:character_id(actor)
  local ok, id = pcall(function() return str(actor.CharacterParameterComponent.IndividualParameter.SaveParameter.CharacterID) end)
  if ok and id and id ~= "None" then return id end
  return nil
end

function Game:entity_name(code)
  if not code then return nil end
  local byCode = self.catalog and self.catalog.entityByCode
  local e = byCode and byCode[code:lower()] or self:entity_entry(code)
  return e and e.name or M.humanize(code)
end

-- The item in a player character's hands, by name; bare hands are "Fists".
function Game:weapon_of(actor)
  local ok, code = pcall(function()
    local w = actor.ShooterComponent.HasWeapon
    if not valid(w) then return nil end
    return str(w:GetItemId().StaticId)
  end)
  if ok and code and code ~= "None" then return self:item_name(code) end
  return M.BARE_HANDS
end

-- The player credited with a kill and the weapon: a player's character (the item in hand), or a partner Pal
-- (credited to its trainer, the weapon is the Pal's name).
function Game:killer_of(attacker)
  if not valid(attacker) then return nil end
  local p = self:player_of_actor(attacker)
  if p then return p, self:weapon_of(attacker) end
  local U = self:static(M.UE.PalUtility)
  local ok, pc = pcall(function() return U:GetTrainerPlayerController_ForServer(attacker) end)
  if ok and valid(pc) then
    local okS, ps = pcall(function() return pc.PlayerState end)
    local owner = okS and valid(ps) and self:player_of_state(ps) or nil
    if owner then return owner, self:entity_name(self:character_id(attacker)) or "Pal" end
  end
  return nil
end

function Game:on_enemy_death(enemy, attacker)
  local ok, err = pcall(function()
    local e, a = enemy:get(), attacker:get()
    if not valid(e) then return end
    local p, weapon = self:killer_of(a)
    if not p then return end
    local entity = self:entity_name(self:character_id(e))
    if not entity then return end
    self.stats.kills = self.stats.kills + 1
    if self.events then self.events:entity_killed({ player = p, entity = entity, weapon = weapon }) end
  end)
  if not ok and self.log then self.log:error("kill hook: %s", tostring(err)) end
end

function Game:start_events(events)
  self.events = events
  local R = self.env.RegisterHook
  if type(R) ~= "function" then return { ok = false, reason = "RegisterHook is missing" } end
  local installed, failed = {}, {}
  local function hook(path, fn)
    local ok, err = pcall(R, path, fn)
    if ok then installed[#installed + 1] = path else failed[#failed + 1] = path .. " (" .. tostring(err) .. ")" end
  end
  hook(M.UE.ChatHook, function(ctx, message, category) self:on_chat(ctx, message, category) end)
  hook(M.UE.DeathHook, function(ctx, info) self:on_death(ctx, info) end)
  hook(M.UE.KillHook, function(_ctx, enemy, attacker) self:on_enemy_death(enemy, attacker) end)
  if self.log then
    self.log:info("hooks installed: %d%s", #installed, #failed > 0 and ("; FAILED: " .. table.concat(failed, ", ")) or "")
  end
  if #failed > 0 then return { ok = false, reason = table.concat(failed, ", ") } end
  return { ok = true }
end

-- ---------------------------------------------------------------- tick

function Game:tick(now)
  local t0 = self:now_us()
  self.rest:tick()
  if self:world_loaded() then
    if now >= self.nextPresence then
      self.nextPresence = now + M.PRESENCE_MS
      local sig = self:presence_signature()
      if sig ~= self.presence then
        self.presence = sig
        self.nextPoll = 0
      end
    end
    if now >= self.nextPoll then
      self.nextPoll = now + (self:any_pending() and M.PENDING_POLL_MS or M.REST_POLL_MS)
      self:poll_players()
    end
    if not self.catalog then self:catalog_start() end
    if self.catalog and self.catalog.state == "building" then self:catalog_step(M.CATALOG_BUDGET_US) end
    if not self.nextCodesSave or now >= self.nextCodesSave then
      self.nextCodesSave = now + M.CODES_SAVE_MS
      self:save_codes()
    end
    if not self.nextBanCheck or now >= self.nextBanCheck then
      self.nextBanCheck = now + M.BAN_CHECK_EVERY_MS
      self:expire_bans(os.time())
    end
  end
  local us = self:now_us() - t0
  self.stats.ticks = self.stats.ticks + 1
  self.stats.gameThreadUs = self.stats.gameThreadUs + us
  if us > self.stats.maxTickUs then self.stats.maxTickUs = us end
end

function Game:perf_summary()
  local s = self.stats
  local avg = s.ticks > 0 and s.gameThreadUs / s.ticks or 0
  local line = string.format("ticks=%d avgTickUs=%.0f maxTickUs=%d online=%d chat=%d deaths=%d kills=%d rest ok=%d failed=%d%s",
    s.ticks, avg, s.maxTickUs, #self:online_list(), s.chat, s.deaths, s.kills, self.rest.stats.ok, self.rest.stats.failed,
    self.restError and (" restError=" .. self.restError) or "")
  s.ticks, s.gameThreadUs, s.maxTickUs = 0, 0, 0
  return line
end

M.ACTION_FUNCTIONS = {
  "reachability", "list_players", "get_player", "get_player_location", "get_player_inventory", "get_player_progression",
  "list_items", "list_entities", "list_locations", "list_bans", "execute_command", "send_message", "give_item",
  "teleport_player", "kick_player", "ban_player", "unban_player", "shutdown",
}

M.Game = Game

return M
