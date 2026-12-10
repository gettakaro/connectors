-- Regenerates capabilities.json from the coverage registry (Scripts/takaro/coverage.lua).
-- usage (from the source folder): LUA_PATH="mod/TakaroAstroneer/Scripts/?.lua;;" lua5.4 scripts/gen-capabilities.lua > capabilities.json
local json = require("takaro.json")
local coverage = require("takaro.coverage")
local profile = require("takaro.profile")

local doc = json.object({
  game = "Astroneer",
  connector = "Takaro Astroneer native connector (UE4SS mod TakaroAstroneer)",
  architecture = "in-process UE4SS mod inside AstroServer-Win64-Shipping.exe: Lua protocol + game adapter (Scripts/), C++ WinHTTP "
    .. "WebSocket transport (dlls/main.dll); outbound WSS only, no sidecar, no inbound port",
  runtime = "Astroneer Dedicated Server (Steam app 728470, Windows) with UE4SS v3.0.1-1181-g83330635",
  takaroConnection = "outbound_websocket",
  protocolVersions = { 0, 1 },
  gameProfile = json.object({
    game = profile.GAME,
    connector = profile.CONNECTOR_NAME,
    name = profile.DISPLAY_NAME,
    version = "the running build from GeneralProjectSettings.ProjectVersion, declared once read",
    icon = profile.ICON_FILE .. " in the mod folder (256x256 PNG); revision = first 12 hex of its sha256",
    actions = { "getGameIcon" },
  }),
  statusDefinitions = json.object({
    ["live-supported"] = "proven end to end through Takaro on a real server",
    ["schema-fallback"] = "answers a valid empty or placeholder DTO; the game data is not wired yet or not available",
    unsupported = "answers a structured failure",
  }),
  actions = coverage.actions,
  events = coverage.events,
})

-- pretty-print one action/event per line so diffs stay readable
local function obj(t, indent)
  local keys = {}
  for k in pairs(t) do keys[#keys + 1] = k end
  table.sort(keys)
  local lines = {}
  for _, k in ipairs(keys) do
    local v = t[k]
    local enc
    if type(v) == "table" and (k == "actions" or k == "events" or k == "statusDefinitions") then
      enc = obj(v, indent .. "  ")
    else
      enc = json.encode(v)
    end
    lines[#lines + 1] = indent .. "  " .. json.encode(k) .. ": " .. enc
  end
  return "{\n" .. table.concat(lines, ",\n") .. "\n" .. indent .. "}"
end

io.write(obj(doc, ""), "\n")
