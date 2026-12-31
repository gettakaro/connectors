-- Soulmask game adapter against a fake UE4SS world: HPlayerStates with controllers and characters, the game mode's
-- ServerRCON console object, HBlueprintUtils, Blueprint item and creature classes, bag components.
local t = require("lib.t")
local json = require("takaro.json")
local game = require("takaro.game")

local MOD = "D:/soulmask/WS/Binaries/Win64/ue4ss/Mods/TakaroSoulmask"
local STEAM, STEAM2 = "76561198000000001", "76561198000000002"
local EOS = "0123456789abcdef0123456789abcdef"

local nextAddr = 0x1000
local function obj(fields)
  fields = fields or {}
  nextAddr = nextAddr + 8
  local addr = nextAddr
  fields.IsValid = fields.IsValid or function() return true end
  fields.GetAddress = fields.GetAddress or function() return addr end
  fields.IsA = fields.IsA or function(_, cls) return fields.class_ == cls end
  return fields
end
local function text(s) return { ToString = function() return s end } end
local function ref(v) return { get = function() return v end } end

-- A fake world. opts.players = { { account, name, pos, level, bag = { {code, n}, ... }, spawned = true } }
local function world(opts)
  opts = opts or {}
  local w = { calls = {}, hooks = {}, clock = 1000, us = 0, files = opts.files or {}, logs = {} }
  w.loaded = opts.loaded ~= false

  local function class(full, super, cdo)
    local c = obj({})
    c.cdo = obj(cdo or {})
    c.cdo.GetClass = function() return c end
    c.GetFullName = function() return full end
    c.GetSuperStruct = function() return super end
    c.GetCDO = function() return c.cdo end
    return c
  end
  w.itemBase = class("Class /Script/WS.HDaoJuBase", nil)
  w.charBase = class("Class /Script/WS.HCharacterBase", nil)
  w.cheatClass = class("Class /Script/WS.HCheatManager", nil)
  w.psClass = class("Class /Script/WS.HPlayerState", nil)
  local function item_class(code, name, extra)
    local cdo = { Name = name and text(name) or nil, Description = text("A " .. (name or "thing") .. ".\r\nUseful.") }
    for k, v in pairs(extra or {}) do cdo[k] = v end
    return class("BlueprintGeneratedClass /Game/Blueprints/DaoJu/" .. code .. "." .. code .. "_C", w.itemBase, cdo)
  end
  w.classes = {
    item_class("DaoJu_Item_Crystal", "Yellow Crystal"),
    item_class("DaoJu_Item_Wood", "Wood"),
    item_class("DaoJu_Item_Wood_Big", "Wood"),
    item_class("DaoJu_Item_Test", "Test Item", { IsSpecialTestDaoJu = true }),
    item_class("DaoJu_Item_Unnamed", nil),
    item_class("DaoJu_WuQi_Spear", "Bone Spear"),
    class("BlueprintGeneratedClass /Game/Blueprints/Animals/BP_Wolf.BP_Wolf_C", w.charBase, { MoRenMingZi = text("Wolf") }),
    class("BlueprintGeneratedClass /Game/Blueprints/Animals/BP_NoName.BP_NoName_C", w.charBase, { MoRenMingZi = text("") }),
    class("BlueprintGeneratedClass /Game/UI/WBP_Menu.WBP_Menu_C", nil, {}),
  }
  w.classByCode = {}
  for _, c in ipairs(w.classes) do w.classByCode[game.class_code(c.GetFullName())] = c end

  w.gm = obj({ GetFullName = function() return "BP_GameModeBase_C /Game/Maps/Level01/Level01_Main.Level01_Main:PersistentLevel.BP_GameModeBase_C_1" end })
  w.gs = obj({ BuildVersion_Source = opts.buildSource or 1234, BuildVersion_Content = opts.buildContent or 56 })
  w.statesFromArray = 0
  -- PlayerArray as UE4SS hands it out: a TArray with ForEach and a length, elements wrapped
  w.gs.PlayerArray = setmetatable({}, {
    __len = function() return #w.states end,
    __index = { ForEach = function(_, fn)
      w.statesFromArray = w.statesFromArray + 1
      for i, st in ipairs(w.states) do fn(i, ref(st)) end
    end },
  })
  w.consoleCDO = obj({ GetFullName = function() return "ServerSupervise /Script/WS.Default__ServerSupervise" end })
  w.blocked = {}
  w.rcon = obj({
    GetFullName = function() return "ServerSupervise /Game/Maps/Level01/Level01_Main.Level01_Main:PersistentLevel.BP_GameModeBase_C_1.ServerRCON" end,
    GotoPostion = function(_, acc, x, y, z)
      w.calls[#w.calls + 1] = { "goto", acc, x, y, z }
      local p = w.byAccount[acc]
      if p then p.pos = { x = x, y = y, z = z } end
    end,
    CreateItemForPlayer = function(_, acc, path, n, q)
      w.calls[#w.calls + 1] = { "create", acc, path, n, q }
      local p = w.byAccount[acc]
      if not p or w.inventoryFull then return end
      local code = game.class_code(path)
      local add = w.giveCap and math.min(n, w.giveCap) or n
      -- The game puts a weapon into a free shortcut slot, not the bag.
      local into = code:find("WuQi", 1, true) and p.hotbar or p.bag
      into[#into + 1] = { code, add }
    end,
    Set_ServerPermissionEnable = function(_, list, on) w.calls[#w.calls + 1] = { "enable", list, on } end,
    Update_ServerPermissionList = function(_, list, add, acc)
      w.calls[#w.calls + 1] = { "perm", list, add, acc }
      w.blocked[acc] = add == 1 or nil
      -- the game drops an online player whose account gets blocked
      local p = add == 1 and w.byAccount[acc]
      if p and not w.kickIgnored then w.remove(p) end
    end,
    SaveWorld = function(_, force) w.calls[#w.calls + 1] = { "save", force } end,
    SaveAndExit = function(_, s)
      if w.exitFails then error("exit refused") end
      w.calls[#w.calls + 1] = { "exit", s }
    end,
  })

  w.players = {}
  w.byAccount = {}
  w.states = {}
  local function make_bag(list)
    return obj({
      GetAllDaoJu = function()
        local out = {}
        for _, it in ipairs(list) do
          local cls = w.classByCode[it[1]]
          out[#out + 1] = ref(obj({ Amount = it[2], Name = text(it[1]), GetClass = function() return cls end }))
        end
        return out
      end,
    })
  end
  function w.add_player(p)
    p.bag = p.bag or {}
    p.equip = p.equip or {}
    p.hotbar = p.hotbar or {}
    p.pos = p.pos or { x = 100, y = 200, z = 300 }
    p.level = p.level or 7
    local bags = { [0] = make_bag(p.bag), [1] = make_bag(p.equip), [2] = make_bag(p.hotbar) }
    local pawn
    pawn = obj({
      K2_GetActorLocation = function() return { X = p.pos.x, Y = p.pos.y, Z = p.pos.z } end,
      GetBagComponet = function(_, kind) return bags[kind] end,
      GetBaoGuoComponent = function() return bags[0] end,
      GetKuaiJieLanComponent = function() return bags[2] end,
      GetController = function() return p.pc end,
      CurUseZhuShouWuQiDaoJu = { Get = function() return p.weapon end },
    })
    setmetatable(pawn, { __index = function(_, k) if k == "SiWang" then return p.dead == true end end })
    p.pawn = pawn
    p.pc = obj({ Pawn = nil })
    p.ps = obj({
      class_ = w.psClass,
      PlayerName = text(p.name),
      Ping = 10,
      Level = p.level,
      GetOwner = function() return p.pc end,
    })
    p.pc.PlayerState = p.ps
    if p.spawned ~= false then p.pc.Pawn = pawn end
    w.players[#w.players + 1] = p
    w.byAccount[p.account] = p
    w.states[#w.states + 1] = p.ps
    return p
  end
  function w.spawn(p) p.pc.Pawn = p.pawn end
  function w.remove(p)
    for i, s in ipairs(w.states) do if s == p.ps then table.remove(w.states, i) break end end
    w.byAccount[p.account] = nil
  end
  for _, p in ipairs(opts.players or {}) do w.add_player(p) end

  w.utils = obj({
    GetAccountFromPlayerState = function(_, ps)
      for _, p in ipairs(w.players) do if p.ps == ps then return p.account end end
      return ""
    end,
    SendChatToXiTong = function(_, ctx, name, msg)
      w.calls[#w.calls + 1] = { "chat-all", ctx == w.gm, name, msg }
      return w.chatResult
    end,
    SendChatToXiTongToPlayer = function(_, pc, name, msg)
      w.calls[#w.calls + 1] = { "chat-one", pc, name, msg }
      return w.chatResult
    end,
  })
  -- an event function with DamageInstigator and DamageCauser parameters
  local function event_fn(addr)
    return obj({
      GetAddress = function() return addr end,
      ForEachProperty = function(_, fn)
        for _, p in ipairs({ { "DamageInstigator", 0 }, { "DamageCauser", 8 }, { "DamageEffectSpec", 16 } }) do
          fn(obj({ GetFName = function() return { ToString = function() return text(p[1]) end } end,
            GetOffset_Internal = function() return p[2] end }))
        end
      end,
    })
  end
  w.statics = {
    ["/Script/WS.Default__HBlueprintUtils"] = w.utils, ["/Script/WS.HDaoJuBase"] = w.itemBase,
    ["/Script/WS.HCharacterBase"] = w.charBase, ["/Script/WS.HCheatManager"] = w.cheatClass,
    ["/Script/WS.HPlayerState"] = w.psClass,
    ["/Script/WS.HCharacterBase:K2_OnBeforeOutOfHealthOnServer"] = event_fn(0x7700),
    ["/Script/WS.HCharacterBase:OnHandleDamageOnServer"] = event_fn(0x7800),
  }
  w.env = {
    now_ms = function() return w.clock end,
    now_us = function() return w.us end,
    FText = function(s) return { text = s } end,
    StaticFindObject = function(path) return w.statics[path] end,
    watch_event = function(addr, path, offA, offB, tag)
      if w.noWatch == tag then return nil, "watch refused" end
      w.watches = w.watches or {}
      w.watches[tag] = { addr = addr, path = path, offA = offA, offB = offB }
      return true
    end,
    watch_contexts = function(tag, list)
      w.contexts = w.contexts or {}
      w.contexts[tag] = list
      return true
    end,
    take_events = function()
      local out = table.concat(w.watchLines or {})
      w.watchLines = {}
      return out, 0
    end,
    FindFirstOf = function(name)
      if not w.loaded then return nil end
      if name == "HGameModeBase" then return w.gm end
      if name == "HGameState" then return w.gs end
      if name == "HWorldSettings" then return obj({ MapSize = { X = 816000, Y = 816000 } }) end
    end,
    FindAllOf = function(name)
      if not w.loaded then return nil end
      if name == "HPlayerState" then
        w.fullScans = (w.fullScans or 0) + 1
        local out = {}
        for i, s in ipairs(w.states) do out[i] = s end
        return out
      end
      if name == "ServerSupervise" then return { w.consoleCDO, w.rcon } end
    end,
    FindObjects = function(n, base, shortName, flags, banned, exact)
      if not w.loaded then return nil end
      t.eq(n, 0)
      t.eq(shortName, nil)
      t.eq(flags, 0x10, "class default objects")
      t.eq(banned, 0)
      t.eq(exact, false)
      w.searches = (w.searches or 0) + 1
      local out = { base.cdo } -- the native base class's own default object comes back too
      for _, c in ipairs(w.classes) do if c.GetSuperStruct() == base then out[#out + 1] = c.cdo end end
      return out
    end,
    StaticConstructObject = function(cls, outer)
      if cls ~= w.cheatClass then error("wrong class") end
      return obj({
        KickPlayer = function(_, acc)
          w.calls[#w.calls + 1] = { "kick", acc, outer }
          local p = w.byAccount[acc]
          if p and p.pc == outer and not w.kickIgnored then w.remove(p) end
        end,
      })
    end,
    -- the echo console: w.consoleOut (nil = no answer yet), w.noEchoPort = server started without -EchoPort
    console_start = function(cmd)
      if w.noEchoPort then return nil, "the server was started without -EchoPort" end
      w.calls[#w.calls + 1] = { "console", cmd }
      w.consoleNext = (w.consoleNext or 0) + 1
      return w.consoleNext
    end,
    console_result = function(id)
      if w.consoleOut == nil then return w.consoleSent and "sent" or "pending" end
      return w.consoleState or "done", w.consoleOut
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
  local g = game.new(w.env, w.log, { mod_dir = MOD, fs = w.fs, config = opts.config })
  local ev = events()
  g:start_events(ev)
  return g, ev
end

local function tick(w, g, ms)
  w.clock = w.clock + (ms or 1000)
  g:tick(w.clock)
end

-- A started adapter with the catalogue built.
local function ready(opts)
  local w = world(opts)
  local g, ev = adapter(w)
  for _ = 1, 5 do tick(w, g) end
  t.ok(g:catalogs_done(), "catalogue built")
  return w, g, ev
end

local function last(w, kind)
  for i = #w.calls, 1, -1 do if w.calls[i][1] == kind then return w.calls[i] end end
end

t.test("accounts: a SteamID64 is a Steam player, a 32-hex id an Epic (EOS) player, anything else is not tracked", function()
  local p = game.player_of_account(STEAM, "Bob", 40)
  t.eq(p.gameId, STEAM)
  t.eq(p.steamId, STEAM)
  t.eq(p.platformId, "steam:" .. STEAM)
  t.eq(p.name, "Bob")
  t.eq(p.ping, 40)
  local e = game.player_of_account(EOS:upper(), "Eve")
  t.eq(e.gameId, EOS)
  t.eq(e.epicOnlineServicesId, EOS)
  t.eq(e.platformId, "eos:" .. EOS)
  t.eq(game.player_of_account("Bob"), nil)
  local w = world({ players = { { account = "weird", name = "X" } } })
  local g = adapter(w)
  t.deep(g:list_players().value, {})
  g:list_players()
  local warns = 0
  for _, l in ipairs(w.logs) do if l:find("neither a SteamID64", 1, true) then warns = warns + 1 end end
  t.eq(warns, 1, "warned once")
end)

t.test("class paths: code is the class name without _C; the full name loses its class prefix", function()
  t.eq(game.class_code("/Game/A/DaoJu_X.DaoJu_X_C"), "DaoJu_X")
  t.eq(game.class_code("BlueprintGeneratedClass /Game/A/DaoJu_X.DaoJu_X_C"), "DaoJu_X")
  t.eq(game.class_path("BlueprintGeneratedClass /Game/A/B.B_C"), "/Game/A/B.B_C")
end)

t.test("join: announced once the character exists, one connect; leave: one disconnect", function()
  local w = world()
  local g, ev = adapter(w)
  tick(w, g)
  local p = w.add_player({ account = STEAM, name = "Bob", spawned = false })
  tick(w, g)
  t.eq(#ev.of("player_connected"), 0, "not while loading")
  t.deep(g:list_players().value, {}, "not listed while loading")
  w.spawn(p)
  tick(w, g)
  tick(w, g)
  t.eq(#ev.of("player_connected"), 1)
  t.eq(ev.of("player_connected")[1].gameId, STEAM)
  t.eq(ev.of("player_connected")[1].name, "Bob")
  t.eq(#g:list_players().value, 1)
  t.eq(g:get_player({ gameId = STEAM }).value.name, "Bob")
  w.remove(p)
  tick(w, g)
  tick(w, g)
  t.eq(#ev.of("player_disconnected"), 1)
  t.eq(ev.of("player_disconnected")[1].gameId, STEAM)
  t.eq(g:get_player({ gameId = STEAM }).ok, false)
end)

t.test("players come from the game state's PlayerArray, not a full object search", function()
  local w = world({ players = { { account = STEAM, name = "Bob" } } })
  local g = adapter(w)
  for _ = 1, 3 do tick(w, g) end
  t.eq(#g:list_players().value, 1)
  t.ok(w.statesFromArray > 0)
  t.eq(w.fullScans, nil)
  w.gs.PlayerArray = nil
  tick(w, g)
  t.eq(#g:list_players().value, 1, "falls back to the object search")
  t.ok(w.fullScans > 0)
end)

t.test("a player still loading after 30 s is announced anyway; players online at start are not replayed", function()
  local w = world({ players = { { account = STEAM2, name = "Early" } } })
  local g, ev = adapter(w)
  tick(w, g)
  t.eq(#ev.of("player_connected"), 0, "no replay of players online at start")
  t.eq(#g:list_players().value, 1)
  w.add_player({ account = STEAM, name = "Slow", spawned = false })
  tick(w, g)
  for _ = 1, 29 do tick(w, g) end
  t.eq(#ev.of("player_connected"), 0)
  tick(w, g)
  tick(w, g)
  t.eq(#ev.of("player_connected"), 1)
end)

t.test("testReachability: world not loaded / console object missing / fine", function()
  local w = world({ loaded = false })
  local g = adapter(w)
  t.eq(g:reachability().value.connectable, false)
  w.loaded = true
  local saved = w.rcon
  w.rcon = nil
  w.env.FindAllOf = (function(orig) return function(n) if n == "ServerSupervise" then return { w.consoleCDO } end return orig(n) end end)(w.env.FindAllOf)
  local r = g:reachability().value
  t.eq(r.connectable, false)
  t.ok(r.reason:find("console", 1, true))
  w.rcon = saved
  local w2 = world()
  local g2 = adapter(w2)
  t.deep(g2:reachability().value, { connectable = true })
end)

t.test("the console object is the game mode's ServerRCON, never the class default object", function()
  local w = world()
  local g = adapter(w)
  t.eq(g:console(), w.rcon)
end)

t.test("location from the character; teleport through the console's GotoPostion; offline answers the last position", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob", pos = { x = 1, y = 2, z = 3 } } } })
  t.deep(g:get_player_location({ gameId = STEAM }).value, { x = 1, y = 2, z = 3 })
  t.eq(g:teleport_player({ gameId = STEAM, x = 10, y = 20, z = 30 }).ok, true)
  t.deep(last(w, "goto"), { "goto", STEAM, 10, 20, 30 })
  t.deep(g:get_player_location({ gameId = STEAM }).value, { x = 10, y = 20, z = 30 })
  w.remove(w.players[1])
  tick(w, g)
  t.deep(g:get_player_location({ gameId = STEAM }).value, { x = 10, y = 20, z = 30 }, "last known")
  t.eq(g:teleport_player({ gameId = STEAM, x = 1, y = 1, z = 1 }).ok, false)
  t.eq(g:get_player_location({ gameId = "76561198999999999" }).ok, false)
end)

t.test("teleport refuses a player without a character (loading or dead)", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  w.players[1].pc.Pawn = nil
  local r = g:teleport_player({ gameId = STEAM, x = 1, y = 1, z = 1 })
  t.eq(r.ok, false)
  t.ok(r.reason:find("no character", 1, true))
  t.eq(last(w, "goto"), nil)
end)

t.test("sendMessage: global through SendChatToXiTong, directed through SendChatToXiTongToPlayer, sender name kept apart", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  t.eq(g:send_message({ message = "hello", senderName = "Takaro" }).ok, true)
  local c = last(w, "chat-all")
  t.eq(c[2], true, "world context = the game mode")
  t.deep(c[3], { text = "Takaro" })
  t.deep(c[4], { text = "hello" })
  t.eq(g:send_message({ message = "psst", recipientGameId = STEAM }).ok, true)
  c = last(w, "chat-one")
  t.eq(c[2], w.players[1].pc)
  t.deep(c[3], { text = "" }, "no name")
  t.deep(c[4], { text = "psst" })
  local r = g:send_message({ message = "x", recipientGameId = STEAM2 })
  t.eq(r.ok, false)
  t.ok(r.reason:find("offline", 1, true))
  w.chatResult = false
  t.eq(g:send_message({ message = "x" }).ok, false, "the game refusing is an error")
end)

t.test("item catalogue: human names, descriptions on one line, test and unnamed items out, duplicate names labelled", function()
  local _, g = ready()
  local items = g:list_items().value
  local byCode = {}
  for _, it in ipairs(items) do byCode[it.code] = it end
  t.eq(byCode.DaoJu_Item_Crystal.name, "Yellow Crystal")
  t.eq(byCode.DaoJu_Item_Crystal.description, "A Yellow Crystal. Useful.")
  t.eq(byCode.DaoJu_Item_Wood.name, "Wood")
  t.eq(byCode.DaoJu_Item_Wood_Big.name, "Wood [DaoJu_Item_Wood_Big]")
  t.eq(byCode.DaoJu_Item_Test, nil, "test item out")
  t.eq(byCode.DaoJu_Item_Unnamed, nil, "unnamed out")
  t.eq(byCode.BP_Wolf, nil, "creatures are not items")
  t.eq(#items, 4)
  for _, it in ipairs(items) do t.eq(it.path, nil, "the class path is not sent") end
end)

t.test("entity catalogue: named creature classes only; one object search per catalogue", function()
  local w, g = ready()
  t.eq(w.searches, 2)
  t.deep(g:list_entities().value, { { code = "BP_Wolf", name = "Wolf", type = "hostile" } })
end)

t.test("catalogues answer 'still being built' until done; the build keeps to the per-tick budget", function()
  local w = world()
  for _, c in ipairs(w.classes) do
    local full = c.GetFullName
    c.GetFullName = function() w.us = w.us + 1000 return full() end -- 1 ms per class
  end
  w.itemBase.cdo.GetClass = function() return w.itemBase end
  local g = adapter(w)
  t.eq(g:list_items().ok, false)
  t.eq(g:give_item({ gameId = STEAM, item = "x", amount = 1 }).ok, false)
  tick(w, g)
  local steps = 1
  while not g:catalogs_done() and steps < 50 do tick(w, g) steps = steps + 1 end
  t.ok(g:catalogs_done())
  t.ok(steps >= 3, "spread over several ticks (" .. steps .. ")")
end)

t.test("inventory: bag, equipment and shortcut bar, each read once, the same item merged, catalogue names", function()
  local _, g = ready({ players = { { account = STEAM, name = "Bob",
    bag = { { "DaoJu_Item_Crystal", 3 }, { "DaoJu_Item_Wood", 10 } },
    equip = { { "DaoJu_Item_Crystal", 1 } },
    hotbar = { { "DaoJu_Item_Crystal", 2 } } } } })
  t.deep(g:get_player_inventory({ gameId = STEAM }).value, {
    { code = "DaoJu_Item_Crystal", name = "Yellow Crystal", amount = 6 },
    { code = "DaoJu_Item_Wood", name = "Wood", amount = 10 },
  })
  t.eq(g:get_player_inventory({ gameId = STEAM2 }).ok, false)
end)

t.test("giveItem: the console's CreateItemForPlayer with the class path, by code or name; checked in the inventory", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  local r = g:give_item({ gameId = STEAM, item = "DaoJu_Item_Crystal", amount = 4 })
  t.eq(r.ok, true)
  t.eq(r.value, "gave 4 x Yellow Crystal")
  t.deep(last(w, "create"), { "create", STEAM, "/Game/Blueprints/DaoJu/DaoJu_Item_Crystal.DaoJu_Item_Crystal_C", 4, 1 })
  local spear = g:give_item({ gameId = STEAM, item = "bone spear", amount = 1, quality = 5 })
  t.eq(spear.ok, true, "a weapon that lands in the shortcut bar still counts")
  t.eq(last(w, "create")[5], 5, "quality passed")
  g:give_item({ gameId = STEAM, item = "Wood", amount = 1, quality = 99 })
  t.eq(last(w, "create")[5], 6, "quality capped")
  t.ok(g:give_item({ gameId = STEAM, item = "nope", amount = 1 }).reason:find("not_found", 1, true))
  t.ok(g:give_item({ gameId = STEAM, item = "Wood", amount = 10000 }).reason:find("invalid_args", 1, true))
  t.eq(g:give_item({ gameId = STEAM2, item = "Wood", amount = 1 }).ok, false)
  w.inventoryFull = true
  local full = g:give_item({ gameId = STEAM, item = "Wood", amount = 1 })
  t.eq(full.ok, false)
  t.ok(full.reason:find("added nothing", 1, true))
  w.inventoryFull = nil
  w.giveCap = 2
  local part = g:give_item({ gameId = STEAM, item = "Wood", amount = 5 })
  t.eq(part.ok, true)
  t.eq(part.value, "gave 2 of 5 x Wood (inventory full)")
end)

t.test("kick: the account is blocked until the player is gone, then unblocked; never listed as a ban", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  local answer
  t.eq(g:kick_player({ gameId = STEAM, reason = "bye" }, function(r) answer = r end), nil, "deferred")
  t.deep(last(w, "perm"), { "perm", 1, 1, STEAM })
  t.deep(g:list_bans().value, {}, "a kick is not a ban")
  local stored = json.decode(w.files[MOD .. "/takaro-bans.json"])
  t.eq(stored[1].kind, "kick", "stored so a restart still lifts it")
  tick(w, g)
  t.deep(answer, { ok = true })
  t.deep(last(w, "perm"), { "perm", 1, 0, STEAM }, "unblocked once gone")
  t.eq(w.blocked[STEAM], nil)
  t.deep(json.decode(w.files[MOD .. "/takaro-bans.json"]), {})
  t.eq(g:kick_player({ gameId = STEAM }, function() end).ok, false, "offline now")
end)

t.test("kick of a banned player keeps the ban; a kick block left by a restart expires", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  g:ban_player({ gameId = STEAM, reason = "grief" }, function() end)
  tick(w, g)
  t.ok(w.blocked[STEAM], "the ban stays")
  t.eq(#g:list_bans().value, 1)
  local files = { [MOD .. "/takaro-bans.json"] = json.encode({
    { gameId = STEAM2, account = STEAM2, name = "Ann", kind = "kick", expiresAt = "2001-01-01T00:00:00Z" } }) }
  local w2 = ready({ files = files })
  t.eq(w2.blocked[STEAM2], nil, "an expired kick block is lifted at start")
end)

t.test("a kick that leaves the player connected is reported as a failure after 5 s", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" } } })
  w.kickIgnored = true
  local answer
  g:kick_player({ gameId = STEAM }, function(r) answer = r end)
  for _ = 1, 4 do tick(w, g) end
  t.eq(answer, nil)
  for _ = 1, 3 do tick(w, g) end
  t.eq(answer.ok, false)
  t.ok(answer.reason:find("still connected", 1, true))
  t.eq(#ev.of("player_disconnected"), 0)
  t.eq(w.blocked[STEAM], nil, "the failed kick's block is lifted")
end)

t.test("ban: the game's blocked-account list (switched on), stored with reason and expiry, online player kicked", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  local answer
  local r = g:ban_player({ gameId = STEAM, reason = "grief", expiresAt = "2099-01-01T00:00:00.000Z" }, function(x) answer = x end)
  t.deep(last(w, "enable"), { "enable", 1, 1 })
  t.deep(last(w, "perm"), { "perm", 1, 1, STEAM })
  t.ok(w.blocked[STEAM])
  tick(w, g)
  t.deep(r or answer, { ok = true }, "answered once the player is gone (at once when the game drops them first)")
  t.eq(#w.states, 0, "dropped by the game")
  local bans = g:list_bans().value
  t.eq(#bans, 1)
  t.eq(bans[1].player.gameId, STEAM)
  t.eq(bans[1].player.name, "Bob")
  t.eq(bans[1].reason, "grief")
  t.eq(bans[1].expiresAt, "2099-01-01T00:00:00.000Z")
  local stored = json.decode(w.files[MOD .. "/takaro-bans.json"])
  t.eq(stored[1].account, STEAM)
end)

t.test("ban and unban an offline player by SteamID64; unban clears the stored ban", function()
  local w, g = ready()
  t.deep(g:ban_player({ gameId = STEAM2, reason = "x" }, function() end), { ok = true })
  t.deep(last(w, "perm"), { "perm", 1, 1, STEAM2 })
  t.eq(g:unban_player({ gameId = STEAM2 }).ok, true)
  t.deep(last(w, "perm"), { "perm", 1, 0, STEAM2 })
  t.deep(g:list_bans().value, {})
  t.ok(g:ban_player({ gameId = "notanid" }, function() end).reason:find("not_found", 1, true))
end)

t.test("stored bans are written to the game's list again once per start; expired bans are lifted", function()
  local files = { [MOD .. "/takaro-bans.json"] = json.encode({
    { gameId = STEAM, account = STEAM, name = "Bob", reason = "a", expiresAt = "2099-01-01T00:00:00Z" },
    { gameId = STEAM2, account = STEAM2, name = "Old", reason = "b", expiresAt = "2001-01-01T00:00:00Z" },
    { gameId = EOS, account = EOS, name = "Perm", reason = "c", expiresAt = "3021-01-01T00:00:00.000Z" },
  }) }
  local w, g = ready({ files = files })
  t.ok(w.blocked[STEAM])
  t.ok(w.blocked[EOS])
  t.eq(w.blocked[STEAM2], nil)
  local ids = {}
  for _, b in ipairs(g:list_bans().value) do ids[#ids + 1] = b.player.gameId end
  t.deep(ids, { EOS, STEAM })
  local n = 0
  for _, c in ipairs(w.calls) do if c[1] == "perm" and c[3] == 1 then n = n + 1 end end
  for _ = 1, 30 do tick(w, g) end
  local n2 = 0
  for _, c in ipairs(w.calls) do if c[1] == "perm" and c[3] == 1 then n2 = n2 + 1 end end
  t.eq(n2, n, "re-applied once, not every check")
end)

t.test("ISO dates to epoch seconds, including Takaro's permanent 3021 date", function()
  t.eq(game.iso_to_epoch("1970-01-01T00:00:00Z"), 0)
  t.eq(game.iso_to_epoch("2026-12-10T12:30:15.000Z"), 1796905815)
  t.ok(game.iso_to_epoch("3021-01-01T00:00:00.000Z") > 32000000000)
  t.eq(game.iso_to_epoch("soon"), nil)
  t.eq(game.iso_to_epoch("2027-01-01T12:00:00+05:00"), game.iso_to_epoch("2027-01-01T07:00:00Z"), "offset honoured")
  t.eq(game.iso_to_epoch("2027-01-01T12:00:00-05:30"), game.iso_to_epoch("2027-01-01T17:30:00Z"))
  t.eq(game.iso_to_epoch("2027-01-01"), game.iso_to_epoch("2027-01-01T00:00:00Z"))
  for _, bad in ipairs({ "", "2027-01-01Tsoon", "2027-13-01T00:00:00Z", "2027-02-30T00:00:00Z", "2027-01-01T25:00:00Z",
    "2027-01-01T12:00:00+5", "2027-01-01T12:00:00Zjunk" }) do
    t.eq(game.iso_to_epoch(bad), nil, bad)
  end
  t.eq(game.iso_to_epoch(1798761600), nil, "a number is not a date")
end)

t.test("ban expiry: past date bans nobody, a +05:00 expiry is lifted at the right UTC moment", function()
  local now = game.iso_to_epoch("2027-01-01T06:00:00Z")
  local w = world({ files = {} })
  w.env.now_epoch = function() return now end
  local g = adapter(w)
  for _ = 1, 5 do tick(w, g) end
  local r = g:ban_player({ gameId = STEAM2, reason = "x", expiresAt = "2027-01-01T10:00:00+05:00" }, function() end)
  t.eq(r.ok, true)
  t.ok(r.value:find("already ended", 1, true), "05:00 UTC is before 06:00 UTC")
  t.eq(w.blocked[STEAM2], nil, "a past ban blocks nobody")
  t.deep(g:list_bans().value, {})
  t.deep(g:ban_player({ gameId = STEAM2, reason = "x", expiresAt = "2027-01-01T12:00:00+05:00" }, function() end), { ok = true })
  t.ok(w.blocked[STEAM2])
  now = game.iso_to_epoch("2027-01-01T06:59:00Z")
  g:maintain_bans(now)
  t.ok(w.blocked[STEAM2], "still banned before 07:00 UTC")
  g:maintain_bans(game.iso_to_epoch("2027-01-01T07:00:01Z"))
  t.eq(w.blocked[STEAM2], nil, "lifted at 07:00 UTC, not 12:00 UTC")
  t.eq(g:ban_player({ gameId = STEAM2, expiresAt = "garbage" }, function() end).reason:match("^invalid_args") ~= nil, true)
  t.eq(w.blocked[STEAM2], nil)
end)

t.test("ban file: an unreadable takaro-bans.json is copied aside, never overwritten; bans and listBans refused until fixed", function()
  local BANS = MOD .. "/takaro-bans.json"
  local broken = '[{"gameId":"' .. STEAM .. '","account":"' .. STEAM
  local w = world({ files = { [BANS] = broken } })
  local g = adapter(w)
  for _ = 1, 5 do tick(w, g) end
  local copy
  for p, text in pairs(w.files) do if p:find(BANS .. ".unreadable-", 1, true) then copy = text end end
  t.eq(copy, broken, "copied aside")
  t.eq(g:list_bans().ok, false, "listBans is an error, never []")
  t.eq(g:ban_player({ gameId = STEAM2, reason = "x" }, function() end).ok, false)
  t.eq(g:unban_player({ gameId = STEAM }).ok, false)
  t.eq(w.blocked[STEAM2], nil, "a refused ban blocks nobody")
  t.eq(w.files[BANS], broken, "never overwritten")
  w.files[BANS] = json.encode({ { gameId = STEAM, account = STEAM, name = "Bob", reason = "a" } })
  local list = g:list_bans()
  t.eq(list.ok, true, "a restored file is picked up without a restart")
  t.eq(list.value[1].player.gameId, STEAM)
end)

t.test("ban file: a save that fails answers an error and undoes the block; a failed unban keeps the ban", function()
  local w, g = ready()
  t.deep(g:ban_player({ gameId = STEAM, reason = "keep" }, function() end), { ok = true })
  w.fs.write = function() return false, "Permission denied" end
  local r = g:ban_player({ gameId = STEAM2, reason = "x" }, function() end)
  t.eq(r.ok, false)
  t.ok(r.reason:find("Permission denied", 1, true))
  t.eq(w.blocked[STEAM2], nil, "undone")
  local u = g:unban_player({ gameId = STEAM })
  t.eq(u.ok, false)
  t.ok(w.blocked[STEAM], "still banned")
  t.eq(#g:list_bans().value, 1)
end)

t.test("console verbs: say/broadcast, players, save; anything else is refused", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" } } })
  t.eq(g:execute_command({ command = "say hi all" }).value, "sent: hi all")
  t.deep(last(w, "chat-all")[4], { text = "hi all" })
  t.eq(g:execute_command({ command = "broadcast" }).ok, false)
  t.eq(g:execute_command({ command = "players" }).value, "Bob (steam:" .. STEAM .. ")")
  t.ok(g:execute_command({ command = "kill everyone" }).reason:find("unsupported", 1, true))
end)

t.test("save runs SaveWorld 1 on the echo console and answers with its output; never SaveWorld on the object", function()
  local w, g = ready()
  local res
  t.eq(g:execute_command({ command = "save" }, function(r) res = r end), nil)
  t.deep(last(w, "console"), { "console", "SaveWorld 1" })
  tick(w, g, 100)
  t.eq(res, nil, "pending until the console answers")
  w.consoleOut = "[WORLD IS SAVED TO:] ../../../WS/Saved/Worlds/Dedicated/Level01_Main/world.db succeed"
  tick(w, g, 100)
  t.eq(res.ok, true)
  t.ok(res.value:find("succeed", 1, true))
  t.eq(last(w, "save"), nil, "SaveWorld is never called on the console object")

  res = nil
  w.consoleOut = "save Not Found!"
  g:execute_command({ command = "save" }, function(r) res = r end)
  tick(w, g, 100)
  t.eq(res.ok, false)
  t.ok(res.reason:find("did not confirm", 1, true))

  res = nil
  w.consoleOut, w.consoleState = "the server console on 127.0.0.1:1 did not accept a connection", "failed"
  g:execute_command({ command = "save" }, function(r) res = r end)
  tick(w, g, 100)
  t.eq(res.ok, false)
  t.ok(res.reason:find("did not accept", 1, true))

  res = nil
  w.consoleOut, w.consoleState = nil, nil
  g:execute_command({ command = "save" }, function(r) res = r end)
  tick(w, g, 7600)
  t.eq(res.ok, false, "never delivered: a failure")
  t.ok(res.reason:find("in time", 1, true))

  res = nil
  w.consoleSent = true
  g:execute_command({ command = "save" }, function(r) res = r end)
  tick(w, g, 100)
  t.eq(res, nil)
  tick(w, g, 7500)
  t.eq(res.ok, true, "delivered but slow: reported as started before Takaro gives up")
  t.ok(res.value:find("save started", 1, true))

  w.noEchoPort = true
  local r = g:execute_command({ command = "save" }, function() end)
  t.eq(r.ok, false)
  t.ok(r.reason:find("EchoPort", 1, true))
end)

t.test("shutdown answers first, reports the online players as gone, then SaveAndExit", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" } } })
  local answered
  local r = g:shutdown({}, function(x) answered = x; t.eq(last(w, "exit"), nil, "answer before exit") end)
  t.eq(r, nil)
  t.deep(answered, { ok = true })
  t.deep(last(w, "exit"), { "exit", 5 })
  t.eq(#ev.of("player_disconnected"), 1)
  -- The engine keeps the player connected while it exits: no second player-connected.
  local joins = #ev.of("player_connected")
  for _ = 1, 10 do tick(w, g) end
  t.eq(#ev.of("player_connected"), joins, "no join announced during the exit")
end)

t.test("shutdown: if SaveAndExit fails the server keeps running and presence resumes", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" } } })
  w.exitFails = true
  g:shutdown({}, function() end)
  local joins = #ev.of("player_connected")
  for _ = 1, 10 do tick(w, g) end
  t.eq(#ev.of("player_connected"), joins + 1, "the still-connected player is announced again")
end)

t.test("game version from the project settings, else the game state's build numbers", function()
  local w = world()
  local g = adapter(w)
  t.deep(g:game_version(), { ok = true, value = "1234.56" })
  local w2 = world({ buildSource = 0 })
  t.eq(adapter(w2):game_version().ok, false)
  w2.statics["/Script/EngineSettings.Default__GeneralProjectSettings"] = obj({ ProjectVersion = text(" 1.9.5.2 ") })
  t.deep(adapter(w2):game_version(), { ok = true, value = "1.9.5.2" }, "the project version first")
end)

t.test("progression: nothing for 10 s after the character spawns, then PlayerState.Level", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob", level = 12 } } })
  local w2 = world()
  local g2 = adapter(w2)
  tick(w2, g2)
  w2.add_player({ account = STEAM, name = "Bob", level = 12 })
  tick(w2, g2)
  t.deep(g2:get_player_progression({ gameId = STEAM }).value, {})
  for _ = 1, 10 do tick(w2, g2) end
  t.deep(g2:get_player_progression({ gameId = STEAM }).value, { { key = "character", name = "Level", level = 12 } })
  t.eq(g:get_player_progression({ gameId = STEAM2 }).ok, false)
  t.ok(w)
end)

t.test("chat hooks: world and nearby are global, guild and tribe are team; secrets never forwarded", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" } } })
  local pc = w.players[1].pc
  w.hooks["/Script/WS.HPlayerController:SendWorldChatMessage"](ref(pc), ref(text("hello world")), ref(true))
  w.hooks["/Script/WS.HPlayerController:SendFuJinChatMessage"](ref(pc), ref(text("near")), ref(true))
  w.hooks["/Script/WS.HPlayerController:SendGongHuiChatMessage"](ref(pc), ref(text("guild")), ref(true))
  w.hooks["/Script/WS.HPlayerController:SendZuRenChatMessage"](ref(pc), ref(text("tribe")))
  w.hooks["/Script/WS.HPlayerController:SendWorldChatMessage"](ref(pc), ref(text("gm password hunter2")), ref(true))
  w.hooks["/Script/WS.HPlayerController:SendWorldChatMessage"](ref(pc), ref(text("   ")), ref(true))
  local chats = ev.of("chat_message")
  t.eq(#chats, 4)
  t.eq(chats[1].msg, "hello world")
  t.eq(chats[1].channel, "global")
  t.eq(chats[1].player.gameId, STEAM)
  t.eq(chats[1].player.name, "Bob")
  t.eq(chats[2].channel, "global")
  t.eq(chats[3].channel, "team")
  t.eq(chats[4].channel, "team")
  t.ok(game.secret_chat("AdminPassword x"))
  t.ok(game.secret_chat("/gm 1"))
  t.ok(not game.secret_chat("my password is safe"))
end)

-- What the native ProcessEvent watches report: objects travel as path names and are found again.
local pathSeq = 0
local function path_of(w, o)
  if o == nil then return "" end
  for p, v in pairs(w.statics) do if v == o then return p end end
  pathSeq = pathSeq + 1
  local p = "/Game/Maps/Level01/Level01_Main.Level01_Main:PersistentLevel.Actor_" .. pathSeq
  w.statics[p] = o
  return p
end
local function watched(w, tag, ctx, instigator, causer)
  w.watchLines = w.watchLines or {}
  w.watchLines[#w.watchLines + 1] = tag .. "\t" .. path_of(w, ctx) .. "\t" .. path_of(w, instigator) .. "\t"
    .. path_of(w, causer) .. "\n"
end

t.test("watches: out-of-health and damage started with their parameter offsets; damage limited to player characters", function()
  local w, g = ready({ players = { { account = STEAM, name = "Bob" }, { account = STEAM2, name = "Ann", spawned = false } } })
  t.deep(w.watches["out-of-health"], { addr = 0x7700, path = "/Script/WS.HCharacterBase:K2_OnBeforeOutOfHealthOnServer",
    offA = 0, offB = 8 })
  t.deep(w.watches.damage, { addr = 0x7800, path = "/Script/WS.HCharacterBase:OnHandleDamageOnServer", offA = 0, offB = 8 })
  t.eq(w.contexts.damage, string.format("%d", w.players[1].pawn:GetAddress()), "only spawned players' characters")
  w.spawn(w.players[2])
  tick(w, g, 1000)
  local want = { string.format("%d", w.players[1].pawn:GetAddress()), string.format("%d", w.players[2].pawn:GetAddress()) }
  table.sort(want)
  t.eq(w.contexts.damage, table.concat(want, ","))
end)

t.test("death: the death flag going up gives one player-death with position; staying dead does not repeat", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob", pos = { x = 5, y = 6, z = 7 } } } })
  w.players[1].dead = true
  tick(w, g, 300)
  tick(w, g, 300)
  tick(w, g, 1000)
  local d = ev.of("player_death")
  t.eq(#d, 1)
  t.eq(d[1].player.gameId, STEAM)
  t.deep(d[1].position, { x = 5, y = 6, z = 7 })
  t.eq(d[1].attacker, nil, "no hit recorded: no attacker")
  w.players[1].dead = false
  tick(w, g, 300)
  w.players[1].dead = true
  tick(w, g, 300)
  t.eq(#ev.of("player_death"), 2, "a later death counts")
end)

t.test("death: a player who joins dead is not reported; a death seen only as a new character is reported", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" } } })
  local p2 = w.add_player({ account = STEAM2, name = "Ann" })
  p2.dead = true
  tick(w, g, 1000)
  tick(w, g, 300)
  t.eq(#ev.of("player_death"), 0, "joined on the respawn screen")
  -- Bob dies and his controller already holds a new character at the next presence scan
  local p = w.players[1]
  p.dead = true
  local old = p.pawn
  w.add_player({ account = "76561198000000009", name = "tmp" })
  p.pc.Pawn = w.players[#w.players].pawn
  w.remove(w.players[#w.players])
  w.players[#w.players].dead = false
  tick(w, g, 1000)
  t.eq(#ev.of("player_death"), 1)
  t.eq(ev.of("player_death")[1].player.gameId, STEAM)
  t.ok(old)
end)

t.test("death: the attacker is another player who hit within 10 s (controller or pawn); not oneself, not a creature", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" }, { account = STEAM2, name = "Ann" } } })
  local bob, ann = w.players[1], w.players[2]
  local wolf = obj({ GetController = function() return obj({}) end, MoRenMingZi = text("Wolf") })
  local function die()
    bob.dead = true
    tick(w, g, 300)
    bob.dead = false
    tick(w, g, 300)
  end
  watched(w, "damage", bob.pawn, ann.ps, obj({ GetOwner = function() return ann.pawn end }))
  tick(w, g, 100)
  die()
  watched(w, "damage", bob.pawn, nil, ann.pawn)
  tick(w, g, 100)
  die()
  watched(w, "damage", bob.pawn, wolf, wolf)
  tick(w, g, 100)
  die()
  watched(w, "damage", bob.pawn, bob.pc, bob.pawn)
  tick(w, g, 100)
  die()
  watched(w, "damage", bob.pawn, ann.pc, ann.pawn)
  tick(w, g, 100)
  tick(w, g, 11000)
  die()
  local d = ev.of("player_death")
  t.eq(#d, 5)
  t.eq(d[1].attacker.gameId, STEAM2, "the killer's PlayerState")
  t.eq(d[2].attacker.gameId, STEAM2, "the causer when there is no instigator")
  t.eq(d[3].attacker, nil, "a creature is not an attacker")
  t.eq(d[4].attacker, nil, "own damage is not an attacker")
  t.eq(d[5].attacker, nil, "a hit older than 10 s is not the attacker")
  t.eq(#ev.of("entity_killed"), 0)
end)

t.test("kill: entity-killed with the creature's name and the weapon in hand; empty hands = Fists; once per creature", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" } } })
  local npc = obj({ GetController = function() return obj({}) end })
  local wolf = obj({ GetController = function() return nil end, MoRenMingZi = text("Wolf") })
  local named = obj({ GetController = function() return nil end, CustomMingZi = text("Alpha"), MoRenMingZi = text("Wolf") })
  local nameless = obj({ GetController = function() return nil end,
    GetClass = function() return w.classes[7] end })
  local pc, pawn, ps = w.players[1].pc, w.players[1].pawn, w.players[1].ps
  local spearActor = obj({ GetOwner = function() return pawn end })
  -- as the game reports it: the killer's PlayerState as instigator, the weapon actor as causer
  watched(w, "out-of-health", wolf, ps, spearActor)
  watched(w, "out-of-health", wolf, pc, pawn)
  tick(w, g, 100)
  w.players[1].weapon = obj({ GetClass = function() return w.classByCode.DaoJu_WuQi_Spear end, Name = text("x") })
  watched(w, "out-of-health", named, ps, nil)
  watched(w, "out-of-health", nameless, nil, spearActor)
  local wolf2 = obj({ GetController = function() return nil end, MoRenMingZi = text("Wolf") })
  watched(w, "out-of-health", wolf2, npc, npc)
  watched(w, "out-of-health", pawn, npc, npc)
  tick(w, g, 100)
  local k = ev.of("entity_killed")
  t.eq(#k, 3, "one per creature; not when no player struck; never for a player's own character")
  t.deep({ k[1].entity, k[1].weapon, k[1].player.gameId }, { "Wolf", "Fists", STEAM })
  t.deep({ k[2].entity, k[2].weapon }, { "Alpha", "Bone Spear" })
  t.eq(k[3].entity, "Wolf", "name from the entity catalogue")
  t.eq(#ev.of("player_death"), 0)
end)

t.test("watch lines for objects that are gone, or junk lines, are skipped, not thrown", function()
  local w, g, ev = ready({ players = { { account = STEAM, name = "Bob" } } })
  w.watchLines = { "out-of-health\t/Game/gone.victim\t\t\n", "garbage\n", "damage\t/Game/gone\t\t\n" }
  tick(w, g, 100)
  t.eq(#ev.of("entity_killed"), 0)
  t.eq(#ev.of("player_death"), 0)
end)

t.test("hooks that fail to register are reported, not thrown", function()
  local w = world()
  w.failHook = "/Script/WS.HPlayerController:SendWorldChatMessage"
  local g = game.new(w.env, w.log, { mod_dir = MOD, fs = w.fs })
  local r = g:start_events(events())
  t.eq(r.ok, false)
  t.ok(r.reason:find("SendWorldChatMessage", 1, true))
  local w2 = world()
  w2.noWatch = "out-of-health"
  local r2 = game.new(w2.env, w2.log, { mod_dir = MOD, fs = w2.fs }):start_events(events())
  t.eq(r2.ok, false)
  t.ok(r2.reason:find("watch refused", 1, true), "a refused death watch is reported")
end)

t.test("the world's map size is logged once at world load", function()
  local w = ready()
  local n = 0
  for _, l in ipairs(w.logs) do if l:find("world map size: 816000 x 816000", 1, true) then n = n + 1 end end
  t.eq(n, 1)
end)

t.test("perf summary reports the game-thread cost and resets", function()
  local _, g = ready()
  local s = g:perf_summary()
  t.ok(s:find("ticks=%d+"))
  t.ok(g:perf_summary():find("ticks=0", 1, true))
end)

t.test("every adapter function answers a structured result with no world (never throws)", function()
  local w = world({ loaded = false })
  local g = adapter(w)
  local args = { gameId = STEAM, x = 1, y = 2, z = 3, item = "Wood", amount = 1, message = "m", command = "save" }
  for _, name in ipairs(game.ACTION_FUNCTIONS) do
    local ok, r = pcall(g[name], g, args, function() end)
    t.ok(ok, name .. " threw: " .. tostring(r))
    if r ~= nil then t.eq(type(r.ok), "boolean", name) end
  end
  tick(w, g)
end)

t.run("game")
