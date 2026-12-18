-- Hooks the connector into the game and turns what happens into messages for the relay.
-- The server runs with --strictLua: an uncaught error stops it, so every entry point here runs under pcall.
Takaro = Takaro or {}
local T = Takaro
local json, link, game = TakaroJson, TakaroLink, TakaroGame

T.VERSION = "0.1.0" -- x-release-please-version
T.SCAN = 0.25            -- seconds between player scans
T.SNAPSHOT = 5           -- seconds between full player lists for the relay
T.online = {}            -- id -> { name, dead, damage, hitAt }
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

-- A new relay: tell it who is here, so it can settle what it missed. It may also have lost its map, so the map
-- starts over (the crawl runs again while nobody is online).
link.onRelay = function()
	T.mapSeen, T.crawl = {}, nil
	emit("hello", { version = T.VERSION, players = game.players(), world = game.worldInfo() })
end

-- ------------------------------------------------------------------ player scan: joins, leaves, deaths, kills
--
-- The game has no Lua hook for a leave, a death or a kill, so the scan compares what it sees with the last scan.
-- A kill is credited to the player whose shot hit the victim last (the game's gun script, GunItem_OnUseCommon, is
-- wrapped below). Explosives and fists do not pass that script: then the player whose damage counter
-- (credentials.damageCaused) rose in the last seconds and who is closest is the attacker.

T.DAMAGE_WINDOW = 3     -- seconds a player's damage stays "recent"
T.KILL_RANGE = 200      -- blocks between the attacker and the victim at most
T.HIT_WINDOW = 5        -- seconds a shot that hit stays the likely cause of a death
T.hits = {}             -- "p<playerId>" or "e<world>:<entityId>" -> { by = playerId, weapon, at }
T.mobs = {}             -- entity key -> { kind, x, y, z } while the mob is alive
T.reported = {}         -- entity key -> time its kill was reported, so a kill is reported once

local function damageOf(P)
	local c = P:getCredentials()
	return c.damageCaused or 0
end

local function weaponOf(P)
	local slot = P:getInventory():get(P:getInventorySlot())
	if slot and not slot:isEmpty() then
		local it = turf.NetworkHandler.getInstance():getItemTypeContainer():get(slot:getType())
		local name = it and it:getName()
		if name and name ~= "" and name ~= "Remove" then return name end
	end
	return "Fists"
end

local function dist2(ax, ay, az, bx, by, bz)
	return (ax - bx) ^ 2 + (ay - by) ^ 2 + (az - bz) ^ 2
end

-- The online player (other than `except`) who shot the victim last, or else who dealt damage most recently near
-- the given point. Returns the player and the weapon name.
local function attacker(key, x, y, z, except, now)
	local hit = T.hits[key]
	T.hits[key] = nil
	if hit and now - hit.at <= T.HIT_WINDOW and hit.by ~= except then
		local P = turf.NetworkHandler.getInstance():getPlayerContainer():getPlayerById(hit.by)
		if P then return P, hit.weapon end
	end
	local best, bestD
	local PC = turf.NetworkHandler.getInstance():getPlayerContainer()
	for i = 0, PC:getNPlayers() - 1 do
		local P = PC:get(i)
		local o = P and T.online[P:getId()]
		if o and P:getId() ~= except and o.hitAt and now - o.hitAt <= T.DAMAGE_WINDOW then
			local d = dist2(x, y, z, P:getPos(0), P:getPos(1), P:getPos(2))
			if d <= T.KILL_RANGE ^ 2 and (not bestD or d < bestD) then best, bestD = P, d end
		end
	end
	return best, best and weaponOf(best)
end

