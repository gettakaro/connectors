-- Palworld game adapter against a fake UE4SS world (PalPlayerState, pawns, item containers, static items, PalUtility)
-- and a fake REST API on the native HTTP functions.
local t = require("lib.t")
local json = require("takaro.json")
local util = require("takaro.util")
local game = require("takaro.game")
local rest = require("takaro.rest")
local players = require("takaro.players")

local MOD = "D:/pal/Pal/Binaries/Win64/ue4ss/Mods/TakaroPalworld"
local ROOT = "D:/pal"
local STEAM, STEAM2 = "76561198000000001", "76561198000000002"
local UID, UID2 = "5D94A52B000000000000000000000000", "3F08DD4F000000000000000000000000"
local SETTINGS = 'OptionSettings=(Difficulty=None,AdminPassword="s3cret pw",ServerPassword="",RESTAPIEnabled=True,'
  .. 'RESTAPIPort=8222,RCONEnabled=False)'

local function obj(fields)
  fields = fields or {}
  fields.IsValid = fields.IsValid or function() return true end
  return fields
end
local NAME_INDEX = {}
local function name_index(s)
  local base = game.split_fname(s):lower() -- FNames ignore case
  if not NAME_INDEX[base] then NAME_INDEX[base] = 1000 + #(function() local n = 0 for _ in pairs(NAME_INDEX) do n = n + 1 end return string.rep("x", n) end)() end
  return NAME_INDEX[base]
end
local function fname(s) return { ToString = function() return s end, GetComparisonIndex = function() return name_index(s) end } end
local function guid(hex)
  local function part(i)
    local v = tonumber(hex:sub(i * 8 + 1, i * 8 + 8), 16)
    if v >= 0x80000000 then v = v - 0x100000000 end -- UE4SS gives signed int32
    return v
  end
  return { A = part(0), B = part(1), C = part(2), D = part(3) }
end

