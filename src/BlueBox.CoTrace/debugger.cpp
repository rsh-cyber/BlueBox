#include "trace.h"
#include <array>
#include <map>
#include <stdexcept>
#include <iterator>

namespace trace {
namespace {
enum class Api { Create, Open, Read, Seek, Section, Map, Close, Return };
constexpr const char* exports[] = { "NtCreateFile", "NtOpenFile", "NtReadFile",
    "NtSetInformationFile", "NtCreateSection", "NtMapViewOfSection", "NtClose" };

struct UnicodeName { USHORT length, capacity; Address buffer; };
struct ObjectName { ULONG length; Address root, name; };
struct IoResult { Address status, information; };
static_assert(offsetof(UnicodeName, buffer) == sizeof(Address));
static_assert(offsetof(ObjectName, name) == 2 * sizeof(Address));
static_assert(offsetof(IoResult, information) == sizeof(Address));

struct Image {
    Wide name;
    DWORD size{};
    bool system{};
    std::vector<std::pair<DWORD,DWORD>> code;
    bool executable(DWORD rva) const {
        for (auto range : code) if (rva >= range.first && rva < range.second) return true;
        return false;
    }
};
struct File { Wide path; uint64_t pos{}, generation{}; };
struct Call {
    Api api{};
    Address ret{}, sp{}, handle{}, output{};
    uint64_t offset{}, length{}, generation{};
    Wide path, caller;
};
struct Breakpoint {
    Api api;
    BYTE original;
    size_t refs{};
};
struct Thread {
    HANDLE handle{}; // debug handles are closed by Windows on the corresponding exit event
    std::vector<Call> pending;
};
struct EventGuard {
    const DEBUG_EVENT& ev;
    DWORD status = DBG_CONTINUE;
    ~EventGuard() { ContinueDebugEvent(ev.dwProcessId, ev.dwThreadId, status); }
};

struct TraceError { const char* code; };
[[noreturn]] void invalid(const char* code) { throw TraceError{code}; }
Address addr(const void* p) { return reinterpret_cast<Address>(p); }
#ifdef _WIN64
auto& ip(CONTEXT& c) { return c.Rip; }
Address stack(const CONTEXT& c) { return c.Rsp; }
#else
auto& ip(CONTEXT& c) { return c.Eip; }
Address stack(const CONTEXT& c) { return c.Esp; }
#endif

class Debugger {
    Sandbox& box;
    Report& report;
    const Request& request;
    HANDLE process;
    Wide user;
    Address ntdll{};
    DWORD systemCount{}, exceptions{}, stepping{};
    Address rearm{};
    uint64_t sequence{};
    bool installed{};
    std::map<Address,Image> images;
    std::map<Address,File> files;
    std::map<Address,Wide> sections;
    std::map<DWORD,Thread> threads;
    std::map<Address,Breakpoint> points;
    // Keep retired return bytes until the address range is unloaded or reused.
    std::map<Address,BYTE> retiredOriginal;
    std::vector<HANDLE> suspended;

