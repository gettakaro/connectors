-- Unit tests for everything that does not touch the engine. Run: luajit tests/run.lua (from games/gmod).
local ROOT = "mod/addons/takaro/lua/"
function include(path) return dofile(ROOT .. path) end -- runs the file every time, like GMod's
-- The 32-bit server cuts %d to 32 bits; here that is an error.
local format = string.format
function string.format(f, ...)
	if f:find("%%%d*d") then for _, v in ipairs({ ... }) do assert(type(v) ~= "number" or math.abs(v) < 2 ^ 31, "%d with more than 32 bits") end end
	return format(f, ...)
end
include("takaro/loader.lua")
local include = TakaroInclude

local json, time, config = include("takaro/json.lua"), include("takaro/time.lua"), include("takaro/config.lua")
local Protocol, Players, Bans = include("takaro/protocol.lua"), include("takaro/players.lua"), include("takaro/bans.lua")
local Catalog, Events, Actions = include("takaro/catalog.lua"), include("takaro/events.lua"), include("takaro/actions.lua")
local Profile, Map = include("takaro/profile.lua"), include("takaro/map.lua")

local passed, failed = 0, 0
local function test(name, fn)
	local ok, err = xpcall(fn, debug.traceback)
	if ok then passed = passed + 1 else failed = failed + 1 print("FAIL " .. name .. "\n" .. tostring(err)) end
end
local function eq(got, want, what)
	if type(got) == "table" then got = json.encode(got) end
	if type(want) == "table" then want = json.encode(want) end
	if got ~= want then error((what or "") .. ": got " .. tostring(got) .. ", want " .. tostring(want), 2) end
end

local A, B = "76561198000000001", "76561198000000002"

