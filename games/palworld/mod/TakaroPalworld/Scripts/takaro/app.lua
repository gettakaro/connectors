-- Wires config, logger, protocol client, action router, event adapter and game adapter together and drives
-- them from one tick (UE4SS LoopAsync). Native transport functions are injected, so tests run it unchanged.
local json = require("takaro.json")
local util = require("takaro.util")
local config = require("takaro.config")
local logmod = require("takaro.log")
local players = require("takaro.players")
local protocol = require("takaro.protocol")
local actions = require("takaro.actions")
local events = require("takaro.events")
local game = require("takaro.game")
local sha256 = require("takaro.sha256")
local v1 = require("takaro.v1")
local profile = require("takaro.profile")

local M = {}

M.VERSION = "0.3.0" -- x-release-please-version
M.MAX_NOTICES_PER_TICK = 500
M.STATUS_EVERY_MS = 60000
M.SAVE_KNOWN_EVERY_MS = 30000
M.IDENTITY_FILE = "TakaroIdentity.txt"
M.REGISTERED_FILE = game.REGISTERED_FILE
M.FIRST_CONNECT_WAIT_MS = 15 * 60 * 1000 -- a catalogue that never finishes must not keep a new server off Takaro
M.KNOWN_FILE = "known-players.json"
M.UNSENT_FILE = "takaro-unsent.json" -- joins and leaves Takaro has not confirmed yet
M.SAVE_UNSENT_EVERY_MS = 1000
M.GAME_VERSION_RETRY_MS = 10000
-- All of this mod's Lua runs on the game thread, which can stall while the world loads. A connector that identified
-- before a stall leaves Takaro waiting on every request until they time out, so it connects only once the world is
-- loaded and the game thread has ticked steadily for READY_SETTLE_MS.
M.READY_SETTLE_MS = 10000
M.READY_STALL_MS = 2000 -- a longer gap between two ticks is a stall and restarts the settle window
M.READY_MAX_WAIT_MS = 10 * 60 * 1000 -- a world that never reports loaded must not keep the server off Takaro

local App = {}
App.__index = App

M.default_fs = {
  read = function(path)
    local f = io.open(path, "rb")
    if not f then return nil end
    local s = f:read("a")
    f:close()
    return s
  end,
  write = function(path, text)
    local f = io.open(path, "wb")
    if not f then return false end
    local ok = f:write(text)
    return f:close() == true and ok ~= nil
  end,
}

-- opts: native = { connect, disconnect, send, poll, close, identified, status, log, now_ms }, mod_dir,
--       env (UE4SS globals for the game adapter), fs, game (optional adapter override for tests)
function M.new(opts)
  local a = setmetatable({}, App)
  a.native = opts.native
  a.dir = opts.mod_dir or "."
  a.env = opts.env
  a.fs = opts.fs or M.default_fs
  a.game_override = opts.game
  a.timers = {}
  a.started = false
  return a
end

function App:now()
  return self.native.now_ms and self.native.now_ms() or math.floor(os.time() * 1000)
end

