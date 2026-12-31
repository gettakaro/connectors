-- Every action Takaro can ask for, against the host interface that game.lua implements (and the tests fake).
-- No socket and no GMod calls in here.
local json = TakaroInclude("takaro/json.lua")
local time = TakaroInclude("takaro/time.lua")
local config = TakaroInclude("takaro/config.lua")
local Players = TakaroInclude("takaro/players.lua")
local Catalog = TakaroInclude("takaro/catalog.lua")

local Actions = {}
Actions.__index = Actions

-- action -> the capability a protocol v1 identify declares for it. testReachability and getGameIcon need none of their own.
Actions.CAPABILITY = {
	getPlayers = "players.list", getPlayer = "players.get", getPlayerLocation = "players.location",
	getPlayerInventory = "players.inventory", teleportPlayer = "players.teleport",
	listItems = "items.list", giveItem = "items.give", listEntities = "entities.list", listLocations = "locations.list",
	sendMessage = "chat.send", executeConsoleCommand = "console.execute",
	kickPlayer = "moderation.kick", banPlayer = "moderation.ban", unbanPlayer = "moderation.unban", listBans = "moderation.listBans",
	shutdown = "server.shutdown",
}
Actions.EVENTS = { "player-connected", "player-disconnected", "chat-message", "player-death", "entity-killed", "log" }

local FOREVER = 100 * 365 * 86400 -- Takaro sends a permanent ban as one that ends centuries from now
local MAX_ENTITIES = 25 -- per giveItem; each one is a physical object next to the player

local function fail(code, message) error({ code = code, message = message }, 0) end

-- deps: host, config, players, bans, catalog, profile, map (optional), saveBans() -> saved, why, emitLogs (bool), readsConsole (bool)
function Actions.new(deps) return setmetatable(deps, Actions) end

