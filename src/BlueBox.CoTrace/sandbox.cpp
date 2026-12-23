#include "trace.h"
#include <sddl.h>
#include <new>

namespace trace {
bool starts(const Wide& s, const Wide& prefix) {
    if (prefix.empty() || prefix.size() > s.size()) return false;
    const auto n = static_cast<int>(prefix.size());
    return CompareStringOrdinal(s.data(), n, prefix.data(), n, TRUE) == CSTR_EQUAL;
}

static Wide dos(Wide path) {
    if (starts(path, L"\\\\?\\")) path.erase(0, 4);
    return path;
}
Wide finalPath(HANDLE file, DWORD volume) {
    DWORD n = GetFinalPathNameByHandleW(file, nullptr, 0, volume);
    if (!n || n > 32768) return {};
    Wide s(n, 0);
    DWORD length = GetFinalPathNameByHandleW(file, s.data(), n, volume);
    if (!length || length >= n) return {};
    s.resize(length);
    return dos(std::move(s));
}

bool safeParts(const Wide& path) {
    if (path.empty() || path.find_first_of(L"<>:\"/|?*") != Wide::npos) return false;
    for (wchar_t ch : path) if (ch < 32 || (ch >= 127 && ch <= 159)) return false;
    size_t start = 0;
    while (start < path.size()) {
        size_t end = path.find('\\', start);
        if (end == Wide::npos) end = path.size();
        if (start == end || path[end-1] == '.' || path[end-1] == ' ') return false;
        start = end + 1;
    }
    return path.back() != '\\';
}

static bool local(const Wide& path) {
    if (path.size() <= 3 || path[1] != ':' || path[2] != '\\' ||
        !((path[0] >= 'a' && path[0] <= 'z') || (path[0] >= 'A' && path[0] <= 'Z')) ||
        !safeParts(path.substr(3))) return false;
    return GetDriveTypeW(path.substr(0, 3).c_str()) == DRIVE_FIXED;
}

static bool pin(Sandbox& sandbox, const Request& r, HANDLE& exeFile) {
    exeFile = nullptr;
    Wide root = dos(r.root), exe = dos(r.exe);
    if (!root.empty() && root.back() == '\\') root.pop_back();
    if (!local(root) || !local(exe) || !starts(exe, root + L"\\") ||
        !starts(exe.substr(exe.size() - 4), L".exe")) return false;
    // Keep directory components open without delete sharing until the child is gone.
    size_t start = 3;
    for (;;) {
        const size_t end = exe.find('\\', start);
        bool file = end == Wide::npos;
        Wide path = L"\\\\?\\" + exe.substr(0, end);
        Handle h(CreateFileW(path.c_str(), file ? GENERIC_READ : FILE_READ_ATTRIBUTES,
            file ? FILE_SHARE_READ : FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS, nullptr));
        BY_HANDLE_FILE_INFORMATION info{};
        if (!h || !GetFileInformationByHandle(h.value, &info) ||
            info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT ||
            ((info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) == file) return false;
        if (end == root.size()) {
            sandbox.dosRoot = finalPath(h.value, VOLUME_NAME_DOS);
            sandbox.ntRoot = finalPath(h.value, VOLUME_NAME_NT);
            if (!local(sandbox.dosRoot) || sandbox.ntRoot.empty()) return false;
            sandbox.dosRoot += L"\\";
            sandbox.ntRoot += L"\\";
        }
        if (file && (info.nNumberOfLinks != 1 ||
            !starts(finalPath(h.value, VOLUME_NAME_DOS), sandbox.dosRoot))) return false;
        if (file) exeFile = h.value;
        sandbox.pins.push_back(std::move(h));
        if (file) break;
        start = end + 1;
    }
    if (sandbox.dosRoot.empty() || !exeFile) return false;
    if (r.scratch.empty()) {
        sandbox.dosScratch = sandbox.dosRoot.substr(0, sandbox.dosRoot.size() - 1);
        return true;
    }
    Wide scratch = dos(r.scratch);
    if (!scratch.empty() && scratch.back() == '\\') scratch.pop_back();
    if (!local(scratch)) return false;
    start = 3;
    for (;;) {
        const size_t end = scratch.find('\\', start);
        const bool leaf = end == Wide::npos;
        Wide path = L"\\\\?\\" + scratch.substr(0, end);
        Handle h(CreateFileW(path.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS, nullptr));
        BY_HANDLE_FILE_INFORMATION info{};
        if (!h || !GetFileInformationByHandle(h.value, &info) ||
            (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) ||
            !(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) return false;
        if (leaf) {
            sandbox.dosScratch = finalPath(h.value, VOLUME_NAME_DOS);
            if (!local(sandbox.dosScratch)) return false;
            const Wide scratchPrefix = sandbox.dosScratch + L"\\";
            if (starts(scratchPrefix, sandbox.dosRoot) || starts(sandbox.dosRoot, scratchPrefix)) return false;
        }
        sandbox.pins.push_back(std::move(h));
        if (leaf) break;
        start = end + 1;
    }
    return !sandbox.dosScratch.empty();
}

static bool matches(HANDLE file) {
    IMAGE_DOS_HEADER dosHeader{};
    DWORD n{};
    if (!ReadFile(file, &dosHeader, sizeof(dosHeader), &n, nullptr) || n != sizeof(dosHeader) ||
        dosHeader.e_magic != IMAGE_DOS_SIGNATURE || dosHeader.e_lfanew < 64) return false;
    LARGE_INTEGER pos{};
    pos.QuadPart = dosHeader.e_lfanew;
    IMAGE_NT_HEADERS nt{};
    if (!SetFilePointerEx(file, pos, nullptr, FILE_BEGIN) ||
        !ReadFile(file, &nt, sizeof(nt), &n, nullptr) || n != sizeof(nt)) return false;
#ifdef _WIN64
    constexpr WORD machine = IMAGE_FILE_MACHINE_AMD64;
#else
    constexpr WORD machine = IMAGE_FILE_MACHINE_I386;
#endif
    return nt.Signature == IMAGE_NT_SIGNATURE && nt.FileHeader.Machine == machine &&
        (nt.FileHeader.Characteristics & IMAGE_FILE_EXECUTABLE_IMAGE) &&
        !(nt.FileHeader.Characteristics & IMAGE_FILE_DLL) && nt.OptionalHeader.Magic == IMAGE_NT_OPTIONAL_HDR_MAGIC;
}

static bool restrictJob(HANDLE job, DWORD mb) {
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE |
        JOB_OBJECT_LIMIT_ACTIVE_PROCESS | JOB_OBJECT_LIMIT_PROCESS_MEMORY | JOB_OBJECT_LIMIT_JOB_MEMORY;
    limits.BasicLimitInformation.ActiveProcessLimit = 1;
    limits.JobMemoryLimit = limits.ProcessMemoryLimit = static_cast<SIZE_T>(mb) << 20;
    JOBOBJECT_BASIC_UI_RESTRICTIONS ui{JOB_OBJECT_UILIMIT_ALL};
    return SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits)) &&
        SetInformationJobObject(job, JobObjectBasicUIRestrictions, &ui, sizeof(ui));
}

static bool verified(HANDLE process, HANDLE job, PSID sid) {
    HANDLE token{};
    if (!OpenProcessToken(process, TOKEN_QUERY, &token)) return false;
    Handle owner(token);
    DWORD app{}, n{};
    alignas(void*) BYTE caps[4096]{}, id[512]{};
    BOOL inJob{};
    return GetTokenInformation(token, TokenIsAppContainer, &app, sizeof(app), &n) && app == 1 &&
        GetTokenInformation(token, TokenCapabilities, caps, sizeof(caps), &n) &&
        reinterpret_cast<TOKEN_GROUPS*>(caps)->GroupCount == 0 &&
        GetTokenInformation(token, TokenAppContainerSid, id, sizeof(id), &n) &&
        EqualSid(reinterpret_cast<TOKEN_APPCONTAINER_INFORMATION*>(id)->TokenAppContainer, sid) &&
        IsProcessInJob(process, job, &inJob) && inJob;
}

struct StartupStorage {
    PSID sid{};
    LPPROC_THREAD_ATTRIBUTE_LIST list{};
    PSECURITY_DESCRIPTOR stationSecurity{}, desktopSecurity{};
    ~StartupStorage() {
        if (list) DeleteProcThreadAttributeList(list);
        if (stationSecurity) LocalFree(stationSecurity);
        if (desktopSecurity) LocalFree(desktopSecurity);
        if (sid) LocalFree(sid);
    }
};

static void stageError(Report& report, const char* phase, DWORD error) {
    report.fail(phase);
    report.code += "-" + std::to_string(error);
}

// Only the host user and this task's exact lowbox SID get access to newly
// created GUI objects. A low integrity label permits use by the lowbox.
// No permissions on existing host window stations/desktops are changed.
static bool privateGuiSecurity(const Request& req, StartupStorage& attrs) {
    HANDLE token{};
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return false;
    Handle owner(token);
    DWORD bytes{};
    GetTokenInformation(token, TokenUser, nullptr, 0, &bytes);
    if (!bytes || bytes > 65536) return false;
    std::vector<BYTE> data(bytes);
    if (!GetTokenInformation(token, TokenUser, data.data(), bytes, &bytes)) return false;
    LPWSTR user{};
    if (!ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(data.data())->User.Sid, &user)) return false;
    Wide ownerSid(user);
    LocalFree(user);
    // Object-specific access plus READ_CONTROL, without WRITE_DAC or WRITE_OWNER.
    Wide common = L"D:P(A;;GA;;;" + ownerSid + L")(A;;";
    Wide tail = L";;;" + req.sid + L")S:(ML;;NW;;;LW)";
    Wide station = common + L"0x0002037f" + tail;
    Wide desk = common + L"0x000201ff" + tail;
    return ConvertStringSecurityDescriptorToSecurityDescriptorW(station.c_str(), SDDL_REVISION_1,
               &attrs.stationSecurity, nullptr) &&
           ConvertStringSecurityDescriptorToSecurityDescriptorW(desk.c_str(), SDDL_REVISION_1,
               &attrs.desktopSecurity, nullptr);
}

