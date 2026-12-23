// SPDX-License-Identifier: GPL-2.0-only
#include "emu.h"

namespace emu {
namespace {
constexpr uint32_t StackSize=64u<<10, HeapSize=4u<<20, StubSize=64u<<10;
class Engine {
    Request& request;
    Image& image;
    Response response;
    uc_engine* uc{};
    std::vector<MemRegion> regions;
    std::vector<std::pair<uint64_t,uint64_t>> occupied;
    std::map<uint32_t,bool> allocations;
    uint32_t stack{}, heap{}, used{}, sentinel{}, stub{};
    uint64_t started=GetTickCount64();
    const char* stop{};
    bool softwareInterrupt{};
    void checked(uc_err error) { if(error!=UC_ERR_OK) fail("cpu-fault"); }
    void halt(const char* code) noexcept {
        if(!stop) stop=code;
        if(uc) uc_emu_stop(uc);
    }
    void requireTime() {
        if(GetTickCount64()-started>=request.limits.timeoutMs) fail("timeout");
    }
    void chargeMem() {
        if(response.memOps>=request.limits.maxMemOps) fail("mem-op-limit");
        ++response.memOps;
        requireTime();
    }
    void validate(uint64_t address,uint64_t length,uint32_t permission) const {
        const char* missing=permission==UC_PROT_WRITE?"unmapped-write":permission==UC_PROT_EXEC?"unmapped-fetch":"unmapped-read";
        if(address>=AddressEnd||length>AddressEnd-address) fail(missing);
        const auto end=address+length;
        while(address<end) {
            const auto i=std::find_if(regions.begin(),regions.end(),[&](const MemRegion& r){return r.base<=address&&address<r.end;});
            if(i==regions.end()) fail(missing);
            if(permission==UC_PROT_WRITE) {
                if((i->prot&(UC_PROT_READ|UC_PROT_WRITE))!=(UC_PROT_READ|UC_PROT_WRITE)||(i->prot&UC_PROT_EXEC))
                    fail("wx-violation");
            } else if(!(i->prot&permission)) fail(permission==UC_PROT_EXEC?"wx-violation":missing);
            address=std::min(end,i->end);
        }
    }
    void guestRead(uint64_t addr,size_t n,void* dst) {
        validate(addr,n,UC_PROT_READ);
        if(n) { chargeMem(); checked(uc_mem_read(uc,addr,dst,n)); }
    }
    void guestWrite(uint64_t addr,size_t n,const void* src) {
        validate(addr,n,UC_PROT_WRITE);
        if(n) { chargeMem(); checked(uc_mem_write(uc,addr,src,n)); }
    }
    uint32_t reg(int id) {uint32_t v{}; checked(uc_reg_read(uc,id,&v)); return v;}
    void reg(int id,uint32_t v) {checked(uc_reg_write(uc,id,&v));}
    uint32_t allocate(uint32_t size) {
        const uint64_t bound=0x7fff0000, low=0x00100000;
        const auto space=(uint64_t(size)+Page-1)&~uint64_t(Page-1);
        auto fits=[&](uint64_t p) {
            return p>=low+Page&&p+space+Page<=bound&&
                std::none_of(occupied.begin(),occupied.end(),[&](const auto& r){return p-Page<r.second&&r.first<p+space+Page;});
        };
        uint64_t p=0x60000000;
        while(p>=low+Page&&!fits(p)) p-=Page;
        if(!fits(p)) {
            p=0x60000000+Page;
            while(p+space+Page<=bound&&!fits(p)) p+=Page;
            if(!fits(p)) fail("image-base-conflict");
        }
        occupied.emplace_back(p-Page,p+space+Page);
        return static_cast<uint32_t>(p);
    }
    void map(uint32_t base,uint32_t logical,uint32_t size,uint32_t prot,MemRegion::Kind kind,const uint8_t* bytes,size_t n) {
        if(!size||logical>size||n>size) fail("invalid-request");
        // Loading is the sole initialization path outside guestWrite. No executable page is writable.
        checked(uc_mem_map(uc,base,size,UC_PROT_READ|UC_PROT_WRITE));
        if(n) checked(uc_mem_write(uc,base,bytes,n));
        checked(uc_mem_protect(uc,base,size,prot));
        regions.push_back({base,uint64_t(base)+logical,prot,kind});
    }
    uint32_t area(uint32_t n,uint32_t prot,MemRegion::Kind kind,const Bytes& bytes={},uint32_t minSize=0) {
        const uint32_t physical=(std::max(n,minSize)+Page-1)&~(Page-1);
        if(!physical) return 0;
        const auto base=allocate(physical);
        map(base,n,physical,prot,kind,bytes.data(),bytes.size());
        return base;
    }
    Input& input(const Text& id) {
        for(auto& in:request.inputs) if(in.id==id) return in;
        fail("invalid-request");
    }
    uint32_t imageAddress(uint32_t rva,uint64_t size) {
        if(!image.mappedRange(rva,size)) fail("invalid-request");
        return image.base+rva;
    }
    uint32_t pointer(uint32_t base,uint32_t size,uint32_t offset) {
        if(offset>=size) fail("invalid-request");
        return base+offset;
    }
    uint32_t argument(const Arg& a) {
        if(a.kind=="const") return a.value;
        if(a.kind=="image-rva") return imageAddress(a.rva,1);
        if(a.kind=="input-ptr"||a.kind=="input-len") {
            const auto& in=input(a.id);
            const auto length=static_cast<uint32_t>(in.bytes.size());
            return a.kind=="input-len"?length:pointer(in.address,length,a.offset);
        }
        const Buffer& b=a.kind.find("output")==0?request.output:request.scratch;
        return a.kind.find("-len")!=Text::npos?b.size:pointer(b.address,b.size,a.offset);
    }
    uint32_t readAddress(const Readback& rb) {
        if(rb.kind=="image-rva") {
            if(rb.offset>UINT32_MAX-rb.rva) fail("invalid-request");
            return imageAddress(rb.rva+rb.offset,rb.length);
        }
        uint32_t base{},size{};
        if(rb.kind=="input") {
            const auto& in=input(rb.id);base=in.address;size=static_cast<uint32_t>(in.bytes.size());
        } else {
            const auto& b=rb.kind=="output"?request.output:request.scratch;base=b.address;size=b.size;
        }
        if(rb.offset>size||rb.length>size-rb.offset) fail("invalid-request");
        return base+rb.offset;
    }
    uint32_t mallocGuest(uint64_t length) {
        length=(std::max<uint64_t>(1,length)+15)&~uint64_t(15);
        if(length>HeapSize-used||allocations.size()>=256) return 0;
        const auto p=heap+used; used+=static_cast<uint32_t>(length);
        allocations.emplace(p,true);
        return p;
    }
    static Text sanitizeDetail(const Text& raw) {
        Text out;
        out.reserve(std::min<size_t>(raw.size(),256));
        for(unsigned char c:raw) {
            if(out.size()>=256) break;
            if(c>=32&&c<=126&&c!='\\'&&c!='/'&&c!=':') out.push_back(static_cast<char>(c));
        }
        return out;
    }
    void denyImport(const Import& imp) {
        if(response.stopDetail.empty()) response.stopDetail=sanitizeDetail(imp.dll+"!"+imp.symbol);
        fail("import-hit");
    }
    void crt(const Import& imp) {
        if(!request.allowMemoryCrt) denyImport(imp);
        static const std::set<Text> dlls={"msvcrt.dll","ucrtbase.dll","vcruntime140.dll","vcruntime140_1.dll",
            "msvcr120.dll","api-ms-win-crt-heap-l1-1-0.dll","api-ms-win-crt-string-l1-1-0.dll",
            "api-ms-win-crt-runtime-l1-1-0.dll"};
        if(!dlls.count(imp.dll)) denyImport(imp);
        const auto& symbol=imp.symbol;
        if(symbol!="malloc"&&symbol!="calloc"&&symbol!="free"&&symbol!="memcpy"&&symbol!="memmove"&&
            symbol!="memset"&&symbol!="memcmp") denyImport(imp);
        uint32_t a[3]{};
        const size_t argc=(symbol=="malloc"||symbol=="free")?1:symbol=="calloc"?2:3;
        guestRead(uint64_t(reg(UC_X86_REG_ESP))+4,argc*4,a);
        uint32_t result=0;
        if(symbol=="malloc") result=mallocGuest(a[0]);
        else if(symbol=="calloc") {
            const uint64_t size=uint64_t(a[0])*a[1];
            if(size<=UINT32_MAX) {
                result=mallocGuest(size);
                if(result) {
                    std::array<uint8_t,16384> zeros{};
                    for(uint64_t done=0;done<size;) {
                        const size_t n=static_cast<size_t>(std::min<uint64_t>(zeros.size(),size-done));
                        guestWrite(uint64_t(result)+done,n,zeros.data());
                        done+=n;
                    }
                }
            }
        } else if(symbol=="free") {
            if(a[0]) {
                auto it=allocations.find(a[0]);
                if(it==allocations.end()||!it->second) fail("heap-invalid-free");
                it->second=false;
            }
        } else {
            const uint64_t dst=a[0],src=a[1],len=a[2];
            validate(dst,len,symbol=="memcmp"?UC_PROT_READ:UC_PROT_WRITE);
            if(symbol!="memset") validate(src,len,UC_PROT_READ);
            std::array<uint8_t,16384> buffer{}, other{};
            if(symbol=="memset") buffer.fill(static_cast<uint8_t>(a[1]));
            const bool reverse=symbol!="memset"&&symbol!="memcmp"&&dst>src&&dst<src+len;
            for(uint64_t done=0;done<len;) {
                const auto n=static_cast<size_t>(std::min<uint64_t>(buffer.size(),len-done));
                const auto offset=reverse?len-done-n:done;
                if(symbol!="memset") guestRead(src+offset,n,buffer.data());
                if(symbol=="memcmp") {
                    guestRead(dst+offset,n,other.data());
                    const int diff=std::memcmp(other.data(),buffer.data(),n);
                    if(diff) {result=static_cast<uint32_t>(diff);break;}
                } else {
                    guestWrite(dst+offset,n,buffer.data());
                }
                done+=n;
            }
            if(symbol!="memcmp") result=a[0];
        }
        reg(UC_X86_REG_EAX,result);
    }
    void onCode(uint64_t address,uint32_t size) {
        requireTime();
        if(response.insnCount>=request.limits.maxInstructions) fail("insn-limit");
        ++response.insnCount;
        validate(address,1,UC_PROT_EXEC);
        if(!size||size>15) fail("cpu-fault");
        validate(address,size,UC_PROT_EXEC);
        if(address>=stub&&address<uint64_t(stub)+StubSize) {
            const auto offset=address-stub;
            if(offset%16||offset/16>=image.imports.size()) fail("import-hit");
            crt(image.imports[static_cast<size_t>(offset/16)]);
            return;
        }
        if(address>=sentinel&&address<uint64_t(sentinel)+Page) {
            if(address!=sentinel) fail("cpu-fault");
            return;
        }
        // Decode only enough for a conservative deny table; Unicorn performs actual decoding.
        std::array<uint8_t,15> op{};
        checked(uc_mem_read(uc,address,op.data(),size));
        size_t p=0;
        while(p<size&&(op[p]==0x26||op[p]==0x2e||op[p]==0x36||op[p]==0x3e||op[p]==0x64||
            op[p]==0x65||op[p]==0x66||op[p]==0x67||op[p]==0xf0||op[p]==0xf2||op[p]==0xf3)) ++p;
        if(p==size) fail("cpu-fault");
        const auto first=op[p++];
        softwareInterrupt=first==0xcc||first==0xcd||first==0xce||first==0xf1;
        if(first==0xfa||first==0xfb||first==0xf4||(first>=0x6c&&first<=0x6f)) fail("privileged-insn");
        if(first==0x0f&&p<size) {
            const auto second=op[p++];
            if(second==0x00||(second>=0x20&&second<=0x23)||second==0x30||second==0x32||second==0x33||
                second==0x06||second==0x08||second==0x09||second==0xaa||
                (second==0x01&&p<size&&((op[p]&0x38)!=0x28&&(op[p]&0xc0)!=0xc0))||
                (second==0x01&&p<size&&((op[p]&0x38)==0x10||(op[p]&0x38)==0x18||(op[p]&0x38)==0x20||(op[p]&0x38)==0x30))||
                (second==0xc7&&p<size&&((op[p]&0x38)==0x30||(op[p]&0x38)==0x38)))
                fail("privileged-insn");
        }
    }
    template<class F> static void guarded(void* data,F action) noexcept {
        auto& e=*static_cast<Engine*>(data);
        if(e.stop) return;
        try { action(e); } catch(const Failure& f) {e.halt(f.code);} catch(...) {e.halt("cpu-fault");}
    }
    static void codeHook(uc_engine*,uint64_t addr,uint32_t n,void* data) noexcept {
        guarded(data,[&](Engine& e){e.onCode(addr,n);});
    }
    static void memHook(uc_engine*,uc_mem_type type,uint64_t addr,int n,int64_t,void* data) noexcept {
        guarded(data,[&](Engine& e){
            e.chargeMem();
            if(n<=0) fail("cpu-fault");
            e.validate(addr,static_cast<uint64_t>(n),type==UC_MEM_WRITE?UC_PROT_WRITE:UC_PROT_READ);
        });
    }
    static bool invalidMem(uc_engine*,uc_mem_type type,uint64_t,int,int64_t,void* data) noexcept {
        guarded(data,[&](Engine& e){
            const char* why="unmapped-fetch";
            if(type==UC_MEM_WRITE_PROT||type==UC_MEM_FETCH_PROT) why="wx-violation";
            else if(type==UC_MEM_WRITE_UNMAPPED) why="unmapped-write";
            else if(type==UC_MEM_READ_UNMAPPED||type==UC_MEM_READ_PROT) why="unmapped-read";
            e.halt(why);
        });
        return false;
    }
    static bool invalidInsn(uc_engine*,void* data) noexcept {
        guarded(data,[](Engine& e){e.halt("cpu-fault");});return false;
    }
    static void interrupt(uc_engine*,uint32_t,void* data) noexcept {
        guarded(data,[](Engine& e){e.halt(e.softwareInterrupt?"int-denied":"cpu-fault");});
    }
    static uint32_t inInsn(uc_engine*,uint32_t,int,void* data) noexcept {
        guarded(data,[](Engine& e){e.halt("privileged-insn");});return 0;
    }
    static void outInsn(uc_engine*,uint32_t,int,uint32_t,void* data) noexcept {
        guarded(data,[](Engine& e){e.halt("privileged-insn");});
    }
    static void syscall(uc_engine*,void* data) noexcept {
        guarded(data,[](Engine& e){e.halt("syscall-denied");});
    }
    static int cpuid(uc_engine*,void* data) noexcept {
        guarded(data,[](Engine& e){
            uint32_t a=0,b=0,c=0,d=0;
            switch(e.reg(UC_X86_REG_EAX)) {
            case 0:a=1;b=0x756e6547;d=0x49656e69;c=0x6c65746e;break;
            case 1:a=0x00000663;d=(1u<<0)|(1u<<4)|(1u<<8)|(1u<<15)|(1u<<23)|(1u<<24)|(1u<<25)|(1u<<26);break;
            case 0x80000000:a=0x80000000;break;
            default:break;
            }
            e.reg(UC_X86_REG_EAX,a);e.reg(UC_X86_REG_EBX,b);e.reg(UC_X86_REG_ECX,c);e.reg(UC_X86_REG_EDX,d);
        });return 1;
    }
    static void timestamp(Engine& e,bool aux) {
        const uint64_t value=e.response.insnCount*4;
        e.reg(UC_X86_REG_EAX,static_cast<uint32_t>(value));
        e.reg(UC_X86_REG_EDX,static_cast<uint32_t>(value>>32));
        if(aux) e.reg(UC_X86_REG_ECX,0);
    }
    static int rdtsc(uc_engine*,void* data) noexcept {
        guarded(data,[](Engine& e){timestamp(e,false);});return 1;
    }
    static int rdtscp(uc_engine*,void* data) noexcept {
        guarded(data,[](Engine& e){timestamp(e,true);});return 1;
    }
    template<class F> void hook(int type,F callback,int insn=0) {
        uc_hook h{};
        if(type==UC_HOOK_INSN) checked(uc_hook_add(uc,&h,type,reinterpret_cast<void*>(callback),this,1,0,insn));
        else checked(uc_hook_add(uc,&h,type,reinterpret_cast<void*>(callback),this,1,0));
    }
    void initialize() {
        checked(uc_open(UC_ARCH_X86,UC_MODE_32,&uc));
        checked(uc_ctl_set_tcg_buffer_size(uc,16u<<20));
        hook(UC_HOOK_CODE,codeHook);
        hook(UC_HOOK_MEM_READ|UC_HOOK_MEM_WRITE,memHook);
        hook(UC_HOOK_MEM_INVALID,invalidMem);
        hook(UC_HOOK_INSN_INVALID,invalidInsn);
        hook(UC_HOOK_INTR,interrupt);
        hook(UC_HOOK_INSN,inInsn,UC_X86_INS_IN);
        hook(UC_HOOK_INSN,outInsn,UC_X86_INS_OUT);
        hook(UC_HOOK_INSN,syscall,UC_X86_INS_SYSCALL);
        hook(UC_HOOK_INSN,syscall,UC_X86_INS_SYSENTER);
        hook(UC_HOOK_INSN,cpuid,UC_X86_INS_CPUID);
        hook(UC_HOOK_INSN,rdtsc,UC_X86_INS_RDTSC);
        hook(UC_HOOK_INSN,rdtscp,UC_X86_INS_RDTSCP);
        occupied.emplace_back(image.base,uint64_t(image.base)+image.size);
        stack=area(StackSize,UC_PROT_READ|UC_PROT_WRITE,MemRegion::Stack);
        for(auto& in:request.inputs)
            in.address=area(static_cast<uint32_t>(in.bytes.size()),UC_PROT_READ,MemRegion::Input,in.bytes);
        request.output.address=area(request.output.size,UC_PROT_READ|UC_PROT_WRITE,MemRegion::Output,request.output.init);
        request.scratch.address=area(request.scratch.size,UC_PROT_READ|UC_PROT_WRITE,MemRegion::Scratch,request.scratch.init,Page);
        if(request.allowMemoryCrt) heap=area(HeapSize,UC_PROT_READ|UC_PROT_WRITE,MemRegion::Heap);
        Bytes end(Page,0xcc); end[0]=0xc3;
        sentinel=area(Page,UC_PROT_READ|UC_PROT_EXEC,MemRegion::Sentinel,end);
        Bytes slots(StubSize,0xcc);
        for(size_t i=0;i<image.imports.size();++i) slots[i*16]=0xc3;
        stub=area(StubSize,UC_PROT_READ|UC_PROT_EXEC,MemRegion::Stub,slots);
        const uint64_t headerLimit=(uint64_t(image.headers)+Page-1)&~uint64_t(Page-1);
        for(size_t i=0;i<image.imports.size();++i) {
            const uint32_t rva=image.imports[i].iatRva;
            const size_t page=rva/Page;
            if((rva&3)||rva<headerLimit||uint64_t(rva)+4>image.size||page>=image.permissions.size()||
                !image.mappedPages[page]||!(image.permissions[page]&UC_PROT_READ)||(image.permissions[page]&UC_PROT_EXEC))
                fail("invalid-pe");
            const auto ptr=stub+static_cast<uint32_t>(16*i);
            std::memcpy(image.data.data()+rva,&ptr,4);
        }
        for(size_t p=0;p<image.mappedPages.size();) {
            if(!image.mappedPages[p]) {++p;continue;}
            size_t endPage=p+1;
            while(endPage<image.mappedPages.size()&&image.mappedPages[endPage]&&image.permissions[endPage]==image.permissions[p]) ++endPage;
            const auto offset=static_cast<uint32_t>(p*Page), size=static_cast<uint32_t>((endPage-p)*Page);
            map(image.base+offset,size,size,image.permissions[p],MemRegion::Image,image.data.data()+offset,size);
            p=endPage;
        }
    }
    CallResult call(const Call& c) {
        CallResult result;result.entryRva=c.entryRva;
        try {
            for(int id:{UC_X86_REG_EAX,UC_X86_REG_EBX,UC_X86_REG_ECX,UC_X86_REG_EDX,UC_X86_REG_ESI,UC_X86_REG_EDI,UC_X86_REG_EBP})
                reg(id,0);
            reg(UC_X86_REG_EFLAGS,0x202);
            uint32_t esp=stack+StackSize;
            auto push=[&](uint32_t n){esp-=4;guestWrite(esp,4,&n);};
            for(auto it=c.args.rbegin();it!=c.args.rend();++it) push(argument(*it));
            push(sentinel);
            reg(UC_X86_REG_ESP,esp);
            if(c.thisArg) reg(UC_X86_REG_ECX,argument(*c.thisArg));
            softwareInterrupt=false;
            requireTime();
            const auto elapsed=GetTickCount64()-started;
            if(elapsed>=request.limits.timeoutMs) fail("timeout");
            const auto error=uc_emu_start(uc,image.base+c.entryRva,sentinel,(request.limits.timeoutMs-elapsed)*1000,0);
            if(!stop) {
                size_t timedOut=0;
                checked(uc_query(uc,UC_QUERY_TIMEOUT,&timedOut));
                if(timedOut) stop="timeout";
                else if(error!=UC_ERR_OK) stop="cpu-fault";
                else {
                    const uint32_t expected=esp+4+(c.convention=="cdecl"?0:static_cast<uint32_t>(4*c.args.size()));
                    if(reg(UC_X86_REG_EIP)!=sentinel||reg(UC_X86_REG_ESP)!=expected) stop="stack-imbalance";
                }
            }
            result.eax=reg(UC_X86_REG_EAX);result.edx=reg(UC_X86_REG_EDX);result.esp=reg(UC_X86_REG_ESP);
        } catch(const Failure& f) {if(!stop) stop=f.code;}
        result.stopReason=stop?stop:"returned";
        result.insnCount=response.insnCount;result.memOps=response.memOps;
        return result;
    }
public:
    Engine(Request& r,Image& i):request(r),image(i){}
    ~Engine() {if(uc) uc_close(uc);}
    Response execute() {
        try {
            initialize();
            for(const auto& c:request.calls) {
                if(!image.entry(c.entryRva)) fail("invalid-entry");
                if(c.thisArg) argument(*c.thisArg);
                for(const auto& a:c.args) argument(a);
            }
            for(const auto& w:request.memoryWrites) validate(imageAddress(w.rva,w.bytes.size()),w.bytes.size(),UC_PROT_WRITE);
            for(const auto& r:request.readbacks) validate(readAddress(r),r.length,UC_PROT_READ);
            for(const auto& w:request.memoryWrites) guestWrite(imageAddress(w.rva,w.bytes.size()),w.bytes.size(),w.bytes.data());
            for(const auto& c:request.calls) {
                response.calls.push_back(call(c));
                if(stop) fail(stop);
            }
            for(size_t i=0;i<request.readbacks.size();++i) {
                const auto& r=request.readbacks[i];
                Bytes bytes(r.length);guestRead(readAddress(r),bytes.size(),bytes.data());
                response.readbacks.push_back({i,std::move(bytes)});
            }
            response.ok=true;response.code="ok";response.stopReason="returned";
        } catch(const Failure& f) {
            response.ok=false;response.code=response.stopReason=f.code;response.readbacks.clear();
        } catch(...) {
            response.ok=false;response.code=response.stopReason="cpu-fault";response.readbacks.clear();
        }
        response.elapsedMs=GetTickCount64()-started;
        return std::move(response);
    }
};
}
Response run(Request& request,Image& image) {return Engine(request,image).execute();}
} // namespace emu
