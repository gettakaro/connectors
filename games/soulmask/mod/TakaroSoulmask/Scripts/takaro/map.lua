-- The Takaro protocol 1 map Dimension of Soulmask. No game symbols here.
--
-- The connector ships no map art, so the Dimension is `source: none`: Takaro draws a grid with the player dots
-- until the operator uploads the in-game map image in the dashboard. The bounds are the world's map rectangle
-- (UE world cm) as the server's world settings give it (HWorldSettings.MapSize, logged at world load), centred on
-- the world origin. Positions keep getPlayerLocation's units, so the player dots line up without conversion.
local M = {}

M.MAIN = "cloudmist"
M.DIMENSION_ID = M.MAIN -- the default Dimension

M.DIMENSIONS = {
  { id = M.MAIN, name = "Cloud Mist Forest", minX = -408050, maxX = 408050, minY = -408050, maxY = 408050 },
}

M.AXES = { horizontal = { field = "x", direction = "right" }, vertical = { field = "y", direction = "down" } }

-- The Dimension a world position belongs to (one map per server).
function M.dimension_of(_x, _y)
  return M.MAIN
end

local function range(d, field)
  if field == "x" then return { min = d.minX, max = d.maxX } end
  return { min = d.minY, max = d.maxY }
end

-- One protocol 1 Dimension: { id, name, axes, bounds, source = { type = "none" } }.
function M.dimension(d)
  d = d or M.DIMENSIONS[1]
  return {
    id = d.id,
    name = d.name,
    axes = {
      horizontal = { field = M.AXES.horizontal.field, direction = M.AXES.horizontal.direction },
      vertical = { field = M.AXES.vertical.field, direction = M.AXES.vertical.direction },
    },
    bounds = { horizontal = range(d, M.AXES.horizontal.field), vertical = range(d, M.AXES.vertical.field) },
    source = { type = "none" },
  }
end

-- The `map` capability of the Capability Manifest; the first Dimension is the default.
function M.capability()
  local dims = {}
  for i, d in ipairs(M.DIMENSIONS) do dims[i] = M.dimension(d) end
  return { name = "map", parameters = { dimensions = dims } }
end

-- Where a world position lands on a Dimension's image, as fractions 0..1 from the top-left corner (tests and
-- calibration notes; Takaro does the same projection from the Dimension).
function M.project(d, x, y)
  local dim = M.dimension(d)
  local function frac(axis, pos)
    local r = dim.bounds[axis]
    local f = (pos - r.min) / (r.max - r.min)
    local dir = dim.axes[axis].direction
    if dir == "left" or dir == "up" then f = 1 - f end
    return f
  end
  local pos = { x = x, y = y }
  return frac("horizontal", pos[dim.axes.horizontal.field]), frac("vertical", pos[dim.axes.vertical.field])
end

return M
