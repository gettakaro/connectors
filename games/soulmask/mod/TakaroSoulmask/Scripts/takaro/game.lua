-- Soulmask game adapter. Every call into the engine goes through the UE4SS globals in `env`, so tests run this
-- file against a fake engine. Runs on the game thread only (see main.lua); every engine read is wrapped in pcall.
--
-- Surfaces (dedicated server, UE4SS reflection of /Script/WS). Only native UFunctions are hooked: a RegisterHook on
-- a Blueprint function needs UE4SS's script-VM hooks, which crash this engine build (see native/ue4ss).
--   players        HPlayerState of every player controller; the account (SteamID64) from
--                  HBlueprintUtils:GetAccountFromPlayerState, the name from PlayerState.PlayerName
--   chat           RegisterHook on the HPlayerController chat server RPCs (world, nearby, guild, tribe)
--   messages       HBlueprintUtils:SendChatToXiTong (everyone) / SendChatToXiTongToPlayer (one player), system channel
--   deaths         the death flag (HCharacterBase.SiWang) of each online player's character, polled; the attacker
--                  from the last OnHandleDamageOnServer on that character (native ProcessEvent watch)
--   kills          HCharacterBase:K2_OnBeforeOutOfHealthOnServer(DamageInstigator, DamageCauser, ...) on a
--                  creature, through the native ProcessEvent watch (takaro_watch_event / takaro_take_events)
--   location       pawn K2_GetActorLocation; teleport = the server console's GotoPostion(account, x, y, z)
--   inventory      the character's bag, equipment and shortcut bar (GetBagComponet; GetAllDaoJu: class, Amount)
--   give           the server console's CreateItemForPlayer(account, item class path, amount, quality)
--   catalogue      Blueprint classes derived from HDaoJuBase (items) and HCharacterBase (creatures, NPCs);
--                  names are their default objects' Name / MoRenMingZi texts
--   moderation     ban = the game's blocked-account list (console Update_ServerPermissionList 1 1/0 <account>);
--                  kick = the same list for a moment: the server drops a blocked player at once
--   save/shutdown  the server console's SaveWorld / SaveAndExit
-- The server console object is the game mode's ServerRCON (a ServerSupervise); its functions are called directly,
-- not through the RCON or echo port, so neither has to be enabled.
local json = require("takaro.json")
local util = require("takaro.util")
local players = require("takaro.players")

local M = {}

