// The Takaro core (../core/src/ffi.rs), linked into this plugin. Call it from the game thread.
#pragma once

extern "C" {
void takaro_start(const char *game_dir);
void takaro_event(const char *kind, const char *data);
int takaro_next(char *out, int size);
void takaro_answer(int id, int ok, const char *body);
int takaro_banned(const char *auth, char *why, int size);
void takaro_stop(void);
}
