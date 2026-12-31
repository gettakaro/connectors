-- Bellwright game adapter against a fake UE4SS world: MistOasisPlayerStates with controllers and characters,
-- Blueprint item and creature classes, bag and gear containers, the messenger component and the admin port.
local t = require("lib.t")
local json = require("takaro.json")
local game = require("takaro.game")
local config = require("takaro.config")

local MOD = "D:/bellwright-server/Bellwright/Binaries/Win64/ue4ss/Mods/TakaroBellwright"
local STEAM, STEAM2 = "76561198000000001", "76561198000000002"
local EOS = "0123456789abcdef0123456789abcdef"

local nextAddr = 0x1000
local function obj(fields)
  fields = fields or {}
  nextAddr = nextAddr + 8
  local addr = nextAddr
  fields.IsValid = fields.IsValid or function() return true end
  fields.GetAddress = fields.GetAddress or function() return addr end
  fields.IsA = fields.IsA or function(_, cls)
    local c = fields.class_
    while c do
      if c == cls then return true end
      c = c.super_
    end
    return false
  end
  return fields
end
local function text(s) return { ToString = function() return s end } end
local function ref(v) return { get = function() return v end } end
local function tarray(list)
  return setmetatable({}, {
    __len = function() return #list end,
    __index = { ForEach = function(_, fn) for i, v in ipairs(list) do fn(i, ref(v)) end end },
  })
end

