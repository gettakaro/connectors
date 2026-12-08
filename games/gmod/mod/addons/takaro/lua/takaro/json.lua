-- JSON for the Takaro wire. util.TableToJSON cannot write null, cannot tell [] from {} and turns strings such as
-- "[1 2 3]" into vectors on the way back, so the connector carries its own codec. Plain Lua 5.1, no GMod calls.
local json = {}

json.null = setmetatable({}, { __tostring = function() return "null" end })
local arrayMeta = { __jsonarray = true }

-- Marks a table as a JSON array, so an empty one is written as [] and not {}.
function json.array(t) return setmetatable(t or {}, arrayMeta) end

local byte, char, find, format, sub = string.byte, string.char, string.find, string.format, string.sub
local concat, floor, huge = table.concat, math.floor, math.huge

local REPLACEMENT = "\239\191\189" -- U+FFFD

-- Length of the valid UTF-8 sequence at i, or nil.
local function sequence(s, i)
	local a = byte(s, i)
	if a < 0x80 then return 1 end
	local b, c, d = byte(s, i + 1, i + 3)
	local function cont(x) return x and x >= 0x80 and x <= 0xBF end
	if a >= 0xC2 and a <= 0xDF then return cont(b) and 2 or nil end
	if a >= 0xE0 and a <= 0xEF then
		if not (cont(b) and cont(c)) or (a == 0xE0 and b < 0xA0) or (a == 0xED and b > 0x9F) then return nil end
		return 3
	end
	if a >= 0xF0 and a <= 0xF4 then
		if not (cont(b) and cont(c) and cont(d)) or (a == 0xF0 and b < 0x90) or (a == 0xF4 and b > 0x8F) then return nil end
		return 4
	end
	return nil
end

-- Player names and console text can hold cut-off UTF-8; one bad byte would make Takaro drop the whole frame.
function json.utf8(s)
	if not find(s, "[\128-\255]") then return s end
	local out, n, i = {}, 0, 1
	while i <= #s do
		local len = sequence(s, i)
		n = n + 1
		if len then out[n] = sub(s, i, i + len - 1) i = i + len else out[n] = REPLACEMENT i = i + 1 end
	end
	return concat(out)
end

local escapes = { ['"'] = '\\"', ["\\"] = "\\\\", ["\b"] = "\\b", ["\f"] = "\\f", ["\n"] = "\\n", ["\r"] = "\\r", ["\t"] = "\\t" }
local function escape(c) return escapes[c] or format("\\u%04x", byte(c)) end
local function quote(s) return '"' .. json.utf8(s):gsub('[%z\1-\31"\\\127]', escape) .. '"' end

local write
local function writeNumber(v)
	if v ~= v or v == huge or v == -huge then return "null" end
	if v == floor(v) and v > -1e15 and v < 1e15 then return format("%.0f", v) end -- %d stops at 32 bits on the 32-bit server
	return format("%.14g", v)
end

