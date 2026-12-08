/*
    Gives a player an item: worn when that slot is empty, else into the uniform, vest or backpack, and what does not
    fit on the ground at their feet.
    0: unit, 1: class, 2: amount. Returns [added, dropped].
*/
if (isRemoteExecuted) exitWith {};
params ["_unit", "_class", "_amount"];
private _left = _amount;
private _isBackpack = isClass (configFile >> "CfgVehicles" >> _class);
private _isMagazine = isClass (configFile >> "CfgMagazines" >> _class);
private _slot = getNumber (configFile >> "CfgWeapons" >> _class >> "ItemInfo" >> "type");

if (_isBackpack && {backpack _unit == ""}) then {
    _unit addBackpackGlobal _class;
    _left = _left - 1;
};
if (!_isBackpack) then {
    if (_slot == 801 && {uniform _unit == ""}) then { _unit forceAddUniform _class; _left = _left - 1 };
    // The inventory belongs to the player's client, so it does not change within this frame: ask once how many fit.
    private _fits = 0;
    private _high = _left;
    while { _fits < _high } do {
        private _middle = ceil ((_fits + _high) / 2);
        if (_unit canAdd [_class, _middle]) then { _fits = _middle } else { _high = _middle - 1 };
    };
    for "_i" from 1 to _fits do { _unit addItem _class };
    _left = _left - _fits;
};
if (_left > 0) then {
    // The inventory screen opens one pile at a time, so add to the one already at their feet.
    private _holder = nearestObject [_unit, "GroundWeaponHolder"];
    if (isNull _holder || {_holder distance _unit > 1.5}) then {
        _holder = createVehicle ["GroundWeaponHolder", [0, 0, 0], [], 0, "CAN_COLLIDE"];
        _holder setPosASL getPosASL _unit;
    };
    switch (true) do {
        case _isBackpack: { _holder addBackpackCargoGlobal [_class, _left] };
        case _isMagazine: { _holder addMagazineCargoGlobal [_class, _left] };
        case (getNumber (configFile >> "CfgWeapons" >> _class >> "type") in [1, 2, 4]): { _holder addWeaponCargoGlobal [_class, _left] };
        default { _holder addItemCargoGlobal [_class, _left] };
    };
};
[_amount - _left, _left]