local function scanPlayers(now)
	local PC = turf.NetworkHandler.getInstance():getPlayerContainer()
	local seen, died = {}, {}
	for i = 0, PC:getNPlayers() - 1 do
		local P = PC:get(i)
		if P then
			local id = P:getId()
			local dead = P:getRpgStats():isDead() and true or false
			local damage = damageOf(P)
			local o = T.online[id]
			seen[id] = true
			if not o then
				T.online[id] = { name = P:getName(), dead = dead, damage = damage }
				emit("join", game.row(P))
			else
				if damage > o.damage then o.hitAt = now end
				if dead and not o.dead then died[#died + 1] = P end
				o.dead, o.damage, o.name = dead, damage, P:getName()
			end
		end
	end
	for id, p in pairs(T.online) do
		if not seen[id] then
			T.online[id] = nil
			emit("leave", { id, p.name })
		end
	end
	for _, P in ipairs(died) do
		local x, y, z = P:getPos(0), P:getPos(1), P:getPos(2)
		local by = attacker("p" .. P:getId(), x, y, z, P:getId(), now)
		emit("death", { P:getId(), by and by:getId() or json.null, game.round2(x), game.round2(y), game.round2(z) })
	end
end

local function kindOf(E)
	if E:wrangleIsThisBandit() then return "Bandit" end
	if E:wrangleIsThisCdf() then return "CDF Officer" end
	if E:isAiCivilian() then return "Civilian" end
	return "Gangster"
end

-- Mobs of the worlds players are in: a mob that is dead now, or gone with no health left, was killed.
local function mobKill(key, by, kind, weapon, x, y, z, now)
	if T.reported[key] then return end
	T.reported[key] = now
	emit("kill", { by, kind, weapon, game.round2(x), game.round2(y), game.round2(z) })
end

-- Mobs of the worlds players are in. Most kills are seen at the shot (below); this catches the rest: a mob that is
-- dead, or that vanished from the world right after a player hit it.
local function scanMobs(now)
	local N = turf.NetworkHandler.getInstance()
	local PC = N:getPlayerContainer()
	if PC:getNPlayers() == 0 then
		T.mobs = {}
		return
	end
	local worlds = {}
	for i = 0, PC:getNPlayers() - 1 do
		local P = PC:get(i)
		if P then worlds[P:getWorldId()] = true end
	end
	local alive = {}
	for w in pairs(worlds) do
		local W = N:getMultiverse():getWorld(w)
		local EC = W and W:getEntityContainer()
		if EC then
			for i = 0, EC:getNEntities() - 1 do
				local E = EC:get(i)
				if E and E:isMob() then
					local key = "e" .. w .. ":" .. E:getId()
					local v = E:getPos()
					local x, y, z = v:x(), v:y(), v:z()
					if E:getHp() > 0 and not E:getRpgStats():isDead() then
						alive[key] = { kind = kindOf(E), x = x, y = y, z = z }
					elseif T.mobs[key] then
						local P, weapon = attacker(key, x, y, z, nil, now)
						if P then mobKill(key, P:getId(), kindOf(E), weapon, x, y, z, now) end
					end
				end
			end
		end
	end
	for key, m in pairs(T.mobs) do
		local hit = not alive[key] and T.hits[key]
		if hit and now - hit.at <= T.HIT_WINDOW then
			T.hits[key] = nil
			mobKill(key, hit.by, m.kind, hit.weapon, m.x, m.y, m.z, now)
		end
	end
	T.mobs = alive
	for key, hit in pairs(T.hits) do
		if now - hit.at > T.HIT_WINDOW then T.hits[key] = nil end
	end
	for key, at in pairs(T.reported) do
		if now - at > 60 then T.reported[key] = nil end
	end
end

local function scan()
	local now = turf.omp_get_wtime()
	scanPlayers(now)
	scanMobs(now)
end

-- ------------------------------------------------------------------ world map
--
-- The game draws a minimap colour for the top block of every column (Chunk:sampleMinimapTextures, made for server
-- maps). One chunk a step: first loaded chunks not drawn lately (where players are and build), else, while nobody is
-- online, the next chunk of a crawl over the whole world, which asks the game to load it. Only while the link has room.

T.MAP_STEP = 0.25       -- seconds between map steps
T.MAP_REFRESH = 600     -- a loaded chunk is drawn again after this many seconds
T.mapAt, T.mapIdx = 0, 0
T.mapSeen = {}          -- "x:z" -> time drawn
T.crawl = nil           -- { x, z } next chunk corner of the crawl; false when the crawl is done

local function hex2(v)
	v = math.floor(v + 0.5)
	if v < 0 then v = 0 elseif v > 255 then v = 255 end
	return string.format("%02x", v)
end

local function drawChunk(C, t)
	local S, H = C:sampleMinimapTextures(), C:sampleHeight()
	local x0, z0, xs, zs = S.x, S.z, S.xs, S.zs
	local out = {}
	for z = 0, zs - 1 do
		for x = 0, xs - 1 do
			-- relief: lighter where the ground rises towards the north-west, darker where it falls away
			local h = H:getValueAt(x, z)
			local d = (h - H:getValueAt(x > 0 and x - 1 or x, z)) + (h - H:getValueAt(x, z > 0 and z - 1 or z))
			local f = 1 + math.max(-0.3, math.min(0.3, d * 0.08))
			out[#out + 1] = hex2(S:getR(x, z, 1, 1) * f) .. hex2(S:getG(x, z, 1, 1) * f) .. hex2(S:getB(x, z, 1, 1) * f)
		end
	end
	T.mapSeen[x0 .. ":" .. z0] = t
	T.mapW, T.mapD = xs, zs
	emit("map", { x0, z0, xs, zs, table.concat(out) }, "map")
end

local function mapStep(t)
	if not link.connected() or #link.queue > 4 then return end
	local W = game.world()
	if not W then return end
	local CC = W:getChunkContainer()
	local n = CC:getNChunks()
	for _ = 1, math.min(n, 64) do
		T.mapIdx = (T.mapIdx + 1) % n
		local C = CC:get(T.mapIdx)
		if C then
			local seen = T.mapSeen[C:getX() .. ":" .. C:getZ()]
			if not seen or t - seen > T.MAP_REFRESH then
				drawChunk(C, t)
				return
			end
		end
	end
	-- Loading chunks costs the server time: the crawl runs only while nobody is online.
	if T.crawl == false or next(T.online) ~= nil then return end
	local xmin, xmax, zmin, zmax = W:getXmin(), W:getXmax(), W:getZmin(), W:getZmax()
	-- the crawl steps by the size of the areas the game samples (drawChunk learns it)
	local c = T.crawl or { x = xmin, z = zmin, pass = 1 }
	c.w, c.d = T.mapW or 32, T.mapD or 32
	T.crawl = c
	while true do
		while c.z < zmax do
			local key = c.x .. ":" .. c.z
			local x, z = c.x, c.z
			c.x = c.x + c.w
			if c.x >= xmax then c.x, c.z = xmin, c.z + c.d end
			if not T.mapSeen[key] then
				CC:requestPreloadSingle(x + c.w / 2, z + c.d / 2)
				return
			end
		end
		-- the game does not always load a chunk on the first request (at the world's edge); ask again, twice at most
		if c.pass >= 3 then break end
		c.x, c.z, c.pass = xmin, zmin, c.pass + 1
	end
	T.crawl = false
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
	if t >= T.mapAt then
		T.mapAt = t + T.MAP_STEP
		guard("map", mapStep, t)
	end
	link.flush()
	if math.floor(t) % 30 == 0 then link.sweep() end
end

-- ------------------------------------------------------------------ shots

-- Every player gun shot passes GunItem_OnUseCommon after the game applied the damage; remember who hit whom.
local gameGunOnUse = GunItem_OnUseCommon
if gameGunOnUse then
	function GunItem_OnUseCommon(pid, posv, InvObj, result, rays, P, M, G, W, ...)
		local r = gameGunOnUse(pid, posv, InvObj, result, rays, P, M, G, W, ...)
		guard("shot", function()
			if not P or not result then return end
			local now = turf.omp_get_wtime()
			local weapon = weaponOf(P)
			if result.hitPlayer then
				T.hits["p" .. result.hitPlayer:getId()] = { by = P:getId(), weapon = weapon, at = now }
			elseif result.hitEntity then
				local E = result.hitEntity
				local key = "e" .. P:getWorldId() .. ":" .. E:getId()
				T.hits[key] = { by = P:getId(), weapon = weapon, at = now }
				-- The game applied the damage already: a mob at no health was killed by this shot.
				if E:isMob() and (E:getHp() <= 0 or E:getRpgStats():isDead()) then
					local v = E:getPos()
					mobKill(key, P:getId(), kindOf(E), weapon, v:x(), v:y(), v:z(), now)
				end
			end
		end)
		return r
	end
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
