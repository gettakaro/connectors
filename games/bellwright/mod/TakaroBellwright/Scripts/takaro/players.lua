-- Player identity (IGamePlayer) and the last-known player store.
-- The game adapter names every player by a platform user id, "<platform>_<number>": steam_<SteamID64> for a Steam
-- account, eos_<product user id> for an Epic account. gameId is the number; the platform column Takaro matches on is
-- filled from the prefix (steamId, epicOnlineServicesId) and platformId is "<platform>:<number>" (steam:, eos:).
-- Only Takaro's IGamePlayer fields are ever emitted (Takaro rejects events with extra keys).
local util = require("takaro.util")

local M = {}

M.FIELDS = { "gameId", "name", "steamId", "epicOnlineServicesId", "xboxLiveId", "platformId", "ip", "ping" }

-- Bellwright user id prefix -> Takaro platformId prefix and the IGamePlayer column that carries the number.
M.PLATFORMS = {
  steam = { platform = "steam", column = "steamId" },
  gdk = { platform = "xbox", column = "xboxLiveId" },
  xbox = { platform = "xbox", column = "xboxLiveId" },
  eos = { platform = "eos", column = "epicOnlineServicesId" },
  ps5 = { platform = "psn" },
  psn = { platform = "psn" },
}
-- Takaro platformId prefix -> user id prefix.
M.USER_ID_PREFIX = { steam = "steam", xbox = "gdk", psn = "ps5", eos = "eos" }

function M.is_steam64(id)
  return type(id) == "string" and id:match("^7656%d%d%d%d%d%d%d%d%d%d%d%d%d$") ~= nil
end

-- "steam_76561198000000000" -> { platform = "steam", number = "76561198000000000", column = "steamId" }, or nil.
function M.parse_user_id(userId)
  if type(userId) ~= "string" then return nil end
  local prefix, number = userId:match("^(%a%w*)_(%w+)$")
  if not prefix or not number or #number > 64 then return nil end
  prefix = prefix:lower()
  local p = M.PLATFORMS[prefix]
  if p then return { platform = p.platform, number = number, column = p.column, prefix = prefix } end
  return { platform = prefix, number = number, prefix = prefix }
end

-- raw: whatever the game adapter produced, e.g. { userId = "steam_7656...", name = "Bob", ip = "1.2.3.4", ping = 30 },
-- or an already converted IGamePlayer ({ gameId, platformId, ... }, e.g. from the saved store).
-- Returns the IGamePlayer table or nil, reason.
function M.to_player(raw)
  if type(raw) ~= "table" then return nil, "player is not a table" end
  local parsed = M.parse_user_id(util.opt_string(raw.userId))
  if not parsed then
    local pid = util.opt_string(raw.platformId)
    local plat, num = (pid or ""):match("^(%a%w*):(%w+)$")
    if plat and num and num == util.opt_string(raw.gameId) then
      local prefix = M.USER_ID_PREFIX[plat] or plat
      parsed = M.parse_user_id(prefix .. "_" .. num)
    elseif M.is_steam64(util.opt_string(raw.steamId) or util.opt_string(raw.gameId)) then
      parsed = M.parse_user_id("steam_" .. (util.opt_string(raw.steamId) or util.opt_string(raw.gameId)))
    end
  end
  if not parsed then return nil, "no platform user id (got " .. tostring(raw.userId or raw.gameId) .. ")" end
  local id = parsed.number
  local name = util.opt_string(raw.name)
  if name == nil or util.trim(name) == "" then name = id end
  local p = { gameId = id, name = name, platformId = parsed.platform .. ":" .. id }
  if parsed.column then p[parsed.column] = id end
  local ip = util.opt_string(raw.ip)
  if ip and ip ~= "" then p.ip = ip end
  local ping = util.opt_number(raw.ping)
  if ping and ping >= 0 then p.ping = math.floor(ping + 0.5) end -- Takaro stores ping in an integer column
  return p
end

-- The Bellwright user id ("steam_7656...") of an IGamePlayer or a stored record.
function M.user_id(p)
  if type(p) ~= "table" then return nil end
  local plat, num = (util.opt_string(p.platformId) or ""):match("^(%a%w*):(%w+)$")
  if not plat then return nil end
  return (M.USER_ID_PREFIX[plat] or plat) .. "_" .. num
end

-- Takaro sends a player as { gameId }, { player = { gameId } }, { player = "<id>" } or a bare string/number.
function M.game_id_from_args(args)
  if type(args) ~= "table" then return util.opt_string(args) end
  local id = util.opt_string(args.gameId)
  if id then return id end
  local p = args.player
  if type(p) == "table" then
    id = util.opt_string(p.gameId)
    if id then return id end
    if type(p.player) == "table" then return util.opt_string(p.player.gameId) end
    return nil
  end
  return util.opt_string(p)
end

local Known = {}
Known.__index = Known

function M.new_store()
  return setmetatable({ byId = {}, dirty = false }, Known)
end

function Known:remember(player)
  if type(player) ~= "table" or not player.gameId then return end
  local old = self.byId[player.gameId]
  local copy = {}
  for _, f in ipairs(M.FIELDS) do copy[f] = player[f] end
  -- A placeholder name (the raw id) never replaces a real one, and a missing IP keeps the last one.
  if old and (copy.name == nil or copy.name == copy.gameId) and old.name and old.name ~= old.gameId then
    copy.name = old.name
  end
  if old and copy.ip == nil then copy.ip = old.ip end
  if not old or old.name ~= copy.name or old.ip ~= copy.ip or old.platformId ~= copy.platformId then self.dirty = true end
  copy.ping = nil -- ping is a live value; a stale one is worse than none
  self.byId[player.gameId] = copy
end

function Known:get(id)
  local p = self.byId[id]
  if not p then return nil end
  local copy = {}
  for k, v in pairs(p) do copy[k] = v end
  return copy
end

-- Always a valid IGamePlayer for getPlayer: the last-known record, or one built from the id
-- (Takaro rejects {}, null and error frames for getPlayer with a user-visible 400).
function Known:resolve(id)
  local p = self:get(id)
  if p then return p end
  id = tostring(id or "")
  p = { gameId = id, name = id }
  if M.is_steam64(id) then
    p.steamId = id
    p.platformId = "steam:" .. id
  end
  return p
end

function Known:to_list()
  local out = {}
  for _, p in pairs(self.byId) do out[#out + 1] = p end
  table.sort(out, function(a, b) return a.gameId < b.gameId end)
  return out
end

function Known:load_list(list)
  if type(list) ~= "table" then return end
  for _, raw in ipairs(list) do
    local p = M.to_player(raw)
    if p then self.byId[p.gameId] = p end
  end
  self.dirty = false
end

return M
