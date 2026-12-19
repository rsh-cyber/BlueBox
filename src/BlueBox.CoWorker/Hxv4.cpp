#include "worker.h"
#include <stdint.h>
#include <string.h>
#include <wchar.h>

// One request per isolated process. The host checks the suspended token and job, grants
// read-only access to .bin-<nonce>, and checks the output again after process termination.
namespace {
constexpr DWORD MaxImage = 16 * 1024 * 1024;
constexpr DWORD MaxPathChars = 32768;
constexpr DWORD MaxRecords = 512;
constexpr DWORD ManagerBytes = 0x30b0;
constexpr DWORD ContextOffset = 0x28;
constexpr DWORD ContextWords = (ManagerBytes - ContextOffset) / sizeof(DWORD);
constexpr DWORD LaneCount = 128;

// BBD1 pins one supported manager ABI. These are assertions about the statically
// identified layout. No address from the request is ever cast to a function pointer.
constexpr DWORD Constructor = 0xe2d0;
constexpr DWORD Initialize = 0x15630;
constexpr DWORD Update = 0x157d0;
struct Header {
    DWORD magic, ctor, initialize, update;
    DWORD textBytes, paramsBytes, archiveBytes;
    BYTE seed[8];
};
static_assert(sizeof(Header) == 36 && sizeof(void*) == 4 && ContextWords == 3106);
struct Input {
    Header header;
    BYTE data[32768 + 65535 + 32768];
};
struct Lane {
    DWORD start, end, capacity, context;
};
struct Record {
    DWORD parameter, callback;
};

Reply Fail(const char* code, DWORD value = 0) { return {false, code, value & 0x7fffffff}; }

bool IsIsolated() {
    BOOL member = FALSE;
    if (!IsProcessInJob(GetCurrentProcess(), nullptr, &member) || !member) return false;
    // No extra module search or loading. Refuse if the current Windows build has
    // no token query entry in its already mapped system base library.
    HMODULE base = GetModuleHandleW(L"kernelbase.dll");
    auto entry = base ? GetProcAddress(base, "GetTokenInformation") : nullptr;
    if (!entry) return false;
    decltype(&GetTokenInformation) query;
    static_assert(sizeof(query) == sizeof(entry));
    memcpy(&query, &entry, sizeof(query));
    DWORD bytes = 0, isolated = 0;
    TOKEN_GROUPS groups{};
    HANDLE token = GetCurrentProcessToken();
    return query(token, TokenIsAppContainer, &isolated, sizeof(isolated), &bytes) && isolated == 1 &&
        query(token, TokenCapabilities, &groups, sizeof(groups), &bytes) && bytes >= sizeof(DWORD) &&
        groups.GroupCount == 0;
}

struct Paths {
    wchar_t binary[MaxPathChars], input[MaxPathChars], output[MaxPathChars];

    bool Resolve() {
        DWORD size = GetModuleFileNameW(nullptr, binary, MaxPathChars);
        DWORD cwd = GetCurrentDirectoryW(MaxPathChars, output);
        if (!size || size >= MaxPathChars || !cwd || cwd >= MaxPathChars - 24) return false;
        wchar_t* leaf = wcsrchr(binary, L'\\');
        if (!leaf || _wcsicmp(leaf + 1, L"BlueBox.CoWorker.x86.exe")) return false;
        *leaf = 0;
        const wchar_t* bin = wcsrchr(binary, L'\\');
        if (!bin || wcsncmp(bin, L"\\.bin-", 6) || wcslen(bin + 6) != 32 ||
            wcsspn(bin + 6, L"0123456789abcdef") != 32) return false;
        const size_t rootLength = bin - binary;
        if (rootLength < 3 || cwd <= rootLength + 7 || _wcsnicmp(output, binary, rootLength) ||
            _wcsnicmp(output + rootLength, L"\\steps\\", 7)) return false;
        const wchar_t* step = output + rootLength + 7;
        if (wcslen(step) > 64 || wcsspn(step, L"abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_") != wcslen(step))
            return false;
        if ((GetFileAttributesW(binary) & FILE_ATTRIBUTE_REPARSE_POINT) ||
            (GetFileAttributesW(output) & FILE_ATTRIBUTE_REPARSE_POINT)) return false;
        return !wcscpy_s(input, binary) && !wcscat_s(input, L"\\input.bin") &&
            !wcscat_s(binary, L"\\bootstrap.dll") && !wcscat_s(output, L"\\derived-drip.json");
    }
};

HANDLE OpenInput(const wchar_t* path, DWORD minimum, DWORD maximum) {
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (file == INVALID_HANDLE_VALUE) return nullptr;
    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(file, &info) || info.nNumberOfLinks != 1 ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) ||
        info.nFileSizeHigh || info.nFileSizeLow < minimum || info.nFileSizeLow > maximum) {
        CloseHandle(file);
        return nullptr;
    }
    return file;
}

