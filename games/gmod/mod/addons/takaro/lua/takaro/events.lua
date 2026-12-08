-- Turns what happens in the game into Takaro's events. Takes plain records, so the tests can drive it. Takaro refuses
-- an event with a field it does not know, so every payload holds exactly the fields of its DTO.
local Players = TakaroInclude("takaro/players.lua")

local Events = {}
Events.__index = Events

local REJOIN_SECONDS = 180

-- deps: emit(type, data), map(), now(), unix(), changed() (the set of online players changed), log(level, text)
function Events.new(deps, players, config)
	return setmetatable({ deps = deps, players = players, config = config, online = {}, carried = {}, logWindow = deps.now(), logCount = 0, logDropped = 0 }, Events)
end

function Events:position(p)
	local pos = p.position
	return pos and { x = pos.x, y = pos.y, z = pos.z, dimension = p.map or self.deps.map() } or nil
end

-- Players who were online when the previous Lua state ended. A map change keeps them connected while they load the next
-- map, so they get no second player-connected, and a player-disconnected only when they do not come back in time.
-- After a restart (sameProcess = false) they are gone.
function Events:resume(previous, sameProcess)
	for _, p in ipairs(previous or {}) do
		if type(p) == "table" and p.gameId then
			self.players:touch(p, self.deps.unix())
			if sameProcess then self.carried[p.gameId] = { player = p, till = self.deps.now() + REJOIN_SECONDS }
			else self:emitLeft(p) end
		end
	end
end

function Events:emitLeft(p) self.deps.emit("player-disconnected", { player = Players.wire({ gameId = p.gameId, name = p.name }), position = self:position(p) }) end

function Events:connected(p)
	self.players:touch(p, self.deps.unix())
	if self.online[p.gameId] then return end
	self.online[p.gameId] = p
	local carried = self.carried[p.gameId]
	self.carried[p.gameId] = nil
	if not carried then self.deps.emit("player-connected", { player = Players.wire(p), position = self:position(p) }) end
	self.deps.changed()
end

function Events:disconnected(p)
	if not self.online[p.gameId] and not self.carried[p.gameId] then return end
	self.players:touch(p, self.deps.unix())
	self.online[p.gameId], self.carried[p.gameId] = nil, nil
	self:emitLeft(p)
	self.deps.changed()
end

function Events:tick()
	for id, c in pairs(self.carried) do
		if self.deps.now() >= c.till then
			self.carried[id] = nil
			self:emitLeft(c.player)
			self.deps.changed()
		end
	end
end

-- What resume() needs in the next Lua state.
function Events:snapshot()
	local rows = {}
	for _, p in pairs(self.online) do
		local last = self.players:get(p.gameId) or p
		rows[#rows + 1] = { gameId = p.gameId, name = last.name, position = last.position, map = last.map or self.deps.map() }
	end
	for _, c in pairs(self.carried) do rows[#rows + 1] = c.player end
	return rows
end

function Events:chat(p, text, team)
	if text == "" then return end
	self.deps.emit("chat-message", { player = Players.wire(p), msg = text, channel = team and "team" or "global", position = self:position(p) })
end

function Events:death(victim, attacker)
	local data = { player = Players.wire(victim), position = self:position(victim) }
	if attacker and attacker.gameId ~= victim.gameId then data.attacker = Players.wire(attacker) end
	self.deps.emit("player-death", data)
end

function Events:killed(p, entity, weapon)
	self.deps.emit("entity-killed", { player = Players.wire(p), entity = entity, weapon = weapon, position = self:position(p) })
end

-- The console arrives in pieces (Msg prints without a newline); a log event is one whole line.
function Events:console(text)
	if not self.config.forwardLog then return end
	local buffer = (self.partial or "") .. text
	self.partial = nil
	local from = 1
	while true do
		local nl = buffer:find("\n", from, true)
		if not nl then break end
		self:line(buffer:sub(from, nl - 1))
		from = nl + 1
	end
	if from <= #buffer then
		self.partial = buffer:sub(from)
		if #self.partial > 2000 then
			self:line(self.partial)
			self.partial = nil
		end
	end
end

-- At most logLinesPerMinute: Takaro limits log events per server and would drop the rest.
function Events:line(line)
	line = line:gsub("%s+$", "")
	if line == "" or line:find("^%[Takaro%]") then return end
	local now = self.deps.now()
	if now - self.logWindow >= 60 then
		if self.logDropped > 0 then self.deps.log("info", self.logDropped .. " console lines over LOG_LINES_PER_MINUTE were not sent to Takaro") end
		self.logWindow, self.logCount, self.logDropped = now, 0, 0
	end
	if self.logCount >= self.config.logLinesPerMinute then
		self.logDropped = self.logDropped + 1
		return
	end
	self.logCount = self.logCount + 1
	self.deps.emit("log", { msg = line:sub(1, 2000) })
end

return Events
