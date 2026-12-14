// Host tests for the platform-independent admin-port helpers (admin.h).
#include <cstdio>
#include <cstdlib>
#include <string>

#include "admin.h"

static int failures = 0;
#define CHECK(c)                                                       \
    do {                                                               \
        if (!(c)) {                                                    \
            std::fprintf(stderr, "FAIL %s:%d %s\n", __FILE__, __LINE__, #c); \
            failures++;                                                \
        }                                                              \
    } while (0)

int main() {
    using namespace native;
    CHECK(ParsePort("27900") == 27900);
    CHECK(ParsePort("") == 0);
    CHECK(ParsePort("0") == 0);
    CHECK(ParsePort("65536") == 0);
    CHECK(ParsePort("12a") == 0);
    CHECK(ParsePort("123456") == 0);

    CHECK(AdminLoginLine("ab12") == "{\"secret\":\"ab12\"}\n");
    CHECK(AdminLoginLine("a\"b\\c\n") == "{\"secret\":\"a\\\"b\\\\c\\n\"}\n");
    CHECK(JsonQuote(std::string("\x01", 1)) == "\"\\u0001\"");
    CHECK(AdminCommandLine(1, "saveworld") == "{\"id\":1,\"cmd\":\"saveworld\"}\n");

    CHECK(AdminCommandValid("saveworld"));
    CHECK(AdminCommandValid("settings_get"));
    CHECK(!AdminCommandValid(""));
    CHECK(!AdminCommandValid("save world"));
    CHECK(!AdminCommandValid("x\"}"));
    CHECK(!AdminCommandValid("Shutdown"));

    CHECK(AdminHelloOk("{\"hello\":true,\"protocol\":1,\"build\":\"UE5-CL-0\"}"));
    CHECK(!AdminHelloOk("{\"ok\":false,\"error\":\"bad secret\"}"));

    if (failures) return 1;
    std::printf("admin_test: ok\n");
    return 0;
}