    bool copy(Address from, void* target, size_t size) const {
        SIZE_T got{};
        return from && size <= UINTPTR_MAX - from &&
            ReadProcessMemory(process, reinterpret_cast<LPCVOID>(from), target, size, &got) && got == size;
    }
    template<class T> bool get(Address from, T& out) const { return copy(from, &out, sizeof(out)); }
    Address arg(const CONTEXT& c, unsigned index) const {
#ifdef _WIN64
        if (index == 1) return c.Rcx;
        if (index == 2) return c.Rdx;
        if (index == 3) return c.R8;
        if (index == 4) return c.R9;
#endif
        Address result{};
        if (!get(stack(c) + index * sizeof(Address), result)) return 0;
        return result;
    }
    bool privateName(const Wide& name) const {
        if (user.empty() || name.size() < user.size()) return false;
        const int n = static_cast<int>(user.size());
        for (size_t i = 0; i <= name.size() - user.size(); ++i)
            if (CompareStringOrdinal(name.data()+i, n, user.data(), n, TRUE) == CSTR_EQUAL) return true;
        return false;
    }
    bool relative(Wide raw, Wide& path, bool directory = false) const {
        if (starts(raw,L"\\??\\") || starts(raw,L"\\\\?\\")) raw.erase(0,4);
        if (starts(raw,L"\\SystemRoot\\")) raw = box.windows + raw.substr(11);
        if (starts(raw, box.dosRoot)) path = raw.substr(box.dosRoot.size());
        else if (starts(raw, box.ntRoot)) path = raw.substr(box.ntRoot.size());
        else if (directory && (starts(raw+L"\\", box.dosRoot) || starts(raw+L"\\", box.ntRoot))) {
            path.clear();
            return true;
        } else return false;
        if (directory && !path.empty() && path.back() == '\\') path.pop_back();
        if (directory && path.empty()) return true;
        if (!safeParts(path) || path.find(L"..") != Wide::npos || privateName(path)) return false;
        std::replace(path.begin(),path.end(),L'\\',L'/');
        const Text escaped = quotedUtf8(path);
        return escaped.size() <= 1450 && escaped != "\"unknown\"";
    }
    bool fileName(Address pointer, Wide& path) const {
        ObjectName obj{};
        UnicodeName u{};
        if (!get(pointer,obj) || obj.length < sizeof(obj) || !get(obj.name,u) ||
            !u.length || u.length > 2048 || u.length > u.capacity || u.length % 2) return false;
        Wide name(u.length / sizeof(wchar_t),0);
        if (!copy(u.buffer,name.data(),u.length)) return false;
        if (obj.root) {
            auto parent = files.find(obj.root);
            if (name.front() == '\\') return false;
            Wide prefix;
            if (parent != files.end()) prefix = parent->second.path;
            else {
                // The loader can establish the current directory before the initial breakpoint.
                HANDLE local{};
                if (!DuplicateHandle(process,reinterpret_cast<HANDLE>(obj.root),GetCurrentProcess(),
                    &local,0,FALSE,0)) return false;
                Handle close(local);
                if (GetFileType(local) != FILE_TYPE_DISK) return false;
                Wide dir = finalPath(local,VOLUME_NAME_DOS | FILE_NAME_OPENED);
                if (!relative(dir,prefix,true)) return false;
            }
            std::replace(prefix.begin(),prefix.end(),L'/',L'\\');
            name = box.dosRoot + (prefix.empty() ? L"" : prefix + L"\\") + name;
        }
        return relative(std::move(name),path,true);
    }

    static Address rangeEnd(Address base, DWORD size) {
        return size > UINTPTR_MAX - base ? UINTPTR_MAX : base + size;
    }
    void clearRetiredRange(Address base, DWORD size) {
        const Address end = rangeEnd(base,size);
        retiredOriginal.erase(retiredOriginal.lower_bound(base),retiredOriginal.lower_bound(end));
    }
    bool hasActiveRange(Address base, DWORD size) const {
        auto it = points.lower_bound(base);
        return it != points.end() && it->first < rangeEnd(base,size);
    }
    void recordRetired(Address location, BYTE original) {
        auto found = retiredOriginal.find(location);
        if (found != retiredOriginal.end()) {
            if (found->second != original) invalid("thread-context");
            return;
        }
        if (retiredOriginal.size() >= 65536) invalid("thread-context");
        retiredOriginal.emplace(location,original);
    }
    void unload(Address base) {
        auto it = images.find(base);
        if (it == images.end()) return;
        clearRetiredRange(base,it->second.size);
        if (hasActiveRange(base,it->second.size)) invalid("module-unload");
        images.erase(it);
        if (ntdll == base) ntdll = 0;
    }