---------------------------------------------------------------- json, time, config
test("json round trip", function()
	local v = json.decode('{"a":[1,2,{"b":null}],"s":"\\u00e9\\ud83d\\ude00\\n","n":-1.5e2,"t":true}')
	eq(v.s, "é😀\n") eq(v.n, -150) eq(v.t, true) eq(#v.a, 3) eq(v.a[3].b, nil)
	eq(json.encode(json.array({})), "[]") eq(json.encode({}), "{}") eq(json.encode(json.null), "null")
	eq(json.decode(json.encode({ s = 'q"\\\1é' })).s, 'q"\\\1é')
	eq(json.encode("a\255b"), '"a\239\191\189b"')
	for _, bad in ipairs({ "", "{", "[1,]", '{"a"}', "nope", "1 2", '"\\x"' }) do eq(json.decode(bad), nil, bad) end
end)
test("time", function()
	eq(time.parse("2026-12-08T10:00:00.000Z"), 1796724000)
	eq(time.parse("2026-12-08T12:00:00+02:00"), 1796724000)
	eq(time.parse("2026-12-08T10:00:00.5+00:00"), 1796724000)
	for _, bad in ipairs({ "soon", "2026-99-99T99:99:99BAD", "2026-12-08T10:00:00BAD", "2026-13-08T10:00:00Z", "2026-12-08T10:61:00Z" }) do eq(time.parse(bad), nil, bad) end
	eq(time.format(1796724000), "2026-12-08T10:00:00.000Z") eq(time.format(951782399), "2000-02-28T23:59:59.000Z") eq(time.format(951782400), "2000-02-29T00:00:00.000Z")
	for _, t in ipairs({ 0, 1796724000, 2147483648, 4107542399, 15986498816 }) do eq(time.parse(time.format(t)), t) eq(json.decode(json.encode({ t }))[1], t) end
end)
test("config", function()
	local c = config.parse(config.TEMPLATE)
	eq(c.registrationToken, nil) eq(c.url, config.DEFAULT_URL) eq(c.allowlist.status, true) eq(c.allowlist.changelevel, true)
	eq(c.destructive, false) eq(c.includeBots, false) eq(c.forwardLog, true)
	c = config.parse("\239\187\191REGISTRATION_TOKEN = abc=d\r\nCONSOLE_ALLOWLIST=\r\nCHAT_COLOR=#010203\r\n")
	eq(c.registrationToken, "abc=d") eq(next(c.allowlist), nil) eq(c.chatColor[3], 3)
end)
test("one command per line", function()
	eq(config.commandVerb("Status x"), "status") eq(config.commandVerb('say "a;b"'), "say") eq(config.commandVerb('"quit" now'), "quit")
	for _, bad in ipairs({ "status;quit", "status\nquit", 'say "a;quit', "", '""' }) do eq(config.commandVerb(bad), nil, bad) end
end)

---------------------------------------------------------------- protocol
local function rig(state, request)
	local r = { t = 100, sent = {}, logs = {}, opened = 0, ids = 0 }
	r.client = Protocol.new({
		open = function(h) r.opened = r.opened + 1 r.h = h return { send = function(s) r.sent[#r.sent + 1] = s end, close = function() end } end,
		now = function() return r.t end, random = function() return 0.5 end,
		uuid = function() r.ids = r.ids + 1 return "id" .. r.ids end,
		log = function(l, s) r.logs[#r.logs + 1] = l .. " " .. s end,
		request = request or function(_, _, reply) reply({ ok = true }) end,
		manifest = function() return json.array({ { name = "players.list" } }) end,
		identify = { identityToken = "SECRET1", registrationToken = "SECRET2", name = "n" },
	}, { state = state })
	function r.last() return json.decode(r.sent[#r.sent]) end
	function r.up(v)
		r.client:tick() r.h.connected()
		r.h.message('{"type":"identifyResponse","payload":{"gameServerId":"gs","protocolVersion":' .. (v or 1) .. "}}")
	end
	return r
end
test("identify, then requests by id", function()
	local r = rig() r.client:tick() r.h.connected()
	local id = r.last()
	r.h.message('{"type":"request","requestId":"r0","payload":{"action":"testReachability","args":"{}"}}')
	eq(r.last().requestId, "r0", "answers before identifyResponse")
	eq(id.type, "identify") eq(id.payload.registrationToken, "SECRET2") eq(#id.payload.protocolVersions, 2) eq(id.payload.capabilities[1].name, "players.list")
	r.h.message('{"type":"identifyResponse","payload":{"gameServerId":"gs","protocolVersion":1}}')
	eq(r.client:ready(), true)
	r.h.message('{"type":"request","requestId":"r1","payload":{"action":"x","args":"{}"}}')
	eq(r.last().requestId, "r1") eq(r.last().payload.ok, true)
	for _, l in ipairs(r.logs) do assert(not l:find("SECRET"), "token in log: " .. l) end
end)
test("errors per protocol version", function()
	local fail = function(_, _, reply) reply(nil, { code = "not_found", message = "gone" }) reply({}) end
	local r = rig(nil, fail) r.up(1) local n = #r.sent
	r.h.message('{"type":"request","requestId":"r","payload":{"action":"x"}}')
	eq(#r.sent, n + 1, "one answer") eq(r.last().type, "response") eq(r.last().error.code, "not_found")
	r = rig(nil, fail) r.up(0)
	r.h.message('{"type":"request","requestId":"r","payload":{"action":"x"}}')
	eq(r.last().type, "error") eq(r.last().payload.error, "gone")
end)
test("events wait for ack and are resent after a reconnect", function()
	local r = rig() r.client:event("log", { msg = "early" }) r.up()
	eq(r.last().payload.data.msg, "early") eq(r.last().payload.seq, 1)
	r.client:event("log", { msg = "two" })
	r.h.message('{"type":"eventAck","payload":{"streamId":"id1","upTo":1}}') eq(#r.client.events, 1)
	r.h.message('{"type":"eventAck","payload":{"streamId":"other","upTo":9}}') eq(#r.client.events, 1)
	r.t = r.t + 20 r.h.closed("bye") local old = r.h
	r.client:tick() eq(r.opened, 1) r.t = r.t + 0.4 r.up() eq(r.opened, 2)
	eq(r.last().payload.seq, 2) eq(r.last().payload.streamId, "id1")
	old.closed("late") eq(r.client:ready(), true, "a late callback of the old socket")
end)
test("stream survives a map change", function()
	local r = rig() r.up() r.client:event("log", { msg = "x" })
	local saved = json.decode(json.encode(r.client:state()))
	r.client:stop() r.t = r.t + 99 r.client:tick() eq(r.opened, 1, "stopped")
	local n = rig(saved) n.up()
	eq(n.last().payload.streamId, "id1") eq(n.last().payload.seq, 1) n.client:event("log", { msg = "y" }) eq(n.last().payload.seq, 2)
end)
test("dead link, refused identify, back-off", function()
	local r = rig() r.up() r.t = r.t + 10 r.client:tick() eq(r.last().type, "ping")
	r.t = r.t + 21 r.client:tick() eq(r.client:ready(), false)
	r = rig() r.client:tick() r.h.connected() r.h.message('{"type":"identifyResponse","payload":{"error":"401"}}')
	eq(r.client.phase, "idle") assert(table.concat(r.logs, "\n"):find("REGISTRATION_TOKEN"))
	eq(Protocol.delay(99, 1, 60), 60) assert(Protocol.delay(0, 1, 60) < 0.36)
end)
test("attempts that fail in a row may take longer", function()
	local r = rig()
	for _, limit in ipairs({ 20, 60, 180, 300, 300 }) do
		r.t = r.t + 61 r.client:tick() eq(r.client.phase, "connecting")
		r.t = r.t + limit - 1 r.client:tick() eq(r.client.phase, "connecting")
		r.t = r.t + 1 r.client:tick() eq(r.client.phase, "idle")
	end
end)
test("outbox is bounded, console lines go first", function()
	local r = rig() r.client:event("player-disconnected", {}) for i = 1, 600 do r.client:event("log", { msg = tostring(i) }) end
	eq(#r.client.events, 101) eq(r.client.events[1].type, "player-disconnected") eq(r.client.events[101].seq, 601) eq(r.client.dropped, 500)
	for _ = 1, 600 do r.client:event("chat-message", {}) end
	eq(#r.client.events, 500) eq(r.client.events[500].seq, 1201)
end)
test("no token in the log, whatever Takaro answers", function()
	local r = rig() r.client:tick() r.h.connected()
	r.h.message("not json SECRET2") r.h.message('{"type":"error","payload":{"x":"SECRET1"}}') r.h.message('{"type":"eventError","payload":"SECRET1"}')
	r.h.message('{"type":"identifyResponse","payload":{"error":"token SECRET2 is wrong"}}') r.t = r.t + 9 r.client:tick() r.h.closed("bye SECRET1")
	local all = table.concat(r.logs, "\n") assert(all:find("<redacted> is wrong", 1, true)) assert(not all:find("SECRET"), all)
end)

---------------------------------------------------------------- catalogue
local catalog = Catalog.new({
	phrases = function() return { "weapon_crowbar=Crowbar\r\nPistol_ammo=Pistol Ammo\n# c=d\nnpc_zombie=Zombie\nitem_healthkit=Health Kit" } end,
	weaponList = function() return { weapon_crowbar = { ClassName = "weapon_crowbar", PrintName = "#weapon_crowbar" }, weapon_base = { ClassName = "weapon_base" } } end,
	weaponClasses = function() return { { ClassName = "weapon_ttt_silenced_pistol", PrintName = "Scripted Weapon" }, { ClassName = "weapon_base" },
		{ ClassName = "weapon_ttt_knife", PrintName = "weapon_ttt_knife", Base = "weapon_mybasething" }, { ClassName = "weapon_mybasething" } } end,
	strings = function() return { '-- x\nL.knife_name      = "Knife"\n' } end,
	source = function(class) return class == "weapon_ttt_knife" and 'if CLIENT then\n   SWEP.PrintName   = "knife_name"\nend' or nil end,
	entityList = function() return { item_healthkit = { ClassName = "item_healthkit", PrintName = "#item_healthkit" } } end,
	npcList = function() return { npc_zombie = { Class = "npc_zombie", Name = "#npc_zombie" }, Medic = { Class = "npc_citizen", Name = "Medic" } } end,
	ammoTypes = function() return { [3] = "Pistol", [9] = "StriderMinigun" } end,
	customAmmo = function() return {} end,
})
test("human names", function()
	local names = {}
	for _, i in ipairs(Catalog.wire((catalog:items()))) do names[#names + 1] = i.code .. "=" .. i.name end
	eq(table.concat(names, ","), "ammo:Pistol=Pistol Ammo,item_healthkit=Health Kit,weapon_crowbar=Crowbar,weapon_ttt_knife=Knife,weapon_ttt_silenced_pistol=Silenced Pistol")
	eq(catalog:item("CROWBAR").code, "weapon_crowbar") eq(catalog:item("nope"), nil)
	eq(catalog:entityName("Medic", "npc_citizen"), "Medic") eq(catalog:entityName(nil, "npc_zombie"), "Zombie") eq(catalog:entityName(nil, "npc_antlion_guard"), "Antlion Guard")
end)

---------------------------------------------------------------- events
local function eventRig(cfg)
	local r = { out = {}, t = 0 }
	r.events = Events.new({
		emit = function(k, d) r.out[#r.out + 1] = { k, d } end, map = function() return "gm_test" end,
		now = function() return r.t end, unix = function() return 1000 end, changed = function() end, log = function() end,
	}, Players.new(), cfg or { forwardLog = true, logLinesPerMinute = 3 })
	return r
end
local function P(id, name) return { gameId = id, name = name, ip = "1.2.3.4", ping = 20, position = { x = 1, y = 2, z = 3 } } end
test("identity on every event", function()
	local r = eventRig() r.events:connected(P(A, "Al")) r.events:connected(P(A, "Al")) eq(#r.out, 1, "one connect")
	local p = r.out[1][2].player
	eq(p.gameId, A) eq(p.steamId, A) eq(p.platformId, "steam:" .. A) eq(r.out[1][2].position.dimension, "gm_test")
	r.events:disconnected(P(A, "Al")) r.events:disconnected(P(A, "Al")) eq(#r.out, 2) eq(r.out[2][2].player.steamId, A)
	eq(Players.wire({ gameId = "BOT_x", name = "x" }).steamId, nil)
end)
test("death and chat", function()
	local r = eventRig() r.events:death(P(A, "Al"), P(A, "Al")) eq(r.out[1][2].attacker, nil)
	r.events:death(P(A, "Al"), P(B, "Bo")) eq(r.out[2][2].attacker.gameId, B)
	r.events:chat(P(A, "Al"), "hi", true) eq(r.out[3][2].channel, "team") r.events:chat(P(A, "Al"), "", false) eq(#r.out, 3)
end)
test("map change keeps players, restart does not", function()
	local a = eventRig() a.events:connected(P(A, "Al")) a.events:connected(P(B, "Bo"))
	local snap = a.events:snapshot()
	local b = eventRig() b.events:resume(snap, true) b.events:connected(P(A, "Al")) eq(#b.out, 0)
	b.t = 181 b.events:tick() eq(#b.out, 1) eq(b.out[1][1], "player-disconnected") eq(b.out[1][2].player.gameId, B)
	local c = eventRig() c.events:resume(snap, false) eq(#c.out, 2)
end)
test("console lines", function()
	local r = eventRig() r.events:console("one ") r.events:console("line\n[Takaro] own\n\ntwo\nthr") r.events:console("ee\nfour\n")
	eq(#r.out, 3) eq(r.out[1][2].msg, "one line") eq(r.out[3][2].msg, "three") r.t = 61 r.events:console("five\n") eq(#r.out, 4)
end)

---------------------------------------------------------------- actions
local function actionRig(cfg)
	local r = { online = { [A] = P(A, "Al") }, calls = {}, t = 1796724000 }
	local function note(...) r.calls[#r.calls + 1] = table.concat({ ... }, "|") end
	local host = {
		log = function() end, unix = function() return r.t end, map = function() return "gm_test" end, serverName = function() return "Srv" end,
		base64 = function(s) return "b64" .. #s end,
		players = function() local o = {} for _, p in pairs(r.online) do o[#o + 1] = p end return o end,
		find = function(id) return r.online[id] end,
		inventory = function() return { { code = "weapon_crowbar", name = "Crowbar", amount = 1 } } end,
		locations = function() return { { code = "spawn", name = "Spawn", x = 1, y = 2, z = 3 } } end,
		give = function(id, item, n) note("give", id, item.code, n) return r.refuse == nil, r.refuse end,
		say = function(s, m, to) note("say", s, m, tostring(to)) end,
		console = function(line, _, reply) reply(line == "users" and 'Unknown command "users"' or "out:" .. line) end,
		teleport = function(id, x, y, z) note("tp", id, x, y, z) return true end,
		kick = function(id, why) note("kick", id, why) r.online[id] = nil end,
		engineBans = function() return { B } end, engineUnban = function(id) note("eunban", id) end, shutdown = function() note("down") end,
	}
	r.players, r.bans, r.saves = Players.new({ { gameId = A, name = "Al", position = { x = 9, y = 9, z = 9 } } }), Bans.new(), 0
	r.actions = Actions.new({
		host = host, config = config.parse(cfg or ""), players = r.players, bans = r.bans, catalog = catalog, emitLogs = true, readsConsole = true,
		profile = Profile.new("1.0.0", "2026", "PNG", "abc", host.base64), saveBans = function() r.saves = r.saves + 1 return r.saveFails == nil, r.saveFails end,
	})
	function r.call(action, args)
		local n, res, err = 0
		r.actions:run(action, args, function(a, b) n, res, err = n + 1, a, b end)
		eq(n, 1, action .. " answers once")
		return res, err
	end
	return r
end
test("args in every shape", function()
	local r = actionRig()
	for _, a in ipairs({ { gameId = A }, { player = { gameId = A } }, { player = { player = { gameId = A } } }, '{"gameId":"' .. A .. '"}' }) do
		eq(r.call("getPlayer", a).name, "Al")
	end
	eq(select(2, r.call("getPlayer", "[]")).code, "invalid_args") eq(select(2, r.call("getPlayer", "{bad")).code, "invalid_args")
	eq(#r.call("getPlayers", nil), 1) eq(select(2, r.call("fly", {})).code, "unsupported")
end)
test("offline players", function()
	local r = actionRig() r.online = {}
	eq(r.call("getPlayer", { gameId = B }).steamId, B) eq(r.call("getPlayerLocation", { gameId = A }).x, 9)
	eq(r.call("getPlayerLocation", { gameId = A }).dimension, "gm_test") r.players:touch({ gameId = A, name = "Al", position = { x = 1, y = 1, z = 1 }, map = "gm_old" }, 1)
	eq(r.call("getPlayerLocation", { gameId = A }).dimension, "gm_old", "the map they left from")
	eq(r.call("getPlayerLocation", { gameId = B }), json.null) eq(json.encode(r.call("getPlayers", {})), "[]")
	for _, a in ipairs({ "giveItem", "teleportPlayer", "kickPlayer", "getPlayerInventory" }) do eq(select(2, r.call(a, { gameId = A, item = "x" })).code, "not_found") end
end)
test("giveItem", function()
	local r = actionRig()
	eq(r.call("giveItem", { gameId = A, item = "ammo:Pistol", amount = 5, quality = nil }), json.null) eq(r.calls[1], "give|" .. A .. "|ammo:Pistol|5")
	eq(select(2, r.call("giveItem", { gameId = A, item = "weapon_crowbar", amount = 2 })).code, "invalid_args")
	eq(select(2, r.call("giveItem", { gameId = A, item = "x" })).code, "not_found") eq(select(2, r.call("giveItem", { gameId = A, item = "Crowbar", amount = 0.5 })).code, "invalid_args")
	r.refuse = "dead" eq(select(2, r.call("giveItem", { gameId = A, item = "Crowbar" })).message, "dead")
end)
test("sendMessage", function()
	local r = actionRig()
	r.call("sendMessage", { message = "hi" }) eq(r.calls[1], "say|Srv|hi|nil")
	r.call("sendMessage", { message = "hi", opts = { recipient = { gameId = A }, senderNameOverride = "X" } }) eq(r.calls[2], "say|X|hi|" .. A)
	eq(select(2, r.call("sendMessage", { message = "hi", opts = { recipient = { gameId = B } } })).code, "not_found") eq(#r.calls, 2, "never broadcast a whisper")
	eq(select(2, r.call("sendMessage", { message = "hi", opts = { recipient = {} } })).code, "invalid_args")
end)
test("console", function()
	local r = actionRig()
	eq(r.call("executeConsoleCommand", { command = "status" }).rawResult, "out:status") eq(r.call("executeConsoleCommand", { command = "users" }).success, false)
	eq(r.call("executeConsoleCommand", { command = "quit" }).success, false) eq(r.call("executeConsoleCommand", { command = "status;quit" }).success, false)
	local function declared() return json.encode(r.actions:manifest()):find("console.execute", 1, true) ~= nil end
	eq(declared(), true) r.actions.readsConsole = false eq(declared(), false) eq(r.call("executeConsoleCommand", { command = "status" }).success, false)
end)
test("bans", function()
	local r = actionRig()
	r.call("banPlayer", { gameId = A, reason = "grief", expiresAt = "2026-12-08T10:01:00Z" }) assert(r.calls[1]:find("^kick|" .. A .. "|You are banned until 2026%-12%-08 10:01 UTC: grief"))
	local rows = r.call("listBans", {}) eq(#rows, 1, "engine ban without a name is left out") eq(rows[1].player.name, "Al") eq(rows[1].reason, "grief")
	r.t = r.t + 61 eq(#r.call("listBans", {}), 0, "expired") eq(r.bans:active(A, r.t), nil)
	r.online[A] = P(A, "Al")
	r.call("banPlayer", { gameId = A, reason = "cheat", expiresAt = "2476-08-05T00:00:00.000Z" }) assert(r.calls[#r.calls]:find("You are banned permanently: cheat", 1, true))
	eq(r.call("listBans", {})[1].expiresAt, json.null) eq(Bans.new(json.decode(json.encode(r.bans:list(r.t)))):active(A, r.t).reason, "cheat") r.call("unbanPlayer", { gameId = A })
	r.call("banPlayer", { gameId = B }) eq(#r.call("listBans", {}), 0, "no name") assert(r.bans:active(B, r.t))
	r.call("unbanPlayer", { gameId = B }) eq(r.bans:active(B, r.t), nil)
	eq(select(2, r.call("banPlayer", { gameId = "BOT_x" })).code, "invalid_args") eq(select(2, r.call("banPlayer", { gameId = A, expiresAt = "x" })).code, "invalid_args")
end)
test("a ban that cannot be saved is undone and refused", function()
	local r = actionRig()
	r.call("banPlayer", { gameId = A, reason = "kept", expiresAt = "2026-12-09T10:00:00Z" })
	r.saveFails = "disk full" local n = #r.calls
	local _, err = r.call("banPlayer", { gameId = A, reason = "new" }) eq(err.code, "game_error") eq(r.bans:active(A, r.t).reason, "kept")
	eq(#r.calls, n, "nobody kicked")
	_, err = r.call("unbanPlayer", { gameId = A }) eq(err.code, "game_error") eq(r.bans:active(A, r.t).reason, "kept")
	_, err = r.call("banPlayer", { gameId = B, reason = "x" }) eq(err.code, "game_error") eq(r.bans.byId[B], nil)
end)
test("unreadable saved bans: nothing changed or listed", function()
	eq(Bans.decode('[{"gameId":"' .. A .. '","reason":"r","expiresAt":5}]')[1].expiresAt, 5) eq(#Bans.decode("[]"), 0)
	for _, bad in ipairs({ "", "{broken", "{}", '{"a":1}', "null", '[{"gameId":"' .. A .. '"},{"reason":"no id"}]', '[{"gameId":"' .. A .. '","expiresAt":"soon"}]', "[1]" }) do
		eq(Bans.decode(bad), nil, bad)
	end
	local r = actionRig() r.bans:add(A, "Al", "kept") r.bans.problem = "unreadable"
	for _, call in ipairs({ { "listBans", {} }, { "banPlayer", { gameId = B } }, { "unbanPlayer", { gameId = A } } }) do
		local _, err = r.call(call[1], call[2]) eq(err.code, "game_error", call[1]) eq(err.message:find("unreadable", 1, true) ~= nil, true)
	end
	eq(r.saves, 0, "nothing written") eq(r.bans:active(A, r.t).reason, "kept") eq(r.bans.byId[B], nil)
end)
test("teleport and shutdown", function()
	local r = actionRig()
	r.call("teleportPlayer", { gameId = A, x = 1, y = 2, z = 3 }) eq(r.calls[1], "tp|" .. A .. "|1|2|3")
	eq(select(2, r.call("teleportPlayer", { gameId = A, x = 1, y = 2, z = 3, dimension = "gm_other" })).code, "not_found") eq(select(2, r.call("teleportPlayer", { gameId = A, x = 1 })).code, "invalid_args")
	eq(select(2, r.call("shutdown", {})).code, "unsupported") r = actionRig("ENABLE_DESTRUCTIVE_COMMANDS=true") eq(r.call("shutdown", {}), json.null) eq(r.calls[1], "down")
end)

---------------------------------------------------------------- map
test("map", function()
	local t, saved = 0, nil
	local deps = {
		map = "gm_test", fingerprint = "f", now = function() t = t + 0.0005 return t end, crc = function(s) return CRC(s) end,
		bounds = function() return { minX = -1024, maxX = 1024, minY = -512, maxY = 512, minZ = 0, maxZ = 100 } end,
		probe = function(x, y) if x * x + y * y < 90000 then return 83, 0, 0, 1, 0 end return x < 0 and 85 or 67, 0, 0, 1, 50 end,
		load = function() return saved end, save = function(s) saved = s end,
	}
	function CRC(s)
		local bit, c = require("bit"), 0xFFFFFFFF
		for i = 1, #s do
			c = bit.bxor(c, s:byte(i))
			for _ = 1, 8 do c = bit.band(c, 1) == 1 and bit.bxor(bit.rshift(c, 1), 0xEDB88320) or bit.rshift(c, 1) end
		end
		return bit.bnot(c) % 4294967296
	end
	local m = Map.new(deps) eq(m:capability(), nil) eq(m:tile(0, 0, 0), nil)
	local steps = 0 while not m:step() do steps = steps + 1 assert(steps < 1e6) end
	local d = m:capability().parameters.dimensions[1]
	eq(d.bounds.horizontal, { min = -1024, max = 1024 }) eq(d.bounds.vertical, { min = -1536, max = 512 })
	local again = Map.new(deps) eq(again:step(), true, "from the saved file") eq(again:tile(1, 0, 0), m:tile(1, 0, 0))
	saved = saved:sub(1, saved:find("\n") + 1024 * 100) local half = Map.new(deps)
	half:step() eq(half.state, "scanning") eq(#half.rows >= 100, true) while not half:step() do end eq(half:tile(0, 0, 0), m:tile(0, 0, 0), "resumed")
	eq(m:tile(4, 0, 0), nil) eq(m:tile(1, 0, 1), nil, "below the map") eq(m:tile(1, 2, 0), nil)
	local r, later = actionRig(), {} r.actions.map = m r.actions.host.later = function(job) later[#later + 1] = job end
	local got = {} local function ask(x) r.actions:run("getMapTile", { zoom = 3, x = x, y = 2 }, function(a, e) got[#got + 1] = a or e end) end
	ask(1) ask(2) ask(99) eq(#got, 0, "new tiles wait for their turn") for _, job in ipairs(later) do job() end eq(#got, 3) eq(got[1].mimeType, "image/png") eq(got[3].code, "not_found")
	ask(1) eq(#got, 4, "a drawn tile answers at once")
	local dir = os.getenv("TILE_DIR")
	if dir then for _, k in ipairs({ { 0, 0, 0 }, { 1, 0, 0 }, { 3, 3, 1 } }) do
		local f = assert(io.open(dir .. "/" .. table.concat(k, "_") .. ".png", "wb")) f:write(m:tile(k[1], k[2], k[3])) f:close()
	end end
end)

---------------------------------------------------------------- capabilities.json
test("capabilities.json matches the code", function()
	local f = io.open("capabilities.json") if not f then error("capabilities.json is missing") end
	local doc = assert(json.decode(f:read("*a"))) f:close()
	for action in pairs(Actions.handlers) do assert(doc.actions[action], action .. " is not in capabilities.json") end
	for action in pairs(doc.actions) do assert(Actions.handlers[action] or doc.actions[action].status == "unsupported", action .. " has no handler") end
	for _, e in ipairs(Actions.EVENTS) do assert(doc.events[e], e .. " is not in capabilities.json") end
end)

print(passed .. " passed, " .. failed .. " failed")
os.exit(failed == 0 and 0 or 1)
