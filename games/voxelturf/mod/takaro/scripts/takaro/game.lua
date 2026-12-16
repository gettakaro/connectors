-- The only part of the connector that calls the game. Each function runs on the game thread when the relay asks,
-- and returns a value for the answer or calls error() with a message for the player-facing failure.
-- Players are named by their Steam account id (the 32-bit number the game uses as player id); the relay turns it
-- into a SteamID64, which a Lua number cannot hold exactly.
TakaroGame = {}
local G = TakaroGame
local json = TakaroJson

local function NH() return turf.NetworkHandler.getInstance() end
function G.round2(v) return math.floor(v * 100 + 0.5) / 100 end
local round2 = G.round2

-- The online player with this account id, or nil.
function G.find(id)
	id = tonumber(id)
	if not id then return nil end
	local PC = NH():getPlayerContainer()
	for i = 0, PC:getNPlayers() - 1 do
		local P = PC:get(i)
		if P and P:getId() == id then return P end
	end
	return nil
end

local function need(id)
	local P = G.find(id)
	if not P then error("player " .. tostring(id) .. " is not online", 0) end
	return P
end

function G.row(P)
	local stats = P:getRpgStats()
	return {
		P:getId(), P:getName(),
		round2(P:getPos(0)), round2(P:getPos(1)), round2(P:getPos(2)),
		math.floor(P:getHp()), stats:isDead() and true or false, P:getWorldId(),
		math.floor(stats.level or 0), math.floor(stats.experience or 0),
	}
end