    void module(HANDLE file, Address base, bool main) {
        Wide path;
        {
            Handle closed(file);
            if (closed) path = finalPath(file, VOLUME_NAME_DOS);
        }
        if (path.empty() && main) path = finalPath(box.pins.back().value, VOLUME_NAME_DOS);
        IMAGE_DOS_HEADER dos{};
        IMAGE_NT_HEADERS nt{};
        if (!get(base,dos) || dos.e_magic != IMAGE_DOS_SIGNATURE || dos.e_lfanew < 64 ||
            dos.e_lfanew > 1048576 || !get(base+dos.e_lfanew,nt) || nt.Signature != IMAGE_NT_SIGNATURE ||
            nt.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR_MAGIC || !nt.OptionalHeader.SizeOfImage) return;
        Image image{};
        image.size = nt.OptionalHeader.SizeOfImage;
        image.name = path.substr(path.find_last_of(L"\\/")+1);
        if (image.name.size() > 220 || !safeParts(image.name) || privateName(image.name)) image.name = L"unknown";
        image.system = starts(path,box.windows + L"\\System32\\") ||
            starts(path,box.windows + L"\\SysWOW64\\") || starts(path,box.windows + L"\\WinSxS\\");
        if (image.system && _wcsicmp(image.name.c_str(),L"ntdll.dll") == 0 && !ntdll) ntdll = base;
        const Address headers = base + dos.e_lfanew + offsetof(IMAGE_NT_HEADERS,OptionalHeader) + nt.FileHeader.SizeOfOptionalHeader;
        for (unsigned i = 0; i < nt.FileHeader.NumberOfSections && i < 96; ++i) {
            IMAGE_SECTION_HEADER section{};
            if (!get(headers+i*sizeof(section),section)) break;
            if ((section.Characteristics & IMAGE_SCN_MEM_EXECUTE) && section.VirtualAddress < image.size)
                image.code.emplace_back(section.VirtualAddress,section.VirtualAddress+
                    std::min(image.size-section.VirtualAddress,section.Misc.VirtualSize));
        }
        if (images.size() >= 2048) invalid("module-limit");
        clearRetiredRange(base,image.size);
        if (hasActiveRange(base,image.size)) invalid("breakpoint-collision");
        images[base] = image;
        if (!image.system || ++systemCount <= 32)
            report.emit("{\"type\":\"module\",\"name\":" + quotedUtf8(image.name) +
                ",\"size\":" + std::to_string(image.size) + ",\"isSystem\":" + (image.system ? "true}" : "false}"));
    }

    const Image* resolve(Address value, DWORD& rva) const {
        auto it = images.upper_bound(value);
        if (it == images.begin()) return nullptr;
        --it;
        Address delta = value - it->first;
        if (delta >= it->second.size) return nullptr;
        rva = static_cast<DWORD>(delta);
        return &it->second;
    }
    Wide caller(Address sp, Address direct) const {
        auto label = [](const Image& img, DWORD rva) {
            Text s = hex(rva,8);
            return img.name + L"+" + Wide(s.begin(),s.end());
        };
        DWORD rva{};
        std::array<Address,256/sizeof(Address)> words{};
        if (copy(sp,words.data(),sizeof(words))) {
            for (Address value : words) {
                auto img = resolve(value,rva);
                if (img && !img->system && img->executable(rva)) return label(*img,rva);
            }
        }
        auto img = resolve(direct,rva);
        return img ? label(*img,rva) : L"unknown";
    }
    void patch(Address location, BYTE before, BYTE after) {
        BYTE actual{};
        SIZE_T written{};
        auto dest = reinterpret_cast<void*>(location);
        if (!get(location,actual) || actual != before ||
            !WriteProcessMemory(process,dest,&after,1,&written) || written != 1 ||
            !FlushInstructionCache(process,dest,1)) invalid("breakpoint-write");
    }
    void install(Address location, Api api) {
        auto found = points.find(location);
        if (found != points.end()) {
            if (api != Api::Return || found->second.api != Api::Return) invalid("breakpoint-collision");
            ++found->second.refs;
            retiredOriginal.erase(location);
            return;
        }
        DWORD rva{};
        const Image* image = resolve(location,rva);
        BYTE original{};
        // The stack and in-memory PE section descriptors belong to the
        // untrusted process. Only patch executable, image-backed code.
        MEMORY_BASIC_INFORMATION page{};
        constexpr DWORD execute = PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
        if (!image || !image->executable(rva) ||
            !VirtualQueryEx(process,reinterpret_cast<LPCVOID>(location),&page,sizeof(page)) ||
            page.Type != MEM_IMAGE || addr(page.AllocationBase) != location-rva ||
            !(page.Protect & execute) || (page.Protect & PAGE_GUARD) ||
            !get(location,original) || original == 0xcc) invalid("breakpoint-target");
        patch(location,original,0xcc);
        points.emplace(location,Breakpoint{api,original,1});
        retiredOriginal.erase(location);
    }
    void initialize() {
        HMODULE local = GetModuleHandleW(L"ntdll.dll");
        auto image = images.find(ntdll);
        if (!local || !ntdll || image == images.end()) invalid("missing-ntdll");
        for (size_t i = 0; i < std::size(exports); ++i) {
            auto fn = GetProcAddress(local,exports[i]);
            if (!fn) invalid("missing-api");
            Address delta = reinterpret_cast<Address>(fn) - addr(local);
            if (delta >= image->second.size) invalid("api-out-of-range");
            install(ntdll+delta,static_cast<Api>(i));
        }
        installed = true;
    }

