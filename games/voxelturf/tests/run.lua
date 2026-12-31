-- Unit tests for the Lua mod, with LuaJIT (the game's interpreter) and a fake turf API. The mod runs in an
-- environment with only the globals Voxel Turf's server sandbox has (no setmetatable, rawget, require, io, os,
-- loadstring), so a call the game does not allow fails here first: in the game it would stop the server.
local MOD = "mod/takaro/"

-- ---------------------------------------------------------------- the fake game

local clock = 1000
local sent = {}          -- texts the mod sent with sendExternalMessage
local chats = {}         -- { kind, ... } of what the mod showed players
local kicked, banned, unbanned = {}, {}, {}
local secretSet

local function newInventory()
	local slots = {}
	for i = 0, 9 do slots[i] = { type = 0, qty = 0 } end
	local INV = { slots = slots }
	function INV:getSize() return 10 end
	function INV:get(i)
		local s = slots[i]
		return {
			isEmpty = function() return s.qty == 0 end,
			getType = function() return s.type end,
			getQuantity = function() return s.qty end,
		}
	end
	function INV:countItem(id)
		local n = 0
		for i = 0, 9 do if slots[i].type == id then n = n + slots[i].qty end end
		return n
	end
	function INV:give(id, q)
		for i = 0, 9 do
			local s = slots[i]
			if s.qty == 0 or (s.type == id and s.qty + q <= 50) then
				s.type, s.qty = id, s.qty + q
				return i
			end
		end
		return 0
	end
	function INV:setClientUpdateFlag() end
	return INV
end

local players = {}
local function newPlayer(id, name)
	local P = { id = id, name = name, x = 1.5, y = 2.25, z = 3, dead = false, damage = 0, level = 3, xp = 120, inv = newInventory(), voice = true }
	function P:getId() return self.id end
	function P:getName() return self.name end
	function P:getPos(i) return ({ self.x, self.y, self.z })[i + 1] end
	function P:getHp() return 80 end
	function P:getWorldId() return 0 end
	function P:getInventory() return self.inv end
	function P:getInventorySlot() return 0 end
	function P:getRpgStats()
		local me = self
		return { isDead = function() return me.dead end, level = self.level, experience = self.xp }
	end
	function P:getCredentials() return { damageCaused = self.damage, accountId = self.id } end
	function P:getPosv() return { x = self.x, y = self.y, z = self.z } end
	function P:teleportv(v) self.x, self.y, self.z = v.x, v.y, v.z end
	function P:isVoice() return self.voice end
	function P:isHOp() return false end
	function P:isOp() return false end
	function P:isSOp() return false end
	function P:isAdmin() return false end
	function P:getPlayerContainer() return PlayerContainer end
	return P
end

PlayerContainer = {}
function PlayerContainer:getNPlayers() return #players end
function PlayerContainer:get(i) return players[i + 1] end
function PlayerContainer:getMaxPlayers() return 8 end
function PlayerContainer:getPlayerById(id)
	for _, p in ipairs(players) do if p.id == id then return p end end
end
function PlayerContainer:save() end
function PlayerContainer:getIndexByNameCi(n)
	for i, p in ipairs(players) do if p.name:lower() == n:lower() then return i - 1 end end
	return -1
end

local items = { [1] = { "Crate", 50, false }, [12000] = { "Pistol", 1, true }, [7] = { "", 1, false } }
local ItemTypes = {}
function ItemTypes:get(id)
	local it = items[id]
	if not it then return { getName = function() return "" end, getStackSize = function() return 1 end, isGun = function() return false end } end
	return { getName = function() return it[1] end, getStackSize = function() return it[2] end, isGun = function() return it[3] end, isDisabled = false }
end
function ItemTypes:getIdByName(n)
	for id, it in pairs(items) do if it[1] == n then return id end end
	return 65535
end