bool Sandbox::launch(const Request& req, Report& report) {
    std::vector<BYTE> storage;
    StartupStorage attrs;
    if (req.sid.find(L"S-1-15-2-") != 0 || req.sid.find_first_not_of(L"0123456789-", 2) != Wide::npos ||
        !ConvertStringSidToSidW(req.sid.c_str(), &attrs.sid) || !IsValidSid(attrs.sid) ||
        *GetSidSubAuthorityCount(attrs.sid) != 8) {
        report.fail("invalid-sid");
        return false;
    }
    HANDLE exeFile{};
    if (!pin(*this, req, exeFile)) { report.fail("pin-failed"); return false; }
    if (!matches(exeFile)) { report.fail("arch-mismatch"); return false; }
    SIZE_T bytes{};
    InitializeProcThreadAttributeList(nullptr, 2, 0, &bytes);
    DWORD attrError = GetLastError();
    if (!bytes || attrError != ERROR_INSUFFICIENT_BUFFER) {
        stageError(report, "attr-list-failed", attrError);
        return false;
    }
    storage.resize(bytes);

    job.value = CreateJobObjectW(nullptr, nullptr);
    if (!job) { stageError(report, "create-job-failed", GetLastError()); return false; }
    if (!restrictJob(job.value, req.memory)) { stageError(report, "restrict-job-failed", GetLastError()); return false; }
    wchar_t win[MAX_PATH]{};
    const UINT length = GetSystemWindowsDirectoryW(win, MAX_PATH);
    if (!length || length >= MAX_PATH) { stageError(report, "system-directory-failed", GetLastError()); return false; }
    windows = win;
    Wide env;
    // Case-insensitive alphabetical order per CreateProcess environment block.
    // Point profile and TEMP/TMP at the disposable scratch root (or sample root when omitted).
    const Wide& envRoot = dosScratch;
    for (const auto& row : {L"APPDATA=" + envRoot, L"LOCALAPPDATA=" + envRoot,
                            L"PATH=" + windows + L"\\System32;" + windows,
                            L"SystemDrive=" + windows.substr(0, 2), L"SystemRoot=" + windows,
                            L"TEMP=" + envRoot, L"TMP=" + envRoot,
                            L"USERPROFILE=" + envRoot, L"WINDIR=" + windows}) {
        env.append(row);
        env.push_back(0);
    }
    env.push_back(0);
    Wide name = L"BlueBox.CoTrace." + std::to_wstring(GetCurrentProcessId()) + L"." + std::to_wstring(GetTickCount64());
    if (!privateGuiSecurity(req, attrs)) { stageError(report, "gui-security-failed", GetLastError()); return false; }
    SECURITY_ATTRIBUTES stationSa{sizeof(SECURITY_ATTRIBUTES), attrs.stationSecurity, FALSE};
    SECURITY_ATTRIBUTES desktopSa{sizeof(SECURITY_ATTRIBUTES), attrs.desktopSecurity, FALSE};
    originalWinsta = GetProcessWindowStation();
    if (!originalWinsta) { stageError(report, "create-winsta-failed", GetLastError()); return false; }
    SetLastError(ERROR_SUCCESS);
    winsta = CreateWindowStationW(name.c_str(), 0, WINSTA_ALL_ACCESS, &stationSa);
    DWORD stationError = GetLastError();
    if (winsta && stationError == ERROR_ALREADY_EXISTS) {
        CloseWindowStation(winsta);
        winsta = nullptr;
    }
    if (winsta && !SetProcessWindowStation(winsta)) {
        stationError = GetLastError();
        CloseWindowStation(winsta);
        winsta = nullptr;
    }
    Wide stationName = name;
    if (!winsta) {
        // Fallback only creates a separate desktop with the same task SID ACL.
        // Every job UI restriction stays in force, even on the current station.
        wchar_t existing[MAX_PATH]{};
        DWORD needed{};
        if (!GetUserObjectInformationW(originalWinsta, UOI_NAME, existing, sizeof(existing), &needed)) {
            stageError(report, "create-winsta-failed", stationError);
            return false;
        }
        stationName = existing;
    }
    Wide deskName = name + L".desktop";
    SetLastError(ERROR_SUCCESS);
    desktop = CreateDesktopW(deskName.c_str(), nullptr, nullptr, 0, GENERIC_ALL, &desktopSa);
    DWORD deskError = GetLastError();
    if (!desktop || deskError == ERROR_ALREADY_EXISTS) {
        stageError(report, "create-desktop-failed", deskError);
        return false;
    }
    Wide fullDesktop = stationName + L"\\" + deskName;
    auto list = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(storage.data());
    if (!InitializeProcThreadAttributeList(list, 2, 0, &bytes)) {
        stageError(report, "attr-list-failed", GetLastError());
        return false;
    }
    attrs.list = list;
    SECURITY_CAPABILITIES capabilities{attrs.sid, nullptr, 0, 0};
    if (!UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES,
            &capabilities, sizeof(capabilities), nullptr, nullptr) ||
        !UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_JOB_LIST,
            &job.value, sizeof(HANDLE), nullptr, nullptr)) {
        stageError(report, "attr-list-failed", GetLastError());
        return false;
    }

    STARTUPINFOEXW startup{};
    startup.StartupInfo.cb = sizeof(startup);
    startup.StartupInfo.lpDesktop = fullDesktop.data();
    startup.StartupInfo.dwFlags = STARTF_USESHOWWINDOW;
    startup.StartupInfo.wShowWindow = SW_HIDE;
    startup.lpAttributeList = list;
    PROCESS_INFORMATION pi{};
    Wide cmd = L"\"" + req.exe + L"\"";
    constexpr DWORD flags = CREATE_SUSPENDED | DEBUG_ONLY_THIS_PROCESS | EXTENDED_STARTUPINFO_PRESENT |
                            CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT;
    if (!CreateProcessW(req.exe.c_str(), cmd.data(), nullptr, nullptr, FALSE, flags,
            env.data(), req.root.c_str(), &startup.StartupInfo, &pi)) {
        stageError(report, "launch-failed", GetLastError());
        return false;
    }
    process.value = pi.hProcess;
    primary.value = pi.hThread;
    pid = pi.dwProcessId;
    if (!verified(process.value, job.value, attrs.sid)) {
        report.fail("verify-token-failed");
        TerminateJobObject(job.value, 1);
        return false;
    }
    if (ResumeThread(primary.value) == DWORD(-1)) {
        stageError(report, "resume-failed", GetLastError());
        TerminateJobObject(job.value, 1);
        return false;
    }
    return true;
}