-- A fake world: players { [uid] = { name, pos, inventory = { [container] = { {code, n}, ... } } } }
local function world(opts)
  opts = opts or {}
  local w = { calls = {}, hooks = {}, http = {}, httpQueue = {}, nextHttp = 0, clock = 1000, us = 0,
    restAnswers = opts.rest or {}, files = opts.files or {} }
  w.files[ROOT .. "/" .. rest.SETTINGS_FILE] = w.files[ROOT .. "/" .. rest.SETTINGS_FILE] or SETTINGS
  w.gs = obj({
    BroadcastServerNotice = function(_, text) w.calls[#w.calls + 1] = { "notice", text } end,
  })
  w.loaded = opts.loaded ~= false
  w.states, w.pawns = {}, {}
  w.containers = {}
  local function add_player(uid, p)
    local inv = { MyInventoryInfo = {} }
    for i, key in ipairs(game.CONTAINERS) do
      local cid = string.format("%08X%024X", i, 0)
      inv.MyInventoryInfo[key] = { ID = guid(cid) }
      local slots = {}
      for _, it in ipairs((p.inventory or {})[key] or {}) do
        slots[#slots + 1] = { ItemId = { StaticId = fname(it[1]) }, StackCount = it[2] }
      end
      slots[#slots + 1] = { ItemId = { StaticId = fname("None") }, StackCount = 0 }
      w.containers[#w.containers + 1] = obj({ ID = { ID = guid(cid) }, ItemSlotArray = slots })
    end
    w.commonOf = w.commonOf or {}
    w.commonOf[uid] = w.containers[#w.containers - #game.CONTAINERS + 1]
    local addr = 0x1000 + #w.states
    inv.GetAddress = function() return addr end
    w.invByAddr = w.invByAddr or {}
    w.invByAddr[addr] = uid
    local ps
    local pawn = obj({
      K2_GetActorLocation = function() return { X = p.pos[1], Y = p.pos[2], Z = p.pos[3] } end,
    })
    local pc = obj({ Pawn = pawn })
    pawn.GetController = function() return pc end
    ps = obj({ PlayerUId = guid(uid), InventoryData = inv, GetOwner = function() return pc end,
      PlayerNamePrivate = fname(p.name), IsPlayerDead = function() return p.dead == true end })
    pc.PlayerState = ps
    w.states[#w.states + 1] = ps
    w.pawns[uid] = pawn
    return ps
  end
  for uid, p in pairs(opts.players or {}) do add_player(uid, p) end
  w.add_player = add_player
  w.allStates = {}
  for _, ps in ipairs(w.states) do w.allStates[#w.allStates + 1] = ps end
  -- The engine's PlayerState set: present(uid, ...) keeps only those (unknown uids get a bare state, e.g. the
  -- all-zero id of a player who joined and is still loading).
  function w.present(...)
    local keep = {}
    for _, uid in ipairs({ ... }) do keep[uid] = true end
    w.states = {}
    for _, ps in ipairs(w.allStates) do
      if keep[game.guid_hex(ps.PlayerUId)] then w.states[#w.states + 1] = ps; keep[game.guid_hex(ps.PlayerUId)] = nil end
    end
    for uid in pairs(keep) do
      w.states[#w.states + 1] = obj({ PlayerUId = guid(uid), GetOwner = function() return obj({}) end })
    end
  end

  w.spelling = {}
  for _, s in ipairs({ "Wood", "PalSphere", "Head001" }) do w.spelling[s:lower()] = s end
  for _, it in ipairs(opts.items or {}) do w.spelling[game.split_fname(it[1]):lower()] = game.split_fname(it[1]) end
  local items = {}
  for _, it in ipairs(opts.items or {
    { "Wood", nil, 0 }, { "PalSphere", nil, 0 }, { "Head001", nil, 0 }, { "Head001_2", "Head001", 1 },
    { "Head001_3", "Head001", 2 }, { "BlueprintTest", nil, 0 }, { "PalSphere_Debug", nil, 0 }, { "Corn", nil, 0 },
    { "Gasoline", nil, 0 }, { "GunPowder", nil, 0 }, { "GunPowder2", nil, 0 },
    { "FlameThrower", nil, 0 }, { "FlameThrower_2", "FlameThrower", 1 }, { "BossReward", nil, 0 },
    { "IconOnly", nil, 0 }, { "FishingRod_Good", nil, 0 },
  }) do
    items[#items + 1] = obj({ ID = fname(it[1]), ItemBaseName = fname(it[2] or "None"), Rarity = it[3] })
  end
  local texts = opts.texts or {
    ITEM_NAME_Wood = "Wood", ITEM_DESC_Wood = "Material for structures.\nCan be broken down at a <mapObjectName id=|Crusher|/>.",
    ITEM_NAME_PalSphere = "Pal Sphere", ITEM_NAME_Head001 = "Monarch's Crown", ITEM_NAME_PalSphere_Debug = "Pal Sphere",
    ITEM_NAME_Corn = "en Text", ITEM_NAME_Gasoline = "-", ITEM_NAME_GunPowder = "Gunpowder", ITEM_NAME_GunPowder2 = "Gunpowder",
    -- Names ignore case in Unreal: the missing text of FlameThrower_2 comes back in another spelling.
    ITEM_NAME_FlameThrower = "Flamethrower", ITEM_NAME_FlameThrower_2 = "ITEM_NAME_Flamethrower_2",
    ITEM_NAME_BossReward = "<characterName id=|PinkCat|/>'s Plume", ITEM_NAME_IconOnly = "<img src=Rare/>",
    ITEM_NAME_FishingRod_Good = "Fishing Rod_Good",
    PAL_NAME_SheepBall = "Lamball", PAL_NAME_Horus = "Faleris", PAL_NAME_PinkCat = "Cattiva",
    PAL_NAME_PinkKangaroo = "en_text", PAL_NAME_BeardedDragon = "en_text",
    MAPOBJECT_NAME_Crusher = "Crusher Machine", ITEM_DESC_PalSphere = "Made from <itemName id=|Wood|/> at a <thing id=|Some_Thing|/>",
  }
  local lowerTexts = {}
  for k, v in pairs(texts) do lowerTexts[k:lower()] = v end
  local prefix = { [game.TEXT_ITEM_NAME] = "ITEM_NAME_", [game.TEXT_ITEM_DESC] = "ITEM_DESC_",
    [game.TEXT_PAL_NAME] = "PAL_NAME_", [game.TEXT_MAPOBJECT_NAME] = "MAPOBJECT_NAME_" }
  w.textUtil = obj({ GetLocalizedText = function(_, _ctx, cat, id)
    local key = id:ToString()
    local text = key
    if prefix[cat] and key:sub(1, #prefix[cat]) == prefix[cat] then text = lowerTexts[key:lower()] or key end
    return { ToString = function() return text end }
  end })
  w.util = obj({
    Teleport = function(_, target, loc, rot, nocheck, around)
      w.calls[#w.calls + 1] = { "teleport", target, loc.X, loc.Y, loc.Z, nocheck, around }
      return true
    end,
    SendSystemToPlayerChat = function(_, ctx, text, uids)
      local hex = {}
      for i, g in ipairs(uids) do hex[i] = game.guid_hex(g) end
      w.calls[#w.calls + 1] = { "system", text, hex }
    end,
  })

  local rows = {}
  for _, r in ipairs(opts.rows or { "SheepBall", "BOSS_SheepBall", "GYM_Horus_2", "PinkCat", "TestDummy", "SUMMON_X",
    "PinkKangaroo", "BOSS_BeardedDragon" }) do
    rows[#rows + 1] = { get = function() return fname(r) end }
  end
  w.db = obj({ MonsterParameterDataTable = obj({}) })
  w.dtlib = obj({ GetDataTableRowNames = function(_, _dt, out) for i, r in ipairs(rows) do out[i] = r end end })
  local layout = opts.addLayout or game.ADD_ITEM_LAYOUT
  w.addFn = obj({ GetAddress = function() return 0xF00D end, ForEachProperty = function(_, cb)
    for name, off in pairs(layout) do cb({ GetFName = function() return fname(name) end, GetOffset_Internal = function() return off end }) end
  end })
  local byIndex = function(index, number)
    for base, i in pairs(NAME_INDEX) do
      base = w.spelling[base] or base
      if i == index then return number > 0 and (base .. "_" .. (number - 1)) or base end
    end
  end
  w.env = {
    FindFirstOf = function(name)
      if name == game.UE.GameState and w.loaded then return w.gs end
      if name == game.UE.CharacterDatabase then return w.db end
    end,
    FindAllOf = function(name)
      if name == game.UE.PlayerState then return w.states end
      if name == game.UE.ItemContainer then return w.containers end
      if name == game.UE.StaticItem then return items end
      return nil
    end,
    StaticFindObject = function(path)
      if path == game.UE.PalUtility then return w.util end
      if path == game.UE.TextUtility then return w.textUtil end
      if path == game.UE.DataTableLibrary then return w.dtlib end
      if path == game.UE.AddItem then return w.addFn end
    end,
    RegisterHook = function(path, fn) w.hooks[path] = fn; return 1, 2 end,
    FName = function(s) return fname(s) end,
    process_event = function(objAddr, fnAddr, hex)
      assert(fnAddr == 0xF00D)
      assert(not hex:find("%z"), "the buffer crosses as hex: UE4SS strings stop at a zero byte")
      local params = game.from_hex(hex)
      local index, number, count, passive, delay, notify = string.unpack("<I4I4i4BxxxfBB", params)
      local uid = w.invByAddr[objAddr]
      local code = byIndex(index, number)
      w.calls[#w.calls + 1] = { "additem", uid, code, count, passive == 1, delay, notify == 1 }
      local land = opts.landed and opts.landed(count) or count
      if (opts.addResult or 0) == 0 and land > 0 then
        local slots = w.commonOf[uid].ItemSlotArray
        table.insert(slots, 1, { ItemId = { StaticId = fname(code) }, StackCount = land })
      end
      return game.to_hex(params:sub(1, 21) .. string.char(opts.addResult or 0) .. params:sub(23))
    end,
    now_ms = function() return w.clock end,
    now_us = function() return w.us end,
    http_request = function(method, url, user, pass, body, timeout)
      w.nextHttp = w.nextHttp + 1
      local r = { id = w.nextHttp, method = method, url = url, user = user, pass = pass,
        body = body ~= "" and json.decode(body) or nil, timeout = timeout }
      w.http[#w.http + 1] = r
      w.httpQueue[#w.httpQueue + 1] = r
      return r.id
    end,
    http_poll = function()
      local r = table.remove(w.httpQueue, 1)
      if not r then return nil end
      local path = r.url:match("^http://[^/]+(/.*)$")
      local a = w.restAnswers[r.method .. " " .. path]
      if type(a) == "function" then a = a(r) end
      if a == nil then a = { 200, "" } end
      local body = type(a[2]) == "table" and json.encode(a[2]) or a[2]
      return r.id, a[1], body
    end,
  }
  w.fs = { read = function(p) return w.files[p] end, write = function(p, s) w.files[p] = s; return true end }
  return w
end

local function events_sink()
  local s = { list = {} }
  setmetatable(s, { __index = function(_, k)
    return function(_, data) s.list[#s.list + 1] = { k, data } end
  end })
  return s
end

local function log_sink()
  local l = { lines = {} }
  for _, lvl in ipairs({ "info", "warn", "error", "debug" }) do
    l[lvl] = function(_, fmt, ...) l.lines[#l.lines + 1] = lvl .. " " .. string.format(fmt, ...) end
  end
  l.add_secret = function() end
  return l
end

local function rest_players(list)
  local out = {}
  for _, p in ipairs(list) do
    out[#out + 1] = { name = p.name, accountName = p.name, playerId = p.uid or "00000000000000000000000000000000",
      userId = p.userId, ip = p.ip or "127.0.0.1", ping = p.ping or 12.4, location_x = 1, location_y = 2, level = p.level or 3 }
  end
  return { players = out }
end

local function adapter(w, cfg, account)
  local g = game.new(w.env, log_sink(), { mod_dir = MOD, config = cfg or {}, fs = w.fs, account = account or "account-a" })
  g.known = players.new_store()
  return g
end

-- Runs ticks so REST answers and the catalogue complete.
local function run(g, w, n)
  for _ = 1, n or 5 do
    w.clock = w.clock + 100
    g:tick(w.clock)
  end
end

local ONLINE = { [UID] = { name = "Limon", pos = { -362179.4, 270846.5, 8577.6 },
  inventory = { CommonContainerId = { { "Wood", 7 }, { "PalSphere", 3 }, { "Wood", 2 } } } } }

local function online_world(extra)
  local o = extra or {}
  o.players = o.players or ONLINE
  o.rest = o.rest or {}
  o.rest["GET /v1/api/players"] = o.rest["GET /v1/api/players"]
    or { 200, rest_players({ { name = "Limon", uid = UID, userId = "steam_" .. STEAM, level = 7 } }) }
  return world(o)
end

t.test("REST settings come from PalWorldSettings.ini (port, password); the password is never logged", function()
  local s = rest.parse_settings(SETTINGS)
  t.deep(s, { enabled = true, port = 8222, adminPassword = "s3cret pw" })
  t.eq(rest.server_root(MOD), ROOT)
  t.eq(rest.server_root("D:\\pal\\Pal\\Binaries\\Win64\\ue4ss\\Mods\\TakaroPalworld\\"), ROOT)
  local w = online_world()
  local g = adapter(w)
  t.eq(g.rest.url, "http://127.0.0.1:8222")
  run(g, w, 2)
  t.eq(w.http[1].url, "http://127.0.0.1:8222/v1/api/players")
  t.eq(w.http[1].user, "admin")
  t.eq(w.http[1].pass, "s3cret pw")
  t.eq(rest.parse_settings("nothing here"), nil)
  t.eq(rest.parse_settings('OptionSettings=(RESTAPIEnabled=False,RESTAPIPort=8212)').enabled, false)
end)

t.test("TakaroConfig PALWORLD_REST_URL / PALWORLD_ADMIN_PASSWORD override the ini", function()
  local w = online_world()
  local g = adapter(w, { restUrl = "http://localhost:9000", adminPassword = "other" })
  run(g, w, 2)
  t.eq(w.http[1].url, "http://localhost:9000/v1/api/players")
  t.eq(w.http[1].pass, "other")
end)

t.test("user ids: steam_, gdk_ (Xbox) and ps5_ map to Takaro's platform columns", function()
  t.deep(players.to_player({ userId = "steam_" .. STEAM, name = "A", ping = 21.6 }),
    { gameId = STEAM, name = "A", steamId = STEAM, platformId = "steam:" .. STEAM, ping = 22 })
  t.deep(players.to_player({ userId = "gdk_2535412345678901", name = "X" }),
    { gameId = "2535412345678901", name = "X", xboxLiveId = "2535412345678901", platformId = "xbox:2535412345678901" })
  t.deep(players.to_player({ userId = "ps5_123456789", name = "P" }),
    { gameId = "123456789", name = "P", platformId = "psn:123456789" })
  t.eq(players.to_player({ userId = "nonsense" }), nil)
  t.eq(players.user_id({ platformId = "xbox:25354" }), "gdk_25354")
  t.eq(players.user_id({ platformId = "steam:" .. STEAM }), "steam_" .. STEAM)
  -- a stored record (already converted) converts again unchanged
  local p = players.to_player({ userId = "gdk_2535412345678901", name = "X" })
  t.deep(players.to_player(p), p)
end)

t.test("FGuid -> the REST playerId hex, including negative int32 parts", function()
  t.eq(game.guid_hex(guid(UID)), UID)
  t.eq(game.guid_hex(guid("FFFFFFFF81C9975F4B5BE4ADDB1CE4A6")), "FFFFFFFF81C9975F4B5BE4ADDB1CE4A6")
end)

t.test("join: announced once the character spawned (REST playerId set), one connect; leave: one disconnect", function()
  local list = { players = {} }
  local w = world({ players = ONLINE, rest = { ["GET /v1/api/players"] = function() return { 200, list } end } })
  local g = adapter(w)
  local ev = events_sink()
  w.present()
  g:start_events(ev)
  run(g, w, 2) -- seed: nobody online
  list = rest_players({ { name = "Limon", userId = "steam_" .. STEAM } }) -- joined, still loading
  w.present("00000000000000000000000000000000")
  w.clock = w.clock + 3000
  run(g, w, 2)
  t.eq(#ev.list, 0, "not announced while loading")
  list = rest_players({ { name = "Limon", uid = UID, userId = "steam_" .. STEAM } })
  w.present(UID)
  w.clock = w.clock + 3000
  run(g, w, 2)
  t.eq(#ev.list, 1)
  t.eq(ev.list[1][1], "player_connected")
  t.deep(ev.list[1][2], { gameId = STEAM, name = "Limon", steamId = STEAM, platformId = "steam:" .. STEAM,
    ip = "127.0.0.1", ping = 12 })
  w.clock = w.clock + 3000
  run(g, w, 2)
  t.eq(#ev.list, 1, "no second connect")
  list = { players = {} }
  w.present()
  w.clock = w.clock + 3000
  run(g, w, 2)
  t.eq(#ev.list, 2)
  t.eq(ev.list[2][1], "player_disconnected")
end)

t.test('join: REST playerId "None" means still loading: read again soon, no connect before the real id', function()
  local list = { players = {} }
  local w = world({ players = ONLINE, rest = { ["GET /v1/api/players"] = function() return { 200, list } end } })
  local g = adapter(w)
  local ev = events_sink()
  w.present()
  g:start_events(ev)
  run(g, w, 2)
  list = rest_players({ { name = "Limon", uid = "None", userId = "steam_" .. STEAM } })
  w.present("00000000000000000000000000000000")
  w.clock = w.clock + 3000
  run(g, w, 2)
  t.eq(#ev.list, 0, "not announced while loading")
  t.eq(g:any_pending(), true, "still pending, so REST is read again after 3 s and not after a minute")
  list = rest_players({ { name = "Limon", uid = UID, userId = "steam_" .. STEAM } })
  w.present(UID)
  w.clock = w.clock + 3000
  run(g, w, 2)
  t.eq(#ev.list, 1)
  t.eq(ev.list[1][1], "player_connected")
  t.eq(g.byUid[UID], STEAM, "the character's id leads to the player")
end)

t.test("a player still loading after 30 s is announced anyway", function()
  local w = world({ rest = { ["GET /v1/api/players"] = { 200, { players = {} } } } })
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 2)
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({ { name = "Steamname", userId = "steam_" .. STEAM } }) }
  w.present("00000000000000000000000000000000")
  for _ = 1, 14 do w.clock = w.clock + 3000; run(g, w, 1) end
  t.eq(#ev.list, 1)
  t.eq(ev.list[1][2].name, "Steamname")
end)

t.test("a PlayerState left behind without a controller (ban kick) counts as gone", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  local n = #w.http
  w.states[1].GetOwner = function() return nil end
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({}) }
  w.clock = w.clock + 1000; g:tick(w.clock); g:tick(w.clock)
  t.eq(#w.http, n + 1, "the leave is read at once")
  t.eq(ev.list[#ev.list][1], "player_disconnected")
end)

t.test("REST is read on player-set changes and once a minute, not continuously (PalServer logs every call)", function()
  local w = online_world()
  local g = adapter(w)
  run(g, w, 3)
  local n = #w.http
  for _ = 1, 50 do w.clock = w.clock + 1000; g:tick(w.clock) end
  t.eq(#w.http, n, "no reading in 50 s with the same players")
  for _ = 1, 15 do w.clock = w.clock + 1000; g:tick(w.clock) end
  t.eq(#w.http, n + 1, "the safety-net reading after a minute")
  w.present()
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({}) }
  w.clock = w.clock + 1000; g:tick(w.clock); g:tick(w.clock)
  t.eq(#w.http, n + 2, "a leave is read at once")
  -- getPlayers answers from the cache while the player set is unchanged
  local res
  w.clock = w.clock + 10000; g:tick(w.clock)
  g:list_players({}, function(r) res = r end)
  t.eq(#w.http, n + 2)
  t.deep(res.value, {})
end)

t.test("players online when the mod starts are not replayed as joins", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  t.eq(#ev.list, 0)
  local res
  g:list_players({}, function(r) res = r end)
  t.eq(res.value[1].gameId, STEAM)
end)

t.test("getPlayers reads REST when the last reading is stale; a REST failure is an error, not []", function()
  local w = online_world()
  w.loaded = false
  local g = adapter(w)
  local res
  t.eq(g:list_players({}, function(r) res = r end), nil, "answers later")
  run(g, w, 1)
  t.eq(res.ok, true)
  t.eq(res.value[1].name, "Limon")
  w.restAnswers["GET /v1/api/players"] = { 401, "Unauthorized" }
  w.clock = w.clock + 5000
  g:list_players({}, function(r) res = r end)
  run(g, w, 1)
  t.eq(res.ok, false)
  t.ok(res.reason:find("AdminPassword", 1, true), res.reason)
end)

t.test("testReachability: world not loaded / REST down / both fine", function()
  local w = online_world()
  w.loaded = false
  local g = adapter(w)
  local r = g:reachability({}, function() end)
  t.deep(r.value, { connectable = false, reason = "world is not loaded yet" })
  w.loaded = true
  w.restAnswers["GET /v1/api/players"] = { 0, "connect failed (12029)" }
  local res
  g:reachability({}, function(x) res = x end)
  run(g, w, 1)
  t.eq(res.ok, false)
  t.ok(res.reason:find("unreachable", 1, true))
  w.restAnswers["GET /v1/api/players"] = nil
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({}) }
  w.clock = w.clock + 5000
  g:reachability({}, function(x) res = x end)
  run(g, w, 1)
  t.deep(res.value, { connectable = true })
end)

t.test("location from the pawn; teleport through PalUtility:Teleport; offline answers the last position", function()
  local w = online_world()
  local g = adapter(w)
  run(g, w, 3)
  local r = g:get_player_location({ gameId = STEAM })
  t.deep(r.value, { x = -362179.4, y = 270846.5, z = 8577.6 })
  r = g:teleport_player({ gameId = STEAM, x = 100, y = 200, z = 300 })
  t.eq(r.ok, true)
  local c = w.calls[#w.calls]
  t.eq(c[1], "teleport")
  t.eq(c[2], w.pawns[UID])
  t.deep({ c[3], c[4], c[5], c[6], c[7] }, { 100, 200, 300, true, false })
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({}) }
  w.present()
  w.clock = w.clock + 5000
  run(g, w, 2)
  r = g:get_player_location({ gameId = STEAM })
  t.deep(r.value, { x = 100, y = 200, z = 300 }, "last known after the leave")
  t.eq(g:teleport_player({ gameId = STEAM, x = 1, y = 2, z = 3 }).reason, "player is offline")
  t.eq(g:get_player_location({ gameId = "76561198999999999" }).ok, false)
end)

t.test("sendMessage: global to every online player, directed to the recipient only, sender prefix", function()
  local o = { players = { [UID] = ONLINE[UID], [UID2] = { name = "Bob", pos = { 0, 0, 0 } } }, rest = {
    ["GET /v1/api/players"] = { 200, rest_players({ { name = "Limon", uid = UID, userId = "steam_" .. STEAM },
      { name = "Bob", uid = UID2, userId = "steam_" .. STEAM2 } }) } } }
  local w = world(o)
  local g = adapter(w)
  run(g, w, 3)
  t.eq(g:send_message({ message = "hello", senderName = "Takaro" }).ok, true)
  local c = w.calls[#w.calls]
  t.eq(c[2], "Takaro: hello")
  table.sort(c[3])
  t.deep(c[3], { UID2, UID })
  t.eq(g:send_message({ message = "psst", recipientGameId = STEAM2 }).ok, true)
  c = w.calls[#w.calls]
  t.eq(c[2], "psst")
  t.deep(c[3], { UID2 })
  t.eq(g:send_message({ message = "x", recipientGameId = "76561198999999999" }).reason, "player is offline")
end)

t.test("item catalogue: human names, descriptions without tags, test items out, rarity variants named", function()
  local w = online_world()
  local g = adapter(w)
  run(g, w, 5)
  t.ok(g:catalogs_done())
  local r = g:list_items()
  local by = {}
  for _, it in ipairs(r.value) do by[it.code] = it end
  t.eq(by.Wood.name, "Wood")
  t.eq(by.Wood.description, "Material for structures. Can be broken down at a Crusher Machine.")
  t.eq(by.PalSphere.description, "Made from Wood at a Some Thing", "tags named by the game's texts, else humanized")
  t.eq(by.PalSphere.name, "Pal Sphere")
  t.eq(by.Head001.name, "Monarch's Crown")
  t.eq(by.Head001_2.name, "Monarch's Crown (Uncommon)")
  t.eq(by.Head001_3.name, "Monarch's Crown (Rare)")
  t.eq(by.BlueprintTest, nil, "no player-facing name: left out")
  t.eq(by.PalSphere_Debug, nil, "debug copies are not items")
  t.eq(by.Corn, nil, "the game's 'en Text' placeholder is not a name")
  t.eq(by.Gasoline, nil, "a '-' placeholder is not a name")
  t.eq(by.GunPowder.name, "Gunpowder", "the shortest code keeps the plain name")
  t.eq(by.GunPowder2.name, "Gunpowder [GunPowder2]")
  t.eq(by.FlameThrower_2.name, "Flamethrower (Uncommon)", "a text key in another spelling is not a name")
  t.eq(by.IconOnly, nil, "nothing left after the markup is not a name")
  t.eq(by.BossReward.name, "Cattiva's Plume", "tags in a name are named like those in a description")
  t.eq(by.FishingRod_Good.name, "Fishing Rod Good", "the game's own text can hold underscores; the code keeps them")
  for _, it in ipairs(r.value) do
    t.ok(it.name ~= it.code or it.code == "Wood", "human name for " .. it.code)
    t.eq(it.name:find("%[") ~= nil and it.code ~= "GunPowder2", false, "no code suffix on " .. it.code)
    t.eq(it.rarity, nil, "no internal fields on the wire")
  end
end)

t.test("entity catalogue: Pal species with the game's names, variants labelled and hostile, unnamed rows out", function()
  local w = online_world()
  local g = adapter(w)
  t.eq(g:list_entities().ok, false, "not before the catalogue is done")
  run(g, w, 8)
  local r = g:list_entities()
  t.deep(r.value, {
    { code = "BOSS_SheepBall", name = "Lamball (Alpha)", type = "hostile" },
    { code = "GYM_Horus_2", name = "Faleris (Tower Boss)", type = "hostile" },
    { code = "PinkCat", name = "Cattiva", type = "neutral" },
    { code = "SheepBall", name = "Lamball", type = "neutral" },
  })
end)

-- Two starts of the same server: the engine spells the same names differently.
local function boot(items, rows, files, inventory)
  local w = online_world({ files = files, rows = rows, items = items,
    players = { [UID] = { name = "Limon", pos = { 1, 2, 3 }, inventory = { CommonContainerId = inventory } } },
    texts = { ITEM_NAME_Cheeseburger = "Cheeseburger", ITEM_NAME_Gunpowder = "Gunpowder", ITEM_NAME_Gunpowder2 = "Gunpowder",
      PAL_NAME_Cowpal = "Mozzarina", PAL_NAME_IceDeer = "Reindrix" } })
  local g = adapter(w)
  run(g, w, 8)
  return g, w
end
local BOOT1 = { { { "Cheeseburger", nil, 0 }, { "Gunpowder", nil, 0 }, { "Gunpowder2", nil, 0 } },
  { "Cowpal", "BOSS_IceDeer" } }
local BOOT2 = { { { "CheeseBurger", nil, 0 }, { "GunPowder", nil, 0 }, { "GunPowder2", nil, 0 }, { "NewItem", nil, 0 } },
  { "CowPal", "Boss_Icedeer" } }

t.test("codes keep the first spelling this server saw when the engine spells them differently on the next start", function()
  local files = {}
  local g1 = boot(BOOT1[1], BOOT1[2], files, { { "Cheeseburger", 2 } })
  local g2 = boot(BOOT2[1], BOOT2[2], files, { { "CheeseBurger", 2 } })
  t.eq(g1:list_items().value[1].code, "Cheeseburger")
  t.deep(g2:list_items().value, g1:list_items().value, "same codes and names, also the [code] suffix")
  t.eq(#g2:list_entities().value, 2)
  t.deep(g2:list_entities().value, g1:list_entities().value)
  t.deep(g2:get_player_inventory({ gameId = STEAM }).value, { { code = "Cheeseburger", name = "Cheeseburger", amount = 2 } })
  t.eq(g2:entity_name("Boss_Icedeer"), "Reindrix (Alpha)")
end)

t.test("giveItem accepts a code in any spelling and still counts what landed", function()
  local g, w = boot(BOOT2[1], BOOT2[2], { [MOD .. "/" .. game.CODES_FILE] = "Cheeseburger\n" }, {})
  for _, code in ipairs({ "Cheeseburger", "CheeseBurger", "cheeseburger" }) do
    local r = g:give_item({ gameId = STEAM, item = code, amount = 3 })
    t.eq(r.ok, true, tostring(r.reason))
    t.eq(r.value, "gave 3 x Cheeseburger")
    t.eq(w.calls[#w.calls][3], "CheeseBurger", "the same engine name")
  end
end)

t.test("the codes file: a cut-off last line is ignored, it is written only when a code is new, a failed write only warns", function()
  local path = MOD .. "/" .. game.CODES_FILE
  local files = { [path] = "CHEESEBURGER\r\nGunpow" }
  local g, w = boot(BOOT1[1], BOOT1[2], files, {})
  t.eq(g:list_items().value[1].code, "CHEESEBURGER")
  t.eq(files[path], "BOSS_IceDeer\nCHEESEBURGER\nCowpal\nGunpowder\nGunpowder2\n")
  local writes = 0
  w.fs.write = function() writes = writes + 1 return false end
  w.clock = w.clock + game.CODES_SAVE_MS
  run(g, w, 2)
  t.eq(writes, 0)
  g:code_of("Brandnew")
  for _ = 1, 2 do w.clock = w.clock + game.CODES_SAVE_MS run(g, w, 1) end
  t.eq(writes, 2, "retried")
  local warned = 0
  for _, l in ipairs(g.log.lines) do if l:find("^warn .*" .. game.CODES_FILE:gsub("%p", "%%%0")) then warned = warned + 1 end end
  t.eq(warned, 1)
end)

t.test("an upgrade from 0.2.x lists the items known in two spellings under both, on every later start too", function()
  local path, reg = MOD .. "/" .. game.CODES_FILE, MOD .. "/" .. game.REGISTERED_FILE
  local files = { [reg] = "digest\n" }
  local g1 = boot(BOOT1[1], BOOT1[2], files, {})
  local function codes(g)
    local out = {}
    for i, it in ipairs(g:list_items().value) do out[i] = it.code .. "=" .. it.name end
    return out
  end
  local want = { "Cheeseburger=Cheeseburger", "Gunpowder=Gunpowder", "Gunpowder2=Gunpowder [Gunpowder2]",
    "CheeseBurger=Cheeseburger", "GunPowder=Gunpowder", "GunPowder2=Gunpowder [Gunpowder2]" }
  t.deep(codes(g1), want, "only items this game has")
  t.eq(files[path], "BOSS_IceDeer\nCheeseburger\nCheeseBurger\nCowpal\nGunpowder\nGunPowder\nGunpowder2\nGunPowder2\n")
  local saved = files[path]
  t.deep(codes((boot({ BOOT2[1][1], BOOT2[1][2], BOOT2[1][3] }, BOOT2[2], files, {}))), want, "the other spelling loaded first")
  t.eq(files[path], saved)
  t.eq(#g1:list_entities().value, 2, "Pals keep one spelling")
end)

t.test("an upgrade whose first start is cut short still adds the old spellings on the next start", function()
  local path, reg = MOD .. "/" .. game.CODES_FILE, MOD .. "/" .. game.REGISTERED_FILE
  local files = { [reg] = "digest\n" }
  local w = online_world({ files = files, rows = BOOT1[2], items = BOOT1[1] })
  local g = adapter(w)
  g:code_of("Cheeseburger")
  w.clock = w.clock + game.CODES_SAVE_MS
  g:save_codes()
  t.eq(files[path], nil, "no codes file before the items are done")
  t.eq(#boot(BOOT1[1], BOOT1[2], files, {}):list_items().value, 6)
end)

t.test("an upgraded server does not write its codes file again when nothing is new", function()
  local files = { [MOD .. "/" .. game.CODES_FILE] = "BOSS_IceDeer\nCheeseburger\nCheeseBurger\nCowpal\nGunpowder\nGunpowder2\n" }
  local w = online_world({ files = files, rows = BOOT1[2], items = BOOT1[1],
    texts = { ITEM_NAME_Cheeseburger = "Cheeseburger", ITEM_NAME_Gunpowder = "Gunpowder", ITEM_NAME_Gunpowder2 = "Gunpowder",
      PAL_NAME_Cowpal = "Mozzarina", PAL_NAME_IceDeer = "Reindrix" } })
  local writes, write = 0, w.fs.write
  w.fs.write = function(path, ...) if path:find(game.CODES_FILE, 1, true) then writes = writes + 1 end return write(path, ...) end
  local g = adapter(w)
  run(g, w, 8)
  t.eq(#g:list_items().value, 4)
  t.eq(writes, 0)
end)

t.test("the old item codes are the eight pairs older connectors reported", function()
  local pairs_ = { { "Bow_Triple", "Bow_triple" }, { "CheeseBurger", "Cheeseburger" }, { "CheeseBurger_2", "Cheeseburger_2" },
    { "GunPowder", "Gunpowder" }, { "GunPowder2", "Gunpowder2" }, { "Poppy", "poppy" }, { "Potion", "potion" },
    { "SkillCard_StoneShotGun", "SkillCard_StoneShotgun" } }
  local has = {}
  for _, code in ipairs(game.OLD_ITEM_CODES) do has[code] = true end
  for _, p in ipairs(pairs_) do
    t.ok(has[p[1]] and has[p[2]], p[1])
    t.eq(p[1]:lower(), p[2]:lower())
  end
  t.eq(#game.OLD_ITEM_CODES, 2 * #pairs_)
end)

t.test("a new server lists every item once; an extra line in the codes file adds that spelling", function()
  local path = MOD .. "/" .. game.CODES_FILE
  local files = {}
  t.eq(#boot(BOOT1[1], BOOT1[2], files, {}):list_items().value, 3)
  files[MOD .. "/" .. game.REGISTERED_FILE] = "digest\n" -- registered after the first start: still not an upgrade
  t.eq(#boot(BOOT2[1], BOOT2[2], files, {}):list_items().value, 3)
  files[path] = files[path] .. "cheeseburger\nCheeseburger\nGone\ngone\n"
  local r = boot(BOOT1[1], BOOT1[2], files, {}):list_items().value
  t.eq(#r, 4)
  t.eq(r[4].code, "cheeseburger")
end)

t.test("the catalogue is built under the per-tick budget", function()
  local w = online_world()
  local g = adapter(w)
  local orig = w.env.FindAllOf
  w.us = 0
  local stepUs = 0
  -- every engine text read costs 1 ms of fake time
  local gl = w.textUtil.GetLocalizedText
  w.textUtil.GetLocalizedText = function(...) w.us = w.us + 1000; return gl(...) end
  w.env.FindAllOf = orig
  g:tick(w.clock) -- starts and does one budgeted step
  t.ok(not g:catalogs_done(), "not finished in one tick")
  local before = w.us
  g:tick(w.clock + 100)
  stepUs = w.us - before
  t.ok(stepUs <= game.CATALOG_BUDGET_US + 3000, "one step stays near the budget: " .. stepUs)
  for _ = 1, 20 do g:tick(w.clock + 100) end
  t.ok(g:catalogs_done())
end)

t.test("inventory: every container's stacks, same item merged, names from the catalogue", function()
  local w = online_world()
  local g = adapter(w)
  run(g, w, 5)
  local r = g:get_player_inventory({ gameId = STEAM })
  t.deep(r.value, { { code = "Wood", name = "Wood", amount = 9 }, { code = "PalSphere", name = "Pal Sphere", amount = 3 } })
  t.eq(g:get_player_inventory({ gameId = "76561198999999999" }).reason, "player is offline")
end)

t.test("inventory: an empty reading right after the spawn is 'not loaded', not [] (Takaro would record every item removed)", function()
  local empty = { [UID] = { name = "Limon", pos = { -362179.4, 270846.5, 8577.6 }, inventory = {} } }
  local w = online_world({ players = empty })
  local g = adapter(w)
  run(g, w, 5)
  t.eq(g:get_player_inventory({ gameId = STEAM }).reason, "inventory is not loaded", "containers exist but are not filled yet")
  w.clock = w.clock + game.INVENTORY_SETTLE_MS
  local r = g:get_player_inventory({ gameId = STEAM })
  t.eq(r.ok, true, "a settled character with nothing on it is a real empty inventory")
  t.deep(r.value, {})
  local w2 = online_world()
  local g2 = adapter(w2)
  run(g2, w2, 5)
  t.eq(#g2:get_player_inventory({ gameId = STEAM }).value, 2, "items right after the spawn are answered at once")
end)

t.test("inventory: online on REST without a PlayerState yet is 'not loaded', only a player REST does not list is offline", function()
  local w = online_world({ players = {} })
  local g = adapter(w)
  run(g, w, 5)
  t.eq(g:get_player_inventory({ gameId = STEAM }).reason, "inventory is not loaded", "joining: REST lists the player, the engine has no state")
  t.eq(g:get_player_inventory({ gameId = "76561198999999999" }).reason, "player is offline")
end)

t.test("giveItem: the game's AddItem_ServerInternal; unknown items, refusals and offline players fail", function()
  local w = online_world()
  local g = adapter(w)
  run(g, w, 5)
  local r = g:give_item({ gameId = STEAM, item = "Wood", amount = 5 })
  t.eq(r.ok, true)
  t.deep(w.calls[#w.calls], { "additem", UID, "Wood", 5, false, 0.0, true })
  t.ok(g:give_item({ gameId = STEAM, item = "Head001_2", amount = 1 }).ok)
  t.eq(w.calls[#w.calls][3], "Head001_2", "a numbered code reaches the game as the same FName (base + number)")
  r = g:give_item({ gameId = STEAM, item = "pal sphere", amount = 1 })
  t.eq(r.ok, true, "display name accepted")
  t.eq(w.calls[#w.calls][3], "PalSphere")
  t.ok(g:give_item({ gameId = STEAM, item = "Nope", amount = 1 }).reason:find("^not_found"))
  t.ok(g:give_item({ gameId = STEAM, item = "Wood", amount = 100000 }).reason:find("^invalid_args"))
  t.eq(g:give_item({ gameId = "76561198999999999", item = "Wood", amount = 1 }).reason, "player is offline")
  ONLINE[UID].dead = true
  t.ok(g:give_item({ gameId = STEAM, item = "Wood", amount = 1 }).reason:find("dead"), "no give while dead (crashes)")
  ONLINE[UID].dead = nil
  w.containers = {} -- inventory not loaded yet (joining)
  t.ok(g:give_item({ gameId = STEAM, item = "Wood", amount = 1 }).reason:find("still loading"), "no give while loading")
  local w2 = online_world({ addResult = 3 })
  local g2 = adapter(w2)
  run(g2, w2, 5)
  t.ok(g2:give_item({ gameId = STEAM, item = "Wood", amount = 1 }).reason:find("refused"))
end)

t.test("kick, ban, unban use the REST API with the user id; ban keeps reason and expiry; unban works offline", function()
  local w = online_world()
  local g = adapter(w)
  run(g, w, 3)
  local res
  g:kick_player({ gameId = STEAM, reason = "bye" }, function(r) res = r end)
  run(g, w, 1)
  t.eq(res.ok, true)
  local h = w.http[#w.http]
  t.eq(h.url:match("/v1/api/kick$") ~= nil, true)
  t.deep(h.body, { userid = "steam_" .. STEAM, message = "bye" })
  g:ban_player({ gameId = STEAM, reason = "cheating", expiresAt = "2099-01-01T00:00:00.000Z" }, function(r) res = r end)
  run(g, w, 1)
  t.eq(res.ok, true)
  t.deep(w.http[#w.http].body, { userid = "steam_" .. STEAM, message = "cheating" })
  t.ok(w.files[MOD .. "/" .. game.BANS_FILE]:find("cheating", 1, true))
  local bans = g:list_bans().value
  t.eq(#bans, 1)
  t.deep(bans[1], { player = { userId = "steam_" .. STEAM, name = "Limon" }, reason = "cheating",
    expiresAt = "2099-01-01T00:00:00.000Z" })
  -- the player leaves; unban by id still finds the user id
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({}) }
  w.present()
  w.clock = w.clock + 5000
  run(g, w, 2)
  g:unban_player({ gameId = STEAM }, function(r) res = r end)
  run(g, w, 1)
  t.eq(res.ok, true)
  t.deep(w.http[#w.http].body, { userid = "steam_" .. STEAM })
  t.eq(#g:list_bans().value, 0)
  t.eq(g:kick_player({ gameId = STEAM, reason = "x" }, function() end).reason, "player is offline")
end)

t.test("an Xbox player's ban uses gdk_<XUID>; banning an unknown non-Steam id fails cleanly", function()
  local w = world({ rest = { ["GET /v1/api/players"] = { 200, rest_players({ { name = "X", uid = UID,
    userId = "gdk_2535412345678901" } }) } }, players = ONLINE })
  local g = adapter(w)
  run(g, w, 3)
  g:ban_player({ gameId = "2535412345678901", reason = "r" }, function() end)
  run(g, w, 1)
  t.eq(w.http[#w.http].body.userid, "gdk_2535412345678901")
  t.ok(g:ban_player({ gameId = "999", reason = "r" }, function() end).reason:find("^not_found"))
end)

t.test("listBans adds bans made in game (banlist.txt) and the REST error of a ban is reported", function()
  local files = { [ROOT .. "/" .. game.BANLIST_FILE] = "steam_" .. STEAM2 .. ",3F08DD4F000000000000000000000000\r\n\r\n"
    .. "garbage line\ngdk_2535412345678901\n" }
  local w = online_world({ files = files })
  local g = adapter(w)
  local bans = g:list_bans().value
  t.deep(bans, { { player = { userId = "steam_" .. STEAM2 } }, { player = { userId = "gdk_2535412345678901" } } })
  w.restAnswers["POST /v1/api/ban"] = { 400, "bad" }
  run(g, w, 3)
  local res
  g:ban_player({ gameId = STEAM, reason = "x" }, function(r) res = r end)
  run(g, w, 1)
  t.eq(res.ok, false)
  t.ok(res.reason:find("HTTP 400", 1, true))
end)

t.test("timed bans are lifted by the connector once expired (also after a restart)", function()
  local stored = json.encode({ { gameId = STEAM, userId = "steam_" .. STEAM, reason = "r",
    expiresAt = "2001-01-01T00:00:00.000Z" } })
  local w = online_world({ files = { [MOD .. "/" .. game.BANS_FILE] = stored } })
  local g = adapter(w)
  run(g, w, 3)
  local unbans = 0
  for _, h in ipairs(w.http) do if h.url:find("/unban", 1, true) then unbans = unbans + 1 end end
  t.eq(unbans, 1)
  t.eq(#g:list_bans().value, 0)
  t.eq(game.iso_to_epoch("1970-01-01T00:00:10Z"), 10)
  t.eq(game.iso_to_epoch("2026-11-29T10:28:42.000Z"), 1795948122)
  t.eq(game.iso_to_epoch("2000-02-29T00:00:00Z"), 951782400)
  t.ok(game.iso_to_epoch("3021-01-01T00:00:00.000Z") > 32000000000, "Takaro's permanent-ban date works")
end)

t.test("an unreadable ban file is copied aside and never overwritten; bans, unbans and listBans answer an error", function()
  local path = MOD .. "/" .. game.BANS_FILE
  for _, text in ipairs({ '[{"gameId":"1","userId":"steam_1","expiresAt":"2099-01-01T00:00:00.000Z"', '{"a":1}',
    '[{"gameId":"1"}]' }) do
    local w = online_world({ files = { [path] = text } })
    local g = adapter(w)
    run(g, w, 3)
    local copies = 0
    for name, body in pairs(w.files) do
      if name:find("takaro-bans.unreadable-", 1, true) then copies = copies + 1; t.eq(body, text) end
    end
    t.eq(copies, 1, "copy kept")
    local res = g:ban_player({ gameId = STEAM, reason = "r" }, function() end)
    t.eq(res.ok, false)
    t.ok(res.reason:find("^game_error"), res.reason)
    t.eq(g:unban_player({ gameId = STEAM }, function() end).ok, false)
    t.eq(g:list_bans().ok, false)
    t.eq(w.files[path], text, "file untouched")
    for _, h in ipairs(w.http) do t.ok(not h.url:find("ban", 1, true), "no REST ban call") end
  end
end)

t.test("a ban or unban whose record cannot be saved answers an error and changes nothing in the game", function()
  local w = online_world()
  local g = adapter(w)
  run(g, w, 3)
  local write = w.fs.write
  w.fs.write = function(p, text) if p:find(game.BANS_FILE, 1, true) then return false end return write(p, text) end
  local res = g:ban_player({ gameId = STEAM, reason = "r", expiresAt = "2099-01-01T00:00:00.000Z" }, function() end)
  t.eq(res.ok, false)
  t.ok(res.reason:find("^game_error"))
  for _, h in ipairs(w.http) do t.ok(not h.url:find("/ban", 1, true), "no REST ban") end
  t.eq(#g:list_bans().value, 0)
  -- a stored ban whose removal cannot be saved stays, in the game too
  w.fs.write = write
  g:ban_player({ gameId = STEAM, reason = "r", expiresAt = "2099-01-01T00:00:00.000Z" }, function(r) res = r end)
  run(g, w, 1)
  t.eq(res.ok, true)
  w.fs.write = function(p, text) if p:find(game.BANS_FILE, 1, true) then return false end return write(p, text) end
  res = g:unban_player({ gameId = STEAM }, function() end)
  t.eq(res.ok, false)
  for _, h in ipairs(w.http) do t.ok(not h.url:find("/unban", 1, true), "no REST unban") end
  t.eq(#g:list_bans().value, 1)
  -- a ban the game refuses leaves no record behind
  w.fs.write = write
  local w2 = online_world()
  local g2 = adapter(w2)
  run(g2, w2, 3)
  w2.restAnswers["POST /v1/api/ban"] = { 500, "no" }
  g2:ban_player({ gameId = STEAM, reason = "r", expiresAt = "2099-01-01T00:00:00.000Z" }, function(r) res = r end)
  run(g2, w2, 1)
  t.eq(res.ok, false)
  t.eq(#g2:list_bans().value, 0)
  t.ok(not w2.files[MOD .. "/" .. game.BANS_FILE]:find(STEAM, 1, true))
end)

t.test("ISO 8601 parsing: offsets applied, invalid dates refused, Takaro's year 3021 kept", function()
  local base = game.iso_to_epoch("2027-01-01T00:00:00Z")
  t.eq(game.iso_to_epoch("2027-01-01T05:00:00+05:00"), base)
  t.eq(game.iso_to_epoch("2026-12-31T19:00:00-0500"), base)
  t.eq(game.iso_to_epoch("2027-01-01"), base)
  t.eq(game.iso_to_epoch("2027-01-01T00:00:00.123Z"), base)
  t.eq(game.iso_to_epoch("2027-01-01T00:00"), base)
  for _, bad in ipairs({ "2027-99-99", "2027-13-01T00:00:00Z", "2027-02-30T00:00:00Z", "2027-01-01garbage",
    "2027-01-01T25:00:00Z", "2027-01-01T00:00:00+5", "", "tomorrow", "2027-01-01T00:00:00Zjunk" }) do
    t.eq(game.iso_to_epoch(bad), nil, bad)
  end
  t.eq(game.iso_to_epoch(12345), nil)
  t.eq(util.epoch_to_iso(game.iso_to_epoch("3021-01-01T00:00:00.000Z")), "3021-01-01T00:00:00.000Z")
  t.eq(util.epoch_to_iso(game.iso_to_epoch("2024-02-29T23:59:59+01:00")), "2024-02-29T22:59:59.000Z")
  t.eq(util.epoch_to_iso(0), "1970-01-01T00:00:00.000Z")
end)

t.test("console verbs: announce banner, broadcast, players, info, settings masked, save, unknown verb", function()
  local w = online_world({ rest = { ["GET /v1/api/settings"] = { 200, { AdminPassword = "s3cret pw",
    ServerPassword = "join", ExpRate = 1 } }, ["GET /v1/api/info"] = { 200, { version = "v1.0.5.102999" } } } })
  local g = adapter(w)
  run(g, w, 3)
  t.eq(g:execute_command({ command = "announce Server restart in 5" }).ok, true)
  t.deep(w.calls[#w.calls], { "notice", "Server restart in 5" })
  t.eq(g:execute_command({ command = "broadcast hi all" }).ok, true)
  t.eq(w.calls[#w.calls][2], "hi all")
  local res
  g:execute_command({ command = "players" }, function(r) res = r end)
  t.eq(res.value, "Limon (steam:" .. STEAM .. ")")
  g:execute_command({ command = "settings" }, function(r) res = r end)
  run(g, w, 1)
  t.ok(res.value:find('"AdminPassword":"***"', 1, true), res.value)
  t.eq(res.value:find("s3cret", 1, true), nil)
  t.eq(res.value:find('"join"', 1, true), nil)
  g:execute_command({ command = "save" }, function(r) res = r end)
  run(g, w, 1)
  t.eq(res.value, "world saved")
  t.ok(g:execute_command({ command = "rm -rf" }).reason:find("^unsupported"))
  t.ok(g:execute_command({ command = "announce" }).reason:find("^invalid_args"))
end)

t.test("shutdown saves first, then REST shutdown with a short warning, and reports the online players as gone", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  local res
  g:shutdown({}, function(r) res = r end)
  run(g, w, 2)
  t.eq(res.ok, true)
  local n = #w.http
  t.ok(w.http[n - 1].url:find("/v1/api/save$"))
  t.ok(w.http[n].url:find("/v1/api/shutdown$"))
  t.deep(w.http[n].body, { waittime = game.SHUTDOWN_WAIT_S, message = "Server shutting down" })
  t.eq(ev.list[#ev.list][1], "player_disconnected")
  t.eq(ev.list[#ev.list][2].gameId, STEAM)
end)

t.test("shutdown: a reading inside the shutdown wait is not a new join; a server that stays up is read again", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  g:shutdown({}, function() end)
  run(g, w, 2)
  local sent = #ev.list
  t.eq(ev.list[sent][1], "player_disconnected")
  g:poll_players()
  run(g, w, 2)
  t.eq(#ev.list, sent, "the player is still in the REST list, but has been reported as gone")
  t.deep(g:online_list(), {})
  w.clock = w.clock + game.SHUTDOWN_IGNORE_MS
  g:poll_players()
  run(g, w, 2)
  t.eq(ev.list[#ev.list][1], "player_connected", "the shutdown did not happen: the player is online again")
end)

t.test("stopped outside Takaro: the next start reports the players who were online and are gone", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  -- the server dies here; a new process reads the same mod folder
  local w2 = world({ files = w.files, rest = { ["GET /v1/api/players"] = { 200, { players = {} } } } })
  local g2 = adapter(w2)
  local ev2 = events_sink()
  g2:start_events(ev2)
  run(g2, w2, 3)
  t.eq(#ev2.list, 1)
  t.eq(ev2.list[1][1], "player_disconnected")
  t.eq(ev2.list[1][2].gameId, STEAM)
  -- and only once
  local g3 = adapter(w2)
  local ev3 = events_sink()
  g3:start_events(ev3)
  run(g3, w2, 3)
  t.eq(#ev3.list, 0)
end)

t.test("players online for another Takaro server (or without a token) are never reported to this one", function()
  local w = online_world()
  local g = adapter(w)
  g:start_events(events_sink())
  run(g, w, 3)
  t.ok(w.files[MOD .. "/" .. game.ONLINE_FILE]:find("account-a", 1, true))
  -- the config now points at another Takaro server
  local w2 = world({ files = w.files, rest = { ["GET /v1/api/players"] = { 200, { players = {} } } } })
  local g2 = adapter(w2, nil, "account-b")
  local ev2 = events_sink()
  g2:start_events(ev2)
  run(g2, w2, 3)
  t.eq(#ev2.list, 0, "no leave for a player server A was told about")
  -- no token: nothing is written
  local w3 = online_world()
  local g3 = game.new(w3.env, log_sink(), { mod_dir = MOD, config = {}, fs = w3.fs })
  g3.known = players.new_store()
  run(g3, w3, 3)
  t.eq(w3.files[MOD .. "/" .. game.ONLINE_FILE], nil)
end)

t.test("game version from REST /v1/api/info", function()
  local w = online_world({ rest = { ["GET /v1/api/info"] = { 200, { version = "v1.0.5.102999" } } } })
  local g = adapter(w)
  t.eq(g:game_version().ok, false)
  run(g, w, 1)
  t.deep(g:game_version(), { ok = true, value = "v1.0.5.102999" })
end)

t.test("progression: no reading for 10 s after the character spawns, then the live engine level", function()
  local w = online_world()
  local g = adapter(w)
  run(g, w, 3)
  t.deep(g:get_player_progression({ gameId = STEAM }).value, {}, "just spawned: the save may not be applied yet")
  w.clock = w.clock + game.LEVEL_SETTLE_MS
  t.deep(g:get_player_progression({ gameId = STEAM }).value, { { key = "character", name = "Level", level = 7 } },
    "REST level when the pawn has no reading")
  w.pawns[UID].CharacterParameterComponent = { GetLevel = function() return 9 end }
  t.deep(g:get_player_progression({ gameId = STEAM }).value, { { key = "character", name = "Level", level = 9 } })
  t.eq(g:get_player_progression({ gameId = STEAM2 }).ok, false)
end)

local function hookctx(v) return { get = function() return v end } end

t.test("chat hook: the player's text and channel; an unknown player is read from REST first", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  t.deep(g:start_events(ev), { ok = true })
  run(g, w, 3)
  local pc = w.states[1]:GetOwner()
  w.hooks[game.UE.ChatHook](hookctx(pc), hookctx(fname("hello world")), hookctx(1))
  t.deep(ev.list[#ev.list], { "chat_message", { player = { gameId = STEAM, name = "Limon", steamId = STEAM,
    platformId = "steam:" .. STEAM, ip = "127.0.0.1", ping = 12 }, msg = "hello world", channel = "global" } })
  w.hooks[game.UE.ChatHook](hookctx(pc), hookctx(fname("guild only")), hookctx(2))
  t.eq(ev.list[#ev.list][2].channel, "team")
  w.hooks[game.UE.ChatHook](hookctx(pc), hookctx(fname("   ")), hookctx(1))
  t.eq(ev.list[#ev.list][2].msg, "guild only", "blank lines are not chat")
  w.hooks[game.UE.ChatHook](hookctx(pc), hookctx(fname("/AdminPassword hunter2")), hookctx(1))
  w.hooks[game.UE.ChatHook](hookctx(pc), hookctx(fname("  /adminpassword hunter2")), hookctx(1))
  t.eq(ev.list[#ev.list][2].msg, "guild only", "the admin login line (a password) is never forwarded")
  w.hooks[game.UE.ChatHook](hookctx(pc), hookctx(fname("/ShowPlayers")), hookctx(1))
  t.eq(ev.list[#ev.list][2].msg, "/ShowPlayers", "other admin commands are chat")
  -- a second player whose REST id is not known yet
  local ps2 = w.add_player(UID2, { name = "Bob", pos = { 0, 0, 0 } })
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({ { name = "Limon", uid = UID, userId = "steam_" .. STEAM },
    { name = "Bob", uid = UID2, userId = "steam_" .. STEAM2 } }) }
  local n = #ev.list
  w.hooks[game.UE.ChatHook](hookctx(ps2:GetOwner()), hookctx(fname("hi")), hookctx(1))
  run(g, w, 1)
  local chats = {}
  for i = n + 1, #ev.list do if ev.list[i][1] == "chat_message" then chats[#chats + 1] = ev.list[i][2] end end
  t.eq(#chats, 1)
  t.eq(chats[1].player.gameId, STEAM2)
end)

t.test("death hook: player-death with position; attacker only when another player killed", function()
  local o = { players = { [UID] = ONLINE[UID], [UID2] = { name = "Bob", pos = { 5, 6, 7 } } }, rest = {
    ["GET /v1/api/players"] = { 200, rest_players({ { name = "Limon", uid = UID, userId = "steam_" .. STEAM },
      { name = "Bob", uid = UID2, userId = "steam_" .. STEAM2 } }) } } }
  local w = world(o)
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  local victim, killer = w.pawns[UID], w.pawns[UID2]
  w.hooks[game.UE.DeathHook](hookctx(victim), hookctx({ LastAttacker = victim, DeadType = 10 }))
  local d = ev.list[#ev.list]
  t.eq(d[1], "player_death")
  t.eq(d[2].player.gameId, STEAM)
  t.eq(d[2].attacker, nil, "self-inflicted: no attacker")
  t.deep(d[2].position, { x = -362179.4, y = 270846.5, z = 8577.6 })
  w.hooks[game.UE.DeathHook](hookctx(victim), hookctx({ LastAttacker = killer }))
  t.eq(ev.list[#ev.list][2].attacker.gameId, STEAM2)
  w.hooks[game.UE.DeathHook](hookctx(victim), hookctx({ LastAttacker = obj({ GetController = function() return nil end }) }))
  t.eq(ev.list[#ev.list][2].attacker, nil, "a Pal or NPC is no attacker")
end)

t.test("death hook: a player who dies before the REST list knows them is reported once, with the place of death", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  w.add_player(UID2, { name = "Bob", pos = { 5, 6, 7 } })
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({ { name = "Limon", uid = UID, userId = "steam_" .. STEAM },
    { name = "Bob", uid = UID2, userId = "steam_" .. STEAM2 } }) }
  local n = #ev.list
  w.hooks[game.UE.DeathHook](hookctx(w.pawns[UID2]), hookctx({ LastAttacker = obj({ GetController = function() return nil end }) }))
  run(g, w, 3)
  local deaths = {}
  for i = n + 1, #ev.list do if ev.list[i][1] == "player_death" then deaths[#deaths + 1] = ev.list[i][2] end end
  t.eq(#deaths, 1)
  t.eq(deaths[1].player.gameId, STEAM2)
  t.deep(deaths[1].position, { x = 5, y = 6, z = 7 })
end)

t.test("death hook: a character that lost its controller is still named by its own PlayerState", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  local pawn = obj({ GetController = function() return nil end, PlayerState = w.states[1] })
  local n = #w.http
  w.hooks[game.UE.DeathHook](hookctx(pawn), hookctx({}))
  t.eq(#w.http, n, "a known player needs no new reading")
  t.eq(ev.list[#ev.list][1], "player_death")
  t.eq(ev.list[#ev.list][2].player.gameId, STEAM)
end)

local function deaths_of(ev)
  local out = {}
  for _, e in ipairs(ev.list) do if e[1] == "player_death" then out[#out + 1] = e[2] end end
  return out
end

t.test("death hook: the death waits while REST still answers None or fails, then goes out once with its attacker", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  w.add_player(UID2, { name = "Bob", pos = { 5, 6, 7 } })
  local limon = { name = "Limon", uid = UID, userId = "steam_" .. STEAM }
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({ limon, { name = "Bob", uid = "None", userId = "steam_" .. STEAM2 } }) }
  w.hooks[game.UE.DeathHook](hookctx(w.pawns[UID2]), hookctx({ LastAttacker = w.pawns[UID] }))
  run(g, w, 3)
  t.eq(#deaths_of(ev), 0, "the player is not known yet")
  w.restAnswers["GET /v1/api/players"] = { 500, {} }
  w.clock = w.clock + 3000; run(g, w, 2)
  t.eq(#deaths_of(ev), 0, "a failed reading loses nothing")
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({ limon, { name = "Bob", uid = UID2, userId = "steam_" .. STEAM2 } }) }
  w.clock = w.clock + 3000; run(g, w, 2)
  w.clock = w.clock + 3000; run(g, w, 2)
  local d = deaths_of(ev)
  t.eq(#d, 1)
  t.eq(d[1].player.gameId, STEAM2)
  t.eq(d[1].attacker.gameId, STEAM)
  t.deep(d[1].position, { x = 5, y = 6, z = 7 })
end)

t.test("death hook: a death whose player never appears is given up after a minute, not kept for ever", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  w.add_player(UID2, { name = "Bob", pos = { 5, 6, 7 } })
  w.hooks[game.UE.DeathHook](hookctx(w.pawns[UID2]), hookctx({}))
  w.restAnswers["GET /v1/api/players"] = { 500, {} } -- also while REST is down
  for _ = 1, 25 do w.clock = w.clock + 3000; run(g, w, 1) end
  t.eq(#deaths_of(ev), 0)
  t.eq(#g.pendingDeaths, 0)
  t.eq(g:any_pending(), false, "back to the slow poll")
end)

t.test("death hook: the attacker survives leaving first, and an unknown attacker is waited for, but not long", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 3)
  local limon = { name = "Limon", uid = UID, userId = "steam_" .. STEAM }
  local bob = { name = "Bob", uid = UID2, userId = "steam_" .. STEAM2 }
  local function rest(l) w.restAnswers["GET /v1/api/players"] = { 200, rest_players(l) } end
  local function later() w.clock = w.clock + 3000; run(g, w, 2) end
  w.add_player(UID2, { name = "Bob", pos = { 5, 6, 7 } })
  -- Limon kills Bob, who is still loading, and leaves before Bob is known.
  rest({ { name = "Bob", uid = "None", userId = "steam_" .. STEAM2 } })
  w.hooks[game.UE.DeathHook](hookctx(w.pawns[UID2]), hookctx({ LastAttacker = w.pawns[UID] }))
  run(g, w, 2)
  rest({ bob }); later()
  t.eq(#deaths_of(ev), 1)
  t.eq(deaths_of(ev)[1].attacker.gameId, STEAM)
  -- Limon, unknown again, kills Bob: the death waits for the reading that names Limon.
  w.hooks[game.UE.DeathHook](hookctx(w.pawns[UID2]), hookctx({ LastAttacker = w.pawns[UID] }))
  t.eq(#deaths_of(ev), 1)
  rest({ bob, limon }); later()
  t.eq(#deaths_of(ev), 2)
  t.eq(deaths_of(ev)[2].attacker.gameId, STEAM)
  -- An attacker who never appears does not hold the death back for long, also when the victim leaves meanwhile.
  rest({ bob }); g:poll_players(); later()
  w.hooks[game.UE.DeathHook](hookctx(w.pawns[UID2]), hookctx({ LastAttacker = w.pawns[UID] }))
  rest({}); later(); later(); later(); later()
  t.eq(#deaths_of(ev), 3)
  t.eq(deaths_of(ev)[3].player.gameId, STEAM2)
  t.eq(deaths_of(ev)[3].attacker, nil)
end)

t.test("a player still loading when the mod starts is read again after 3 s", function()
  local w = world({ players = ONLINE, rest = { ["GET /v1/api/players"] =
    { 200, rest_players({ { name = "Limon", uid = "None", userId = "steam_" .. STEAM } }) } } })
  local g = adapter(w)
  g:start_events(events_sink())
  run(g, w, 2)
  t.eq(g:any_pending(), true)
  w.restAnswers["GET /v1/api/players"] = { 200, rest_players({ { name = "Limon", uid = UID, userId = "steam_" .. STEAM } }) }
  w.clock = w.clock + 3000; run(g, w, 2)
  t.eq(g.byUid[UID], STEAM)
  t.eq(g:any_pending(), false)
end)

t.test("giveItem reads the inventory back: nothing added is a failure, a partial add says how many", function()
  local w = online_world({ landed = function() return 0 end })
  local g = adapter(w)
  run(g, w, 5)
  local r = g:give_item({ gameId = STEAM, item = "Wood", amount = 5 })
  t.eq(r.ok, false)
  t.ok(r.reason:find("added nothing", 1, true), r.reason)
  local w2 = online_world({ landed = function(n) return n - 2 end })
  local g2 = adapter(w2)
  run(g2, w2, 5)
  r = g2:give_item({ gameId = STEAM, item = "Wood", amount = 5 })
  t.eq(r.ok, true)
  t.eq(r.value, "gave 3 of 5 x Wood (inventory full)")
end)

t.test("FName split: trailing _<digits> without a leading zero is the number plus one", function()
  t.deep({ game.split_fname("Head001_2") }, { "Head001", 3 })
  t.deep({ game.split_fname("Wood") }, { "Wood", 0 })
  t.deep({ game.split_fname("Item_0") }, { "Item", 1 })
  t.deep({ game.split_fname("Item_01") }, { "Item_01", 0 })
  t.deep({ game.split_fname("Blueprint_GatlingGun_4") }, { "Blueprint_GatlingGun", 5 })
end)

t.test("giveItem refuses when AddItem_ServerInternal's parameter layout changed (no blind ProcessEvent)", function()
  local layout = {}
  for k, v in pairs(game.ADD_ITEM_LAYOUT) do layout[k] = v end
  layout.Count = 12
  local w = online_world({ addLayout = layout })
  local g = adapter(w)
  run(g, w, 5)
  local r = g:give_item({ gameId = STEAM, item = "Wood", amount = 1 })
  t.eq(r.ok, false)
  t.ok(r.reason:find("layout changed", 1, true), r.reason)
  for _, c in ipairs(w.calls) do t.ok(c[1] ~= "additem", "never called") end
end)

t.test("kill hook: entity-killed with the Pal's name and the weapon in hand; bare hands = Fists; partner kills", function()
  local w = online_world()
  local g = adapter(w)
  local ev = events_sink()
  g:start_events(ev)
  run(g, w, 8)
  local pawn = w.pawns[UID]
  local function pal(code)
    return obj({ CharacterParameterComponent = { IndividualParameter = { SaveParameter = { CharacterID = fname(code) } } },
      GetController = function() return nil end })
  end
  pawn.ShooterComponent = { HasWeapon = nil }
  w.hooks[game.UE.KillHook](hookctx(w.util), hookctx(pal("PinkCat")), hookctx(pawn))
  t.deep(ev.list[#ev.list], { "entity_killed", { player = { gameId = STEAM, name = "Limon", steamId = STEAM,
    platformId = "steam:" .. STEAM, ip = "127.0.0.1", ping = 12 }, entity = "Cattiva", weapon = "Fists" } })
  pawn.ShooterComponent = { HasWeapon = obj({ GetItemId = function() return { StaticId = fname("Head001_2") } end }) }
  w.hooks[game.UE.KillHook](hookctx(w.util), hookctx(pal("BOSS_SheepBall")), hookctx(pawn))
  t.eq(ev.list[#ev.list][2].entity, "Lamball (Alpha)")
  t.eq(ev.list[#ev.list][2].weapon, "Monarch's Crown (Uncommon)")
  -- a partner Pal's kill goes to its trainer
  local partner = pal("SheepBall")
  w.util.GetTrainerPlayerController_ForServer = function(_, a) if a == partner then return pawn:GetController() end end
  w.hooks[game.UE.KillHook](hookctx(w.util), hookctx(pal("PinkCat")), hookctx(partner))
  t.eq(ev.list[#ev.list][2].weapon, "Lamball")
  t.eq(ev.list[#ev.list][2].player.gameId, STEAM)
  -- a wild Pal killing another: nothing
  local n = #ev.list
  w.hooks[game.UE.KillHook](hookctx(w.util), hookctx(pal("PinkCat")), hookctx(pal("SheepBall")))
  t.eq(#ev.list, n)
end)

t.test("hooks that fail to register are reported, not thrown", function()
  local w = online_world()
  w.env.RegisterHook = function(path) if path == game.UE.DeathHook then error("no such function") end end
  local g = adapter(w)
  local r = g:start_events(events_sink())
  t.eq(r.ok, false)
  t.ok(r.reason:find("OnDeadPlayer_Server", 1, true))
end)

t.test("perf summary reports the game-thread cost and resets", function()
  local w = online_world()
  local g = adapter(w)
  run(g, w, 3)
  local line = g:perf_summary()
  t.ok(line:find("ticks=3", 1, true), line)
  t.ok(g:perf_summary():find("ticks=0", 1, true))
end)

t.test("every adapter function answers a structured result with no world and no REST (never throws)", function()
  local w = world({ loaded = false, files = { [ROOT .. "/" .. rest.SETTINGS_FILE] = "" } })
  local g = adapter(w)
  for _, name in ipairs(game.ACTION_FUNCTIONS) do
    local done
    local ok, r = pcall(g[name], g, { gameId = STEAM, item = "Wood", amount = 1, x = 1, y = 2, z = 3, message = "m",
      command = "players", reason = "r" }, function(x) done = x end)
    t.ok(ok, name .. " threw: " .. tostring(r))
    run(g, w, 1)
    local res = r or done
    t.ok(type(res) == "table" and res.ok ~= nil, name .. " answered")
  end
end)

t.run("game")
