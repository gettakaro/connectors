-- The connector's ban list: SteamID64 -> { reason, expiresAt (unix seconds, nil = permanent), name }. While problem is set
-- (the saved list could not be read) no ban is changed or listed.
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

-- The rows of a saved ban file, or nil and why. One row that cannot be read makes the whole file unreadable: saving
-- what is left would delete that ban.
function Bans.decode(text)
	local rows, why = json.decode(text)
	if rows == nil then return nil, "not JSON (" .. tostring(why) .. ")" end
	if type(rows) ~= "table" or getmetatable(rows) ~= getmetatable(json.array()) then return nil, "not a list" end
	for i, b in ipairs(rows) do
		if type(b) ~= "table" or type(b.gameId) ~= "string" or b.gameId == "" or (b.expiresAt ~= nil and type(b.expiresAt) ~= "number")
			or (b.reason ~= nil and type(b.reason) ~= "string") or (b.name ~= nil and type(b.name) ~= "string") then
			return nil, "row " .. i .. " is not a ban"
		end
	end
	return rows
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