void Sandbox::terminate() noexcept {
    if (!process || exited) return;
    TerminateJobObject(job.value, 0);
    // Debug-event delivery holds the process even after a kill. Drain the exit
    // event before closing the desktop or letting the host delete the profile.
    const auto end = GetTickCount64() + 800;
    while (GetTickCount64() < end) {
        DEBUG_EVENT ev{};
        if (!WaitForDebugEventEx(&ev, 20)) {
            if (WaitForSingleObject(process.value, 0) == WAIT_OBJECT_0) break;
            continue;
        }
        if (ev.dwDebugEventCode == CREATE_PROCESS_DEBUG_EVENT && ev.u.CreateProcessInfo.hFile)
            CloseHandle(ev.u.CreateProcessInfo.hFile);
        if (ev.dwDebugEventCode == LOAD_DLL_DEBUG_EVENT && ev.u.LoadDll.hFile)
            CloseHandle(ev.u.LoadDll.hFile);
        ContinueDebugEvent(ev.dwProcessId, ev.dwThreadId, DBG_CONTINUE);
        if (ev.dwDebugEventCode == EXIT_PROCESS_DEBUG_EVENT) break;
    }
    exited = WaitForSingleObject(process.value, 100) == WAIT_OBJECT_0;
}
Sandbox::~Sandbox() {
    terminate();
    if (desktop) CloseDesktop(desktop);
    if (winsta) {
        if (originalWinsta) SetProcessWindowStation(originalWinsta);
        CloseWindowStation(winsta);
    }
}
} // namespace trace
