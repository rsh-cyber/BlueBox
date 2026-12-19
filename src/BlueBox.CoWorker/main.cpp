#include "worker.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

namespace {
// Only the host's canonical JSON form is accepted. No optional keys, repeats or arbitrary nesting.
bool Consume(const wchar_t*& cursor, const wchar_t* literal) {
    const size_t length = wcslen(literal);
    if (wcsncmp(cursor, literal, length) != 0) return false;
    cursor += length;
    return true;
}

bool ReadString(const wchar_t*& cursor, wchar_t* output, size_t capacity) {
    if (!Consume(cursor, L"\"")) return false;
    size_t count = 0;
    while (*cursor != L'"') {
        if (!*cursor || count + 1 >= capacity) return false;
        wchar_t ch = *cursor++;
        if (ch == L'\\') {
            ch = *cursor++;
            if (ch == L'u') {
                unsigned value = 0;
                for (int i = 0; i < 4; ++i) {
                    const wchar_t digit = *cursor++;
                    value *= 16;
                    if (digit >= L'0' && digit <= L'9') value += digit - L'0';
                    else if (digit >= L'a' && digit <= L'f') value += digit - L'a' + 10;
                    else if (digit >= L'A' && digit <= L'F') value += digit - L'A' + 10;
                    else return false;
                }
                ch = static_cast<wchar_t>(value);
            } else if (ch != L'\\' && ch != L'"' && ch != L'/') {
                return false;
            }
        }
        if (ch < 0x20) return false;
        output[count++] = ch;
    }
    ++cursor;
    output[count] = L'\0';
    return WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, output, -1, nullptr, 0, nullptr, nullptr) > 0;
}

bool ReadRequest(HANDLE input, Request& request) {
    char wire[8192];
    DWORD length = 0;
    do {
        DWORD n = 0;
        if (length == sizeof(wire) || !ReadFile(input, wire + length, sizeof(wire) - length, &n, nullptr) || !n)
            return false;
        length += n;
    } while (wire[length - 1] != '\n');
    --length;
    if (length && wire[length - 1] == '\r') --length;
    if (memchr(wire, 0, length)) return false;
    wchar_t json[8192];
    const int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, wire, length, json, _countof(json));
    if (!count) return false;
    json[count] = 0;
    const wchar_t* cursor = json;
    if (!Consume(cursor, L"{\"action\":") || !ReadString(cursor, request.action, _countof(request.action)) ||
        !Consume(cursor, L",\"input\":") || !ReadString(cursor, request.input, _countof(request.input)) ||
        !Consume(cursor, L",\"value\":") || *cursor < L'0' || *cursor > L'9') return false;
    if (*cursor == L'0' && cursor[1] != L'}') return false;
    while (*cursor >= L'0' && *cursor <= L'9') {
        const DWORD digit = *cursor++ - L'0';
        if (request.value > (MAXDWORD - digit) / 10) return false;
        request.value = request.value * 10 + digit;
    }
    return wcscmp(cursor, L"}") == 0;
}

Reply Run(const Request& request) {
    if (wcscmp(request.action, L"echo") == 0) return {true, "echo", request.value};
    if (wcscmp(request.action, L"fail") == 0) return {false, "failed", 0};
#ifdef BLUEBOX_TEST_FIXTURE
    return RunProbe(request);
#else
    if (wcscmp(request.action, L"derive-hxv4-drip") == 0) return DeriveHxv4(request);
    return {false, "unsupported", 0};
#endif
}
}

int wmain(int argc, wchar_t** argv) {
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
#ifdef BLUEBOX_TEST_FIXTURE
    if (argc == 2 && wcscmp(argv[1], L"--probe-child") == 0) return ProbeChildExit;
#else
    (void)argv;
#endif
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    HANDLE output = GetStdHandle(STD_OUTPUT_HANDLE);
    if (argc != 1 || GetFileType(input) != FILE_TYPE_PIPE || GetFileType(output) != FILE_TYPE_PIPE) return 2;

    Request request{};
    if (!ReadRequest(input, request)) return 3;
    const Reply reply = Run(request);
    char buffer[128];
    const int size = sprintf_s(buffer, "{\"ok\":%s,\"code\":\"%s\",\"value\":%lu}\n",
        reply.ok ? "true" : "false", reply.code, reply.value);
    DWORD written = 0;
    if (size <= 0 || !WriteFile(output, buffer, size, &written, nullptr) || written != static_cast<DWORD>(size))
        return 4;
    return 0;
}