    void enter(Api api, const CONTEXT& ctx, Thread& thread) {
        Call call{};
        call.api = api;
        call.handle = arg(ctx,1);
        if (api == Api::Close) {
            files.erase(call.handle);
            sections.erase(call.handle);
            return;
        }
        if (api == Api::Open || api == Api::Create) {
            if (!fileName(arg(ctx,3),call.path)) return;
            call.output = call.handle;
        } else if (api == Api::Map) {
            auto section = sections.find(call.handle);
            if (section == sections.end()) return;
            call.path = section->second;
            Address off = arg(ctx,6), size{};
            call.output = arg(ctx,7);
            if ((off && !get(off,call.offset)) || !get(call.output,size)) return;
            call.length = size;
        } else {
            if (api == Api::Section) {
                call.output = call.handle;
                call.handle = arg(ctx,7);
            }
            auto file = files.find(call.handle);
            if (file == files.end() || file->second.path.empty()) return;
            call.path = file->second.path;
            call.generation = file->second.generation;
            if (api == Api::Seek) {
                if (arg(ctx,5) != 14 || arg(ctx,4) < 8 || !get(arg(ctx,3),call.offset) || call.offset > INT64_MAX)
                    return;
            } else if (api == Api::Read) {
                call.output = arg(ctx,5);
                call.length = static_cast<DWORD>(arg(ctx,7));
                Address pointer = arg(ctx,8);
                int64_t off = -2;
                if (pointer && !get(pointer,off)) return;
                call.offset = off < 0 ? file->second.pos : static_cast<uint64_t>(off);
            }
        }
        call.sp = stack(ctx);
        if (!get(call.sp,call.ret) || thread.pending.size() >= 64) invalid("call-stack");
        call.caller = caller(call.sp,call.ret);
        install(call.ret,Api::Return);
        thread.pending.push_back(std::move(call));
    }