bool ReadInput(const wchar_t* path, DWORD amount, Input& input) {
    if (amount < sizeof(Header) || amount > sizeof(Header) + sizeof(input.data)) return false;
    HANDLE file = OpenInput(path, amount, amount);
    if (!file) return false;
    DWORD n = 0;
    BOOL ok = ReadFile(file, &input, amount, &n, nullptr);
    CloseHandle(file);
    if (!ok || amount != n) return false;
    const auto& h = input.header;
    return h.magic == 0x31444242 && h.ctor == Constructor && h.initialize == Initialize && h.update == Update &&
        h.textBytes && h.textBytes <= 32768 && !(h.textBytes & 1) &&
        h.archiveBytes && h.archiveBytes <= 32768 && !(h.archiveBytes & 1) &&
        h.paramsBytes && h.paramsBytes <= 65535 &&
        amount == sizeof(Header) + h.textBytes + h.paramsBytes + h.archiveBytes;
}

bool Readable(DWORD start, DWORD bytes) {
    if (!start || !bytes || start > MAXDWORD - bytes) return false;
    MEMORY_BASIC_INFORMATION page{};
    if (VirtualQuery(reinterpret_cast<void*>(start), &page, sizeof(page)) != sizeof(page) ||
        page.State != MEM_COMMIT || page.Type != MEM_PRIVATE || (page.Protect & PAGE_GUARD) ||
        !(page.Protect & (PAGE_READWRITE | PAGE_READONLY))) return false;
    const DWORD offset = start - reinterpret_cast<DWORD>(page.BaseAddress);
    return offset < page.RegionSize && bytes <= page.RegionSize - offset;
}

struct Module {
    BYTE* base;
    DWORD size;

    bool Code(DWORD rva, DWORD length = 1) const {
        if (rva < 0x1000 || rva >= size || length > size - rva) return false;
        MEMORY_BASIC_INFORMATION page{};
        if (VirtualQuery(base + rva, &page, sizeof(page)) != sizeof(page) || page.AllocationBase != base ||
            page.State != MEM_COMMIT || page.Type != MEM_IMAGE || (page.Protect & PAGE_GUARD) ||
            !(page.Protect & PAGE_EXECUTE_READ)) return false;
        const DWORD offset = reinterpret_cast<DWORD>(base + rva) - reinterpret_cast<DWORD>(page.BaseAddress);
        return offset < page.RegionSize && length <= page.RegionSize - offset;
    }

    bool Validate() {
        const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 64 || dos->e_lfanew > 4096) return false;
        const auto pe = reinterpret_cast<const IMAGE_NT_HEADERS32*>(base + dos->e_lfanew);
        if (pe->Signature != IMAGE_NT_SIGNATURE || pe->FileHeader.Machine != IMAGE_FILE_MACHINE_I386 ||
            !(pe->FileHeader.Characteristics & IMAGE_FILE_DLL) || pe->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC)
            return false;
        size = pe->OptionalHeader.SizeOfImage;
        if (size > MaxImage || reinterpret_cast<DWORD>(base) > MAXDWORD - size ||
            !Code(Constructor, 12) || !Code(Initialize, 22) || !Code(Update, 22)) return false;

