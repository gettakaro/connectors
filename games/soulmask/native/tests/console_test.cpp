// Host test for the -EchoPort parser (console.h); the socket part is Windows-only and proven on the server.
#include "console.h"

#include <cstdio>

static int fails = 0;
static void eq(int got, int want, const char* what) {
    if (got != want) {
        std::printf("FAIL %s: got %d, want %d\n", what, got, want);
        fails++;
    }
}

int main() {
    using native::ParseEchoPort;
    eq(ParseEchoPort(L"WSServer.exe Level01_Main -server -EchoPort=18898 -Port=8877"), 18898, "plain");
    eq(ParseEchoPort(L"x -echoport=\"18888\""), 18888, "quoted, lower case");
    eq(ParseEchoPort(L"x \"-ECHOPORT=1\""), 1, "quoted switch");
    eq(ParseEchoPort(L"x -Port=8877 -QueryPort=27115"), 0, "absent");
    eq(ParseEchoPort(L"x -EchoPort="), 0, "empty");
    eq(ParseEchoPort(L"x -EchoPort=99999"), 0, "out of range");
    eq(ParseEchoPort(L"x -NotEchoPort=5 -EchoPort=7"), 7, "only a whole switch");
    eq(ParseEchoPort(L"x -NotEchoPort=5"), 0, "suffix match ignored");
    std::printf(fails ? "console: FAILED\n" : "console: all passed\n");
    return fails ? 1 : 0;
}