    void leave(const Call& call, DWORD status) {
        const Text path = quotedUtf8(call.path);
        const Text name = quotedUtf8(call.caller);
        const Text from = ",\"caller\":" + (name.size() <= 380 ? name : "\"unknown\"");
        const Text result = ",\"status\":" + std::to_string(status);
        if (status & 0x80000000u) {
            if ((call.api == Api::Create || call.api == Api::Open) && !call.path.empty() &&
                (status == 0xC0000034 || status == 0xC000003A))
                report.emit("{\"type\":\"missing\",\"relPath\":" + path + result + from + "}");
            return;
        }
        if (call.api == Api::Create || call.api == Api::Open || call.api == Api::Section) {
            Address handle{};
            if (status == 0x103 || !get(call.output,handle) || !handle) return;
            if (files.size()+sections.size() >= 16384) invalid("handle-limit");
            if (call.api == Api::Section) {
                sections[handle] = call.path;
                return;
            }
            files[handle] = {call.path,0,++sequence};
            if (!call.path.empty())
                report.emit("{\"type\":\"open\",\"relPath\":" + path + ",\"handle\":\"" + hex(handle) + "\"" + result + from + "}");
            return;
        }
        const bool mapping = call.api == Api::Map;
        uint64_t length = call.length;
        if (mapping) {
            Address actual{};
            if (!get(call.output,actual)) return;
            if (actual) length = actual;
        } else {
            auto file = files.find(call.handle);
            if (file == files.end() || file->second.generation != call.generation) return;
            if (call.api == Api::Seek) {
                if (status == 0) file->second.pos = call.offset;
                return;
            }
            if (status != 0x103) {
                IoResult io{};
                if (!get(call.output,io) || io.information > call.length) return;
                length = io.information;
            }
            file->second.pos = call.offset + length;
        }
        if (length)
            report.emit("{\"type\":\"read\",\"relPath\":" + path + ",\"offset\":" + std::to_string(call.offset) +
                ",\"length\":" + std::to_string(length) + from + ",\"mode\":\"" + (mapping ? "map\"}" : "file\"}"));
    }

