-- The world map. A GMod server has no map picture, so the connector draws one: a grid of traces straight down from the
-- sky, coloured by surface material and shaded by slope, in small steps so the server does not notice. One byte a pixel:
-- material * 16 + shade, 0 is outside the map. Plain Lua 5.1 + LuaJIT's bit library; the traces come in as deps.probe.
local bit = bit or require("bit")

local Map = {}
Map.__index = Map

local TILE, SIDE = 256, 1024 -- pixels of a tile, and of the longest side of the picture
local MAX_ZOOM, CACHE = 3, 64
local VERSION = "TKMAP1"

local byte, char, floor, concat = string.byte, string.char, math.floor, table.concat

-- Material groups and their colour in full light.
local GROUPS = {
	{ 128, 128, 128 }, -- 1 anything else
	{ 104, 142, 70 },  -- 2 grass, leaves
	{ 140, 112, 78 },  -- 3 dirt
	{ 214, 194, 140 }, -- 4 sand
	{ 176, 176, 172 }, -- 5 concrete
	{ 136, 148, 160 }, -- 6 metal, grates, vents
	{ 166, 124, 78 },  -- 7 wood
	{ 198, 192, 182 }, -- 8 tile, plaster
	{ 160, 204, 214 }, -- 9 glass
	{ 240, 244, 248 }, -- 10 snow
	{ 62, 112, 164 },  -- 11 water
}
local WATER = 11
-- The MAT_ codes of a trace are the letters of Source's surface properties.
local MATERIAL = { U = 2, D = 3, N = 4, C = 5, M = 6, G = 6, V = 6, W = 7, T = 8, Y = 9, J = 10, S = WATER }

function Map.pixel(mat, nx, ny, nz, height)
	local group = MATERIAL[mat and char(mat) or ""] or 1
	-- Light from the north-west, plus a little more the higher the ground is.
	local light = group == WATER and 0.75 or 0.62 * math.max(0, -0.45 * nx + 0.45 * ny + 0.77 * nz) + 0.34 + 0.18 * height
	return group * 16 + math.max(0, math.min(15, floor(light * 15 + 0.5)))
end

