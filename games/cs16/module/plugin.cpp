// The Metamod plugin: the only part of the connector that touches the game. It tells the Takaro core what happens and
// carries out what the core asks, always on the game thread.
#include "abi.h"
#include "core.h"
#include "json.h"
#include "rehlds.h"
#include <time.h>

#ifdef _WIN32
#include <windows.h>
#define EXPORT extern "C" __declspec(dllexport)
#else
#define EXPORT extern "C" __attribute__((visibility("default")))
#define WINAPI
#endif

#ifndef TAKARO_VERSION
#define TAKARO_VERSION "0.0.0"
#endif

static enginefuncs_t eng;
static globalvars_t *globals;
static meta_globals_t *meta;
static gamedll_funcs_t *game;
static mutil_funcs_t *util;

static plugin_info_t info = {
	META_INTERFACE_VERSION, "Takaro", TAKARO_VERSION, __DATE__, "Takaro", "https://takaro.io/", "TAKARO", PT_CHANGELEVEL, PT_NEVER,
};

enum { MAX_PLAYERS = 32, AMMO_TYPES = 32 };

struct Player {
	bool connected;     // between ClientConnect and ClientDisconnect; survives a map change
	bool seen;          // was in the game at least once
	bool in_game;       // has an entity in the running map
	double waiting;     // since when a player of the last map is loading the new one
	char auth[64];
	char ip[48];
	char team[16];      // TERRORIST, CT, SPECTATOR or UNASSIGNED
	int ammo[AMMO_TYPES];
	int money;          // -1 until the game says
	bool helmet, defuser;
};

// Where the game keeps a player's money, in ints. Used only while it holds what the game itself shows on the HUD.
#ifdef _WIN32
enum { MONEY = 115 };
#else
enum { MONEY = 120 };
#endif
static bool money_found;  // the place is right: it once held the amount on a HUD

static Player players[MAX_PLAYERS + 1];
static bool map_running;
static int msg_say, msg_death, msg_money, msg_armor, msg_ammo, msg_icon, msg_team;

static double now()
{
#ifdef _WIN32
	return GetTickCount64() / 1000.0;
#else
	timespec t;
	clock_gettime(CLOCK_MONOTONIC, &t);
	return t.tv_sec + t.tv_nsec / 1e9;
#endif
}

static const char *text_of(int s) { return s ? eng.pfnSzFromIndex(s) : ""; }
static edict_t *entity_of(int slot) { return eng.pfnPEntityOfEntIndex(slot); }
static bool is_bot(edict_t *e) { return (e->v.flags & FL_FAKECLIENT) != 0; }
static bool alive(edict_t *e) { return e->v.deadflag == 0 && e->v.health > 0; }

static int slot_of(edict_t *e)
{
	int i = e ? eng.pfnIndexOfEdict(e) : 0;
	return i >= 1 && i <= globals->maxClients && i <= MAX_PLAYERS ? i : 0;
}

static void copy(char *out, size_t size, const char *in) { snprintf(out, size, "%.*s", int(size) - 1, in ? in : ""); }

static void refresh_auth(int slot)
{
	const char *auth = eng.pfnGetPlayerAuthId(entity_of(slot));
	if (auth && *auth)
		copy(players[slot].auth, sizeof players[slot].auth, auth);
}

// ---------------------------------------------------------------- what the game tells its players

// The message being written, when it is one the connector reads.
static struct {
	int type;
	int slot;
	int fields;
	int number[4];
	char text[32];
} message;

static int sayer; // who is typing a chat line right now
static bool say_shown;

static void field(int value)
{
	if (message.type && message.fields < 4)
		message.number[message.fields++] = value;
}

static void death_message()
{
	int killer = message.number[0], victim = message.number[1];
	if (victim < 1 || victim > MAX_PLAYERS)
		return;
	if (killer < 1 || killer > MAX_PLAYERS)
		killer = 0;
	edict_t *v = entity_of(victim);
	if (!v)
		return;
	Json j;
	if (!is_bot(v)) {
		j.open('[').str(players[victim].auth).vec(v->v.origin).str(killer ? players[killer].auth : "").close(']');
		takaro_event("death", j.text());
	} else if (killer && killer != victim && !is_bot(entity_of(killer))) {
		const char *code = strcmp(players[victim].team, "CT") ? "bot_t" : "bot_ct";
		j.open('[').str(players[killer].auth).str(code).str(message.text).vec(v->v.origin).close(']');
		takaro_event("kill", j.text());
	}
}

