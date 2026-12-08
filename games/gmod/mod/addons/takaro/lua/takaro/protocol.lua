-- The Takaro connection: connect, identify, heartbeat, reconnect, request answers and the event stream.
-- Carries no game symbols: the socket, clock and log are passed in, and tick() drives everything.
--
-- Protocol v1 (when Takaro picks it): events carry a streamId and a seq that only grows. Each event stays buffered
-- until Takaro's eventAck covers it and is sent again after a reconnect; Takaro drops what it already has. GMod
-- throws the Lua state away on every map change, so state() and opts.state carry the stream over.
local json = TakaroInclude("takaro/json.lua")

local Protocol = {}
Protocol.__index = Protocol

local PING = '{"type":"ping"}'
local PONG = '{"type":"pong"}'

Protocol.DEFAULTS = {
	connectTimeout = 20, maxConnectTimeout = 300, identifyTimeout = 20,
	pingInterval = 10, inboundTimeout = 30, -- three missed pongs mean a dead link, even when TCP says open
	stableAfter = 10, maxBackoff = 60,
	outbox = 500, outboxLogs = 100, -- console lines must not push out what players did
}

-- deps: open(handlers) -> { send(text), close() }, now() in seconds, random() in [0, 1), uuid(), log(level, text),
-- request(action, args, reply), identified(client), manifest() -> capabilities, identify = fields of the identify payload.
function Protocol.new(deps, opts)
	local o = setmetatable({}, { __index = Protocol.DEFAULTS })
	for k, v in pairs(opts or {}) do o[k] = v end
	local state = o.state or {}
	return setmetatable({
		deps = deps, opts = o,
		phase = "idle", -- idle -> connecting -> identifying -> ready
		version = 0, failures = 0, generation = 0, retryAt = deps.now(),
		streamId = state.streamId or deps.uuid(), seq = state.seq or 0, events = state.events or {}, dropped = 0,
	}, Protocol)
end

function Protocol.redact(text)
	return (text:gsub('("registrationToken"%s*:%s*")[^"]*', "%1<redacted>"):gsub('("identityToken"%s*:%s*")[^"]*', "%1<redacted>"))
end

-- For everything that came from Takaro or the socket: a refusal can repeat a token, in any shape.
function Protocol:safe(text)
	text = Protocol.redact(tostring(text))
	for _, key in ipairs({ "registrationToken", "identityToken" }) do
		local secret = self.deps.identify[key]
		if secret and secret ~= "" then text = text:gsub(secret:gsub("%p", "%%%0"), "<redacted>") end
	end
	return text
end

local function clip(text, max)
	max = max or 600
	return #text > max and text:sub(1, max) .. "...(" .. #text .. ")" or text
end

function Protocol:log(level, text) self.deps.log(level, text) end

-- The wait before the next attempt. A connection that was up for stableAfter seconds comes back within 0.35 s, jittered
-- so a Takaro deploy does not bring every server back at the same instant. Only failures in a row back off.
function Protocol.delay(failures, random, max)
	if failures <= 0 then return 0.05 + 0.3 * random end
	local ceiling = math.min(max, 2 ^ math.min(failures, 16))
	return ceiling / 2 + ceiling / 2 * random
end

-- How long one attempt may take. The socket tries Takaro's addresses one after the other, and the system waits 21 s
-- (Windows) to 130 s (Linux) on each one that does not answer, such as IPv6 on a host where it is broken. Attempts that
-- fail in a row get longer, until one lasts long enough to reach an address that works.
function Protocol.connectTimeout(failures, first, max) return math.min(max, first * 3 ^ math.min(failures, 16)) end

function Protocol:ready() return self.phase == "ready" end

function Protocol:write(text)
	if text ~= PING and text ~= PONG then self:log("debug", "SEND " .. clip(self:safe(text))) end
	self.conn.send(text)
end