function write(v, out)
	local t = type(v)
	if t == "string" then out[#out + 1] = quote(v)
	elseif t == "number" then out[#out + 1] = writeNumber(v)
	elseif t == "boolean" then out[#out + 1] = v and "true" or "false"
	elseif v == nil or v == json.null then out[#out + 1] = "null"
	elseif t == "table" then
		if getmetatable(v) == arrayMeta or v[1] ~= nil then
			out[#out + 1] = "["
			for i = 1, #v do
				if i > 1 then out[#out + 1] = "," end
				write(v[i], out)
			end
			out[#out + 1] = "]"
		else
			local keys = {}
			for k in pairs(v) do keys[#keys + 1] = tostring(k) end
			table.sort(keys)
			out[#out + 1] = "{"
			for i, k in ipairs(keys) do
				if i > 1 then out[#out + 1] = "," end
				out[#out + 1] = quote(k) .. ":"
				write(v[k], out)
			end
			out[#out + 1] = "}"
		end
	else error("cannot encode a " .. t) end
end

function json.encode(v)
	local out = {}
	write(v, out)
	return concat(out)
end

local function utf8char(cp)
	if cp < 0x80 then return char(cp) end
	if cp < 0x800 then return char(0xC0 + floor(cp / 0x40), 0x80 + cp % 0x40) end
	if cp < 0x10000 then return char(0xE0 + floor(cp / 0x1000), 0x80 + floor(cp / 0x40) % 0x40, 0x80 + cp % 0x40) end
	return char(0xF0 + floor(cp / 0x40000), 0x80 + floor(cp / 0x1000) % 0x40, 0x80 + floor(cp / 0x40) % 0x40, 0x80 + cp % 0x40)
end

local unescapes = { ['"'] = '"', ["\\"] = "\\", ["/"] = "/", b = "\b", f = "\f", n = "\n", r = "\r", t = "\t" }
local MAX_DEPTH = 64

local function skip(s, i) return find(s, "[^ \t\r\n]", i) or #s + 1 end

local function readString(s, i) -- i is at the opening quote
	local out, n, pos = {}, 0, i + 1
	while true do
		local at = find(s, '["\\]', pos)
		if not at then error("unterminated string") end
		if at > pos then n = n + 1 out[n] = sub(s, pos, at - 1) end
		if byte(s, at) == 34 then return concat(out), at + 1 end
		local e = sub(s, at + 1, at + 1)
		n = n + 1
		if e == "u" then
			local hex = s:match("^%x%x%x%x", at + 2)
			if not hex then error("bad \\u escape") end
			local cp = tonumber(hex, 16)
			pos = at + 6
			if cp >= 0xD800 and cp <= 0xDBFF then
				local low = s:match("^\\u([dD][c-fC-F]%x%x)", pos)
				if low then
					cp = 0x10000 + (cp - 0xD800) * 0x400 + (tonumber(low, 16) - 0xDC00)
					pos = pos + 6
				else cp = 0xFFFD end
			elseif cp >= 0xDC00 and cp <= 0xDFFF then cp = 0xFFFD end
			out[n] = utf8char(cp)
		else
			out[n] = unescapes[e] or error("bad escape")
			pos = at + 2
		end
	end
end

local function read(s, i, depth)
	if depth > MAX_DEPTH then error("nested too deep") end
	i = skip(s, i)
	local c = sub(s, i, i)
	if c == '"' then return readString(s, i) end
	if c == "{" then
		local t = {}
		i = skip(s, i + 1)
		if sub(s, i, i) == "}" then return t, i + 1 end
		while true do
			if sub(s, i, i) ~= '"' then error("expected a key at " .. i) end
			local k, v
			k, i = readString(s, i)
			i = skip(s, i)
			if sub(s, i, i) ~= ":" then error("expected ':' at " .. i) end
			v, i = read(s, i + 1, depth + 1)
			-- Takaro modules send explicit null for optional fields: in an object null means "not there".
			if v ~= json.null then t[k] = v end
			i = skip(s, i)
			local d = sub(s, i, i)
			if d == "}" then return t, i + 1 end
			if d ~= "," then error("expected ',' or '}' at " .. i) end
			i = skip(s, i + 1)
		end
	end
	if c == "[" then
		local t = json.array({})
		i = skip(s, i + 1)
		if sub(s, i, i) == "]" then return t, i + 1 end
		while true do
			local v
			v, i = read(s, i, depth + 1)
			t[#t + 1] = v
			i = skip(s, i)
			local d = sub(s, i, i)
			if d == "]" then return t, i + 1 end
			if d ~= "," then error("expected ',' or ']' at " .. i) end
			i = i + 1
		end
	end
	if sub(s, i, i + 3) == "true" then return true, i + 4 end
	if sub(s, i, i + 4) == "false" then return false, i + 5 end
	if sub(s, i, i + 3) == "null" then return json.null, i + 4 end
	local num = s:match("^-?%d+%.?%d*[eE]?[+-]?%d*", i)
	local v = num and tonumber(num)
	if not v then error("unexpected character at " .. i) end
	return v, i + #num
end

-- The decoded value, or nil and why. A top-level null decodes to json.null.
function json.decode(s)
	if type(s) ~= "string" then return nil, "not a string" end
	local ok, v, i = pcall(read, s, 1, 0)
	if not ok then return nil, v end
	if skip(s, i) <= #s then return nil, "trailing characters" end
	return v
end

return json