static void on_message_begin(int, int type, const float *, edict_t *to)
{
	meta->mres = MRES_IGNORED;
	message.type = 0;
	if (type <= 0)
		return;
	if (type == msg_say) {
		say_shown = true;
		return;
	}
	if (type == msg_death || type == msg_team)
		message.slot = 0;
	else if (type == msg_money || type == msg_armor || type == msg_ammo || type == msg_icon) {
		if (!(message.slot = slot_of(to)))
			return;
	} else
		return;
	message.type = type;
	message.fields = 0;
	memset(message.number, 0, sizeof message.number);
	message.text[0] = 0;
}

static void on_write_number(int value)
{
	meta->mres = MRES_IGNORED;
	field(value);
}

static void on_write_string(const char *s)
{
	meta->mres = MRES_IGNORED;
	if (message.type && !message.text[0])
		copy(message.text, sizeof message.text, s);
}

static void on_message_end()
{
	meta->mres = MRES_IGNORED;
	int type = message.type;
	message.type = 0;
	if (!type)
		return;
	Player &p = players[message.slot];
	const int *n = message.number;
	if (type == msg_money) {
		p.money = n[0];
		const int *data = (const int *)entity_of(message.slot)->pvPrivateData;
		if (n[0] > 0 && data && data[MONEY] == n[0])
			money_found = true;
	}
	else if (type == msg_armor)
		p.helmet = n[0] != 0;
	else if (type == msg_ammo) {
		if (n[0] >= 0 && n[0] < AMMO_TYPES)
			p.ammo[n[0]] = n[1];
	} else if (type == msg_icon) {
		if (!strcmp(message.text, "defuser"))
			p.defuser = n[0] != 0;
	} else if (type == msg_team) {
		if (n[0] >= 1 && n[0] <= MAX_PLAYERS)
			copy(players[n[0]].team, sizeof players[0].team, message.text);
	} else
		death_message();
}

// The weapon in a player's hands, from the model they see: "models/v_ak47.mdl" is ak47.
static void weapon_in_hand(edict_t *e, char *out, size_t size)
{
	const char *model = strstr(text_of(e->v.viewmodel), "v_");
	copy(out, size, model ? model + 2 : "");
	if (char *dot = strchr(out, '.'))
		*dot = 0;
}

// The game writes its own log through here, also when logging is off.
static void on_alert(int type, const char *format, ...)
{
	meta->mres = MRES_IGNORED;
	if (type != at_logged)
		return;
	char line[1024];
	va_list ap;
	va_start(ap, format);
	vsnprintf(line, sizeof line, format, ap);
	va_end(ap);
	takaro_event("log", line);

	// A killed hostage is only in the log: "Al<3><STEAM_0:1:2><CT>" triggered "Killed_A_Hostage"
	const char *const deed = ">\" triggered \"Killed_A_Hostage\"";
	if (!strstr(line, deed))
		return;
	for (int i = 1; i <= globals->maxClients && i <= MAX_PLAYERS; i++) {
		Player &p = players[i];
		edict_t *killer = entity_of(i);
		if (!p.in_game || !p.auth[0] || is_bot(killer))
			continue;
		// Compared from the first character: a player can type the rest of such a line in the chat.
		char who[200];
		size_t n = snprintf(who, sizeof who, "\"%s<%d><%s><", text_of(killer->v.netname), eng.pfnGetPlayerUserId(killer), p.auth);
		if (n >= sizeof who || strncmp(line, who, n))
			continue;
		const char *team_end = strchr(line + n, '>');
		if (!team_end || strncmp(team_end, deed, strlen(deed)))
			continue;
		const float *where = killer->v.origin;
		edict_t *world = entity_of(0);
		for (edict_t *h = nullptr; (h = eng.pfnFindEntityByString(h, "classname", "hostage_entity")) && h != world;)
			if (h->v.health <= 0 && h->v.deadflag == 0)
				where = h->v.origin;
		char weapon[32];
		weapon_in_hand(killer, weapon, sizeof weapon);
		Json j;
		j.open('[').str(p.auth).str("hostage").str(weapon).vec(where).close(']');
		takaro_event("kill", j.text());
		return;
	}
}

// ---------------------------------------------------------------- players

