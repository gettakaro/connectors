/*
    Measures the terrain for the Takaro map, once per world: heights, trees, roads and buildings. Scheduled; works at
    most 1 ms per frame while players are on (3 ms on an empty server). The extension draws the map and keeps it.
*/
if (isRemoteExecuted) exitWith {};
private _wanted = "takaro" callExtension "map|begin";
if (_wanted in ["have", "off", ""]) exitWith {};
(parseSimpleArray _wanted) params ["_heights", "_trees"];

private _frameStart = diag_tickTime;
private _breathe = {
    if (diag_tickTime - _frameStart > ([0.003, 0.001] select (count allPlayers > 0))) then {
        uiSleep 0.001;
        _frameStart = diag_tickTime;
    };
};

private _cell = worldSize / _heights;
for "_row" from 0 to (_heights - 1) do {
    private _values = [];
    private _py = (_row + 0.5) * _cell;
    for "_column" from 0 to (_heights - 1) step 32 do {
        for "_i" from _column to (_column + 31) do { _values pushBack round getTerrainHeightASL [(_i + 0.5) * _cell, _py] };
        call _breathe;
    };
    "takaro" callExtension ("map|h|" + str _row + "|" + str _values);
};

_cell = worldSize / _trees;
private _radius = _cell * 0.5642; // a circle with the area of the cell
for "_row" from 0 to (_trees - 1) do {
    private _values = [];
    for "_column" from 0 to (_trees - 1) do {
        private _centre = [(_column + 0.5) * _cell, (_row + 0.5) * _cell];
        private _count = if (getTerrainHeightASL _centre < -2) then { 0 } else { count nearestTerrainObjects [_centre, ["TREE", "SMALL TREE"], _radius, false, true] };
        // trees per 1000 m2 x 10, so worlds of every size look the same
        _values pushBack round (_count * 10000 / (_cell * _cell));
        call _breathe;
    };
    "takaro" callExtension ("map|t|" + str _row + "|" + str _values);
};

private _step = 200;
private _buildings = ["BUILDING", "HOUSE", "CHURCH", "CHAPEL", "BUNKER", "FORTRESS", "HOSPITAL", "FUELSTATION", "LIGHTHOUSE", "TRANSMITTER"];
for "_wy" from 0 to worldSize step _step do {
    for "_wx" from 0 to worldSize step _step do {
        private _centre = [_wx + _step / 2, _wy + _step / 2];
        private _inCell = { // every object belongs to one cell only
            params ["_ox", "_oy"];
            _ox >= _wx && {_oy >= _wy} && {_ox < _wx + _step} && {_oy < _wy + _step}
        };
        private _roads = [];
        {
            if (getPosASL _x call _inCell) then {
                (getRoadInfo _x) params ["_type", "_width", "", "", "", "", "_from", "_to"];
                if (_type != "HIDE" && {_from isEqualType []} && {count _from > 1} && {count _to > 1}) then {
                    _roads pushBack [(_from select 0) toFixed 1, (_from select 1) toFixed 1, (_to select 0) toFixed 1, (_to select 1) toFixed 1, _width, parseNumber (_type == "MAIN ROAD")];
                };
            };
        } forEach (_centre nearRoads (_step * 0.72));
        if (_roads isNotEqualTo []) then { "takaro" callExtension ("map|r|" + toJSON _roads) };
        call _breathe;

        private _houses = [];
        {
            private _pos = getPosASL _x;
            if (_pos call _inCell) then {
                _houses pushBack [(_pos select 0) toFixed 1, (_pos select 1) toFixed 1, ((boundingBoxReal _x select 2) * 0.28) toFixed 1];
            };
        } forEach nearestTerrainObjects [_centre, _buildings, _step * 0.72, false, true];
        if (_houses isNotEqualTo []) then { "takaro" callExtension ("map|o|" + toJSON _houses) };
        call _breathe;
    };
};
"takaro" callExtension "map|done";
