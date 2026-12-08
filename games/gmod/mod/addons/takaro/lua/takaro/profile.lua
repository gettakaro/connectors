-- What the connector tells Takaro about itself and the game: identify's game and connector, the game.profile capability
-- and the getGameIcon answer. Plain Lua 5.1.
local Profile = {}
Profile.__index = Profile

Profile.GAME, Profile.NAME, Profile.CONNECTOR = "gmod", "Garry's Mod", "takaro-gmod"

local MAX_ICON = 128 * 1024

-- icon: the PNG bytes or nil. revision: a short hash of them.
function Profile.new(version, gameVersion, icon, revision, base64)
	if icon and (#icon == 0 or #icon > MAX_ICON) then icon = nil end
	return setmetatable({ version = version, gameVersion = gameVersion, png = icon, revision = revision, base64 = base64 }, Profile)
end

function Profile:identify(payload)
	payload.game = Profile.GAME
	payload.connector = { name = Profile.CONNECTOR, version = self.version }
	return payload
end

function Profile:capability()
	local p = { name = Profile.NAME, version = self.gameVersion }
	if self.png then p.icon = { revision = self.revision, size = #self.png } end
	return { name = "game.profile", parameters = p }
end

function Profile:icon() return self.png and { revision = self.revision, data = self.base64(self.png) } or nil end

return Profile