static void left(Player &p)
{
	Json j;
	j.str(p.auth);
	takaro_event("leave", j.text());
	p = Player();
}

static int on_client_connect(edict_t *e, const char *, const char *address, char reject[128])
{
	meta->mres = MRES_IGNORED;
	int slot = slot_of(e);
	if (!slot)
		return 1;
	Player &p = players[slot];
	const Player before = p;
	p = Player();
	p.money = -1;
	p.connected = true;
	copy(p.ip, sizeof p.ip, address);
	if (char *port = strchr(p.ip, ':'))
		*port = 0;
	if (!strcmp(p.ip, "loopback"))
		p.ip[0] = 0;
	refresh_auth(slot);
	// Everyone connects again for a new map, and is still the same visitor.
	if (before.seen && !strcmp(before.auth, p.auth)) {
		p.seen = true;
		p.waiting = before.waiting;
	}
	char why[128];
	if (takaro_banned(p.auth, why, sizeof why)) {
		copy(reject, 128, why);
		p = Player();
		meta->mres = MRES_SUPERCEDE;
		return 0;
	}
	return 1;
}

static double next_report;

static void on_client_put_in_server_post(edict_t *e)
{
	meta->mres = MRES_IGNORED;
	int slot = slot_of(e);
	if (!slot)
		return;
	Player &p = players[slot];
	p.connected = p.seen = p.in_game = true;
	p.helmet = p.defuser = false;
	memset(p.ammo, 0, sizeof p.ammo);
	refresh_auth(slot);
	next_report = 0; // the core must know them before anything they do
}

static void on_client_disconnect(edict_t *e)
{
	meta->mres = MRES_IGNORED;
	int slot = slot_of(e);
	if (!slot)
		return;
	// For a new map the engine unloads the old one and disconnects everyone, but nobody leaves.
	Player &p = players[slot];
	if (p.seen && map_running)
		left(p);
	else if (!p.seen)
		p = Player();
}

static void on_client_command(edict_t *e)
{
	meta->mres = MRES_IGNORED;
	const char *verb = eng.pfnCmd_Argv(0);
	sayer = verb && (!strcmp(verb, "say") || !strcmp(verb, "say_team")) ? slot_of(e) : 0;
	say_shown = false;
}

static void on_client_command_post(edict_t *e)
{
	meta->mres = MRES_IGNORED;
	int slot = sayer;
	sayer = 0;
	if (!slot || slot != slot_of(e) || is_bot(e))
		return;
	// The game stays silent on a line it refuses (typed too fast). Another plugin may have taken the line as a command.
	if (!say_shown && meta->status < MRES_SUPERCEDE)
		return;
	const char *typed = eng.pfnCmd_Args();
	char line[256];
	if (typed && *typed == '"') {
		copy(line, sizeof line, typed + 1);
		size_t n = strlen(line);
		if (n && line[n - 1] == '"')
			line[n - 1] = 0;
	} else
		copy(line, sizeof line, typed);
	Json j;
	j.open('[').str(players[slot].auth).flag(!strcmp(eng.pfnCmd_Argv(0), "say_team")).str(line).close(']');
	takaro_event("chat", j.text());
}

static void report_players()
{
	Json j;
	j.open('[');
	for (int i = 1; i <= globals->maxClients && i <= MAX_PLAYERS; i++) {
		Player &p = players[i];
		if (!p.connected || !p.seen || (!p.in_game && now() - p.waiting > 120))
			continue;
		edict_t *e = entity_of(i);
		if (!e || (p.in_game && is_bot(e)))
			continue;
		int ping = 0, loss = 0;
		if (p.in_game) {
			refresh_auth(i);
			eng.pfnGetPlayerStats(e, &ping, &loss);
		}
		j.open('[').str(p.auth).str(text_of(e->v.netname)).integer(ping);
		if (p.in_game)
			j.vec(e->v.origin);
		else
			j.raw("null");
		j.str(p.ip).close(']');
	}
	j.close(']');
	takaro_event("tick", j.text());
}

// ---------------------------------------------------------------- the map

// Zones are boxes in the air: puts the middle of one on the ground below it.
static void floor_of(const edict_t *e, vec3_t out)
{
	for (int i = 0; i < 3; i++)
		out[i] = (e->v.absmin[i] + e->v.absmax[i]) / 2;
	vec3_t down = {out[0], out[1], out[2] - 1024};
	TraceResult tr;
	eng.pfnTraceHull(out, down, 1, HULL_HUMAN, nullptr, &tr);
	if (!tr.start_solid && !tr.all_solid && tr.fraction < 1)
		memcpy(out, tr.end, sizeof(vec3_t));
}

