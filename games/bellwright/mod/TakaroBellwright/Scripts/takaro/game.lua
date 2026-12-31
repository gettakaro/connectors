-- Bellwright game adapter. Every call into the engine goes through the UE4SS globals in `env`, so tests run this
-- file against a fake engine. Runs on the game thread only (see main.lua); every engine read is wrapped in pcall.
--
-- Surfaces (dedicated server, UE4SS reflection of /Script/Mist):
--   players        MistOasisPlayerState with bOnline and a controller; the SteamID64 is SavedNetworkAddress, the name
--                  GetPlayerName(), the ping GetPingInMilliseconds()
--   chat           RegisterHook on MistPlayerMessengerComponent:ServerTextChat (the RPC a client calls to chat)
--   messages       MistPlayerMessengerComponent:ClientAddTextChatMessage on each recipient's controller, with our own
--                  sender name
--   deaths         the State of each online player's character (4 = Dead), polled; the attacker from the
--                  character's LastHitInfo
--   kills          MistCharacter:ReceiveStateChanged(PrevState, NewState = Dead) on a creature or NPC, through the
--                  native ProcessEvent watch; the killer from its LastHitInfo / KillInstigator
--   location       pawn K2_GetActorLocation; teleport = K2_TeleportTo
--   inventory      the character's bag (InventoryContainerComponent) and worn gear (EquipmentComponent.
--                  EquipmentContainer) slots: Item.Template (an item class default object), Count
--   give           MistCharacter:AddItemOfClass(item class, amount, bag); the class must be a MistItemTemplate
--   catalogue      default objects of the classes derived from MistItemTemplate (items) and MistCharacter
--                  (creatures), named by their Name text
--   moderation     kick = MistOasisPlayerController:ServerKickPlayer(PlayerState); bans are the connector's own list,
--                  enforced by kicking a banned player as soon as they join
--   save/shutdown  the server's admin port (loopback TCP, MIST_ADMIN_PORT / MIST_ADMIN_SECRET): saveworld, shutdown
local json = require("takaro.json")
local util = require("takaro.util")
local chatname = require("takaro.chatname")
local players = require("takaro.players")

local M = {}

M.UE = {
  GameMode = "GameModeBase",
  GameState = "GameStateBase",
  PlayerState = "MistOasisPlayerState",
  ItemBase = "/Script/Mist.MistItemTemplate",
  CharacterBase = "/Script/Mist.MistCharacter",
  PlayerClass = "/Script/Mist.MistPlayer",
  ChatHook = "/Script/Mist.MistPlayerMessengerComponent:ServerTextChat",
  -- Called through ProcessEvent whenever a character's state changes (Alive, Downed, ..., Dead). Seen by the native
  -- ProcessEvent watch; a Lua hook does not fire for it.
  StateEvent = "/Script/Mist.MistCharacter:ReceiveStateChanged",
}

M.STATE_DEAD = 4               -- EMistCharacterState::Dead
M.CHAT_CHANNEL_GLOBAL = 0      -- EMistTextChatChannel

M.PRESENCE_MS = 1000           -- player set check (join/leave detection)
M.ANNOUNCE_GRACE_MS = 30000    -- a joining player is announced once spawned, or after this long
M.CATALOG_BUDGET_US = 3000     -- game-thread time per tick for building the catalogues
M.KICK_CHECK_MS = 8000         -- a kick that has not removed the player after this long failed
M.KICK_NOTICE_MS = 1500        -- the kick reason is shown in chat this long before the disconnect
M.ADMIN_ANSWER_MS = 8000       -- Takaro waits 10 s for an answer
M.MAX_GIVE = 9999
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

local function address(o)
  local ok, a = pcall(function() return o:GetAddress() end)
  return ok and a or o
end

-- "/Game/X/ShortSword.ShortSword_C" or "BlueprintGeneratedClass /Game/..." -> "ShortSword"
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
  g.online = {}        -- gameId -> { player, account, firstSeen, spawnedAt, announced, pawn, dead }
  g.lastPos = {}       -- gameId -> { x, y, z }
  g.recentKills = {}   -- victim address -> when its kill was reported
  g.nextPresence = 0
  g.seeded = false
  g.catalog = nil
  g.kicks = {}         -- gameId -> { at, deadline, done } of a pending kick
  g.adminJobs = {}     -- id -> { deadline, done } of a command on the admin port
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
  if not valid(ps) then return nil end
  local ok, pawn = pcall(function() return ps.PawnPrivate end)
  if ok and valid(pawn) then return pawn end
  local pc = self:controller_of(ps)
  if not pc then return nil end
  local okP, p = pcall(function() return pc.Pawn end)
  if okP and valid(p) then return p end
  return nil
end

-- The account string of a PlayerState (the SteamID64 in Steam mode), or nil.
function Game:account_of(ps)
  if not valid(ps) then return nil end
  local ok, acc = pcall(function() return str(ps.SavedNetworkAddress) end)
  if ok and type(acc) == "string" then
    acc = util.trim(acc)
    if acc ~= "" then return acc end
  end
  return nil
end

-- The IGamePlayer of a game account: a SteamID64 (Steam mode) or a 32-hex EOS product user id.
function M.player_of_account(account, name, ping)
  if type(account) ~= "string" then return nil end
  local userId
  if players.is_steam64(account) then userId = "steam_" .. account
  elseif account:match("^%x+$") and #account == 32 then userId = "eos_" .. account:lower()
  else return nil end
  return players.to_player({ userId = userId, name = name, ping = ping })
end

local function is_online(ps)
  local ok, v = pcall(function() return ps.bOnline end)
  return not ok or v ~= false
end