local palette
local function paletteChunks()
	if palette then return palette end
	local rgb = {}
	for i = 0, 255 do
		local c = GROUPS[floor(i / 16)] or { 0, 0, 0 }
		local l = 0.3 + 0.7 * (i % 16) / 15
		rgb[#rgb + 1] = char(floor(c[1] * l), floor(c[2] * l), floor(c[3] * l))
	end
	palette = { concat(rgb), char(0) }
	return palette
end

local function u32(n) return char(floor(n / 16777216) % 256, floor(n / 65536) % 256, floor(n / 256) % 256, n % 256) end

local function adler32(s)
	local a, b = 1, 0
	for i = 1, #s do
		a = a + byte(s, i)
		b = b + a
		if i % 3800 == 0 then a, b = a % 65521, b % 65521 end
	end
	return u32((b % 65521) * 65536 + a % 65521)
end

-- Length/distance codes for a run of one repeated byte, in fixed-Huffman deflate.
local LENGTHS = {}
do
	local code, base = 257, 3
	for extra = 0, 5 do
		for _ = 1, extra == 0 and 8 or 4 do
			for i = 0, 2 ^ extra - 1 do if base + i <= 257 then LENGTHS[base + i] = { code, extra, i } end end
			base, code = base + 2 ^ extra, code + 1
		end
	end
	LENGTHS[258] = { 285, 0, 0 }
end

local function reverse(v, n)
	local r = 0
	for _ = 1, n do r = r * 2 + v % 2 v = floor(v / 2) end
	return r
end

local CODES = {} -- symbol -> { bits, count }
for s = 0, 287 do
	if s < 144 then CODES[s] = { reverse(48 + s, 8), 8 }
	elseif s < 256 then CODES[s] = { reverse(400 + s - 144, 9), 9 }
	elseif s < 280 then CODES[s] = { reverse(s - 256, 7), 7 }
	else CODES[s] = { reverse(192 + s - 280, 8), 8 } end
end

-- zlib stream. Runs of equal bytes collapse, which is most of a map tile; anything else stays a literal.
function Map.deflate(s)
	local out, n, acc, bits = { "\120\1" }, 1, 3, 3 -- final block, fixed codes
	local function put(v, count)
		acc = acc + bit.lshift(v, bits)
		bits = bits + count
		while bits >= 8 do
			n = n + 1
			out[n] = char(bit.band(acc, 255))
			acc, bits = bit.rshift(acc, 8), bits - 8
		end
	end
	local i, len = 1, #s
	while i <= len do
		local c = byte(s, i)
		put(CODES[c][1], CODES[c][2])
		local j = i + 1
		while j <= len and byte(s, j) == c do j = j + 1 end
		local run = j - i - 1
		while run >= 3 do
			local take = math.min(run, 258)
			if run - take > 0 and run - take < 3 then take = take - 3 end
			local l = LENGTHS[take]
			put(CODES[l[1]][1], CODES[l[1]][2])
			if l[2] > 0 then put(l[3], l[2]) end
			put(0, 5) -- distance 1
			run = run - take
		end
		for _ = 1, run do put(CODES[c][1], CODES[c][2]) end
		i = j
	end
	put(CODES[256][1], CODES[256][2])
	if bits > 0 then n = n + 1 out[n] = char(bit.band(acc, 255)) end
	out[n + 1] = adler32(s)
	return concat(out)
end

-- rows: strings of one byte a pixel.
function Map.png(rows, width, crc)
	local function chunk(kind, data) return u32(#data) .. kind .. data .. u32(crc(kind .. data)) end
	local colours = paletteChunks()
	return "\137PNG\r\n\26\n" .. chunk("IHDR", u32(width) .. u32(#rows) .. "\8\3\0\0\0") .. chunk("PLTE", colours[1])
		.. chunk("tRNS", colours[2]) .. chunk("IDAT", Map.deflate("\0" .. concat(rows, "\0"))) .. chunk("IEND", "")
end

-- deps: log, map, bounds() -> { minX, maxX, minY, maxY, minZ, maxZ } or nil, probe(x, y) -> mat, nx, ny, nz, z (nil: nothing
-- there), now(), crc(bytes), load() -> saved text or nil, save(text), fingerprint (changes with the map file)
function Map.new(deps) return setmetatable({ deps = deps, rows = {}, state = "waiting", tiles = {}, order = {} }, Map) end

function Map:status()
	if self.state == "scanning" then return "drawing " .. floor(100 * #self.rows / self.height) .. "%" end
	return self.state
end

function Map:begin()
	local b = self.deps.bounds()
	if not b or b.maxX - b.minX < 64 or b.maxY - b.minY < 64 then
		self.state = "none"
		return
	end
	self.bounds, self.side = b, math.max(b.maxX - b.minX, b.maxY - b.minY)
	self.scale = self.side / SIDE -- world units a pixel
	self.width = math.max(1, math.ceil((b.maxX - b.minX) / self.scale))
	self.height = math.max(1, math.ceil((b.maxY - b.minY) / self.scale))
	local saved = self.deps.load()
	local head = VERSION .. "|" .. self.deps.fingerprint .. "|" .. self.width .. "x" .. self.height .. "\n"
	self.head = head
	if saved and saved:sub(1, #head) == head and (#saved - #head) % self.width == 0 then
		for y = 0, math.min(self.height, (#saved - #head) / self.width) - 1 do self.rows[y + 1] = saved:sub(#head + y * self.width + 1, #head + (y + 1) * self.width) end
		if #self.rows == self.height then return self:finish() end
	end
	self.state, self.row = "scanning", {}
end

-- Also called when the Lua state ends while the picture is half done; the next visit to this map goes on from there.
function Map:save() if self.head then self.deps.save(self.head .. concat(self.rows)) end end

function Map:finish()
	self.state = "ready"
	return true
end

-- Does at most budget seconds of work. True once, when the map has become available.
function Map:step(budget)
	if self.state == "ready" or self.state == "none" then return false end
	if self.state == "waiting" then return self:begin() or false end
	local b, row, stop = self.bounds, self.row, self.deps.now() + (budget or 0.002)
	local y = b.maxY - (#self.rows + 0.5) * self.scale
	local tall = math.max(1, b.maxZ - b.minZ)
	repeat
		for _ = 1, 16 do
			local mat, nx, ny, nz, z = self.deps.probe(b.minX + (#row + 0.5) * self.scale, y)
			row[#row + 1] = char(mat and Map.pixel(mat, nx, ny, nz, math.max(0, math.min(1, (z - b.minZ) / tall))) or 0)
			if #row == self.width then break end
		end
		if #row == self.width then
			self.rows[#self.rows + 1] = concat(row)
			row = {}
			self.row = row
			if #self.rows == self.height then
				self:save()
				return self:finish()
			end
			y = b.maxY - (#self.rows + 0.5) * self.scale
		end
	until self.deps.now() >= stop
	return false
end

-- The `map` capability: one dimension, the map the server is on, as a square anchored at its north-west corner.
function Map:capability()
	if self.state ~= "ready" then return nil end
	local b = self.bounds
	return { name = "map", parameters = { dimensions = { {
		id = self.deps.map, name = self.deps.map,
		axes = { horizontal = { field = "x", direction = "right" }, vertical = { field = "y", direction = "up" } },
		bounds = { horizontal = { min = b.minX, max = b.minX + self.side }, vertical = { min = b.maxY - self.side, max = b.maxY } },
		source = { type = "tiled", tileSize = TILE, minZoom = 0, maxZoom = MAX_ZOOM },
	} } } }
end

function Map:cached(zoom, tx, ty) return self.tiles[zoom .. "/" .. tx .. "/" .. ty] ~= nil end

-- The PNG of a tile, or nil and why.
function Map:tile(zoom, tx, ty)
	if self.state ~= "ready" then return nil, "the map is not ready: " .. self:status() end
	local n = 2 ^ zoom
	if zoom ~= floor(zoom) or zoom < 0 or zoom > MAX_ZOOM or tx < 0 or ty < 0 or tx >= n or ty >= n or tx ~= floor(tx) or ty ~= floor(ty) then
		return nil, "there is no tile " .. zoom .. "/" .. tx .. "/" .. ty
	end
	local key = zoom .. "/" .. tx .. "/" .. ty
	if self.tiles[key] then return self.tiles[key] end
	local span = SIDE / n -- picture pixels a tile covers
	local px = span / TILE
	local rows, blank, any = {}, ("\0"):rep(TILE), false
	for j = 0, TILE - 1 do
		local src = self.rows[floor(ty * span + (j + 0.5) * px) + 1]
		if src then
			local out = {}
			for i = 0, TILE - 1 do out[i + 1] = char(byte(src, floor(tx * span + (i + 0.5) * px) + 1) or 0) end
			rows[j + 1] = concat(out)
			any = any or rows[j + 1] ~= blank
		else rows[j + 1] = blank end
	end
	if not any then return nil, "tile " .. key .. " lies outside the map" end
	local png = Map.png(rows, TILE, self.deps.crc)
	self.tiles[key] = png
	self.order[#self.order + 1] = key
	if #self.order > CACHE then self.tiles[table.remove(self.order, 1)] = nil end
	return png
end

return Map