    void pause(HANDLE thread) {
        if (std::find(suspended.begin(),suspended.end(),thread) != suspended.end()) return;
        if (SuspendThread(thread) == DWORD(-1)) {
            // During process rundown, the OS can refuse suspension before
            // delivering EXIT_THREAD. Only skip a kernel-confirmed exiting thread.
            using Query = LONG (NTAPI*)(HANDLE, ULONG, PVOID, ULONG, PULONG);
            auto proc = GetProcAddress(GetModuleHandleW(L"ntdll.dll"),"NtQueryInformationThread");
            Query query{};
            static_assert(sizeof(proc) == sizeof(query));
            memcpy(&query,&proc,sizeof(query));
            ULONG exiting{};
            constexpr ULONG threadIsTerminated = 20;
            if (query && query(thread,threadIsTerminated,&exiting,sizeof(exiting),nullptr) == 0 && exiting) return;
            DWORD code{};
            if (WaitForSingleObject(thread,0) == WAIT_OBJECT_0 ||
                (GetExitCodeThread(thread,&code) && code != STILL_ACTIVE)) return;
            invalid("thread-pause");
        }
        suspended.push_back(thread);
    }
    void reinsert() {
        // Only reinsert owns the disarmed point during a single step. A different
        // thread may have removed its final pending reference in the meantime.
        if (rearm) {
            auto it = points.find(rearm);
            if (it != points.end()) {
                if (it->second.refs > 0) patch(rearm,it->second.original,0xcc);
                else {
                    if (it->second.api == Api::Return) recordRetired(rearm,it->second.original);
                    points.erase(it);
                }
            }
        }
        for (HANDLE h : suspended)
            if (ResumeThread(h) == DWORD(-1) && WaitForSingleObject(h,0) != WAIT_OBJECT_0) invalid("thread-resume");
        suspended.clear();
        stepping = 0;
        rearm = 0;
    }
    void hit(DWORD tid, Address where, Breakpoint& bp) {
        auto found = threads.find(tid);
        if (found == threads.end()) return;
        auto& thread = found->second;
        CONTEXT ctx{};
        ctx.ContextFlags = CONTEXT_CONTROL | CONTEXT_INTEGER;
        if (stepping || !GetThreadContext(thread.handle,&ctx) || ip(ctx) != where+1) invalid("thread-context");
        --ip(ctx);
        patch(where,0xcc,bp.original);
        if (bp.api != Api::Return) enter(bp.api,ctx,thread);
        else {
            auto& pending = thread.pending;
            if (!pending.empty() && pending.back().ret == where) {
#ifdef _WIN64
                DWORD status = static_cast<DWORD>(ctx.Rax);
#else
                DWORD status = ctx.Eax;
#endif
                leave(pending.back(),status);
                pending.pop_back();
                if (!bp.refs) invalid("thread-context");
                --bp.refs;
            }
        }
        if (!bp.refs) {
            if (bp.api != Api::Return) invalid("thread-context");
            recordRetired(where,bp.original);
            points.erase(where);
        } else {
            for (auto& [id, state] : threads) if (id != tid) pause(state.handle);
            stepping = tid;
            rearm = where;
            ctx.EFlags |= 0x100;
        }
        if (!SetThreadContext(thread.handle,&ctx)) invalid("thread-step");
    }
    bool rewindBreakpoint(DWORD tid, Address address, bool pauseIfOther) {
        auto t = threads.find(tid);
        if (t == threads.end()) return false;
        CONTEXT ctx{};
        ctx.ContextFlags = CONTEXT_CONTROL | CONTEXT_INTEGER;
        if (!GetThreadContext(t->second.handle,&ctx) || ip(ctx) != address+1) return false;
        --ip(ctx);
        if (!SetThreadContext(t->second.handle,&ctx)) return false;
        if (pauseIfOther && stepping && tid != stepping) pause(t->second.handle);
        return true;
    }
    bool matchesRetired(Address address) const {
        if (points.find(address) != points.end()) return false;
        auto it = retiredOriginal.find(address);
        if (it == retiredOriginal.end()) return false;
        DWORD rva{};
        auto image = resolve(address,rva);
        BYTE cur{};
        return image && image->executable(rva) && get(address,cur) && cur == it->second && cur != 0xcc;
    }
    DWORD exception(DWORD tid, const EXCEPTION_DEBUG_INFO& event) {
        const auto code = event.ExceptionRecord.ExceptionCode;
        const auto address = addr(event.ExceptionRecord.ExceptionAddress);
        if (code == EXCEPTION_BREAKPOINT && event.dwFirstChance) {
            if (!installed) { initialize(); return DBG_CONTINUE; }
            if (stepping && tid == stepping) invalid("thread-context");
            auto it = points.find(address);
            if (it != points.end()) {
                // An event can have been queued before its thread's exit event.
                if (threads.find(tid) == threads.end()) return DBG_CONTINUE;
                if (stepping) {
                    if (!rewindBreakpoint(tid,address,true)) invalid("thread-context");
                } else hit(tid,address,it->second);
                return DBG_CONTINUE;
            }
            if (matchesRetired(address)) {
                if (threads.find(tid) == threads.end()) return DBG_CONTINUE;
                if (!rewindBreakpoint(tid,address,stepping != 0)) invalid("thread-context");
                return DBG_CONTINUE;
            }
        }
        if (code == EXCEPTION_SINGLE_STEP && stepping) {
            if (tid != stepping) invalid("thread-context");
            auto t = threads.find(tid);
            if (t == threads.end()) invalid("thread-context");
            CONTEXT ctx{};
            ctx.ContextFlags = CONTEXT_CONTROL;
            if (!GetThreadContext(t->second.handle,&ctx)) invalid("thread-context");
            if (ctx.EFlags & 0x100u) {
                ctx.EFlags &= ~0x100u;
                if (!SetThreadContext(t->second.handle,&ctx)) invalid("thread-context");
            }
            reinsert();
            return DBG_CONTINUE;
        }
        // A faulting single-step instruction cannot leave other threads suspended.
        // observe() terminates the sandbox on this fail-closed path.
        if (stepping && tid == stepping) invalid("thread-context");
        if (code != EXCEPTION_BREAKPOINT && code != EXCEPTION_SINGLE_STEP &&
            (!event.dwFirstChance || code == EXCEPTION_ACCESS_VIOLATION || code == EXCEPTION_ILLEGAL_INSTRUCTION ||
             code == EXCEPTION_STACK_OVERFLOW) && exceptions < 8) {
            ++exceptions;
            DWORD rva{};
            auto image = resolve(address,rva);
            report.emit("{\"type\":\"exception\",\"code\":\"" + hex(code,8) +
                "\",\"module\":" + quotedUtf8(image ? image->name : L"unknown") + ",\"rva\":\"" + hex(rva,8) +
                "\",\"firstChance\":" + (event.dwFirstChance ? "true}" : "false}"));
        }
        if (!event.dwFirstChance) {
            report.exitCode = code;
            report.fail("target-exception");
            report.stop = "exception";
        }
        return DBG_EXCEPTION_NOT_HANDLED;
    }
    void removeThread(DWORD tid) {
        if (stepping == tid) reinsert();
        auto thread = threads.find(tid);
        if (thread == threads.end()) return;
        HANDLE h = thread->second.handle;
        suspended.erase(std::remove(suspended.begin(),suspended.end(),h),suspended.end());
        for (const auto& call : thread->second.pending) {
            auto it = points.find(call.ret);
            if (it == points.end()) continue;
            auto& bp = it->second;
            if (bp.api != Api::Return || !bp.refs) invalid("thread-context");
            if (--bp.refs > 0) continue;
            if (stepping && call.ret == rearm) continue; // reinsert owns this disarmed point
            patch(call.ret,0xcc,bp.original);
            recordRetired(call.ret,bp.original);
            points.erase(it);
        }
        threads.erase(thread);
    }
public:
    Debugger(Sandbox& sandbox, Report& output, const Request& r) :
        box(sandbox), report(output), request(r), process(box.process.value) {
        wchar_t name[512]{};
        DWORD n = static_cast<DWORD>(std::size(name));
        if (!GetUserNameW(name,&n)) invalid("privacy-check");
        user = name;
    }
    void run() {
        for (;;) {
            if (report.events >= request.limit) {
                report.truncated = true;
                report.finish("max-events");
                break;
            }
            if (GetTickCount64()-report.start >= request.timeout) {
                report.finish("timeout");
                break;
            }
            DEBUG_EVENT ev{};
            if (!WaitForDebugEventEx(&ev,50)) {
                if (GetLastError() == ERROR_SEM_TIMEOUT) continue;
                invalid("debug-wait");
            }
            EventGuard guard{ev};
            const auto& u = ev.u;
            switch (ev.dwDebugEventCode) {
            case CREATE_PROCESS_DEBUG_EVENT:
                threads[ev.dwThreadId].handle = u.CreateProcessInfo.hThread;
                module(u.CreateProcessInfo.hFile,addr(u.CreateProcessInfo.lpBaseOfImage),true);
                break;
            case CREATE_THREAD_DEBUG_EVENT:
                threads[ev.dwThreadId].handle = u.CreateThread.hThread;
                if (stepping) pause(u.CreateThread.hThread);
                break;
            case EXIT_THREAD_DEBUG_EVENT: removeThread(ev.dwThreadId); break;
            case LOAD_DLL_DEBUG_EVENT: module(u.LoadDll.hFile,addr(u.LoadDll.lpBaseOfDll),false); break;
            case UNLOAD_DLL_DEBUG_EVENT: unload(addr(u.UnloadDll.lpBaseOfDll)); break;
            case EXCEPTION_DEBUG_EVENT:
                guard.status = exception(ev.dwThreadId,u.Exception);
                if (report.stop == "exception") return;
                break;
            case EXIT_PROCESS_DEBUG_EVENT:
                report.exitCode = u.ExitProcess.dwExitCode;
                if (installed) report.finish("exited");
                else report.fail("initial-breakpoint-missing");
                box.exited = true;
                return;
            }
        }
    }
};
} // namespace

void observe(Sandbox& box, const Request& req, Report& report) {
    try { Debugger(box,report,req).run(); }
    catch (const TraceError& error) {
        report.fail(error.code);
    }
    if (box.exited) WaitForSingleObject(box.process.value,200);
    else box.terminate();
}
} // namespace trace