function App:schedule(delayMs, fn)
  self.timers[#self.timers + 1] = { at = self:now() + delayMs, fn = fn }
end

function App:identity_token()
  if self.cfg.identityToken ~= "" then return self.cfg.identityToken end
  local path = self.dir .. "/" .. M.IDENTITY_FILE
  local existing = self.fs.read(path)
  existing = existing and util.trim(existing) or ""
  if existing ~= "" then return existing end
  math.randomseed(os.time() + (self:now() % 100000))
  local hex = {}
  for i = 1, 32 do hex[i] = string.format("%x", math.random(0, 15)) end
  local token = "palworld-" .. table.concat(hex)
  if not self.fs.write(path, token .. "\n") then
    self.log:warn("cannot write %s; the identity token changes on every start", M.IDENTITY_FILE)
  end
  return token
end

function App:start()
  if self.started then return end
  self.started = true
  self.log = logmod.new(self.native.log)
  self.cfg = config.load(self.dir, self.fs)
  self.log:add_secret(self.cfg.registrationToken)
  self.log:add_secret(self.cfg.identityToken)
  self.log:info("TakaroPalworld %s starting; config %s", M.VERSION, config.describe(self.cfg))
  if self.cfg.created then self.log:info("created %s; fill in REGISTRATION_TOKEN and restart", config.FILE_NAME) end
  if #self.cfg.unknownKeys > 0 then
    self.log:warn("unknown keys in %s: %s", config.FILE_NAME, table.concat(self.cfg.unknownKeys, ","))
  end
  self.identityToken = self:identity_token()
  self.log:add_secret(self.identityToken)

  self.known = players.new_store()
  local saved = self.fs.read(self.dir .. "/" .. M.KNOWN_FILE)
  if saved then
    local ok, list = pcall(json.decode, saved)
    if ok then self.known:load_list(list) end
  end
  self.lastKnownSave = self:now()
  self.lastStatus = self:now()
  self.gameVersion = nil -- the running Palworld build, read from the server once it is available
  self.nextVersionTry = 0
  local icon, why = profile.load_icon(self.fs, self.dir)
  self.icon = icon
  if icon then
    self.log:info("game icon %s: %d bytes, revision %s", profile.ICON_FILE, icon.size, icon.revision)
  else
    self.log:warn("no game icon declared: %s", tostring(why))
  end

  -- Which Takaro server the saved joins, leaves and online players belong to; nil (nothing kept) without a token.
  self.account = self.cfg.registrationToken ~= "" and self:account_digest() or nil
  self.game = self.game_override or game.new(self.env, self.log, { mod_dir = self.dir, config = self.cfg, fs = self.fs,
    account = self.account })
  self.game.known = self.known
  self.router = actions.new({
    game = self.game, known = self.known, config = self.cfg, log = self.log,
    schedule = function(ms, fn) self:schedule(ms, fn) end,
  })
  self.client = protocol.new({
    transport = self.native,
    log = self.log,
    now = function() return self:now() end,
    log_frames = self.cfg.logFrames,
    identify = function()
      local gameSlug, connector = profile.identity(M.VERSION)
      return { identityToken = self.identityToken, registrationToken = self.cfg.registrationToken,
        name = self.cfg.serverName, game = gameSlug, connector = connector }
    end,
    offer_v1 = self.cfg.protocol >= 1,
    manifest = function() return v1.manifest(profile.capability(self.gameVersion, self.icon)) end,
    on_request = function(action, args, reply, info)
      -- getGameIcon is a protocol 1 action (Takaro only asks when game.profile declares an icon)
      if action == "getGameIcon" and info and info.version == 1 then return reply(profile.icon_response(self.icon)) end
      self.router:handle(action, args, reply)
    end,
    timeout_payload = function(action, why, rawArgs) return self.router:fallback(action, why, rawArgs) end,
  })
  self.savedKept, self.lastUnsentSave = 0, 0
  -- Without a registration token no player events are collected: they would reach whichever server the token
  -- later belongs to.
  if self.account then
    self:restore_unsent() -- before the game hooks: these are older than anything the game reports now
    self.events = events.new({ client = self.client, known = self.known, log = self.log,
      now = function() return self:now() end })
  end
  self:read_game_version(self:now())

  if self.events then
    local ok, res = pcall(self.game.start_events, self.game, self.events)
    if not ok then
      self.log:error("game event hooks failed: %s", tostring(res))
    elseif type(res) == "table" and res.ok == false then
      self.log:warn("game event hooks not installed: %s", tostring(res.reason))
    end
  end

  if self.cfg.registrationToken == "" then
    self.log:warn("REGISTRATION_TOKEN is empty in %s; not connecting to Takaro and not collecting player events",
      config.FILE_NAME)
    return
  end
  -- Takaro reads the item and entity catalogues right after a server registers and then only hourly, so a new server
  -- registers once they are ready, or it stays without items for up to an hour.
  local marker = self.fs.read(self.dir .. "/" .. M.REGISTERED_FILE)
  self.registered = marker ~= nil and util.trim(marker) == self:registration_digest()
  local now = self:now()
  if self.game.catalogs_done and not self.registered then
    self.log:info("not registered yet: connecting to Takaro once the item catalogue is ready")
    self.connectBy = now + M.FIRST_CONNECT_WAIT_MS
  end
  self.readyBy = now + M.READY_MAX_WAIT_MS
  self.pendingConnect = true
  if self.game.world_loaded then self.log:info("connecting to Takaro once the world is loaded and the game thread is steady") end
  self:maybe_connect(now)
end

-- Whether the game can answer Takaro: the world is loaded and the game thread has not stalled for READY_SETTLE_MS.
-- Called once per tick, so the gap since the previous call is the gap between two game-thread ticks.
function App:game_ready(now)
  if self.readyAt or not self.game.world_loaded then return true end
  local okW, loaded = pcall(self.game.world_loaded, self.game)
  loaded = okW and loaded == true
  local last = self.lastReadyCheck
  self.lastReadyCheck = now
  if loaded and last and now - last > M.READY_STALL_MS and self.settleFrom then
    self.log:info("game thread stalled %d ms after the world loaded; waiting until it is steady", now - last)
    self.settleFrom = nil
  end
  if not loaded then
    self.settleFrom = nil
  elseif not self.settleFrom then
    self.settleFrom = now
  end
  if self.settleFrom and now - self.settleFrom >= M.READY_SETTLE_MS then
    self.readyAt = now
    self.log:info("world loaded and game thread steady for %d s", math.floor((now - self.settleFrom) / 1000))
    return true
  end
  if now >= self.readyBy then
    self.readyAt = now
    self.log:warn("world not reported ready after %d s; connecting anyway", math.floor(M.READY_MAX_WAIT_MS / 1000))
    return true
  end
  return false
end

function App:maybe_connect(now)
  if not self.pendingConnect or not self:game_ready(now) then return end
  if self.connectBy and now < self.connectBy and not self.game:catalogs_done() then return end
  self.pendingConnect, self.connectBy = nil, nil
  self:connect()
end

-- The registration marker holds a digest of the Takaro URL and identity, so a server pointed at another Takaro or
-- given another identity waits for its catalogues again like a new server.
function App:registration_digest()
  return sha256.hex(tostring(self.cfg.url) .. "\n" .. tostring(self.identityToken))
end

-- The Takaro server that events are collected for: URL, identity and registration token. Saved joins and leaves
-- from another one are dropped, never sent to this one.
function App:account_digest()
  return sha256.hex("account\n" .. tostring(self.cfg.url) .. "\n" .. tostring(self.identityToken) .. "\n"
    .. tostring(self.cfg.registrationToken))
end

function App:restore_unsent()
  local path = self.dir .. "/" .. M.UNSENT_FILE
  local saved = self.fs.read(path)
  if not saved then return end
  local ok, file = pcall(json.decode, saved)
  if not ok or type(file) ~= "table" or file.account ~= self.account or type(file.events) ~= "table" then
    self.log:warn("%s was saved for another Takaro server or connector version; its joins and leaves are dropped",
      M.UNSENT_FILE)
    self.fs.write(path, json.encode({ account = self.account, events = {} }))
    return
  end
  for _, e in ipairs(file.events) do
    if type(e) == "table" and protocol.KEPT_EVENTS[e.type] and type(e.data) == "table" then
      self.client:send_event(e.type, e.data)
    end
  end
end

function App:save_unsent(now)
  local changes = self.client.keptChanges
  if not self.account or changes == self.savedKept or now - self.lastUnsentSave < M.SAVE_UNSENT_EVERY_MS then return end
  self.lastUnsentSave = now
  local ok, text = pcall(json.encode, { account = self.account, events = self.client:kept_events() })
  if ok and self.fs.write(self.dir .. "/" .. M.UNSENT_FILE, text) then self.savedKept = changes end
end

function App:connect()
  if not self.native.connect(self.cfg.url, self.cfg.caFile) then
    self.log:error("native transport refused the Takaro URL (must be wss://host[:port]/path)")
  end
end

function App:tick()
  for _ = 1, M.MAX_NOTICES_PER_TICK do
    local kind, epoch, text = self.native.poll()
    if not kind then break end
    self.client:handle_notice(kind, epoch, text)
  end
  self.client:tick()
  local now = self:now()
  if self.game.tick then
    local okg, errg = pcall(self.game.tick, self.game, now)
    if not okg then self.log:error("game tick failed: %s", tostring(errg)) end
  end
  self:maybe_connect(now)
  self:save_unsent(now)
  if self.client.identified and not self.registered then
    self.registered = self.fs.write(self.dir .. "/" .. M.REGISTERED_FILE, self:registration_digest() .. "\n") == true
  end
  self:read_game_version(now)
  if #self.timers > 0 then
    local due, keep = {}, {}
    for _, t in ipairs(self.timers) do
      if now >= t.at then due[#due + 1] = t else keep[#keep + 1] = t end
    end
    self.timers = keep
    for _, t in ipairs(due) do
      local ok, err = pcall(t.fn)
      if not ok then self.log:error("timer failed: %s", tostring(err)) end
    end
  end
  if self.known.dirty and now - self.lastKnownSave >= M.SAVE_KNOWN_EVERY_MS then
    self.lastKnownSave = now
    local ok, text = pcall(json.encode, self.known:to_list())
    if ok and self.fs.write(self.dir .. "/" .. M.KNOWN_FILE, text) then self.known.dirty = false end
  end
  if now - self.lastStatus >= M.STATUS_EVERY_MS then
    self.lastStatus = now
    self:log_status()
  end
end

-- Reads the running game build (retried until the engine has it) and re-declares game.profile with it.
function App:read_game_version(now)
  if self.gameVersion or now < self.nextVersionTry or not self.game.game_version then return end
  self.nextVersionTry = now + M.GAME_VERSION_RETRY_MS
  local ok, res = pcall(self.game.game_version, self.game)
  local v = ok and type(res) == "table" and res.ok and profile.clean_version(res.value) or nil
  if not v then return end
  self.gameVersion = v
  self.log:info("game build %s", v)
  self.client:update_manifest()
end

-- tick() that never lets an error escape into UE4SS's loop
function App:tick_safe()
  local ok, err = pcall(self.tick, self)
  if not ok and self.log then self.log:error("tick failed: %s", tostring(err)) end
end

function App:log_status()
  local s = self.client:status()
  self.log:info("status identified=%s protocol=%d gameServerId=%s requests=%d responses=%d timeouts=%d events sent=%d "
    .. "confirmed=%d queued=%d inflight=%d dropped=%d errorFrames=%d acks=%d eventErrors=%d", tostring(s.identified),
    s.protocolVersion, tostring(s.gameServerId), s.requests, s.responses, s.timeouts, s.eventsSent, s.eventsConfirmed, s.queuedEvents,
    s.inflightEvents, s.eventsDropped, s.errorFrames, s.acks, s.eventErrors)
  if self.game.perf_summary then self.log:info("perf %s", self.game:perf_summary()) end
end

function App:stop()
  if self.native.disconnect then self.native.disconnect() end
end

return M