-- [id, name, x, y, z, hp, dead, world, level, experience] per online player.
function G.players()
	local out = json.array({})
	local PC = NH():getPlayerContainer()
	for i = 0, PC:getNPlayers() - 1 do
		local P = PC:get(i)
		if P then out[#out + 1] = G.row(P) end
	end
	return out
end

local function itemName(IT, id)
	local it = IT:get(id)
	return it and it:getName() or nil
end

-- [itemId, name, quantity] per filled slot.
function G.inventory(args)
	local P = need(args[1])
	local INV = P:getInventory()
	local IT = NH():getItemTypeContainer()
	local out = json.array({})
	for s = 0, INV:getSize() - 1 do
		local slot = INV:get(s)
		if slot and not slot:isEmpty() then
			local id = slot:getType()
			local it = IT:get(id)
			-- A gun's quantity is the rounds in its magazine; the slot still holds one gun.
			local amount = (it and it:isGun()) and 1 or slot:getQuantity()
			out[#out + 1] = { id, itemName(IT, id) or tostring(id), amount }
		end
	end
	return out
end

-- An item id from a number, a numeric string or a display name (case as the game writes it).
function G.itemId(item)
	local IT = NH():getItemTypeContainer()
	local id = tonumber(item)
	if id then
		id = math.floor(id)
		if id >= 0 and id < turf.ItemTypeContainer.I_NONE and IT:get(id) and itemName(IT, id) ~= "" then return id end
		return nil
	end
	id = IT:getIdByName(tostring(item))
	if id == turf.ItemTypeContainer.I_NONE then return nil end
	return id
end

-- args: [playerId, item, amount]. Puts the items in the inventory, stack by stack; reports what fitted.
function G.give(args)
	local P = need(args[1])
	local id = G.itemId(args[2])
	if not id then error("unknown item '" .. tostring(args[2]) .. "'", 0) end
	local amount = math.floor(tonumber(args[3]) or 1)
	if amount < 1 then error("amount must be at least 1", 0) end
	local IT = NH():getItemTypeContainer()
	local stack = math.max(1, IT:get(id):getStackSize())
	local INV = P:getInventory()
	local before = INV:countItem(id)
	local left = amount
	while left > 0 do
		local q = math.min(stack, left)
		local had = INV:countItem(id)
		INV:give(id, q)
		local got = INV:countItem(id) - had
		if got <= 0 then break end
		left = left - got
	end
	INV:setClientUpdateFlag(true)
	local given = INV:countItem(id) - before
	if given < amount then
		error("inventory full: gave " .. given .. " of " .. amount .. " " .. itemName(IT, id), 0)
	end
	return { id, itemName(IT, id), given }
end

-- args: [playerId, x, y, z]
function G.teleport(args)
	local P = need(args[1])
	local x, y, z = tonumber(args[2]), tonumber(args[3]), tonumber(args[4])
	if not (x and y and z) then error("teleport needs numeric x, y and z", 0) end
	P:teleportv(turf.btVector3(x, y, z))
	return { round2(P:getPos(0)), round2(P:getPos(1)), round2(P:getPos(2)) }
end

-- The game's chat font has no glyphs past Latin-1: write the symbols Takaro modules use as plain text.
local PLAIN = {
	{ "\226\134\146", "->" }, { "\226\134\144", "<-" }, { "\226\128\148", "-" }, { "\226\128\147", "-" },
	{ "\226\128\156", '"' }, { "\226\128\157", '"' }, { "\226\128\152", "'" }, { "\226\128\153", "'" },
	{ "\226\128\166", "..." },
}
function G.plain(text)
	for _, r in ipairs(PLAIN) do text = text:gsub(r[1], r[2]) end
	return text
end

-- args: [text, playerId or null, sender or null]
function G.say(args)
	local text, to, sender = G.plain(tostring(args[1] or "")), args[2], args[3]
	if text == "" then error("empty message", 0) end
	if sender == json.null then sender = nil end
	if sender then sender = G.plain(tostring(sender)) end
	if to ~= nil and to ~= json.null then
		local P = need(to)
		local line = sender and (sender .. ": " .. text) or text
		NH():messageSM(line, P:getId())
		return true
	end
	if sender then
		NH():broadcast2(turf.NetworkHandler.PM, 0, tostring(sender), text, turf.WorldObj.ALL_WORLDS)
	else
		NH():broadcastSM(text, turf.WorldObj.ALL_WORLDS)
	end
	return true
end

-- args: [playerId, reason or null]. The game kicks by name; the name is looked up from the id.
function G.kick(args)
	local P = need(args[1])
	local reason = args[2]
	if reason and reason ~= json.null and tostring(reason) ~= "" then
		NH():messageSM("Kicked: " .. tostring(reason), P:getId())
	end
	if not NH():kickPlayer(P:getName()) then error("the game refused to kick " .. P:getName(), 0) end
	return true
end

-- args: [playerId, name or "", reason]. The game's own ban list, by id and name; then the player is removed.
function G.ban(args)
	local id = tonumber(args[1])
	if not id then error("bad player id", 0) end
	local name = args[2]
	if name == nil or name == json.null then name = "" end
	local P = G.find(id)
	if P then name = P:getName() end
	local reason = tostring(args[3] or "Banned")
	local said = NH():banPlayer(tostring(name), id, reason, "Takaro")
	if G.find(id) then
		NH():messageSM("Banned: " .. reason, id)
		NH():kickPlayer(G.find(id):getName())
	end
	return said or true
end

-- args: [playerId, name or ""]
function G.unban(args)
	local id = tonumber(args[1])
	if not id then error("bad player id", 0) end
	local name = args[2]
	if name == nil or name == json.null then name = "" end
	return NH():unbanPlayer(tostring(name), id) or true
end

-- The whole item catalogue: [id, name, isGun, stackSize]. Disabled items and the "Remove" tool are left out.
function G.items()
	local IT = NH():getItemTypeContainer()
	local out = json.array({})
	for id = 1, turf.ItemTypeContainer.I_NONE - 1 do
		local it = IT:get(id)
		if it and not it.isDisabled then
			local name = it:getName()
			if name and name ~= "" then
				out[#out + 1] = { id, name, it:isGun() and true or false, it:getStackSize() }
			end
		end
	end
	return out
end

function G.status()
	local N = NH()
	local PC = N:getPlayerContainer()
	return {
		uptime = N:getUptimeInSeconds(),
		players = PC:getNPlayers(),
		maxPlayers = PC:getMaxPlayers(),
		gameMode = turf.NetworkHandler.getGameModeName(),
		worlds = N:getMultiverse():getNWorlds(),
	}
end

function G.save()
	local N = NH()
	N:getMultiverse():FullSave()
	N:getPlayerContainer():save()
	return "saved"
end

function G.motd(args)
	local text = tostring(args[1] or "")
	NH():setMessageOfTheDay(text)
	return "MOTD is now: " .. text
end

-- Saves, then stops the server a moment later so the answer reaches the relay first.
G.shutdownAt = nil
function G.shutdown()
	G.shutdownAt = turf.omp_get_wtime() + 1.5
	NH():broadcastSM("Server is shutting down", turf.WorldObj.ALL_WORLDS)
	return true
end

function G.pollShutdown()
	if G.shutdownAt and turf.omp_get_wtime() >= G.shutdownAt then
		G.shutdownAt = nil
		NH():getMultiverse():FullSave()
		NH():flagShutdown()
	end
end

-- Functions the relay may call by name.
G.calls = {
	players = function() return G.players() end,
	inventory = G.inventory, give = G.give, teleport = G.teleport, say = G.say,
	kick = G.kick, ban = G.ban, unban = G.unban, items = function() return G.items() end,
	status = function() return G.status() end, save = function() return G.save() end, motd = G.motd,
	shutdown = function() return G.shutdown() end,
}
