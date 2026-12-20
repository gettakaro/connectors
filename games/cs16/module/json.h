// A growing JSON text.
#pragma once
#include <math.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

class Json {
	char *buf = nullptr;
	size_t len = 0, cap = 0;

	void put(const char *s, size_t n)
	{
		if (len + n + 1 > cap) {
			size_t want = (len + n + 1) * 2;
			char *more = (char *)realloc(buf, want);
			if (!more)
				return;
			buf = more;
			cap = want;
		}
		memcpy(buf + len, s, n);
		len += n;
		buf[len] = 0;
	}

	// A comma, unless this is the first thing inside a bracket or comes after a key.
	Json &next()
	{
		if (len && !strchr("[{:", buf[len - 1]))
			put(",", 1);
		return *this;
	}

public:
	Json() = default;
	Json(const Json &) = delete;
	Json &operator=(const Json &) = delete;
	~Json() { free(buf); }

	const char *text() const { return buf ? buf : ""; }

	Json &open(char c) { next(); put(&c, 1); return *this; }
	Json &close(char c) { put(&c, 1); return *this; }
	Json &key(const char *k) { str(k); put(":", 1); return *this; }
	Json &raw(const char *s) { next(); put(s, strlen(s)); return *this; }
	Json &flag(bool b) { return raw(b ? "true" : "false"); }

	Json &num(double v)
	{
		char n[48];
		snprintf(n, sizeof n, "%.2f", isfinite(v) ? v : 0.0);
		return raw(n);
	}

	Json &integer(int v)
	{
		char n[16];
		snprintf(n, sizeof n, "%d", v);
		return raw(n);
	}

	Json &str(const char *s)
	{
		next();
		put("\"", 1);
		for (; s && *s; s++) {
			unsigned char c = (unsigned char)*s;
			if (c == '"' || c == '\\') {
				char e[2] = {'\\', *s};
				put(e, 2);
			} else if (c < 0x20) {
				char e[8];
				put(e, snprintf(e, sizeof e, "\\u%04x", c));
			} else {
				put(s, 1);
			}
		}
		put("\"", 1);
		return *this;
	}

	Json &vec(const float *v) { return open('[').num(v[0]).num(v[1]).num(v[2]).close(']'); }
};
