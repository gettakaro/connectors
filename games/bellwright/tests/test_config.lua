-- Config parsing, defaults, template creation, identity token, and no token in any log line.
local t = require("lib.t")
local F = require("lib.fakes")
local config = require("takaro.config")

t.test("parse: comments, spacing, case of keys, CRLF, unknown keys reported", function()
  local raw, unknown = config.parse("# c\r\n takaro_ws_url = wss://x/ \r\nFOO=bar\n;x\nSERVER_NAME=A=B\n")
  t.eq(raw.TAKARO_WS_URL, "wss://x/")
  t.eq(raw.SERVER_NAME, "A=B")
  t.deep(unknown, { "FOO" })
end)

t.test("defaults: takaro.io URL, destructive off, empty allowlist, frame logging off", function()
  local c = config.build({})
  t.eq(c.url, "wss://connect.takaro.io/")
  t.eq(c.destructive, false)
  t.deep(c.allowlist, {})
  t.eq(c.logFrames, false)
end)

t.test("allowlist: comma/space separated, case-insensitive, leading # ignored", function()
  t.deep(config.allowlist_set("#Announce, listplayers  Teleport"), { announce = true, listplayers = true, teleport = true })
end)

t.test("a missing config file is created from the template and the connector stays idle", function()
  local App = require("takaro.app")
  local native = F.native()
  local fs = F.fs({})
  local app = App.new({ native = native, mod_dir = "/mod", fs = fs, game = F.game() })
  app:start()
  t.ok(fs.files["/mod/TakaroConfig.txt"]:find("REGISTRATION_TOKEN=", 1, true))
  t.eq(native.connected, nil, "no connect without a registration token")
  t.ok(fs.files["/mod/TakaroIdentity.txt"]:match("^bellwright%-%x+"), "identity generated")
end)

t.test("a new server connects once its catalogues are ready, so Takaro's first sync finds them", function()
  local done = false
  local g = F.game()
  g.catalogs_done = function() return done end
  local app, native = F.app({ game = g })
  app:tick()
  t.eq(native.connected, nil, "waits for the catalogues")
  done = true
  app:tick()
  t.ok(native.connected, "connects once ready")
end)

t.test("a new server connects anyway when the catalogues never finish", function()
  local g = F.game()
  g.catalogs_done = function() return false end
  local app, native = F.app({ game = g })
  native.clock = (native.clock or 0) + require("takaro.app").FIRST_CONNECT_WAIT_MS + 1
  app:tick()
  t.ok(native.connected)
end)

t.test("a registered server also waits for the catalogues (Takaro asks for them on every connect), bounded", function()
  local g = F.game()
  local done = false
  g.catalogs_done = function() return done end
  local app, native = F.app({ game = g, files = { ["/mod/TakaroRegistered.txt"] = F.registered_marker() } })
  t.ok(app.registered)
  t.eq(native.connected, nil)
  done = true
  app:tick()
  t.ok(native.connected)
  done = false
  local app2, n2 = F.app({ game = g, files = { ["/mod/TakaroRegistered.txt"] = F.registered_marker() } })
  n2.clock = (n2.clock or 0) + require("takaro.app").CATALOG_CONNECT_WAIT_MS + 1
  app2:tick()
  t.ok(n2.connected, "after 2 minutes at most")
end)

t.test("a marker from another Takaro URL or identity waits for the catalogues again", function()
  local g = F.game()
  g.catalogs_done = function() return false end
  for _, marker in ipairs({ "gs\n", require("takaro.sha256").hex("wss://other.example.test/\n" .. F.ID_TOKEN) .. "\n" }) do
    local _, native = F.app({ game = g, files = { ["/mod/TakaroRegistered.txt"] = marker } })
    t.eq(native.connected, nil, marker)
  end
end)

t.test("an identity from a start without a token does not count as registered", function()
  local g = F.game()
  g.catalogs_done = function() return false end
  local _, native = F.app({ game = g, files = { ["/mod/TakaroIdentity.txt"] = "bellwright-keepme\n" } })
  t.eq(native.connected, nil)
end)

