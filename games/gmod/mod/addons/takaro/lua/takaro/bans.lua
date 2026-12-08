-- The connector's ban list: SteamID64 -> { reason, expiresAt (unix seconds, nil = permanent), name }.
-- The engine's own ban list has no reasons and forgets timed bans on restart, so joins are checked against this list
-- (game.lua, CheckPassword). Plain Lua 5.1.
local json = TakaroInclude("takaro/json.lua")

local Bans = {}
Bans.__index = Bans

function Bans.new(saved)
	local self = setmetatable({ byId = {} }, Bans)
	for _, b in ipairs(saved or {}) do
		if type(b) == "table" and b.gameId then self.byId[b.gameId] = b end
	end
	return self
end

function Bans:add(id, name, reason, expiresAt) self.byId[id] = { gameId = id, name = name, reason = reason, expiresAt = expiresAt } end

function Bans:remove(id)
	local had = self.byId[id] ~= nil
	self.byId[id] = nil
	return had
end

-- The ban in force for this id, or nil. An expired ban is removed on the way.
function Bans:active(id, now)
	local b = self.byId[id]
	if b and b.expiresAt and b.expiresAt <= now then
		self.byId[id] = nil
		return nil, true
	end
	return b
end

function Bans:list(now)
	local ids, rows = {}, json.array({})
	for id in pairs(self.byId) do ids[#ids + 1] = id end
	table.sort(ids)
	for _, id in ipairs(ids) do rows[#rows + 1] = self:active(id, now) end
	return rows
end

return Bans