        // Match both code signatures, ignoring relocated addresses.
        constexpr BYTE setup[] = {0x56,0x57,0x8b,0xf9,0xc7,0x07,0,0,0,0,0xc7,0x47};
        constexpr BYTE frame[] = {0x55,0x8b,0xec,0x83,0xec,0x2c,0xa1};
        constexpr BYTE cookie[] = {0x33,0xc5,0x89,0x45,0xfc};
        constexpr BYTE first[] = {0x53,0x56,0x8b,0x75,0x08,0x57};
        constexpr BYTE second[] = {0x8b,0x55,0x08,0x8b,0x45,0x10};
        return !memcmp(base + Constructor, setup, sizeof(setup)) &&
            !memcmp(base + Initialize, frame, sizeof(frame)) && !memcmp(base + Update, frame, sizeof(frame)) &&
            !memcmp(base + Initialize + 11, cookie, sizeof(cookie)) && !memcmp(base + Update + 11, cookie, sizeof(cookie)) &&
            !memcmp(base + Initialize + 16, first, sizeof(first)) && !memcmp(base + Update + 16, second, sizeof(second));
    }
};

// An opcode in the exported data is never called. Keep only the canonical addresses
// of the bounded operations interpreted in managed code, discarding the load base.
bool IsOpcode(DWORD rva) {
    constexpr DWORD allowed[] = {
        0x17c50, 0x17c60, 0x17cb0, 0x17cd0, 0x17cf0, 0x17d10, 0x17d30, 0x17d50, 0x17d70, 0x17da0,
        0x17db0, 0x17dd0, 0x17de0, 0x17df0, 0x17e00, 0x17e10, 0x17e30, 0x17e50, 0x17e60, 0x17e80, 0x51d90
    };
    for (DWORD code : allowed) if (code == rva) return true;
    return false;
}

// The encoder only emits literals, unsigned integers and hex. It cannot include
// filenames, member data or arbitrary text supplied by the DLL.
struct Document {
    char json[2 * 1024 * 1024];
    DWORD size;

