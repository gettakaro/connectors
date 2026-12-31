-- Takaro connector for Garry's Mod. Wires the parts in lua/takaro together and owns the files in data/takaro.
local VERSION = "0.1.0" -- x-release-please-version

include("takaro/loader.lua")
local json = TakaroInclude("takaro/json.lua")
local Config = TakaroInclude("takaro/config.lua")

file.CreateDir("takaro/maps")
if not file.Exists("takaro/config.txt", "DATA") then file.Write("takaro/config.txt", Config.TEMPLATE) end
local config = Config.parse(file.Read("takaro/config.txt", "DATA"))

local LOG = "takaro/log.txt"
local function limitLog()
	if (file.Size(LOG, "DATA") or 0) > 5 * 1024 * 1024 then file.Delete(LOG) end
end
limitLog()

local COLORS = { info = Color(98, 193, 255), warn = Color(255, 200, 60), error = Color(255, 90, 90) }
local function log(level, text)
	if level ~= "debug" then MsgC(COLORS[level], "[Takaro] ", color_white, text, "\n") end
	if level ~= "debug" or config.debug then file.Append(LOG, os.date("!%Y-%m-%dT%H:%M:%SZ ") .. level .. " " .. text .. "\n") end
end

if not config.registrationToken then
	return log("error", "not started: set REGISTRATION_TOKEN in garrysmod/data/takaro/config.txt and restart the server")
end

-- GWSockets asks GitHub for its newest version and then repeats "outdated version" on the console; the pinned module in
-- this package is the tested one, so that one timer is not started.
local function loadModule(name, quiet)
	local simple = timer.Simple
	if quiet then timer.Simple = function() end end
	local ok, why = pcall(require, name)
	timer.Simple = simple
	return ok, why
end
local ok, why = loadModule("gwsockets", not GWSockets)
if not ok or not GWSockets then
	return log("error", "not started: garrysmod/lua/bin has no gwsockets module for this server (" .. tostring(why) .. ")")
end
local spew, spewWhy = loadModule("enginespew")
if not spew then log("warn", "no console output and no log events: the enginespew module did not load (" .. tostring(spewWhy) .. ")") end

-- An empty server stops running Lua, and with it the connection.
RunConsoleCommand("sv_hibernate_think", "1")

local Protocol = TakaroInclude("takaro/protocol.lua")
local Players = TakaroInclude("takaro/players.lua")
local Bans = TakaroInclude("takaro/bans.lua")
local Events = TakaroInclude("takaro/events.lua")
local Actions = TakaroInclude("takaro/actions.lua")
local Profile = TakaroInclude("takaro/profile.lua")
local Map = TakaroInclude("takaro/map.lua")
local host = TakaroInclude("takaro/game.lua").new({ config = config, log = log })

local function read(name) return json.decode(file.Read("takaro/" .. name .. ".json", "DATA") or "") end
local function write(name, value) file.Write("takaro/" .. name .. ".json", json.encode(value)) end

local function uuid()
	local h = util.SHA256(table.concat({ os.time(), SysTime(), math.random(), tostring({}), GetHostName(), game.GetIPAddress() }, "|"))
	return table.concat({ h:sub(1, 8), h:sub(9, 12), "4" .. h:sub(14, 16), "a" .. h:sub(18, 20), h:sub(21, 32) }, "-")
end

local function identity()
	if config.identityToken then return config.identityToken end
	local saved = (file.Read("takaro/identity.txt", "DATA") or ""):match("%S+")
	if not saved then
		saved = "gmod-" .. uuid()
		file.Write("takaro/identity.txt", saved)
	end
	return saved
end

