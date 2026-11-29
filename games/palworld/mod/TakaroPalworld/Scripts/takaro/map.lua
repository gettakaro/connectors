-- The Takaro protocol 1 map Dimensions of Palworld. No game symbols here.
--
-- The dedicated server ships no map art (its pak has the map textures stripped) and the connector ships none, so
-- every Dimension is `source: none`: Takaro draws a grid with the player dots until the operator uploads the in-game
-- map image in the dashboard. The bounds are the server's own DT_WorldMapUIData rows (world cm):
--   MainMap  landScapeRealPositionMin (-1099400, -724400), Max (349400, 724400)   texture T_WorldMap
--   Tree     landScapeRealPositionMin (347351.5, -818197), Max (689148.5, -476400) texture T_TreeMap
-- The in-game map draws world +X up (north) and world +Y to the right (east). Positions keep getPlayerLocation's
-- units (UE world cm), so the player dots line up without conversion.
local M = {}

M.PALPAGOS = "palpagos"
M.WORLDTREE = "worldtree"
M.DIMENSION_ID = M.PALPAGOS -- the default Dimension

M.DIMENSIONS = {
  { id = M.PALPAGOS, name = "Palpagos Islands", minX = -1099400, maxX = 349400, minY = -724400, maxY = 724400 },
  { id = M.WORLDTREE, name = "World Tree", minX = 347351.5, maxX = 689148.5, minY = -818197, maxY = -476400 },
}

M.AXES = { horizontal = { field = "y", direction = "right" }, vertical = { field = "x", direction = "up" } }

local function finite(v) return type(v) == "number" and v == v and v ~= math.huge and v ~= -math.huge end

-- The Dimension a world position belongs to: the World Tree only inside its rectangle and north of the main map's
-- top edge (the two rectangles overlap in a 20 m strip, which stays on the main map).
function M.dimension_of(x, y)
  if not (finite(x) and finite(y)) then return M.PALPAGOS end
  local t, main = M.DIMENSIONS[2], M.DIMENSIONS[1]
  if x > main.maxX and x >= t.minX and x <= t.maxX and y >= t.minY and y <= t.maxY then return M.WORLDTREE end
  return M.PALPAGOS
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
  return frac("horizontal", y), frac("vertical", x)
end

return M
