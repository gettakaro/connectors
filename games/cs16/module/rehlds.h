// ReHLDS lets a plugin read what the server prints to its console; the original HLDS does not.
#pragma once

// Calls `sink` with every piece of console output. False on a server without this interface.
bool rehlds_hook_console(void (*sink)(const char *text));