t.test("a marker from the same URL with another identity waits for the catalogues again", function()
  local sha = require("takaro.sha256")
  local g = F.game()
  g.catalogs_done = function() return false end
  local other = sha.hex("wss://connect.example.test/\nanother-identity") .. "\n"
  local _, native = F.app({ game = g, files = { ["/mod/TakaroRegistered.txt"] = other } })
  t.eq(native.connected, nil, "configured IDENTITY_TOKEN changed")
  -- identity from TakaroIdentity.txt (no IDENTITY_TOKEN in the config)
  local cfg = "TAKARO_WS_URL=wss://connect.example.test/\nREGISTRATION_TOKEN=" .. F.REG_TOKEN .. "\n"
  local mine = sha.hex("wss://connect.example.test/\nbellwright-keepme") .. "\n"
  local a2 = F.app({ game = g, config = cfg, files = { ["/mod/TakaroIdentity.txt"] = "bellwright-keepme\n", ["/mod/TakaroRegistered.txt"] = mine } })
  t.ok(a2.registered, "marker of the identity file's token counts")
  local a3 = F.app({ game = g, config = cfg, files = { ["/mod/TakaroIdentity.txt"] = "bellwright-changed\n", ["/mod/TakaroRegistered.txt"] = mine } })
  t.eq(a3.registered, false, "identity file changed")
end)

t.test("the first identify marks the server registered", function()
  local g = F.game()
  g.catalogs_done = function() return true end
  local app, _, tk, _, fs = F.app({ game = g })
  app:tick()
  tk.connect()
  app:tick()
  t.eq(fs.files["/mod/TakaroRegistered.txt"], F.registered_marker(), "digest of URL and identity, not the gameserver id")
end)

t.test("a generated identity token is reused on the next start", function()
  local App = require("takaro.app")
  local fs = F.fs({ ["/mod/TakaroConfig.txt"] = "REGISTRATION_TOKEN=abcdefgh\n", ["/mod/TakaroIdentity.txt"] = "bellwright-keepme\n" })
  local native = F.native()
  local app = App.new({ native = native, mod_dir = "/mod", fs = fs, game = F.game() })
  app:start()
  local tk = F.takaro(app, native)
  tk.connect()
  t.eq(native.frames("identify")[1].msg.payload.identityToken, "bellwright-keepme")
end)

t.test("token values never appear in any log line, even with LOG_FRAMES=true", function()
  local app, native, tk = F.app({ extra = "LOG_FRAMES=true" })
  tk.connect()
  tk.request("getPlayers", {})
  native.deliver({ type = "identifyResponse", payload = { error = { message = "bad token " .. F.REG_TOKEN } } })
  tk.pump()
  app:log_status()
  local all = table.concat(native.logs, "\n")
  t.ok(#native.logs > 5, "frames were logged")
  t.ok(all:find('"type":"identify"', 1, true), "identify frame logged (redacted)")
  t.eq(all:find(F.REG_TOKEN, 1, true), nil, "registration token leaked")
  t.eq(all:find(F.ID_TOKEN, 1, true), nil, "identity token leaked")
end)

t.test("describe() reports token presence only", function()
  local c = config.build(config.parse(F.config_text()))
  local d = config.describe(c)
  t.eq(d:find(F.REG_TOKEN, 1, true), nil)
  t.ok(d:find("registrationToken=set", 1, true))
end)

t.test("known players persist to known-players.json and load on start", function()
  local game = F.game({ list_players = { ok = true, value = { { steamId = "76561198000000001", name = "Alice" } } } })
  local app, native, tk, _, fs = F.app({ game = game })
  tk.connect()
  tk.request("getPlayers", {})
  tk.pump()
  native.clock = native.clock + 31000
  tk.pump()
  t.ok(fs.files["/mod/known-players.json"]:find("Alice", 1, true))
  local App = require("takaro.app")
  local app2 = App.new({ native = F.native(), mod_dir = "/mod", fs = fs, game = F.game() })
  app2:start()
  t.eq(app2.known:resolve("76561198000000001").name, "Alice")
end)

t.test("TakaroConfig.txt.example equals the template the connector writes", function()
  local f = assert(io.open("TakaroConfig.txt.example", "rb"))
  local s = f:read("a")
  f:close()
  t.eq(s, config.TEMPLATE)
end)

t.run("config")
