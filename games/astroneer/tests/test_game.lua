-- Astroneer game adapter against a fake UE4SS world (AstroPlayerController, AstroServerSettings registry,
-- AstroServerCommExecutor, ItemType classes, GameplayStatics).
local t = require("lib.t")
local game = require("takaro.game")
local json = require("takaro.json")

local G1, G2 = "1048576000000001", "1048576000000002"

local function obj(fields)
  fields = fields or {}
  fields.IsValid = fields.IsValid or function() return true end
  return fields
end

-- An FString/FText-like value.
local function txt(s) return { ToString = function() return s end } end

local function tarray(list)
  return { ForEach = function(_, fn)
    for i, v in ipairs(list) do fn(i, { get = function() return v end }) end
  end }
end

local function world()
  local W = { calls = {}, registry = {}, pcs = {}, classes = {}, files = {}, now = 0, spawned = {}, consoleQueries = {}, netIds = {}, pending = {} }
  W.slotsClass = { IsValid = function() return true end }
  local function rec(name, ...) W.calls[#W.calls + 1] = { name = name, args = { ... } } end
  W.rec = rec
  W.settings = obj({ DenyUnlistedPlayers = false })
  setmetatable(W.settings, { __index = function(_, k)
    if k == "ConsolePort" then return 8779 end
    if k == "ConsolePassword" then return txt("console-secret") end
    if k == "PlayerProperties" then
      local list = {}
      if W.propsEmpty then return tarray(list) end  -- current builds: empty while the server runs
      for _, r in ipairs(W.registry) do
        list[#list + 1] = { PlayerGuid = txt(r.guid), PlayerFirstJoinName = txt(r.name), PlayerRecentJoinName = txt(r.name),
          PlayerCategory = r.category }
      end
      return tarray(list)
    end
  end })
  local function entry(guid)
    for _, r in ipairs(W.registry) do if r.guid == guid then return r end end
  end
  W.executor = obj({
    -- the reflected guid commands do nothing on the server (their UInt64 does not cross UE4SS); the console's do
    DSKickPlayerGuid = function(_, guid) rec("ReflectedGuidCall", "kick") end,
    DSSetPlayerCategoryGuid = function(_, guid, cat) rec("ReflectedGuidCall", "category") end,
    DSSaveGame = function(_, name) rec("DSSave", name) end,
    DSServerShutdown = function() rec("Shutdown") end,
    DSSetDenyUnlisted = function(_, v) rec("DenyUnlisted", v) W.settings.DenyUnlistedPlayers = v == "true" end,
  })
  W.gm = obj({
    ServerSaveGame = function() rec("Save", "") end,
    ServerSaveGameName = function(_, name) rec("Save", name) end,
  })
  W.gps = obj({
    BeginDeferredActorSpawnFromClass = function(_, ctx, cls, xf)
      local a = obj({ cls = cls, at = xf.Translation })
      return a
    end,
    FinishSpawningActor = function(_, a) W.spawned[#W.spawned + 1] = a return a end,
  })
  W.ktl = obj({ Conv_StringToText = function(_, s) return { text = s } end })
  W.ksl = obj({ GetEngineVersion = function() return "4.27.2" end })
  W.projectSettings = obj({ ProjectVersion = "1.45.1.0" })
  W.itemBase = obj({})
  function W.add_player(guid, name, opts)
    opts = opts or {}
    W.registry[#W.registry + 1] = { guid = guid, name = name, category = opts.category or 1 }
    local addr = 0x10000 * (#W.pcs + 1)
    local pawn = obj({ Dying = false, at = { X = 10, Y = 20, Z = 30 } })
    pawn.K2_GetActorLocation = function() return pawn.at end
    pawn.K2_GetActorRotation = function() return { Pitch = 0, Yaw = 0, Roll = 0 } end
    pawn.K2_TeleportTo = function(_, loc) rec("Teleport", guid, loc.X, loc.Y, loc.Z) pawn.at = loc return true end
    pawn.GetActorForwardVector = function() return { X = 1, Y = 0, Z = 0 } end
    pawn.GetActorUpVector = function() return { X = 0, Y = 0, Z = 1 } end
    local pc = obj({
      guid = guid,
      PlayerState = obj({ Ping = 10, Platform = opts.platform or 1, GetPlayerName = function() return txt(name) end,
        GetAddress = function() return addr end }),
      Pawn = pawn,
      GetPlayerNetworkAddress = function() return txt(opts.addr or "10.0.0.5:51234") end,
      ClientEnqueueNotification = function(_, data) rec("Notify", guid, data.TagText.text) end,
      -- the client moves itself; the server copy follows one replication later (the next tick)
      ClientSetLocation = function(_, loc) rec("ClientSetLocation", guid, loc.X, loc.Y, loc.Z)
        if not opts.stuck then W.pending[#W.pending + 1] = function() pawn.at = loc end end end,
    })
    W.netIds[addr + 0x2D8] = opts.netId
    local slots, items = {}, {}
    for _, name in ipairs({ "Aux Slot Right", "Printer Slot", "Item Slot 1", "Item Slot 2", "Item Slot 3", "Item Slot 4",
      "Item Slot 5", "Item Slot 6", "Item Slot 7", "Item Slot 8", "tetherslot" }) do
      slots[#slots + 1] = { Name = txt(name) }
    end
    local sc = obj({
      Slots = { ForEach = function(_, fn) for i, sl in ipairs(slots) do fn(i, { get = function() return sl end }) end end },
      GetSlotItem = function(_, ref) return items[ref.SlotName] end,
      SpawnItemTypeInSlot = function(_, ref, cls, full)
        if opts.slotRefuses then return false end
        rec("SlotSpawn", guid, ref.SlotName, cls, full)
        items[ref.SlotName] = obj({ ItemComponent = obj({ ItemType = cls }) })
        return true
      end,
      ReleaseItem = function(_, ref, item, newOwner, fromTool, force, physics)
        if opts.releaseRefuses then return end
        if items[ref.SlotName] == item then
          items[ref.SlotName] = nil
          rec("SlotRelease", guid, ref.SlotName, item.ItemComponent.ItemType, physics)
        end
      end,
    })
    local backpack = obj({ GetComponentByClass = function(_, cls) return cls == W.slotsClass and sc or nil end })
    for i = 1, opts.filled or 0 do items["Item Slot " .. i] = obj({}) end
    pawn.GetBackpack = function() return backpack end
    W.pcs[#W.pcs + 1] = pc
    return pc, pawn
  end
  function W.has_pc(guid)
    for _, pc in ipairs(W.pcs) do if pc.guid == guid then return true end end
    return false
  end
  function W.remove_pc(guid)
    local keep = {}
    for _, pc in ipairs(W.pcs) do if pc.guid ~= guid then keep[#keep + 1] = pc end end
    W.pcs = keep
  end
  function W.add_item(path, name, opts)
    opts = opts or {}
    local pickup = opts.noPickup and obj({ IsValid = function() return false end }) or obj({ name = "Pickup_" .. name })
    local cdo = { Name = txt(name), Description = txt(opts.desc or ""), PickupActor = pickup }
    local cls = obj({
      IsClass = function() return true end,
      IsChildOf = function(_, base) return base == W.itemBase end,
      GetCDO = function() return cdo end,
      GetFullName = function() return "BlueprintGeneratedClass " .. path end,
    })
    W.classes[#W.classes + 1] = cls
    return cls
  end
  W.env = {
    FName = function(n) return n end,
    FindFirstOf = function(name)
      if name == "AstroGameMode" then return W.gm end
      if name == "AstroServerCommExecutor" then return W.executor end
    end,
    FindAllOf = function(name) if name == "AstroPlayerController" then return W.pcs end end,
    StaticFindObject = function(path)
      if path == "/Script/Astro.Default__AstroServerSettings" then return W.settings end
      if path == "/Script/Astro.ItemType" then return W.itemBase end
      if path == "/Script/Engine.PlayerState" then
        return obj({ ForEachProperty = function(_, fn)
          fn(obj({ GetFName = function() return txt("PlayerNamePrivate") end, GetOffset_Internal = function() return 0x388 end }))
          fn(obj({ GetFName = function() return txt("UniqueId") end, GetOffset_Internal = function() return 0x2D8 end }))
        end })
      end
      if path == "/Script/Engine.Default__GameplayStatics" then return W.gps end
      if path == "/Script/Astro.SlotsComponent" then return W.slotsClass end
      if path == "/Script/Engine.Default__KismetTextLibrary" then return W.ktl end
      if path == "/Script/Engine.Default__KismetSystemLibrary" then return W.ksl end
      if path == "/Script/EngineSettings.Default__GeneralProjectSettings" then return W.projectSettings end
    end,
    ForEachUObject = function(fn)
      fn(obj({ IsClass = function() return false end }))
      for _, c in ipairs(W.classes) do fn(c) end
    end,
    now_ms = function() return W.now end,
    -- the server console: DSListPlayers answers from W.registry one call after the start (off-thread in the DLL)
    unique_net_id = function(addr) W.netReads = (W.netReads or 0) + 1 return W.netIds[addr] end,
    request_exit = function() rec("RequestExit") return true end,
    exit_now = function() rec("ExitNow") end,
    console_start = function(host, port, pw, cmd, timeoutMs)
      if W.consoleBusy then return 0 end
      W.consoleQueries[#W.consoleQueries + 1] = { host = host, port = port, pw = pw, cmd = cmd, timeoutMs = timeoutMs }
      W.consoleId = (W.consoleId or 0) + 1
      W.consolePending = W.consoleId
      W.consoleCmd = cmd
      return W.consoleId
    end,
    console_take = function(id)
      if id ~= W.consolePending then return nil end
      W.consolePending = nil
      if W.consoleDown then return false, "console refused the connection" end
      local kick = W.consoleCmd:match("^DSKickPlayerGuid (%d+)$")
      if kick then
        rec("Kick", kick)
        if not W.ignoreKick then W.remove_pc(kick) end
        return false, "console answer is not JSON"  -- the server answers with a text line
      end
      if W.consoleCmd:match("^DSSetPlayerCategoryGuid ") then
        rec("ReflectedGuidCall", "console-guid-category")  -- the server ignores this form
        return false, "console sent no answer"
      end
      local name, cat = W.consoleCmd:match('^DSSetPlayerCategoryForPlayerName "(.-)" (%a+)$')
      if name then
        local hit
        for _, r in ipairs(W.registry) do if r.name == name and r.guid ~= "" then hit = r end end
        if hit and hit.category == game.CATEGORY.Owner then
          return true, json.encode({ _message = "attempt to change owner category", status = false })
        end
        rec("SetCategory", name, cat)
        if W.ignoreCategory then return true, json.encode({ _message = "ok", status = true }) end
        if hit then
          hit.category = game.CATEGORY[cat]
        else
          local only
          for _, r in ipairs(W.registry) do if r.name == name and r.guid == "" then only = r end end
          if only then only.category = game.CATEGORY[cat]
          else W.registry[#W.registry + 1] = { guid = "", name = name, category = game.CATEGORY[cat] } end
        end
        return true, json.encode({ _message = "added first join: player=" .. name, status = true })
      end
      local list = {}
      for _, r in ipairs(W.registry) do
        list[#list + 1] = { playerGuid = r.guid, playerCategory = game.CATEGORY_NAME[r.category], playerName = r.name,
          inGame = W.has_pc(r.guid), index = #list }
      end
      return true, json.encode({ playerInfo = list })
    end,
    now_us = function() return W.now * 1000 end,
    now_epoch = function() return W.epoch or os.time() end,
  }
  W.fs = {
    read = function(p)
      if W.unreadable and W.unreadable[p] then return nil, p .. ": Permission denied", 13 end
      return W.files[p]
    end,
    write = function(p, s)
      if W.readOnly then return false, p .. ": Permission denied" end
      W.files[p] = s
      return true
    end,
  }
  return W
end

local function events_sink()
  local E = { list = {} }
  for _, name in ipairs({ "player_connected", "player_disconnected", "player_death" }) do
    E[name] = function(_, data) E.list[#E.list + 1] = { type = name, data = data } return true end
  end
  return E
end

local function new(W)
  local logs = {}
  local log = { info = function(_, ...) logs[#logs + 1] = string.format(...) end }
  log.warn, log.error, log.debug = log.info, log.info, log.info
  return game.new(W.env, log, { mod_dir = "/mod", fs = W.fs }), logs
end

-- Runs game ticks for ms milliseconds of fake time (console roster reads, delayed kicks, confirmations).
local function settle(g, W, ms)
  local stop = W.now + ms
  while W.now < stop do
    W.now = W.now + 100
    g:tick(W.now)
  end
end

local function calls(W, name)
  local out = {}
  for _, c in ipairs(W.calls) do if c.name == name then out[#out + 1] = c.args end end
  return out
end

t.test("testReachability is the real in-process state (world loaded or not)", function()
  local W = world()
  local g = new(W)
  t.deep(g:reachability(), { ok = true, value = { connectable = true } })
  local W2 = world()
  W2.env.FindFirstOf = function() return nil end
  local g2 = new(W2)
  local r = g2:reachability()
  t.eq(r.value.connectable, false)
  t.ok(r.value.reason:find("not loaded", 1, true))
end)

t.test("getPlayers: the registry guid is the gameId, name, platform, IP and ping from the connection", function()
  local W = world()
  W.add_player(G1, "Alice")
  W.add_player(G2, "Bob", { platform = 2, addr = "[::ffff:10.0.0.6]:7777" })
  W.pcs[#W.pcs + 1] = obj({ PlayerState = obj({ GetPlayerName = function() return txt("NoEntry") end }) })
  local g = new(W)
  local r = g:list_players()
  t.eq(#r.value, 2, "a controller without a registry entry is not listed yet")
  t.deep(r.value[1], { gameId = G1, name = "Alice", platform = "steam", ip = "10.0.0.5", ping = 40 })
  t.eq(r.value[2].platform, "xbox")
  t.eq(r.value[2].ip, "::ffff:10.0.0.6")
  t.eq(r.value[1].steamId, nil, "the guid is never passed off as a SteamID64")
end)

t.test("getPlayer: offline answers a failure, online the same record", function()
  local W = world()
  W.add_player(G1, "Alice")
  local g = new(W)
  t.eq(g:get_player({ gameId = G1 }).value.name, "Alice")
  t.eq(g:get_player({ gameId = G2 }).ok, false)
end)

t.test("teleport: the client is moved, and the answer waits for the server's read-back", function()
  local W = world()
  local _, pawn = W.add_player(G1, "Alice")
  local g = new(W)
  t.deep(g:get_player_location({ gameId = G1 }).value, { x = 10, y = 20, z = 30 })
  local got
  t.eq(g:teleport_player({ gameId = G1, x = 100, y = 200, z = 300 }, function(r) got = r end), nil, "answers later")
  t.deep(calls(W, "ClientSetLocation")[1], { G1, 100, 200, 300 })
  t.eq(got, nil, "not before the server sees the move")
  for _, f in ipairs(W.pending) do f() end
  W.pending = {}
  g:tick(100)
  t.eq(got.ok, true)
  t.deep(pawn.at, { X = 100, Y = 200, Z = 300 })
  W.remove_pc(G1)
  t.deep(g:get_player_location({ gameId = G1 }).value, { x = 100, y = 200, z = 300 })
  t.eq(g:teleport_player({ gameId = G1, x = 1, y = 2, z = 3 }).ok, false)
end)

t.test("teleport: a player who never arrives is a failure at the deadline, never success", function()
  local W = world()
  W.add_player(G1, "Alice", { stuck = true })
  local g = new(W)
  local got
  g:teleport_player({ gameId = G1, x = 5000, y = 0, z = 0 }, function(r) got = r end)
  W.now = (W.now or 0) + 1000
  g:tick(W.now)
  t.eq(got, nil)
  W.now = W.now + 5000
  g:tick(W.now)
  t.eq(got.ok, false)
  t.eq(got.reason, "teleport failed: the player did not arrive")
end)

t.test("sendMessage: a notification to everyone or to the recipient only, with the sender prefix", function()
  local W = world()
  W.add_player(G1, "Alice")
  W.add_player(G2, "Bob")
  local g = new(W)
  t.eq(g:send_message({ message = "hello all", senderName = "Takaro" }).ok, true)
  t.deep(calls(W, "Notify"), { { G1, "Takaro: hello all" }, { G2, "Takaro: hello all" } })
  W.calls = {}
  t.eq(g:send_message({ message = "just you", recipientGameId = G2 }).ok, true)
  t.deep(calls(W, "Notify"), { { G2, "just you" } })
  t.eq(g:send_message({ message = "x", recipientGameId = "1048576000000009" }).ok, false)
end)

t.test("kick: the reason is shown first, DSKickPlayerGuid follows 2 s later, then Takaro gets the answer", function()
  local W = world()
  W.add_player(G1, "Alice")
  local g = new(W)
  local answer
  t.eq(g:kick_player({ gameId = G1, reason = "afk" }, function(r) answer = r end), nil, "answer comes later")
  t.deep(calls(W, "Notify")[1], { G1, "You are kicked: afk" })
  settle(g, W, 1000)
  t.eq(#calls(W, "Kick"), 0)
  settle(g, W, 1500)
  t.deep(calls(W, "Kick"), { { G1 } }, "through the server console")
  t.eq(#calls(W, "ReflectedGuidCall"), 0)
  t.deep(answer, { ok = true }, "after the player has left")
  t.eq(g:kick_player({ gameId = G1 }).ok, false, "offline")
end)

t.test("kick: a player who stays connected is a failure, never success", function()
  local W = world()
  W.add_player(G1, "Alice")
  W.ignoreKick = true
  local g = new(W)
  local answer
  g:kick_player({ gameId = G1, reason = "afk" }, function(r) answer = r end)
  settle(g, W, 4000)
  t.eq(answer, nil, "still waiting for the player to leave")
  settle(g, W, 5000)
  t.deep(answer, { ok = false, reason = "kick failed: the player is still connected" })
end)

t.test("ban: Blacklisted in the server registry, confirmed by the console, then kicked; unban works offline", function()
  local W = world()
  W.add_player(G1, "Alice")
  local g = new(W)
  settle(g, W, 200)
  local answer
  t.eq(g:ban_player({ gameId = G1, reason = "grief", expiresAt = "2099-01-01T00:00:00.000Z" }, function(r) answer = r end),
    nil, "the answer waits for the console to confirm the category")
  settle(g, W, 200)
  t.deep(calls(W, "SetCategory")[1], { "Alice", "Blacklisted" }, "by name: the server's guid form does nothing")
  t.eq(answer, nil)
  settle(g, W, 3000)
  t.deep(calls(W, "Kick"), { { G1 } })
  t.deep(answer, { ok = true })
  t.deep(g:list_bans().value, { { player = { gameId = G1, name = "Alice" }, reason = "grief",
    expiresAt = "2099-01-01T00:00:00.000Z" } })
  t.ok(W.files["/mod/takaro-bans.json"]:find("grief", 1, true), "reason kept on disk")
  local unban
  t.eq(g:unban_player({ gameId = G1 }, function(r) unban = r end), nil)
  settle(g, W, 200)
  t.deep(calls(W, "SetCategory")[2], { "Alice", "Unlisted" })
  settle(g, W, 1500)
  t.deep(unban, { ok = true })
  t.deep(g:list_bans().value, {})
end)

t.test("ban: the server owner is refused at once (the game will not change the owner's category)", function()
  local W = world()
  W.add_player(G1, "Alice", { category = game.CATEGORY.Owner })
  local g = new(W)
  settle(g, W, 200)
  local r = g:ban_player({ gameId = G1, reason = "x" }, function() error("no late answer") end)
  t.deep(r, { ok = false, reason = "ban failed: the server owner cannot be banned (OwnerName in AstroServerSettings.ini)" })
  settle(g, W, 200)
  t.eq(#calls(W, "SetCategory"), 0)
end)

t.test("ban of a player the server knows only by guid: by the name Takaro sends, applied at join", function()
  local W = world()
  W.registry[1] = { guid = G2, name = "", category = game.CATEGORY.Pending }
  local g = new(W)
  settle(g, W, 200)
  local answer
  g:ban_player({ gameId = G2, name = "Bob", reason = "x" }, function(r) answer = r end)
  settle(g, W, 1500)
  t.deep(answer, { ok = true })
  t.deep(calls(W, "SetCategory")[1], { "Bob", "Blacklisted" })
  t.eq(g:is_banned(G2), true, "the name entry is what the server applies")
  t.deep(g:list_bans().value, { { player = { gameId = G2, name = "Bob" }, reason = "x" } })
  local unban
  g:unban_player({ gameId = G2 }, function(r) unban = r end)
  settle(g, W, 1500)
  t.deep(unban, { ok = true })
  t.eq(g:is_banned(G2), false)
  t.deep(g:list_bans().value, {})
end)

t.test("ban of an offline player only changes the category; a guid that is not a number is refused", function()
  local W = world()
  W.registry[1] = { guid = G2, name = "Bob", category = 1 }
  local g = new(W)
  local answer
  t.eq(g:ban_player({ gameId = G2, reason = "x" }, function(r) answer = r end), nil)
  settle(g, W, 1500)
  t.deep(answer, { ok = true })
  t.eq(#calls(W, "Kick"), 0)
  t.eq(W.registry[1].category, game.CATEGORY.Blacklisted)
  t.eq(g:ban_player({ gameId = "steam:7656" }).ok, false)
end)

t.test("a ban the server does not confirm answers a failure, never success", function()
  local W = world()
  W.registry[1] = { guid = G2, name = "Bob", category = 1 }
  W.ignoreCategory = true
  local g = new(W)
  local answer
  g:ban_player({ gameId = G2, reason = "x" }, function(r) answer = r end)
  settle(g, W, 8000)
  t.eq(answer.ok, false)
  t.ok(answer.reason:find("did not confirm", 1, true), answer.reason)
end)

t.test("a Steam player whose platform reads 0 still sends the SteamID64 from the net id", function()
  local W = world()
  W.add_player(G1, "Alice", { platform = 0, netId = "76561190000000001" })
  local g = new(W)
  local p = g:list_players().value[1]
  t.eq(p.steamId, "76561190000000001")
  t.eq(p.platform, "steam")
end)

t.test("a Steam player's SteamID64 comes from the engine net id; other ids and platforms send none", function()
  local W = world()
  W.add_player(G1, "Alice", { netId = "76561190000000001" })
  W.add_player(G2, "Bob", { platform = 2, netId = "76561190000000002" })
  local g, logs = new(W)
  local list = g:list_players().value
  t.eq(list[1].steamId, "76561190000000001")
  t.eq(list[2].steamId, nil, "only Steam players carry a steamId")
  g:list_players()
  t.eq(W.netReads, 1, "read once per player")
  local W2 = world()
  W2.add_player(G1, "Carol", { netId = "E3915716199862B6" })
  local g2, logs2 = new(W2)
  for _ = 1, 12 do t.eq(g2:list_players().value[1].steamId, nil) end
  t.eq(W2.netReads, 10, "a non-Steam id is retried, then given up")
  local warned = 0
  for _, l in ipairs(logs2) do if tostring(l):find("not a SteamID64", 1, true) then warned = warned + 1 end end
  t.eq(warned, 1)
end)

t.test("current builds: the console roster identifies players while PlayerProperties stays empty", function()
  local W = world()
  W.propsEmpty = true
  W.add_player(G1, "Alice")
  local g = new(W)
  t.deep(g:list_players().value, {}, "no guid before the first console read")
  settle(g, W, 200)
  local q = W.consoleQueries[1]
  t.eq(q.cmd, "DSListPlayers")
  t.eq(q.port, 8779)
  t.eq(q.host, "", "the DLL picks the bound address")
  local list = g:list_players().value
  t.eq(#list, 1)
  t.eq(list[1].gameId, G1)
  t.eq(list[1].name, "Alice")
end)

t.test("console down: identity falls back to PlayerProperties and the failure is logged once", function()
  local W = world()
  W.consoleDown = true
  W.add_player(G1, "Alice")
  local g, logs = new(W)
  settle(g, W, 3000)
  t.eq(g:list_players().value[1].gameId, G1)
  local n = 0
  for _, l in ipairs(logs) do if tostring(l):find("console refused", 1, true) then n = n + 1 end end
  t.eq(n, 1)
end)

t.test("listBans includes bans set outside Takaro (the game's own blacklist)", function()
  local W = world()
  W.registry[1] = { guid = G2, name = "Bob", category = 2 }
  local g = new(W)
  t.deep(g:list_bans().value, { { player = { gameId = G2, name = "Bob" } } })
end)

t.test("a timed ban is lifted by the connector when expiresAt passes", function()
  local W = world()
  W.registry[1] = { guid = G2, name = "Bob", category = 1 }
  W.epoch = game.iso_to_epoch("2025-12-31T00:00:00Z")
  local g = new(W)
  g:ban_player({ gameId = G2, reason = "x", expiresAt = "2026-01-01T00:00:00Z" })
  settle(g, W, 1500)
  g:expire_bans(game.iso_to_epoch("2025-12-31T23:59:00Z"))
  t.eq(W.registry[1].category, game.CATEGORY.Blacklisted)
  g:expire_bans(game.iso_to_epoch("2026-01-01T00:00:01Z"))
  settle(g, W, 300)
  t.eq(W.registry[1].category, game.CATEGORY.Unlisted)
end)

t.test("dates: ISO 8601 with offsets and Takaro's year-3021 permanent ban, without os.time", function()
  t.eq(game.iso_to_epoch("1970-01-01T00:00:00Z"), 0)
  t.eq(game.iso_to_epoch("2026-01-01T00:00:00.000Z"), 1767225600)
  t.eq(game.iso_to_epoch("2026-01-01T05:00:00+05:00"), 1767225600, "the offset is honoured")
  t.eq(game.iso_to_epoch("3021-01-01T00:00:00.000Z"), 33166368000, "past year 3000 (Windows os.time ends there)")
  t.eq(game.iso_to_epoch("2026-13-45T00:00:00Z"), nil)
  t.eq(game.iso_to_epoch("tomorrow"), nil)
  t.eq(game.iso_to_epoch(""), nil)
  t.eq(game.iso_to_epoch(12345), nil)
end)

t.test("a Takaro permanent ban (year 3021) never holds up the expiry of other timed bans", function()
  local W = world()
  W.epoch = game.iso_to_epoch("2026-06-01T00:00:00Z")
  local ids = { "1048576000000011", "1048576000000012", "1048576000000013", "1048576000000014" }
  for i, id in ipairs(ids) do W.registry[i] = { guid = id, name = "P" .. i, category = 1 } end
  local g = new(W)
  settle(g, W, 200)
  g:ban_player({ gameId = ids[1], reason = "perm", expiresAt = "3021-01-01T00:00:00.000Z" })
  for i = 2, 4 do g:ban_player({ gameId = ids[i], reason = "timed", expiresAt = "2026-06-01T00:01:00Z" }) end
  settle(g, W, 1500)
  for i = 1, 4 do t.eq(W.registry[i].category, game.CATEGORY.Blacklisted) end
  W.epoch = game.iso_to_epoch("2026-06-01T00:02:00Z")
  g:expire_bans(W.epoch)
  settle(g, W, 1500)
  t.eq(W.registry[1].category, game.CATEGORY.Blacklisted, "the year-3021 ban stays")
  for i = 2, 4 do t.eq(W.registry[i].category, game.CATEGORY.Unlisted, "timed ban " .. i .. " lifted") end
end)

t.test("a ban whose expiresAt already passed applies nothing; an unreadable expiresAt is refused", function()
  local W = world()
  W.epoch = game.iso_to_epoch("2026-06-01T00:00:00Z")
  W.registry[1] = { guid = G2, name = "Bob", category = 1 }
  local g = new(W)
  settle(g, W, 200)
  local r = g:ban_player({ gameId = G2, reason = "x", expiresAt = "2026-05-31T23:00:00Z" })
  t.eq(r.ok, true)
  t.eq(#calls(W, "SetCategory"), 0)
  r = g:ban_player({ gameId = G2, reason = "x", expiresAt = "2026-13-45T00:00:00Z" })
  t.eq(r.ok, false)
  t.ok(r.reason:find("^invalid_args"), r.reason)
  t.eq(#calls(W, "SetCategory"), 0)
  t.eq(W.registry[1].category, game.CATEGORY.Unlisted)
end)

t.test("ban and unban give an Admin or Whitelisted player their category back (unban and expiry)", function()
  local W = world()
  W.epoch = game.iso_to_epoch("2026-06-01T00:00:00Z")
  W.registry[1] = { guid = G1, name = "Alice", category = game.CATEGORY.Admin }
  W.registry[2] = { guid = G2, name = "Bob", category = game.CATEGORY.Whitelisted }
  local g = new(W)
  settle(g, W, 200)
  local a1, a2
  g:ban_player({ gameId = G1, reason = "x" }, function(r) a1 = r end)
  g:ban_player({ gameId = G2, reason = "x", expiresAt = "2026-06-01T00:01:00Z" }, function(r) a2 = r end)
  settle(g, W, 1500)
  t.deep(a1, { ok = true })
  t.deep(a2, { ok = true })
  t.eq(W.registry[1].category, game.CATEGORY.Blacklisted)
  -- banned again while banned: the category from before the first ban is kept
  g:ban_player({ gameId = G1, reason = "again" })
  settle(g, W, 1500)
  local u
  g:unban_player({ gameId = G1 }, function(r) u = r end)
  settle(g, W, 1500)
  t.deep(u, { ok = true })
  t.eq(W.registry[1].category, game.CATEGORY.Admin, "Admin again after the unban")
  g:expire_bans(game.iso_to_epoch("2026-06-01T00:02:00Z"))
  settle(g, W, 1500)
  t.eq(W.registry[2].category, game.CATEGORY.Whitelisted, "Whitelisted again after the timed ban ended")
  t.deep(g:list_bans().value, {})
  -- unban of an Admin who is not banned changes nothing
  g:unban_player({ gameId = G1 })
  settle(g, W, 1500)
  t.eq(W.registry[1].category, game.CATEGORY.Admin)
end)

t.test("an unreadable takaro-bans.json is copied aside and never overwritten; bans answer errors until fixed", function()
  local W = world()
  W.registry[1] = { guid = G2, name = "Bob", category = 2 }
  W.files["/mod/takaro-bans.json"] = '{"bans":{"' .. G2 .. '":{"reason":"grief","expiresAt":"2099'
  local g, logs = new(W)
  settle(g, W, 200)
  local r = g:ban_player({ gameId = G1, name = "Alice", reason = "x" })
  t.eq(r.ok, false)
  t.ok(r.reason:find("takaro-bans.json", 1, true), r.reason)
  t.eq(g:unban_player({ gameId = G2 }).ok, false)
  t.eq(g:list_bans().ok, false, "never [] or a list without the expiries")
  t.eq(#calls(W, "SetCategory"), 0)
  t.eq(W.files["/mod/takaro-bans.json"], '{"bans":{"' .. G2 .. '":{"reason":"grief","expiresAt":"2099', "file untouched")
  local copies = 0
  for p, text in pairs(W.files) do
    if p:find("takaro-bans.json.unreadable-", 1, true) and text:find("grief", 1, true) then copies = copies + 1 end
  end
  t.eq(copies, 1, "one copy aside")
  -- a file that cannot be read at all (not missing) is refused too
  local W2 = world()
  W2.unreadable = { ["/mod/takaro-bans.json"] = true }
  W2.registry[1] = { guid = G2, name = "Bob", category = 1 }
  local g2 = new(W2)
  settle(g2, W2, 200)
  t.eq(g2:ban_player({ gameId = G2, reason = "x" }).ok, false)
  t.eq(g2:list_bans().ok, false)
end)

t.test("a ban that cannot be saved answers an error and changes nothing in the game", function()
  local W = world()
  W.registry[1] = { guid = G2, name = "Bob", category = 1 }
  local g = new(W)
  settle(g, W, 200)
  W.readOnly = true
  local r = g:ban_player({ gameId = G2, reason = "x", expiresAt = "2099-01-01T00:00:00Z" })
  t.eq(r.ok, false)
  t.ok(r.reason:find("cannot write", 1, true), r.reason)
  settle(g, W, 1500)
  t.eq(#calls(W, "SetCategory"), 0)
  t.eq(W.registry[1].category, game.CATEGORY.Unlisted)
end)

t.test("listBans before the server's player list was read answers an error, never []", function()
  local W = world()
  W.propsEmpty = true
  W.registry[1] = { guid = G2, name = "Bob", category = 2 }
  local g = new(W)
  local r = g:list_bans()
  t.eq(r.ok, false)
  t.ok(r.reason:find("not read yet", 1, true), r.reason)
  settle(g, W, 200)
  t.deep(g:list_bans().value, { { player = { gameId = G2, name = "Bob" } } })
end)

t.test("events: connect/disconnect from the controller poll, a banned join is kicked not announced", function()
  local W = world()
  local g = new(W)
  local E = events_sink()
  g:start_events(E)
  W.add_player(G1, "Alice")
  W.now = 1000
  g:tick(W.now)
  t.eq(#E.list, 1)
  t.eq(E.list[1].type, "player_connected")
  t.eq(E.list[1].data.gameId, G1)
  W.now = 2000
  g:tick(W.now)
  t.eq(#E.list, 1, "no duplicate connect")
  W.remove_pc(G1)
  W.now = 3000
  g:tick(W.now)
  t.eq(E.list[2].type, "player_disconnected")
  W.add_player(G2, "Bob", { category = 2 })
  W.now = 4000
  g:tick(W.now)
  t.eq(#E.list, 2, "banned player not announced")
  settle(g, W, 300)
  t.deep(calls(W, "Kick"), { { G2 } })
end)

t.test("events: players online at start are not re-announced", function()
  local W = world()
  W.add_player(G1, "Alice")
  local g = new(W)
  local E = events_sink()
  g:start_events(E)
  W.now = 1000
  g:tick(W.now)
  t.eq(#E.list, 0)
end)

t.test("events: a death is reported once with the position, again after a respawn", function()
  local W = world()
  local _, pawn = W.add_player(G1, "Alice")
  local g = new(W)
  local E = events_sink()
  g:start_events(E)
  W.now = 1000
  g:tick(W.now)
  pawn.Dying = true
  W.now = 2000
  g:tick(W.now)
  W.now = 3000
  g:tick(W.now)
  local deaths = {}
  for _, e in ipairs(E.list) do if e.type == "player_death" then deaths[#deaths + 1] = e end end
  t.eq(#deaths, 1)
  t.deep(deaths[1].data.position, { x = 10, y = 20, z = 30 })
  pawn.Dying = false
  W.now = 4000
  g:tick(W.now)
  pawn.Dying = true
  W.now = 5000
  g:tick(W.now)
  deaths = 0
  for _, e in ipairs(E.list) do if e.type == "player_death" then deaths = deaths + 1 end end
  t.eq(deaths, 2)
end)

t.test("catalogue: item types with a display name and a pickup actor, glitch names and duplicates left out", function()
  local W = world()
  W.add_item("/Game/Items/ItemTypes/Minables/Resin.Resin_C", "Resin", { desc = "Organic resource" })
  W.add_item("/Game/Items/ItemTypes/Components/Battery.Battery_C", "Small Battery")
  W.add_item("/Game/U36/Missions/IT_GoldenBattery.IT_GoldenBattery_C", "Small Battery")
  W.add_item("/Game/U36/Planets/IT_MiniPlanet_Resin.IT_MiniPlanet_Resin_C", "Resin", { noPickup = true })
  W.add_item("/Game/Secret/Glitch.Glitch_C", "{(}]]~]]&/-%")
  W.add_item("/Game/Secret/Empty.Empty_C", "")
  local g = new(W)
  t.eq(g:list_items().ok, false, "not ready before the build")
  g:tick(0)
  t.ok(g:catalogs_done())
  local items = g:list_items().value
  t.deep(items, {
    { code = "Battery", name = "Small Battery" },
    { code = "IT_GoldenBattery", name = "Small Battery" },
    { code = "Resin", name = "Resin", description = "Organic resource" },
  })
  for _, it in ipairs(items) do t.ok(not it.name:find("_C$"), "no class names") end
end)

t.test("giveItem fills free backpack item slots with the item type, by code or display name, all or nothing", function()
  local W = world()
  W.add_player(G1, "Alice", { filled = 2 })
  local resin = W.add_item("/Game/Items/ItemTypes/Minables/Resin.Resin_C", "Resin")
  local g = new(W)
  g:tick(0)
  local r = g:give_item({ gameId = G1, item = "Resin", amount = 3 })
  t.eq(r.ok, true)
  local s = calls(W, "SlotSpawn")
  t.eq(#s, 3)
  t.deep({ s[1][2], s[2][2], s[3][2] }, { "Item Slot 3", "Item Slot 4", "Item Slot 5" }, "free item slots in order")
  t.eq(s[1][3], resin, "the item type itself, not a shared pickup actor")
  t.eq(s[1][4], true, "a full unit")
  t.eq(#W.spawned, 0, "nothing dropped into the world")
  t.eq(g:give_item({ gameId = G1, item = "resin", amount = 1 }).ok, true, "display name, any case")
  local over = g:give_item({ gameId = G1, item = "Resin", amount = 4 })
  t.eq(over.ok, true, "units that do not fit drop next to the player")
  t.eq(over.value, "gave 4 x Resin (Resin) to " .. G1 .. ": 1 in the backpack, 3 dropped next to the player (backpack full)")
  local rel = calls(W, "SlotRelease")
  t.eq(#rel, 3)
  for _, r in ipairs(rel) do t.eq(r[2], "Item Slot 8", "dropped from the last free slot") t.eq(r[3], resin) end
  t.eq(#calls(W, "SlotSpawn"), 8)
  t.eq(g:give_item({ gameId = G1, item = "Resin", amount = 1 }).ok, true, "the drop slot is free again")
  local full = g:give_item({ gameId = G1, item = "Resin", amount = 1 })
  t.eq(full.ok, false)
  t.eq(full.reason, "the backpack has no free item slot for 1 x Resin; nothing was given")
  t.eq(#calls(W, "SlotSpawn"), 9, "nothing when no slot is free")
  t.eq(g:give_item({ gameId = G1, item = "Nope", amount = 1 }).ok, false)
  t.eq(g:give_item({ gameId = G2, item = "Resin", amount = 1 }).ok, false, "offline")
  local W2 = world()
  W2.add_player(G1, "Bob", { slotRefuses = true })
  W2.add_item("/Game/Items/ItemTypes/Minables/Resin.Resin_C", "Resin")
  local g2 = new(W2)
  g2:tick(0)
  local refused = g2:give_item({ gameId = G1, item = "Resin", amount = 1 })
  t.eq(refused.ok, false, "a slot that does not take the item is a failure, never success")
  t.eq(refused.reason, "the backpack did not take Resin after 0 of 1")
end)

t.test("giveItem: a drop the game does not release fails with the count given so far; too many drops give nothing", function()
  local W = world()
  W.add_player(G1, "Alice", { filled = 6, releaseRefuses = true })
  W.add_item("/Game/Items/ItemTypes/Minables/Resin.Resin_C", "Resin")
  local g = new(W)
  g:tick(0)
  local r = g:give_item({ gameId = G1, item = "Resin", amount = 3 })
  t.eq(r.ok, false)
  t.eq(r.reason, "could not drop Resin next to the player after 1 of 3")
  local W2 = world()
  W2.add_player(G1, "Bob")
  W2.add_item("/Game/Items/ItemTypes/Minables/Resin.Resin_C", "Resin")
  local g2 = new(W2)
  g2:tick(0)
  local big = g2:give_item({ gameId = G1, item = "Resin", amount = 108 })
  t.eq(big.ok, false)
  t.eq(big.reason, "108 x Resin needs 101 drops next to the player, more than 100 at once; nothing was given")
  t.eq(#calls(W2, "SlotSpawn"), 0)
end)

t.test("getPlayerInventory counts the items attached under the backpack, nested contents included", function()
  local W = world()
  local _, pawn = W.add_player(G1, "Alice")
  local resin = W.add_item("/Game/Items/ItemTypes/Minables/Resin.Resin_C", "Resin")
  local battery = W.add_item("/Game/Items/ItemTypes/Components/Battery.Battery_C", "Small Battery")
  local function actor(cls, children)
    return obj({ ItemComponent = cls and obj({ ItemType = cls }) or nil,
      -- UE4SS fills out-param arrays with wrappers that need :get() (the first child stays bare)
      GetAttachedActors = function(_, arr)
        for i, c in ipairs(children or {}) do arr[i] = i == 1 and c or { get = function() return c end } end
      end })
  end
  local canister = actor(battery, { actor(resin), actor(resin) })
  local backpack = actor(nil, { actor(resin), canister, actor(nil) })
  pawn.GetBackpack = function() return backpack end
  local g = new(W)
  g:tick(0)
  t.deep(g:get_player_inventory({ gameId = G1 }).value, {
    { code = "Battery", name = "Small Battery", amount = 1 },
    { code = "Resin", name = "Resin", amount = 3 },
  })
  pawn.GetBackpack = function() return nil end
  t.eq(g:get_player_inventory({ gameId = G1 }).ok, false, "no backpack is an error, never []")
  t.eq(g:get_player_inventory({ gameId = G2 }).ok, false)
end)

t.test("executeConsoleCommand: real output from the server's command executor; unknown verbs refused", function()
  local W = world()
  W.add_player(G1, "Alice")
  local g = new(W)
  t.eq(g:execute_command({ command = "listplayers" }).value, "Alice (" .. G1 .. ") steam Unlisted")
  t.eq(g:execute_command({ command = "save" }).value, "save requested; the server writes the save file in a few seconds")
  t.eq(#calls(W, "DSSave"), 0, "DSSaveGame writes nothing on 1.45.1.0; the game mode's save does")
  t.deep(calls(W, "Save")[1], { "" })
  local answer
  t.eq(g:execute_command({ command = "setcategory " .. G1 .. " Whitelisted" }, function(r) answer = r end), nil,
    "answers once the server's player list confirms it")
  settle(g, W, 3000)
  t.eq(W.registry[1].category, game.CATEGORY.Whitelisted)
  t.deep(answer, { ok = true, value = G1 .. " is now Whitelisted" })
  t.eq(g:execute_command({ command = "setcategory x" }).ok, false)
  t.eq(g:execute_command({ command = "denyunlisted true" }).value, "DenyUnlistedPlayers = true")
  local r = g:execute_command({ command = "rm -rf" })
  t.eq(r.ok, false)
  t.ok(r.reason:find("unknown command", 1, true))
end)

t.test("shutdown saves, answers, then requests the exit through the console and ends a server that keeps running", function()
  local W = world()
  local g = new(W)
  local r = g:shutdown()
  t.eq(r.ok, true)
  t.eq(#calls(W, "Save"), 1)
  t.eq(#calls(W, "Shutdown"), 0, "the game's DSServerShutdown does not stop the server")
  t.eq(g:shutdown().value, "the server is already stopping")
  W.now = W.now + 7000; g:tick(W.now)
  t.eq(#calls(W, "RequestExit"), 0, "not before the save has had its time")
  W.now = W.now + 1000; g:tick(W.now)
  t.eq(#calls(W, "RequestExit"), 1)
  W.now = W.now + 89000; g:tick(W.now)
  t.eq(#calls(W, "ExitNow"), 0)
  W.now = W.now + 1000; g:tick(W.now); g:tick(W.now)
  t.eq(#calls(W, "ExitNow"), 1, "ended once when the normal exit did not happen")
  local W2 = world()
  W2.env.request_exit = nil
  t.eq(new(W2):shutdown().ok, false, "no native helper, no success")
end)

t.test("game version from GeneralProjectSettings", function()
  local W = world()
  local g = new(W)
  t.deep(g:game_version(), { ok = true, value = "1.45.1.0" })
end)

t.test("every action function the router calls exists", function()
  for _, fn in ipairs(game.ACTION_FUNCTIONS) do t.eq(type(game.Game[fn]), "function", fn) end
  t.eq(json.encode({}) ~= nil, true)
end)

t.run("game")