    void Append(char c) {
        if (size < sizeof(json)) json[size++] = c;
    }
    void Text(const char* literal) {
        while (*literal) Append(*literal++);
    }
    void Number(DWORD n) {
        char scratch[10];
        DWORD count = 0;
        do {
            scratch[count++] = static_cast<char>('0' + n % 10);
            n /= 10;
        } while (n);
        while (count) Append(scratch[--count]);
    }
    void Hex(const BYTE* begin, DWORD length) {
        const char digits[] = "0123456789abcdef";
        Append('"');
        for (DWORD i = 0; i < length; ++i) {
            Append(digits[begin[i] >> 4]);
            Append(digits[begin[i] & 15]);
        }
        Append('"');
    }
    void Words(const BYTE* start, DWORD count) {
        Append('[');
        for (DWORD i = 0; i < count; ++i) {
            if (i) Append(',');
            DWORD value = 0;
            memcpy(&value, start + sizeof(DWORD) * i, sizeof(value));
            Number(value);
        }
        Append(']');
    }
    bool Save(const wchar_t* output) const {
        if (!size || size >= sizeof(json)) return false;
        HANDLE file = CreateFileW(output, GENERIC_WRITE, 0, nullptr, CREATE_NEW,
            FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (file == INVALID_HANDLE_VALUE) return false;
        DWORD written = 0;
        const BOOL ok = WriteFile(file, json, size, &written, nullptr);
        return CloseHandle(file) && ok && written == size;
    }
};

Reply Export(const Module& image, const BYTE* manager, const wchar_t* output) {
    DWORD table = 0;
    const BYTE* core = manager + 8;
    memcpy(&table, core, sizeof(table));
    if ((table & 3) || !Readable(table, 4 + LaneCount * sizeof(Lane))) return Fail("derive-table");
    const auto lanes = reinterpret_cast<const Lane*>(table + 4);
    static Document doc{};
    doc.Text("{\"hxv4_key\":");
    doc.Hex(core + 0x3038, 32);
    doc.Text(",\"hxv4_nonce0\":");
    doc.Hex(core + 0x3078, 24);
    doc.Text(",\"hxv4_nonce1\":");
    doc.Hex(core + 0x3058, 24);
    doc.Text(",\"holder_words\":");
    doc.Words(core, 6);
    doc.Text(",\"context_u32\":");
    doc.Words(manager + ContextOffset, ContextWords);
    doc.Text(",\"lanes\":[");
    for (DWORD i = 0; i < LaneCount; ++i) {
        const Lane lane = lanes[i];
        const DWORD length = lane.end - lane.start;
        if ((lane.start & 3) || lane.end <= lane.start || length % sizeof(Record) ||
            length > MaxRecords * sizeof(Record) || lane.context != reinterpret_cast<DWORD>(manager + ContextOffset) ||
            !Readable(lane.start, length)) return Fail("derive-lanes", i);
        if (i) doc.Append(',');
        doc.Text("{\"index\":");
        doc.Number(i);
        doc.Text(",\"records\":[");
        const auto records = reinterpret_cast<const Record*>(lane.start);
        for (DWORD n = 0; n < length / sizeof(Record); ++n) {
            const Record row = records[n];
            const DWORD rva = row.callback - reinterpret_cast<DWORD>(image.base);
            if (!IsOpcode(rva) || !image.Code(rva)) return Fail("derive-opcode", i);
            if (n) doc.Append(',');
            doc.Append('[');
            doc.Number(row.parameter);
            doc.Append(',');
            doc.Number(rva);
            doc.Append(']');
        }
        doc.Text("]}");
    }
    doc.Text("]}");
    return doc.Save(output) ? Reply{true, "derived", doc.size} : Fail("derive-output");
}

Reply Derive(Input& input, const Paths& paths) {
    if (GetModuleHandleW(L"bootstrap.dll") || !SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32))
        return Fail("derive-search");
    HMODULE dll = LoadLibraryExW(paths.binary, nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!dll) return Fail("derive-load", GetLastError());
    static wchar_t loaded[MaxPathChars];
    const DWORD count = GetModuleFileNameW(dll, loaded, MaxPathChars);
    Module image{reinterpret_cast<BYTE*>(dll), 0};
    if (!count || count >= MaxPathChars || _wcsicmp(loaded, paths.binary) || !image.Validate())
        return Fail("derive-layout");

    // The ABI requires the owning object for construction and its embedded core
    // for both updates. All text lengths are byte counts, excluding terminators.
    using Construct = void* (__thiscall*)(void*);
    using Start = BYTE (__thiscall*)(void*, BYTE*, DWORD, BYTE*, DWORD);
    using Bind = int (__thiscall*)(void*, BYTE*, DWORD, BYTE*);
    auto manager = static_cast<BYTE*>(VirtualAlloc(nullptr, ManagerBytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!manager) return Fail("derive-memory");
    auto& h = input.header;
    BYTE* params = input.data + h.textBytes;
    BYTE* archive = params + h.paramsBytes;
    reinterpret_cast<Construct>(image.base + Constructor)(manager);
    if (!reinterpret_cast<Start>(image.base + Initialize)(manager + 8, input.data, h.textBytes, params, h.paramsBytes))
        return Fail("derive-init");
    reinterpret_cast<Bind>(image.base + Update)(manager + 8, archive, h.archiveBytes, h.seed);
    return Export(image, manager, paths.output);
}
}

Reply DeriveHxv4(const Request& request) {
    if (request.input[0] || !IsIsolated()) return Fail("derive-isolation");
    static Paths paths{};
    static Input input{};
    if (!paths.Resolve()) return Fail("derive-path");
    if (!ReadInput(paths.input, request.value, input)) return Fail("derive-input");
    HANDLE pin = OpenInput(paths.binary, 1024, MaxImage);
    if (!pin) return Fail("derive-component");
    Reply result{};
    __try {
        result = Derive(input, paths);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        result = Fail("derive-exception", GetExceptionCode());
    }
    CloseHandle(pin);
    // Process lifetime owns the manager, module and temporary data. No unload or
    // reuse across requests. The host removes the step and profile after exit.
    return result;
}
