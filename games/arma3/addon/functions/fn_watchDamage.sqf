/*
    Remembers what last hit a soldier, animal or vehicle, so a grenade kill is not reported as a rifle kill.
    It sees only what belongs to the server: for a vehicle a player drives, the weapon in the killer's hands is reported.
*/
if (isRemoteExecuted) exitWith {};
params ["_unit"];
if !(_unit isKindOf "AllVehicles") exitWith {}; // soldiers and animals too
if (_unit getVariable ["takaro_watched", false]) exitWith {};
_unit setVariable ["takaro_watched", true];
// HandleDamage, because Dammaged only runs after EntityKilled. It returns nothing, so the damage stays as it is.
_unit addEventHandler ["HandleDamage", {
    params ["_unit", "", "", "_source", "_ammo", "", "_instigator"];
    // A burning wreck explodes with no author, and the game still credits whoever did damage before it.
    if (_ammo != "" && {!isNull _source || {!isNull _instigator} || {isNil { _unit getVariable "takaro_ammo" }}}) then {
        _unit setVariable ["takaro_ammo", _ammo];
    };
    nil
}];