function Protocol:send(message)
	-- Takaro already asks testReachability between identify and its answer, so "identifying" may speak too.
	if self.phase ~= "ready" and self.phase ~= "identifying" then return end
	self:write(json.encode(message))
end

-- Ends the current connection (if any) and plans the next one. Late callbacks of the old socket are ignored.
function Protocol:drop(reason)
	if self.phase == "idle" then return end
	local now = self.deps.now()
	local upFor = self.phase == "ready" and now - self.readyAt or nil
	local conn = self.conn
	self.generation = self.generation + 1
	self.phase, self.version, self.conn = "idle", 0, nil
	if conn then conn.close() end
	if upFor and upFor >= self.opts.stableAfter then self.failures = 0 end
	local wait = Protocol.delay(self.failures, self.deps.random(), self.opts.maxBackoff)
	self.failures = self.failures + 1
	self.retryAt = now + wait
	self:log("info", string.format("disconnected: %s. Reconnecting in %.2fs (attempt %d)", self:safe(reason), wait, self.failures))
end

function Protocol:connect()
	self.generation = self.generation + 1
	local mine = self.generation
	local now = self.deps.now()
	self.phase, self.deadline, self.lastIn, self.lastPing = "connecting", now + Protocol.connectTimeout(self.failures, self.opts.connectTimeout, self.opts.maxConnectTimeout), now, now
	local function guarded(fn)
		return function(text) if self.generation == mine then fn(text) end end
	end
	local conn, err = self.deps.open({
		connected = guarded(function()
			self.phase, self.deadline = "identifying", self.deps.now() + self.opts.identifyTimeout
			self:identify()
		end),
		message = guarded(function(text) self:receive(text) end),
		closed = guarded(function(text) self:drop(text or "connection closed") end),
	})
	self.conn = conn
	if not conn then self:drop(err or "could not open a socket") end
end

function Protocol:identify()
	local payload = {}
	for k, v in pairs(self.deps.identify) do payload[k] = v end
	payload.protocolVersions = json.array({ 0, 1 })
	payload.capabilities = self.deps.manifest()
	self:write(json.encode({ type = "identify", payload = payload }))
	self:log("info", "connected, identify sent")
end

-- Call this several times a second.
function Protocol:tick()
	local now = self.deps.now()
	if self.stopped then return end
	if self.phase == "idle" then
		if now >= self.retryAt then self:connect() end
	elseif self.phase ~= "ready" then
		if now >= self.deadline then self:drop(self.phase .. " timed out") end
	elseif now - self.lastIn > self.opts.inboundTimeout then
		self:drop(string.format("nothing received for %ds", now - self.lastIn))
	elseif now - self.lastPing >= self.opts.pingInterval then
		self.lastPing = now
		self:write(PING)
	end
end

local function message(err)
	if type(err) == "table" then return tostring(err.message or json.encode(err)) end
	return tostring(err)
end

