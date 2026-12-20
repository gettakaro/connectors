#include "rehlds.h"

#ifdef _WIN32
#include <windows.h>
#define METHOD __thiscall
enum { FIRST = 1 }; // the destructor takes one place in the table
#else
#include <dlfcn.h>
#define METHOD
enum { FIRST = 2 }; // the destructor takes two
#endif

// Methods are called by their place in the object's table, because the engine may come from another compiler.
enum {
	API_MAJOR = FIRST + 0,
	API_MINOR = FIRST + 1,
	API_HOOKCHAINS = FIRST + 3,
	HOOKCHAINS_CON_PRINTF = FIRST + 46,
	REGISTRY_REGISTER = 0,
	CHAIN_CALL_NEXT = FIRST + 0,
};

template <typename F> static F method(void *object, int place)
{
	return (F)(*(void ***)object)[place];
}

static void (*g_sink)(const char *);

static void on_console(void *chain, const char *text)
{
	if (text)
		g_sink(text);
	method<void(METHOD *)(void *, const char *)>(chain, CHAIN_CALL_NEXT)(chain, text);
}

bool rehlds_hook_console(void (*sink)(const char *text))
{
	typedef void *(*Factory)(const char *name, int *result);
#ifdef _WIN32
	HMODULE engine = GetModuleHandleA("swds.dll");
	Factory factory = engine ? (Factory)(void *)GetProcAddress(engine, "CreateInterface") : nullptr;
#else
	void *engine = dlopen("engine_i486.so", RTLD_NOW | RTLD_NOLOAD);
	Factory factory = engine ? (Factory)dlsym(engine, "CreateInterface") : nullptr;
	if (engine)
		dlclose(engine); // only gives back the reference taken here
#endif
	void *api = factory ? factory("VREHLDS_HLDS_API_VERSION001", nullptr) : nullptr;
	typedef int(METHOD * Number)(void *);
	// Within version 3 the tables only grow; the console hook is in every release since 3.11.
	if (!api || method<Number>(api, API_MAJOR)(api) != 3 || method<Number>(api, API_MINOR)(api) < 11)
		return false;
	typedef void *(METHOD *Get)(void *);
	void *chains = method<Get>(api, API_HOOKCHAINS)(api);
	void *registry = chains ? method<Get>(chains, HOOKCHAINS_CON_PRINTF)(chains) : nullptr;
	if (!registry)
		return false;
	g_sink = sink;
	typedef void(METHOD * Register)(void *, void (*)(void *, const char *), int);
	method<Register>(registry, REGISTRY_REGISTER)(registry, on_console, 128);
	return true;
}
