// Unit tests for takaro_source_reconnect.inc (the reconnect delay policy).
// the game build-release.sh compiles it into the stage out/ folder (never shipped). Load the .smx on any SourceMod server (`sm plugins load`)
// and it prints and logs "takaro_source_reconnect_test: PASS <n>" or one FAIL line per broken case, then unloads.

#include <sourcemod>
#include "takaro_source_reconnect.inc"
#include "takaro_source_positions.inc"

#pragma semicolon 1
#pragma newdecls required

public Plugin myinfo = {
  name = "Takaro Source reconnect tests",
  author = "Takaro",
  description = "Unit tests for the Takaro Source reconnect policy",
  version = "1",
  url = "https://github.com/gettakaro/connectors"
};

int g_Passed;
int g_Failed;

void Report(const char[] format, any ...)
{
  char line[1024];
  VFormat(line, sizeof(line), format, 2);
  LogMessage("%s", line);
  PrintToServer("%s", line);
}

void ExpectInt(const char[] name, int actual, int expected)
{
  if (actual == expected) {
    g_Passed++;
  } else {
    g_Failed++;
    Report("takaro_source_reconnect_test: FAIL %s: got %d, want %d", name, actual, expected);
  }
}

void ExpectDelay(const char[] name, int streak, int baseMs, int capMs, int jitter, int expected)
{
  ExpectInt(name, ReconnectDelayMs(streak, baseMs, capMs, jitter), expected);
}

public void OnPluginStart()
{
  PositionReceiptState positions;
  positions.Reset(100.0);
  ExpectInt("position initial cooldown", positions.Ready(102.9) ? 1 : 0, 0);
  ExpectInt("position initial deadline", positions.Ready(103.0) ? 1 : 0, 1);
  positions.Sent(1, 103.0);
  ExpectInt("position waits for receipt", positions.Ready(120.0) ? 1 : 0, 0);
  ExpectInt("future position receipt ignored", positions.Acknowledge(2, 120.0) ? 1 : 0, 0);
  ExpectInt("old position receipt ignored", positions.Acknowledge(0, 120.0) ? 1 : 0, 0);
  ExpectInt("position timeout does not fire early", positions.Expired(132.9) ? 1 : 0, 0);
  ExpectInt("missing position receipt expires", positions.Expired(133.0) ? 1 : 0, 1);
  ExpectInt("matching position receipt", positions.Acknowledge(1, 133.0) ? 1 : 0, 1);
  ExpectInt("duplicate position receipt ignored", positions.Acknowledge(1, 134.0) ? 1 : 0, 0);
  ExpectInt("position interval begins after receipt", positions.Ready(135.9) ? 1 : 0, 0);
  ExpectInt("duplicate receipt does not delay next snapshot", positions.Ready(136.0) ? 1 : 0, 1);
  positions.Sent(2, 136.0);
  positions.Reset(140.0);
  ExpectInt("reconnect drops position receipt", positions.Expired(180.0) ? 1 : 0, 0);
  ExpectInt("reconnect waits full interval", positions.Ready(142.9) ? 1 : 0, 0);
  ExpectInt("reconnect can send fresh snapshot", positions.Ready(143.0) ? 1 : 0, 1);
  // First retry after a stable session: 0.25-1.0 s whatever the configured backoff.
  ExpectDelay("stable drop, no jitter", 0, 1000, 60000, 0, 250);
  ExpectDelay("stable drop, half jitter", 0, 1000, 60000, 500, 625);
  ExpectDelay("stable drop, full jitter", 0, 1000, 60000, 1000, 1000);
  ExpectDelay("stable drop ignores a slow base", 0, 30000, 60000, 1000, 1000);

  // Consecutive failures: base * 2^(streak-1), plus up to 100 % jitter.
  ExpectDelay("streak 1 low", 1, 1000, 60000, 0, 1000);
  ExpectDelay("streak 1 high", 1, 1000, 60000, 1000, 2000);
  ExpectDelay("streak 2 low", 2, 1000, 60000, 0, 2000);
  ExpectDelay("streak 3 mid", 3, 1000, 60000, 500, 6000);
  ExpectDelay("streak 5 low", 5, 1000, 60000, 0, 16000);
  ExpectDelay("streak 6 high is capped", 6, 1000, 60000, 1000, 60000);

  // At the cap: 75-100 % of it, never above.
  ExpectDelay("cap low", 7, 1000, 60000, 0, 45000);
  ExpectDelay("cap high", 7, 1000, 60000, 1000, 60000);
  ExpectDelay("long streak stays capped", 1000, 1000, 60000, 1000, 60000);
  ExpectDelay("old 30 s cap is honoured", 9, 1000, 30000, 1000, 30000);

  // Bad config and jitter values are clamped.
  ExpectDelay("jitter above range", 0, 1000, 60000, 5000, 1000);
  ExpectDelay("jitter below range", 0, 1000, 60000, -5, 250);
  ExpectDelay("zero base uses the floor", 1, 0, 60000, 0, 100);
  ExpectDelay("cap below base wins", 3, 2000, 500, 0, 375);
  ExpectDelay("cap below base wins at full jitter", 1, 2000, 500, 1000, 500);

  // The streak resets only on a stable connection.
  ExpectInt("stable resets the streak", NextFailureStreak(4, true), 0);
  ExpectInt("unstable counts a failure", NextFailureStreak(0, false), 1);
  ExpectInt("failures add up", NextFailureStreak(3, false), 4);

  if (g_Failed == 0) {
    Report("takaro_source_reconnect_test: PASS %d", g_Passed);
  } else {
    Report("takaro_source_reconnect_test: FAILED %d of %d", g_Failed, g_Passed + g_Failed);
  }
  char file[PLATFORM_MAX_PATH];
  GetPluginFilename(null, file, sizeof(file));
  ServerCommand("sm plugins unload \"%s\"", file);
}
