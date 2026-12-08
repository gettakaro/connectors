/*
    Sends the named places of a world to the extension.
    0: world class, 1: true when that world is loaded, so heights are known
*/
if (isRemoteExecuted) exitWith {};
params ["_world", "_loaded"];
private _rows = [];
{
    private _name = getText (_x >> "name");
    private _pos = getArray (_x >> "position");
    if (_name != "" && {count _pos >= 2}) then {
        _pos params ["_px", "_py"];
        private _pz = if (_loaded) then { 0 max getTerrainHeightASL [_px, _py] } else { 0 };
        _rows pushBack [_name, _px toFixed 1, _py toFixed 1, _pz toFixed 1];
    };
} forEach ("true" configClasses (configFile >> "CfgWorlds" >> _world >> "Names"));
"takaro" callExtension ("places|" + toJSON _rows);