function Actions:manifest()
	local names, out = {}, json.array({})
	for action, name in pairs(Actions.CAPABILITY) do
		local off = action == "shutdown" and not self.config.destructive or action == "executeConsoleCommand" and not self.readsConsole
		if not off then names[#names + 1] = name end
	end
	for _, e in ipairs(Actions.EVENTS) do
		if e ~= "log" or self.emitLogs then names[#names + 1] = "events." .. e end
	end
	table.sort(names)
	for _, n in ipairs(names) do out[#out + 1] = { name = n } end
	local map = self.map and self.map:capability()
	if map then out[#out + 1] = map end
	out[#out + 1] = self.profile:capability()
	return out
end

-- Args come as an object, as [], as a JSON string holding either, or not at all.
function Actions.args(raw)
	if type(raw) == "string" then
		if raw:match("^%s*$") then return {} end
		local v, why = json.decode(raw)
		if v == nil then fail("invalid_args", "args is not valid JSON: " .. tostring(why)) end
		raw = v
	end
	if type(raw) ~= "table" or raw == json.null then return {} end
	return raw
end

local function text(v)
	if type(v) == "string" then return v end
	if type(v) == "number" then return tostring(v) end
	return nil
end

-- { gameId }, { player: { gameId } } or a whole player-on-gameserver row with player.gameId inside.
local function playerId(a)
	local p = a
	for _ = 1, 3 do
		if type(p) ~= "table" then break end
		local id = text(p.gameId)
		if id and id ~= "" then return id, p end
		p = p.player
	end
	return nil
end

local function requirePlayerId(a)
	local id, row = playerId(a)
	if not id then fail("invalid_args", "missing player gameId") end
	return id, row
end

function Actions:requireOnline(a)
	local id = requirePlayerId(a)
	local p = self.host.find(id)
	if not p then fail("not_found", "player " .. id .. " is not online") end
	return p
end

local function check(ok, why, code) if not ok then fail(code or "game_error", why or "the game refused") end end

local handlers = {}

function handlers:testReachability(_, reply) reply({ connectable = true, reason = json.null }) end

function handlers:getPlayers(_, reply)
	local out = json.array({})
	for _, p in ipairs(self.host.players()) do
		self.players:touch(p, self.host.unix())
		out[#out + 1] = Players.wire(p)
	end
	reply(out)
end

-- Always a valid player: Takaro asks for offline players too and treats anything else as a broken mod.
function handlers:getPlayer(a, reply)
	local id = requirePlayerId(a)
	local live = self.host.find(id)
	if live then return reply(Players.wire(live)) end
	local known = self.players:get(id)
	reply(Players.wire({ gameId = id, name = known and known.name }))
end

-- The last known position for a player who just left: Takaro asks for it right after player-disconnected.
function handlers:getPlayerLocation(a, reply)
	local id = requirePlayerId(a)
	local p = self.host.find(id)
	local known = self.players:get(id)
	local pos = p and p.position or known and known.position
	if not pos then return reply(json.null) end
	reply({ x = pos.x, y = pos.y, z = pos.z, dimension = not p and known.map or self.host.map() })
end

function handlers:getPlayerInventory(a, reply)
	local p = self:requireOnline(a)
	local out = json.array({})
	for _, i in ipairs(self.host.inventory(p.gameId)) do out[#out + 1] = { code = i.code, name = i.name, amount = i.amount } end
	reply(out)
end

function handlers:listItems(_, reply) reply(Catalog.wire((self.catalog:items()))) end
function handlers:listEntities(_, reply) reply(Catalog.wire(self.catalog:entities())) end

function handlers:listLocations(_, reply)
	local out = json.array({})
	for _, l in ipairs(self.host.locations()) do
		out[#out + 1] = { code = l.code, name = l.name, position = { x = l.x, y = l.y, z = l.z, dimension = self.host.map() } }
	end
	reply(out)
end

function handlers:giveItem(a, reply)
	local p = self:requireOnline(a)
	local key = text(a.item) or text(a.code) or text(a.name)
	if not key or key == "" then fail("invalid_args", "missing item") end
	local amount = a.amount == nil and 1 or tonumber(a.amount)
	if not amount or amount < 1 or amount ~= math.floor(amount) then fail("invalid_args", "amount must be a whole number of at least 1") end
	local item = self.catalog:item(key)
	if not item then fail("not_found", "unknown item '" .. key .. "'") end
	if item.kind == "weapon" and amount > 1 then fail("invalid_args", "a player can carry only one " .. item.name) end
	if item.kind == "entity" and amount > MAX_ENTITIES then fail("invalid_args", "at most " .. MAX_ENTITIES .. " of " .. item.name .. " at a time") end
	check(self.host.give(p.gameId, item, amount))
	self.host.log("info", "gave " .. amount .. "x " .. item.name .. " (" .. item.code .. ") to " .. p.name)
	reply(json.null)
end

function handlers:sendMessage(a, reply)
	local message = text(a.message)
	if not message or message == "" then fail("invalid_args", "missing message") end
	local opts = type(a.opts) == "table" and a.opts or {}
	local to = playerId(opts) or playerId({ player = opts.recipient })
	if to and not self.host.find(to) then fail("not_found", "recipient " .. to .. " is not online") end
	if not to and opts.recipient ~= nil then fail("invalid_args", "recipient has no gameId") end
	local sender = text(opts.senderNameOverride)
	if not sender or sender == "" then sender = self.config.chatSenderName or self.host.serverName() end
	self.host.say(sender, message, to)
	reply(json.null)
end

function handlers:executeConsoleCommand(a, reply)
	local function refuse(why) reply({ success = false, rawResult = "", errorMessage = why }) end
	if not self.readsConsole then return refuse("the enginespew module did not load, so the answer of a command cannot be read") end
	local line = (text(a.command) or ""):match("^%s*(.-)%s*$")
	local verb, why = config.commandVerb(line)
	if not verb then return refuse(why) end
	if not self.config.allowlist[verb] then return refuse("command_not_allowed: '" .. verb .. "' is not in CONSOLE_ALLOWLIST") end
	self.host.console(line, verb, function(output, err)
		if err then return refuse(err) end
		local failed = output:match('^Unknown command[: ][^\n]*') or output:match("^[^\n]*ConsoleCommand blocked![^\n]*")
		reply({ success = not failed, rawResult = output, errorMessage = failed or json.null })
	end)
end

function handlers:teleportPlayer(a, reply)
	local p = self:requireOnline(a)
	local x, y, z = tonumber(a.x), tonumber(a.y), tonumber(a.z)
	if not (x and y and z) then fail("invalid_args", "teleportPlayer needs numeric x, y and z") end
	if a.dimension and a.dimension ~= self.host.map() then
		fail("not_found", "the server is on " .. self.host.map() .. ", not on " .. tostring(a.dimension))
	end
	check(self.host.teleport(p.gameId, x, y, z))
	reply(json.null)
end

function handlers:kickPlayer(a, reply)
	local p = self:requireOnline(a)
	self.host.kick(p.gameId, text(a.reason) or "Kicked")
	reply(json.null)
end

function handlers:banPlayer(a, reply)
	local id, row = requirePlayerId(a)
	if not Players.isSteamId(id) then fail("invalid_args", "cannot ban '" .. id .. "': not a SteamID64") end
	local expires
	if a.expiresAt ~= nil then
		expires = time.parse(a.expiresAt)
		if not expires then fail("invalid_args", "expiresAt is not an ISO timestamp") end
		if expires - self.host.unix() > FOREVER then expires = nil end
	end
	local reason = text(a.reason)
	if not reason or reason == "" then reason = "Banned" end
	local live = self.host.find(id)
	local name = live and live.name or self.players:name(id) or text(row.name)
	if name == id then name = nil end
	self:changeBan(id, function() self.bans:add(id, name, reason, expires) end)
	if live then self.host.kick(id, Actions.banText(self.bans.byId[id])) end
	reply(json.null)
end

-- A change that cannot be saved is undone and refused: the player would be free again after a restart.
function Actions:changeBan(id, change)
	if self.bans.problem then fail("game_error", self.bans.problem) end
	local before = self.bans.byId[id]
	change()
	local saved, why = self.saveBans()
	if not saved then
		self.bans.byId[id] = before
		fail("game_error", "the ban list could not be saved: " .. tostring(why))
	end
end

function Actions.banText(ban)
	local till = ban.expiresAt and ("until " .. time.format(ban.expiresAt):sub(1, 16):gsub("T", " ") .. " UTC") or "permanently"
	return "You are banned " .. till .. ": " .. ban.reason
end

function handlers:unbanPlayer(a, reply)
	local id = requirePlayerId(a)
	self:changeBan(id, function() self.bans:remove(id) end)
	if Players.isSteamId(id) then self.host.engineUnban(id) end
	reply(json.null)
end

-- A row without a real name is left out: Takaro needs a name and would write a made-up one onto the player.
function handlers:listBans(_, reply)
	if self.bans.problem then fail("game_error", self.bans.problem) end
	local out, seen = json.array({}), {}
	local function add(id, name, reason, expires)
		name = name or self.players:name(id)
		if seen[id] or not name then return end
		seen[id] = true
		out[#out + 1] = {
			player = Players.wire({ gameId = id, name = name }),
			reason = reason or json.null, expiresAt = expires and time.format(expires) or json.null,
		}
	end
	for _, b in ipairs(self.bans:list(self.host.unix())) do add(b.gameId, self.players:name(b.gameId) or b.name, b.reason, b.expiresAt) end
	for _, id in ipairs(self.host.engineBans()) do add(id) end
	reply(out)
end

function handlers:shutdown(_, reply)
	if not self.config.destructive then
		fail("unsupported", "shutdown is disabled; set ENABLE_DESTRUCTIVE_COMMANDS=true in data/takaro/config.txt to allow it")
	end
	reply(json.null)
	self.host.shutdown()
end

function handlers:getMapTile(a, reply)
	if not self.map then fail("unsupported", "this connector has no map") end
	if a.dimension ~= nil and a.dimension ~= self.host.map() then fail("not_found", "no map for '" .. tostring(a.dimension) .. "'") end
	local zoom, x, y = tonumber(a.zoom or a.z), tonumber(a.x), tonumber(a.y)
	if not (zoom and x and y) then fail("invalid_args", "getMapTile takes { dimension, zoom, x, y }") end
	local function send()
		local png, why = self.map:tile(zoom, x, y)
		if not png then return reply(nil, { code = "not_found", message = why }) end
		reply({ mimeType = "image/png", data = self.host.base64(png) })
	end
	-- Drawing a tile takes 10 to 20 ms and Takaro asks for a whole screen of them at once.
	if self.map:cached(zoom, x, y) then send() else self.host.later(send) end
end

function handlers:getGameIcon(_, reply)
	local icon = self.profile:icon()
	if not icon then fail("unsupported", "no icon") end
	reply(icon)
end

Actions.handlers = handlers

-- Runs one request. reply(result) or reply(nil, { code, message }) is called exactly once, now or later.
function Actions:run(action, raw, reply)
	local handler = handlers[action]
	if not handler then return reply(nil, { code = "unsupported", message = "unknown action '" .. tostring(action) .. "'" }) end
	local ok, err = pcall(function() handler(self, Actions.args(raw), reply) end)
	if ok then return end
	if type(err) ~= "table" or not err.code then err = { code = "internal", message = tostring(err) } end
	reply(nil, err)
end

return Actions
