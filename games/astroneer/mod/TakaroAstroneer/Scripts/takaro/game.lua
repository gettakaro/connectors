-- Game adapter for the Astroneer dedicated server (AstroServer-Win64-Shipping.exe), through UE4SS reflection.
-- The only module that touches the game. Everything runs on the game thread (app tick, ~10 Hz).
--
-- Astroneer facts this file relies on (dedicated server 1.45.1.0):
--  * players: one AstroPlayerController per connection; AAstroPlayerState carries the name and the platform.
--  * the server's own player registry (PlayerGuid, name, category, in game) is answered by its remote console
--    command DSListPlayers; current builds keep UAstroServerSettings.PlayerProperties empty while the server runs,
--    so the connector asks the console (native worker thread, never the game thread) and still reads
--    PlayerProperties for builds that fill it. A ban is the category Blacklisted, which the game itself refuses at
--    join, and Unlisted lifts it.
--  * UAstroServerCommExecutor (one per game instance) runs the server's admin commands in process: kick by guid,
--    set category, save, shutdown.
--  * items are UItemType classes with a display name (Name) and a PickupActor class that is spawned in the world.
--  * Astroneer has no text chat: messages from Takaro are shown as a notification on the player's screen.
local json = require("takaro.json")
local util = require("takaro.util")
local chatname = require("takaro.chatname")

local M = {}

M.UE = {
  PlayerController = "AstroPlayerController",
  GameMode = "AstroGameMode",
  Executor = "AstroServerCommExecutor",
  Settings = "/Script/Astro.Default__AstroServerSettings",
  ItemType = "/Script/Astro.ItemType",
  GameplayStatics = "/Script/Engine.Default__GameplayStatics",
  SlotsComponent = "/Script/Astro.SlotsComponent",
  KismetSystem = "/Script/Engine.Default__KismetSystemLibrary",
  KismetText = "/Script/Engine.Default__KismetTextLibrary",
}

M.PLATFORMS = { [1] = "steam", [2] = "xbox", [3] = "psn", [4] = "switch" }
M.CATEGORY = { Pending = 0, Unlisted = 1, Blacklisted = 2, DeadListed = 3, Whitelisted = 4, Admin = 5, Owner = 6 }
M.CATEGORY_NAME = {}
for k, v in pairs(M.CATEGORY) do M.CATEGORY_NAME[v] = k end

M.SLOW_STEP_US = 50000         -- a tick step this slow is logged with its name
M.POLL_MS = 1000              -- controller poll: connect/disconnect and deaths
M.BAN_CHECK_EVERY_MS = 10000
M.CATALOG_BUDGET_US = 4000
M.KICK_DELAY_MS = 2000        -- the reason is shown on the player's screen first
M.ROSTER_MS = 5000            -- console DSListPlayers refresh
M.ROSTER_FAST_MS = 1000       -- while a connected player has no guid yet, or a category change waits for proof
M.ROSTER_TIMEOUT_MS = 3000
M.CONSOLE_CMD_TIMEOUT_MS = 1000 -- console commands answer with a text line (or nothing); the effect is read back
M.LEAVE_MS = 6000              -- a kick answers once the player is gone, or fails after this
M.CONFIRM_MS = 7000            -- a ban/unban answers within Takaro's 10 s request timeout
M.TELEPORT_MS = 4000           -- a teleport waits this long for the player to arrive
M.TELEPORT_NEAR = 300          -- uu: arrived (the character may fall a little after landing)

local function str(v)
  if v == nil then return nil end
  if type(v) == "string" then return v end
  local ok, s = pcall(function() return v:ToString() end)
  if ok and type(s) == "string" then return s end
  return tostring(v)
end
M.str = str

local function valid(o)
  if o == nil then return false end
  local ok, v = pcall(function() return o:IsValid() end)
  return ok and v == true
end
M.valid = valid

local Game = {}
Game.__index = Game

function M.new(env, log, opts)
  opts = opts or {}
  local g = setmetatable({ env = env or {}, log = log, cache = {}, online = {}, alive = {}, lastPos = {},
    names = {}, bans = {}, catalogs = {}, delayedKicks = {}, lastPoll = 0, lastBanCheck = 0,
    roster = { byGuid = {}, byName = {}, nameOnly = {}, ready = false }, lastRoster = -M.ROSTER_MS, waiters = {}, steamIds = {}, teleports = {}, consoleJobs = {}, leaving = {}, categoryRejects = {},
    perf = { ticks = 0, totalUs = 0, maxUs = 0, catalogUs = 0 } }, Game)
  g.modDir = opts.mod_dir or "."
  g.fs = opts.fs or M.default_fs()
  return g
end

function M.default_fs()
  return {
    -- text, or nil + message + errno (2 = the file does not exist).
    read = function(p)
      local f, err, code = io.open(p, "rb")
      if not f then return nil, err, code end
      local s, rerr = f:read("a")
      f:close()
      if not s then return nil, rerr or "read failed", -1 end
      return s
    end,
    -- true, or false + message.
    write = function(p, text)
      local f, err = io.open(p, "wb")
      if not f then return false, err end
      local ok, werr = f:write(text)
      local closed, cerr = f:close()
      if not ok then return false, werr end
      if not closed then return false, cerr end
      return true
    end,
  }
end

function Game:now_ms()
  if self.env.now_ms then return self.env.now_ms() end
  return math.floor(os.clock() * 1000)
end

function Game:now_us()
  if self.env.now_us then return self.env.now_us() end
  return math.floor(os.clock() * 1000000)
end

-- A cached UObject, looked up again once it is gone (world reload, GC).
function Game:obj(key, finder)
  local o = self.cache[key]
  if valid(o) then return o end
  local ok, found = pcall(finder)
  o = ok and valid(found) and found or nil
  self.cache[key] = o
  return o
end

function Game:static(key, path)
  return self:obj(key, function() return self.env.StaticFindObject and self.env.StaticFindObject(path) end)
end

function Game:game_mode()
  return self:obj("_gm", function() return self.env.FindFirstOf and self.env.FindFirstOf(M.UE.GameMode) end)
end

function Game:executor()
  return self:obj("_ex", function() return self.env.FindFirstOf and self.env.FindFirstOf(M.UE.Executor) end)
end

function Game:settings()
  return self:static("_settings", M.UE.Settings)
end

-- Identity -------------------------------------------------------------------------------------------------------

-- The console roster: the server's own DSListPlayers answer, refreshed off the game thread.
-- The server console's port and password (AstroServerSettings), or nil when the console is off.
function Game:console_settings()
  if not self.env.console_start then return nil end
  local s = self:settings()
  if not s then return nil end
  local okP, port = pcall(function() return s.ConsolePort end)
  local okW, pw = pcall(function() return str(s.ConsolePassword) end)
  if not okP or type(port) ~= "number" or port <= 0 then return nil end
  return math.tointeger(port) or 0, okW and pw or ""
end

