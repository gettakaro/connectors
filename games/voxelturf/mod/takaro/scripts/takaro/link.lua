-- The link to the Takaro relay over the game's external API (see scripts/server/external_api.lua in the game).
--
-- The relay sends UDP datagrams to the game port; the engine checks the secret and calls onExternalMessage. The
-- engine answers only to the address of the first sender after a start, and cuts datagrams of about 8 kB, so every
-- message is split into numbered parts that the other side acknowledges. Lost parts are sent again.
--
--   H <relayEpoch> [new]                  relay hello, every second; the game answers H <gameEpoch> <relayEpoch>.
--                                         "new": the relay now works for another Takaro game server
--   D <epoch> <id> <part> <total> <text>  one part of message <id> of the sender's <epoch>
--   A <epoch> <id> <part>                 the receiver has part <part> of message <id>
--
-- A whole message is "<command>|<payload>". Plain Lua 5.1 and the turf API only.
TakaroLink = {}
local L = TakaroLink

L.CHUNK = 1000          -- bytes of text per part, well under the engine's limit
L.RESEND = 0.5          -- seconds before a part that was not acknowledged goes again
L.QUIET = 15            -- seconds without a hello: the relay is gone, keep the queue and stop sending
L.MAX_QUEUE = 500       -- messages waiting for the relay
L.SEND_BUDGET = 60      -- datagrams per poll

L.queue = {}            -- { id, kind, parts = {text...}, acked = {bool...}, sentAt = {time...} }
L.inbox = {}            -- key "<epoch>:<id>" -> { total, have, parts }
L.done = {}             -- key "<epoch>:<id>" -> true, for messages already delivered
L.doneOrder = {}
L.nextId = 0
L.handle = nil
L.heardAt = -1e9
L.relayEpoch = nil
L.dropped = 0
L.onMessage = nil       -- function (command, payload), set by main.lua
L.onRelay = nil         -- function (isNewRelay), called on the first hello of a relay

local function now() return turf.omp_get_wtime() end

-- The game epoch tells the relay that the game restarted, so it does not mix up message ids.
L.epoch = tostring(math.floor(turf.Timestamp.getTimestamp():toNumber())) .. tostring(math.floor((now() * 1000) % 100000))

-- 127.0.0.1 -> the number the engine reports as externalUser.host (network byte order read as little endian).
function L.hostNumber(dotted)
	local a, b, c, d = string.match(dotted or "", "^(%d+)%.(%d+)%.(%d+)%.(%d+)$")
	if not a then return nil end
	return tonumber(a) + tonumber(b) * 256 + tonumber(c) * 65536 + tonumber(d) * 16777216
end

function L.connected()
	return L.handle ~= nil and now() - L.heardAt < L.QUIET
end

local function raw(text)
	if not L.handle then return end
	turf.NetworkHandler.getInstance():sendExternalMessage(L.handle, text)
end