-- Two copies, written one after the other: a write that is cut off never takes every ban with it. When neither can be
-- read, both are copied aside and bans are neither changed nor listed until someone fixes them: saving would overwrite
-- every ban, and an empty list makes Takaro forget its own.
local function loadBans()
	local damaged = {}
	for _, name in ipairs({ "bans", "bans_copy" }) do
		local text = file.Read("takaro/" .. name .. ".json", "DATA")
		if text then
			local rows, why = Bans.decode(text)
			if rows then
				if #damaged > 0 then log("warn", "data/takaro/bans.json cannot be read, using bans_copy.json") end
				return rows
			end
			log("error", "data/takaro/" .. name .. ".json cannot be read: " .. why)
			damaged[#damaged + 1] = text
		end
	end
	for _, text in ipairs(damaged) do
		local copy = "takaro/bans_unreadable_" .. util.SHA256(text):sub(1, 12) .. ".json"
		if not file.Exists(copy, "DATA") then file.Write(copy, text) end
	end
	return nil, #damaged > 0
end
local savedBans, damagedBans = loadBans()
local players, bans = Players.new(read("players")), Bans.new(savedBans)
local aside = file.Find("takaro/bans_unreadable_*.json", "DATA")
if damagedBans or aside[1] then
	bans.problem = "the saved bans could not be read" .. (aside[1] and ", they are in data/takaro/" .. aside[1] or "")
		.. ": put them back into data/takaro/bans.json, delete the copy and restart the server"
	log("error", bans.problem)
end
-- True once both copies hold the list; a failed first write leaves the second copy as it was.
local function saveBans()
	if bans.problem then return false, bans.problem end
	local text = json.encode(bans:list(os.time()))
	for i, name in ipairs({ "bans", "bans_copy" }) do
		local path = "takaro/" .. name .. ".json"
		file.Write(path, text) -- reports nothing: only reading it back shows a full disk or a read-only file
		if file.Read(path, "DATA") ~= text then
			if i == 1 then return false, "data/takaro/bans.json could not be written" end
			log("warn", "data/takaro/bans_copy.json could not be written")
		end
	end
	return true
end

-- When this server process started, the same in every Lua state of one process.
local process = os.time() - SysTime()
-- Events that wait belong to one Takaro server; with another registration token, identity or address they are dropped.
local server = util.SHA256(config.url .. "|" .. identity() .. "|" .. config.registrationToken)
local previous = read("session") or {}
if previous.server ~= server then previous = {} end
local sameProcess = math.abs((previous.process or 0) - process) < 3

local client, events
local function saveSession(stream)
	write("session", { server = server, process = process, online = json.array(events:snapshot()), stream = stream })
end

events = Events.new({
	emit = function(kind, data) client:event(kind, data) end,
	map = game.GetMap, now = SysTime, unix = os.time, log = log,
	changed = function() saveSession() end,
}, players, config)

local icon = file.Read("data_static/takaro/icon.png", "GAME")
local profile = Profile.new(VERSION, VERSIONSTR, icon, icon and util.SHA256(icon):sub(1, 12), host.base64)
local map = Map.new({
	map = game.GetMap(), now = SysTime, crc = function(bytes) return tonumber(util.CRC(bytes)) end,
	fingerprint = table.concat({ game.GetMap(), file.Size("maps/" .. game.GetMap() .. ".bsp", "GAME") or 0, file.Time("maps/" .. game.GetMap() .. ".bsp", "GAME") or 0 }, ":"),
	bounds = function() return host.mapBounds() end, probe = function(x, y) return host.mapProbe(x, y) end,
	load = function() return file.Read("takaro/maps/" .. game.GetMap() .. ".dat", "DATA") end, save = function(text) file.Write("takaro/maps/" .. game.GetMap() .. ".dat", text) end,
})
local actions = Actions.new({
	host = host, config = config, players = players, bans = bans, catalog = host.catalog, profile = profile,
	map = map, saveBans = saveBans, emitLogs = spew and config.forwardLog, readsConsole = spew,
})

local function open(handlers)
	local made, ws = pcall(GWSockets.createWebSocket, config.url)
	if not made or not ws then return nil, "TAKARO_WS_URL is not a ws:// or wss:// address" end
	local lastError
	function ws:onConnected() handlers.connected() end
	function ws:onMessage(text) handlers.message(text) end
	function ws:onError(text) lastError = text end
	function ws:onDisconnected(text) handlers.closed(lastError or text) end
	ws:open()
	return { send = function(text) ws:write(text) end, close = function() ws:close() end }
end

-- A stream goes on only from a clean shutdown: after a crash the saved numbers are old, and Takaro would take new events
-- for ones it already has.
client = Protocol.new({
	open = open, now = SysTime, random = math.random, uuid = uuid, log = log,
	request = function(action, args, reply) actions:run(action, args, reply) end,
	manifest = function() return actions:manifest() end,
	identify = profile:identify({ identityToken = identity(), registrationToken = config.registrationToken }),
}, { state = previous.stream })

events:resume(previous.online, sameProcess)
saveSession()
host.listen(events, bans, Actions.banText, saveBans)

hook.Add("InitPostEntity", "Takaro", function()
	-- server.cfg, which sets the hostname, runs after the map has loaded.
	timer.Simple(3, function()
		client.deps.identify.name = host.serverName()
		log("info", "connector " .. VERSION .. " starting for '" .. host.serverName() .. "' on " .. game.GetMap())
		host.mapBounds, host.mapProbe = host.mapSource()
		timer.Create("Takaro", 0.2, 0, function()
			client:tick()
			host.tick()
			events:tick()
		end)
		-- Drawing the map is a minute of work: quickly while nobody plays, at most 1 ms a tick otherwise.
		timer.Create("TakaroMap", 0, 0, function()
			if map:step(player.GetCount() == 0 and 0.012 or 0.001) then client:updateCapabilities() end
			if map.state == "ready" or map.state == "none" then timer.Remove("TakaroMap") end
		end)
		timer.Create("TakaroSave", 60, 0, function()
			limitLog()
			host.players()
			if players.dirty then write("players", players:save()) end
		end)
	end)
end)

-- Runs on every map change and on a normal stop.
hook.Add("ShutDown", "Takaro", function()
	for _, p in ipairs(host.players()) do players:touch(p, os.time()) end
	write("players", players:save())
	saveSession(client:state())
	if map.state == "scanning" then map:save() end
	client:stop()
end)

concommand.Add("takaro_status", function(ply)
	if IsValid(ply) then return end
	MsgN("[Takaro] " .. VERSION .. ", " .. client.phase .. ", protocol " .. client.version .. ", game server " .. tostring(client.gameServerId)
		.. ", " .. #client.events .. " unconfirmed events, " .. client.dropped .. " dropped, map " .. map:status())
end)
