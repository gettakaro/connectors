-- UTC timestamps without os.time{}'s local-time trap. Plain Lua 5.1.
local time = {}

-- Days since 1970-01-01 of a Gregorian date.
local function days(y, m, d)
	if m <= 2 then y = y - 1 end
	local era = math.floor(y / 400)
	local yoe = y - era * 400
	local doy = math.floor((153 * (m + (m > 2 and -3 or 9)) + 2) / 5) + d - 1
	return era * 146097 + yoe * 365 + math.floor(yoe / 4) - math.floor(yoe / 100) + doy - 719468
end

-- Unix seconds of an ISO 8601 timestamp ("Z", an offset, or none = UTC), or nil.
function time.parse(s)
	if type(s) ~= "string" then return nil end
	local y, mo, d, h, mi, sec, rest = s:match("^(%d%d%d%d)-(%d%d)-(%d%d)[T ](%d%d):(%d%d):(%d%d)(.*)$")
	if not y then return nil end
	if not (rest:gsub("^%.%d+", ""):match("^[Zz]?$") or rest:gsub("^%.%d+", ""):match("^[+-]%d%d:?%d%d$")) then return nil end
	local month, day = tonumber(mo), tonumber(d)
	if month < 1 or month > 12 or day < 1 or day > 31 or tonumber(h) > 24 or tonumber(mi) > 59 or tonumber(sec) > 60 then return nil end
	local t = days(tonumber(y), tonumber(mo), tonumber(d)) * 86400 + h * 3600 + mi * 60 + sec
	local sign, oh, om = rest:match("([+-])(%d%d):?(%d%d)$")
	if sign then t = t - (sign == "+" and 1 or -1) * (oh * 3600 + om * 60) end
	return t
end

-- Not os.date: on the 32-bit server it ends in 2038.
function time.format(unix)
	unix = math.floor(unix)
	local day, s = math.floor(unix / 86400), unix % 86400
	local z = day + 719468
	local era = math.floor(z / 146097)
	local doe = z - era * 146097
	local yoe = math.floor((doe - math.floor(doe / 1460) + math.floor(doe / 36524) - math.floor(doe / 146096)) / 365)
	local doy = doe - (365 * yoe + math.floor(yoe / 4) - math.floor(yoe / 100))
	local mp = math.floor((5 * doy + 2) / 153)
	local m = mp < 10 and mp + 3 or mp - 9
	return string.format("%04d-%02d-%02dT%02d:%02d:%02d.000Z", yoe + era * 400 + (m <= 2 and 1 or 0), m, doy - math.floor((153 * mp + 2) / 5) + 1,
		math.floor(s / 3600), math.floor(s / 60) % 60, s % 60)
end

return time