-- A fake world. opts.players = { { account, name, pos, bag = { {code, n}, ... }, gear = {...}, spawned = true } }
local function world(opts)
  opts = opts or {}
  local w = { calls = {}, hooks = {}, clock = 1000, us = 0, files = opts.files or {}, logs = {} }
  w.loaded = opts.loaded ~= false

  local function class(full, super, cdo)
    local c = obj({ super_ = super })
    c.cdo = obj(cdo or {})
    c.cdo.class_ = c
    c.cdo.GetClass = function() return c end
    c.GetFullName = function() return full end
    c.GetCDO = function() return c.cdo end
    return c
  end
  w.itemBase = class("Class /Script/Mist.MistItemTemplate", nil)
  w.charBase = class("Class /Script/Mist.MistCharacter", nil)
  w.playerClass = class("Class /Script/Mist.MistPlayer", w.charBase)
  w.techBase = class("Class /Script/Mist.MistTechTreeEntry", nil)
  local function item_class(code, name, dir)
    local cdo = { Name = name and text(name) or nil, Description = text("A " .. (name or "thing") .. ".\r\nUseful.") }
    return class("BlueprintGeneratedClass /Game/Mist/Data/" .. (dir or "Items") .. "/" .. code .. "." .. code .. "_C",
      w.itemBase, cdo)
  end
  w.classes = {
    item_class("ShortSword", "Short Sword"),
    item_class("Wood", "Wood"),
    item_class("WoodBundle", "Wood"),
    item_class("Unnamed", nil),
    item_class("LinenShirt", "Linen Shirt"),
    item_class("Torch", "Torch"),
    class("BlueprintGeneratedClass /Game/Mist/Characters/Creatures/Wolf/Wolf2Animal.Wolf2Animal_C", w.charBase, { Name = text("Wolf") }),
    class("BlueprintGeneratedClass /Game/Mist/Characters/Creatures/BaseAnimal.BaseAnimal_C", w.charBase, { Name = text("") }),
    class("BlueprintGeneratedClass /Game/UI/WBP_Menu.WBP_Menu_C", nil, {}),
  }
  w.classByCode, w.classByPath = {}, {}
  for _, c in ipairs(w.classes) do
    w.classByCode[game.class_code(c.GetFullName())] = c
    w.classByPath[game.class_path(c.GetFullName())] = c
  end
  -- a tech-tree class with an item's name: never an item
  w.techSword = class("BlueprintGeneratedClass /Game/Mist/Data/TechTree/ShortSword.ShortSword_C", w.techBase, {})

  w.gm = obj({})
  w.gs = obj({})
  w.statesFromArray = 0
  w.gs.PlayerArray = setmetatable({}, {
    __len = function() return #w.states end,
    __index = { ForEach = function(_, fn)
      w.statesFromArray = w.statesFromArray + 1
      for i, st in ipairs(w.states) do fn(i, ref(st)) end
    end },
  })

  w.players, w.byAccount, w.states = {}, {}, {}
  local function slots(list)
    local out = {}
    for _, it in ipairs(list) do
      local cls = w.classByCode[it[1]]
      out[#out + 1] = { Count = it[2], Item = { Template = cls and cls.cdo or obj({ IsValid = function() return false end }) } }
    end
    for _ = 1, 3 do out[#out + 1] = { Count = 0, Item = { Template = obj({ IsValid = function() return false end }) } } end
    return out
  end
  function w.add_player(p)
    p.bag = p.bag or {}
    p.gear = p.gear or {}
    p.pos = p.pos or { x = 100, y = 200, z = 300 }
    p.state = p.state or 0
    local bag = obj({})
    setmetatable(bag, { __index = function(_, k) if k == "Slots" then return tarray(slots(p.bag)) end end })
    local gear = obj({})
    setmetatable(gear, { __index = function(_, k) if k == "Slots" then return tarray(slots(p.gear)) end end })
    local equipment = obj({
      EquipmentContainer = gear,
      GetItemForSlot = function(_, slot)
        local code = p.worn and p.worn[slot]
        local cls = code and w.classByCode[code]
        return { Template = cls and cls.cdo or obj({ IsValid = function() return false end }) }
      end,
      GetItemInHand = function(_, hand)
        local cls = hand == 0 and p.weapon and w.classByCode[p.weapon]
        return { Template = cls and cls.cdo or obj({ IsValid = function() return false end }) }
      end,
    })
    local pawn
    pawn = obj({
      class_ = w.playerClass,
      InventoryContainerComponent = bag,
      EquipmentComponent = equipment,
      K2_GetActorLocation = function() return { X = p.pos.x, Y = p.pos.y, Z = p.pos.z } end,
      K2_TeleportTo = function(_, loc)
        w.calls[#w.calls + 1] = { "teleport", loc.X, loc.Y, loc.Z }
        if w.teleportRefused then return false end
        p.serverPos = { x = loc.X, y = loc.Y, z = loc.Z }
        return true
      end,
      -- the client moves the character back unless told about the teleport
      ClientTeleport = function(_, loc)
        w.calls[#w.calls + 1] = { "client-teleport", loc.X, loc.Y, loc.Z }
        p.pos = p.serverPos
      end,
      AddItemOfClass = function(_, cls, n, container)
        w.calls[#w.calls + 1] = { "add", cls, n, container == bag }
        if w.bagFull then return false end
        local add = w.giveCap and math.min(n, w.giveCap) or n
        p.bag[#p.bag + 1] = { game.class_code(cls.GetFullName()), add }
        return true
      end,
      GetController = function() return p.pc end,
    })
    setmetatable(pawn, { __index = function(_, k)
      if k == "State" then return p.state end
      if k == "LastHitInfo" then return p.lastHit or { DamageSource = {} } end
    end })
    p.pawn = pawn
    p.messenger = obj({
      ClientAddTextChatMessage = function(_, ch, sender, msg)
        w.calls[#w.calls + 1] = { "chat", p.account, ch, sender.Name, msg }
      end,
    })
    p.pc = obj({
      MessengerComponent = p.messenger,
      ServerKickPlayer = function(self, ps)
        w.calls[#w.calls + 1] = { "kick", ps }
        if not w.kickIgnored then
          for _, q in ipairs(w.players) do if q.ps == ps and q.pc == self then w.remove(q) end end
        end
      end,
    })
    p.messenger.GetOwner = function() return p.pc end
    p.ps = obj({
      SavedNetworkAddress = text(p.account),
      bOnline = true,
      GetPlayerName = function() return text(p.name) end,
      GetPingInMilliseconds = function() return 33.4 end,
      GetOwner = function() return p.pc end,
    })
    setmetatable(p.ps, { __index = function(_, k) if k == "PawnPrivate" then return p.spawned ~= false and pawn or nil end end })
    p.pc.PlayerState = p.ps
    w.players[#w.players + 1] = p
    w.byAccount[p.account] = p
    w.states[#w.states + 1] = p.ps
    return p
  end
  function w.remove(p)
    -- the PlayerState stays, marked offline
    p.ps.bOnline = false
    w.byAccount[p.account] = nil
  end
  for _, p in ipairs(opts.players or {}) do w.add_player(p) end

  local stateFn = obj({
    GetAddress = function() return 0x7700 end,
    ForEachProperty = function(_, fn)
      for _, p in ipairs({ { "PrevState", 0 }, { "NewState", 1 } }) do
        fn(obj({ GetFName = function() return { ToString = function() return text(p[1]) end } end,
          GetOffset_Internal = function() return p[2] end }))
      end
    end,
  })
  w.statics = {
    ["/Script/Mist.MistItemTemplate"] = w.itemBase, ["/Script/Mist.MistCharacter"] = w.charBase,
    ["/Script/Mist.MistPlayer"] = w.playerClass,
    ["/Script/Mist.MistCharacter:ReceiveStateChanged"] = stateFn,
    ["/Script/EngineSettings.Default__GeneralProjectSettings"] = obj({ ProjectVersion = text(opts.projectVersion or "0.9.1.2") }),
  }
  for path, c in pairs(w.classByPath) do w.statics[path] = c end
  w.adminAnswers = {}
  w.env = {
    now_ms = function() return w.clock end,
    now_us = function() return w.us end,
    StaticFindObject = function(path) return w.statics[path] end,
    watch_event = function(addr, path, offA, offB, tag, fOff, fVal)
      if w.noWatch then return nil, "watch refused" end
      w.watches = w.watches or {}
      w.watches[tag] = { addr = addr, path = path, offA = offA, offB = offB, filterOff = fOff, filterValue = fVal }
      return true
    end,
    take_events = function()
      local out = table.concat(w.watchLines or {})
      w.watchLines = {}
      return out, 0
    end,
    FindFirstOf = function(name)
      if not w.loaded then return nil end
      if name == "GameModeBase" then return w.gm end
      if name == "GameStateBase" then return w.gs end
    end,
    FindAllOf = function(name)
      if not w.loaded then return nil end
      if name == "MistOasisPlayerState" then
        w.fullScans = (w.fullScans or 0) + 1
        local out = {}
        for i, s in ipairs(w.states) do out[i] = s end
        return out
      end
    end,
    FindObjects = function(n, base, shortName, flags, banned, exact)
      if not w.loaded then return nil end
      t.eq(n, 0)
      t.eq(shortName, nil)
      t.eq(flags, 0x10, "class default objects")
      t.eq(banned, 0)
      t.eq(exact, false)
      w.searches = (w.searches or 0) + 1
      local out = { base.cdo }
      for _, c in ipairs(w.classes) do if c.super_ == base then out[#out + 1] = c.cdo end end
      return out
    end,
    -- the admin port: w.adminAnswers[cmd] = answer line (nil = still pending), w.adminOff = port not configured
    admin_start = function(cmd)
      if w.adminOff then return nil, "the server's admin port is off" end
      w.calls[#w.calls + 1] = { "admin", cmd }
      w.adminNext = (w.adminNext or 0) + 1
      w.adminJobs = w.adminJobs or {}
      w.adminJobs[w.adminNext] = cmd
      return w.adminNext
    end,
    admin_result = function(id)
      local cmd = w.adminJobs[id]
      local a = w.adminAnswers[cmd]
      if a == nil then return "pending" end
      if type(a) == "table" then return a[1], a[2] end
      return "done", a
    end,
    RegisterHook = function(path, fn)
      if w.failHook == path then error("no such function") end
      w.hooks[path] = fn
    end,
  }
  local log = {}
  for _, lvl in ipairs({ "info", "warn", "error", "debug" }) do
    log[lvl] = function(_, fmt, ...) w.logs[#w.logs + 1] = lvl .. ": " .. string.format(fmt, ...) end
  end
  w.log = log
  w.fs = { read = function(p) return w.files[p] end, write = function(p, s) w.files[p] = s return true end }
  return w
end

local function events()
  local e = { list = {} }
  for _, name in ipairs({ "player_connected", "player_disconnected", "chat_message", "player_death", "entity_killed" }) do
    e[name] = function(_, data) e.list[#e.list + 1] = { name, data } end
  end
  function e.of(name)
    local out = {}
    for _, x in ipairs(e.list) do if x[1] == name then out[#out + 1] = x[2] end end
    return out
  end
  return e
end

local function adapter(w, opts)
  opts = opts or {}
  local g = game.new(w.env, w.log, { mod_dir = MOD, fs = w.fs, config = opts.config or config.build(config.parse("SERVER_CHAT_NAME=Takaro\n")) })
  local ev = events()
  local res = g:start_events(ev)
  return g, ev, res
end

local function tick(w, g, ms)
  w.clock = w.clock + (ms or 1000)
  g:tick(w.clock)
end

local function ready(opts)
  local w = world(opts)
  local g, ev = adapter(w)
  for _ = 1, 15 do tick(w, g) end
  t.ok(g:catalogs_done(), "catalogue built")
  return w, g, ev
end

local function last(w, kind)
  for i = #w.calls, 1, -1 do if w.calls[i][1] == kind then return w.calls[i] end end
end

local function count(w, kind)
  local n = 0
  for _, c in ipairs(w.calls) do if c[1] == kind then n = n + 1 end end
  return n
end

-- ------------------------------------------------------------------ players

t.test("accounts: a SteamID64 is a Steam player, a 32-hex id an EOS player, anything else is not tracked", function()
  local p = game.player_of_account(STEAM, "Bob", 40)
  t.eq(p.gameId, STEAM)
  t.eq(p.steamId, STEAM)
  t.eq(p.platformId, "steam:" .. STEAM)
  t.eq(p.ping, 40)
  local e = game.player_of_account(EOS:upper(), "Eve")
  t.eq(e.gameId, EOS)
  t.eq(e.epicOnlineServicesId, EOS)
  t.eq(game.player_of_account("Bob"), nil)
  local w = world({ players = { { account = "weird", name = "X" } } })
  local g = adapter(w)
  t.deep(g:list_players().value, {})
end)

t.test("getPlayers: SteamID64 from SavedNetworkAddress, name and rounded ping; from the PlayerArray", function()
  local w, g = ready({ players = { { account = STEAM, name = "limon" } } })
  local list = g:list_players().value
  t.eq(#list, 1)
  t.eq(list[1].gameId, STEAM)
  t.eq(list[1].name, "limon")
  t.eq(list[1].steamId, STEAM)
  t.eq(list[1].ping, 33)
  t.ok(w.statesFromArray > 0)
  t.eq(w.fullScans, nil, "no full object search")
end)

t.test("join: announced once the character exists, one connect; leave (bOnline false): one disconnect", function()
  local w = world()
  local g, ev = adapter(w)
  tick(w, g)
  local p = w.add_player({ account = STEAM, name = "Bob", spawned = false })
  tick(w, g)
  t.eq(#ev.of("player_connected"), 0, "not before the character exists")
  p.spawned = true
  tick(w, g)
  tick(w, g)
  t.eq(#ev.of("player_connected"), 1)
  t.eq(ev.of("player_connected")[1].gameId, STEAM)
  w.remove(p)
  tick(w, g)
  tick(w, g)
  t.eq(#ev.of("player_disconnected"), 1)
  t.deep(g:list_players().value, {})
end)

t.test("a player still loading after 30 s is announced; players online at start are not replayed", function()
  local w = world({ players = { { account = STEAM, name = "Old" } } })
  local g, ev = adapter(w)
  tick(w, g)
  t.eq(#ev.of("player_connected"), 0, "online at start")
  t.eq(#g:list_players().value, 1)
  w.add_player({ account = STEAM2, name = "Slow", spawned = false })
  tick(w, g)
  tick(w, g, 31000)
  t.eq(#ev.of("player_connected"), 1)
end)

t.test("testReachability: world not loaded / fine", function()
  local w = world({ loaded = false })
  local g = adapter(w)
  t.eq(g:reachability().value.connectable, false)
  w.loaded = true
  t.eq(g:reachability().value.connectable, true)
end)

-- ------------------------------------------------------------------ location / teleport / messages

t.test("location from the character; teleport through K2_TeleportTo + ClientTeleport; offline answers the last position", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob", pos = { x = 1, y = 2, z = 3 } } } })
  t.deep(g:get_player_location({ gameId = STEAM }).value, { x = 1, y = 2, z = 3 })
  t.ok(g:teleport_player({ gameId = STEAM, x = 10, y = 20, z = 30 }).ok)
  t.deep(last(w, "teleport"), { "teleport", 10, 20, 30 })
  t.deep(last(w, "client-teleport"), { "client-teleport", 10, 20, 30 }, "the client is told, or it moves back")
  t.deep(g:get_player_location({ gameId = STEAM }).value, { x = 10, y = 20, z = 30 })
  w.teleportRefused = true
  t.eq(g:teleport_player({ gameId = STEAM, x = 1, y = 1, z = 1 }).ok, false)
  w.remove(w.players[1])
  tick(w, g)
  t.deep(g:get_player_location({ gameId = STEAM }).value, { x = 10, y = 20, z = 30 })
  t.eq(g:teleport_player({ gameId = STEAM, x = 1, y = 1, z = 1 }).ok, false)
end)

t.test("teleport refuses a player without a character (loading or dead)", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  w.players[1].spawned = false
  local r = g:teleport_player({ gameId = STEAM, x = 1, y = 2, z = 3 })
  t.eq(r.ok, false)
  t.ok(r.reason:find("no character"))
end)

t.test("sendMessage: every online player's chat, or one player's only, with the sender name", function()
  local w, g = ready({ players = { { account = STEAM, name = "A" }, { account = STEAM2, name = "B" } } })
  t.ok(g:send_message({ message = "hi all", senderName = "Server" }).ok)
  t.eq(count(w, "chat"), 2)
  t.deep(last(w, "chat")[3], 0)
  t.eq(last(w, "chat")[4], "Server")
  t.eq(last(w, "chat")[5], "hi all")
  w.calls = {}
  t.ok(g:send_message({ message = "just you", senderName = "Bot", recipientGameId = STEAM2 }).ok)
  t.eq(count(w, "chat"), 1)
  t.eq(last(w, "chat")[2], STEAM2)
  t.eq(g:send_message({ message = "x", recipientGameId = "76561198000000099" }).ok, false)
end)

-- ------------------------------------------------------------------ catalogues

t.test("item catalogue: human names, one-line descriptions, unnamed items out, duplicate names labelled", function()
  local _, g = ready()
  local items = g:list_items().value
  local byCode = {}
  for _, it in ipairs(items) do byCode[it.code] = it end
  t.eq(byCode.ShortSword.name, "Short Sword")
  t.eq(byCode.ShortSword.description, "A Short Sword. Useful.")
  t.eq(byCode.Wood.name, "Wood")
  t.eq(byCode.WoodBundle.name, "Wood [WoodBundle]")
  t.eq(byCode.Unnamed, nil)
  t.eq(#items, 5)
end)

t.test("entity catalogue: named creature classes only; one object search per catalogue", function()
  local w, g = ready()
  local ents = g:list_entities().value
  t.eq(#ents, 1)
  t.deep(ents[1], { code = "Wolf2Animal", name = "Wolf", type = "friendly" })
  t.eq(w.searches, 2)
end)

t.test("the catalogue waits until the creature Blueprints are loaded", function()
  local w = world()
  local saved = w.classes
  local only = {}
  for _, c in ipairs(saved) do if c.super_ ~= w.charBase then only[#only + 1] = c end end
  w.classes = only
  local g = adapter(w)
  for _ = 1, 14 do tick(w, g) end
  t.eq(g.catalog, nil, "not started")
  t.ok(table.concat(w.logs, "\n"):find("creature classes are not loaded yet"))
  w.classes = saved
  for _ = 1, 40 do tick(w, g) end
  t.ok(g:catalogs_done())
  t.eq(#g:list_entities().value, 1)
end)

t.test("a catalogue that found no creatures re-reads the creature classes later", function()
  local w = world()
  local g = adapter(w)
  local saved = w.classes
  -- the creature classes lose their names after the search (replaced while the map loads)
  local wolf = w.classByCode.Wolf2Animal
  local realName = wolf.cdo.Name
  wolf.cdo.Name = nil
  for _ = 1, 15 do tick(w, g) end
  t.ok(g:catalogs_done())
  t.eq(#g:list_entities().value, 0)
  wolf.cdo.Name = realName
  tick(w, g, 31000)
  t.eq(#g:list_entities().value, 1)
  t.eq(#g:list_items().value, 5, "items kept")
  t.ok(saved)
end)

t.test("catalogues wait for a steady game thread, answer 'still being built' until done and keep to the budget", function()
  local w = world()
  local g = adapter(w)
  t.eq(g:list_items().ok, false)
  for _ = 1, 8 do tick(w, g) end
  tick(w, g, 30000) -- the map-load stall restarts the wait
  for _ = 1, 9 do tick(w, g) end
  t.eq(g.catalog, nil, "not read during the stall's aftermath")
  w.env.now_us = function() w.us = w.us + 4000 return w.us end
  tick(w, g)
  tick(w, g)
  t.eq(g:catalogs_done(), false, "one class per tick when each read takes the whole budget")
  for _ = 1, 20 do tick(w, g) end
  t.ok(g:catalogs_done())
end)

-- ------------------------------------------------------------------ inventory / give

t.test("inventory: bag, equipment container and equipment slots, the same item merged, catalogue names", function()
  local _, g = ready({ players = { { account = STEAM, name = "Bob", bag = { { "Wood", 5 }, { "Wood", 3 }, { "ShortSword", 1 } },
    gear = { { "LinenShirt", 1 } }, worn = { [0] = "ShortSword", [1] = "Torch", [5] = "LinenShirt", [19] = "Wood" } } } })
  local inv = g:get_player_inventory({ gameId = STEAM }).value
  t.deep(inv, {
    { code = "Wood", name = "Wood", amount = 9 },
    { code = "ShortSword", name = "Short Sword", amount = 2 },
    { code = "LinenShirt", name = "Linen Shirt", amount = 2 },
    { code = "Torch", name = "Torch", amount = 1 },
  })
  t.eq(g:get_player_inventory({ gameId = STEAM2 }).ok, false)
end)

t.test("giveItem: AddItemOfClass with the checked item class into the bag, by code or name; checked in the bag", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  local r = g:give_item({ gameId = STEAM, item = "ShortSword", amount = 2 })
  t.ok(r.ok, r.reason)
  t.eq(r.value, "gave 2 x Short Sword")
  local c = last(w, "add")
  t.eq(c[2], w.classByCode.ShortSword)
  t.eq(c[3], 2)
  t.eq(c[4], true, "into the bag")
  t.ok(g:give_item({ gameId = STEAM, item = "linen shirt", amount = 1 }).ok)
  t.eq(g:give_item({ gameId = STEAM, item = "Nope", amount = 1 }).reason:sub(1, 9), "not_found")
  t.eq(g:give_item({ gameId = STEAM, item = "Wood", amount = 10000 }).reason:sub(1, 12), "invalid_args")
  w.giveCap = 1
  local short = g:give_item({ gameId = STEAM, item = "Wood", amount = 5 })
  t.eq(short.ok, false, "a short delivery is an error")
  t.eq(short.reason, "game_error: bag full: gave 1 of 5 x Wood, 4 not delivered")
  w.bagFull = true
  t.eq(g:give_item({ gameId = STEAM, item = "Wood", amount = 1 }).ok, false)
end)

t.test("giveItem never hands the game a class that is not an item (the tech-tree class of the same name)", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  w.statics[w.classByCode.ShortSword and game.class_path(w.classByCode.ShortSword.GetFullName())] = w.techSword
  g.statics = {}
  local r = g:give_item({ gameId = STEAM, item = "ShortSword", amount = 1 })
  t.eq(r.ok, false)
  t.ok(r.reason:find("not an item class"))
  t.eq(count(w, "add"), 0)
end)

t.test("giveItem refuses a dead player", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  w.players[1].state = 4
  t.eq(g:give_item({ gameId = STEAM, item = "Wood", amount = 1 }).ok, false)
  t.eq(count(w, "add"), 0)
end)

-- ------------------------------------------------------------------ moderation

t.test("kick: the reason in chat first, then ServerKickPlayer; answered once the player is gone", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  local res
  t.eq(g:kick_player({ gameId = STEAM, reason = "spam" }, function(r) res = r end), nil)
  t.ok(last(w, "chat")[5]:find("spam"))
  t.eq(count(w, "kick"), 0, "not before the notice delay")
  tick(w, g, 2000)
  t.eq(count(w, "kick"), 1)
  tick(w, g)
  t.deep(res, { ok = true })
  t.deep(g:list_bans().value, {})
end)

t.test("a kick that leaves the player connected is reported as a failure", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  w.kickIgnored = true
  local res
  g:kick_player({ gameId = STEAM }, function(r) res = r end)
  for _ = 1, 12 do tick(w, g) end
  t.eq(res.ok, false)
  t.ok(res.reason:find("still connected"))
end)

t.test("ban: stored with reason and expiry, the online player kicked, kicked again on rejoin; unban clears it", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  local res
  g:ban_player({ gameId = STEAM, reason = "cheating", expiresAt = "3021-01-01T00:00:00.000Z" }, function(r) res = r end)
  tick(w, g, 2000)
  tick(w, g)
  t.deep(res, { ok = true })
  local bans = g:list_bans().value
  t.eq(#bans, 1)
  t.eq(bans[1].player.gameId, STEAM)
  t.eq(bans[1].player.name, "Bob")
  t.eq(bans[1].reason, "cheating")
  t.ok(w.files[MOD .. "/takaro-bans.json"]:find(STEAM))
  -- rejoin
  w.players[1].ps.bOnline = true
  w.byAccount[STEAM] = w.players[1]
  w.calls = {}
  tick(w, g)
  tick(w, g, 2000)
  t.eq(count(w, "kick"), 1, "kicked on rejoin")
  t.ok(g:unban_player({ gameId = STEAM }).ok)
  t.deep(g:list_bans().value, {})
end)

t.test("ban and unban an offline player by SteamID64; bans survive a restart", function()
  local w = world()
  local g = adapter(w)
  t.deep(g:ban_player({ gameId = STEAM2, reason = "x" }, function() end), { ok = true })
  local g2 = game.new(w.env, w.log, { mod_dir = MOD, fs = w.fs })
  t.eq(#g2:list_bans().value, 1)
  t.ok(g2:unban_player({ gameId = STEAM2 }).ok)
  t.deep(g2:list_bans().value, {})
  t.eq(g:ban_player({ gameId = "nobody" }, function() end).ok, false)
end)

t.test("a banned player who joins is kicked without a player-connected or player-disconnected event", function()
  local w = world()
  local g, ev = adapter(w)
  tick(w, g)
  g:ban_player({ gameId = STEAM2, reason = "griefing" }, function() end)
  local p = w.add_player({ account = STEAM2, name = "Eve" })
  tick(w, g)
  tick(w, g, 2000)
  tick(w, g)
  t.eq(count(w, "kick"), 1, "kicked on join")
  w.remove(p)
  tick(w, g)
  tick(w, g)
  t.eq(#ev.of("player_connected"), 0)
  t.eq(#ev.of("player_disconnected"), 0)
  t.deep(g:list_players().value, {})
end)

t.test("expired bans are dropped", function()
  local w, g = ready()
  g:ban_player({ gameId = STEAM2, expiresAt = "2020-01-01T00:00:00Z" }, function() end)
  tick(w, g, 11000)
  t.deep(g:list_bans().value, {})
  t.eq(game.iso_to_epoch("1970-01-02T00:00:00Z"), 86400)
end)

t.test("a ban that already ended is a success with nothing applied (no kick, no record)", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  t.deep(g:ban_player({ gameId = STEAM, expiresAt = "2020-01-01T00:00:00.000Z" }, function() end), { ok = true })
  tick(w, g, 2000)
  t.eq(count(w, "kick"), 0)
  t.deep(g:list_bans().value, {})
end)

t.test("date helpers: year 3021 without os.time/os.date, offsets, impossible dates", function()
  t.eq(game.epoch_to_iso(game.parse_expiry("3021-01-01T00:00:00.000Z")), "3021-01-01T00:00:00.000Z")
  t.eq(game.epoch_to_iso(0), "1970-01-01T00:00:00.000Z")
  t.eq(game.parse_expiry("2027-01-01T00:00:00-01:30"), game.parse_expiry("2027-01-01T01:30:00Z"))
  t.eq(game.parse_expiry("2027-01-01"), game.parse_expiry("2027-01-01T00:00:00Z"))
  t.eq(game.epoch_to_iso(game.parse_expiry("2028-02-29T23:59:59Z")), "2028-02-29T23:59:59.000Z")
  for _, bad in ipairs({ "2027-02-29", "2026-99-99", "2027-01-01T24:00:00Z", "2027-01-01T10", "2027-01-01T10:00:00+5" }) do
    t.eq(game.parse_expiry(bad), nil, bad)
  end
end)

t.test("an unreadable ban file is copied aside, never overwritten; ban/unban/listBans answer errors", function()
  local good = '[{"gameId":"' .. STEAM2 .. '","account":"' .. STEAM2 .. '","reason":"x"}]'
  local w = world({ files = { [MOD .. "/takaro-bans.json"] = good:sub(1, 30) } })
  local g = adapter(w)
  t.eq(g:list_bans().ok, false)
  t.ok(g:list_bans().reason:find("^game_error"))
  t.eq(g:ban_player({ gameId = STEAM, reason = "r" }, function() end).ok, false)
  t.eq(g:unban_player({ gameId = STEAM2 }).ok, false)
  g:maintain_bans(os.time())
  t.eq(w.files[MOD .. "/takaro-bans.json"], good:sub(1, 30), "left as it was")
  local copies = 0
  for path, text in pairs(w.files) do
    if path:find("takaro%-bans%.json%.unreadable%-") then copies = copies + 1; t.eq(text, good:sub(1, 30)) end
  end
  t.eq(copies, 1)
  -- a file that cannot be opened (not missing) is not an empty list either
  local w2 = world()
  w2.fs.read = function(p) if p:find("takaro%-bans") then return nil, "Permission denied", 13 end end
  t.eq(adapter(w2):list_bans().ok, false)
  -- a missing file is simply no bans
  t.deep(adapter(world()):list_bans(), { ok = true, value = {} })
end)

t.test("a ban or unban that cannot be saved answers an error and changes nothing", function()
  local w = world()
  local g = adapter(w)
  t.deep(g:ban_player({ gameId = STEAM2, reason = "kept" }, function() end), { ok = true })
  local before = w.files[MOD .. "/takaro-bans.json"]
  w.fs.write = function() return false end
  local r = g:ban_player({ gameId = STEAM, reason = "r", expiresAt = "3021-01-01T00:00:00.000Z" }, function() end)
  t.eq(r.ok, false)
  t.ok(r.reason:find("could not be saved"))
  t.eq(#g:list_bans().value, 1)
  t.eq(g:unban_player({ gameId = STEAM2 }).ok, false)
  t.eq(#g:list_bans().value, 1, "unban rolled back")
  t.eq(w.files[MOD .. "/takaro-bans.json"], before)
end)

-- ------------------------------------------------------------------ console / admin port / shutdown

t.test("console verbs: say/broadcast, players, save and status on the admin port; anything else is refused", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  t.eq(g:execute_command({ command = "say hello" }).value, "sent: hello")
  t.eq(last(w, "chat")[4], "Takaro")
  t.eq(g:execute_command({ command = "players" }).value, "Bob (steam:" .. STEAM .. ")")
  t.eq(g:execute_command({ command = "kill all" }).ok, false)
  local res
  t.eq(g:execute_command({ command = "save" }, function(r) res = r end), nil)
  t.deep(last(w, "admin"), { "admin", "saveworld" })
  w.adminAnswers.saveworld = '{"id":1,"ok":true,"result":{"saved":true}}'
  tick(w, g)
  t.deep(res, { ok = true, value = "world saved" })
  g:execute_command({ command = "status" }, function(r) res = r end)
  w.adminAnswers.status = '{"id":1,"ok":true,"result":{"players":1}}'
  tick(w, g)
  t.eq(res.value, '{"players":1}')
end)

t.test("save: a refused or unanswered admin command is a failure; no admin port is refused at once", function()
  local w, g = ready()
  local res
  g:execute_command({ command = "save" }, function(r) res = r end)
  w.adminAnswers.saveworld = { "failed", "the admin port refused the login (MIST_ADMIN_SECRET)" }
  tick(w, g)
  t.eq(res.ok, false)
  t.ok(res.reason:find("MIST_ADMIN_SECRET"))
  w.adminAnswers.saveworld = nil
  res = nil
  g:execute_command({ command = "save" }, function(r) res = r end)
  tick(w, g, 9000)
  t.eq(res.ok, false)
  w.adminOff = true
  local r = g:execute_command({ command = "save" }, function() end)
  t.eq(r.ok, false)
  t.ok(r.reason:find("admin port is off"))
end)

t.test("shutdown: the admin port's shutdown, answered once accepted; the online players are reported gone", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" } } })
  local res
  t.eq(g:shutdown({}, function(r) res = r end), nil)
  t.deep(last(w, "admin"), { "admin", "shutdown" })
  w.adminAnswers.shutdown = '{"id":1,"ok":true,"result":{"shutting_down":true}}'
  tick(w, g)
  t.deep(res, { ok = true })
  t.eq(#ev.of("player_disconnected"), 1)
  tick(w, g)
  t.eq(#ev.of("player_connected"), 0, "presence stopped")
end)

t.test("shutdown: refused by the admin port leaves the server running", function()
  local w, g = ready()
  local res
  g:shutdown({}, function(r) res = r end)
  w.adminAnswers.shutdown = '{"id":1,"ok":false,"error":"nope"}'
  tick(w, g)
  t.eq(res.ok, false)
  t.eq(g.shuttingDown, nil)
end)

t.test("game version from the project settings", function()
  local _, g = ready({ projectVersion = "0.9.1.2" })
  t.deep(g:game_version(), { ok = true, value = "0.9.1.2" })
  local _, g2 = ready({ projectVersion = "1.0.0.0" })
  t.eq(g2:game_version().ok, false)
end)

-- ------------------------------------------------------------------ events

t.test("chat hook: ServerTextChat on the messenger reports the player's line as global; secrets never forwarded", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" } } })
  local hook = w.hooks["/Script/Mist.MistPlayerMessengerComponent:ServerTextChat"]
  t.ok(hook)
  hook(ref(w.players[1].messenger), ref(1), ref(text("hello there")))
  local c = ev.of("chat_message")
  t.eq(#c, 1)
  t.eq(c[1].player.gameId, STEAM)
  t.eq(c[1].msg, "hello there")
  t.eq(c[1].channel, "global")
  hook(ref(w.players[1].messenger), ref(0), ref(text("password hunter2")))
  hook(ref(w.players[1].messenger), ref(0), ref(text("   ")))
  t.eq(#ev.of("chat_message"), 1)
  t.eq(g.stats.chat, 1)
end)

t.test("the death watch is started on ReceiveStateChanged with the NewState = Dead filter", function()
  local w = world()
  local _, _, res = adapter(w)
  t.ok(res.ok)
  t.deep(w.watches.dead, { addr = 0x7700, path = "/Script/Mist.MistCharacter:ReceiveStateChanged", offA = -1, offB = -1,
    filterOff = 1, filterValue = 4 })
end)

t.test("death: the State becoming Dead gives one player-death with position; staying dead does not repeat", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob", pos = { x = 5, y = 6, z = 7 } } } })
  w.players[1].state = 4
  tick(w, g)
  tick(w, g)
  local d = ev.of("player_death")
  t.eq(#d, 1)
  t.eq(d[1].player.gameId, STEAM)
  t.deep(d[1].position, { x = 5, y = 6, z = 7 })
  t.eq(d[1].attacker, nil)
end)

t.test("death: a player who joins dead is not reported", function()
  local w = world()
  local g, ev = adapter(w)
  tick(w, g)
  w.add_player({ account = STEAM, name = "Bob", state = 4 })
  for _ = 1, 3 do tick(w, g) end
  t.eq(#ev.of("player_death"), 0)
end)

t.test("death: the attacker is another player from LastHitInfo; not oneself, not a creature", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" }, { account = STEAM2, name = "Ann" } } })
  local bob, ann = w.players[1], w.players[2]
  bob.lastHit = { DamageSource = { InstigatorPawn = ann.pawn } }
  bob.state = 4
  tick(w, g)
  t.eq(ev.of("player_death")[1].attacker.gameId, STEAM2)
  ann.lastHit = { DamageSource = { InstigatorController = ann.pc } }
  ann.state = 4
  tick(w, g)
  t.eq(ev.of("player_death")[2].attacker, nil, "self is not an attacker")
end)

t.test("kill: a creature's death by a player gives entity-killed with its name and the weapon in hand", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob", weapon = "ShortSword" } } })
  local wolfClass = w.classByCode.Wolf2Animal
  local wolf = obj({ class_ = wolfClass, GetClass = function() return wolfClass end,
    LastHitInfo = { DamageSource = { InstigatorPawn = w.players[1].pawn } } })
  w.statics["/Game/Maps/Wolf_1"] = wolf
  w.watchLines = { "dead\t/Game/Maps/Wolf_1\t\t\n", "dead\t/Game/Maps/Wolf_1\t\t\n" }
  tick(w, g)
  local k = ev.of("entity_killed")
  t.eq(#k, 1, "once per creature")
  t.eq(k[1].player.gameId, STEAM)
  t.eq(k[1].entity, "Wolf")
  t.eq(k[1].weapon, "Short Sword")
  -- empty hands
  w.players[1].weapon = nil
  local fox = obj({ class_ = wolfClass, GetClass = function() return wolfClass end, KillInstigator = w.players[1].pawn,
    LastHitInfo = { DamageSource = {} } })
  w.statics["/Game/Maps/Fox_1"] = fox
  w.watchLines = { "dead\t/Game/Maps/Fox_1\t\t\n" }
  tick(w, g)
  t.eq(ev.of("entity_killed")[2].weapon, "Fists")
end)

t.test("kill: no player behind the blow, a player character, gone objects and junk lines are skipped", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" } } })
  local wolfClass = w.classByCode.Wolf2Animal
  w.statics["/Game/Maps/Wolf_2"] = obj({ class_ = wolfClass, GetClass = function() return wolfClass end,
    LastHitInfo = { DamageSource = {} } })
  w.statics["/Game/Maps/Player_1"] = w.players[1].pawn
  w.watchLines = { "dead\t/Game/Maps/Wolf_2\t\t\n", "dead\t/Game/Maps/Player_1\t\t\n", "dead\t/Game/Gone\t\t\n", "junk\n" }
  tick(w, g)
  t.eq(#ev.of("entity_killed"), 0)
end)

t.test("hooks that fail to register are reported, not thrown", function()
  local w = world()
  w.failHook = "/Script/Mist.MistPlayerMessengerComponent:ServerTextChat"
  w.noWatch = true
  local _, _, res = adapter(w)
  t.eq(res.ok, false)
  t.ok(res.reason:find("ServerTextChat"))
  t.ok(res.reason:find("ReceiveStateChanged"))
end)

t.test("perf summary reports the game-thread cost and resets", function()
  local w, g = ready()
  local line = g:perf_summary()
  t.ok(line:find("ticks=15"))
  t.ok(g:perf_summary():find("ticks=0"))
  t.ok(w)
end)

t.test("every action function the router calls exists", function()
  local _, g = ready()
  for _, name in ipairs(game.ACTION_FUNCTIONS) do t.eq(type(g[name]), "function", name) end
end)

t.run("game")