static void on_server_activate_post(edict_t *, int, int)
{
	meta->mres = MRES_IGNORED;
	struct { int *id; const char *name; } ids[] = {
		{&msg_say, "SayText"}, {&msg_death, "DeathMsg"}, {&msg_money, "Money"}, {&msg_armor, "ArmorType"},
		{&msg_ammo, "AmmoX"}, {&msg_icon, "StatusIcon"}, {&msg_team, "TeamInfo"},
	};
	for (auto &m : ids)
		*m.id = util->pfnGetUserMsgID(&info, m.name, nullptr);

	static const char *const points[] = {
		"info_player_start", "info_player_deathmatch", "info_vip_start", "info_bomb_target", "info_hostage_rescue", "hostage_entity", "monster_scientist",
	};
	static const char *const zones[] = {"func_bomb_target", "func_hostage_rescue", "func_vip_safetyzone", "func_escapezone"};
	Json j;
	j.open('[').str(text_of(globals->mapname)).open('[');
	edict_t *world = entity_of(0);
	for (auto c : points)
		for (edict_t *e = nullptr; (e = eng.pfnFindEntityByString(e, "classname", c)) && e != world;)
			j.open('[').str(c).num(e->v.origin[0]).num(e->v.origin[1]).num(e->v.origin[2]).close(']');
	for (auto c : zones)
		for (edict_t *e = nullptr; (e = eng.pfnFindEntityByString(e, "classname", c)) && e != world;) {
			vec3_t at;
			floor_of(e, at);
			j.open('[').str(c).num(at[0]).num(at[1]).num(at[2]).close(']');
		}
	j.close(']').close(']');
	map_running = true;
	takaro_event("map", j.text());
}

// ---------------------------------------------------------------- what Takaro asks

enum { MAX_FIELDS = 64 };

static struct {
	int id; // -1: no command is running
	bool listening;
	char verb[64];
	char *out;
	size_t len;
} command = {-1, false, {}, nullptr, 0};

static bool reads_console;
static const size_t OUTPUT = 16000;

static void on_console(const char *text)
{
	if (!command.listening)
		return;
	size_t n = strlen(text);
	if (n > OUTPUT - command.len)
		n = OUTPUT - command.len;
	memcpy(command.out + command.len, text, n);
	command.len += n;
	command.out[command.len] = 0;
}

static void command_begins() { command.listening = command.id >= 0 && reads_console; }

static void command_ends()
{
	if (command.id < 0)
		return;
	if (!command.len) {
		// Setting a value prints nothing, so say what it is now.
		cvar_t *v = eng.pfnCVarGetPointer(command.verb);
		if (v && !(v->flags & FCVAR_PROTECTED))
			snprintf(command.out, OUTPUT, "\"%s\" is \"%s\"", v->name, v->string);
		else
			snprintf(command.out, OUTPUT, reads_console ? "The server ran the command; it printed nothing." :
				"The server ran the command. Its output can only be read on ReHLDS.");
	}
	Json j;
	j.str(command.out);
	int id = command.id;
	command.id = -1;
	command.listening = false;
	takaro_answer(id, 1, j.text());
}

// Runs between two markers of our own, at the moment the server runs its commands: a map change from inside a frame
// would pull the map from under the game.
static void run_command(int id, const char *line)
{
	if (command.id >= 0) {
		takaro_answer(id, 0, "the server is still busy with the last command");
		return;
	}
	if (!command.out && !(command.out = (char *)malloc(OUTPUT + 1))) {
		takaro_answer(id, 0, "out of memory");
		return;
	}
	command.id = id;
	command.len = 0;
	command.out[0] = 0;
	copy(command.verb, sizeof command.verb, line);
	if (char *space = strchr(command.verb, ' '))
		*space = 0;
	char text[700];
	if (snprintf(text, sizeof text, "takaro_command_begins\n%s\ntakaro_command_ends\n", line) >= (int)sizeof text) {
		command.id = -1;
		takaro_answer(id, 0, "the command is too long");
		return;
	}
	eng.pfnServerCommand(text);
}