-- Pieces of at most max bytes that never cut a UTF-8 character: the relay reads every part as text.
function L.split(text, max)
	local parts, i, n = {}, 1, #text
	if n == 0 then return { "" } end
	while i <= n do
		local j = math.min(n, i + max - 1)
		if j < n then
			-- Back off while the byte after the cut continues a character (10xxxxxx).
			while j > i do
				local b = string.byte(text, j + 1)
				if b < 128 or b >= 192 then break end
				j = j - 1
			end
		end
		parts[#parts + 1] = string.sub(text, i, j)
		i = j + 1
	end
	return parts
end

-- Queues a message. Kinds "tick" and "log" may be dropped first; a newer "tick" replaces an older one.
function L.send(command, payload, kind)
	kind = kind or "event"
	local text = command .. "|" .. (payload or "")
	if kind == "tick" then
		for i = #L.queue, 1, -1 do
			if L.queue[i].kind == "tick" then table.remove(L.queue, i) end
		end
	end
	if #L.queue >= L.MAX_QUEUE then
		local victim = 1
		for i = 1, #L.queue do
			if L.queue[i].kind == "log" or L.queue[i].kind == "tick" then victim = i break end
		end
		table.remove(L.queue, victim)
		L.dropped = L.dropped + 1
	end
	L.nextId = L.nextId + 1
	local m = { id = L.nextId, kind = kind, parts = L.split(text, L.CHUNK), acked = {}, sentAt = {} }
	for i = 1, #m.parts do
		m.acked[i] = false
		m.sentAt[i] = -1e9
	end
	L.queue[#L.queue + 1] = m
	L.flush()
end

-- Sends the parts that are due. Called from send() and from the main loop.
function L.flush()
	if not L.connected() then return end
	local t, budget = now(), L.SEND_BUDGET
	for _, m in ipairs(L.queue) do
		local total = #m.parts
		for i = 1, total do
			if not m.acked[i] and t - m.sentAt[i] >= L.RESEND then
				if budget <= 0 then return end
				budget = budget - 1
				m.sentAt[i] = t
				raw("D " .. L.epoch .. " " .. m.id .. " " .. i .. " " .. total .. " " .. m.parts[i])
			end
		end
	end
end

local function ack(epoch, id, part)
	for qi, m in ipairs(L.queue) do
		if m.id == id then
			m.acked[part] = true
			for i = 1, #m.parts do
				if not m.acked[i] then return end
			end
			table.remove(L.queue, qi)
			return
		end
	end
end

local function remember(key)
	L.done[key] = true
	L.doneOrder[#L.doneOrder + 1] = key
	if #L.doneOrder > 1000 then
		L.done[table.remove(L.doneOrder, 1)] = nil
	end
end

local function data(epoch, id, part, total, text)
	raw("A " .. epoch .. " " .. id .. " " .. part)
	local key = epoch .. ":" .. id
	if L.done[key] then return end
	local box = L.inbox[key]
	if not box then
		box = { total = total, have = 0, parts = {}, at = now() }
		L.inbox[key] = box
	end
	if box.parts[part] == nil then
		box.parts[part] = text
		box.have = box.have + 1
	end
	if box.have < box.total then return end
	L.inbox[key] = nil
	remember(key)
	local whole = table.concat(box.parts, "", 1, box.total)
	local bar = string.find(whole, "|", 1, true)
	if L.onMessage then
		if bar then L.onMessage(string.sub(whole, 1, bar - 1), string.sub(whole, bar + 1))
		else L.onMessage(whole, "") end
	end
end

-- One datagram from the relay (already checked against the secret by the engine).
function L.receive(handle, msg)
	local want = L.hostNumber(TAKARO_RELAY_HOST or "127.0.0.1")
	if want and handle.host ~= want then return end
	local kind = string.sub(msg, 1, 1)
	if kind == "H" then
		local relayEpoch, flag = string.match(msg, "^H (%S+) ?(%S*)")
		local isNew = relayEpoch ~= L.relayEpoch
		L.handle = handle
		L.heardAt = now()
		L.relayEpoch = relayEpoch
		raw("H " .. L.epoch .. " " .. tostring(relayEpoch))
		if isNew then
			-- A relay for another Takaro game server: what was queued for the earlier one must not reach it.
			if flag == "new" then
				L.dropped = L.dropped + #L.queue
				L.queue = {}
			end
			-- A restarted relay has lost every part in flight: send all of them again.
			L.inbox = {}
			for _, m in ipairs(L.queue) do
				for i = 1, #m.parts do m.sentAt[i] = -1e9 end
			end
			if L.onRelay then L.onRelay() end
		end
		L.flush()
	elseif kind == "D" then
		local epoch, id, part, total, rest = string.match(msg, "^D (%S+) (%d+) (%d+) (%d+) (.*)$")
		if not epoch then return end
		id, part, total = tonumber(id), tonumber(part), tonumber(total)
		if part < 1 or part > total or total > 4096 then return end
		L.heardAt = now()
		data(epoch, id, part, total, rest)
	elseif kind == "A" then
		local epoch, id, part = string.match(msg, "^A (%S+) (%d+) (%d+)$")
		if epoch == L.epoch then ack(epoch, tonumber(id), tonumber(part)) end
	end
end

-- Drops half-received messages that never completed.
function L.sweep()
	local t = now()
	for key, box in pairs(L.inbox) do
		if t - box.at > 60 then L.inbox[key] = nil end
	end
end
