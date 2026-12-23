#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <mstcpip.h>
#include <windows.h>
#include <cstdlib>
#include <cstring>
#include <string>

namespace {
HANDLE openInput(const wchar_t* path) {
    return CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
}
bool readExact(HANDLE file, DWORD size) {
    BYTE bytes[256]{};
    DWORD got{};
    return ReadFile(file, bytes, size, &got, nullptr) && got == size;
}
bool seek(HANDLE file, LONGLONG distance, DWORD method = FILE_BEGIN) {
    LARGE_INTEGER pos{};
    pos.QuadPart = distance;
    return SetFilePointerEx(file, pos, nullptr, method) != FALSE;
}
int normal() {
    // Map a known fixture image without invoking its entry point. The test host
    // stages this file from the Windows system directory for this architecture.
    wchar_t root[MAX_PATH]{};
    DWORD length = GetCurrentDirectoryW(MAX_PATH,root);
    if (!length || length >= MAX_PATH) return 18;
#ifdef _WIN64
    const wchar_t* localDll = L"\\fixture_module.x64.dll";
#else
    const wchar_t* localDll = L"\\fixture_module.x86.dll";
#endif
    auto image = LoadLibraryExW((std::wstring(root)+localDll).c_str(),nullptr,DONT_RESOLVE_DLL_REFERENCES);
    if (!image) return 19;
    FreeLibrary(image);
    HANDLE file = openInput(L"sample.pak");
    if (file == INVALID_HANDLE_VALUE) return 10;
    bool good = readExact(file, 64) &&
        seek(file, -256, FILE_END) && readExact(file, 128) && readExact(file, 128) &&
        seek(file, 512) && readExact(file, 128) && seek(file, 1024) && readExact(file, 192);
    CloseHandle(file);
    if (!good) return 11;
    file = openInput(L"mapped.pak");
    if (file == INVALID_HANDLE_VALUE) return 12;
    HANDLE mapping = CreateFileMappingW(file, nullptr, PAGE_READONLY, 0, 0, nullptr);
    CloseHandle(file);
    if (!mapping) return 13;
    auto view = MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 4096);
    CloseHandle(mapping);
    if (!view) return 14;
    auto first = *static_cast<volatile BYTE*>(view);
    UnmapViewOfFile(view);
    if (first != 42) return 15;
    file = openInput(L"missing_voice.pak");
    if (file != INVALID_HANDLE_VALUE) { CloseHandle(file); return 16; }
    return GetLastError() == ERROR_FILE_NOT_FOUND ? 0 : 17;
}

struct ConcurrentWorker {
    HANDLE start;
    unsigned index;
};

DWORD WINAPI shortLifetime(LPVOID) { return 0; }

DWORD WINAPI concurrentRead(LPVOID raw) {
    const auto& worker = *static_cast<const ConcurrentWorker*>(raw);
    if (WaitForSingleObject(worker.start, INFINITE) != WAIT_OBJECT_0) return 80;
    for (unsigned i = 0; i < 16; ++i) {
        HANDLE file = openInput(L"sample.pak");
        if (file == INVALID_HANDLE_VALUE) return 81;
        bool good = readExact(file, 64);
        CloseHandle(file);
        if (!good) return 82;
        if (i % 2 == 0) {
            file = openInput(L"mapped.pak");
            if (file == INVALID_HANDLE_VALUE) return 83;
            HANDLE mapping = CreateFileMappingW(file, nullptr, PAGE_READONLY, 0, 0, nullptr);
            CloseHandle(file);
            if (!mapping) return 84;
            auto view = MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 4096);
            CloseHandle(mapping);
            if (!view) return 85;
            BYTE first = *static_cast<volatile BYTE*>(view);
            UnmapViewOfFile(view);
            if (first != 42) return 86;
        }
        if (worker.index == 0 && i == 7) {
            // Deliver CREATE_THREAD/EXIT_THREAD during the other threads' I/O.
            HANDLE child = CreateThread(nullptr, 0, shortLifetime, nullptr, 0, nullptr);
            if (!child) return 87;
            DWORD code{};
            bool exited = WaitForSingleObject(child, INFINITE) == WAIT_OBJECT_0 &&
                GetExitCodeThread(child, &code) && code == 0;
            CloseHandle(child);
            if (!exited) return 88;
        }
    }
    return 0;
}