-- Every connected player: { [gameId] = { ps, pc, account, player } }. A PlayerState stays after a leave with
-- bOnline = false; those are left out.
function Game:scan_players()
  local out = {}
  for _, ps in ipairs(self:player_states()) do
    local pc = valid(ps) and is_online(ps) and self:controller_of(ps)
    local account = pc and self:account_of(ps)
    if account then
      local okN, name = pcall(function() return str(ps:GetPlayerName()) end)
      local okP, ping = pcall(function() return tonumber(ps:GetPingInMilliseconds()) end)
      local p = M.player_of_account(account, okN and name or nil, okP and ping or nil)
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

local function char_state(pawn)
  local ok, v = pcall(function() return tonumber(pawn.State) end)
  return ok and v or nil
end

-- Reconciles the online list with the engine: one player-connected per join (once the character exists, so the
-- name is the character name), one player-disconnected per leave. A banned player is kicked as soon as they appear.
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
    if pawn and rec.pawn and address(pawn) ~= address(rec.pawn) then
      -- The character changed (respawn): report a death of the old one the poll has not seen yet.
      if rec.dead == false and valid(rec.pawn) and char_state(rec.pawn) == M.STATE_DEAD then
        self:player_died(rec, rec.pawn)
      end
      rec.dead = nil
    end
    rec.pawn = pawn
    if pawn and not rec.spawnedAt then rec.spawnedAt = now end
    if pawn then
      local pos = self:actor_location(pawn)
      if pos then self.lastPos[id] = pos end
    end
    local ban = self.bans[id]
    if ban and not self.kicks[id] and self:ban_active(ban) then
      if self.log then self.log:info("banned player %s joined; kicking", id) end
      self:start_kick(e, ban.reason or "you are banned from this server", nil)
      -- Refused at the door: Takaro never hears of this visit (no connect, so no disconnect either).
      if not rec.announced then rec.refused = true end
    end
    if not rec.announced and not rec.refused and (pawn or now - rec.firstSeen >= M.ANNOUNCE_GRACE_MS) then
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
  if not self:game_state() then return { ok = true, value = { connectable = false, reason = "the game state was not found" } } end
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
  local pawn = self:pawn_of(e.ps)
  if not pawn then return { ok = false, reason = "player has no character in the world (loading or dead)" } end
  local pos, rot = { X = params.x, Y = params.y, Z = params.z }, { Pitch = 0, Yaw = 0, Roll = 0 }
  local ok, res = pcall(function() return pawn:K2_TeleportTo(pos, rot) end)
  if not ok then return { ok = false, reason = "game_error: teleport failed: " .. tostring(res) } end
  if res == false then return { ok = false, reason = "game_error: the game refused the teleport (blocked spot?)" } end
  -- The client owns its movement: without the game's own ClientTeleport RPC its next move puts the character back.
  local okC, errC = pcall(function() pawn:ClientTeleport(pos, rot) end)
  if not okC then return { ok = false, reason = "game_error: client teleport failed: " .. tostring(errC) } end
  self.lastPos[params.gameId] = { x = params.x, y = params.y, z = params.z }
  return { ok = true }
end

-- ---------------------------------------------------------------- messages

-- One chat line in a player's chat window, with our own sender name (the Global channel).
function Game:chat_to(pc, text, senderName)
  local ok, err = pcall(function()
    local m = pc.MessengerComponent
    if not valid(m) then error("the player has no messenger component") end
    m:ClientAddTextChatMessage(M.CHAT_CHANNEL_GLOBAL, { Name = senderName or "" }, text)
  end)
  if not ok then return false, "game_error: " .. tostring(err) end
  return true
end

function Game:system_chat(text, senderName, recipientGameId)
  if not self:world_loaded() then return false, "world is not loaded" end
  if recipientGameId then
    local e = self:entry(recipientGameId)
    if not e then return false, "player is offline" end
    return self:chat_to(e.pc, text, senderName)
  end
  local sent, lastErr = 0, nil
  for _, e in pairs(self:scan_players()) do
    local ok, why = self:chat_to(e.pc, text, senderName)
    if ok then sent = sent + 1 else lastErr = why end
  end
  if sent == 0 and lastErr then return false, lastErr end
  return true
end

function Game:send_message(params)
  local ok, why = self:system_chat(params.message, params.senderName, params.recipientGameId)
  if not ok then return { ok = false, reason = why } end
  return { ok = true }
end

-- ---------------------------------------------------------------- catalogues

M.CATALOG_RETRY_MS = 5000
M.CATALOG_STEADY_MS = 10000
M.RF_CLASS_DEFAULT_OBJECT = 0x10

-- The default objects of every class derived from base (one native object search).
function Game:default_objects_of(base)
  local F = self.env.FindObjects
  if type(F) ~= "function" then return nil, "FindObjects is missing" end
  -- FindObjects(NumObjectsToFind, Class, ObjectShortName, RequiredFlags, BannedFlags, bExactClass)
  local ok, found = pcall(F, 0, base, nil, M.RF_CLASS_DEFAULT_OBJECT, 0, false)
  if not ok then return nil, tostring(found) end
  return items_of(found)
end

-- True when one of the default objects belongs to a Blueprint class (not only the native base class).
function M.has_blueprint(cdos)
  for _, cdo in ipairs(cdos) do
    local ok, full = pcall(function() return cdo:GetClass():GetFullName() end)
    if ok and type(full) == "string" and full:find("^BlueprintGeneratedClass ") then return true end
  end
  return false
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
    local items, e1 = self:default_objects_of(item)
    local chars, e2 = self:default_objects_of(char)
    if not items or #items == 0 then why = "no item classes found" .. (e1 and (": " .. e1) or "")
    elseif chars and not M.has_blueprint(chars) then
      -- The creature Blueprints load with the map, after the game mode exists: a catalogue read before that has
      -- no creatures (and may miss items).
      why = "the creature classes are not loaded yet"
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

