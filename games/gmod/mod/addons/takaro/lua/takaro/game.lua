-- The only file that talks to Garry's Mod: hooks in, engine calls out. The rest of the connector sees plain records:
-- { gameId, name, ip, ping, position = { x, y, z } }, and the host functions below.
local Catalog = TakaroInclude("takaro/catalog.lua")

util.AddNetworkString("takaro_chat")

local Game = {}

local function round(n) return math.Round(n, 2) end
local function vec(v) return { x = round(v.x), y = round(v.y), z = round(v.z) } end

-- deps: config, log(level, text). Returns the host; host.catalog is the item and entity catalogue.
function Game.new(deps)
	local host, config, log = {}, deps.config, deps.log

	host.log = log
	host.now = SysTime
	host.unix = os.time
	host.map = game.GetMap
	host.base64 = function(bytes) return util.Base64Encode(bytes, true) end
	function host.serverName() return config.serverName or GetHostName() end

	-- Runs slow jobs one at a time, ten a second, so they never share a tick.
	local jobs = {}
	function host.later(job)
		jobs[#jobs + 1] = job
		if #jobs > 1 then return end
		timer.Create("TakaroLater", 0.1, 0, function()
			local ok, why = pcall(jobs[1])
			if not ok then log("error", tostring(why)) end
			table.remove(jobs, 1)
			if not jobs[1] then timer.Remove("TakaroLater") end
		end)
	end

	---------------------------------------------------------------- players

	-- SteamID64 of a player Steam has confirmed. Until then the id is only what the client claims.
	local function idOf(ply)
		if not IsValid(ply) then return nil end
		if ply:IsBot() then return config.includeBots and ("BOT_" .. ply:Nick():gsub("[^%w_%-]", "_")) or nil end
		if not ply:IsFullyAuthenticated() then return nil end
		local id = ply:SteamID64()
		return id and id:match("^7656119%d+$") and id ~= "76561197960265728" and id or nil
	end

	local joined = {} -- player -> id, from player-connected until player-disconnected

	local function record(ply)
		local id = joined[ply] or idOf(ply)
		if not id then return nil end
		local ip = ply:IPAddress():match("^(%d+%.%d+%.%d+%.%d+)")
		return { gameId = id, name = ply:Nick(), ip = ip, ping = not ply:IsBot() and ply:Ping() or nil, position = vec(ply:GetPos()), map = game.GetMap() }
	end

	function host.players()
		local out = {}
		for _, ply in ipairs(player.GetAll()) do
			if joined[ply] then out[#out + 1] = record(ply) end
		end
		return out
	end

	local function entity(id)
		for _, ply in ipairs(player.GetAll()) do
			if (joined[ply] or idOf(ply)) == id then return ply end
		end
	end

	function host.find(id)
		local ply = entity(id)
		return ply and record(ply) or nil
	end

	---------------------------------------------------------------- items

	local catalog = Catalog.new({
		phrases = function()
			local out = {}
			for _, f in ipairs((file.Find("resource/localization/en/*.properties", "GAME"))) do
				out[#out + 1] = file.Read("resource/localization/en/" .. f, "GAME") or ""
			end
			return out
		end,
		strings = function() return { file.Read("gamemodes/" .. engine.ActiveGamemode() .. "/gamemode/lang/english.lua", "GAME") } end,
		source = function(class)
			for _, f in ipairs({ ".lua", "/cl_init.lua", "/shared.lua" }) do
				local text = file.Read("weapons/" .. class .. f, "LUA")
				if text and text:find("PrintName", 1, true) then return text end
			end
		end,
		weaponList = function() return list.Get("Weapon") end,
		weaponClasses = weapons.GetList,
		entityList = function() return list.Get("SpawnableEntities") end,
		npcList = function() return list.Get("NPC") end,
		ammoTypes = game.GetAmmoTypes,
		customAmmo = function()
			local out = {}
			for _, a in pairs(game.BuildAmmoTypes()) do if a.name then out[a.name:lower()] = true end end
			return out
		end,
	})
	host.catalog = catalog

	local function weaponName(w) return catalog:name(w.PrintName, w:GetClass()) end

	-- Weapons the player carries and the ammo outside their magazines.
	function host.inventory(id)
		local ply, out = entity(id), {}
		if not ply then return out end
		for _, w in ipairs(ply:GetWeapons()) do out[#out + 1] = { code = w:GetClass(), name = weaponName(w), amount = 1 } end
		for ammo, amount in pairs(ply:GetAmmo()) do
			local name = game.GetAmmoName(ammo)
			if name and amount > 0 then out[#out + 1] = { code = Catalog.ammoCode(name), name = catalog:ammoName(name), amount = amount } end
		end
		table.sort(out, function(a, b) return a.code < b.code end)
		return out
	end

	local function spawnEntity(ply, item)
		local eye = ply:EyePos()
		local tr = util.TraceLine({ start = eye, endpos = eye + Angle(0, ply:EyeAngles().y, 0):Forward() * 64, filter = ply })
		tr = util.TraceLine({ start = tr.HitPos + tr.HitNormal * 8, endpos = tr.HitPos - Vector(0, 0, 4096), filter = ply })
		local stored = scripted_ents.GetStored(item.class)
		local spawn = stored and scripted_ents.Get(item.class).SpawnFunction
		if spawn then
			ClassName = item.class -- SpawnFunctions read this global
			local ok, ent = pcall(spawn, scripted_ents.Get(item.class), ply, tr, item.class)
			ClassName = nil
			return ok and IsValid(ent)
		end
		local ent = ents.Create(item.class)
		if not IsValid(ent) then return false end
		for k, v in pairs(item.keyValues or {}) do ent:SetKeyValue(k, tostring(v)) end
		ent:SetPos(tr.HitPos + tr.HitNormal * math.max(item.offset or 16, 4))
		ent:Spawn()
		ent:Activate()
		return IsValid(ent)
	end

	function host.give(id, item, amount)
		local ply = entity(id)
		if not ply then return false, "player " .. id .. " is not online" end
		if not ply:Alive() then return false, ply:Nick() .. " is dead" end
		if item.kind == "weapon" then
			if ply:HasWeapon(item.class) then return false, ply:Nick() .. " already has " .. item.name end
			ply:Give(item.class)
			if ply:HasWeapon(item.class) then return true end
			return false, "the game mode did not let " .. ply:Nick() .. " pick up " .. item.name
		end
		if item.kind == "ammo" then
			local limit = cvars.Number("gmod_maxammo", 0) -- above 0 it replaces the limit of every ammo type
			local room = (limit > 0 and limit or game.GetAmmoMax(item.ammoId)) - ply:GetAmmoCount(item.ammoId)
			if amount > room then return false, ply:Nick() .. " has room for only " .. math.max(room, 0) .. " more " .. item.name end
			local before = ply:GetAmmoCount(item.ammoId)
			ply:GiveAmmo(amount, item.ammoId, false)
			if ply:GetAmmoCount(item.ammoId) < before + amount then
				ply:SetAmmo(before, item.ammoId) -- all or nothing: Takaro may deliver a failed order again
				return false, "the game mode did not let " .. ply:Nick() .. " have " .. amount .. " " .. item.name
			end
			return true
		end
		for i = 1, amount do
			if not spawnEntity(ply, item) then return false, "could not create " .. item.name .. " (" .. (i - 1) .. " of " .. amount .. " placed)" end
		end
		return true
	end

	---------------------------------------------------------------- world

	function host.teleport(id, x, y, z)
		local ply = entity(id)
		if not ply then return false, "player " .. id .. " is not online" end
		if not ply:Alive() then return false, ply:Nick() .. " is dead" end
		local pos = Vector(x, y, z)
		if not util.IsInWorld(pos) then return false, "that position is outside the map" end
		if ply:InVehicle() then ply:ExitVehicle() end
		ply:SetPos(pos)
		ply:SetLocalVelocity(vector_origin)
		return true
	end

	-- What host.newMap needs to draw the map: the playable box of the world and one look straight down.
	local MASK = bit.bor(MASK_SOLID_BRUSHONLY, MASK_WATER)
	local from, to, hit = Vector(), Vector(), {}
	local query = { start = from, endpos = to, mask = MASK, output = hit }

	function host.mapSource()
		local world = game.GetWorld():GetSaveTable()
		local lo, hi = world.m_WorldMins, world.m_WorldMaxs
		if not isvector(lo) or not isvector(hi) then return function() end, function() end end
		local function probe(x, y)
			from:SetUnpacked(x, y, hi.z + 64)
			to:SetUnpacked(x, y, lo.z - 64)
			for _ = 1, 6 do -- through the sky brushes to the first real surface
				util.TraceLine(query)
				if hit.AllSolid or not hit.Hit then return nil end
				if hit.StartSolid then from:SetUnpacked(x, y, from.z + (to.z - from.z) * hit.FractionLeftSolid - 1)
				elseif hit.HitSky then from:SetUnpacked(x, y, hit.HitPos.z - 1)
				else return bit.band(util.PointContents(hit.HitPos - hit.HitNormal), CONTENTS_WATER) ~= 0 and MAT_SLOSH or hit.MatType,
					hit.HitNormal.x, hit.HitNormal.y, hit.HitNormal.z, hit.HitPos.z end
				if from.z <= to.z then return nil end
			end
		end
		return function() return { minX = lo.x, maxX = hi.x, minY = lo.y, maxY = hi.y, minZ = lo.z, maxZ = hi.z } end, probe
	end

	local SPOTS = {
		info_player_start = "Spawn", info_player_deathmatch = "Spawn", info_player_coop = "Spawn", gmod_player_start = "Spawn",
		info_player_combine = "Combine Spawn", info_player_rebel = "Rebel Spawn",
		info_player_terrorist = "Terrorist Spawn", info_player_counterterrorist = "Counter-Terrorist Spawn",
		info_player_teamspawn = "Team Spawn", info_player_axis = "Axis Spawn", info_player_allies = "Allies Spawn",
		func_bomb_target = "Bomb Site", info_bomb_target = "Bomb Site", func_hostage_rescue = "Hostage Rescue", func_buyzone = "Buy Zone",
	}
	local NEAR = 768 * 768
	local locations

	-- Spawns and goals of the map (points close together are one place) and the place names of its navigation mesh.
	function host.locations()
		if locations then return locations end
		local found, counts = {}, {}
		for _, ent in ipairs(ents.GetAll()) do
			local name = SPOTS[ent:GetClass()]
			if name then
				local pos, known = ent:WorldSpaceCenter(), false
				for _, f in ipairs(found) do
					if f.kind == name and f.pos:DistToSqr(pos) < NEAR then known = true break end
				end
				if not known then found[#found + 1] = { kind = name, pos = ent:IsSolid() and pos or ent:GetPos() } end
			end
		end
		local places = {}
		for _, area in ipairs(navmesh.GetAllNavAreas()) do
			local place = area:GetPlace()
			if place and place ~= "" and not places[place] then places[place] = area:GetCenter() end
		end
		for place, pos in SortedPairs(places) do found[#found + 1] = { kind = Catalog.humanize(place), pos = pos } end
		locations = {}
		for _, f in ipairs(found) do
			counts[f.kind] = (counts[f.kind] or 0) + 1
			local name = counts[f.kind] > 1 and (f.kind .. " " .. counts[f.kind]) or f.kind
			local p = vec(f.pos)
			locations[#locations + 1] = { code = name:lower():gsub("[^%w]+", "_"), name = name, x = p.x, y = p.y, z = p.z }
		end
		return locations
	end

	---------------------------------------------------------------- chat and moderation

	function host.say(sender, text, id)
		net.Start("takaro_chat")
		net.WriteColor(Color(unpack(config.chatColor)), false)
		net.WriteString(sender)
		net.WriteString(text)
		if id then net.Send(entity(id)) else net.Broadcast() end
		if not id then MsgN("[Takaro] " .. sender .. ": " .. text) end
	end

	function host.kick(id, reason)
		local ply = entity(id)
		if ply then ply:Kick(reason) end
	end

	-- Permanent bans made with the engine's own banid and writeid.
	function host.engineBans()
		local out = {}
		for steamId in (file.Read("cfg/banned_user.cfg", "GAME") or ""):gmatch("banid%s+0%s+(STEAM_%d:%d:%d+)") do
			out[#out + 1] = util.SteamIDTo64(steamId)
		end
		return out
	end

	function host.engineUnban(id)
		for _, banned in ipairs(host.engineBans()) do
			if banned == id then
				RunConsoleCommand("removeid", util.SteamIDFrom64(id))
				RunConsoleCommand("writeid")
			end
		end
	end

	function host.shutdown()
		timer.Simple(1, function() -- the answer leaves first
			log("info", "shutting down on request of Takaro")
			for _, ply in ipairs(player.GetAll()) do ply:Kick("The server is shutting down") end
			-- Time for the disconnect events. _restart ends the process; Lua may not run quit, and engine.CloseServer does not stop it.
			timer.Simple(2, function() RunConsoleCommand("_restart") end)
		end)
	end

	---------------------------------------------------------------- console

	-- A command runs on the next tick. Two marks around it tell its output apart from everything else on the console.
	local queue, running, nextMark = {}, nil, 0
	local ENDS_LUA = { changelevel = true, changelevel2 = true, map = true, quit = true, exit = true, restart = true, _restart = true }

	local function pump()
		if running or not queue[1] then return end
		running = table.remove(queue, 1)
		nextMark = nextMark + 1
		running.mark, running.out, running.open, running.till = tostring(nextMark), {}, true, SysTime() + 7
		game.ConsoleCommand("takaro_mark " .. running.mark .. " begin\n")
		game.ConsoleCommand(running.line .. "\n") -- a command Lua may not run is refused right here
		game.ConsoleCommand("takaro_mark " .. running.mark .. " end\n")
		if #running.out == 0 then running.open = false end
	end

	local function finish()
		local done = running
		running = nil
		done.reply((table.concat(done.out):gsub("%s+$", "")))
		pump()
	end

	concommand.Add("takaro_mark", function(ply, _, args)
		if IsValid(ply) or not running or args[1] ~= running.mark then return end
		if args[2] == "begin" then running.open = true else finish() end
	end, nil, "Internal to the Takaro connector", FCVAR_UNREGISTERED)

	function host.console(line, verb, reply)
		if ENDS_LUA[verb] then
			local map = line:match('^%S+%s+"?([^%s"]+)')
			if verb:find("^changelevel") or verb == "map" then
				if not map or not file.Exists("maps/" .. map .. ".bsp", "GAME") then return reply(nil, "there is no map '" .. (map or "") .. "'") end
			end
			timer.Simple(0.5, function() game.ConsoleCommand(line .. "\n") end)
			return reply("running '" .. line .. "'")
		end
		queue[#queue + 1] = { line = line, reply = reply }
		pump()
	end

	---------------------------------------------------------------- hooks

	-- A vehicle or a map trigger is not the killer: its driver is, or nobody.
	local function killer(ent)
		if not IsValid(ent) then return nil end
		if ent:IsVehicle() then ent = ent:GetDriver() end
		return IsValid(ent) and ent:IsPlayer() and ent or nil
	end

	local function weaponOf(attacker, inflictor)
		if not IsValid(inflictor) or inflictor == attacker then inflictor = attacker:GetActiveWeapon() end
		return IsValid(inflictor) and weaponName(inflictor) or "Fists"
	end

	-- Admin mods replace the hook library; with theirs the connector listens before any hook can swallow a chat line.
	local EARLY = PRE_HOOK or HOOK_MONITOR_HIGH

	function host.listen(events, bans, banText, saveBans)
		local waiting = {}

		local function banned(id)
			local ban, expired = bans:active(id, os.time())
			if expired then saveBans() end
			return ban and banText(ban)
		end

		hook.Add("PlayerInitialSpawn", "Takaro", function(ply) waiting[ply] = SysTime() end)

		hook.Add("CheckPassword", "Takaro", function(id)
			local why = banned(id)
			if why then return false, why end
		end, PRE_HOOK_RETURN or HOOK_HIGH) -- not EARLY: those admin mods ignore what an early listener returns

		hook.Add("PlayerDisconnected", "Takaro", function(ply)
			waiting[ply] = nil
			local p = joined[ply] and record(ply)
			joined[ply] = nil
			if p then events:disconnected(p) end
		end)

		hook.Add("PlayerSay", "Takaro", function(ply, text, team)
			local p = IsValid(ply) and record(ply)
			if p then events:chat(p, text, team) end
		end, EARLY)

		hook.Add("PlayerDeath", "Takaro", function(victim, _, attacker)
			local v, by = record(victim), killer(attacker)
			if v then events:death(v, by and record(by)) end
		end)

		hook.Add("OnNPCKilled", "Takaro", function(npc, attacker, inflictor)
			local by = killer(attacker)
			local p = by and record(by)
			if p then events:killed(p, catalog:entityName(npc.NPCName, npc:GetClass()), weaponOf(by, inflictor)) end
		end)

		-- Raised by the enginespew module for every piece of console output.
		hook.Add("EngineSpew", "Takaro", function(_, text)
			if running and running.open then running.out[#running.out + 1] = text end
			events:console(text)
		end)

		function host.tick()
			for ply, since in pairs(waiting) do
				if not IsValid(ply) then waiting[ply] = nil
				else
					local p = record(ply)
					if p then
						waiting[ply] = nil
						local why = banned(p.gameId)
						if why then ply:Kick(why)
						else
							joined[ply] = p.gameId
							events:connected(p)
						end
					elseif ply:IsBot() then waiting[ply] = nil
					elseif since and SysTime() - since > 30 then
						waiting[ply] = false
						log("warn", ply:Nick() .. " has no confirmed Steam id, so Takaro does not see this player (is sv_lan 1?)")
					end
				end
			end
			if running and SysTime() > running.till then finish() end
		end
	end

	return host
end

return Game
