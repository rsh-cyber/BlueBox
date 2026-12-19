// Linked only by Build-CoWorker.ps1 -Fixture. No external DLLs or executable names are accepted.
#ifndef BLUEBOX_TEST_FIXTURE
#error The isolation probes are for the test build only.
#endif
#include "../../src/BlueBox.CoWorker/worker.h"
#include <winsock2.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>

namespace {
constexpr Reply Allowed{true, "allowed", 0};
constexpr Reply Invalid{false, "invalid-request", ERROR_INVALID_PARAMETER};

Reply Denied(DWORD error) {
    return {false, "denied", error};
}

Reply ProbeProfilePaths() {
    wchar_t cwd[4096];
    const DWORD length = GetCurrentDirectoryW(_countof(cwd), cwd);
    if (!length || length >= _countof(cwd)) return {false, "invalid-env", 0};

    // Report only a mask of paths outside the step. Windows may append a package-specific suffix.
    const wchar_t* names[] = {L"USERPROFILE", L"LOCALAPPDATA"};
    DWORD outside = 0;
    for (DWORD i = 0; i < _countof(names); ++i) {
        wchar_t raw[4096], path[4096];
        const DWORD size = GetEnvironmentVariableW(names[i], raw, _countof(raw));
        if (!size || size >= _countof(raw) ||
            !((size >= 3 && raw[1] == L':' && raw[2] == L'\\') || wcsncmp(raw, L"\\\\", 2) == 0))
            return {false, "invalid-env", 0};
        const DWORD count = GetFullPathNameW(raw, _countof(path), path, nullptr);
        if (!count || count >= _countof(path)) return {false, "invalid-env", 0};
        const int chars = static_cast<int>(length);
        if (count < length || CompareStringOrdinal(path, chars, cwd, chars, TRUE) != CSTR_EQUAL ||
            (count != length && path[length] != L'\\'))
            outside |= 1UL << i;
    }
    return outside ? Reply{true, "allowed", outside} : Denied(0);
}

Reply ProbeFile(const wchar_t* path, bool writeAccess) {
    if (!((path[0] >= L'A' && path[0] <= L'Z') || (path[0] >= L'a' && path[0] <= L'z')) ||
        path[1] != L':' || path[2] != L'\\' || wcschr(path + 2, L':')) return Invalid;
    HANDLE file = CreateFileW(path, writeAccess ? GENERIC_WRITE : GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return Denied(GetLastError());
    // Only read a byte to prove actual access. Never echo data or write to the candidate.
    Reply result = Allowed;
    if (!writeAccess) {
        unsigned char byte;
        DWORD read = 0;
        if (!ReadFile(file, &byte, 1, &read, nullptr)) result = Denied(GetLastError());
        else if (read != 1) result = {false, "empty-file", ERROR_HANDLE_EOF};
    }
    CloseHandle(file);
    return result;
}

Reply ProbeLoopback(DWORD port) {
    if (port == 0 || port > 65535) return Invalid;
    WSADATA data{};
    const int startup = WSAStartup(MAKEWORD(2, 2), &data);
    if (startup) return {false, "socket-init", static_cast<DWORD>(startup)};
    SOCKET client = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (client == INVALID_SOCKET) {
        const int error = WSAGetLastError();
        WSACleanup();
        return {false, "socket-init", static_cast<DWORD>(error)};
    }
    sockaddr_in endpoint{};
    endpoint.sin_family = AF_INET;
    endpoint.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    endpoint.sin_port = htons(static_cast<u_short>(port));
    const int status = connect(client, reinterpret_cast<const sockaddr*>(&endpoint), sizeof(endpoint));
    const Reply result = status == 0 ? Allowed : Denied(WSAGetLastError());
    closesocket(client);
    WSACleanup();
    return result;
}

Reply ProbeSpawn() {
    wchar_t self[4096];
    const DWORD length = GetModuleFileNameW(nullptr, self, _countof(self));
    if (!length || length >= _countof(self)) return {false, "module-path", GetLastError()};
    wchar_t command[] = L"BlueBox.CoWorker.x86.exe --probe-child";
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION process{};
    if (!CreateProcessW(self, command, nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &process))
        return Denied(GetLastError());
    CloseHandle(process.hThread);
    DWORD status = 0;
    Reply result = Allowed;
    if (WaitForSingleObject(process.hProcess, 3000) != WAIT_OBJECT_0) {
        TerminateProcess(process.hProcess, ERROR_TIMEOUT);
        WaitForSingleObject(process.hProcess, 1000);
        result = {false, "child-timeout", ERROR_TIMEOUT};
    } else if (!GetExitCodeProcess(process.hProcess, &status)) {
        result = {false, "child-status", GetLastError()};
    } else if (status != ProbeChildExit) {
        result = Denied(status);
    }
    CloseHandle(process.hProcess);
    return result;
}

Reply WriteSamples(DWORD count, DWORD bytesPerFile) {
    static const BYTE block[16384]{};
    if (count == 0 || count > 4096 || bytesPerFile == 0 || bytesPerFile > 128 * 1024 * 1024) return Invalid;
    for (DWORD i = 0; i < count; ++i) {
        wchar_t name[48];
        swprintf_s(name, L"sample-%lu.bin", i);
        HANDLE file = CreateFileW(name, GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) return {false, "write-failed", GetLastError()};
        DWORD left = bytesPerFile;
        while (left) {
            const DWORD size = left > sizeof(block) ? sizeof(block) : left;
            DWORD written = 0;
            if (!WriteFile(file, block, size, &written, nullptr) || written != size) {
                const DWORD error = GetLastError();
                CloseHandle(file);
                return {false, "write-failed", error};
            }
            left -= written;
            if (left && left % (256 * 1024) == 0) Sleep(1);
        }
        CloseHandle(file);
        if ((i + 1) % 32 == 0) Sleep(1);
    }
    return {true, "written", count * bytesPerFile};
}

Reply Allocate(DWORD size) {
    if (size == 0 || size > 512 * 1024 * 1024) return Invalid;
    auto* buffer = static_cast<BYTE*>(VirtualAlloc(nullptr, size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!buffer) return {false, "memory-limit", GetLastError()};
    volatile BYTE* pages = buffer;
    for (DWORD i = 0; i < size; i += 4096) pages[i] = 1;
    VirtualFree(buffer, 0, MEM_RELEASE);
    return Allowed;
}
}

Reply RunProbe(const Request& request) {
    const wchar_t* action = request.action;
    if (wcscmp(action, L"probe-read-file") == 0) return ProbeFile(request.input, false);
    if (wcscmp(action, L"probe-write-file") == 0) return ProbeFile(request.input, true);
    if (wcscmp(action, L"probe-connect-tcp") == 0) return ProbeLoopback(request.value);
    if (wcscmp(action, L"probe-spawn-child") == 0) return ProbeSpawn();
    if (wcscmp(action, L"probe-profile-paths") == 0) return ProbeProfilePaths();
    if (wcscmp(action, L"probe-env") == 0)
        return GetEnvironmentVariableW(L"BLUEBOX_TEST_HOST_SECRET", nullptr, 0) ? Allowed : Denied(GetLastError());
    if (wcscmp(action, L"write-bytes") == 0) return WriteSamples(1, request.value);
    if (wcscmp(action, L"write-files") == 0) return WriteSamples(request.value, 1);
    if (wcscmp(action, L"alloc-memory") == 0) return Allocate(request.value);
    if (wcscmp(action, L"timeout") == 0) {
        // Only a probe that actually reached user code can signal readiness.
        HANDLE ready = CreateFileW(L"probe-ready", GENERIC_WRITE, FILE_SHARE_READ, nullptr,
            CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (ready == INVALID_HANDLE_VALUE) return {false, "ready-failed", GetLastError()};
        CloseHandle(ready);
        Sleep(90000);
        return {false, "timeout-missed", 0};
    }
    if (wcscmp(action, L"crash") == 0) {
        RaiseException(EXCEPTION_ACCESS_VIOLATION, EXCEPTION_NONCONTINUABLE, 0, nullptr);
    }
    return {false, "unsupported", 0};
}