static int find_player(const char *tail)
{
	for (int i = 1; i <= globals->maxClients && i <= MAX_PLAYERS; i++) {
		const char *colon = players[i].connected ? strchr(players[i].auth, ':') : nullptr;
		if (colon && !strcmp(colon + 1, tail) && !strncmp(players[i].auth, "STEAM_", 6))
			return i;
	}
	return 0;
}

static void say_to(int slot, const char *line)
{
	eng.pfnMessageBegin(MSG_ONE, msg_say, nullptr, entity_of(slot));
	eng.pfnWriteByte(slot);
	eng.pfnWriteString(line);
	eng.pfnMessageEnd();
}

// Other plugins change the field without the HUD message coming past here, so the field counts, not the last message.
static int *money_of(int slot)
{
	int *data = (int *)entity_of(slot)->pvPrivateData;
	return data && (money_found || data[MONEY] == players[slot].money) ? data + MONEY : nullptr;
}

static edict_t *touch_item(edict_t *who, const char *classname)
{
	edict_t *item = eng.pfnCreateNamedEntity(eng.pfnAllocString(classname));
	if (!item || item->free)
		return nullptr;
	for (int i = 0; i < 3; i++)
		item->v.origin[i] = who->v.origin[i];
	item->v.spawnflags |= SF_NORESPAWN;
	game->dll->pfnSpawn(item);
	if (item->free)
		return nullptr;
	game->dll->pfnTouch(item, who);
	return item;
}

static void remove_item(edict_t *item)
{
	if (item && !item->free && !(item->v.flags & FL_KILLME))
		eng.pfnRemoveEntity(item);
}

// Gives up to `amount`, one by one, as long as the player can take them. `number` and `limit` depend on the kind.
static int give(int slot, const char *kind, const char *classname, int amount, int number, int limit, int each, const char **why)
{
	Player &p = players[slot];
	edict_t *e = entity_of(slot);
	if (!alive(e) || (strcmp(p.team, "CT") && strcmp(p.team, "TERRORIST"))) {
		*why = "dead";
		return 0;
	}
	const char *model = eng.pfnInfoKeyValue(eng.pfnGetInfoKeyBuffer(e), "model");
	const bool vip = model && !strcmp(model, "vip"); // may hold a pistol and nothing else
	*why = "full";
	if (!strcmp(kind, "money")) {
		int *money = money_of(slot);
		if (!money) {
			*why = "money";
			return 0;
		}
		cvar_t *most = eng.pfnCVarGetPointer("mp_maxmoney");
		int room = (most ? (int)most->value : 16000) - *money;
		int n = amount < room ? amount : room;
		if (n <= 0)
			return 0;
		*money += n;
		p.money = *money;
		eng.pfnMessageBegin(MSG_ONE, msg_money, nullptr, e);
		eng.pfnWriteLong(*money);
		eng.pfnWriteByte(1);
		eng.pfnMessageEnd();
		return n;
	}
	int given = 0;
	for (; given < amount; given++) {
		edict_t *item = nullptr;
		if (!strcmp(kind, "weapon")) {
			if (e->v.weapons & limit)
				break;
			item = touch_item(e, classname);
			if (!(e->v.weapons & (1 << number))) {
				remove_item(item);
				*why = "team";
				break;
			}
			continue; // the weapon is the player's now
		}
		if (!strcmp(kind, "ammo")) {
			if (p.ammo[number] >= limit)
				break;
			if (vip && strncmp(classname, "ammo_", 5)) {
				*why = "team";
				break;
			}
			if (!(item = touch_item(e, classname)))
				break;
			p.ammo[number] += each;
			if (p.ammo[number] > limit)
				p.ammo[number] = limit;
			if (item && !item->free && item->v.owner == e)
				continue; // the first grenade of its kind is a weapon in the player's hands
		} else if (!strcmp(classname, "item_thighpack")) {
			if (vip || strcmp(p.team, "CT")) {
				*why = "team";
				break;
			}
			if (p.defuser)
				break;
			// The game shows a defuser, a helmet and the armor at once when the player has taken it.
			item = touch_item(e, classname);
			if (!p.defuser) {
				remove_item(item);
				break;
			}
		} else {
			const bool suit = !strcmp(classname, "item_assaultsuit");
			if (e->v.armorvalue >= 100 && (p.helmet || !suit))
				break;
			item = touch_item(e, classname);
			if (e->v.armorvalue < 100 || (suit && !p.helmet)) {
				remove_item(item);
				break;
			}
		}
		remove_item(item);
	}
	return given;
}