function Protocol:receive(text)
	self.lastIn = self.deps.now()
	local msg, why = json.decode(text)
	if type(msg) ~= "table" then return self:log("warn", "unreadable frame (" .. tostring(why) .. "): " .. clip(self:safe(text))) end
	local kind = msg.type
	if kind == "pong" then return end
	self:log("debug", "RECV " .. clip(self:safe(text)))
	local payload = type(msg.payload) == "table" and msg.payload or {}

	if kind == "identifyResponse" then
		-- v0 puts a refusal in payload.error, v1 in a top-level error
		local err = payload.error or msg.error
		if err then
			err = self:safe(message(err))
			local hint = ""
			if err:find("409") then hint = ". Takaro already has a server with this SERVER_NAME: restore its IDENTITY_TOKEN or pick another name"
			elseif err:find("40[013]") or err:lower():find("registration") then hint = ". Check REGISTRATION_TOKEN in data/takaro/config.txt" end
			self:log("error", "Takaro rejected identify: " .. clip(err, 200) .. hint)
			return self:drop("identify rejected")
		end
		self.version = payload.protocolVersion == 1 and 1 or 0
		self.gameServerId = payload.gameServerId
		self.phase, self.readyAt = "ready", self.deps.now()
		self:log("info", "identified as game server " .. tostring(self.gameServerId) .. ", protocol version " .. self.version)
		self:flush()
		if self.deps.identified then self.deps.identified(self) end
	elseif kind == "request" then self:answer(msg.requestId, payload.action, payload.args)
	elseif kind == "ping" then self:write(PONG)
	elseif kind == "eventAck" then
		if payload.streamId == self.streamId and type(payload.upTo) == "number" then
			while self.events[1] and self.events[1].seq <= payload.upTo do table.remove(self.events, 1) end
		end
	elseif kind == "eventError" then self:log("warn", "Takaro rejected an event: " .. clip(self:safe(text)))
	elseif kind == "capabilitiesResponse" then
		if msg.error then self:log("error", "Takaro rejected the capabilities: " .. clip(self:safe(message(msg.error)))) end
	elseif kind == "error" then self:log("warn", "Takaro reported an error: " .. clip(self:safe(text))) end
end

-- Every request gets exactly one answer, on its own requestId and only on the connection that asked.
function Protocol:answer(requestId, action, args)
	local mine, done = self.generation, false
	local function reply(result, err)
		if done or self.generation ~= mine then return end
		done = true
		if not err then return self:send({ type = "response", requestId = requestId, payload = result == nil and json.null or result }) end
		self:log(err.code == "not_found" and "debug" or "warn", tostring(action) .. " failed (" .. err.code .. "): " .. err.message)
		if self.version >= 1 then
			return self:send({ type = "response", requestId = requestId, payload = json.null, error = { code = err.code, message = err.message } })
		end
		self:send({ type = "error", requestId = requestId, payload = { error = err.message } })
	end
	self.deps.request(action, args, reply)
end

function Protocol:transmit(ev)
	local payload = { type = ev.type, data = ev.data }
	if self.version >= 1 then payload.streamId, payload.seq = self.streamId, ev.seq end
	self:send({ type = "gameEvent", payload = payload })
end

-- Makes room in the outbox: the oldest console line goes first, then the oldest event.
function Protocol:trim()
	local logs, oldest = 0, nil
	for i, ev in ipairs(self.events) do
		if ev.type == "log" then logs, oldest = logs + 1, oldest or i end
	end
	if logs <= self.opts.outboxLogs and #self.events <= self.opts.outbox then return end
	table.remove(self.events, oldest or 1)
	self.dropped = self.dropped + 1
end

-- Queues one event. While Takaro is unreachable the newest ones wait, see trim().
function Protocol:event(kind, data)
	self.seq = self.seq + 1
	local ev = { seq = self.seq, type = kind, data = data }
	if self.phase ~= "ready" or self.version >= 1 then
		self.events[#self.events + 1] = ev
		self:trim()
	end
	if self.phase == "ready" then self:transmit(ev) end
end

function Protocol:flush()
	if #self.events == 0 then return end
	self:log("info", "sending " .. #self.events .. " events that Takaro has not confirmed")
	for _, ev in ipairs(self.events) do self:transmit(ev) end
	if self.version < 1 then self.events = {} end
end

-- Replaces the capability manifest of a v1 connection.
function Protocol:updateCapabilities()
	if self.phase ~= "ready" or self.version < 1 then return end
	self:send({ type = "capabilities", requestId = self.deps.uuid(), payload = { capabilities = self.deps.manifest() } })
end

function Protocol:state() return { streamId = self.streamId, seq = self.seq, events = json.array(self.events) } end

function Protocol:stop()
	self.stopped = true
	self.generation = self.generation + 1
	if self.conn then self.conn.close() end
	self.phase, self.conn = "idle", nil
end

return Protocol
