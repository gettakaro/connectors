/*
    Sends a player's client the few lines that report what that player writes in side, group, vehicle, direct and
    custom channels, which a dedicated server never sees. Each client gets its own token, so no client can speak for
    another player. Global chat is read on the server.
    0: steam id, 1: owner
*/
if (isRemoteExecuted) exitWith {};
params ["_uid", "_owner"];
private _token = "takaro" callExtension "token";
if (_token == "") exitWith {}; // RELAY_ALL_CHAT=false
(localNamespace getVariable "takaro_tokens") set [_token, _uid];

[_token, {
    if (!hasInterface) exitWith {};
    if (!isNil "takaro_chatHandler") then { removeMissionEventHandler ["HandleChatMessage", takaro_chatHandler] };
    takaro_chatHandler = addMissionEventHandler ["HandleChatMessage", {
        params ["_channel", "_from", "", "_text", "_person"];
        if (_channel > 0 && {_channel < 16} && {_from == clientOwner} && {_person isEqualTo player}) then {
            takaro_chatOut = [_thisArgs select 0, _channel, _text];
            publicVariableServer "takaro_chatOut";
        };
        nil
    }, [_this]];
}] remoteExecCall ["call", _owner];
