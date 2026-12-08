/*
    The display name of what a player killed with.
    0: victim, 1: killer (a vehicle or the player), 2: the player
*/
if (isRemoteExecuted) exitWith {};
params ["_victim", "_killer", "_player"];
private _vehicle = objectParent _player;
if (isNull _vehicle && {!(_killer isKindOf "CAManBase")}) then { _vehicle = _killer };
if (!isNull _vehicle) exitWith { getText (configOf _vehicle >> "displayName") };

private _ammo = _victim getVariable ["takaro_ammo", ""];
private _simulation = toLowerANSI getText (configFile >> "CfgAmmo" >> _ammo >> "simulation");
if (_ammo != "" && {_simulation in ["shotgrenade", "shotmine", "shottimebomb", "shotdirectionalbomb", "shotboundingmine", "shotcm"] || {_ammo isKindOf ["GrenadeHand", configFile >> "CfgAmmo"]}}) exitWith {
    (uiNamespace getVariable ["takaro_ammoNames", createHashMap]) getOrDefault [toLowerANSI _ammo, "Explosive"]
};
private _weapon = currentWeapon _player;
if (_weapon == "") exitWith { "Unarmed" };
getText (configFile >> "CfgWeapons" >> _weapon >> "displayName")
