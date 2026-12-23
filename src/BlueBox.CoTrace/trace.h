#pragma once
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <cstdint>
#include <string>
#include <vector>
#include <utility>
#include <algorithm>

namespace trace {
using Address = uintptr_t;
using Wide = std::wstring;
using Text = std::string;
constexpr size_t MaxRequest = 8192, MaxLine = 2048;

struct Handle {
    HANDLE value{};
    explicit Handle(HANDLE h = nullptr) noexcept : value(h) {}
    ~Handle() { if (*this) CloseHandle(value); }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    Handle(Handle&& old) noexcept : value(std::exchange(old.value, nullptr)) {}
    explicit operator bool() const noexcept { return value && value != INVALID_HANDLE_VALUE; }
};

struct Request {
    Wide exe, root, scratch, sid;
    DWORD timeout{}, memory{}, limit{};
};
struct Report {
    ULONGLONG start = GetTickCount64();
    DWORD events{}, exitCode{};
    bool ok{}, truncated{};
    Text code = "invalid-request", stop = "error";
    void fail(const char* why) { ok = false; stop = "error"; code = why; }
    void finish(const char* reason) { ok = true; stop = reason; code = "ok"; }
    void emit(const Text& event);
    bool summary() const;
};
struct Sandbox {
    Handle job, process, primary;
    HDESK desktop{};
    HWINSTA winsta{}, originalWinsta{};
    DWORD pid{};
    bool exited{};
    Wide dosRoot, ntRoot, dosScratch, windows;
    std::vector<Handle> pins;
    ~Sandbox();
    bool launch(const Request&, Report&);
    void terminate() noexcept;
};

Wide finalPath(HANDLE, DWORD volume);
bool starts(const Wide&, const Wide&);
bool safeParts(const Wide&);
Text quotedUtf8(const Wide&);
Text hex(uint64_t value, int width = 1);
void observe(Sandbox&, const Request&, Report&);
} // namespace trace