// Room for a standing player at `at`, or a little above it: coordinates often lie on the floor, not in it.
static bool find_room(edict_t *who, vec3_t at)
{
	for (int up = 0; up <= 72; up += 4) {
		vec3_t spot = {at[0], at[1], at[2] + up};
		TraceResult tr;
		eng.pfnTraceHull(spot, spot, 0, HULL_HUMAN, who, &tr);
		if (!tr.start_solid && !tr.all_solid) {
			at[2] = spot[2];
			return true;
		}
	}
	return false;
}

static void handle(int id, char **arg, int count)
{
	const char *function = arg[0];
	auto is = [&](const char *name, int args) { return !strcmp(function, name) && count > args; };
	if (is("print", 1)) {
		eng.pfnServerPrint(arg[1]);
		eng.pfnServerPrint("\n");
		return;
	}
	if (is("quit", 0)) {
		eng.pfnServerCommand("quit\n");
		return;
	}
	if (is("command", 1)) {
		run_command(id, arg[1]);
		return;
	}
	if (is("say", 1) && !*arg[1]) {
		for (int i = 1; i <= globals->maxClients && i <= MAX_PLAYERS; i++)
			for (int n = 2; n < count && players[i].in_game && !is_bot(entity_of(i)); n++)
				say_to(i, arg[n]);
		takaro_answer(id, 1, "true");
		return;
	}
	int slot = count > 1 ? find_player(arg[1]) : 0;
	if (!slot) {
		takaro_answer(id, 0, "the player is not on the server");
		return;
	}
	Player &p = players[slot];
	edict_t *e = entity_of(slot);
	if (is("kick", 2)) {
		char line[512];
		snprintf(line, sizeof line, "kick #%d \"%s\"\n", eng.pfnGetPlayerUserId(e), arg[2]);
		eng.pfnServerCommand(line);
		takaro_answer(id, 1, "true");
		return;
	}
	if (!p.in_game) {
		takaro_answer(id, 0, "the player is still loading the map");
		return;
	}
	if (is("say", 1)) {
		for (int n = 2; n < count; n++)
			say_to(slot, arg[n]);
		takaro_answer(id, 1, "true");
	} else if (is("inventory", 1)) {
		bool lives = alive(e);
		Json j;
		j.open('{').key("weapons").integer(lives ? e->v.weapons : 0).key("ammo").open('[');
		for (int n : p.ammo)
			j.integer(lives ? n : 0);
		j.close(']').key("armor").num(lives ? e->v.armorvalue : 0).key("helmet").flag(p.helmet);
		const int *field = money_of(slot);
		const int money = field ? *field : p.money;
		j.key("defuser").flag(lives && p.defuser).key("money").integer(money > 0 ? money : 0).close('}');
		takaro_answer(id, 1, j.text());
	} else if (is("teleport", 4)) {
		if (!alive(e)) {
			takaro_answer(id, 0, "the player is not alive");
			return;
		}
		vec3_t at = {(float)atof(arg[2]), (float)atof(arg[3]), (float)atof(arg[4])};
		if (!find_room(e, at)) {
			takaro_answer(id, 0, "there is no room for a player at that position");
			return;
		}
		for (float &v : e->v.velocity)
			v = 0;
		eng.pfnSetOrigin(e, at);
		Json j;
		j.vec(at);
		takaro_answer(id, 1, j.text());
	} else if (is("give", 7)) {
		const char *why = "";
		int number = atoi(arg[5]);
		if (number < 0 || number >= AMMO_TYPES) {
			takaro_answer(id, 0, "bad item");
			return;
		}
		int given = give(slot, arg[2], arg[3], atoi(arg[4]), number, atoi(arg[6]), atoi(arg[7]), &why);
		if (!strcmp(why, "money")) {
			takaro_answer(id, 0, "the connector cannot read this player's money yet");
			return;
		}
		Json j;
		j.open('[').integer(given).str(why).close(']');
		takaro_answer(id, 1, j.text());
	} else
		takaro_answer(id, 0, "the plugin does not know this request");
}