int multithread() {
    HANDLE start = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!start) return 89;
    HANDLE threads[4]{};
    ConcurrentWorker workers[4]{};
    DWORD count = 0;
    int result = 0;
    for (unsigned i = 0; i < 4; ++i) {
        workers[i] = {start,i};
        HANDLE thread = CreateThread(nullptr, 0, concurrentRead, &workers[i], 0, nullptr);
        if (!thread) { result = 90; break; }
        threads[count++] = thread;
    }
    if (!SetEvent(start)) result = 91;
    if (count && WaitForMultipleObjects(count, threads, TRUE, INFINITE) != WAIT_OBJECT_0) result = 92;
    for (DWORD i = 0; i < count; ++i) {
        DWORD code{};
        if (!GetExitCodeThread(threads[i], &code)) result = 93;
        else if (code != 0 && result == 0) result = static_cast<int>(code);
        CloseHandle(threads[i]);
    }
    CloseHandle(start);
    return result;
}

int gui() {
    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpfnWndProc = DefWindowProcW;
    wc.lpszClassName = L"BlueBox.CoTrace.GuiFixture";
    if (!RegisterClassExW(&wc)) return 60;
    HWND window = CreateWindowExW(0, wc.lpszClassName, L"CoTrace fixture", WS_OVERLAPPED,
        0, 0, 32, 32, nullptr, nullptr, wc.hInstance, nullptr);
    if (!window) { UnregisterClassW(wc.lpszClassName, wc.hInstance); return 61; }
    HDC dc = GetDC(window);
    bool good = dc && GetDeviceCaps(dc, BITSPIXEL) > 0;
    if (dc) ReleaseDC(window, dc);
    DestroyWindow(window);
    UnregisterClassW(wc.lpszClassName, wc.hInstance);
    return good ? normal() : 62;
}

int checkEnvironment() {
    wchar_t root[MAX_PATH]{}, envRoot[MAX_PATH]{}, value[MAX_PATH]{}, windows[MAX_PATH]{};
    DWORD length = GetCurrentDirectoryW(MAX_PATH, root);
    if (!length || length >= MAX_PATH || GetEnvironmentVariableW(L"BLUEBOX_TEST_SECRET", nullptr, 0)) return 70;
    DWORD envLen = GetEnvironmentVariableW(L"USERPROFILE", envRoot, MAX_PATH);
    if (!envLen || envLen >= MAX_PATH || wcsstr(envRoot, L"\\..")) return 71;
    // Synthetic USERPROFILE must equal either the sample root or a sibling disposable scratch dir.
    if (_wcsicmp(envRoot, root)) {
        const wchar_t* rootSlash = wcsrchr(root, L'\\');
        const wchar_t* envSlash = wcsrchr(envRoot, L'\\');
        if (!rootSlash || !envSlash || (rootSlash - root) != (envSlash - envRoot) ||
            _wcsnicmp(root, envRoot, static_cast<size_t>(rootSlash - root))) return 71;
    }
    int failure = 72;
    for (const wchar_t* key : {L"APPDATA", L"LOCALAPPDATA", L"TEMP", L"TMP"}) {
        DWORD size = GetEnvironmentVariableW(key, value, MAX_PATH);
        if (!size || size >= MAX_PATH) return failure;
        if (_wcsicmp(value, envRoot)) {
            // Windows may append lowbox-specific package and temp suffixes
            // to LOCALAPPDATA/TEMP/TMP. They must stay below the synthetic root.
            if (failure < 73 || failure > 75 || _wcsnicmp(value, envRoot, envLen) ||
                value[envLen] != L'\\' || wcsstr(value + envLen, L"\\..")) return failure + 10;
        }
        ++failure;
    }
    UINT systemLength = GetSystemWindowsDirectoryW(windows, MAX_PATH);
    if (!systemLength || systemLength >= MAX_PATH) return 76;
    for (const wchar_t* key : {L"SystemRoot", L"WINDIR"}) {
        DWORD size = GetEnvironmentVariableW(key, value, MAX_PATH);
        if (!size || size >= MAX_PATH || _wcsicmp(value, windows)) return 77;
    }
    DWORD size = GetEnvironmentVariableW(L"SystemDrive", value, MAX_PATH);
    if (size != 2 || _wcsnicmp(value, windows, 2)) return 78;
    std::wstring expected = std::wstring(windows) + L"\\System32;" + windows;
    wchar_t path[2 * MAX_PATH]{};
    size = GetEnvironmentVariableW(L"PATH", path, 2 * MAX_PATH);
    return size && size < 2 * MAX_PATH && !_wcsicmp(path, expected.c_str()) ? 0 : 79;
}

