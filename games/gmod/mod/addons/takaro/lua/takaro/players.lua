-- Every player the server has seen: the wire shape, and the last known name and position for players who left.
-- Plain Lua 5.1; a "player" here is the plain record game.lua makes from a player entity.
local json = TakaroInclude("takaro/json.lua")

local Players = {}
Players.__index = Players

local KEEP = 5000

function Players.isSteamId(id) return type(id) == "string" and id:match("^7656119%d%d%d%d%d%d%d%d%d%d$") ~= nil end

function Players.new(saved)
	local self = setmetatable({ byId = {}, count = 0 }, Players)
	for _, r in ipairs(saved or {}) do
		if type(r) == "table" and r.gameId and r.name and not self.byId[r.gameId] then
			self.byId[r.gameId] = r
			self.count = self.count + 1
		end
	end
	return self
end

function Players:touch(p, now)
	local r = self.byId[p.gameId]
	if not r then
		r = { gameId = p.gameId }
		self.byId[p.gameId] = r
		self.count = self.count + 1
	end
	r.name, r.seen = p.name, now
	if p.position then r.position, r.map = p.position, p.map end
	self.dirty = true
	return r
end

function Players:get(id) return self.byId[id] end

-- A real name, or nil: listBans must never invent one, because Takaro writes it onto the player.
function Players:name(id) return self.byId[id] and self.byId[id].name end

function Players:save()
	self.dirty = false
	local rows = json.array({})
	for _, r in pairs(self.byId) do rows[#rows + 1] = r end
	if #rows > KEEP then
		table.sort(rows, function(a, b) return (a.seen or 0) > (b.seen or 0) end)
		for i = #rows, KEEP + 1, -1 do
			self.byId[rows[i].gameId] = nil
			rows[i] = nil
		end
		self.count = KEEP
	end
	return rows
end

-- IGamePlayer. ip and ping only for a live record.
function Players.wire(p)
	local o = { gameId = p.gameId, name = p.name or p.gameId }
	if Players.isSteamId(p.gameId) then
		o.steamId = p.gameId
		o.platformId = "steam:" .. p.gameId
	else
		o.platformId = "gmod:" .. p.gameId
	end
	o.ip, o.ping = p.ip, p.ping
	return o
end

return Players
