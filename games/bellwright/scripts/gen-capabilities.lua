-- Regenerates capabilities.json from the coverage registry (Scripts/takaro/coverage.lua).
-- usage (from the source folder): LUA_PATH="mod/TakaroBellwright/Scripts/?.lua;;" lua5.4 scripts/gen-capabilities.lua > capabilities.json
local json = require("takaro.json")
local coverage = require("takaro.coverage")
local map = require("takaro.map")
local profile = require("takaro.profile")

local doc = json.object({
  game = "Bellwright",
  connector = "Takaro Bellwright native connector (UE4SS mod TakaroBellwright)",
  architecture = "in-process UE4SS mod inside the Bellwright dedicated server: Lua protocol + game adapter (Scripts/), "
    .. "C++ WinHTTP WebSocket transport (dlls/main.dll); outbound WSS only, no sidecar, no inbound port",
  runtime = "WSServer-Win64-Shipping.exe (Steam app 3017310) with UE4SS v4.0.0",
  takaroConnection = "outbound_websocket",
  protocolVersions = { 0, 1 },
  map = map.capability().parameters.dimensions,
  gameProfile = json.object({
    game = profile.GAME,
    connector = profile.CONNECTOR_NAME,
    name = profile.DISPLAY_NAME,
    version = "the running build from the game state (BuildVersion_Source.BuildVersion_Content), declared once read",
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
