// The Bellwright server's own admin port: a TCP port on 127.0.0.1 that the server opens when MIST_ADMIN_PORT and
// MIST_ADMIN_SECRET are set in its environment. One JSON object per line: the client sends {"secret":...}, the
// server answers {"hello":true,"protocol":1,...}; then each {"id":n,"cmd":...} gets {"id":n,"ok":...,"result":...}.
// The connector uses it for what the game only offers there: saveworld, status and shutdown. The DLL runs inside
// the server process, so port and secret come from the process environment. No game symbols here.
#pragma once
#include <cstdint>
#include <string>

namespace native {

// The admin port from the environment (MIST_ADMIN_PORT), or 0 when unset or invalid.
int AdminPort();

// Parses a port number ("27900"). 0 when invalid.
inline int ParsePort(const std::string& s) {
    if (s.empty() || s.size() > 5) return 0;
    int port = 0;
    for (char c : s) {
        if (c < '0' || c > '9') return 0;
        port = port * 10 + (c - '0');
    }
    return port > 0 && port < 65536 ? port : 0;
}

// A JSON string literal of s (quotes included), escaping what JSON requires.
inline std::string JsonQuote(const std::string& s) {
    static const char* hex = "0123456789abcdef";
    std::string out = "\"";
    for (unsigned char c : s) {
        switch (c) {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if (c < 0x20) {
                    out += "\\u00";
                    out += hex[c >> 4];
                    out += hex[c & 15];
                } else {
                    out += (char)c;
                }
        }
    }
    return out + "\"";
}

// The login line and the command line the client sends.
inline std::string AdminLoginLine(const std::string& secret) { return "{\"secret\":" + JsonQuote(secret) + "}\n"; }
inline std::string AdminCommandLine(int id, const std::string& cmd) {
    return "{\"id\":" + std::to_string(id) + ",\"cmd\":" + JsonQuote(cmd) + "}\n";
}

// A command is a short lowercase word.
inline bool AdminCommandValid(const std::string& cmd) {
    if (cmd.empty() || cmd.size() > 32) return false;
    for (char c : cmd) {
        if (!((c >= 'a' && c <= 'z') || c == '_')) return false;
    }
    return true;
}

// Whether a hello line accepted the login.
inline bool AdminHelloOk(const std::string& line) { return line.find("\"hello\":true") != std::string::npos; }

// Starts running `cmd` on the admin port on a worker thread (never blocks the game thread). Returns an id > 0, or 0
// with *why set when the port cannot be used.
int64_t AdminStart(const std::string& cmd, std::string* why);

enum class AdminState { Pending = 0, Done = 1, Failed = 2, Unknown = 3 };

// The state of a started command. Done hands over the answer line, Failed the reason; both once, then the id is
// forgotten.
AdminState AdminResult(int64_t id, std::string* text);

}  // namespace native
