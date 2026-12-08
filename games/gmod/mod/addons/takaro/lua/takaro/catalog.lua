-- Human names and the item and entity catalogues, from the tables GMod's spawn menu uses. Takes those tables as
-- arguments, so it runs in the tests without the game. Plain Lua 5.1.
local json = TakaroInclude("takaro/json.lua")

local Catalog = {}
Catalog.__index = Catalog

-- deps: phrases() -> list of .properties texts, strings() -> Lua language files with L.key = "text" lines,
-- source(class) -> the Lua source of a scripted weapon or nil, weaponList, weaponClasses, entityList, npcList, ammoTypes, customAmmo
function Catalog.new(deps) return setmetatable({ deps = deps }, Catalog) end

function Catalog.parseProperties(text, into)
	for line in (text:gsub("^\239\187\191", "") .. "\n"):gmatch("(.-)\r?\n") do
		local k, v = line:match("^%s*([^#!=%s][^=]-)%s*=%s*(.-)%s*$")
		if k and v ~= "" then into[k:lower()] = into[k:lower()] or v end
	end
	return into
end

function Catalog:phrase(key)
	if not self.table then
		self.table = {}
		for _, text in ipairs(self.deps.phrases()) do Catalog.parseProperties(text, self.table) end
		for _, text in ipairs(self.deps.strings()) do
			for k, v in text:gmatch('\nL%.([%w_]+)%s*=%s*"([^"]+)"') do self.table[k:lower()] = self.table[k:lower()] or v end
		end
	end
	return self.table[key:lower()]
end

-- "weapon_ttt_silenced_pistol" -> "Silenced Pistol", for classes that carry no name on the server.
function Catalog.humanize(class)
	local s = class:gsub("^weapon_", ""):gsub("^item_", ""):gsub("^npc_", ""):gsub("^sent_", ""):gsub("^ent_", ""):gsub("^ttt_", ""):gsub("^zm_", "")
	s = s:gsub("[_%-]+", " "):gsub("(%l)(%u)", "%1 %2"):gsub("^%s+", ""):gsub("%s+$", "")
	s = s:gsub("(%a)([%w']*)", function(a, b) return a:upper() .. b end)
	return s ~= "" and s or class
end

local GENERIC = { ["scripted weapon"] = true, ["scripted entity"] = true }

-- Many scripted weapons set PrintName only on the client. The server has the same file, so it is read there.
function Catalog:sourceName(class)
	self.sources = self.sources or {}
	if self.sources[class] == nil then
		local text = self.deps.source(class)
		self.sources[class] = text and (text:match('SWEP%.PrintName%s*=%s*"([^"]+)"') or text:match("SWEP%.PrintName%s*=%s*'([^']+)'")) or false
	end
	return self.sources[class] or nil
end

-- A PrintName is plain text, a "#phrase" the client translates, or a key of the game mode's own language file.
function Catalog:name(printName, class)
	if type(printName) ~= "string" or printName == "" or GENERIC[printName:lower()] or printName:lower() == class:lower() then
		printName = self:sourceName(class)
	end
	if printName then
		if printName:find("^%l[%l%d]*_[%l%d_]+$") then return self:phrase(printName) or Catalog.humanize(class) end
		if printName:sub(1, 1) ~= "#" then return printName end
		local text = self:phrase(printName:sub(2))
		if text then return text end
	end
	return self:phrase(class) or Catalog.humanize(class)
end

local AMMO = "ammo:"

function Catalog.ammoCode(name) return AMMO .. name end

function Catalog:ammoName(name) return self:phrase(name .. "_ammo") or (Catalog.humanize(name) .. " Ammo") end

-- code -> { code, name, kind = "weapon" | "ammo" | "entity", class, ... }, in a stable order.
function Catalog:items()
	local rows, seen = {}, {}
	local function add(row)
		if seen[row.code] then return end
		seen[row.code] = row
		rows[#rows + 1] = row
	end
	-- "..._base" and other base classes are templates for weapons, not weapons.
	local parents = {}
	for _, w in pairs(self.deps.weaponClasses()) do if w.Base then parents[w.Base] = true end end
	local function template(class) return class:lower():find("base$") ~= nil or (parents[class] and class:lower():find("base") ~= nil) end
	for key, w in pairs(self.deps.weaponList()) do
		local class = w.ClassName or key
		if not template(class) then add({ code = class, name = self:name(w.PrintName, class), kind = "weapon", class = class }) end
	end
	-- Weapons of game modes are often not in the spawn menu.
	for _, w in pairs(self.deps.weaponClasses()) do
		local class = w.ClassName
		if class and not template(class) then add({ code = class, name = self:name(w.PrintName, class), kind = "weapon", class = class }) end
	end
	for key, e in pairs(self.deps.entityList()) do
		add({ code = key, name = self:name(e.PrintName, key), kind = "entity", class = e.ClassName or key, keyValues = e.KeyValues, offset = e.NormalOffset })
	end
	local custom = self.deps.customAmmo()
	for id, name in pairs(self.deps.ammoTypes()) do
		-- The engine also lists ammo no player can use (helicopter guns, strider miniguns); those have no phrase.
		if self:phrase(name .. "_ammo") or custom[name:lower()] then
			add({ code = AMMO .. name, name = self:ammoName(name), kind = "ammo", ammo = name, ammoId = id })
		end
	end
	table.sort(rows, function(a, b) return a.code < b.code end)
	return rows, seen
end

-- The item for a code, or for a display name when nothing has that code.
function Catalog:item(key)
	local rows, byCode = self:items()
	if byCode[key] then return byCode[key] end
	local wanted = key:lower()
	for _, r in ipairs(rows) do if r.code:lower() == wanted then return r end end
	for _, r in ipairs(rows) do if r.name:lower() == wanted then return r end end
	return nil
end

function Catalog:entities()
	local rows = {}
	for key, n in pairs(self.deps.npcList()) do rows[#rows + 1] = { code = key, name = self:name(n.Name, key) } end
	table.sort(rows, function(a, b) return a.code < b.code end)
	return rows
end

-- The display name of a killed NPC: its spawn-menu entry when it has one (several share a class), else its class.
function Catalog:entityName(npcName, class)
	local npcs = self.deps.npcList()
	local n = (npcName and npcs[npcName]) or npcs[class]
	return self:name(n and n.Name, n and (n == npcs[npcName] and npcName or class) or class)
end

function Catalog.wire(rows)
	local out = json.array({})
	for _, r in ipairs(rows) do out[#out + 1] = { code = r.code, name = r.name } end
	return out
end

return Catalog