local NH = {}
function NH:getPlayerContainer() return PlayerContainer end
function NH:getItemTypeContainer() return ItemTypes end
function NH:sendExternalMessage(h, text) assert(type(h) == "table" and type(text) == "string"); sent[#sent + 1] = text end
function NH:setExternalSecret(n) secretSet = n end
function NH:messageSM(text, pid) chats[#chats + 1] = { "direct", pid, text } end
function NH:broadcastSM(text) chats[#chats + 1] = { "server", text } end
function NH:broadcast2(kind, mode, sender, text) chats[#chats + 1] = { "named", sender, text } end
function NH:kickPlayer(name) kicked[#kicked + 1] = name return true end
function NH:banPlayer(name, id, reason, by) banned[#banned + 1] = { name, id, reason } return "banned" end
function NH:unbanPlayer(name, id) unbanned[#unbanned + 1] = { name, id } return "unbanned" end
function NH:getUptimeInSeconds() return 42 end
local mobs = {}
local function newMob(id, kind, x, y, z)
	local E = { id = id, kind = kind, hp = 50, x = x, y = y, z = z }
	function E:getId() return self.id end
	function E:isMob() return true end
	function E:getHp() return self.hp end
	function E:getRpgStats() local me = self return { isDead = function() return me.hp <= 0 end } end
	function E:getPos() local me = self return { x = function() return me.x end, y = function() return me.y end, z = function() return me.z end } end
	function E:wrangleIsThisBandit() return self.kind == "bandit" end
	function E:wrangleIsThisCdf() return self.kind == "cdf" end
	function E:isAiCivilian() return self.kind == "civ" end
	return E
end
local EC = {}
function EC:getNEntities() return #mobs end
function EC:get(i) return mobs[i + 1] end
-- The game samples 32 x 32 columns per chunk. Each fake chunk's colours and heights follow from its corner, so a test can check them.
local chunks, preloads = {}, {}
local function newChunk(x0, z0)
	local C = { x0 = x0, z0 = z0 }
	function C:getX() return self.x0 end
	function C:getZ() return self.z0 end
	function C:sampleMinimapTextures()
		local S = { x = x0, z = z0, xs = 32, zs = 32 }
		function S:getR(x, z, sx, sz) assert(sx and sz, "subpixel") return 200 end
		function S:getG(x, z) return x0 == 0 and 100 or 10 end
		function S:getB(x, z) return 50 end
		return S
	end
	function C:sampleHeight()
		return { getValueAt = function(_, x, z) assert(z, "x and z") return 40 end }
	end
	return C
end
local CC = {}
function CC:getNChunks() return #chunks end
function CC:get(i) return chunks[i + 1] end
function CC:requestPreloadSingle(x, z) preloads[#preloads + 1] = { x, z } end
local World = {
	getEntityContainer = function() return EC end,
	getChunkContainer = function() return CC end,
	getName = function() return "world0" end,
	getXmin = function() return -64 end, getXmax = function() return 64 end,
	getZmin = function() return -32 end, getZmax = function() return 32 end,
}
function NH:getMultiverse() return { getNWorlds = function() return 1 end, FullSave = function() end, getWorld = function(_, w) return World end } end
function NH:setMessageOfTheDay() end
function NH:flagShutdown() end

local turf = {
	NetworkHandler = { getInstance = function() return NH end, PM = 7, getGameModeName = function() return "Turf" end },
	ItemTypeContainer = { I_NONE = 65535 },
	WorldObj = { ALL_WORLDS = -1 },
	omp_get_wtime = function() return clock end,
	Timestamp = { getTimestamp = function() return { toNumber = function() return 1797409422 end } end },
	btVector3 = function(x, y, z) return { x = x, y = y, z = z } end,
	printc = function() end,
}

-- ---------------------------------------------------------------- the sandbox

local env = {}
for _, k in ipairs({ "assert", "error", "pairs", "ipairs", "next", "pcall", "xpcall", "select", "tonumber", "tostring",
	"type", "unpack", "getmetatable", "string", "table", "math", "bit", "coroutine" }) do env[k] = _G[k] end
local printed = {}
env.print = function(s) printed[#printed + 1] = tostring(s) end
env._G = env
env.turf = turf
-- The game's own hooks, as the base scripts define them.
env.defineExternalCommandsTable = {}
local gameMessages, gameCommands = 0, {}
env.onExternalMessage = function() gameMessages = gameMessages + 1 end
env.externalPoll = function() end
env.processCommand = function(nh, P, command, argv, raw) gameCommands[#gameCommands + 1] = command end
local gameShots = 0
env.GunItem_OnUseCommon = function(pid, posv, InvObj, result) gameShots = gameShots + 1 end
local function shoot(P, target)
	local result = {}
	if target.isMob then result.hitEntity = target else result.hitPlayer = target end
	env.GunItem_OnUseCommon(P:getId(), P:getPosv(), P:getInventory(), result, {}, P, nil, {}, World, nil, 3)
end

local function loadMod()
	local list = assert(io.open(MOD .. "scripts/server_scripts.txt")):read("*a")
	for path in list:gmatch("[^\r\n]+") do
		local f = assert(loadfile(MOD .. path))
		setfenv(f, env)
		f()
	end
end

-- ---------------------------------------------------------------- helpers

local failures, passed = 0, 0
local function test(name, f)
	local ok, err = pcall(f)
	if ok then passed = passed + 1 else failures = failures + 1 print("FAIL " .. name .. ": " .. tostring(err)) end
end
local function eq(a, b, what)
	if a ~= b then error((what or "value") .. ": expected " .. tostring(b) .. ", got " .. tostring(a), 2) end
end

local RELAY = { host = 16777343, port = 1 }
local function fromRelay(msg) env.onExternalMessage(RELAY, msg) end
local relayId = 0
local function request(fn, args)
	relayId = relayId + 1
	local payload = "req|" .. env.TakaroJson.encode({ relayId, fn, args or {} })
	fromRelay("D R1 " .. (100 + relayId) .. " 1 1 " .. payload)
	return relayId
end

-- Whole messages the mod sent since the last call, acknowledging every part like the relay does.
local function drain()
	local out, parts = {}, {}
	for _, s in ipairs(sent) do
		local epoch, id, part, total, text = s:match("^D (%S+) (%d+) (%d+) (%d+) (.*)$")
		if epoch then
			fromRelay("A " .. epoch .. " " .. id .. " " .. part)
			parts[id] = parts[id] or { total = tonumber(total), n = 0, t = {} }
			local p = parts[id]
			if not p.t[tonumber(part)] then p.n = p.n + 1 end
			p.t[tonumber(part)] = text
			if p.n == p.total then out[#out + 1] = table.concat(p.t) end
		end
	end
	sent = {}
	return out
end

local function find(msgs, prefix)
	for _, m in ipairs(msgs) do if m:sub(1, #prefix) == prefix then return m end end
end

local function tick(seconds)
	clock = clock + (seconds or 0.3)
	env.externalPoll()
end

-- ---------------------------------------------------------------- tests

test("loads in the sandbox and keeps the game's hooks", function()
	loadMod()
	eq(type(env.TakaroLink), "table", "TakaroLink")
	eq(#env.defineExternalCommandsTable, 1, "external command entries")
	eq(env.Takaro.VERSION, assert(io.open("version.txt")):read("*l"), "mod version = version.txt")
	eq(env.TAKARO_SECRET, 0, "shipped secret")
	env.defineExternalCommandsTable[1][2](NH)
	eq(secretSet, nil, "secret 0 leaves the external API off")
	env.TAKARO_SECRET = 1729904038
	env.defineExternalCommandsTable[1][2](NH)
	eq(secretSet, 1729904038, "secret from takaro_settings.lua")
	fromRelay("not a takaro frame")
	eq(gameMessages, 1, "the game's own onExternalMessage still runs")
end)

test("answers the relay's hello and says who is online", function()
	players = { newPlayer(12345678, "Ada") }
	tick()
	fromRelay("H R1")
	eq(sent[1], "H " .. env.TakaroLink.epoch .. " R1", "hello answer")
	local msgs = drain()
	local hello = assert(find(msgs, "hello|"), "hello message")
	local v = env.TakaroJson.decode(hello:sub(7))
	eq(v.world.name, "world0", "hello names the world"); eq(v.world.xmin, -64, "and its bounds")
	eq(v.players[1][1], 12345678, "player id")
	eq(v.players[1][9], 3, "level")
end)

test("ignores datagrams from another address", function()
	env.onExternalMessage({ host = 16777344, port = 1 }, "H EVIL")
	eq(#sent, 0, "nothing sent to a stranger")
	eq(env.TakaroLink.relayEpoch, "R1", "relay epoch unchanged")
end)

test("a request runs and its answer comes back", function()
	local id = request("players")
	local msgs = drain()
	local res = assert(find(msgs, "res|" .. id .. "|ok|"), "answer")
	local rows = env.TakaroJson.decode(res:sub(#("res|" .. id .. "|ok|") + 1))
	eq(rows[1][2], "Ada", "name")
	eq(rows[1][3], 1.5, "x")
	-- the same datagram again is acknowledged but not run twice
	fromRelay("D R1 " .. (100 + id) .. " 1 1 req|" .. env.TakaroJson.encode({ id, "players", {} }))
	eq(#drain(), 0, "duplicate not run")
	eq(sent[1], nil)
end)

test("errors become err answers, unknown functions too", function()
	local id = request("give", { 12345678, "No Such Thing", 1 })
	local msgs = drain()
	assert(find(msgs, "res|" .. id .. "|err|unknown item"), "unknown item error")
	id = request("nope")
	assert(find(drain(), "res|" .. id .. "|err|unknown function"), "unknown function")
end)

test("give fills stacks and reports what fitted", function()
	local id = request("give", { 12345678, "Crate", 120 })
	local res = assert(find(drain(), "res|" .. id .. "|ok|"))
	eq(players[1].inv:countItem(1), 120, "crates given")
	id = request("give", { 12345678, "12000", 2 })
	assert(find(drain(), "res|" .. id .. "|ok|"))
	eq(players[1].inv:countItem(12000), 2, "pistols by id")
	id = request("give", { 12345678, "7", 1 })
	assert(find(drain(), "res|" .. id .. "|err|unknown item"), "nameless id refused")
	id = request("inventory", { 12345678 })
	local inv = env.TakaroJson.decode(find(drain(), "res|" .. id .. "|ok|"):sub(#("res|" .. id .. "|ok|") + 1))
	eq(inv[1][2], "Crate", "inventory names items")
	-- a loaded gun: the slot's quantity is its rounds, the inventory still holds one gun
	for i = 0, 9 do local sl = players[1].inv.slots[i] if sl.type == 12000 then sl.qty = 6 end end
	id = request("inventory", { 12345678 })
	inv = env.TakaroJson.decode(find(drain(), "res|" .. id .. "|ok|"):sub(#("res|" .. id .. "|ok|") + 1))
	for _, row in ipairs(inv) do if row[1] == 12000 then eq(row[3], 1, "a loaded pistol counts as one") end end
	-- the block remover (id 0) every player carries is a tool, not an item
	for i = 0, 9 do local sl = players[1].inv.slots[i] if sl.qty == 0 then sl.type = 0; sl.qty = 1; break end end
	id = request("inventory", { 12345678 })
	inv = env.TakaroJson.decode(find(drain(), "res|" .. id .. "|ok|"):sub(#("res|" .. id .. "|ok|") + 1))
	for _, row in ipairs(inv) do assert(row[1] ~= 0, "the remover is not listed") end
end)

test("the map: loaded chunks first, then a crawl over the rest of the world", function()
	local ada = table.remove(players, 1)
	tick(0.3)
	chunks[1], chunks[2] = newChunk(0, 0), newChunk(-64, -32)
	drain()
	local maps = {}
	for _ = 1, 8 do
		tick(0.3)
		for _, m in ipairs(drain()) do if m:sub(1, 4) == "map|" then maps[#maps + 1] = env.TakaroJson.decode(m:sub(5)) end end
	end
	eq(#maps, 2, "each loaded chunk drawn once")
	local m = maps[1][1] == 0 and maps[1] or maps[2]
	eq(m[3], 32); eq(m[4], 32); eq(#m[5], 32 * 32 * 6, "one colour per block")
	eq(m[5]:sub(1, 6), "c86432", "the game's minimap colour, flat ground unshaded")
	assert(#preloads > 0, "the crawl asks the game for the chunks nobody loaded")
	local before = #preloads
	table.insert(players, 1, ada)
	tick(0.3)
	before = #preloads
	tick(0.3) tick(0.3) tick(0.3)
	eq(#preloads, before, "no crawl while a player is online")
	drain()
	for _, p in ipairs(preloads) do
		assert(not (p[1] == 16 and p[2] == 16), "a drawn chunk is not requested again")
		assert(p[1] > -64 and p[1] < 64 and p[2] > -32 and p[2] < 32, "inside the world")
	end
	chunks[1], chunks[2] = nil, nil
	table.remove(players, 1)
	for _ = 1, 40 do tick(0.3) drain() end
	before = #preloads
	tick(0.3) tick(0.3)
	eq(#preloads, before, "the crawl ends after three passes")
	fromRelay("H R3")
	drain()
	tick(0.3) tick(0.3) drain()
	assert(#preloads > before, "a new relay, which may have lost its map, starts the crawl again")
	table.insert(players, 1, ada)
	tick(0.3) drain()
end)

test("long answers travel in parts and are put together", function()
	for i = 1, 400 do items[20000 + i] = { "Item number " .. i .. " with a long name éé", 10, false } end
	local id = request("items")
	local raw = {}
	for _, s in ipairs(sent) do raw[#raw + 1] = s end
	assert(#raw > 5, "several parts")
	for _, s in ipairs(raw) do assert(#s < 1100, "part too long: " .. #s) end
	local res = assert(find(drain(), "res|" .. id .. "|ok|"))
	local list = env.TakaroJson.decode(res:sub(#("res|" .. id .. "|ok|") + 1))
	assert(#list > 400, "whole catalogue")
	for i = 1, 400 do items[20000 + i] = nil end
end)

test("unacknowledged parts are sent again", function()
	env.Takaro.snapshotAt = clock + 100
	request("status")
	local function data() local n = 0 for _, f in ipairs(sent) do if f:sub(1, 2) == "D " then n = n + 1 end end return n end
	local first = data()
	sent = {}
	tick(0.1)
	eq(#sent, 0, "not yet")
	tick(0.6)
	eq(data(), first, "sent again")
	drain()
	tick(1)
	eq(#sent, 0, "acknowledged parts stay quiet")
	env.Takaro.snapshotAt = 0
end)

test("teleport and say", function()
	local id = request("teleport", { 12345678, 10, 20, 30 })
	assert(find(drain(), "res|" .. id .. "|ok|[10,20,30]"))
	eq(players[1].y, 20)
	id = request("say", { "hi all", env.TakaroJson.null, "Takaro" })
	drain()
	eq(chats[#chats][1], "named"); eq(chats[#chats][2], "Takaro")
	id = request("say", { "psst", 12345678, "Takaro" })
	drain()
	eq(chats[#chats][1], "direct"); eq(chats[#chats][3], "Takaro: psst")
	id = request("say", { "x", 1 })
	assert(find(drain(), "res|" .. id .. "|err|player 1 is not online"))
end)

test("unban lifts a ban in the game's own list", function()
	players[2] = newPlayer(222, "Bo")
	tick() drain()
	local id = request("unban", { 222, "Bo" })
	assert(find(drain(), "res|" .. id .. "|ok|"))
	eq(unbanned[1][2], 222)
	table.remove(players, 2)
	tick() drain()
end)

test("joins, leaves, deaths and kills are reported once", function()
	local bo = newPlayer(333, "Bo")
	players[2] = bo
	tick()
	local msgs = drain()
	assert(find(msgs, "join|[333,"), "join")
	tick()
	eq(find(drain(), "join|"), nil, "join only once")
	-- Ada shoots Bo dead with the pistol in slot 0
	players[1].inv:give(12000, 1)
	shoot(players[1], bo)
	eq(gameShots, 1, "the game's gun script still runs")
	bo.dead = true
	tick()
	msgs = drain()
	eq(find(msgs, "death|"), "death|[333,12345678,1.5,2.25,3]", "death with the shooter as attacker")
	eq(find(msgs, "kill|"), nil, "a player kill is not an entity kill")
	tick()
	eq(find(drain(), "death|"), nil, "death only once")
	-- a death nobody caused
	bo.dead = false tick() drain()
	bo.dead = true tick()
	eq(find(drain(), "death|"), "death|[333,null,1.5,2.25,3]", "death without attacker")
	-- a bandit, shot by Ada
	local bandit = newMob(77, "bandit", 10, 11, 12)
	mobs[1] = bandit
	tick() drain()
	shoot(players[1], bandit)
	bandit.hp = 0
	tick()
	msgs = drain()
	assert(find(msgs, 'kill|[12345678,"Bandit"'), "bandit kill: " .. table.concat(msgs, " / "))
	tick()
	eq(find(drain(), "kill|"), nil, "kill only once")
	-- a shot that takes the last health: reported at the shot, and once only
	local bandit2 = newMob(80, "bandit", 20, 11, 20)
	mobs[#mobs + 1] = bandit2
	tick() drain()
	bandit2.hp = 0
	shoot(players[1], bandit2)
	assert(find(drain(), 'kill|[12345678,"Bandit"'), "kill at the shot")
	tick()
	eq(find(drain(), "kill|"), nil, "the scan does not report it again")
	-- a mob that vanishes from the world right after a hit (the game removes dead mobs at once)
	local bandit3 = newMob(81, "bandit", 30, 11, 30)
	mobs[#mobs + 1] = bandit3
	tick() drain()
	shoot(players[1], bandit3)
	table.remove(mobs)
	tick()
	assert(find(drain(), 'kill|[12345678,"Bandit"'), "vanished after a hit")
	-- a mob that despawns without a hit: no kill
	local walker = newMob(82, "civ", 40, 11, 40)
	mobs[#mobs + 1] = walker
	tick() drain()
	table.remove(mobs)
	tick()
	eq(find(drain(), "kill|"), nil, "a despawn is no kill")
	mobs = {}
	-- a civilian that dies with no player near or shooting: no kill
	local civ = newMob(78, "civ", 500, 11, 500)
	mobs[#mobs + 1] = civ
	tick() drain()
	civ.hp = 0
	tick()
	eq(find(drain(), "kill|"), nil, "no kill without a killer")
	-- a CDF officer killed by explosives: the player whose damage just rose, nearby
	local cop = newMob(79, "cdf", 2, 3, 4)
	mobs[#mobs + 1] = cop
	tick() drain()
	players[1].damage = players[1].damage + 100
	tick() drain()
	cop.hp = 0
	tick()
	assert(find(drain(), 'kill|[12345678,"CDF Officer"'), "explosive kill credited by damage")
	mobs = {}
	table.remove(players, 2)
	tick()
	assert(find(drain(), 'leave|[333,"Bo"]'), "leave")
end)

test("symbols the chat font lacks are written as text", function()
	eq(env.TakaroGame.plain("level up 7 \226\134\146 15 \226\128\148 ok\226\128\166"), "level up 7 -> 15 - ok...", "plain")
end)

test("chat and whispers are reported, then the game handles them", function()
	players[2] = newPlayer(444, "Cy")
	tick() drain()
	local before = #gameCommands
	env.processCommand(NH, players[1], "", {}, "hello takaro")
	env.processCommand(NH, players[1], "m", { "/m", "cy", "secret", "words" }, "/m cy secret words")
	players[1].voice = false
	env.processCommand(NH, players[1], "", {}, "muted")
	players[1].voice = true
	env.processCommand(NH, nil, "", {}, "console")
	eq(#gameCommands, before + 4, "the game still processed every line")
	local msgs = drain()
	eq(find(msgs, "chat|"), 'chat|[12345678,"global","hello takaro",null]')
	assert(find(msgs, 'chat|[12345678,"whisper","secret words",444]'), "whisper")
	local n = 0
	for _, m in ipairs(msgs) do if m:sub(1, 5) == "chat|" then n = n + 1 end end
	eq(n, 2, "muted and console lines not reported")
	table.remove(players, 2)
	tick() drain()
end)

test("a failing hook never reaches the game", function()
	local real = PlayerContainer.getNPlayers
	PlayerContainer.getNPlayers = function() error("boom") end
	tick()
	PlayerContainer.getNPlayers = real
	env.processCommand(NH, { getId = function() error("bad player") end }, "", {}, "x")
	assert(#printed > 0, "the error was printed")
end)

test("nothing is sent while the relay is quiet, the queue waits", function()
	sent = {}
	clock = clock + 30
	players[2] = newPlayer(555, "Di")
	tick()
	eq(#sent, 0, "quiet relay")
	fromRelay("H R2")
	local msgs = drain()
	assert(find(msgs, "join|[555,"), "join delivered after the relay came back")
	assert(find(msgs, "hello|"), "new relay gets a hello")
end)

test("a relay for another game server gets nothing that was queued for the earlier one", function()
	sent = {}
	clock = clock + 30
	players[3] = newPlayer(777, "Ed")
	tick()
	eq(#sent, 0, "quiet relay")
	fromRelay("H R4 new")
	local msgs = drain()
	eq(find(msgs, "join|[777,"), nil, "the join queued for the earlier game server is dropped")
	local hello = assert(find(msgs, "hello|"), "the new relay gets a hello")
	assert(hello:find("777", 1, true), "and the hello says who is online now")
	fromRelay("H R4 new")
	players[4] = newPlayer(888, "Fy")
	tick()
	assert(find(drain(), "join|[888,"), "a join after the hello is sent")
end)

print(("%d passed, %d failed"):format(passed, failures))
os.exit(failures == 0 and 0 or 1)