static void on_start_frame()
{
	meta->mres = MRES_IGNORED;
	if (!map_running)
		return;
	double t = now();
	if (t >= next_report) {
		next_report = t + 1;
		report_players();
	}
	static char request[8192];
	for (int n = 0; n < 4; n++) {
		int id = takaro_next(request, sizeof request);
		if (id < 0)
			return;
		char *arg[MAX_FIELDS];
		int count = 0;
		for (char *s = request; s && count < MAX_FIELDS;) {
			arg[count++] = s;
			if ((s = strchr(s, '\n')))
				*s++ = 0;
		}
		handle(id, arg, count);
	}
}

static void on_server_deactivate()
{
	meta->mres = MRES_IGNORED;
	if (!map_running)
		return;
	map_running = false;
	for (Player &p : players) {
		if (p.in_game)
			p.waiting = now();
		p.in_game = false;
		p.team[0] = 0;
	}
	if (command.id >= 0) {
		command.len = 0;
		command.listening = false;
		takaro_answer(command.id, 1, "\"The server is changing the map.\"");
		command.id = -1;
	}
}

static void on_game_shutdown()
{
	meta->mres = MRES_IGNORED;
	takaro_stop();
}

// ---------------------------------------------------------------- Metamod

static int get_hooks(DLL_FUNCTIONS *t, int *)
{
	t->pfnClientConnect = on_client_connect;
	t->pfnClientDisconnect = on_client_disconnect;
	t->pfnClientCommand = on_client_command;
	t->pfnStartFrame = on_start_frame;
	t->pfnServerDeactivate = on_server_deactivate;
	return 1;
}

static int get_hooks_post(DLL_FUNCTIONS *t, int *)
{
	t->pfnClientPutInServer = on_client_put_in_server_post;
	t->pfnClientCommand = on_client_command_post;
	t->pfnServerActivate = on_server_activate_post;
	return 1;
}

static int get_new_hooks(NEW_DLL_FUNCTIONS *t, int *)
{
	t->pfnGameShutdown = on_game_shutdown;
	return 1;
}

static int get_engine_hooks(enginefuncs_t *t, int *)
{
	t->pfnMessageBegin = on_message_begin;
	t->pfnMessageEnd = on_message_end;
	t->pfnWriteByte = on_write_number;
	t->pfnWriteChar = on_write_number;
	t->pfnWriteShort = on_write_number;
	t->pfnWriteLong = on_write_number;
	t->pfnWriteString = on_write_string;
	t->pfnAlertMessage = on_alert;
	return 1;
}

EXPORT void WINAPI GiveFnptrsToDll(enginefuncs_t *from_engine, globalvars_t *from_globals)
{
	eng = *from_engine;
	globals = from_globals;
}

EXPORT void Meta_Init() {}

EXPORT int Meta_Query(char *version, plugin_info_t **out, mutil_funcs_t *functions)
{
	*out = &info;
	util = functions;
	if (!version || strncmp(version, "5:", 2)) {
		util->pfnLogError(&info, "this Metamod speaks plugin interface %s; the connector needs 5", version ? version : "?");
		return 0;
	}
	return 1;
}

EXPORT int Meta_Attach(int, META_FUNCTIONS *functions, meta_globals_t *meta_globals, gamedll_funcs_t *game_functions)
{
	meta = meta_globals;
	game = game_functions;
	functions->pfnGetEntityAPI2 = get_hooks;
	functions->pfnGetEntityAPI2_Post = get_hooks_post;
	functions->pfnGetNewDLLFunctions = get_new_hooks;
	functions->pfnGetEngineFunctions = get_engine_hooks;
#ifdef _WIN32
	// The connection runs on threads of this library, so it must never be unloaded (on Linux the linker says so).
	HMODULE self;
	GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCSTR)&info, &self);
#endif
	reads_console = rehlds_hook_console(on_console);
	eng.pfnAddServerCommand("takaro_command_begins", command_begins);
	eng.pfnAddServerCommand("takaro_command_ends", command_ends);
	char dir[512] = "";
	eng.pfnGetGameDir(dir);
	takaro_start(dir);
	cvar_t *version = eng.pfnCVarGetPointer("sv_version"); // "1.1.2.7/Stdio,48,8684"
	Json j;
	j.str(version ? version->string : "");
	takaro_event("boot", j.text());
	util->pfnLogConsole(&info, "Takaro connector " TAKARO_VERSION ", %s", reads_console ? "ReHLDS" : "HLDS (console output cannot be read)");
	return 1;
}

EXPORT int Meta_Detach(int, int)
{
	takaro_stop();
	return 1;
}
