-- Hooks the connector into the game and turns what happens into messages for the relay.
-- The server runs with --strictLua: an uncaught error stops it, so every entry point here runs under pcall.
Takaro = Takaro or {}
local T = Takaro
local json, link, game = TakaroJson, TakaroLink, TakaroGame

T.VERSION = "0.1.0" -- x-release-please-version
T.SCAN = 0.25            -- seconds between player scans
T.SNAPSHOT = 5           -- seconds between full player lists for the relay
T.online = {}            -- id -> { name, dead, kills }
T.scanAt, T.snapshotAt = 0, 0
T.errors = 0

local function now() return turf.omp_get_wtime() end

local function report(where, err)
	T.errors = T.errors + 1
	if T.errors <= 50 then
		print("[Takaro] error in " .. where .. ": " .. tostring(err))
		if link.connected() then link.send("warn", json.encode(where .. ": " .. tostring(err)), "log") end
	end
end

local function guard(where, f, ...)
	local ok, err = pcall(f, ...)
	if not ok then report(where, err) end
	return ok
end

local function emit(command, value, kind)
	link.send(command, json.encode(value), kind)
end

-- ------------------------------------------------------------------ requests from the relay

local function request(payload)
	local msg, why = json.decode(payload)
	if type(msg) ~= "table" then report("request", why) return end
	local id, name, args = msg[1], msg[2], msg[3]
	if type(args) ~= "table" then args = {} end
	local f = game.calls[name]
	if not f then
		link.send("res", tostring(id) .. "|err|unknown function '" .. tostring(name) .. "'")
		return
	end
	local ok, result = pcall(f, args)
	if ok then
		local encoded, err = pcall(json.encode, result)
		if encoded then link.send("res", tostring(id) .. "|ok|" .. err)
		else link.send("res", tostring(id) .. "|err|cannot encode the answer: " .. tostring(err)) end
	else
		link.send("res", tostring(id) .. "|err|" .. tostring(result))
	end
end

link.onMessage = function(command, payload)
	if command == "req" then request(payload) end
end

-- A new relay: tell it who is here, so it can settle what it missed.
link.onRelay = function()
	emit("hello", { version = T.VERSION, players = game.players() })
end

-- ------------------------------------------------------------------ player scan: joins, leaves, deaths, kills

local function credentials(P)
	local c = P:getCredentials()
	return c.kills or 0, c.nBanditKills or 0
end

local function scan()
	local PC = turf.NetworkHandler.getInstance():getPlayerContainer()
	local seen, died, killers = {}, {}, {}
	for i = 0, PC:getNPlayers() - 1 do
		local P = PC:get(i)
		if P then
			local id = P:getId()
			local kills, bandits = credentials(P)
			local dead = P:getRpgStats():isDead() and true or false
			local before = T.online[id]
			seen[id] = true
			if not before then
				T.online[id] = { name = P:getName(), dead = dead, kills = kills, bandits = bandits }
				emit("join", game.row(P))
			else
				if dead and not before.dead then died[#died + 1] = P end
				local more = (kills - before.kills) + (bandits - before.bandits)
				if more > 0 then killers[#killers + 1] = { P = P, n = more, bandits = bandits - before.bandits } end
				before.dead, before.kills, before.bandits, before.name = dead, kills, bandits, P:getName()
			end
		end
	end
	for id, p in pairs(T.online) do
		if not seen[id] then
			T.online[id] = nil
			emit("leave", { id, p.name })
		end
	end
	-- A player's death in the same scan as another player's kill: that player is the attacker.
	for _, P in ipairs(died) do
		local attacker = json.null
		for k, kill in ipairs(killers) do
			if kill.P:getId() ~= P:getId() and kill.n > 0 then
				attacker = kill.P:getId()
				kill.n = kill.n - 1
				break
			end
		end
		local row = game.row(P)
		emit("death", { row[1], attacker, row[3], row[4], row[5] })
	end
	-- Kills left over were not players: mobs, bandits, police.
	for _, kill in ipairs(killers) do
		for _ = 1, kill.n do
			local P = kill.P
			local entity = kill.bandits > 0 and "Bandit" or "NPC"
			kill.bandits = math.max(0, kill.bandits - 1)
			local weapon = json.null
			local slot = P:getInventory():get(P:getInventorySlot())
			if slot and not slot:isEmpty() then
				local it = turf.NetworkHandler.getInstance():getItemTypeContainer():get(slot:getType())
				weapon = it and it:getName() or json.null
			end
			emit("kill", { P:getId(), entity, weapon, game.row(P)[3], game.row(P)[4], game.row(P)[5] })
		end
	end
end

local function poll()
	local t = now()
	if t >= T.scanAt then
		T.scanAt = t + T.SCAN
		guard("scan", scan)
	end
	if t >= T.snapshotAt and link.connected() then
		T.snapshotAt = t + T.SNAPSHOT
		guard("snapshot", function() emit("players", game.players(), "tick") end)
	end
	guard("shutdown", game.pollShutdown)
	link.flush()
	if math.floor(t) % 30 == 0 then link.sweep() end
end

-- ------------------------------------------------------------------ chat

-- Every chat line and slash command passes processCommand; plain chat has command "". The wrapper reports the
-- lines the game will show (the player has voice) and then lets the game do its own work.
local gameProcessCommand = processCommand
function processCommand(NH, P, command, argv, rawstr)
	guard("chat", function()
		if not P then return end
		local voiced = P:isVoice() or P:isHOp() or P:isOp() or P:isSOp() or P:isAdmin()
		if not voiced then return end
		local c = string.lower(command or "")
		if c == "" and rawstr and rawstr ~= "" then
			emit("chat", { P:getId(), "global", rawstr, json.null })
		elseif c == "m" and argv and #argv >= 3 then
			local PC = P:getPlayerContainer()
			local to = PC:get(PC:getIndexByNameCi(argv[2]))
			if to then
				local words = {}
				for i = 3, #argv do words[#words + 1] = argv[i] end
				emit("chat", { P:getId(), "whisper", table.concat(words, " "), to:getId() })
			end
		end
	end)
	return gameProcessCommand(NH, P, command, argv, rawstr)
end

-- ------------------------------------------------------------------ the external API

defineExternalCommandsTable[#defineExternalCommandsTable + 1] = { "takaro | relay secret", function(NH)
	local secret = tonumber(TAKARO_SECRET) or 0
	if secret == 0 then
		print("[Takaro] no secret in mods/takaro/scripts/takaro_settings.lua yet: start the Takaro relay once, then restart the server")
		return
	end
	NH:setExternalSecret(secret)
	print("[Takaro] connector " .. T.VERSION .. " waiting for the relay")
end }

local gameOnExternalMessage = onExternalMessage
function onExternalMessage(handle, message)
	guard("receive", link.receive, handle, message)
	if gameOnExternalMessage then return gameOnExternalMessage(handle, message) end
end

local gameExternalPoll = externalPoll
function externalPoll()
	guard("poll", poll)
	if gameExternalPoll then return gameExternalPoll() end
end