-- One default object: a Blueprint item class with a player-facing name, or a named creature class. Class names are
-- not unique (a tech-tree entry can share an item's name), so an item is stored with its full class path.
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
    local ok, name = pcall(function() return str(cdo.Name) end)
    if not ok or not M.real_text(name) then c.skipped = c.skipped + 1 return end
    local okD, desc = pcall(function() return str(cdo.Description) end)
    local e = { code = code, name = util.trim(name), path = path,
      description = okD and M.real_text(desc) and util.trim((desc:gsub("[\r\n]+", " "))) or nil }
    c.items[#c.items + 1] = e
    c.byCode[code] = e
  else
    if c.entityByCode[code] then return end
    local ok, name = pcall(function() return str(cdo.Name) end)
    if not ok or not M.real_text(name) then return end
    local e = { code = code, name = util.trim(name), type = "friendly" }
    c.entities[#c.entities + 1] = e
    c.entityByCode[code] = e
  end
end

-- Same display name for several classes (variants): the shortest code keeps the plain name, the others get their
-- code after it so every catalogue name is unique.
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
    if valid(entry.cdo) then pcall(self.catalog_class, self, entry) else c.gone = (c.gone or 0) + 1 end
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
    self.log:info("catalogues: %d items (%d without a player-facing name left out), %d creatures, %d ms%s",
      #c.items, c.skipped, #c.entities, self:now_ms() - c.startedAt,
      c.gone and string.format(" (%d class objects gone while reading)", c.gone) or "")
  end
end

-- The creature Blueprints can be replaced while the map finishes loading, after the catalogue read them. A catalogue
-- with no creatures re-reads just the creature classes every 30 s (49 classes, a few ms), up to 10 times.
M.ENTITY_RETRY_MS = 30000
M.ENTITY_RETRIES = 10
function Game:retry_entities(now)
  local c = self.catalog
  if not c or c.state ~= "done" or #c.entities > 0 or (c.entityTries or 0) >= M.ENTITY_RETRIES then return end
  if now < (c.nextEntityTry or 0) then return end
  c.entityTries = (c.entityTries or 0) + 1
  c.nextEntityTry = now + M.ENTITY_RETRY_MS
  local base = self:static(M.UE.CharacterBase)
  local chars = base and self:default_objects_of(base)
  for _, cdo in ipairs(chars or {}) do
    if valid(cdo) then pcall(self.catalog_class, self, { kind = "entity", cdo = cdo }) end
  end
  M.disambiguate(c.entities)
  if #c.entities > 0 and self.log then self.log:info("catalogues: %d creatures (re-read)", #c.entities) end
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

function Game:list_locations() return { ok = false, reason = "Bellwright has no named location list on the server" } end

function Game:item_name(code)
  local e = self.catalog and self.catalog.byCode[code]
  return e and e.name or nil
end

-- ---------------------------------------------------------------- inventory / give

-- Equipment slot values read (EMistEquipmentSlot: weapons 0-3, armour from 4; 20 leaves room for new slots).
M.EQUIPMENT_SLOTS = 20

-- The containers a character carries: the bag and the equipment container.
function Game:containers_of(pawn)
  local out = {}
  local okB, bag = pcall(function() return pawn.InventoryContainerComponent end)
  if okB and valid(bag) then out[#out + 1] = bag end
  local okE, gear = pcall(function() return pawn.EquipmentComponent.EquipmentContainer end)
  if okE and valid(gear) then out[#out + 1] = gear end
  return out
end

-- The item code and name of an item template (a class default object).
function Game:template_info(t)
  if not valid(t) then return nil end
  local ok, full = pcall(function() return t:GetClass():GetFullName() end)
  if not ok then return nil end
  local code = M.class_code(full)
  if code == "" then return nil end
  local okN, name = pcall(function() return str(t.Name) end)
  return code, self:item_name(code) or (okN and M.real_text(name) and util.trim(name)) or code
end

-- { [code] = { code, name, amount } } and the same entries in order, of everything the character carries;
-- or nil, reason.
function Game:read_inventory(pawn)
  local containers = self:containers_of(pawn)
  if #containers == 0 then return nil, "inventory is not loaded" end
  local byCode, order = {}, {}
  for _, c in ipairs(containers) do
    local ok, err = pcall(function()
      for _, slot in ipairs(items_of(c.Slots)) do
        local n = tonumber(slot.Count) or 0
        if n > 0 then
          local code, name = self:template_info(slot.Item.Template)
          if code then
            local e = byCode[code]
            if e then e.amount = e.amount + n else
              e = { code = code, name = name, amount = n }
              byCode[code] = e
              order[#order + 1] = e
            end
          end
        end
      end
    end)
    if not ok then return nil, "inventory read failed: " .. tostring(err) end
  end
  -- Worn armour, weapons and tools sit in the equipment slots, one item each (MistEquipmentComponent:GetItemForSlot).
  local okE, eq = pcall(function() return pawn.EquipmentComponent end)
  if okE and valid(eq) then
    for slot = 0, M.EQUIPMENT_SLOTS - 1 do
      local okT, t = pcall(function() return eq:GetItemForSlot(slot).Template end)
      local code, name
      if okT then code, name = self:template_info(t) end
      if code then
        local e = byCode[code]
        if e then e.amount = e.amount + 1 else
          e = { code = code, name = name, amount = 1 }
          byCode[code] = e
          order[#order + 1] = e
        end
      end
    end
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

-- The item class of a catalogue entry, checked to be a MistItemTemplate: a class of the same name that is not an
-- item (a tech-tree entry) crashes the server when handed to the inventory.
function Game:item_class(it)
  local cls = self:static(it.path)
  local base = self:static(M.UE.ItemBase)
  if not cls or not base then return nil end
  local ok, yes = pcall(function() return cls:GetCDO():IsA(base) end)
  if ok and yes == true then return cls end
  return nil
end

function Game:give_item(params)
  if not self:catalogs_done() then return { ok = false, reason = "item catalogue is still being built" } end
  local it = self:find_item(params.item)
  if not it then return { ok = false, reason = "not_found: unknown item '" .. params.item .. "'" } end
  if params.amount > M.MAX_GIVE then return { ok = false, reason = "invalid_args: amount is above " .. M.MAX_GIVE } end
  local e = self:entry(params.gameId)
  if not e then return { ok = false, reason = "player is offline" } end
  local pawn = self:pawn_of(e.ps)
  if not pawn or char_state(pawn) == M.STATE_DEAD then
    return { ok = false, reason = "game_error: player is loading or dead; try again after the respawn" }
  end
  local cls = self:item_class(it)
  if not cls then return { ok = false, reason = "game_error: " .. it.path .. " is not an item class" } end
  local okB, bag = pcall(function() return pawn.InventoryContainerComponent end)
  if not okB or not valid(bag) then return { ok = false, reason = "game_error: the player's bag is not loaded" } end
  local before = self:read_inventory(pawn)
  local ok, res = pcall(function() return pawn:AddItemOfClass(cls, params.amount, bag) end)
  if not ok then return { ok = false, reason = "game_error: " .. tostring(res) } end
  local after = self:read_inventory(pawn)
  local added
  if before and after then
    local had = before[it.code] and before[it.code].amount or 0
    local has = after[it.code] and after[it.code].amount or 0
    added = has - had
  end
  if (added and added <= 0) or (not added and res == false) then
    return { ok = false, reason = "game_error: the game added nothing (bag full?)" }
  end
  if added and added < params.amount then
    -- A short delivery is an error, so a shop order is not marked complete; the reason says what did arrive.
    return { ok = false, reason = string.format("game_error: bag full: gave %d of %d x %s, %d not delivered",
      added, params.amount, it.name, params.amount - added) }
  end
  return { ok = true, value = string.format("gave %d x %s", params.amount, it.name) }
end

-- ---------------------------------------------------------------- moderation

-- Loads takaro-bans.json. A file that exists but cannot be read or parsed is copied aside and never overwritten:
-- ban, unban and listBans then answer an error (bansBroken) until it is fixed and the server restarted, so a damaged
-- file never turns into an empty ban list that Takaro prunes or the next ban overwrites.
function Game:load_bans()
  self.bans = {}
  self.bansBroken = nil
  if not self.fs then return end
  local path = self.dir .. "/" .. M.BANS_FILE
  local text, err, code = self.fs.read(path)
  if not text then
    if err == nil or code == 2 then return end -- no file yet: no bans
    self.bansBroken = string.format("%s cannot be read (%s)", M.BANS_FILE, tostring(err))
  else
    local ok, list = pcall(json.decode, text)
    if not (ok and util.is_array(list)) then
      local copy = path .. ".unreadable-" .. os.time()
      local copied = self.fs.write(copy, text) == true
      self.bansBroken = string.format("%s is not a valid ban list (%s)", M.BANS_FILE,
        copied and ("copied to " .. copy) or "a copy could not be written")
    else
      for _, b in ipairs(list) do
        if type(b) == "table" and util.opt_string(b.gameId) then self.bans[b.gameId] = b end
      end
    end
  end
  if self.bansBroken and self.log then
    self.log:error("%s; bans are not loaded and the file is left as it is: fix or remove it, then restart", self.bansBroken)
  end
end

-- The error ban, unban and listBans answer while takaro-bans.json could not be loaded; nil when it loaded.
function Game:bans_unavailable()
  if not self.bansBroken then return nil end
  return { ok = false, reason = "game_error: " .. self.bansBroken .. "; fix or remove it, then restart the server" }
end

-- Writes takaro-bans.json; true when it was written.
function Game:save_bans()
  if not self.fs then return true end
  local list = {}
  for _, b in pairs(self.bans) do
    list[#list + 1] = { gameId = b.gameId, account = b.account, name = b.name, reason = b.reason, expiresAt = b.expiresAt }
  end
  table.sort(list, function(a, b) return a.gameId < b.gameId end)
  local ok = self.fs.write(self.dir .. "/" .. M.BANS_FILE, json.encode(list)) == true
  self.bansUnsaved = not ok or nil
  if not ok and self.log then self.log:error("cannot write %s", M.BANS_FILE) end
  return ok
end

local function days_from_civil(y, mo, d)
  local yy = mo <= 2 and y - 1 or y
  local era = (yy >= 0 and yy or yy - 399) // 400
  local yoe = yy - era * 400
  local doy = (153 * (mo + (mo > 2 and -3 or 9)) + 2) // 5 + d - 1
  local doe = yoe * 365 + yoe // 4 - yoe // 100 + doy
  return era * 146097 + doe - 719468
end

local function days_in_month(y, mo)
  if mo == 2 then return (y % 4 == 0 and (y % 100 ~= 0 or y % 400 == 0)) and 29 or 28 end
  return (mo == 4 or mo == 6 or mo == 9 or mo == 11) and 30 or 31
end

-- ISO 8601 (UTC) -> Unix seconds without os.time (which cannot represent Takaro's permanent-ban date 3021-01-01 on
-- Windows). nil when unparsable. Lenient: reads the ban file; banPlayer checks dates with parse_expiry.
function M.iso_to_epoch(s)
  local y, mo, d, h, mi, se = tostring(s or ""):match("^(%d%d%d%d)%-(%d%d)%-(%d%d)T?(%d?%d?):?(%d?%d?):?(%d?%d?)")
  if not y then return nil end
  return days_from_civil(tonumber(y), tonumber(mo), tonumber(d)) * 86400
    + (tonumber(h) or 0) * 3600 + (tonumber(mi) or 0) * 60 + (tonumber(se) or 0)
end

-- Unix seconds -> "YYYY-MM-DDTHH:MM:SS.000Z", without os.date (Windows' gmtime stops at year 3000).
function M.epoch_to_iso(t)
  local days, secs = t // 86400, t % 86400
  local z = days + 719468
  local era = (z >= 0 and z or z - 146096) // 146097
  local doe = z - era * 146097
  local yoe = (doe - doe // 1460 + doe // 36524 - doe // 146096) // 365
  local doy = doe - (365 * yoe + yoe // 4 - yoe // 100)
  local mp = (5 * doy + 2) // 153
  local d = doy - (153 * mp + 2) // 5 + 1
  local mo = mp < 10 and mp + 3 or mp - 9
  local y = yoe + era * 400 + (mo <= 2 and 1 or 0)
  return string.format("%04d-%02d-%02dT%02d:%02d:%02d.000Z", y, mo, d, secs // 3600, secs % 3600 // 60, secs % 60)
end

-- banPlayer's expiresAt: a full ISO 8601 date-time ("2027-01-31T12:00:00Z", "...+05:00", fractions allowed; no zone
-- = UTC) or a plain date. Returns Unix seconds in UTC, or nil when the text is not a real date.
function M.parse_expiry(s)
  if type(s) ~= "string" then return nil end
  local y, mo, d, rest = s:match("^(%d%d%d%d)%-(%d%d)%-(%d%d)(.*)$")
  if not y then return nil end
  y, mo, d = tonumber(y), tonumber(mo), tonumber(d)
  if mo < 1 or mo > 12 or d < 1 or d > days_in_month(y, mo) then return nil end
  local h, mi, se, offset = 0, 0, 0, 0
  if rest ~= "" then
    local hh, mm, tail = rest:match("^[Tt ](%d%d):(%d%d)(.*)$")
    if not hh then return nil end
    h, mi = tonumber(hh), tonumber(mm)
    local ss, tail2 = tail:match("^:(%d%d)(.*)$")
    if ss then
      se, tail = tonumber(ss), tail2
      tail = tail:gsub("^[%.,]%d+", "", 1)
    end
    if tail == "Z" or tail == "z" or tail == "" then
      offset = 0
    else
      local sign, oh, om = tail:match("^([%+%-])(%d%d):?(%d%d)$")
      if not sign then return nil end
      oh, om = tonumber(oh), tonumber(om)
      if oh > 23 or om > 59 then return nil end
      offset = (oh * 3600 + om * 60) * (sign == "-" and -1 or 1)
    end
    if h > 23 or mi > 59 or se > 60 then return nil end
  end
  return days_from_civil(y, mo, d) * 86400 + h * 3600 + mi * 60 + se - offset
end

-- Seconds since the Unix epoch, now (UTC).
function Game:epoch_now()
  if self.env.epoch_now then return self.env.epoch_now() end
  return os.time()
end

function Game:ban_active(b, nowEpoch)
  local at = b.expiresAt and M.iso_to_epoch(b.expiresAt)
  return not at or at > (nowEpoch or os.time())
end

-- Disconnects a player: the reason first as a chat line (the game shows only "connection lost"), then
-- ServerKickPlayer on their controller a moment later (check_kicks). done(result) once they are gone.
function Game:start_kick(e, reason, done)
  local id = e.player.gameId
  local r = reason and util.trim(tostring(reason)) or ""
  self:chat_to(e.pc, "You are being disconnected" .. (r ~= "" and (": " .. r) or "."), chatname.resolve(nil, self.cfg.serverChatName))
  local now = self:now_ms()
  self.kicks[id] = { at = now + M.KICK_NOTICE_MS, deadline = now + M.KICK_NOTICE_MS + M.KICK_CHECK_MS, done = done }
  if self.log then self.log:info("kicking %s (%s)", id, r ~= "" and r or "no reason") end
end

function Game:kick_now(id)
  local e = self:scan_players()[id]
  if not e then return true end
  local ok, err = pcall(function() e.pc:ServerKickPlayer(e.ps) end)
  if not ok then return false, tostring(err) end
  return true
end

function Game:check_kicks(now)
  for id, k in pairs(self.kicks) do
    if k.at and now >= k.at then
      k.at = nil
      local ok, why = self:kick_now(id)
      if not ok then
        self.kicks[id] = nil
        if k.done then k.done({ ok = false, reason = "game_error: kick failed: " .. tostring(why) }) end
      end
    end
    if self.kicks[id] and not k.at then
      if not self.online[id] then
        self.kicks[id] = nil
        if k.done then k.done({ ok = true }) end
      elseif now >= k.deadline then
        self.kicks[id] = nil
        if k.done then k.done({ ok = false, reason = "game_error: the player is still connected after the kick" }) end
      end
    end
  end
end

function Game:kick_player(params, done)
  local e = self:entry(params.gameId)
  if not e then return { ok = false, reason = "player is offline" } end
  self:start_kick(e, params.reason, done)
  return nil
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

-- params.expiresAt: nil (permanent) or a UTC ISO date-time checked by banPlayer. A ban that already ended is a
-- success with nothing applied, like Takaro's own view of it.
function Game:ban_player(params, done)
  local broken = self:bans_unavailable()
  if broken then return broken end
  local account = self:account_for(params.gameId)
  if not account then return { ok = false, reason = "not_found: no Bellwright account known for " .. params.gameId } end
  local untilEpoch = params.expiresAt and M.iso_to_epoch(params.expiresAt)
  if params.expiresAt and not untilEpoch then
    return { ok = false, reason = "invalid_args: expiresAt must be an ISO 8601 date" }
  end
  if untilEpoch and untilEpoch <= self:epoch_now() then
    if self.log then self.log:info("ban of %s already ended at %s; nothing to apply", params.gameId, params.expiresAt) end
    return { ok = true }
  end
  local rec = self.online[params.gameId]
  local previous = self.bans[params.gameId]
  self.bans[params.gameId] = { gameId = params.gameId, account = account, reason = params.reason,
    expiresAt = params.expiresAt, name = (rec and rec.player.name) or params.name }
  if not self:save_bans() then
    self.bans[params.gameId] = previous
    self:save_bans()
    return { ok = false, reason = "game_error: the ban could not be saved to " .. M.BANS_FILE }
  end
  local e = self:entry(params.gameId)
  if e then
    self:start_kick(e, params.reason or "banned", function(res)
      if res.ok then done({ ok = true }) else
        done({ ok = false, reason = "the ban is stored, but " .. tostring(res.reason) })
      end
    end)
    return nil
  end
  return { ok = true }
end

function Game:unban_player(params)
  local broken = self:bans_unavailable()
  if broken then return broken end
  local previous = self.bans[params.gameId]
  if previous then
    self.bans[params.gameId] = nil
    if not self:save_bans() then
      self.bans[params.gameId] = previous
      self:save_bans()
      return { ok = false, reason = "game_error: the unban could not be saved to " .. M.BANS_FILE }
    end
  end
  return { ok = true }
end

-- The bans this connector holds (the game keeps no ban list a mod can read).
function Game:list_bans()
  local broken = self:bans_unavailable()
  if broken then return broken end
  local out = {}
  for id, b in pairs(self.bans) do
    local p = M.player_of_account(b.account or id, b.name) or { gameId = id, name = b.name or id }
    out[#out + 1] = { player = p, reason = b.reason, expiresAt = b.expiresAt }
  end
  table.sort(out, function(a, b) return a.player.gameId < b.player.gameId end)
  return { ok = true, value = out }
end

-- Timed bans: expired ones are dropped (also ones that expired while the server was down).
function Game:maintain_bans(nowEpoch)
  local changed = false
  for id, b in pairs(self.bans) do
    if not self:ban_active(b, nowEpoch) then
      self.bans[id] = nil
      changed = true
      if self.log then self.log:info("ban of %s expired; lifted", id) end
    end
  end
  -- A save that failed earlier (file locked or read-only) is retried here.
  if (changed or self.bansUnsaved) and not self.bansBroken then self:save_bans() end
end

-- ---------------------------------------------------------------- admin port / console / shutdown

-- Runs one command on the server's admin port (native worker thread); done(state, text) on the game thread.
function Game:admin(cmd, done)
  local start = self.env.admin_start
  if type(start) ~= "function" then return false, "game_error: the native admin client is not loaded" end
  local id, why = start(cmd)
  if not id then return false, "game_error: " .. tostring(why) end
  self.adminJobs[id] = { deadline = self:now_ms() + M.ADMIN_ANSWER_MS, done = done }
  return true
end

function Game:check_admin(now)
  local result = self.env.admin_result
  for id, j in pairs(self.adminJobs) do
    local state, text = "unknown", nil
    if type(result) == "function" then state, text = result(id) end
    if state ~= "pending" then
      self.adminJobs[id] = nil
      j.done(state, state == "unknown" and "the admin result was lost" or text)
    elseif now >= j.deadline then
      self.adminJobs[id] = nil
      j.done("failed", "the server's admin port did not answer in time")
    end
  end
end

-- The admin port's answer line ({"id":1,"ok":true,"result":{...}}) -> ok, result or error text.
function M.admin_answer(text)
  local ok, msg = pcall(json.decode, tostring(text or ""))
  if not ok or type(msg) ~= "table" then return false, "unreadable answer: " .. tostring(text) end
  if msg.ok == true then return true, msg.result end
  return false, tostring(msg.error or msg.message or text)
end

function Game:execute_command(params, done)
  local cmd = util.trim(params.command)
  local verb, rest_ = cmd:match("^(%S+)%s*(.-)$")
  verb = (verb or ""):lower()
  if verb == "say" or verb == "broadcast" then
    if rest_ == "" then return { ok = false, reason = "invalid_args: " .. verb .. " <message>" } end
    local ok, why = self:system_chat(rest_, chatname.resolve(nil, self.cfg.serverChatName), nil)
    if not ok then return { ok = false, reason = why } end
    return { ok = true, value = "sent: " .. rest_ }
  elseif verb == "players" then
    self:update_presence()
    local lines = {}
    for _, p in ipairs(self:online_list()) do lines[#lines + 1] = p.name .. " (" .. (p.platformId or p.gameId) .. ")" end
    return { ok = true, value = #lines == 0 and "no players online" or table.concat(lines, "\n") }
  elseif verb == "save" or verb == "status" then
    local started, why = self:admin(verb == "save" and "saveworld" or "status", function(state, text)
      if state ~= "done" then
        done({ ok = false, reason = "game_error: " .. tostring(text or "the admin port did not answer") })
        return
      end
      local okA, res = M.admin_answer(text)
      if not okA then done({ ok = false, reason = "game_error: " .. tostring(res) }) return end
      if verb == "save" then
        if type(res) == "table" and res.saved == true then done({ ok = true, value = "world saved" })
        else done({ ok = false, reason = "game_error: the server did not confirm the save" }) end
      else
        done({ ok = true, value = json.encode(res) })
      end
    end)
    if not started then return { ok = false, reason = why } end
    return nil
  end
  return { ok = false, reason = "unsupported: '" .. verb .. "' is not a connector command (say, broadcast, players, save, status)" }
end

function Game:shutdown(_params, done)
  local started, why = self:admin("shutdown", function(state, text)
    local okA, res = false, text
    if state == "done" then okA, res = M.admin_answer(text) end
    if not okA then
      done({ ok = false, reason = "game_error: shutdown refused: " .. tostring(res) })
      return
    end
    -- The connector stops with the server, so the leaves are sent now. Presence stops too: the engine keeps the
    -- players connected for a few seconds more, and a scan would announce them again.
    self.shuttingDown = true
    for id, rec in pairs(self.online) do
      if rec.announced and self.events then self.events:player_disconnected(rec.player) end
      self.online[id] = nil
    end
    done({ ok = true })
  end)
  if not started then return { ok = false, reason = why } end
  return nil
end

-- The running game build: the project version the game ships (UGeneralProjectSettings.ProjectVersion).
function Game:game_version()
  local okP, project = pcall(function()
    local settings = self:static("/Script/EngineSettings.Default__GeneralProjectSettings")
    return settings and str(settings.ProjectVersion) or nil
  end)
  if not okP then project = nil end
  if self.log and not self.versionLogged and project then
    self.versionLogged = true
    self.log:info("game version: ProjectVersion=%s", tostring(project))
  end
  if type(project) == "string" and util.trim(project) ~= "" and util.trim(project) ~= "1.0.0.0" then
    return { ok = true, value = util.trim(project) }
  end
  return { ok = false }
end

-- ---------------------------------------------------------------- events

-- The player behind a PlayerState, a controller, a character, or an actor they own.
function Game:player_of_any(actor, depth)
  if not valid(actor) then return nil end
  local function from_state(ps)
    local account = self:account_of(ps)
    local p = account and M.player_of_account(account)
    if not p then return nil end
    local rec = self.online[p.gameId]
    return rec and rec.player or p
  end
  local direct = from_state(actor)
  if direct then return direct end
  local ok, ps = pcall(function() return actor.PlayerState end)
  if ok and valid(ps) then
    local p = from_state(ps)
    if p then return p end
  end
  local okC, ctl = pcall(function() return actor:GetController() end)
  if okC and valid(ctl) then
    local okP, ps2 = pcall(function() return ctl.PlayerState end)
    if okP and valid(ps2) then
      local p = from_state(ps2)
      if p then return p end
    end
  end
  if (depth or 0) < 2 then
    local okO, o = pcall(function() return actor:GetOwner() end)
    if okO and valid(o) then return self:player_of_any(o, (depth or 0) + 1) end
  end
  return nil
end

-- Chat lines that carry a secret (an admin password typed in chat) are never forwarded or logged.
function M.secret_chat(text)
  local first = (util.trim(tostring(text or "")):match("^(%S+)") or ""):lower()
  return first:find("password", 1, true) ~= nil
end

-- ServerTextChat(Channel, Text) on the messenger component of the chatting player's controller.
function Game:on_chat(ctx, _channel, message)
  local ok, err = pcall(function()
    local comp = ctx:get()
    local text = str(message:get())
    if not text or util.trim(text) == "" or M.secret_chat(text) then return end
    local pc = comp:GetOwner()
    local p = self:player_of_any(pc)
    if not p then return end
    self.stats.chat = self.stats.chat + 1
    if self.events then self.events:chat_message({ player = p, msg = text, channel = "global" }) end
  end)
  if not ok and self.log then self.log:error("chat hook: %s", tostring(err)) end
end

-- What hit a character last: { attacker = actor or nil, weaponType = object or nil }.
function Game:last_hit(victim)
  local out = {}
  pcall(function()
    local h = victim.LastHitInfo
    local src = h.DamageSource
    for _, a in ipairs({ function() return src.InstigatorPawn end, function() return src.InstigatorController end,
      function() return src.CauserActor end }) do
      local okA, o = pcall(a)
      if okA and valid(o) then out.attacker = o break end
    end
    local okW, wt = pcall(function() return h.HitActorWeaponType end)
    if okW and valid(wt) then out.weaponType = wt end
  end)
  if not out.attacker then
    local okK, k = pcall(function() return victim.KillInstigator end)
    if okK and valid(k) then out.attacker = k end
  end
  return out
end

-- The name of the weapon a character holds (main hand first), or nil.
function Game:held_weapon(pawn)
  if not valid(pawn) then return nil end
  for _, hand in ipairs({ 0, 1 }) do
    local ok, name = pcall(function()
      local it = pawn.EquipmentComponent:GetItemInHand(hand)
      local code, n = self:template_info(it.Template)
      return code and n or nil
    end)
    if ok and M.real_text(name) then return name end
  end
  return nil
end

function Game:weapon_name(killerPawn, weaponType)
  local held = self:held_weapon(killerPawn)
  if held then return held end
  if valid(weaponType) then
    local ok, n = pcall(function() return str(weaponType:GetFName():ToString()) end)
    if ok and M.real_text(n) then return n end
  end
  return M.BARE_HANDS
end

function Game:creature_name(actor)
  local okC, full = pcall(function() return actor:GetClass():GetFullName() end)
  local code = okC and M.class_code(full) or nil
  local e = code and self.catalog and self.catalog.entityByCode and self.catalog.entityByCode[code]
  if e then return e.name end
  local okN, name = pcall(function() return str(actor.Name) end)
  if okN and M.real_text(name) then return util.trim(name) end
  return code
end

M.DEATH_POLL_MS = 250
M.KILL_DEDUP_MS = 5000

-- Player deaths: the State of each online player's character, polled (4 = Dead). A player who joins dead is not
-- reported; each new death is reported once.
function Game:poll_deaths()
  for _, rec in pairs(self.online) do
    local pawn = rec.pawn
    if valid(pawn) then
      local dead = char_state(pawn) == M.STATE_DEAD
      if dead and rec.dead == false then self:player_died(rec, pawn) end
      rec.dead = dead
    else
      rec.dead = nil
    end
  end
end

function Game:player_died(rec, pawn)
  local victim = rec.player
  local hit = self:last_hit(pawn)
  local attacker
  local kp = hit.attacker and self:player_of_any(hit.attacker)
  if kp and kp.gameId ~= victim.gameId then attacker = kp end
  self.stats.deaths = self.stats.deaths + 1
  if self.events then
    self.events:player_death({ player = victim, attacker = attacker, position = self:actor_location(pawn) })
  end
end

-- A creature or NPC died: entity-killed when a player dealt the blow. Player characters are left to poll_deaths.
function Game:on_character_dead(victim)
  if not valid(victim) then return end
  local base = self:static(M.UE.PlayerClass)
  local okP, isPlayer = pcall(function() return base and victim:IsA(base) end)
  if okP and isPlayer then return end
  local hit = self:last_hit(victim)
  local kp = hit.attacker and self:player_of_any(hit.attacker)
  if not kp then
    if self.log then self.log:debug("a character died with no player behind the blow") end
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
    local rec = self.online[kp.gameId]
    local killerPawn = rec and rec.pawn
    self.events:entity_killed({ player = kp, entity = entity, weapon = self:weapon_name(killerPawn, hit.weaponType) })
  end
end

function Game:find_path(path)
  if not path or path == "" then return nil end
  local ok, o = pcall(self.env.StaticFindObject, path)
  return ok and valid(o) and o or nil
end

-- Starts the native ProcessEvent watch on MistCharacter:ReceiveStateChanged, recording only NewState = Dead.
function Game:watch_deaths()
  local env = self.env
  if type(env.watch_event) ~= "function" then return false, "the native event watch is missing" end
  local fn = self:static(M.UE.StateEvent)
  if not fn then return false, M.UE.StateEvent .. " was not found" end
  local offs = {}
  pcall(function()
    fn:ForEachProperty(function(p) offs[str(p:GetFName():ToString())] = tonumber(p:GetOffset_Internal()) end)
  end)
  if not offs.NewState then return false, M.UE.StateEvent .. " has no NewState parameter" end
  return env.watch_event(fn:GetAddress(), M.UE.StateEvent, -1, -1, "dead", offs.NewState, M.STATE_DEAD)
end

-- What the native watch saw since the last tick: "tag\tcontext\t\t" path names per line.
function Game:drain_watch()
  local text = self.env.take_events()
  if type(text) ~= "string" or text == "" then return end
  for line in text:gmatch("[^\n]+") do
    local tag, v = line:match("^([^\t]*)\t([^\t]*)")
    if self.log then self.log:debug("watch %s: %s", tostring(tag), tostring(v)) end
    local ok, err = pcall(function()
      if tag == "dead" then self:on_character_dead(self:find_path(v)) end
    end)
    if not ok and self.log then self.log:error("game event: %s", tostring(err)) end
  end
end

function Game:start_events(events)
  self.events = events
  local R = self.env.RegisterHook
  if type(R) ~= "function" then return { ok = false, reason = "RegisterHook is missing" } end
  local installed, failed = {}, {}
  local okH, errH = pcall(R, M.UE.ChatHook, function(ctx, channel, message) self:on_chat(ctx, channel, message) end)
  if okH then installed[#installed + 1] = M.UE.ChatHook
  else failed[#failed + 1] = M.UE.ChatHook .. " (" .. tostring(errH) .. ")" end
  local okW, why = self:watch_deaths()
  if okW then
    self.watching = true
    installed[#installed + 1] = M.UE.StateEvent .. " (ProcessEvent watch)"
  else
    failed[#failed + 1] = M.UE.StateEvent .. " (" .. tostring(why) .. ")"
  end
  if self.log then
    self.log:info("hooks installed: %d%s", #installed, #failed > 0 and ("; FAILED: " .. table.concat(failed, ", ")) or "")
  end
  if #failed > 0 then return { ok = false, reason = table.concat(failed, ", ") } end
  return { ok = true }
end

-- ---------------------------------------------------------------- tick

function Game:tick(now)
  local t0 = self:now_us()
  if next(self.adminJobs) then self:check_admin(now) end
  if self.watching then self:drain_watch() end
  if self:world_loaded() then
    if now >= self.nextPresence and not self.shuttingDown then
      self.nextPresence = now + M.PRESENCE_MS
      self:update_presence()
    end
    if next(self.kicks) then self:check_kicks(now) end
    if now >= (self.nextDeathPoll or 0) and not self.shuttingDown then
      self.nextDeathPoll = now + M.DEATH_POLL_MS
      self:poll_deaths()
    end
    -- The map finishes loading after the game mode exists, with a long game-thread stall, and replaces class
    -- objects on the way: a catalogue read before that misses about a third of the items. Read it once the game
    -- thread has been steady (no tick gap over 1 s) for CATALOG_STEADY_MS.
    if self.lastTick and now - self.lastTick > 1000 then self.steadySince = now end
    self.steadySince = self.steadySince or now
    if not self.catalog and now - self.steadySince >= M.CATALOG_STEADY_MS then self:catalog_start(now) end
    if self.catalog and self.catalog.state == "building" then self:catalog_step(M.CATALOG_BUDGET_US) end
    if self.catalog and self.catalog.state == "done" then self:retry_entities(now) end
    if not self.nextBanCheck or now >= self.nextBanCheck then
      self.nextBanCheck = now + 10000
      self:maintain_bans(os.time())
    end
    self.lastTick = now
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
  "reachability", "list_players", "get_player", "get_player_location", "get_player_inventory",
  "list_items", "list_entities", "list_locations", "list_bans", "execute_command", "send_message", "give_item",
  "teleport_player", "kick_player", "ban_player", "unban_player", "shutdown",
}

M.Game = Game
return M
