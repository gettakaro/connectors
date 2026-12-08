/*
    Runs once when the server process starts, before any mission. Hands the item and entity catalogue of the loaded
    config (the game, DLC and mods) to the extension, then lets it connect to Takaro.
*/
if (isRemoteExecuted) exitWith {};
private _version = productVersion;
private _world = "takaro" callExtension ("boot|" + toJSON (((_version select 2) / 100 toFixed 2) + "." + ((_version select 3) toFixed 0)));

private _send = {
    params ["_kind", "_rows"];
    for "_i" from 0 to (count _rows - 1) step 200 do {
        "takaro" callExtension (_kind + "|" + toJSON (_rows select [_i, 200]));
    };
};

private _items = [];
private _ammoNames = createHashMap;
{
    private _name = getText (_x >> "displayName");
    // 1 rifle, 2 handgun, 4 launcher, 4096 binocular, 131072 everything worn, attached or carried
    if (_name != "" && {getNumber (_x >> "type") in [1, 2, 4, 4096, 131072]}) then {
        private _class = configName _x;
        // "arifle_MX_ACO_F" is arifle_MX_F with a scope on it: same name, and the scope is its own item
        private _base = getText (_x >> "baseWeapon");
        if (_base == "" || {_base == _class}) then {
            _items pushBack [_class, _name, getText (_x >> "descriptionShort")];
        };
    };
} forEach ("getNumber (_x >> 'scope') == 2" configClasses (configFile >> "CfgWeapons"));
{
    private _name = getText (_x >> "displayName");
    if (_name != "" && {getNumber (_x >> "mass") > 0} && {getNumber (_x >> "type") > 0}) then {
        _items pushBack [configName _x, _name, getText (_x >> "descriptionShort")];
        private _ammo = toLowerANSI getText (_x >> "ammo");
        if !(_ammo in _ammoNames) then { _ammoNames set [_ammo, _name] };
    };
} forEach ("getNumber (_x >> 'scope') == 2" configClasses (configFile >> "CfgMagazines"));
{
    private _name = getText (_x >> "displayName");
    if (_name != "" && {configName _x != "None"}) then { _items pushBack [configName _x, _name, ""] };
} forEach ("getNumber (_x >> 'scope') == 2" configClasses (configFile >> "CfgGlasses"));

private _entities = [];
{
    private _class = configName _x;
    private _name = getText (_x >> "displayName");
    if (_name != "") then {
        if (getNumber (_x >> "isBackpack") == 1) then {
            _items pushBack [_class, _name, ""];
        } else {
            if (["CAManBase", "Animal_Base_F", "LandVehicle", "Air", "Ship"] findIf { _class isKindOf _x } >= 0) then {
                private _faction = getText (configFile >> "CfgFactionClasses" >> getText (_x >> "faction") >> "displayName");
                _entities pushBack [_class, _name, [_faction, ""] select (_class isKindOf "Animal_Base_F")];
            };
        };
    };
} forEach ("getNumber (_x >> 'scope') == 2" configClasses (configFile >> "CfgVehicles"));

uiNamespace setVariable ["takaro_ammoNames", _ammoNames];
["items", _items] call _send;
["entities", _entities] call _send;
if (_world != "") then { [_world, false] call (uiNamespace getVariable "takaro_fnc_places") };
"takaro" callExtension "ready";
