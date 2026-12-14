#include "conan/coverage.h"

#include "common.h"

namespace conan {

namespace {
// Generated from capabilities.json; keep both in step (tests/drift_test.py).
const Coverage kActions[] = {
    {"getPlayer", "live-supported", "native", "public Takaro player DTO or null", "Live 2026-10-03: MCP commandTrigger -> getPlayer answered online, and again with the client on the main menu (last record), no Takaro DTO error (El-Limon evidence native-stage2/L2a)", "Same snapshot as getPlayers; an offline player answers the last record seen in this process, else a minimal record from the requested id (Takaro rejects every no-player answer)."},
    {"getPlayers", "live-supported", "native", "public Takaro player DTO array", "Live 2026-10-03 rig 349 (native l2a, bridge stopped): MCP gameserverGetPlayers -> {gameId 76561198000735875, name Limon#67642, steamId, platformId, ip 192.168.129.15, ping}; client Player List shows werwerwer / Limon#67642 (El-Limon evidence native-stage2/L2a)", "Worker-thread safe self-reads (process_vm_readv): GameStateBase.PlayerArray -> PlayerState -> Owner controller; gameId = Steam64 from PlayerState.UniqueID (conan/identity, shared by every action and event; UserIDFromURLOptions only as a fallback), name PlayerNamePrivate, ip SavedNetworkAddress, ping ExactPing (PlayerState+824, checked once against GetPingInMilliseconds). No RCON."},
    {"getPlayerLocation", "live-supported", "native", "{ x: number, y: number, z: number }", "Live 2026-10-03: MCP trackingGetPlayerMovementHistory equals K2_GetActorLocation (probe) to the cm, follows a 68 m walk, and projects onto the client map arrow within 4 px (El-Limon evidence native-stage2/L2a)", "Worker read: Controller.Pawn -> RootComponent -> RelativeLocation, or ComponentToWorld (+0x210, checked against K2_GetActorLocation) when attached to a mount; the last known position while dead/offline."},
    {"getPlayerInventory", "live-supported", "native", "Takaro item DTO array", "Live 2026-10-03: MCP playerongameserverSearch inventory = client inventory screen (Stone 7, Plant Fiber 28, Stone Hatchet, Stone Pick, Stone Sword); durability quality equals GetFloatStat (0/100 -> 0, 37.5/180 -> 21); fists dropped; same after a rejoin (El-Limon evidence native-stage2/L2a)", "Worker read of the backpack, hotbar and equipment ItemInventory lists (torn-read checked, game-thread copy as fallback); stack and durability from the GameItem stat arrays (checked against GetIntStat/GetFloatStat); fist templates 51204/51205 dropped; amounts summed per code and durability %."},
    {"giveItem", "live-supported", "native", "{}", "Live 2026-10-03 rig 349 (El-Limon evidence native-stage2/L2b): MCP gameserverGiveItem Stone x1500 -> 2 AddItemTemplate stacks, 1000 + 500 in the client inventory; template id 10001 x7 after a death/respawn; x3 after the Steam64 fix; unknown code refused in the connector (Takaro's giveItem endpoint answers {} even then)", "ItemInventory.AddItemTemplate on ConanCharacter.GetBackpackInventory, one stack per call, looped until the amount is given and read back with GetNumberOfItemsByTemplate. The item code is a template id or an ItemNameToTemplateID row name (13 tables, 8,117 codes); unknown codes are refused. Quality is ignored (Conan items have no quality tier)."},
    {"listItems", "live-supported", "native", "Takaro item DTO array with display names", "Live 2026-10-03: Takaro syncItems -> 7521 rows; MCP itemSearch samples carry display names (Giant Symbol, Precepts of Zath, Reptilian Tasset (#52019)); inventory names match the client screen (El-Limon evidence native-stage2/L2a)", "/Game/Items/ItemTable rows with their localised names (worker FText decode checked against Conv_TextToString), codes from ItemNameToTemplateID; XX_/dev/test rows dropped, duplicate names get ' (#templateId)'. Built once per process."},
    {"listEntities", "live-supported", "native", "Takaro entity DTO array with display names", "Live 2026-10-03: Takaro syncEntities -> 6003 rows, MCP entitySearch samples carry display names and no class names (Rabbit, Imp, Hyena, Aardwolf Pup); entity-killed resolves 'Rabbit' through the same catalogue (El-Limon evidence native-stage2/L2a, hardtest-linux). Partial: the Conan client shows wildlife without a name, so there is no client-side name compare", "/Game/Systems/SpawnTable/SpawnDataTable rows: code = row name (also ConanCharacter.SourceSpawnTable on live NPCs), localised name, NPC class only in metadata. Built once per process."},
    {"listLocations", "live-supported", "native", "Takaro location DTO array", "Live 2026-10-24, Linux and Windows: with no player online, Takaro's automatic location sync right after connecting stored 255 Exiled Lands places (dimension exiled_lands) on a freshly registered server; the connector loaded the marker table itself (one game-thread job of 3 to 31 ms). Live 2026-10-03: the player stood 82 m from marker 'The Broken Highway' on the paved road (client)", "/Game/Systems/Map/MapMarkers_ConanSandbox named places of the loaded map with world coordinates and discovery radius. The game loads that table only when a player joins, so without a player the connector loads it once the world is up: KismetSystemLibrary LoadAsset_Blocking(Conv_SoftObjPathToSoftObjRef(MakeSoftObjectPath(path))) in one game-thread job. Declared on protocol 1 as locations.list, which enables Takaro's location markers on the map."},
    {"executeConsoleCommand", "live-supported", "native", "{ success: boolean, rawResult: string }", "Live 2026-10-03 rig 349: MCP gameserverExecuteCommand 'log LogTemp Verbose' (engine console) and 'WhatsMyId' (player console) return the server's own output lines as rawResult; admin-only 'SpawnItem 12001 3' as a non-admin put 3 Plant Fiber in the client inventory; 'listplayers' refused", "KismetSystemLibrary.ExecuteConsoleCommand in the first online player's console with the admin flag set and restored inside one game-thread job (the engine console when nobody is online). rawResult = the server log lines tagged with that frame (Conan commands answer through the log; unrelated lines of the same frame can appear). exit/quit and the RCON verbs (listplayers, kickplayer, banplayer, unbanplayer, listbans, broadcast, shutdown) are refused with the Takaro action to use."},
    {"sendMessage", "live-supported", "native", "{}", "Live 2026-10-03 on rig 349 (bridge stopped): MCP gameserverSendMessage global and directed (opts.recipient.gameId + senderNameOverride) -> native log delivered=1 each, both lines in the client chat (El-Limon evidence native-stage2/L1)", "ClientReceiveChatMessage on each online ConanPlayerController through ProcessEvent on the game thread; global, or directed by Steam64 / character name. The chat user name is opts.senderNameOverride, then takaro.json serverChatName, then Takaro."},
    {"getPlayerProgression", "live-supported", "native", "Takaro progression track array, null for an unknown player", "Live 2026-11-05 on build 25792439 with a real client: level, experience and progress equal the character screen (Level 15, 14,187/25,825); a level earned by a kill gave one player-level-changed 15 -> 16; a Potion of Bestial Memory gave one level down per attribute", "Worker read: ConanCharacter.m_StatHolder int stat list (ECharIntStatID Level and the six attributes) and BP_ProgressionSystem_C ExperiencePoints, LevelStart, LevelEnd. No game thread. The last reading while the character has no readable stats."},
    {"teleportPlayer", "live-supported", "native", "{}", "Live 2026-10-03 rig 349: MCP gameserverTeleportPlayer to Riverwatch Camp and to two road positions; server log TeleportPlayerServer + HandleTeleportStreamingDone, read-back xy distance 0, client screenshots at each place", "ConanPlayerController.TeleportPlayerServer (RunCheatCheck=false, SnapToGround=true), Conan's own teleport with area streaming and loading screen; read back with K2_GetActorLocation (x/y within 300 units; z snaps to the ground)."},
    {"testReachability", "live-supported", "native", "{ connectable: boolean, reason: string | null }", "Live 2026-10-03: MCP gameserverTestReachabilityForId -> {connectable:true, reason:null} from the native library with the bridge stopped; unknown-build path covered by tests/so_test.py", "In-process: connectable when the server build is pinned and the ProcessEvent hook is installed; an unknown build answers connectable=false with the reason."},
    {"kickPlayer", "live-supported", "native", "{}", "Live 2026-10-03 rig 349: MCP gameserverKickPlayer -> client back at the main menu, server log Player disconnected within 0.3 s, connector confirmed the player left the online list (twice, before and after the Steam64 fix)", "PlayerController.ClientReturnToMainMenuWithTextReason with the reason (FText from KismetTextLibrary.Conv_StringToText); succeeds only once the player has left the online list. The client returns to the menu without showing the reason text."},
    {"banPlayer", "live-supported", "native", "{}", "Live 2026-10-03 rig 349: offline ban then rejoin -> kicked 2.6 s after Join succeeded (K2_PostLogin hook + sweep); online timed ban -> kicked at once, lifted by the connector at expiresAt, rejoin allowed", "Connector ban list keyed by Steam64 in Saved/Config/Takaro/bans.json (atomic write), online and offline, permanent or timed (expiresAt); enforced by kicks after K2_PostLogin and a sweep over the online players. Conan's own blacklist cannot hold offline or timed bans and is not touched."},
    {"unbanPlayer", "live-supported", "native", "{}", "Live 2026-10-03 rig 349: MCP gameserverUnbanPlayer (player offline) -> bans.json empty, rejoin succeeded and stayed in game", "Removes the Steam64 from the connector ban list (works offline). Timed bans are lifted by the connector itself at expiry (Takaro sends no unban)."},
    {"listBans", "live-supported", "native", "Takaro ban DTO array", "Live 2026-10-03 rig 349: MCP gameserverListBans with a timed ban (expiresAt), a permanent ban (null) and empty", "The active entries of the connector ban list with player, reason and expiresAt. Takaro sends no name with an offline ban, so the name falls back to the Steam64."},
    {"shutdown", "live-supported", "native", "{}", "Live 2026-10-03 rig 349: MCP gameserverShutdown -> '[Server]: The server shuts down in 1 minute / 30 / 10 / 5..2 seconds' in the client chat, then FUnixPlatformMisc::RequestExit(0, UGameEngine::HandleExitCommand), client 'Connection lost', LogExit: Exiting and the container exited with code 0 three minutes later", "Answers first, then a chat countdown (TAKARO_CONAN_SHUTDOWN_SECONDS, default 60), then the engine's graceful exit: the console command 'exit' through KismetSystemLibrary.ExecuteConsoleCommand in the admin-context console job. No signature pin. The server needs about three minutes to unload after the exit."},
    {"getMapInfo", "schema-fallback", "native", "{ enabled: false, mapBlockSize: 0, maxZoom: 0, mapSizeX: 0, mapSizeY: 0, mapSizeZ: 0 }", "MCP gameserverGetMapInfo", "Protocol 0 only (Takaro refuses getMapInfo on protocol 1, where the connector declares the map capability instead: one Dimension per loaded map, source none, bounds from the server RegionDataTable); answers the disabled MapInfo DTO Takaro validates."},
    {"getMapTile", "unsupported", "native", "structured error", "MCP gameserverGetMapTile returns the structured error", "The server has no map art to render tiles from; on protocol 1 the map Dimension is source none and the operator uploads the in-game map image in Takaro."},
};
const Coverage kEvents[] = {
    {"player-connected", "live-supported", "native", "{ player }", "Live 2026-10-03 on rig 349 (bridge stopped): real joins via Continue -> MCP eventSearch player-connected 67c41992 (first join after a server restart), 6d40bab7 (rejoin), ed854f83; client in game (El-Limon evidence native-stage2/L2c)", "K2_PostLogin (BaseGameMode_C override) through the hook dispatch; Steam64 from PlayerState.UniqueID (FUniqueNetIdRepl), name and IP from the PlayerState, cached per controller. Sent once the controller possesses its character (Takaro drops a connect whose follow-up getPlayerLocation fails while the client is loading)."},
    {"player-disconnected", "live-supported", "native", "{ player }", "Live 2026-10-03: client Quit -> Exit To Main Menu -> MCP eventSearch player-disconnected 5363c0f4 0.9 s later; client on the main menu (El-Limon evidence native-stage2/L2c)", "K2_OnLogout through the hook dispatch, identity from the PostLogin cache (PlayerState is already null at logout). A player who leaves before spawning produces neither event."},
    {"chat-message", "live-supported", "native", "{ player, msg, channel, position? }", "Global and Local chat and Discord bridging have been live verified; position enrichment is pending live verification.", "ConanPlayerController.ServerSendChatMessage through the hook dispatch: Steam64 from the called controller's PlayerState.UniqueID, text and channel from ChatRpcData (Global and Local -> global, Clan -> team), and optional position from the controller's pawn."},
    {"player-death", "live-supported", "native", "{ player, attacker?, position?, msg }", "Live 2026-10-03: real fall death (death screen in the client) -> MCP player-death b0a1b71b msg 'died (fall damage)' with position; two real starvation deaths 27c82ee9, 6d357ac0 matching the server log CauseOfDeath. PvP attacker not tested (one client) (El-Limon evidence native-stage2/L2c)", "EventOnDeath transition to Dead on a player-controlled character, killer from OnOwnerKilled, cause from the last damage type; position from K2_GetActorLocation."},
    {"entity-killed", "live-supported", "native", "{ player, entity, weapon }", "Live 2026-10-03: client punched a Rabbit to death (+85 XP) -> MCP entity-killed 42cc2729 entity 'Rabbit' weapon 'Unarmed', server log KillerNameInput werwerwer; an NPC-on-NPC kill produced no event. A named weapon (GetItemName path) is not proven live yet (El-Limon evidence native-stage2/L2c)", "EventOnDeath transition to Dead on a non-player character whose last damage came from a ConanPlayerController; entity display name and weapon item name read inside the hook."},
    {"log", "live-supported", "native", "{ msg }", "Live 2026-10-03 on rig 349 (bridge stopped): Takaro log hook l2c-log-serverstats executed on three consecutive real LogServerStats lines 0.7-0.9 s after they were written (MCP eventSearch hook-executed; El-Limon evidence native-stage2/L2c)", "Worker-thread tail of ConanSandbox.log (follows the rotation at server start), redacted and rate limited below hosted Takaro's log budget (40 lines per 5 s, 250 per 30 s, a summary line for dropped lines), plus the connector's own critical notices."},
};

std::string Section(const Coverage* rows, size_t n, const char* shapeKey) {
    std::string o = "{";
    for (size_t i = 0; i < n; i++) {
        const Coverage& c = rows[i];
        o += std::string(i ? "," : "") + JsonStr(c.name) + ":{\"status\":" + JsonStr(c.status) +
             ",\"implementation\":" + JsonStr(c.implementation) + ",\"" + shapeKey + "\":" + JsonStr(c.shape) +
             ",\"verification\":" + JsonStr(c.verification) + ",\"reason\":" + JsonStr(c.reason) + "}";
    }
    return o + "}";
}
}  // namespace

const Coverage* ActionCoverage(const std::string& action) {
    for (auto& c : kActions)
        if (action == c.name) return &c;
    return nullptr;
}

const Coverage* EventCoverage(const std::string& type) {
    for (auto& c : kEvents)
        if (type == c.name) return &c;
    return nullptr;
}

std::vector<const Coverage*> ActionCoverages() {
    std::vector<const Coverage*> out;
    for (auto& c : kActions) out.push_back(&c);
    return out;
}

std::vector<const Coverage*> EventCoverages() {
    std::vector<const Coverage*> out;
    for (auto& c : kEvents) out.push_back(&c);
    return out;
}

std::string RegistryJson() {
    return "{\"functions\":" + Section(kActions, sizeof kActions / sizeof kActions[0], "responseShape") +
           ",\"events\":" + Section(kEvents, sizeof kEvents / sizeof kEvents[0], "payloadShape") + "}";
}

}  // namespace conan