int checkWrite() {
    HANDLE h = CreateFileW(L"..\\outside.test", GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) { CloseHandle(h); return 30; }
    return GetLastError() == ERROR_ACCESS_DENIED ? 0 : 31;
}
int checkWriteTemp() {
    if (int err = checkWrite()) return err;
    HANDLE sampleWrite = CreateFileW(L"sample_write_denied.tmp", GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (sampleWrite != INVALID_HANDLE_VALUE) { CloseHandle(sampleWrite); return 32; }
    if (GetLastError() != ERROR_ACCESS_DENIED) return 33;
    wchar_t temp[MAX_PATH]{};
    DWORD n = GetTempPathW(MAX_PATH, temp);
    if (!n || n >= MAX_PATH) return 34;
    std::wstring file = std::wstring(temp) + L"scratch_probe.tmp";
    HANDLE h = CreateFileW(file.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return 35;
    const char payload[] = "ok";
    DWORD written{};
    bool ok = WriteFile(h, payload, 2, &written, nullptr) && written == 2;
    CloseHandle(h);
    return ok ? 0 : 36;
}
int checkChild() {
    wchar_t system[MAX_PATH]{};
    if (!GetSystemDirectoryW(system, MAX_PATH)) return 40;
    std::wstring exe = std::wstring(system) + L"\\cmd.exe";
    wchar_t cmd[] = L"cmd.exe /d /c exit 0";
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION pi{};
    if (!CreateProcessW(exe.c_str(), cmd, nullptr, nullptr, FALSE,
            CREATE_NO_WINDOW | CREATE_SUSPENDED, nullptr, nullptr, &startup, &pi))
    {
        DWORD reason = GetLastError();
        return reason == ERROR_ACCESS_DENIED || reason == ERROR_NOT_ENOUGH_QUOTA ? 0 : 41;
    }
    TerminateProcess(pi.hProcess, 1);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return 42;
}
int checkNetwork(int port) {
    if (port < 1 || port > 65535) return 50;
    WSADATA data{};
    if (WSAStartup(MAKEWORD(2, 2), &data)) return 51;
    auto s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    int error = WSAGetLastError();
    if (s != INVALID_SOCKET) {
        sockaddr_in addr{};
        addr.sin_family = AF_INET;
        addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        addr.sin_port = htons(static_cast<u_short>(port));
        TCP_INITIAL_RTO_PARAMETERS rto{1000,TCP_INITIAL_RTO_NO_SYN_RETRANSMISSIONS};
        DWORD returned{};
        if (WSAIoctl(s,SIO_TCP_INITIAL_RTO,&rto,sizeof(rto),nullptr,0,&returned,nullptr,nullptr) == SOCKET_ERROR)
        {
            closesocket(s);
            WSACleanup();
            return 53;
        }
        error = connect(s, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) ? WSAGetLastError() : 0;
        closesocket(s);
    }
    WSACleanup();
    return error == 0 ? 52 : error;
}
} // namespace

int wmain() {
    char mode[80]{};
    DWORD count{};
    HANDLE h = openInput(L"mode.txt");
    if (h == INVALID_HANDLE_VALUE) return 1;
    if (!ReadFile(h, mode, sizeof(mode)-1, &count, nullptr)) return 2;
    CloseHandle(h);
    if (int error = checkEnvironment()) return error;
    if (!strcmp(mode, "normal")) return normal();
    if (!strcmp(mode, "gui")) return gui();
    if (!strcmp(mode, "multithread")) return multithread();
    if (!strcmp(mode, "hang")) { for (;;) Sleep(100); }
    if (!strcmp(mode, "probe-write-outside")) return checkWrite();
    if (!strcmp(mode, "probe-write-temp")) return checkWriteTemp();
    if (!strcmp(mode, "probe-spawn-child")) return checkChild();
    if (!strncmp(mode, "probe-network:", 14)) return checkNetwork(atoi(mode + 14));
    return 4;
}
