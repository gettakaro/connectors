-- Small helpers shared by the TakaroPalworld Lua modules. No game or transport symbols.
local json = require("takaro.json")

local M = {}

function M.trim(s)
  return (tostring(s):gsub("^%s+", ""):gsub("%s+$", ""))
end

function M.is_array(t)
  if type(t) ~= "table" or getmetatable(t) ~= nil then return false end
  local n = 0
  for k in pairs(t) do
    if type(k) ~= "number" then return false end
    n = n + 1
  end
  return n == #t
end

-- A value that is absent, JSON null or the wrong type all count as "not given".
function M.opt_string(v)
  if type(v) == "string" then return v end
  if type(v) == "number" then return tostring(math.tointeger(v) or v) end
  return nil
end

function M.opt_number(v)
  if type(v) == "number" then return v end
  if type(v) == "string" then return tonumber(M.trim(v)) end
  return nil
end

function M.opt_table(v)
  if type(v) == "table" and v ~= json.null then return v end
  return nil
end

function M.shallow_copy(t)
  local o = {}
  for k, v in pairs(t) do o[k] = v end
  return o
end

function M.truncate(s, n)
  s = tostring(s)
  if #s <= n then return s end
  return s:sub(1, n) .. "...(" .. #s .. " bytes)"
end

local function days_from_civil(y, m, d) -- Howard Hinnant's algorithm; no os.time, so year 3021 works on Windows too
  local yy = m <= 2 and y - 1 or y
  local era = (yy >= 0 and yy or yy - 399) // 400
  local yoe = yy - era * 400
  local doy = (153 * (m + (m > 2 and -3 or 9)) + 2) // 5 + d - 1
  return era * 146097 + yoe * 365 + yoe // 4 - yoe // 100 + doy - 719468
end

local function days_in_month(y, m)
  if m == 2 then return (y % 4 == 0 and (y % 100 ~= 0 or y % 400 == 0)) and 29 or 28 end
  return (m == 4 or m == 6 or m == 9 or m == 11) and 30 or 31
end

-- ISO 8601 date or date-time -> Unix seconds, or nil when the text is not one. A time without a zone is UTC;
-- "Z", "+hh:mm" and "-hh:mm" (also without the colon) are applied.
function M.iso_to_epoch(s)
  if type(s) ~= "string" then return nil end
  local y, mo, d, rest = s:match("^(%d%d%d%d)%-(%d%d)%-(%d%d)(.*)$")
  if not y then return nil end
  y, mo, d = tonumber(y), tonumber(mo), tonumber(d)
  local h, mi, se, offset = 0, 0, 0, 0
  if rest ~= "" then
    local hh, mm, tail = rest:match("^[T ](%d%d):(%d%d)(.*)$")
    if not hh then return nil end
    h, mi = tonumber(hh), tonumber(mm)
    local ss, tail2 = tail:match("^:(%d%d)(.*)$")
    if ss then
      se, tail = tonumber(ss), tail2
      tail = tail:match("^%.%d+(.*)$") or tail
    end
    if tail ~= "" and tail ~= "Z" and tail ~= "z" then
      local sign, oh, om = tail:match("^([+-])(%d%d):?(%d%d)$")
      if not sign then return nil end
      oh, om = tonumber(oh), tonumber(om)
      if oh > 23 or om > 59 then return nil end
      offset = (oh * 3600 + om * 60) * (sign == "+" and 1 or -1)
    end
  end
  if mo < 1 or mo > 12 or d < 1 or d > days_in_month(y, mo) or h > 23 or mi > 59 or se > 60 then return nil end
  return days_from_civil(y, mo, d) * 86400 + h * 3600 + mi * 60 + se - offset
end

-- Unix seconds -> "YYYY-MM-DDTHH:MM:SS.000Z" (also past year 3000, where os.date fails on Windows).
function M.epoch_to_iso(t)
  t = math.floor(t)
  local days, secs = t // 86400, t % 86400
  local z = days + 719468
  local era = (z >= 0 and z or z - 146096) // 146097
  local doe = z - era * 146097
  local yoe = (doe - doe // 1460 + doe // 36524 - doe // 146096) // 365
  local doy = doe - (365 * yoe + yoe // 4 - yoe // 100)
  local mp = (5 * doy + 2) // 153
  local d = doy - (153 * mp + 2) // 5 + 1
  local m = mp < 10 and mp + 3 or mp - 9
  local y = yoe + era * 400 + (m <= 2 and 1 or 0)
  return string.format("%04d-%02d-%02dT%02d:%02d:%02d.000Z", y, m, d, secs // 3600, secs % 3600 // 60, secs % 60)
end

return M