M.UE = {
  GameMode = "HGameModeBase",
  GameState = "HGameState",
  PlayerState = "HPlayerState",
  Console = "ServerSupervise",
  Utils = "/Script/WS.Default__HBlueprintUtils",
  ItemBase = "/Script/WS.HDaoJuBase",
  CharacterBase = "/Script/WS.HCharacterBase",
  -- Called through ProcessEvent on a creature that runs out of health (its Blueprint overrides it); seen by the
  -- native ProcessEvent watch, since Lua cannot hook a Blueprint event here (UE4SS's script-VM hooks are off).
  OutOfHealthEvent = "/Script/WS.HCharacterBase:K2_OnBeforeOutOfHealthOnServer",
  -- Called through ProcessEvent for each hit on a character whose Blueprint overrides it (players do); watched for
  -- player characters only, to name the attacker of a player's death.
  DamageEvent = "/Script/WS.HCharacterBase:OnHandleDamageOnServer",
  PlayerStateClass = "/Script/WS.HPlayerState",
}

-- The chat server RPCs a client calls, and the Takaro channel each maps to.
M.CHAT_HOOKS = {
  { fn = "/Script/WS.HPlayerController:SendWorldChatMessage", channel = "global" },
  { fn = "/Script/WS.HPlayerController:SendFuJinChatMessage", channel = "global" },   -- nearby
  { fn = "/Script/WS.HPlayerController:SendGongHuiChatMessage", channel = "team" },  -- guild
  { fn = "/Script/WS.HPlayerController:SendZuRenChatMessage", channel = "team" },    -- tribe members
}

-- EServerPermission
M.LIST_BLOCKED_ACCOUNTS = 1

M.PRESENCE_MS = 1000           -- player set check (join/leave detection)
M.ANNOUNCE_GRACE_MS = 30000    -- a joining player is announced once spawned, or after this long
M.LEVEL_SETTLE_MS = 10000      -- the level is reported once the character has been in the world this long
M.CATALOG_BUDGET_US = 3000     -- game-thread time per tick for building the catalogues
M.BAN_CHECK_EVERY_MS = 10000
M.KICK_CHECK_MS = 5000         -- a kick that has not removed the player after this long failed
M.CONSOLE_ANSWER_MS = 7500     -- Takaro waits 10 s: a delivered console command (save) unanswered by then is reported as started
M.MAX_GIVE = 9999
M.DEFAULT_QUALITY = 1          -- EDaoJuPinZhi: 1 = the plain (white) quality the game crafts by default
M.MAX_QUALITY = 6
M.SHUTDOWN_WAIT_S = 5
M.BARE_HANDS = "Fists"
M.BANS_FILE = "takaro-bans.json"

local Game = {}
Game.__index = Game

local function valid(o)
  if o == nil then return false end
  local ok, v = pcall(function() return o:IsValid() end)
  return ok and v == true
end
M.valid = valid

-- An element of a UE4SS array as the object itself (UE4SS hands out wrappers with :get()).
local function deref(e)
  if e == nil then return nil end
  local ok, v = pcall(function() return e:get() end)
  if ok and v ~= nil then return v end
  return e
end
M.deref = deref

-- The elements of a Lua table or a UE4SS TArray, dereferenced.
local function items_of(arr)
  local out = {}
  if arr == nil then return out end
  if type(arr) == "table" and rawget(arr, "ForEach") == nil and getmetatable(arr) == nil then
    for _, v in ipairs(arr) do out[#out + 1] = deref(v) end
    return out
  end
  local ok = pcall(function() arr:ForEach(function(_, e) out[#out + 1] = deref(e) end) end)
  if not ok then
    out = {}
    pcall(function() for i = 1, #arr do out[#out + 1] = deref(arr[i]) end end)
  end
  return out
end
M.items_of = items_of

local function str(v)
  if v == nil then return nil end
  if type(v) == "string" then return v end
  local ok, s = pcall(function() return v:ToString() end)
  if ok and type(s) == "string" then return s end
  return nil
end
M.str = str

-- "/Game/X/DaoJu_Item_Crystal.DaoJu_Item_Crystal_C" or "BlueprintGeneratedClass /Game/..." -> "DaoJu_Item_Crystal"
function M.class_code(path)
  path = tostring(path or "")
  local short = path:match("%.([%w_]+)$") or path:match("([%w_]+)$") or path
  return (short:gsub("_C$", ""))
end

-- "BlueprintGeneratedClass /Game/A/B.B_C" -> "/Game/A/B.B_C"
function M.class_path(fullName)
  return (tostring(fullName or ""):gsub("^%S+%s+", ""))
end

-- Text the game uses for unnamed or placeholder entries is not a name.
function M.real_text(text)
  if type(text) ~= "string" then return false end
  local t = util.trim(text)
  if t == "" or not t:find("%a") then return false end
  if t:find("^%?+$") or t:lower() == "none" then return false end
  return true
end

-- opts: mod_dir, config (TakaroConfig), fs ({ read, write })
function M.new(env, log, opts)
  opts = opts or {}
  local g = setmetatable({}, Game)
  g.env, g.log = env or {}, log
  g.dir = opts.mod_dir or "."
  g.cfg = opts.config or {}
  g.fs = opts.fs
  g.online = {}        -- gameId -> { player, account, firstSeen, spawnedAt, announced }
  g.lastPos = {}       -- gameId -> { x, y, z }
  g.lastHit = {}       -- gameId -> the last hit on that player's character { instigator, causer, at }
  g.recentKills = {}   -- creature address -> when its kill was reported
  g.nextPresence = 0
  g.seeded = false
  g.catalog = nil
  g.kicks = {}         -- gameId -> { deadline, done } of a pending kick
  g.consoleJobs = {}   -- id -> { deadline, done } of a command running on the echo console
  g.unknownAccounts = {}
  g.stats = { gameThreadUs = 0, ticks = 0, maxTickUs = 0, chat = 0, deaths = 0, kills = 0 }
  g:load_bans()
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

function Game:text(s)
  if self.env.FText then
    local ok, t = pcall(self.env.FText, s)
    if ok and t ~= nil then return t end
  end
  return s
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

function Game:game_mode()
  if valid(self.gm) then return self.gm end
  local ok, gm = pcall(self.env.FindFirstOf, M.UE.GameMode)
  if ok and valid(gm) then self.gm = gm return gm end
  return nil
end

function Game:game_state()
  if valid(self.gs) then return self.gs end
  local ok, gs = pcall(self.env.FindFirstOf, M.UE.GameState)
  if ok and valid(gs) then self.gs = gs return gs end
  return nil
end

-- The PlayerStates of the running game: the game state's PlayerArray (cheap), or a full object search when that
-- cannot be read.
function Game:player_states()
  local gs = self:game_state()
  if gs then
    local ok, arr = pcall(function() return gs.PlayerArray end)
    if ok and arr ~= nil then
      local list = items_of(arr)
      local okN, n = pcall(function() return #arr end)
      if #list > 0 or (okN and n == 0) then return list end
    end
  end
  local ok, list = pcall(self.env.FindAllOf, M.UE.PlayerState)
  if ok then return items_of(list) end
  return {}
end

function Game:world_loaded()
  return self:game_mode() ~= nil
end

-- The game mode's server console object (ServerRCON).
function Game:console()
  if valid(self.rcon) then return self.rcon end
  if not self:game_mode() then return nil end
  local ok, list = pcall(self.env.FindAllOf, M.UE.Console)
  if not ok or type(list) ~= "table" then return nil end
  for _, o in ipairs(list) do
    if valid(o) then
      local okN, name = pcall(function() return o:GetFullName() end)
      -- the instance under the running level's game mode, not a class default object
      if okN and type(name) == "string" and not name:find("Default__", 1, true) and name:find("PersistentLevel", 1, true) then
        self.rcon = o
        return o
      end
    end
  end
  return nil
end

function Game:utils() return self:static(M.UE.Utils) end

function Game:actor_location(actor)
  local ok, v = pcall(function()
    local l = actor:K2_GetActorLocation()
    return { x = l.X, y = l.Y, z = l.Z }
  end)
  if ok and type(v) == "table" and type(v.x) == "number" then return v end
  return nil
end

function Game:controller_of(ps)
  local ok, pc = pcall(function() return ps:GetOwner() end)
  if ok and valid(pc) then return pc end
  return nil
end

function Game:pawn_of(ps)
  local pc = valid(ps) and self:controller_of(ps)
  if not pc then return nil end
  local ok, pawn = pcall(function() return pc.Pawn end)
  if ok and valid(pawn) then return pawn end
  return nil
end

-- The account string of a PlayerState (a SteamID64 on Steam), or nil.
function Game:account_of(ps)
  local U = self:utils()
  if not U or not valid(ps) then return nil end
  local ok, acc = pcall(function() return str(U:GetAccountFromPlayerState(ps)) end)
  if ok and type(acc) == "string" then
    acc = util.trim(acc)
    if acc ~= "" then return acc end
  end
  return nil
end

-- The IGamePlayer of a game account: a SteamID64 (Steam copy of the game) or a 32-hex EOS product user id (Epic).
function M.player_of_account(account, name, ping)
  local userId
  if players.is_steam64(account) then userId = "steam_" .. account
  elseif account:match("^%x+$") and #account == 32 then userId = "eos_" .. account:lower()
  else return nil end
  return players.to_player({ userId = userId, name = name, ping = ping })
end

-- Every connected player: { [gameId] = { ps, pc, account, player } }.
function Game:scan_players()
  local out = {}
  for _, ps in ipairs(self:player_states()) do
    local pc = valid(ps) and self:controller_of(ps)
    local account = pc and self:account_of(ps)
    if account then
      local okN, name = pcall(function() return str(ps.PlayerName) end)
      local okP, ping = pcall(function() return tonumber(ps.Ping) end)
      local p = M.player_of_account(account, okN and name or nil, okP and ping and ping * 4 or nil)
      if p then
        out[p.gameId] = { ps = ps, pc = pc, account = account, player = p }
      elseif not self.unknownAccounts[account] then
        self.unknownAccounts[account] = true
        if self.log then self.log:warn("player account %q is neither a SteamID64 nor an EOS id; not tracked", account) end
      end
    end
  end
  return out
end

function Game:entry(gameId)
  if not self.online[gameId] then return nil end
  return self:scan_players()[gameId]
end

-- ---------------------------------------------------------------- players

-- A character's death flag (HCharacterBase.SiWang).
local function dead_flag(pawn)
  local ok, v = pcall(function() return pawn.SiWang end)
  if ok and type(v) == "boolean" then return v end
  local okF, f = pcall(function() return pawn:IsSiWang() end)
  return okF and f == true
end

-- Reconciles the online list with the engine: one player-connected per join (once the character exists, so the
-- name is the character name), one player-disconnected per leave.
function Game:update_presence()
  local now = self:now_ms()
  local seen = self:scan_players()
  for id, e in pairs(seen) do
    local rec = self.online[id]
    if not rec then
      rec = { firstSeen = now, announced = not self.seeded }
      self.online[id] = rec
    end
    rec.player, rec.account = e.player, e.account
    local pawn = self:pawn_of(e.ps)
    if pawn ~= rec.pawn then
      -- The character changed: report a death of the old one the poll has not seen yet.
      if rec.dead == false and valid(rec.pawn) and dead_flag(rec.pawn) then self:player_died(rec, rec.pawn, now) end
      rec.dead = nil
    end
    rec.pawn = pawn
    if pawn and not rec.spawnedAt then rec.spawnedAt = now end
    if pawn then
      local pos = self:actor_location(pawn)
      if pos then self.lastPos[id] = pos end
    end
    if not rec.announced and (pawn or now - rec.firstSeen >= M.ANNOUNCE_GRACE_MS) then
      rec.announced = true
      if self.events then self.events:player_connected(e.player) end
    end
  end
  for id, rec in pairs(self.online) do
    if not seen[id] then
      self.online[id] = nil
      if rec.announced and self.seeded and self.events then self.events:player_disconnected(rec.player) end
    end
  end
  self.seeded = true
end

function Game:online_list()
  local out = {}
  for _, rec in pairs(self.online) do
    if rec.announced then out[#out + 1] = util.shallow_copy(rec.player) end
  end
  table.sort(out, function(a, b) return a.gameId < b.gameId end)
  return out
end

function Game:reachability()
  if not self:world_loaded() then return { ok = true, value = { connectable = false, reason = "world is not loaded yet" } } end
  if not self:console() then
    return { ok = true, value = { connectable = false, reason = "the server console object was not found" } }
  end
  return { ok = true, value = { connectable = true } }
end

function Game:list_players()
  self:update_presence()
  return { ok = true, value = self:online_list() }
end

function Game:get_player(params)
  self:update_presence()
  local rec = self.online[params.gameId]
  if rec and rec.announced then return { ok = true, value = util.shallow_copy(rec.player) } end
  return { ok = false, reason = "player is offline" }
end

-- ---------------------------------------------------------------- location / teleport

function Game:get_player_location(params)
  local id = params.gameId
  local e = self:entry(id)
  local pawn = e and self:pawn_of(e.ps)
  local pos = pawn and self:actor_location(pawn)
  if pos then
    self.lastPos[id] = pos
    return { ok = true, value = pos }
  end
  -- Takaro reads the position right after a join or leave: answer the last one seen.
  if self.lastPos[id] then return { ok = true, value = util.shallow_copy(self.lastPos[id]) } end
  return { ok = false, reason = "player is offline" }
end

function Game:teleport_player(params)
  local e = self:entry(params.gameId)
  if not e then return { ok = false, reason = "player is offline" } end
  if not self:pawn_of(e.ps) then return { ok = false, reason = "player has no character in the world (loading or dead)" } end
  local C = self:console()
  if not C then return { ok = false, reason = "game_error: the server console object was not found" } end
  local ok, err = pcall(function() C:GotoPostion(e.account, params.x, params.y, params.z) end)
  if not ok then return { ok = false, reason = "game_error: teleport failed: " .. tostring(err) } end
  self.lastPos[params.gameId] = { x = params.x, y = params.y, z = params.z }
  return { ok = true }
end

-- ---------------------------------------------------------------- messages

function Game:system_chat(text, senderName, recipientGameId)
  local U, gm = self:utils(), self:game_mode()
  if not U or not gm then return false, "world is not loaded" end
  local name = self:text(senderName or "")
  local ok, res
  if recipientGameId then
    local e = self:entry(recipientGameId)
    if not e then return false, "player is offline" end
    ok, res = pcall(function() return U:SendChatToXiTongToPlayer(e.pc, name, self:text(text)) end)
  else
    ok, res = pcall(function() return U:SendChatToXiTong(gm, name, self:text(text)) end)
  end
  if not ok then return false, "game_error: " .. tostring(res) end
  if res == false then return false, "game_error: the game refused the message" end
  return true
end

function Game:send_message(params)
  local ok, why = self:system_chat(params.message, params.senderName, params.recipientGameId)
  if not ok then return { ok = false, reason = why } end
  return { ok = true }
end

-- ---------------------------------------------------------------- catalogues

M.CATALOG_RETRY_MS = 5000
M.RF_CLASS_DEFAULT_OBJECT = 0x10

-- The default objects of every class derived from base (one native object search).
function Game:default_objects_of(base, shortName)
  local F = self.env.FindObjects
  if type(F) ~= "function" then return nil, "FindObjects is missing" end
  -- FindObjects(NumObjectsToFind, Class, ObjectShortName, RequiredFlags, BannedFlags, bExactClass)
  local ok, found = pcall(F, 0, base, nil, M.RF_CLASS_DEFAULT_OBJECT, 0, false)
  if not ok or found == nil then ok, found = pcall(F, 0, shortName, nil, M.RF_CLASS_DEFAULT_OBJECT, 0, false) end
  if not ok then return nil, tostring(found) end
  return items_of(found)
end

function Game:catalog_start(now)
  if self.nextCatalogTry and now and now < self.nextCatalogTry then return false end
  self.nextCatalogTry = (now or 0) + M.CATALOG_RETRY_MS
  local item, char = self:static(M.UE.ItemBase), self:static(M.UE.CharacterBase)
  local t0 = self:now_us()
  local why
  local entries = {}
  if not item then why = M.UE.ItemBase .. " not found"
  elseif not char then why = M.UE.CharacterBase .. " not found"
  else
    local items, e1 = self:default_objects_of(item, "HDaoJuBase")
    local chars, e2 = self:default_objects_of(char, "HCharacterBase")
    if not items or #items == 0 then why = "no item classes found" .. (e1 and (": " .. e1) or "")
    else
      for _, cdo in ipairs(items) do entries[#entries + 1] = { kind = "item", cdo = cdo } end
      for _, cdo in ipairs(chars or {}) do entries[#entries + 1] = { kind = "entity", cdo = cdo } end
      if not chars and self.log then self.log:warn("no creature classes found: %s", tostring(e2)) end
    end
  end
  if why then
    if self.log and why ~= self.catalogWhy then self.log:warn("catalogue not started: %s; retrying", why) end
    self.catalogWhy = why
    return false
  end
  self.catalog = { state = "building", classes = entries, i = 1, items = {}, byCode = {}, entities = {},
    entityByCode = {}, skipped = 0, startedAt = self:now_ms() }
  if self.log then
    self.log:info("catalogue: %d classes to read (search took %d ms)", #entries, (self:now_us() - t0) // 1000)
  end
  return true
end

-- One default object: a Blueprint item class with a player-facing name, or a named creature class.
function Game:catalog_class(entry)
  local c = self.catalog
  local cdo = entry.cdo
  local okN, full = pcall(function() return cdo:GetClass():GetFullName() end)
  if not okN or type(full) ~= "string" or not full:find("^BlueprintGeneratedClass ")
    or full:find("SKEL_", 1, true) or full:find("REINST_", 1, true) then return end
  local path = M.class_path(full)
  local code = M.class_code(path)
  if entry.kind == "item" then
    if c.byCode[code] then return end
    local ok, name, test = pcall(function() return str(cdo.Name), cdo.IsSpecialTestDaoJu end)
    if not ok or not M.real_text(name) or test == true then c.skipped = c.skipped + 1 return end
    local okD, desc = pcall(function() return str(cdo.Description) end)
    local e = { code = code, name = util.trim(name), path = path,
      description = okD and M.real_text(desc) and util.trim((desc:gsub("[\r\n]+", " "))) or nil }
    c.items[#c.items + 1] = e
    c.byCode[code] = e
  else
    if c.entityByCode[code] then return end
    local ok, name = pcall(function() return str(cdo.MoRenMingZi) end)
    if not ok or not M.real_text(name) then return end
    local e = { code = code, name = util.trim(name), type = "hostile" }
    c.entities[#c.entities + 1] = e
    c.entityByCode[code] = e
  end
end

-- Same display name for several classes (quality or variant copies): the shortest code keeps the plain name, the
-- others get their code after it so every catalogue name is unique.
function M.disambiguate(list)
  local groups = {}
  for _, it in ipairs(list) do
    groups[it.name] = groups[it.name] or {}
    table.insert(groups[it.name], it)
  end
  for _, g in pairs(groups) do
    if #g > 1 then
      table.sort(g, function(a, b) if #a.code ~= #b.code then return #a.code < #b.code end return a.code < b.code end)
      for i = 2, #g do g[i].name = g[i].name .. " [" .. g[i].code .. "]" end
    end
  end
  table.sort(list, function(a, b) return a.code < b.code end)
  return list
end

function Game:catalog_step(budgetUs)
  local c = self.catalog
  if not c or c.state ~= "building" then return end
  local t0 = self:now_us()
  while c.i <= #c.classes do
    local entry = c.classes[c.i]
    c.i = c.i + 1
    if valid(entry.cdo) then pcall(self.catalog_class, self, entry) end
    if self:now_us() - t0 >= budgetUs then
      local now = self:now_ms()
      if self.log and now >= (c.nextProgress or 0) then
        c.nextProgress = now + 15000
        self.log:info("catalogue: %d of %d classes read", c.i - 1, #c.classes)
      end
      return
    end
  end
  M.disambiguate(c.items)
  M.disambiguate(c.entities)
  c.state, c.classes = "done", nil
  if self.log then
    self.log:info("catalogues: %d items (%d without a player-facing name left out), %d creatures and NPCs, %d ms",
      #c.items, c.skipped, #c.entities, self:now_ms() - c.startedAt)
  end
end

function Game:catalogs_done()
  return self.catalog ~= nil and self.catalog.state == "done"
end

function Game:list_items()
  if not self:catalogs_done() then return { ok = false, reason = "item catalogue is still being built" } end
  local out = {}
  for i, it in ipairs(self.catalog.items) do out[i] = { code = it.code, name = it.name, description = it.description } end
  return { ok = true, value = out }
end

function Game:list_entities()
  if not self:catalogs_done() then return { ok = false, reason = "entity catalogue is still being built" } end
  local out = {}
  for i, e in ipairs(self.catalog.entities) do out[i] = { code = e.code, name = e.name, type = e.type } end
  return { ok = true, value = out }
end

function Game:list_locations() return { ok = false, reason = "Soulmask has no named location list on the server" } end

function Game:item_name(code)
  local e = self.catalog and self.catalog.byCode[code]
  return e and e.name or nil
end

-- ---------------------------------------------------------------- inventory / give

-- What the character carries: the bag, the equipment slots and the shortcut bar (EBaoGuoType BG, ZBBG, KJLBG).
-- They are components of a separate bag actor, not of the character, so ask the character for each one.
-- A weapon given to a player with a free shortcut slot lands in the shortcut bar, not the bag.
M.CARRIED_BAGS = { 0, 1, 2 }

local function address(o)
  local ok, a = pcall(function() return o:GetAddress() end)
  return ok and a or o
end

function Game:bags_of(pawn)
  local bags, seen = {}, {}
  local function add(get)
    local ok, bag = pcall(get)
    if ok and valid(bag) then
      local key = address(bag)
      if not seen[key] then seen[key] = true; bags[#bags + 1] = bag end
    end
  end
  for _, kind in ipairs(M.CARRIED_BAGS) do
    add(function() return pawn:GetBagComponet(kind) end)
  end
  add(function() return pawn:GetBaoGuoComponent() end)
  add(function() return pawn:GetKuaiJieLanComponent() end)
  return bags
end

-- { [code] = { code, name, amount } } and the same entries in order, of everything the character carries;
-- or nil, reason.
function Game:read_inventory(pawn)
  local bags = self:bags_of(pawn)
  if #bags == 0 then return nil, "inventory is not loaded" end
  local byCode, order = {}, {}
  for _, bag in ipairs(bags) do
    local ok, err = pcall(function()
      for _, it in ipairs(items_of(bag:GetAllDaoJu())) do
        if valid(it) then
          local code = M.class_code(str(it:GetClass():GetFullName()))
          local n = tonumber(it.Amount) or 0
          if code ~= "" and n > 0 then
            local e = byCode[code]
            if e then e.amount = e.amount + n else
              e = { code = code, name = self:item_name(code) or str(it.Name) or code, amount = n }
              byCode[code] = e
              order[#order + 1] = e
            end
          end
        end
      end
    end)
    if not ok then return nil, "inventory read failed: " .. tostring(err) end
  end
  return byCode, order
end

function Game:get_player_inventory(params)
  local e = self:entry(params.gameId)
  if not e then return { ok = false, reason = "player is offline" } end
  local pawn = self:pawn_of(e.ps)
  if not pawn then return { ok = false, reason = "player has no character in the world (loading or dead)" } end
  local byCode, order = self:read_inventory(pawn)
  if not byCode then return { ok = false, reason = order } end
  return { ok = true, value = order }
end

function Game:find_item(item)
  local e = self.catalog.byCode[item] or self.catalog.byCode[M.class_code(item)]
  if e then return e end
  local want = item:lower()
  for _, it in ipairs(self.catalog.items) do
    if it.name:lower() == want then return it end
  end
  return nil
end

function M.quality(q)
  local n = tonumber(q)
  if not n then return M.DEFAULT_QUALITY end
  n = math.floor(n)
  if n < 1 then return M.DEFAULT_QUALITY end
  return math.min(n, M.MAX_QUALITY)
end

function Game:give_item(params)
  if not self:catalogs_done() then return { ok = false, reason = "item catalogue is still being built" } end
  local it = self:find_item(params.item)
  if not it then return { ok = false, reason = "not_found: unknown item '" .. params.item .. "'" } end
  if params.amount > M.MAX_GIVE then return { ok = false, reason = "invalid_args: amount is above " .. M.MAX_GIVE } end
  local e = self:entry(params.gameId)
  if not e then return { ok = false, reason = "player is offline" } end
  local pawn = self:pawn_of(e.ps)
  if not pawn then return { ok = false, reason = "game_error: player is loading or dead; try again after the respawn" } end
  local C = self:console()
  if not C then return { ok = false, reason = "game_error: the server console object was not found" } end
  local before = self:read_inventory(pawn)
  local ok, err = pcall(function() C:CreateItemForPlayer(e.account, it.path, params.amount, M.quality(params.quality)) end)
  if not ok then return { ok = false, reason = "game_error: " .. tostring(err) } end
  -- The console function returns nothing: the result is what the inventory shows afterwards.
  local after = self:read_inventory(pawn)
  if before and after then
    local had = before[it.code] and before[it.code].amount or 0
    local has = after[it.code] and after[it.code].amount or 0
    if has - had <= 0 then
      return { ok = false, reason = "game_error: the game added nothing (inventory full?)" }
    end
    if has - had < params.amount then
      return { ok = true, value = string.format("gave %d of %d x %s (inventory full)", has - had, params.amount, it.name) }
    end
  end
  return { ok = true, value = string.format("gave %d x %s", params.amount, it.name) }
end

-- ---------------------------------------------------------------- moderation

function Game:bans_path() return self.dir .. "/" .. M.BANS_FILE end

-- true, or false + why. A missing takaro-bans.json is an empty list. One that exists but cannot be read or parsed is
-- copied aside once and every ban change and listBans is refused until it is fixed or removed: starting empty would
-- make listBans answer [] (Takaro then drops its ban records) and the next save would overwrite every stored ban.
-- Retried on every use, so a restored file is picked up without a restart.
function Game:load_bans()
  if self.bansLoaded then return true end
  self.bans = self.bans or {}
  if not self.fs then
    self.bansLoaded = true
    return true
  end
  local text, err, code = self.fs.read(self:bans_path())
  local list
  if text then
    local ok, decoded = pcall(json.decode, text)
    if ok and type(decoded) == "table" and decoded ~= json.null and (next(decoded) == nil or util.is_array(decoded)) then
      list = decoded
    else
      err = "is not valid JSON"
    end
  elseif err == nil or code == 2 then
    list = {}
  else
    err = "cannot be read (" .. tostring(err) .. ")"
  end
  if not list then
    local why = M.BANS_FILE .. " " .. err .. "; bans are refused until it is fixed or removed"
    if self.bansBroken ~= why then
      self.bansBroken = why
      local copy
      if text then
        copy = self:bans_path() .. ".unreadable-" .. os.date("!%Y%m%dT%H%M%SZ")
        if not self.fs.write(copy, text) then copy = nil end
      end
      if self.log then self.log:error("%s%s", why, copy and ("; a copy is in " .. copy) or "") end
    end
    return false, why
  end
  self.bansBroken = nil
  self.bans = {}
  for _, b in ipairs(list) do
    if type(b) == "table" and util.opt_string(b.gameId) then self.bans[b.gameId] = b end
  end
  self.bansLoaded = true
  return true
end

-- true, or false + why. Never writes while the stored file is unreadable (that would overwrite it).
function Game:save_bans()
  if not self.fs then return true end
  if not self.bansLoaded then return false, self.bansBroken or (M.BANS_FILE .. " is not loaded") end
  local list = {}
  for _, b in pairs(self.bans) do
    list[#list + 1] = { gameId = b.gameId, account = b.account, name = b.name, reason = b.reason, expiresAt = b.expiresAt,
      kind = b.kind }
  end
  table.sort(list, function(a, b) return a.gameId < b.gameId end)
  local ok, err = self.fs.write(self:bans_path(), json.encode(list))
  if ok then return true end
  err = "cannot write " .. M.BANS_FILE .. " (" .. tostring(err or "write failed") .. ")"
  if self.log then self.log:error("%s", err) end
  return false, err
end

-- The game account of a player id: online, from a ban record, or the id itself (a SteamID64 is the account).
function Game:account_for(gameId)
  local rec = self.online[gameId]
  if rec and rec.account then return rec.account end
  local b = self.bans[gameId]
  if b and b.account then return b.account end
  if players.is_steam64(gameId) or (gameId:match("^%x+$") and #gameId == 32) then return gameId end
  return nil
end

function Game:set_blocked(account, blocked)
  local C = self:console()
  if not C then return false, "game_error: the server console object was not found" end
  local ok, err = pcall(function()
    if blocked then C:Set_ServerPermissionEnable(M.LIST_BLOCKED_ACCOUNTS, 1) end
    C:Update_ServerPermissionList(M.LIST_BLOCKED_ACCOUNTS, blocked and 1 or 0, account)
  end)
  if not ok then return false, "game_error: " .. tostring(err) end
  return true
end

-- Disconnects an online player. The game's blocked-account list is enforced live: the server drops a blocked
-- player at once, saving the character as on a normal leave. A kick blocks the account for at most KICK_BLOCK_S and
-- lifts the block as soon as the player is gone (check_kicks), so the player can rejoin. The block is stored like a
-- ban (kind "kick", left out of listBans), so a restart in between still lifts it. HCheatManager:KickPlayer has no
-- effect when called by a mod (live test 2026-12-11).
M.KICK_BLOCK_S = 120

function Game:disconnect(e, reason)
  local id = e.player.gameId
  local b = self.bans[id]
  if not (b and b.kind ~= "kick") then
    local ok, why = self:set_blocked(e.account, true)
    if not ok then return false, why end
    self.bans[id] = { gameId = id, account = e.account, kind = "kick", name = e.player.name,
      expiresAt = os.date("!%Y-%m-%dT%H:%M:%SZ", os.time() + M.KICK_BLOCK_S) }
    -- Not stored (file unreadable or not writable): the block is still lifted once the player is gone, only a restart
    -- in between would leave it.
    local saved, why2 = self:save_bans()
    if not saved and self.log then self.log:warn("kick block of %s not stored: %s", id, tostring(why2)) end
  end
  if self.log then self.log:info("kicked %s (%s)", id, tostring(reason or "no reason")) end
  return true
end

-- Lifts the short block of a kick (never a ban).
function Game:end_kick_block(id)
  local b = self.bans[id]
  if not b or b.kind ~= "kick" then return end
  if self:set_blocked(b.account or id, false) then
    self.bans[id] = nil
    self:save_bans()
  end
end

function Game:kick_player(params, done)
  local e = self:entry(params.gameId)
  if not e then return { ok = false, reason = "player is offline" } end
  local ok, why = self:disconnect(e, params.reason)
  if not ok then return { ok = false, reason = "game_error: kick failed: " .. tostring(why) } end
  -- Answer once the player is really gone (checked by the tick), so a kick that does nothing is reported.
  self.kicks[params.gameId] = { deadline = self:now_ms() + M.KICK_CHECK_MS, done = done }
  return nil
end

function Game:check_kicks(now)
  for id, k in pairs(self.kicks) do
    if not self.online[id] then
      self.kicks[id] = nil
      self:end_kick_block(id)
      if k.done then k.done({ ok = true }) end
    elseif now >= k.deadline then
      self.kicks[id] = nil
      self:end_kick_block(id)
      if k.done then k.done({ ok = false, reason = "game_error: the player is still connected after the kick" }) end
    end
  end
end

-- The current time in epoch seconds (UTC).
function Game:now_epoch()
  if self.env.now_epoch then return self.env.now_epoch() end
  return os.time()
end

-- expiresAt: nil (absent or null) is a permanent ban. Anything else must be an ISO 8601 date: one that cannot be read
-- is refused, never made permanent; one in the past bans nobody (to Takaro an ended ban is valid, so that is a success).
-- The ban is stored before Takaro hears ok; a ban that cannot be stored is undone and answered as an error.
function Game:ban_player(params, done)
  local exp
  if params.expiresAt ~= nil then
    exp = M.iso_to_epoch(params.expiresAt)
    if not exp then return { ok = false, reason = "invalid_args: expiresAt must be an ISO 8601 date" } end
    if exp <= self:now_epoch() then
      if self.log then self.log:info("ban of %s already ended at %s; nothing to apply", params.gameId, params.expiresAt) end
      return { ok = true, value = "the ban already ended at " .. params.expiresAt .. "; nothing applied" }
    end
  end
  local okL, whyL = self:load_bans()
  if not okL then return { ok = false, reason = "game_error: " .. whyL } end
  local account = self:account_for(params.gameId)
  if not account then return { ok = false, reason = "not_found: no Soulmask account known for " .. params.gameId } end
  local prev = self.bans[params.gameId]
  local ok, why = self:set_blocked(account, true)
  if not ok then return { ok = false, reason = why } end
  local rec = self.online[params.gameId]
  self.bans[params.gameId] = { gameId = params.gameId, account = account, reason = params.reason,
    expiresAt = params.expiresAt, name = (rec and rec.player.name) or params.name }
  local saved, whyS = self:save_bans()
  if not saved then
    self.bans[params.gameId] = prev
    if not prev then self:set_blocked(account, false) end
    return { ok = false, reason = "game_error: " .. whyS .. "; the ban was not applied" }
  end
  local e = self:entry(params.gameId)
  if e and self:disconnect(e, params.reason) then
    self.kicks[params.gameId] = { deadline = self:now_ms() + M.KICK_CHECK_MS, done = function(res)
      if res.ok then done({ ok = true }) else
        done({ ok = false, reason = "the ban is stored, but " .. tostring(res.reason) })
      end
    end }
    return nil
  end
  return { ok = true }
end

-- The stored record goes first: an unban that cannot be stored leaves the player banned and answers an error (else the
-- next start would block the player again while Takaro thinks they are unbanned).
function Game:unban_player(params)
  local okL, whyL = self:load_bans()
  if not okL then return { ok = false, reason = "game_error: " .. whyL } end
  local account = self:account_for(params.gameId)
  if not account then return { ok = false, reason = "not_found: no Soulmask account known for " .. params.gameId } end
  local prev = self.bans[params.gameId]
  if prev then
    self.bans[params.gameId] = nil
    local saved, whyS = self:save_bans()
    if not saved then
      self.bans[params.gameId] = prev
      return { ok = false, reason = "game_error: " .. whyS .. "; the ban is still in place" }
    end
  end
  local ok, why = self:set_blocked(account, false)
  if not ok then
    if prev then
      self.bans[params.gameId] = prev
      self:save_bans()
    end
    return { ok = false, reason = why }
  end
  return { ok = true }
end

-- The bans this connector placed (the game's console prints its list but has no function that returns it). An error,
-- never an empty list, while the stored list cannot be read: Takaro would take [] as "every ban was lifted".
function Game:list_bans()
  local okL, whyL = self:load_bans()
  if not okL then return { ok = false, reason = "game_error: " .. whyL } end
  local out = {}
  for id, b in pairs(self.bans) do
    if b.kind == "kick" then goto continue end
    local p = M.player_of_account(b.account or id, b.name) or { gameId = id, name = b.name or id }
    out[#out + 1] = { player = p, reason = b.reason, expiresAt = b.expiresAt }
    ::continue::
  end
  table.sort(out, function(a, b) return a.player.gameId < b.player.gameId end)
  return { ok = true, value = out }
end

-- ISO 8601 -> Unix seconds (UTC offsets honoured) without os.time (which cannot represent Takaro's permanent-ban date
-- 3021-01-01 on Windows). nil when unparsable.
M.iso_to_epoch = util.iso_to_epoch

-- Timed bans: the game's list has no expiry, so the connector lifts expired bans itself (also ones that expired while
-- the server was down). Stored bans are written to the game's list again once per start, in case the game lost them.
-- Nothing happens while the stored list cannot be read (the game's own list keeps blocking).
function Game:maintain_bans(nowEpoch)
  if not self:load_bans() then return end
  local changed = false
  for id, b in pairs(self.bans) do
    local at = b.expiresAt and M.iso_to_epoch(b.expiresAt)
    if at and at <= nowEpoch then
      local ok, why = self:set_blocked(b.account or id, false)
      if ok then
        self.bans[id] = nil
        changed = true
        if self.log then self.log:info("ban of %s expired; lifted", id) end
      elseif self.log then
        self.log:warn("could not lift the expired ban of %s: %s", id, tostring(why))
      end
    elseif not self.bansApplied then
      self:set_blocked(b.account or id, true)
    end
  end
  self.bansApplied = true
  if changed then self:save_bans() end
end

-- ---------------------------------------------------------------- console / shutdown

function Game:execute_command(params, done)
  local cmd = util.trim(params.command)
  local verb, rest_ = cmd:match("^(%S+)%s*(.-)$")
  verb = (verb or ""):lower()
  if verb == "say" or verb == "broadcast" then
    if rest_ == "" then return { ok = false, reason = "invalid_args: " .. verb .. " <message>" } end
    local ok, why = self:system_chat(rest_, nil, nil)
    if not ok then return { ok = false, reason = why } end
    return { ok = true, value = "sent: " .. rest_ }
  elseif verb == "players" then
    self:update_presence()
    local lines = {}
    for _, p in ipairs(self:online_list()) do lines[#lines + 1] = p.name .. " (" .. (p.platformId or p.gameId) .. ")" end
    return { ok = true, value = #lines == 0 and "no players online" or table.concat(lines, "\n") }
  elseif verb == "save" then
    return self:save_world(done)
  end
  return { ok = false, reason = "unsupported: '" .. verb .. "' is not a connector command (say, broadcast, players, save)" }
end

-- Writes the world to disk: "SaveWorld 1" on the server's echo console (127.0.0.1:-EchoPort), answered with the
-- console's own output. Called directly on the console object, SaveWorld(1) crashes the server (it prints to a
-- console connection that is not there), and SaveWorld(0) only saves in memory, so without -EchoPort the save is
-- refused.
function Game:save_world(done)
  local start = self.env.console_start
  if type(start) ~= "function" then
    return { ok = false, reason = "game_error: the native console client is not loaded" }
  end
  local id, why = start("SaveWorld 1")
  if not id then return { ok = false, reason = "game_error: " .. tostring(why) } end
  self.consoleJobs[id] = { deadline = self:now_ms() + M.CONSOLE_ANSWER_MS, done = function(state, text)
    if state == "sent" then
      done({ ok = true, value = "save started; the server has not confirmed it yet (a large world takes longer than Takaro waits)" })
    elseif state == "done" and tostring(text):find("succeed", 1, true) then
      done({ ok = true, value = text })
    elseif state == "done" then
      done({ ok = false, reason = "game_error: the server did not confirm the save: " .. tostring(text) })
    else
      done({ ok = false, reason = "game_error: " .. tostring(text or "the server console did not answer") })
    end
  end }
  return nil
end

function Game:check_console(now)
  local result = self.env.console_result
  for id, j in pairs(self.consoleJobs) do
    local state, text = "unknown", nil
    if type(result) == "function" then state, text = result(id) end
    if state ~= "pending" and state ~= "sent" then
      self.consoleJobs[id] = nil
      j.done(state, state == "unknown" and "the console result was lost" or text)
    elseif now >= j.deadline then
      self.consoleJobs[id] = nil
      if state == "sent" then j.done("sent") else j.done("failed", "the server console did not accept the command in time") end
    end
  end
end

function Game:shutdown(_params, done)
  local C = self:console()
  if not C then return { ok = false, reason = "game_error: the server console object was not found" } end
  -- The connector stops with the server, so the leaves are sent now, inside the shutdown wait. Presence stops too:
  -- the engine keeps the players connected for a few seconds more, and a scan would announce them again.
  self.shuttingDown = true
  for id, rec in pairs(self.online) do
    if rec.announced and self.events then self.events:player_disconnected(rec.player) end
    self.online[id] = nil
  end
  done({ ok = true })
  local ok, err = pcall(function() C:SaveAndExit(M.SHUTDOWN_WAIT_S) end)
  if not ok then
    self.shuttingDown = nil
    if self.log then self.log:error("SaveAndExit failed: %s", tostring(err)) end
  end
  return nil
end

-- The running game build: the project version the game ships (UGeneralProjectSettings.ProjectVersion), else the
-- game state's build numbers. Every candidate is logged once, so a release can check which one moves with updates.
function Game:game_version()
  local okP, project = pcall(function()
    local settings = self:static("/Script/EngineSettings.Default__GeneralProjectSettings")
    return settings and str(settings.ProjectVersion) or nil
  end)
  local okV, src, content = pcall(function()
    local gs = self:game_state()
    if not gs then return nil end
    return tonumber(gs.BuildVersion_Source), tonumber(gs.BuildVersion_Content)
  end)
  if not okP then project = nil end
  if not okV then src, content = nil, nil end
  if self.log and not self.versionLogged and (project or src) then
    self.versionLogged = true
    self.log:info("game version candidates: ProjectVersion=%s BuildVersion_Source=%s BuildVersion_Content=%s",
      tostring(project), tostring(src), tostring(content))
  end
  if type(project) == "string" and util.trim(project) ~= "" and util.trim(project) ~= "1.0.0.0" then
    return { ok = true, value = util.trim(project) }
  end
  if src and src > 0 then
    return { ok = true, value = content and content > 0 and (tostring(src) .. "." .. tostring(content)) or tostring(src) }
  end
  return { ok = false }
end

-- ---------------------------------------------------------------- progression

function Game:get_player_progression(params)
  local rec = self.online[params.gameId]
  if not rec then return { ok = false, reason = "player is offline" } end
  if not rec.spawnedAt or self:now_ms() - rec.spawnedAt < M.LEVEL_SETTLE_MS then
    return { ok = true, value = {} } -- no settled reading yet: Takaro keeps the stored level
  end
  local e = self:entry(params.gameId)
  if not e then return { ok = false, reason = "player is offline" } end
  local ok, level = pcall(function() return tonumber(e.ps.Level) end)
  if not ok or not level or level < 1 then return { ok = true, value = {} } end
  return { ok = true, value = { { key = "character", name = "Level", level = math.floor(level) } } }
end

-- ---------------------------------------------------------------- events

-- The player behind a character: its controller's PlayerState.
function Game:player_of_actor(actor)
  if not valid(actor) then return nil end
  local ok, ps = pcall(function()
    local c = actor:GetController()
    return valid(c) and c.PlayerState or nil
  end)
  if not ok or not valid(ps) then return nil end
  local account = self:account_of(ps)
  if not account then return nil end
  local p = M.player_of_account(account)
  local rec = p and self.online[p.gameId]
  return rec and rec.player or p
end

-- Chat lines that carry a secret (an admin login typed in chat) are never forwarded or logged.
function M.secret_chat(text)
  local first = (util.trim(tostring(text or "")):match("^(%S+)") or ""):lower()
  return first:find("password", 1, true) ~= nil or first == "/gm" or first == "gm"
end

function Game:on_chat(ctx, message, channel)
  local ok, err = pcall(function()
    local pc = ctx:get()
    local text = str(message:get())
    if not text or util.trim(text) == "" or M.secret_chat(text) then return end
    local account = self:account_of(pc.PlayerState)
    local p = account and M.player_of_account(account)
    if not p then return end
    local rec = self.online[p.gameId]
    p = rec and rec.player or p
    self.stats.chat = self.stats.chat + 1
    if self.events then self.events:chat_message({ player = p, msg = text, channel = channel }) end
  end)
  if not ok and self.log then self.log:error("chat hook: %s", tostring(err)) end
end

-- The weapon a character holds (its main-hand weapon item's name), or Fists.
function Game:weapon_of(actor)
  local ok, name = pcall(function()
    local w = actor.CurUseZhuShouWuQiDaoJu:Get()
    if not valid(w) then return nil end
    local code = M.class_code(str(w:GetClass():GetFullName()))
    return self:item_name(code) or str(w.Name)
  end)
  if ok and M.real_text(name) then return name end
  return M.BARE_HANDS
end

function Game:creature_name(actor)
  local ok, name = pcall(function() return str(actor.CustomMingZi) end)
  if ok and M.real_text(name) then return name end
  local okM, base = pcall(function() return str(actor.MoRenMingZi) end)
  if okM and M.real_text(base) then return base end
  local okC, full = pcall(function() return actor:GetClass():GetFullName() end)
  local code = okC and M.class_code(full) or nil
  local e = code and self.catalog and self.catalog.entityByCode and self.catalog.entityByCode[code]
  return e and e.name or code
end

-- Whether an object is a player's HPlayerState. A damage instigator is often one (the attacker's PlayerState).
function Game:is_player_state(o)
  local cls = self:static(M.UE.PlayerStateClass)
  if not cls or not valid(o) then return false end
  local ok, yes = pcall(function() return o:IsA(cls) end)
  return ok and yes == true
end

-- The thing behind a weapon or projectile actor: its owner (or instigator), when it has one.
local function owner_of(actor)
  local ok, o = pcall(function() return actor:GetOwner() end)
  if ok and valid(o) then return o end
  local okI, i = pcall(function() return actor.Instigator end)
  if okI and valid(i) then return i end
  return nil
end

-- The character behind a damage instigator or causer: a PlayerState's or controller's pawn, a weapon's owner, or
-- the actor itself.
function Game:pawn_of_actor(actor, depth)
  if not valid(actor) then return nil end
  if self:is_player_state(actor) then return self:pawn_of(actor) end
  local ok, pawn = pcall(function() return actor.Pawn end)
  if ok and valid(pawn) then return pawn end
  if self:player_of_actor(actor) then return actor end
  local o = (depth or 0) < 2 and owner_of(actor)
  if o then return self:pawn_of_actor(o, (depth or 0) + 1) or actor end
  return actor
end

-- The player behind a PlayerState, a controller, a character, or a weapon they own.
function Game:player_of_any(actor, depth)
  if not valid(actor) then return nil end
  local function from_state(ps)
    local account = self:account_of(ps)
    local p = account and M.player_of_account(account)
    if not p then return nil end
    local rec = self.online[p.gameId]
    return rec and rec.player or p
  end
  if self:is_player_state(actor) then return from_state(actor) end
  local ok, ps = pcall(function() return actor.PlayerState end)
  if ok and valid(ps) then
    local p = from_state(ps)
    if p then return p end
  end
  local p = self:player_of_actor(actor)
  if p then return p end
  local o = (depth or 0) < 2 and owner_of(actor)
  return o and self:player_of_any(o, (depth or 0) + 1) or nil
end

M.DEATH_POLL_MS = 250
M.KILL_DEDUP_MS = 5000
M.ATTACKER_WINDOW_MS = 10000

-- Player deaths: the death flag (HCharacterBase.SiWang) of each online player's character, polled. The server
-- raises it from C++ and through a Blueprint-generated delegate handler, neither of which a hook can see reliably.
-- A player who joins dead (on the respawn screen) is not reported; each new death is reported once.
function Game:poll_deaths(now)
  for id, rec in pairs(self.online) do
    local pawn = rec.pawn
    if valid(pawn) then
      local dead = dead_flag(pawn)
      if dead and rec.dead == false then
        self:player_died(rec, pawn, now)
      end
      rec.dead = dead
    else
      rec.dead = nil
    end
  end
end

function Game:player_died(rec, pawn, now)
  local victim = rec.player
  local attacker
  local hit = self.lastHit[victim.gameId]
  if hit and now - hit.at <= M.ATTACKER_WINDOW_MS then
    local kp = self:player_of_any(self:find_path(hit.instigator)) or self:player_of_any(self:find_path(hit.causer))
    if kp and kp.gameId ~= victim.gameId then attacker = kp end
  end
  self.lastHit[victim.gameId] = nil
  self.stats.deaths = self.stats.deaths + 1
  if self.events then
    self.events:player_death({ player = victim, attacker = attacker, position = self:actor_location(pawn) })
  end
end

-- A creature ran out of health: entity-killed when a player dealt the blow. Players are left to poll_deaths.
function Game:on_out_of_health(victim, instigator, causer)
  if not valid(victim) or self:player_of_actor(victim) then return end
  local kp = self:player_of_any(instigator) or self:player_of_any(causer)
  if not kp then
    if self.log then self.log:debug("out of health with no player behind the blow") end
    return
  end
  local now = self:now_ms()
  local key = address(victim)
  for k, at in pairs(self.recentKills) do
    if now - at > M.KILL_DEDUP_MS then self.recentKills[k] = nil end
  end
  if self.recentKills[key] then return end
  self.recentKills[key] = now
  local entity = self:creature_name(victim)
  if not entity then return end
  self.stats.kills = self.stats.kills + 1
  if self.events then
    local killerPawn = self:pawn_of_actor(instigator) or self:pawn_of_actor(causer)
    self.events:entity_killed({ player = kp, entity = entity, weapon = self:weapon_of(killerPawn) })
  end
end

function Game:find_path(path)
  if not path or path == "" then return nil end
  local ok, o = pcall(self.env.StaticFindObject, path)
  return ok and valid(o) and o or nil
end

-- Starts a native ProcessEvent watch on an event function, with the offsets of its two object parameters.
function Game:watch(tag, path)
  local env = self.env
  if type(env.watch_event) ~= "function" then return false, "the native event watch is missing" end
  local fn = self:static(path)
  if not fn then return false, path .. " was not found" end
  local offs = {}
  pcall(function()
    fn:ForEachProperty(function(p) offs[str(p:GetFName():ToString())] = tonumber(p:GetOffset_Internal()) end)
  end)
  if not offs.DamageInstigator or not offs.DamageCauser then return false, path .. " has no damage parameters" end
  return env.watch_event(fn:GetAddress(), path, offs.DamageInstigator, offs.DamageCauser, tag)
end

-- Limits the damage watch to the online players' characters (called when they change).
function Game:update_damage_contexts()
  if not self.damageWatch then return end
  local list = {}
  for _, rec in pairs(self.online) do
    if valid(rec.pawn) then
      local ok, a = pcall(function() return rec.pawn:GetAddress() end)
      if ok and a then list[#list + 1] = string.format("%d", a) end
    end
  end
  table.sort(list)
  local key = table.concat(list, ",")
  if key == self.damageContexts then return end
  local ok = pcall(self.env.watch_contexts, "damage", key)
  if ok then self.damageContexts = key end
end

-- What the native watches saw since the last tick: "tag\tcontext\tinstigator\tcauser" path names per line.
function Game:drain_watch()
  local text = self.env.take_events()
  if type(text) ~= "string" or text == "" then return end
  for line in text:gmatch("[^\n]+") do
    local tag, v, i, c = line:match("^([^\t]*)\t([^\t]*)\t([^\t]*)\t([^\t]*)$")
    if self.log then self.log:debug("watch %s: %s by %s / %s", tostring(tag), tostring(v), tostring(i), tostring(c)) end
    local ok, err = pcall(function()
      if tag == "out-of-health" then
        self:on_out_of_health(self:find_path(v), self:find_path(i), self:find_path(c))
      elseif tag == "damage" then
        local vp = self:player_of_actor(self:find_path(v))
        if vp and (i ~= "" or c ~= "") then
          self.lastHit[vp.gameId] = { instigator = i, causer = c, at = self:now_ms() }
        end
      end
    end)
    if not ok and self.log then self.log:error("game event: %s", tostring(err)) end
  end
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
  for _, h in ipairs(M.CHAT_HOOKS) do
    hook(h.fn, function(ctx, message) self:on_chat(ctx, message, h.channel) end)
  end
  local function watch(tag, path)
    local ok, why = self:watch(tag, path)
    if ok then installed[#installed + 1] = path .. " (ProcessEvent watch)"
    else failed[#failed + 1] = path .. " (" .. tostring(why) .. ")" end
    return ok
  end
  self.watching = watch("out-of-health", M.UE.OutOfHealthEvent)
  self.damageWatch = watch("damage", M.UE.DamageEvent)
  self.watching = self.watching or self.damageWatch
  if self.damageWatch then self:update_damage_contexts() end
  if self.log then
    self.log:info("hooks installed: %d%s", #installed, #failed > 0 and ("; FAILED: " .. table.concat(failed, ", ")) or "")
  end
  if #failed > 0 then return { ok = false, reason = table.concat(failed, ", ") } end
  return { ok = true }
end

-- ---------------------------------------------------------------- tick

-- One line at world load with the world's map size (the map Dimension's bounds come from it).
function Game:log_world()
  self.worldLogged = true
  local ok, size = pcall(function()
    local ws = self.env.FindFirstOf("HWorldSettings")
    return valid(ws) and { x = ws.MapSize.X, y = ws.MapSize.Y } or nil
  end)
  if self.log then
    self.log:info("world map size: %s", ok and size and string.format("%.0f x %.0f", size.x, size.y) or "unknown")
  end
end

function Game:tick(now)
  local t0 = self:now_us()
  if next(self.consoleJobs) then self:check_console(now) end
  if self.watching then self:drain_watch() end
  if self:world_loaded() then
    if now >= self.nextPresence and not self.shuttingDown then
      self.nextPresence = now + M.PRESENCE_MS
      self:update_presence()
      self:update_damage_contexts()
      self:check_kicks(now)
    end
    if now >= (self.nextDeathPoll or 0) and not self.shuttingDown then
      self.nextDeathPoll = now + M.DEATH_POLL_MS
      self:poll_deaths(now)
    end
    if not self.worldLogged then self:log_world() end
    if not self.catalog then self:catalog_start(now) end
    if self.catalog and self.catalog.state == "building" then self:catalog_step(M.CATALOG_BUDGET_US) end
    if self:console() and (not self.nextBanCheck or now >= self.nextBanCheck) then
      self.nextBanCheck = now + M.BAN_CHECK_EVERY_MS
      self:maintain_bans(self:now_epoch())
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
  local line = string.format("ticks=%d avgTickUs=%.0f maxTickUs=%d online=%d chat=%d deaths=%d kills=%d",
    s.ticks, avg, s.maxTickUs, #self:online_list(), s.chat, s.deaths, s.kills)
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
