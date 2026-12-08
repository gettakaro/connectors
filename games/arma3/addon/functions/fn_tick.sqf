/*
    Reports who is on the server, every 2 s. The extension answers getPlayers and getPlayerLocation from it.
*/
if (isRemoteExecuted) exitWith {};
private _rows = [];
private _users = localNamespace getVariable "takaro_users";
private _units = localNamespace getVariable "takaro_units";
private _hooked = localNamespace getVariable "takaro_hooked";
private _ids = allUsers;
{
    private _info = getUserInfo _x;
    if (count _info > 10 && {!(_info select 7)}) then {
        _info params ["_id", "_owner", "_uid", "_name", "", "", "_state", "", "", "_network", "_unit"];
        _users set [_id, _uid];
        private _pos = [];
        if (!isNull _unit) then {
            _pos = getPosASL vehicle _unit apply { _x toFixed 2 };
            _units set [netId _unit, _uid];
        };
        _rows pushBack [_uid, _name, round (_network select 0), _pos, _state];
        if (_state == 10 && {!(_id in _hooked)}) then {
            _hooked set [_id, true];
            [_uid, _owner] call takaro_fnc_hookChat;
        };
    };
} forEach _ids;
"takaro" callExtension ("tick|" + toJSON _rows);
