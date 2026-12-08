/*
    Runs on the server at every mission start: registers the event handlers and starts the 2 s report.
*/
if (isRemoteExecuted) exitWith {};
if (!isServer) exitWith {};

// In localNamespace, which clients cannot write to with publicVariable: these decide who said and did what.
localNamespace setVariable ["takaro_users", createHashMap];  // network id -> steam id
localNamespace setVariable ["takaro_units", createHashMap];  // netId of a unit -> steam id, known after death too
localNamespace setVariable ["takaro_tokens", createHashMap]; // chat token -> steam id
localNamespace setVariable ["takaro_hooked", createHashMap]; // network id -> true once the chat script was sent
localNamespace setVariable ["takaro_nextTick", 0];

addMissionEventHandler ["ExtensionCallback", {
    params ["_name", "_function", "_data"];
    if (_name == "takaro") then { [_function, _data] call takaro_fnc_request };
}];

addMissionEventHandler ["EachFrame", {
    if (diag_tickTime >= (localNamespace getVariable "takaro_nextTick")) then {
        localNamespace setVariable ["takaro_nextTick", diag_tickTime + 2];
        call takaro_fnc_tick;
    };
}];

addMissionEventHandler ["PlayerDisconnected", {
    params ["", "_uid", "", "", "", "_id"];
    "takaro" callExtension ("leave|" + toJSON [_uid]);
    (localNamespace getVariable "takaro_users") deleteAt _id;
    (localNamespace getVariable "takaro_hooked") deleteAt _id;
}];

// On a dedicated server this fires for global chat only; fn_hookChat covers the other channels.
addMissionEventHandler ["HandleChatMessage", {
    params ["_channel", "", "", "_text", "", "", "_id"];
    if (_channel == 0) then {
        private _uid = (localNamespace getVariable "takaro_users") getOrDefault [_id, ""];
        if (_uid != "") then { "takaro" callExtension ("chat|" + toJSON [_uid, 0, _text]) };
    };
    nil
}];

"takaro_chatOut" addPublicVariableEventHandler {
    params ["", "_value"];
    if !(_value isEqualType []) exitWith {};
    _value params [["_token", "", [""]], ["_channel", -1, [0]], ["_text", "", [""]]];
    private _uid = (localNamespace getVariable "takaro_tokens") getOrDefault [_token, ""];
    if (_uid != "" && {_channel > 0} && {_channel < 16}) then {
        "takaro" callExtension ("chat|" + toJSON [_uid, _channel, _text select [0, 1000]]);
    };
};

addMissionEventHandler ["EntityKilled", { call takaro_fnc_killed }];
addMissionEventHandler ["EntityCreated", { [_this] call takaro_fnc_watchDamage }];
addMissionEventHandler ["MPEnded", { "takaro" callExtension "end" }];

"takaro" callExtension ("mission|" + toJSON [missionName, worldName, worldSize]);
[worldName, true] call takaro_fnc_places;
[] spawn {
    { [_x] call takaro_fnc_watchDamage } forEach (allUnits + vehicles);
    call takaro_fnc_survey;
};