-- Commands for the server console, one at a time (the console client runs one query at a time and the roster
-- shares it). The guid commands (DSKickPlayerGuid, DSSetPlayerCategoryGuid) take a UInt64 that reflection calls
-- do not carry, so they go through the console, as an admin tool would send them.
function Game:console_cmd(command, cb)
  self.consoleJobs[#self.consoleJobs + 1] = { command = command, cb = cb or function() end }
end

function Game:console_pump()
  if self.consoleJob then
    local ok, text = self.env.console_take(self.consoleJob.id)
    if ok == nil then return end
    local job = self.consoleJob
    self.consoleJob = nil
    job.cb(ok, text)
  end
  if self.rosterQuery or #self.consoleJobs == 0 then return end
  local job = table.remove(self.consoleJobs, 1)
  local port, pw = self:console_settings()
  if not port then return job.cb(false, "the server console is off (ConsolePort in AstroServerSettings.ini)") end
  local id = self.env.console_start("", port, pw, job.command, M.CONSOLE_CMD_TIMEOUT_MS)
  if not id or id == 0 then
    table.insert(self.consoleJobs, 1, job)  -- busy: next tick
    return
  end
  job.id = id
  self.consoleJob = job
end

function Game:roster_request(nowMs)
  if self.rosterQuery or self.consoleJob or #self.consoleJobs > 0 then return end
  local port, pw = self:console_settings()
  if not port then return end
  local id = self.env.console_start("", port, pw, "DSListPlayers", M.ROSTER_TIMEOUT_MS)
  if id and id ~= 0 then
    self.rosterQuery = id
    self.lastRoster = nowMs
  end
end

function Game:roster_poll(nowMs)
  if not self.rosterQuery or not self.env.console_take then return end
  local ok, text = self.env.console_take(self.rosterQuery)
  if ok == nil then return end
  self.rosterQuery = nil
  if ok then
    local okJ, data = pcall(json.decode, text)
    if okJ and type(data) == "table" and type(data.playerInfo) == "table" then
      local byGuid, byName, nameOnly = {}, {}, {}
      for _, p in ipairs(data.playerInfo) do
        local guid = p.playerGuid ~= nil and tostring(p.playerGuid) or nil
        if (not guid or guid == "" or guid == "0") and type(p.playerName) == "string" and p.playerName ~= "" then
          -- a name the server knows only by name (set by name before that player joined): applied at join
          nameOnly[p.playerName] = { name = p.playerName, category = M.CATEGORY[p.playerCategory] }
        elseif guid and guid ~= "" and guid ~= "0" then
          local r = { guid = guid, recentName = p.playerName, firstName = p.playerName,
            category = M.CATEGORY[p.playerCategory], inGame = p.inGame == true }
          byGuid[guid] = r
          if type(p.playerName) == "string" and p.playerName ~= "" then
            -- two known players with one name: prefer the one in game
            local prev = byName[p.playerName]
            if not prev or (r.inGame and not prev.inGame) then byName[p.playerName] = r end
          end
        end
      end
      self.roster = { byGuid = byGuid, byName = byName, nameOnly = nameOnly, ready = true }
      self.rosterError = nil
    else
      ok, text = false, "console answer is not a player list"
    end
  end
  if not ok then
    if self.rosterError ~= text then self.log:warn("player roster: %s", tostring(text)) end
    self.rosterError = text
  end
  self:run_waiters(nowMs)
end

-- Category changes answer once a roster read after the change shows the new category.
function Game:wait_category(id, category, done, nowMs)
  self.waiters[#self.waiters + 1] = { id = tostring(id), category = category, done = done,
    after = nowMs, deadline = nowMs + M.CONFIRM_MS }
  self.lastRoster = -M.ROSTER_MS  -- refresh at the next tick
end

function Game:run_waiters(nowMs)
  if #self.waiters == 0 then return end
  local keep = {}
  for _, w in ipairs(self.waiters) do
    local fresh = self.lastRoster >= w.after and not self.rosterQuery and not self.consoleJob
      and #self.consoleJobs == 0
    local cat = self:category_of(w.id)
    if self.categoryRejects[w.id] then
      w.done({ ok = false, reason = "the server refused: " .. self.categoryRejects[w.id] })
    elseif fresh and cat ~= nil and M.CATEGORY_NAME[cat] == w.category then
      w.done({ ok = true })
    elseif fresh and cat == nil and w.category == "Unlisted" then
      w.done({ ok = true })  -- the server no longer lists the player at all: nothing is blacklisted
    elseif nowMs >= w.deadline then
      w.done({ ok = false, reason = string.format("the server did not confirm %s as %s (%s)", w.id, w.category,
        cat and tostring(M.CATEGORY_NAME[cat]) or (self.rosterError or "not in the player list")) })
    else
      keep[#keep + 1] = w
    end
  end
  self.waiters = keep
end

-- The server's player registry: PlayerGuid -> { guid, firstName, recentName, category[, inGame] }.
-- PlayerProperties (builds that fill it), overlaid by the console roster (the running server's own answer).
function Game:registry()
  local s = self:settings()
  local out, byName = {}, {}
  if not s then return out, byName end
  local ok = pcall(function() s.PlayerProperties:ForEach(function(_, e)
    local p = e:get()
    local r = { guid = str(p.PlayerGuid), firstName = str(p.PlayerFirstJoinName), recentName = str(p.PlayerRecentJoinName),
      category = p.PlayerCategory }
    if r.guid and r.guid ~= "" then
      out[r.guid] = r
      if r.recentName and r.recentName ~= "" then byName[r.recentName] = r end
    end
  end) end)
  if not ok then out, byName = {}, {} end
  for guid, r in pairs(self.roster.byGuid) do out[guid] = r end
  for name, r in pairs(self.roster.byName) do byName[name] = r end
  return out, byName
end

-- The name the server knows a player by: the registry's, else the one seen online, else the one a ban recorded.
function Game:name_of(id)
  id = tostring(id)
  self:load_bans()
  local r = self:registry()[id]
  if r and type(r.recentName) == "string" and r.recentName ~= "" then return r.recentName end
  if self.names[id] then return self.names[id] end
  local b = self.bans[id]
  return b and b.name or nil
end

-- The category the server applies to a player: a name-only entry for their name (the server matches it at join)
-- wins over the guid entry.
function Game:category_of(id)
  id = tostring(id)
  local name = self:name_of(id)
  local n = name and self.roster.nameOnly and self.roster.nameOnly[name]
  if n then return n.category end
  local r = self:registry()[id]
  return r and r.category or nil
end

-- APlayerState::UniqueId's offset, from reflection (nil when the engine does not expose it).
function Game:unique_id_offset()
  if self.uidOffset ~= nil then return self.uidOffset or nil end
  self.uidOffset = false
  local cls = self.env.StaticFindObject and self.env.StaticFindObject("/Script/Engine.PlayerState")
  if cls then
    pcall(function()
      cls:ForEachProperty(function(prop)
        if prop:GetFName():ToString() == "UniqueId" then self.uidOffset = prop:GetOffset_Internal() end
      end)
    end)
  end
  return self.uidOffset or nil
end

-- A Steam player's SteamID64: the engine's net id of the connection (what Takaro matches players on). Read once
-- per player; anything that is not a SteamID64 is not sent.
function Game:steam_id_of(id, ps)
  local cached = self.steamIds[id]
  if cached ~= nil then return cached or nil end
  if not self.env.unique_net_id then return nil end
  local off = self:unique_id_offset()
  if not off then return nil end
  local okA, addr = pcall(function() return ps:GetAddress() end)
  if not okA or type(addr) ~= "number" then return nil end
  local text = self.env.unique_net_id(addr + off)
  if type(text) == "string" and #text == 17 and text:match("^7656119%d+$") then
    self.steamIds[id] = text
    return text
  end
  self.steamTries = self.steamTries or {}
  self.steamTries[id] = (self.steamTries[id] or 0) + 1
  if self.steamTries[id] >= 10 then
    self.steamIds[id] = false
    self.log:warn("player %s: the net id is not a SteamID64; no steamId sent", id)
  end
  return nil
end

-- One online player: { pc, id, name, platform, steamId?, xboxId? } or nil while the connection has no identity yet.
function Game:identity_of(pc, byName)
  local okS, ps = pcall(function() return pc.PlayerState end)
  if not okS or not valid(ps) then return nil end
  local name = str(ps:GetPlayerName())
  if not name or name == "" then return nil end
  local okP, platform = pcall(function() return ps.Platform end)
  local entry = byName and byName[name]
  local id = entry and entry.guid
  if not id or id == "" then
    self.unidentified = true  -- connected, but the roster does not list the name yet
    return nil
  end
  local plat = okP and M.PLATFORMS[platform] or nil
  self.platformSeen = self.platformSeen or {}
  local raw = okP and tostring(platform) or "?"
  if self.platformSeen[id] ~= raw then
    self.platformSeen[id] = raw
    self.log:info("player %s: platform %s", id, raw)
  end
  -- The replicated platform is not always set (it reads 0 on some joins), so only a known other platform skips the
  -- Steam net id; steam_id_of sends nothing that is not a SteamID64.
  local otherPlatform = plat ~= nil and plat ~= "steam"
  local steamId = not otherPlatform and self:steam_id_of(id, ps) or nil
  if steamId and plat == nil then plat = "steam" end
  return { pc = pc, id = id, name = name, platform = plat, steamId = steamId }
end

-- Online players with an identity.
function Game:controllers()
  local list = self.env.FindAllOf and self.env.FindAllOf(M.UE.PlayerController) or nil
  local out = {}
  self.unidentified = false
  if not list or #list == 0 then return out end
  local _, byName = self:registry()
  for _, pc in ipairs(list) do
    if valid(pc) then
      local who = self:identity_of(pc, byName)
      if who then out[#out + 1] = who end
    end
  end
  return out
end

function Game:find(id)
  for _, c in ipairs(self:controllers()) do
    if c.id == tostring(id) then return c end
  end
  return nil
end

function Game:pawn(pc)
  local ok, p = pcall(function() return pc.Pawn end)
  if ok and valid(p) then return p end
  return nil
end

function Game:player_of(c)
  local ping
  local ok, ps = pcall(function() return c.pc.PlayerState end)
  if ok and valid(ps) then
    local okp, p = pcall(function() return ps.Ping end)
    if okp and type(p) == "number" and p > 0 then ping = math.floor(p * 4) end
  end
  local ip
  local okA, addr = pcall(function() return str(c.pc:GetPlayerNetworkAddress()) end)
  if okA and addr and addr ~= "" then ip = addr:match("^%[?([%x%.:]+)%]?:%d+$") or addr end
  self.names[c.id] = c.name
  return { gameId = c.id, name = c.name, platform = c.platform, steamId = c.steamId, ip = ip, ping = ping }
end

-- Readiness -------------------------------------------------------------------------------------------------

function Game:world_loaded()
  return self:game_mode() ~= nil and self:executor() ~= nil
end

function Game:reachability()
  if not self:game_mode() then
    return { ok = true, value = { connectable = false, reason = "Astroneer world is not loaded (no AstroGameMode)" } }
  end
  if not self:executor() then
    return { ok = true, value = { connectable = false, reason = "AstroServerCommExecutor not found" } }
  end
  return { ok = true, value = { connectable = true } }
end

function Game:game_version()
  local ksl = self:static("_ksl", M.UE.KismetSystem)
  if not ksl then return { ok = false, reason = "KismetSystemLibrary not found" } end
  local ok, v = pcall(function() return str(ksl:GetEngineVersion()) end)
  local gs = self:static("_gps", "/Script/EngineSettings.Default__GeneralProjectSettings")
  local okP, pv = pcall(function() return str(gs.ProjectVersion) end)
  if okP and pv and pv ~= "" and pv ~= "1.0.0.0" then return { ok = true, value = pv } end
  if ok and v then return { ok = false, reason = "no project version (engine " .. v .. ")" } end
  return { ok = false, reason = "version not available" }
end

-- Players ---------------------------------------------------------------------------------------------------

function Game:list_players()
  local out = {}
  for _, c in ipairs(self:controllers()) do out[#out + 1] = self:player_of(c) end
  return { ok = true, value = out }
end

function Game:get_player(params)
  local c = self:find(params.gameId)
  if not c then return { ok = false, reason = "player is offline" } end
  return { ok = true, value = self:player_of(c) }
end

function Game:get_player_location(params)
  local c = self:find(params.gameId)
  local pawn = c and self:pawn(c.pc)
  if pawn then
    local v = pawn:K2_GetActorLocation()
    local pos = { x = v.X, y = v.Y, z = v.Z }
    self.lastPos[c.id] = pos
    return { ok = true, value = pos }
  end
  local last = self.lastPos[tostring(params.gameId)]
  if last then return { ok = true, value = last } end
  return { ok = false, reason = c and "player has no character" or "player is offline" }
end

local function dist(a, b)
  local dx, dy, dz = a.X - b.X, a.Y - b.Y, a.Z - b.Z
  return math.sqrt(dx * dx + dy * dy + dz * dz)
end

-- Astroneer's client owns its character's movement: a server-side move is corrected back by the next client
-- update. The controller's ClientSetLocation RPC moves the client, and the answer waits until the server's
-- copy of the pawn has arrived (read-back), or fails at the deadline.
function Game:teleport_player(params, done)
  local c = self:find(params.gameId)
  if not c then return { ok = false, reason = "player is offline" } end
  local pawn = self:pawn(c.pc)
  if not pawn then return { ok = false, reason = "player has no character" } end
  local target = { X = params.x, Y = params.y, Z = params.z }
  local okS, from = pcall(function() return pawn:K2_GetActorLocation() end)
  if not okS then return { ok = false, reason = "player has no position" } end
  local ok, err = pcall(function() c.pc:ClientSetLocation(target, pawn:K2_GetActorRotation()) end)
  if not ok then return { ok = false, reason = "teleport failed: " .. tostring(err) } end
  local nowMs = self:now_ms()
  self.teleports[#self.teleports + 1] = { id = c.id, target = target, span = dist(from, target),
    deadline = nowMs + M.TELEPORT_MS, done = done or function() end }
  return nil
end

function Game:run_teleports(nowMs)
  local keep = {}
  for _, w in ipairs(self.teleports) do
    local c = self:find(w.id)
    local pawn = c and self:pawn(c.pc)
    local okL, v = pcall(function() return pawn:K2_GetActorLocation() end)
    if not c or not pawn then
      w.done({ ok = false, reason = "player left during the teleport" })
    elseif okL and v and (dist(v, w.target) <= M.TELEPORT_NEAR or dist(v, w.target) <= w.span / 2) then
      self.lastPos[c.id] = { x = v.X, y = v.Y, z = v.Z }
      w.done({ ok = true, value = string.format("teleported to %.0f %.0f %.0f", v.X, v.Y, v.Z) })
    elseif nowMs >= w.deadline then
      w.done({ ok = false, reason = "teleport failed: the player did not arrive" })
    else
      keep[#keep + 1] = w
    end
  end
  self.teleports = keep
end

-- Messages: a notification on the player's screen (Astroneer has no chat).
function Game:text(s)
  local ktl = self:static("_ktl", M.UE.KismetText)
  if ktl then
    local ok, t = pcall(function() return ktl:Conv_StringToText(s) end)
    if ok and t then return t end
  end
  if self.env.FText then return self.env.FText(s) end
  return s
end

function Game:notify(pc, text)
  pc:ClientEnqueueNotification({ UseCustomBadgeColor = false, TagText = self:text(text), SoundEvent = "",
    PresentationDirection = 0 })
end

function Game:send_message(params)
  local text = chatname.render(params.senderName, params.message)
  if params.recipientGameId then
    local c = self:find(params.recipientGameId)
    if not c then return { ok = false, reason = "recipient is offline" } end
    self:notify(c.pc, text)
  else
    local list = self.env.FindAllOf and self.env.FindAllOf(M.UE.PlayerController) or {}
    for _, pc in ipairs(list) do
      if valid(pc) then pcall(self.notify, self, pc, text) end
    end
  end
  self.log:info("sendMessage %s: %s", params.recipientGameId and ("to " .. params.recipientGameId) or "global", text)
  return { ok = true }
end

-- Kick / ban ------------------------------------------------------------------------------------------------

function Game:schedule_kick(id, reason, prefix, done)
  local c = self:find(id)
  if not c then return { ok = false, reason = "player is offline" } end
  pcall(self.notify, self, c.pc, prefix .. reason)
  self.delayedKicks[#self.delayedKicks + 1] = { id = c.id, due = self:now_ms() + M.KICK_DELAY_MS, done = done }
  return nil
end

function Game:kick_now(id, done)
  if not self:console_settings() then
    return done({ ok = false, reason = "kick failed: the server console is off (ConsolePort in AstroServerSettings.ini)" })
  end
  self:console_cmd("DSKickPlayerGuid " .. tostring(id))
  self.leaving[#self.leaving + 1] = { id = tostring(id), deadline = self:now_ms() + M.LEAVE_MS, done = done }
end

-- A kick answers once the player has left the server, never on the command alone.
function Game:run_leaving(nowMs)
  local keep = {}
  for _, w in ipairs(self.leaving) do
    if not self:find(w.id) then
      w.done({ ok = true })
    elseif nowMs >= w.deadline then
      w.done({ ok = false, reason = "kick failed: the player is still connected" })
    else
      keep[#keep + 1] = w
    end
  end
  self.leaving = keep
end

function Game:process_delayed_kicks(nowMs)
  local keep = {}
  for _, k in ipairs(self.delayedKicks) do
    if nowMs < k.due then
      keep[#keep + 1] = k
    else
      local done = k.done or function() end
      if self:find(k.id) then
        self:kick_now(k.id, done)
      else
        done({ ok = true, value = "player left before the kick" })
      end
    end
  end
  self.delayedKicks = keep
end

function Game:kick_player(params, done)
  return self:schedule_kick(params.gameId, params.reason or "Kicked by Takaro", "You are kicked: ", done)
end

function Game:bans_path() return self.modDir .. "/takaro-bans.json" end

-- The current time in epoch seconds (UTC).
function Game:now_epoch()
  if self.env.now_epoch then return self.env.now_epoch() end
  return os.time()
end

-- text, or nil + "missing" when the file does not exist, or nil + why when it exists but cannot be read.
function Game:read_file(path)
  local text, err, code = self.fs.read(path)
  if text then return text end
  if err == nil or code == 2 then return nil, "missing" end
  return nil, tostring(err)
end

-- true, or false + why. A takaro-bans.json that exists but cannot be read or parsed is copied aside once and every
-- ban change is refused until it is fixed: starting empty would rewrite it and lose every expiry, reason and the
-- category each banned player had before.
function Game:load_bans()
  if self.bansLoaded then return true end
  local text, err = self:read_file(self:bans_path())
  local data
  if text then
    local ok, d = pcall(json.decode, text)
    if ok and type(d) == "table" and type(d.bans) == "table" then data = d else err = "is not valid JSON" end
  elseif err == "missing" then
    data = { bans = {} }
  else
    err = "cannot be read (" .. err .. ")"
  end
  if not data then
    local why = "takaro-bans.json " .. err .. "; ban changes are refused until it is fixed or removed"
    if self.bansBroken ~= why then
      self.bansBroken = why
      local copy
      if text then
        copy = self:bans_path() .. ".unreadable-" .. os.date("!%Y%m%dT%H%M%SZ")
        if not self.fs.write(copy, text) then copy = nil end
      end
      self.log:error("%s%s", why, copy and ("; a copy is in " .. copy) or "")
    end
    return false, why
  end
  self.bansBroken = nil
  self.bans = data.bans
  self.bansLoaded = true
  return true
end

-- true, or false + why.
function Game:save_bans()
  if self.bansBroken then return false, self.bansBroken end
  local ok, err = self.fs.write(self:bans_path(), json.encode({ bans = self.bans }))
  if ok then return true end
  err = "cannot write takaro-bans.json (" .. tostring(err or "write failed") .. ")"
  self.log:error("%s", err)
  return false, err
end

-- Categories go by player name (DSSetPlayerCategoryForPlayerName): the server's guid and index forms do nothing
-- over the console, and the name form also covers a player who has not joined yet. The answer is JSON with a
-- status; the change itself is confirmed by the player list (wait_category).
function Game:set_category(id, category, nameHint)
  id = tostring(id)
  if not math.tointeger(tonumber(id)) then return false, "not an Astroneer player guid: " .. id end
  local name = nameHint or self:name_of(id)
  if not name or name == "" then return false, "no player name known for " .. id end
  if name:find('"', 1, true) then return false, "a player name with a double quote cannot be set over the console" end
  if not self:console_settings() then return false, "the server console is off (ConsolePort in AstroServerSettings.ini)" end
  self.names[id] = self.names[id] or name
  self.categoryRejects[id] = nil
  self:console_cmd(string.format('DSSetPlayerCategoryForPlayerName "%s" %s', name, category), function(ok, text)
    local okJ, data = pcall(json.decode, ok and text or "")
    if okJ and type(data) == "table" and data.status == false then
      self.categoryRejects[id] = tostring(data._message or "refused")
    elseif not ok then
      self.log:warn("set category %s %s: %s", id, category, tostring(text))
    end
  end)
  return true
end

-- nil once the server's player registry has been read (console roster, or PlayerProperties on builds that fill it),
-- else why not.
function Game:registry_unread()
  local reg = self:registry()
  if self.roster.ready or next(reg) ~= nil then return nil end
  return "the server's player list is not read yet (" .. tostring(self.rosterError or "no console answer yet") .. ")"
end

-- Categories a ban keeps and an unban gives back: a player is banned by setting Blacklisted, which replaces the one
-- category the server keeps per player, so an Admin or Whitelisted player would otherwise come back Unlisted.
M.RESTORE = { Whitelisted = true, Admin = true }

-- Ban = the game's own category Blacklisted (refused at join), confirmed by a roster read before answering; an
-- online player is then shown the reason and kicked. The category the player had is kept in the ban record and
-- given back by unban or expiry.
function Game:ban_player(params, done)
  local id = tostring(params.gameId)
  -- Only an absent expiresAt is a permanent ban; one that cannot be read is refused, never made permanent.
  local exp = params.expiresAt and util.iso_to_epoch(params.expiresAt)
  if params.expiresAt and not exp then
    return { ok = false, reason = "invalid_args: expiresAt must be an ISO 8601 date" }
  end
  if exp and exp <= self:now_epoch() then
    self.log:info("ban of %s already ended at %s; nothing to apply", id, params.expiresAt)
    return { ok = true, value = "the ban already ended at " .. params.expiresAt .. "; nothing applied" }
  end
  local okL, why = self:load_bans()
  if not okL then return { ok = false, reason = "ban failed: " .. why } end
  -- without the server's player list the category to give back later is unknown
  local unread = self:registry_unread()
  if unread then return { ok = false, reason = "ban failed: " .. unread } end
  local online = self:find(id)
  if params.name and params.name ~= "" and not self.names[id] then self.names[id] = params.name end
  local cat = self:category_of(id)
  if cat == M.CATEGORY.Owner then
    -- the game refuses ("attempt to change owner category"); say so at once instead of timing out
    return { ok = false, reason = "ban failed: the server owner cannot be banned (OwnerName in AstroServerSettings.ini)" }
  end
  local prev = self.bans[id]
  local before = M.CATEGORY_NAME[cat]
  if cat == M.CATEGORY.Blacklisted then before = prev and prev.before or nil end
  if not M.RESTORE[before] then before = nil end
  self.bans[id] = { reason = params.reason, expiresAt = params.expiresAt, at = os.time(), name = params.name or self.names[id],
    before = before }
  local okS, err = self:save_bans()
  if not okS then
    self.bans[id] = prev
    return { ok = false, reason = "ban failed: " .. err .. "; the ban was not applied" }
  end
  local ok, whyC = self:set_category(id, "Blacklisted")
  if not ok then
    self.bans[id] = prev
    self:save_bans()
    return { ok = false, reason = "ban failed: " .. tostring(whyC) }
  end
  local finish = done or function() end
  self:wait_category(id, "Blacklisted", function(res)
    if not res.ok then return finish({ ok = false, reason = "ban failed: " .. tostring(res.reason) }) end
    if online and self:find(id) then
      local r = self:schedule_kick(id, params.reason or "Banned", "You are banned: ", finish)
      if r then finish(r) end
    else
      finish({ ok = true })
    end
  end, self:now_ms())
  return nil
end

-- Unban sets the category the player had before the ban (Admin, Whitelisted), else Unlisted. The ban record goes
-- only once the server confirms it, and a failed save answers an error.
function Game:unban_player(params, done)
  local okL, why = self:load_bans()
  if not okL then return { ok = false, reason = "unban failed: " .. why } end
  local id = tostring(params.gameId)
  local finish = done or function() end
  local name = self:name_of(id)  -- before the ban record (which may hold the only name) goes
  local cat = self:category_of(id)
  local rec = self.bans[id]
  local function drop()
    if self.bans[id] == nil then return { ok = true } end
    self.bans[id] = nil
    local okS, err = self:save_bans()
    if okS then return { ok = true } end
    self.bans[id] = rec
    return { ok = false, reason = "unban failed: " .. err }
  end
  if cat ~= nil and cat ~= M.CATEGORY.Blacklisted then return drop() end
  -- Blacklisted, or not known yet (a roster read is pending): set the earlier category (or Unlisted) and confirm it.
  local target = rec and M.RESTORE[rec.before] and rec.before or "Unlisted"
  local ok, whyC = self:set_category(id, target, name)
  if not ok then return { ok = false, reason = "unban failed: " .. tostring(whyC) } end
  self:wait_category(id, target, function(res)
    if not res.ok then return finish({ ok = false, reason = "unban failed: " .. tostring(res.reason) }) end
    finish(drop())
  end, self:now_ms())
  return nil
end

-- Every Blacklisted player in the server's registry, with the reason and expiry the connector kept for it. Never an
-- empty list on a read failure: Takaro would take that as "every ban was lifted".
function Game:list_bans()
  local okL, why = self:load_bans()
  if not okL then return { ok = false, reason = why } end
  local unread = self:registry_unread()
  if unread then return { ok = false, reason = unread } end
  local out = {}
  local ids = {}
  for guid in pairs(self:registry()) do ids[guid] = true end
  for guid in pairs(self.bans) do ids[guid] = true end
  for guid in pairs(ids) do
    if self:category_of(guid) == M.CATEGORY.Blacklisted then
      local b = self.bans[guid] or {}
      local name = self:name_of(guid)
      out[#out + 1] = { player = { gameId = guid, name = (name ~= "" and name) or b.name }, reason = b.reason,
        expiresAt = b.expiresAt }
    end
  end
  table.sort(out, function(a, b) return a.player.gameId < b.player.gameId end)
  return { ok = true, value = out }
end

-- "2026-10-14T01:02:03.000Z" -> epoch seconds (UTC); no os.time, which ends at year 3000 on Windows.
M.iso_to_epoch = util.iso_to_epoch

-- Lifts every timed ban whose expiresAt has passed, each on its own: one ban that fails never holds up the others.
function Game:expire_bans(nowEpoch)
  if not self:load_bans() then return end
  self.lifting = self.lifting or {}
  for id, b in pairs(self.bans) do
    local exp = type(b) == "table" and b.expiresAt and M.iso_to_epoch(b.expiresAt)
    if exp and exp <= nowEpoch and not self.lifting[id] then
      self.log:info("timed ban of %s expired (%s); lifting it", id, b.expiresAt)
      self.lifting[id] = true
      local function lifted(r)
        if not r then return end
        self.lifting[id] = nil
        if not r.ok then self.log:warn("lifting the timed ban of %s failed: %s", id, tostring(r.reason)) end
      end
      local ok, r = pcall(self.unban_player, self, { gameId = id }, lifted)
      if not ok then lifted({ ok = false, reason = tostring(r) }) else lifted(r) end
    end
  end
end

-- Items -----------------------------------------------------------------------------------------------------

-- The item catalogue: every UItemType class with a display name and a pickup actor. Built under a game-thread
-- budget; the code is the class name without "_C".
function Game:catalog_start()
  local c = self.catalogs.items
  if c and c.started then return end
  c = { started = true, done = false, classes = {}, i = 0, entries = {}, byCode = {} }
  self.catalogs.items = c
  local base = self:static("_itemType", M.UE.ItemType)
  if not base or not self.env.ForEachUObject then
    c.done = true
    self.log:warn("item catalogue: ItemType or ForEachUObject not available")
    return
  end
  local t0 = self:now_us()
  self.env.ForEachUObject(function(o)
    local okC, isClass = pcall(function() return o:IsClass() end)
    if okC and isClass then
      local okB, child = pcall(function() return o:IsChildOf(base) end)
      if okB and child then c.classes[#c.classes + 1] = o end
    end
  end)
  self.perf.catalogUs = self.perf.catalogUs + (self:now_us() - t0)
end

function M.code_of(className)
  local n = tostring(className):match("([^%.]+)$") or tostring(className)
  return (n:gsub("_C$", ""))
end

-- Names Astroneer uses for hidden or placeholder entries (glitch text, empty, "-").
function M.usable_name(n)
  if type(n) ~= "string" then return false end
  n = util.trim(n)
  if n == "" or n == "-" or #n > 80 then return false end
  if n:find("[%{%}%[%]%^~#&%%]") then return false end
  return n:find("%a") ~= nil
end

function Game:catalog_step(budgetUs)
  local c = self.catalogs.items
  local t0 = self:now_us()
  while c.i < #c.classes do
    c.i = c.i + 1
    local cls = c.classes[c.i]
    pcall(function()
      if not valid(cls) then return end
      local full = str(cls:GetFullName()) or ""
      local path = full:match("%s(/[^%s]+)$") or full
      local cdo = cls:GetCDO()
      local name = str(cdo.Name)
      local pickup = cdo.PickupActor
      if not (M.usable_name(name) and valid(pickup)) then return end
      local code = M.code_of(path)
      if c.byCode[code] then return end
      local desc = str(cdo.Description)
      local e = { code = code, name = util.trim(name), description = (desc and desc ~= "") and desc or nil,
        path = path, pickup = pickup, itemType = cls }
      c.byCode[code] = e
      c.entries[#c.entries + 1] = e
    end)
    if self:now_us() - t0 >= budgetUs then break end
  end
  if c.i >= #c.classes then
    c.done = true
    table.sort(c.entries, function(a, b) return a.code < b.code end)
    self.log:info("item catalogue: %d items from %d item types", #c.entries, #c.classes)
  end
  self.perf.catalogUs = self.perf.catalogUs + (self:now_us() - t0)
end

function Game:catalogs_done()
  local c = self.catalogs.items
  return c ~= nil and c.done == true
end

function Game:list_items()
  local c = self.catalogs.items
  if not (c and c.done) then return { ok = false, reason = "item catalogue is still being built" } end
  if #c.entries == 0 then return { ok = false, reason = "item catalogue is empty (no ItemType classes found)" } end
  local out = {}
  for _, e in ipairs(c.entries) do out[#out + 1] = { code = e.code, name = e.name, description = e.description } end
  return { ok = true, value = out }
end

function Game:item(code)
  local c = self.catalogs.items
  if not (c and c.done) then return nil, "item catalogue is still being built" end
  local e = c.byCode[tostring(code)]
  if e then return e end
  local lower = tostring(code):lower()
  for _, x in ipairs(c.entries) do
    if x.name:lower() == lower or x.code:lower() == lower then return x end
  end
  return nil, "unknown item code '" .. tostring(code) .. "'"
end

-- The backpack's free item slots, as slot references the game's own slot functions take.
function Game:free_backpack_slots(pawn)
  local okB, backpack = pcall(function() return pawn:GetBackpack() end)
  if not okB or not valid(backpack) then return nil, "the character has no backpack yet" end
  local scc = self:static("_slots_cls", M.UE.SlotsComponent)
  local okS, sc = pcall(function() return backpack:GetComponentByClass(scc) end)
  if not scc or not okS or not valid(sc) then return nil, "the backpack has no slots" end
  local names = {}
  pcall(function()
    sc.Slots:ForEach(function(_, e)
      local okN, name = pcall(function() return e:get().Name:ToString() end)
      if okN and type(name) == "string" and name:match("^Item Slot %d+$") then names[#names + 1] = name end
    end)
  end)
  table.sort(names, function(a, b) return tonumber(a:match("%d+")) < tonumber(b:match("%d+")) end)
  local free = {}
  for _, name in ipairs(names) do
    local ref = { Component = sc, SlotName = self.env.FName(name) }
    local okI, item = pcall(function() return sc:GetSlotItem(ref, 0) end)
    if okI and not valid(item) then free[#free + 1] = ref end
  end
  return free, nil, sc
end

-- giveItem puts each unit into a free backpack item slot with the game's own SpawnItemTypeInSlot, so the item
-- has the right type (resources share one pickup actor), the player sees it at once and getPlayerInventory reads it
-- back. Units that do not fit are made the same way in the last free slot and released from it with the game's own
-- ReleaseItem, so they drop next to the player as if the player had dropped them (a shop order never fails on a
-- nearly full backpack). A backpack with no free item slot gives nothing.
M.MAX_GROUND_ITEMS = 100
function Game:give_item(params)
  local c = self:find(params.gameId)
  if not c then return { ok = false, reason = "player is offline" } end
  local pawn = self:pawn(c.pc)
  if not pawn then return { ok = false, reason = "player has no character" } end
  local n = params.amount or 1
  if n < 1 then return { ok = false, reason = "amount must be at least 1" } end
  local e, why = self:item(params.item)
  if not e then return { ok = false, reason = why } end
  local free, err, sc = self:free_backpack_slots(pawn)
  if not free then return { ok = false, reason = err } end
  if #free == 0 then
    return { ok = false, reason = string.format("the backpack has no free item slot for %d x %s; nothing was given",
      n, e.name) }
  end
  local intoPack = n <= #free and n or #free - 1
  local toGround = n - intoPack
  if toGround > M.MAX_GROUND_ITEMS then
    return { ok = false, reason = string.format(
      "%d x %s needs %d drops next to the player, more than %d at once; nothing was given",
      n, e.name, toGround, M.MAX_GROUND_ITEMS) }
  end
  local function spawn(ref)
    local okS, placed = pcall(function() return sc:SpawnItemTypeInSlot(ref, e.itemType, true) end)
    local okI, item = pcall(function() return sc:GetSlotItem(ref, 0) end)
    if okS and placed ~= false and okI and valid(item) then return item end
    return nil
  end
  for i = 1, intoPack do
    if not spawn(free[i]) then
      return { ok = false, reason = string.format("the backpack did not take %s after %d of %d", e.name, i - 1, n) }
    end
  end
  local drop = free[#free]
  for k = 1, toGround do
    local done = intoPack + k - 1
    local item = spawn(drop)
    if not item then
      return { ok = false, reason = string.format("the backpack did not take %s after %d of %d", e.name, done, n) }
    end
    local okR = pcall(function() sc:ReleaseItem(drop, item, false, false, 0.0, true) end)
    local okE, still = pcall(function() return sc:GetSlotItem(drop, 0) end)
    if not okR or not okE or valid(still) then
      return { ok = false, reason = string.format("could not drop %s next to the player after %d of %d", e.name, done, n) }
    end
  end
  local msg
  if toGround == 0 then
    msg = string.format("gave %d x %s (%s) to %s in the backpack", n, e.name, e.code, c.id)
  else
    msg = string.format("gave %d x %s (%s) to %s: %d in the backpack, %d dropped next to the player (backpack full)",
      n, e.name, e.code, c.id, intoPack, toGround)
  end
  self.log:info("giveItem: %s", msg)
  return { ok = true, value = msg }
end

-- Everything the player carries: the actors attached (recursively) under the character's backpack, each counted by
-- its ItemType class. Nested contents (a canister in a slot holding a resource) are included. The code matches
-- listItems; an item type outside the catalogue still reports its class name and display name.
M.INVENTORY_MAX_ACTORS = 400

function Game:collect_items(root, out, seen)
  local ok, attached = pcall(function()
    local arr = {}
    root:GetAttachedActors(arr, true)
    return arr
  end)
  if not ok or type(attached) ~= "table" then return end
  for _, a in ipairs(attached) do
    if #seen >= M.INVENTORY_MAX_ACTORS then return end
    -- UE4SS hands out-param array elements as wrappers (userdata at runtime): unwrap whatever has :get()
    local okU, unwrapped = pcall(function() return a:get() end)
    local actor = okU and unwrapped or a
    if valid(actor) then
      seen[#seen + 1] = actor
      local okC, comp = pcall(function() return actor.ItemComponent end)
      if okC and valid(comp) then
        local okT, cls = pcall(function() return comp.ItemType end)
        if okT and valid(cls) then out[#out + 1] = { cls = cls, actor = actor } end
      end
      self:collect_items(actor, out, seen)
    end
  end
end

function Game:get_player_inventory(params)
  local c = self:find(params.gameId)
  if not c then return { ok = false, reason = "player is offline" } end
  local pawn = self:pawn(c.pc)
  if not pawn then return { ok = false, reason = "player has no character" } end
  local okB, backpack = pcall(function() return pawn:GetBackpack() end)
  if not okB or not valid(backpack) then return { ok = false, reason = "the character has no backpack yet" } end
  local found = {}
  self:collect_items(backpack, found, {})
  local byCode, order = {}, {}
  local cat = self.catalogs.items
  for _, f in ipairs(found) do
    local full = str(f.cls:GetFullName()) or ""
    local code = M.code_of(full:match("%s(/[^%s]+)$") or full)
    local e = byCode[code]
    if not e then
      local known = cat and cat.byCode and cat.byCode[code]
      local name = known and known.name
      if not name then
        local okN, n = pcall(function() return str(f.cls:GetCDO().Name) end)
        name = okN and M.usable_name(n) and util.trim(n) or code
      end
      e = { code = code, name = name, amount = 0 }
      byCode[code] = e
      order[#order + 1] = e
    end
    e.amount = e.amount + 1
  end
  table.sort(order, function(a, b) return a.code < b.code end)
  return { ok = true, value = order }
end

function Game:list_entities() return { ok = true, value = {} } end
function Game:list_locations() return { ok = true, value = {} } end

-- Console -------------------------------------------------------------------------------------------------------

-- Commands Takaro may run (first word, after the allowlist in actions.lua). Each answers with real output.
M.COMMANDS = {
  listplayers = "listplayers",
  save = "save [name]",
  setcategory = "setcategory <guid> <Unlisted|Whitelisted|Blacklisted|Admin>",
  denyunlisted = "denyunlisted <true|false>",
  help = "help",
}

function Game:execute_command(params, done)
  local cmd = util.trim(params.command)
  local verb = (cmd:match("^(%S+)") or ""):lower()
  local rest = util.trim(cmd:sub(#verb + 1))
  local ex = self:executor()
  if verb == "help" then
    local lines = {}
    for _, u in pairs(M.COMMANDS) do lines[#lines + 1] = u end
    table.sort(lines)
    return { ok = true, value = table.concat(lines, "\n") }
  elseif verb == "listplayers" then
    local reg = self:registry()
    local lines = {}
    for _, c in ipairs(self:controllers()) do
      local r = reg[c.id]
      lines[#lines + 1] = string.format("%s (%s) %s %s", c.name, c.id, tostring(c.platform or "?"),
        r and tostring(M.CATEGORY_NAME[r.category]) or "?")
    end
    return { ok = true, value = #lines > 0 and table.concat(lines, "\n") or "no players online" }
  end
  if verb == "save" then
    -- AstroGameMode's own save writes the save file; the executor's DSSaveGame wrote nothing on 1.45.1.0.
    local gm = self:game_mode()
    if not gm then return { ok = false, reason = "game mode not found" } end
    local ok = pcall(function()
      if rest ~= "" then gm:ServerSaveGameName(rest) else gm:ServerSaveGame() end
    end)
    if not ok then return { ok = false, reason = "the game refused the save" } end
    return { ok = true, value = "save requested" .. (rest ~= "" and (" as " .. rest) or "")
      .. "; the server writes the save file in a few seconds" }
  end
  if not ex then return { ok = false, reason = "AstroServerCommExecutor not found" } end
  if verb == "setcategory" then
    local guid, cat = rest:match("^(%d+)%s+(%a+)$")
    if not guid or not M.CATEGORY[cat] then return { ok = false, reason = "usage: " .. M.COMMANDS.setcategory } end
    local ok, why = self:set_category(guid, cat)
    if not ok then return { ok = false, reason = why } end
    local finish = done or function() end
    self:wait_category(guid, cat, function(res)
      if res.ok then return finish({ ok = true, value = guid .. " is now " .. cat }) end
      finish({ ok = false, reason = "setcategory failed: " .. tostring(res.reason) })
    end, self:now_ms())
    return nil
  elseif verb == "denyunlisted" then
    local v = rest:lower()
    if v ~= "true" and v ~= "false" then return { ok = false, reason = "usage: " .. M.COMMANDS.denyunlisted } end
    ex:DSSetDenyUnlisted(v)
    local s = self:settings()
    return { ok = true, value = "DenyUnlistedPlayers = " .. tostring(s and s.DenyUnlistedPlayers) }
  end
  return { ok = false, reason = "unknown command '" .. verb .. "'; known: " .. table.concat((function()
    local k = {}
    for name in pairs(M.COMMANDS) do k[#k + 1] = name end
    table.sort(k)
    return k
  end)(), ", ") }
end

-- shutdown: save the world, answer, then stop the server. The game's own DSServerShutdown (reflected or over the
-- server console) does not stop the dedicated server on current builds, so the exit is requested the way an
-- operator does it: Ctrl+C in the server's console window, which the engine handles with a normal exit. A server
-- still running EXIT_FORCE_AFTER_MS later (its save long done) is ended.
M.EXIT_SAVE_WAIT_MS = 8000
M.EXIT_FORCE_AFTER_MS = 90000
function Game:shutdown()
  if not self.env.request_exit then return { ok = false, reason = "the native exit helper is missing" } end
  if self.exitPlan then return { ok = true, value = "the server is already stopping" } end
  local gm = self:game_mode()
  if not gm then return { ok = false, reason = "the game mode is not loaded yet" } end
  local okS = pcall(function() gm:ServerSaveGame() end)
  if not okS then return { ok = false, reason = "the world save did not start; the server keeps running" } end
  local now = self:now_ms()
  self.exitPlan = { at = now + M.EXIT_SAVE_WAIT_MS, forceAt = now + M.EXIT_SAVE_WAIT_MS + M.EXIT_FORCE_AFTER_MS }
  self.log:info("shutdown: world save started; the server stops in %d s", M.EXIT_SAVE_WAIT_MS // 1000)
  return { ok = true, value = "saving the world; the server stops in a few seconds" }
end

function Game:run_exit(nowMs)
  local x = self.exitPlan
  if not x.requested and nowMs >= x.at then
    x.requested = true
    local ok = self.env.request_exit()
    if not ok then self.log:warn("shutdown: the console exit request failed; ending the server at the deadline") end
  elseif x.requested and nowMs >= x.forceAt and not x.forced then
    x.forced = true
    self.log:warn("shutdown: still running %d s after the exit request; ending the server", M.EXIT_FORCE_AFTER_MS // 1000)
    if self.env.exit_now then self.env.exit_now() end
  end
end

-- Events ----------------------------------------------------------------------------------------------------

function Game:start_events(events)
  if self.eventsStarted then return { ok = true } end
  self.eventsStarted = true
  self.events = events
  -- A Lua reload with players online: mark them online silently instead of re-announcing them.
  local ok, list = pcall(self.controllers, self)
  if ok then
    for _, c in ipairs(list) do self.online[c.id] = self:player_of(c) end
    if #list > 0 then self.log:info("start: %d player(s) already online; not re-announcing them", #list) end
  end
  self.log:info("events: connect/disconnect and deaths from a %d ms controller poll", M.POLL_MS)
  return { ok = true }
end

-- Connect/disconnect by diffing the online controllers; deaths by the character's Dying flag.
function Game:poll(nowMs)
  local seen = {}
  for _, c in ipairs(self:controllers()) do
    seen[c.id] = true
    local p = self:player_of(c)
    if not self.online[c.id] then
      self.online[c.id] = p
      if self:is_banned(c.id) then
        local id = c.id
        self:kick_now(id, function(r)
          if not r.ok then self.log:warn("banned player %s connected and the kick failed: %s", id, tostring(r.reason)) end
        end)
      else
        self.events:player_connected(p)
      end
    else
      self.online[c.id] = p
    end
    local pawn = self:pawn(c.pc)
    if pawn then
      local v = pawn:K2_GetActorLocation()
      self.lastPos[c.id] = { x = v.X, y = v.Y, z = v.Z }
      local okD, dying = pcall(function() return pawn.Dying end)
      dying = okD and dying == true
      local was = self.alive[c.id]
      if dying and was ~= false then
        self.events:player_death({ player = p, position = self.lastPos[c.id] }, "death|" .. c.id .. "|" .. nowMs)
      end
      self.alive[c.id] = not dying
    end
  end
  for id, p in pairs(self.online) do
    if not seen[id] then
      self.online[id] = nil
      self.alive[id] = nil
      self.events:player_disconnected(p)
    end
  end
end

function Game:is_banned(id)
  return self:category_of(id) == M.CATEGORY.Blacklisted
end

function Game:tick(nowMs)
  local t0 = self:now_us()
  local marks, last = nil, t0
  local function mark(name)
    local t = self:now_us()
    if t - last >= M.SLOW_STEP_US then
      marks = marks or {}
      marks[#marks + 1] = string.format("%s=%dms", name, math.floor((t - last) / 1000))
    end
    last = t
  end
  self:roster_poll(nowMs); mark("roster")
  if self.consoleJob or #self.consoleJobs > 0 then self:console_pump() end
  mark("console")
  local every = (self.unidentified or #self.waiters > 0) and M.ROSTER_FAST_MS or M.ROSTER_MS
  if self:world_loaded() and nowMs - self.lastRoster >= every then self:roster_request(nowMs) end
  mark("rosterRequest")
  if #self.waiters > 0 then self:run_waiters(nowMs) end
  mark("waiters")
  if #self.teleports > 0 then self:run_teleports(nowMs) end
  mark("teleports")
  if #self.leaving > 0 then self:run_leaving(nowMs) end
  mark("leaving")
  if not self.catalogKicked and self:world_loaded() then
    self.catalogKicked = true
    pcall(self.catalog_start, self)
  end
  local c = self.catalogs.items
  if c and c.started and not c.done then self:catalog_step(M.CATALOG_BUDGET_US) end
  mark("catalog")
  if #self.delayedKicks > 0 then self:process_delayed_kicks(nowMs) end
  if self.exitPlan then self:run_exit(nowMs) end
  if self.events and nowMs - self.lastPoll >= M.POLL_MS then
    self.lastPoll = nowMs
    local ok, err = pcall(self.poll, self, nowMs)
    if not ok then self.log:warn("poll: %s", tostring(err)) end
  end
  mark("poll")
  if nowMs - self.lastBanCheck >= M.BAN_CHECK_EVERY_MS then
    self.lastBanCheck = nowMs
    pcall(self.expire_bans, self, self:now_epoch())
  end
  mark("bans")
  local dt = self:now_us() - t0
  self.perf.ticks = self.perf.ticks + 1
  self.perf.totalUs = self.perf.totalUs + dt
  if dt > self.perf.maxUs then self.perf.maxUs = dt end
  if marks then self.log:info("slow game tick %dms: %s", math.floor(dt / 1000), table.concat(marks, " ")) end
end

function Game:perf_summary()
  local p = self.perf
  local avg = p.ticks > 0 and math.floor(p.totalUs / p.ticks) or 0
  return string.format("gameThread ticks=%d avgUs=%d maxUs=%d catalogMs=%d", p.ticks, avg, p.maxUs,
    math.floor(p.catalogUs / 1000))
end

M.ACTION_FUNCTIONS = {
  "reachability", "list_players", "get_player", "get_player_location", "get_player_inventory", "list_items",
  "list_entities", "list_locations", "list_bans", "execute_command", "send_message", "give_item",
  "teleport_player", "kick_player", "ban_player", "unban_player", "shutdown",
}

M.Game = Game

return M
