// The Soulmask server's own text console ("echo" console): a TCP port on 127.0.0.1 that the server opens when it
// is started with -EchoPort=<port>. It runs one console command per line and answers with the command's output.
// Some console commands need it: SaveWorld 1 writes the world to disk only when it runs from a console connection
// (called directly on the console object it crashes the server, because it prints to a connection that is not
// there). No game symbols here; the port comes from the server's command line.
#pragma once
#include <cstdint>
#include <cwctype>
#include <string>

namespace native {

// The -EchoPort value of this process's command line, or 0 when the server was started without one.
int EchoConsolePort();

// Parses -EchoPort=<n> (any case, optionally quoted) out of a command line. 0 when absent or invalid.
inline int ParseEchoPort(const std::wstring& cl) {
    static const std::wstring key = L"-echoport=";
    std::wstring low(cl);
    for (auto& c : low) c = (wchar_t)std::towlower(c);
    size_t p = 0;
    while ((p = low.find(key, p)) != std::wstring::npos) {
        bool startOk = p == 0 || low[p - 1] == L' ' || low[p - 1] == L'\t' || low[p - 1] == L'"';
        size_t v = p + key.size();
        if (v < low.size() && low[v] == L'"') v++;
        int port = 0;
        size_t digits = 0;
        while (v < low.size() && low[v] >= L'0' && low[v] <= L'9' && digits < 6) {
            port = port * 10 + (low[v] - L'0');
            v++;
            digits++;
        }
        if (startOk && digits > 0 && port > 0 && port < 65536) return port;
        p += key.size();
    }
    return 0;
}

// Starts running `command` on the echo console on a worker thread (never blocks: the game thread serves the
// console). Returns an id > 0, or 0 with *why set when the console cannot be used.
int64_t ConsoleStart(const std::string& command, std::string* why);

enum class ConsoleState { Pending = 0, Done = 1, Failed = 2, Unknown = 3, Sent = 4 };

// The state of a started command (Sent: delivered to the console, no answer yet). Done/Failed hand over the output (or the error) once and forget the id.
ConsoleState ConsoleResult(int64_t id, std::string* text);

}  // namespace native
