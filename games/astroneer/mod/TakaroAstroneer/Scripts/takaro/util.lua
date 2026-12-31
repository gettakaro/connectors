-- Small helpers shared by the TakaroAstroneer Lua modules. No game or transport symbols.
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

-- Days since 1970-01-01 for a proleptic Gregorian date (H. Hinnant's days_from_civil).
local function days_from_civil(y, m, d)
  if m <= 2 then y = y - 1 end
  local era = (y >= 0 and y or y - 399) // 400
  local yoe = y - era * 400
  local doy = (153 * (m > 2 and m - 3 or m + 9) + 2) // 5 + d - 1
  local doe = yoe * 365 + yoe // 4 - yoe // 100 + doy
  return era * 146097 + doe - 719468
end

-- ISO 8601 date-time -> epoch seconds (UTC), or nil when the text is not one. Takes YYYY-MM-DD with an optional
-- THH:MM[:SS[.fff]] and an optional Z or +hh:mm/-hh:mm offset (no offset = UTC). Plain arithmetic, no os.time:
-- on Windows os.time cannot go past year 3000, and Takaro's own permanent bans end in year 3021.
function M.iso_to_epoch(s)
  if type(s) ~= "string" then return nil end
  local y, mo, d, rest = s:match("^(%d%d%d%d)%-(%d%d)%-(%d%d)(.*)$")
  if not y then return nil end
  y, mo, d = tonumber(y), tonumber(mo), tonumber(d)
  local h, mi, se, off = 0, 0, 0, 0
  if rest ~= "" then
    local hh, mm, tail = rest:match("^[Tt ](%d%d):(%d%d)(.*)$")
    if not hh then return nil end
    h, mi = tonumber(hh), tonumber(mm)
    local ss, after = tail:match("^:(%d%d)(.*)$")
    if ss then
      se, tail = tonumber(ss), after
      tail = tail:match("^[%.,]%d+(.*)$") or tail
    end
    if tail ~= "Z" and tail ~= "z" and tail ~= "" then
      local sign, oh, om = tail:match("^([%+%-])(%d%d):?(%d%d)$")
      if not sign then return nil end
      oh, om = tonumber(oh), tonumber(om)
      if oh > 23 or om > 59 then return nil end
      off = (oh * 3600 + om * 60) * (sign == "-" and -1 or 1)
    end
  end
  local leap = y % 4 == 0 and (y % 100 ~= 0 or y % 400 == 0)
  local mdays = { 31, leap and 29 or 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31 }
  if mo < 1 or mo > 12 or d < 1 or d > mdays[mo] or h > 23 or mi > 59 or se > 60 then return nil end
  return days_from_civil(y, mo, d) * 86400 + h * 3600 + mi * 60 + math.min(se, 59) - off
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

return M
