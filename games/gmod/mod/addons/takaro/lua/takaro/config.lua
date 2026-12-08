-- garrysmod/data/takaro/config.txt: KEY=value lines, '#' comments. Plain Lua 5.1.
local config = {}

config.DEFAULT_URL = "wss://connect.takaro.io/"
config.DEFAULT_ALLOWLIST = "status,users,say,maps,changelevel"

-- Written by the connector when the file does not exist yet. An update never overwrites the file.
config.TEMPLATE = [[
# Takaro connector for Garry's Mod. Restart the server (or change the map) after editing this file.

# Takaro dashboard -> Game Servers -> Add game server -> Generic shows the registration token.
REGISTRATION_TOKEN=

# The name the server gets in Takaro. Empty: the server's hostname.
SERVER_NAME=

# Identifies this server in Takaro. Empty: the connector makes one and keeps it in data/takaro/identity.txt.
IDENTITY_TOKEN=

# Name and colour (#RRGGBB) in front of the messages Takaro sends. Empty name: SERVER_NAME.
CHAT_SENDER_NAME=
CHAT_COLOR=#62C1FF

# Console commands Takaro may run, separated by commas. Only the first word is compared.
CONSOLE_ALLOWLIST=]] .. config.DEFAULT_ALLOWLIST .. [[


# true lets Takaro shut the server down.
ENABLE_DESTRUCTIVE_COMMANDS=false

# Send the server console to Takaro, at most this many lines a minute.
FORWARD_LOG=true
LOG_LINES_PER_MINUTE=60

# Report bots as players.
INCLUDE_BOTS=false

# Write every message to and from Takaro to data/takaro/log.txt.
DEBUG=false
]]

local function bool(v)
	v = v:lower()
	return v == "true" or v == "1" or v == "yes"
end

function config.parse(text)
	local raw = {}
	for line in (tostring(text or ""):gsub("^\239\187\191", "") .. "\n"):gmatch("(.-)\r?\n") do
		local k, v = line:match("^%s*([%w_]+)%s*=%s*(.-)%s*$")
		if k then raw[k:upper()] = v end
	end
	local function str(k, default)
		local v = raw[k]
		return v ~= nil and v ~= "" and v or default
	end
	local c = {
		url = str("TAKARO_WS_URL", config.DEFAULT_URL),
		registrationToken = str("REGISTRATION_TOKEN"),
		identityToken = str("IDENTITY_TOKEN"),
		serverName = str("SERVER_NAME"),
		chatSenderName = str("CHAT_SENDER_NAME"),
		chatColor = { 0x62, 0xC1, 0xFF },
		destructive = bool(str("ENABLE_DESTRUCTIVE_COMMANDS", "false")),
		forwardLog = bool(str("FORWARD_LOG", "true")),
		logLinesPerMinute = math.max(0, math.floor(tonumber(str("LOG_LINES_PER_MINUTE", "60")) or 60)),
		includeBots = bool(str("INCLUDE_BOTS", "false")),
		debug = bool(str("DEBUG", "false")),
		allowlist = {},
	}
	local r, g, b = str("CHAT_COLOR", ""):match("^#?(%x%x)(%x%x)(%x%x)$")
	if r then c.chatColor = { tonumber(r, 16), tonumber(g, 16), tonumber(b, 16) } end
	-- An empty CONSOLE_ALLOWLIST allows nothing; a missing one gives the default.
	for verb in (raw.CONSOLE_ALLOWLIST or config.DEFAULT_ALLOWLIST):gmatch("[^%s,]+") do c.allowlist[verb:lower()] = true end
	return c
end

-- The command's first word when the line is one single command, otherwise nil and why. The engine splits a line on
-- ';' and newlines outside quotes, so anything behind one would run without passing the allowlist.
function config.commandVerb(line)
	if line:find("[%z\1-\31]") then return nil, "control characters are not allowed in a command" end
	local quoted = false
	for c in line:gmatch('[";]') do
		if c == '"' then quoted = not quoted
		elseif not quoted then return nil, "one command at a time: ';' is only allowed inside quotes" end
	end
	if quoted then return nil, "unbalanced quotes" end
	local verb = line:match('^%s*"([^"]*)"') or line:match('^%s*([^%s"]+)')
	if not verb or verb == "" then return nil, "missing command" end
	return verb:lower()
end

return config
