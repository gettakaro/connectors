// Unit tests for takaro_source_bantime.inc (banPlayer's expiresAt).
// the game build-release.sh compiles it into the stage out/ folder (never shipped). Load the .smx on any SourceMod server (`sm plugins load`)
// and it prints and logs "takaro_source_bantime_test: PASS <n>" or one FAIL line per broken case, then unloads.

#include <sourcemod>
#include "takaro_source_bantime.inc"

#pragma semicolon 1
#pragma newdecls required

public Plugin myinfo = {
  name = "Takaro Source ban time tests",
  author = "Takaro",
  description = "Unit tests for reading Takaro ban end times",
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

void Expect(const char[] text, BanTime kind, int unixTime)
{
  int actual;
  BanTime got = ParseBanTime(text, actual);
  if (got == kind && (kind != BanTime_At || actual == unixTime)) {
    g_Passed++;
  } else {
    g_Failed++;
    Report("takaro_source_bantime_test: FAIL \"%s\": got kind %d time %d, want kind %d time %d", text, got, actual, kind, unixTime);
  }
}

public void OnPluginStart()
{
  // What Takaro sends: milliseconds and Z.
  Expect("2027-01-01T12:00:00.000Z", BanTime_At, 1798804800);
  Expect("2027-01-01T12:00:00Z", BanTime_At, 1798804800);
  Expect("2027-01-01T12:00Z", BanTime_At, 1798804800);
  Expect("2027-01-01 12:00:00", BanTime_At, 1798804800);
  Expect("2027-01-01", BanTime_At, 1798761600);
  // UTC offsets move the moment; they are never dropped.
  Expect("2027-01-01T12:00:00+10:00", BanTime_At, 1798768800);
  Expect("2027-01-01T12:00:00.5-02:30", BanTime_At, 1798813800);
  Expect("2027-01-01T12:00:00+0100", BanTime_At, 1798801200);
  Expect("2024-02-29T00:00:00Z", BanTime_At, 1709164800);
  Expect("1970-01-01T00:00:00Z", BanTime_At, 0);
  // Takaro's permanent ban is year 3021; Unix time in 32 bits ends in 2038.
  Expect("3021-01-01T00:00:00.000Z", BanTime_FarFuture, 0);
  Expect("2038-01-01T00:00:00Z", BanTime_FarFuture, 0);
  Expect("9999-12-31T23:59:59Z", BanTime_FarFuture, 0);
  // Anything else is not a date: never a permanent ban.
  Expect("", BanTime_Invalid, 0);
  Expect("garbage", BanTime_Invalid, 0);
  Expect("2040garbage", BanTime_Invalid, 0);
  Expect("2050-xx", BanTime_Invalid, 0);
  Expect("2027-13-45T00:00:00Z", BanTime_Invalid, 0);
  Expect("2027-02-29T00:00:00Z", BanTime_Invalid, 0);
  Expect("2027-01-01T24:00:00Z", BanTime_Invalid, 0);
  Expect("2027-01-01T12:00:00Zjunk", BanTime_Invalid, 0);
  Expect("2027-01-01T12:00:00.Z", BanTime_Invalid, 0);
  Expect("2027-01-01T12:00:00+25:00", BanTime_Invalid, 0);
  Expect("2027-01-01T12", BanTime_Invalid, 0);
  Expect("1893456000000", BanTime_Invalid, 0);
  Expect("10:00", BanTime_Invalid, 0);

  if (g_Failed == 0) {
    Report("takaro_source_bantime_test: PASS %d", g_Passed);
  } else {
    Report("takaro_source_bantime_test: FAILED %d of %d", g_Failed, g_Passed + g_Failed);
  }
  char file[PLATFORM_MAX_PATH];
  GetPluginFilename(null, file, sizeof(file));
  ServerCommand("sm plugins unload \"%s\"", file);
}
