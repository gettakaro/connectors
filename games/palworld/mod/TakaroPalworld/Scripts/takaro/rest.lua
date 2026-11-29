-- Client for the Palworld dedicated server's own REST API (PalRESTAPISubsystem, docs.palworldgame.com) on loopback.
-- The HTTP itself runs on the native DLL's worker threads (takaro_http_request / takaro_http_poll); this module only
-- queues requests, matches answers to callbacks and decodes JSON. Nothing here blocks the game thread.
--
-- The REST API is used only for what the engine does not reflect to UE4SS: the players' platform user ids
-- ("steam_<id>"), IPs and pings, kick/ban/unban on the game's own ban list, save and shutdown.
local json = require("takaro.json")
local util = require("takaro.util")

local M = {}

M.TIMEOUT_MS = 5000
M.SETTINGS_FILE = "Pal/Saved/Config/WindowsServer/PalWorldSettings.ini"

-- Reads RESTAPIEnabled, RESTAPIPort and AdminPassword from PalWorldSettings.ini text (one OptionSettings=(...) line).
function M.parse_settings(text)
  text = tostring(text or "")
  local line = text:match("OptionSettings%s*=%s*(%b())")
  if not line then return nil end
  local function value(key)
    local q = line:match("[,(]%s*" .. key .. "%s*=%s*\"([^\"]*)\"")
    if q then return q end
    return line:match("[,(]%s*" .. key .. "%s*=%s*([^,)]*)")
  end
  local enabled = (value("RESTAPIEnabled") or ""):lower() == "true"
  local port = tonumber(value("RESTAPIPort") or "")
  return { enabled = enabled, port = port and math.floor(port) or 8212, adminPassword = value("AdminPassword") or "" }
end

-- The Pal folder of the server: <root>/Pal/Binaries/Win64/ue4ss/Mods/<mod> -> <root>.
function M.server_root(modDir)
  local d = tostring(modDir or ""):gsub("\\", "/"):gsub("/+$", "")
  for _ = 1, 6 do d = d:match("^(.*)/[^/]*$") or d end
  return d
end

local Rest = {}
Rest.__index = Rest

-- opts: request(method, url, user, pass, body, timeoutMs) -> id, poll() -> id, status, body, now(), log,
--       url ("http://127.0.0.1:8212"), password
function M.new(opts)
  local r = setmetatable({}, Rest)
  r.request_fn, r.poll_fn, r.now, r.log = opts.request, opts.poll, opts.now, opts.log
  r.url = (util.opt_string(opts.url) or ""):gsub("/+$", "")
  r.password = opts.password or ""
  r.pending = {}
  r.stats = { requests = 0, ok = 0, failed = 0, lastOkAt = nil, lastError = nil }
  return r
end

function Rest:configured()
  return self.url ~= "" and self.password ~= "" and type(self.request_fn) == "function"
end

-- cb(ok, value_or_reason, status). value is the decoded JSON (or the raw body when it is not JSON).
function Rest:call(method, path, body, cb)
  if not self:configured() then
    cb(false, "REST API not configured: set RESTAPIEnabled=True and an AdminPassword in PalWorldSettings.ini")
    return
  end
  local text = ""
  if body ~= nil then text = json.encode(body) end
  local ok, id = pcall(self.request_fn, method, self.url .. path, "admin", self.password, text, M.TIMEOUT_MS)
  if not ok or type(id) ~= "number" or id <= 0 then
    self.stats.failed = self.stats.failed + 1
    cb(false, "REST request refused: " .. (ok and "queue full or bad URL" or tostring(id)))
    return
  end
  self.stats.requests = self.stats.requests + 1
  self.pending[id] = { cb = cb, at = self.now(), path = path }
end

function Rest:get(path, cb) self:call("GET", path, nil, cb) end
function Rest:post(path, body, cb) self:call("POST", path, body or json.object({}), cb) end

-- Drains finished requests; called once per tick on the game thread.
function Rest:tick()
  if type(self.poll_fn) ~= "function" then return end
  for _ = 1, 64 do
    local id, status, body = self.poll_fn()
    if not id then break end
    local p = self.pending[id]
    self.pending[id] = nil
    if p then
      if status and status >= 200 and status < 300 then
        self.stats.ok = self.stats.ok + 1
        self.stats.lastOkAt = self.now()
        local value = body
        if type(body) == "string" and body:match("^%s*[%[{]") then
          local okj, decoded = pcall(json.decode, body)
          if okj then value = decoded end
        end
        local okc, err = pcall(p.cb, true, value, status)
        if not okc and self.log then self.log:error("REST %s callback failed: %s", p.path, tostring(err)) end
      else
        self.stats.failed = self.stats.failed + 1
        local why
        if status == 0 then why = "REST API unreachable (" .. util.truncate(tostring(body), 120) .. ")"
        elseif status == 401 then why = "REST API refused the AdminPassword (401)"
        else why = "REST " .. p.path .. " answered HTTP " .. tostring(status) .. ": " .. util.truncate(tostring(body), 160) end
        self.stats.lastError = why
        local okc, err = pcall(p.cb, false, why, status)
        if not okc and self.log then self.log:error("REST %s callback failed: %s", p.path, tostring(err)) end
      end
    end
  end
  -- The native side always answers (its own timeout), so this only guards against a lost answer.
  local now = self.now()
  for id, p in pairs(self.pending) do
    if now - p.at > M.TIMEOUT_MS * 3 then
      self.pending[id] = nil
      pcall(p.cb, false, "REST " .. p.path .. " gave no answer")
    end
  end
end

return M
