#pragma once

#define WIN32_LEAN_AND_MEAN
#include <windows.h>

struct Request {
    wchar_t action[32];
    wchar_t input[4096];
    DWORD value;
};

struct Reply {
    bool ok;
    const char* code;
    DWORD value;
};

#ifdef BLUEBOX_TEST_FIXTURE
inline constexpr int ProbeChildExit = 0x42;
Reply RunProbe(const Request& request);
#else
Reply DeriveHxv4(const Request& request);
#endif
