/*
    One request from the extension, answered in the same frame.
    0: function, 1: JSON [request id, arguments]
*/
if (isRemoteExecuted) exitWith {};
params ["_function", "_data"];
(fromJSON _data) params ["_id", "_args"];

private _userOf = { // steam id -> getUserInfo, or []
    params ["_uid"];
    private _found = [];
    {
        private _info = getUserInfo _x;
        if (count _info > 10 && {(_info select 2) == _uid}) exitWith { _found = _info };
    } forEach allUsers;
    _found
};
private _unitOf = { // steam id -> living unit, or objNull
    private _info = _this call _userOf;
    if (_info isEqualTo []) exitWith { objNull };
    private _unit = _info select 10;
    if (isNull _unit || {!alive _unit}) then { objNull } else { _unit }
};
private _noBody = "the player is dead or still loading";

private _answer = switch (_function) do {
    case "inventory": {
        _args params ["_uid"];
        private _unit = [_uid] call _unitOf;
        private _rows = [];
        if (!isNull _unit) then {
            {
                private _class = _x;
                private _config = configNull;
                { if (isClass (configFile >> _x >> _class)) exitWith { _config = configFile >> _x >> _class } } forEach ["CfgWeapons", "CfgMagazines", "CfgGlasses", "CfgVehicles"];
                private _base = getText (_config >> "baseWeapon");
                if (_base != "") then { _class = _base };
                _rows pushBack [_class, _y, getText (_config >> "displayName")];
            } forEach uniqueUnitItems _unit;
        };
        [true, _rows]
    };
    case "give": {
        _args params ["_uid", "_class", "_amount"];
        private _unit = [_uid] call _unitOf;
        if (isNull _unit) then { [false, _noBody] } else { [true, [_unit, _class, _amount] call takaro_fnc_give] }
    };
    case "teleport": {
        _args params ["_uid", "_px", "_py", "_pz"];
        private _unit = [_uid] call _unitOf;
        if (isNull _unit) then { [false, _noBody] } else {
            if (_px < 0 || {_py < 0} || {_px > worldSize} || {_py > worldSize}) then { [false, "that position is outside the map"] } else {
                private _to = [_px, _py, _pz max getTerrainHeightASL [_px, _py]];
                if (isNull objectParent _unit) then {
                    _unit setPosASL _to;
                } else {
                    moveOut _unit;
                    [_unit, _to] spawn {
                        params ["_unit", "_to"];
                        private _until = diag_tickTime + 5;
                        waitUntil { isNull objectParent _unit || {diag_tickTime > _until} };
                        _unit setPosASL _to;
                    };
                };
                [true, true]
            }
        }
    };
    case "say": {
        _args params ["_uid", "_lines"];
        private _target = if (_uid == "") then { [2, -2] select isDedicated } else {
            private _info = [_uid] call _userOf;
            if (_info isEqualTo []) then { 0 } else { _info select 1 }
        };
        if (_target == 0) then { [false, "the player is not on the server"] } else {
            { _x remoteExecCall ["systemChat", _target] } forEach _lines;
            [true, true]
        }
    };
    case "kick": {
        _args params ["_uid", "_reason", "_password"];
        private _info = [_uid] call _userOf;
        if (_info isEqualTo []) then { [false, "the player is not on the server"] } else {
            _reason = _reason regexReplace ["[""\r\n]", "'"];
            _reason remoteExecCall ["systemChat", _info select 1];
            if (_password serverCommand format ["#kick ""%1"" %2", _uid, _reason]) then { [true, true] } else {
                [false, "the server refused the kick; check serverCommandPassword in server.cfg"]
            }
        }
    };
    case "command": {
        _args params ["_password", "_command"];
        if (_password serverCommand _command) then { [true, true] } else {
            [false, "the server refused the command; check serverCommandPassword in server.cfg"]
        }
    };
    case "status": {
        [true, format [
            "Arma 3 server, mission %1 on %2, %3 player(s), %4 FPS, running for %5 min",
            missionName, worldName, count allPlayers, round diag_fps, round (time / 60)
        ]]
    };
    case "time": {
        _args params ["_text"];
        private _parts = _text splitString ":";
        private _ok = true;
        if (_text != "") then {
            _ok = count _parts == 2 && {_text regexMatch "[0-9]{1,2}:[0-9]{2}"} && {parseNumber (_parts select 0) < 24} && {parseNumber (_parts select 1) < 60};
            if (_ok) then {
                private _hours = parseNumber (_parts select 0) + parseNumber (_parts select 1) / 60 - dayTime;
                if (_hours < 0) then { _hours = _hours + 24 };
                skipTime _hours;
            };
        };
        if (_ok) then { [true, format ["The time in the mission is %1", [dayTime, "HH:MM"] call BIS_fnc_timeToString]] } else { [false, "usage: time [HH:MM]"] }
    };
    case "sqf": {
        _args params ["_code"];
        private _result = call compile _code;
        [true, if (isNil "_result") then { "nil" } else { str _result }]
    };
    default { [false, "unknown request " + _function] };
};
_answer params ["_ok", "_value"];
"takaro" callExtension ("res|" + _id + (if (_ok) then { "|ok|" + toJSON _value } else { "|err|" + _value }));
