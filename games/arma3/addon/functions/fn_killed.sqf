/*
    EntityKilled on the server: a player's death, or a soldier, animal or vehicle killed by a player.
*/
if (isRemoteExecuted) exitWith {};
params ["_victim", "_killer", "_instigator"];
private _uidOf = {
    params ["_unit"];
    if (isNull _unit) exitWith { "" };
    private _uid = getPlayerUID _unit;
    if (_uid == "" || {_uid == "_SP_AI_"}) then { _uid = (localNamespace getVariable "takaro_units") getOrDefault [netId _unit, ""] };
    _uid
};
if (isNull _instigator) then { _instigator = (UAVControl vehicle _killer) select 0 };
if (isNull _instigator) then { _instigator = effectiveCommander _killer };
if (isNull _instigator) then { _instigator = _killer };
private _attacker = [_instigator] call _uidOf;
private _pos = getPosASL _victim apply { _x toFixed 2 };

private _dead = [_victim] call _uidOf;
if (_dead != "") exitWith {
    "takaro" callExtension ("death|" + toJSON [_dead, _pos, _attacker]);
};
if (_attacker == "") exitWith {};
if (["CAManBase", "Animal_Base_F", "LandVehicle", "Air", "Ship"] findIf { _victim isKindOf _x } < 0) exitWith {};
"takaro" callExtension ("kill|" + toJSON [
    _attacker, typeOf _victim, getText (configOf _victim >> "displayName"),
    [_victim, _killer, _instigator] call takaro_fnc_weaponName, _pos
]);
