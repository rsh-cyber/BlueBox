// SPDX-License-Identifier: GPL-2.0-only
#include "emu.h"

namespace emu {
namespace {
Wide widen(const Text& value) {
    const auto n=MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,value.data(),static_cast<int>(value.size()),nullptr,0);
    if (!n) fail("invalid-path");
    Wide result(static_cast<size_t>(n),L'\0');
    if (!MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,value.data(),static_cast<int>(value.size()),result.data(),n))
        fail("invalid-path");
    std::replace(result.begin(),result.end(),L'/',L'\\');
    return result;
}
bool equal(const Wide& a,const Wide& b) {
    return CompareStringOrdinal(a.data(),static_cast<int>(a.size()),b.data(),static_cast<int>(b.size()),TRUE)==CSTR_EQUAL;
}
bool absolute(const Wide& p) {
    return p.size()>=3 && ((p[0]>=L'A'&&p[0]<=L'Z')||(p[0]>=L'a'&&p[0]<=L'z')) && p[1]==L':' && p[2]==L'\\';
}
void safeParts(const Wide& path,size_t pos) {
    if(pos>=path.size()) fail("invalid-path");
    while(pos<path.size()) {
        const auto end=path.find(L'\\',pos);
        const auto part=path.substr(pos,end-pos);
        if(part.empty()||part.back()==L'.'||part.back()==L' '||part.size()>255) fail("invalid-path");
        for(wchar_t c:part)
            if(c<32||(c>=127&&c<=159)||Wide(L":<>\"|?*").find(c)!=Wide::npos) fail("invalid-path");
        auto stem=part.substr(0,part.find(L'.'));
        while(!stem.empty()&&stem.back()==L' ') stem.pop_back();
        for(const wchar_t* reserved:{L"CON",L"PRN",L"AUX",L"NUL",L"CONIN$",L"CONOUT$"})
            if(equal(stem,reserved)) fail("invalid-path");
        if(stem.size()==4 && (equal(stem.substr(0,3),L"COM")||equal(stem.substr(0,3),L"LPT")) &&
            Wide(L"123456789\u00b9\u00b2\u00b3").find(stem[3])!=Wide::npos) fail("invalid-path");
        if(end==Wide::npos) break;
        pos=end+1;
        if(pos==path.size()) fail("invalid-path");
    }
}
uint64_t fileSize(HANDLE h) {
    LARGE_INTEGER size{};
    if(!GetFileSizeEx(h,&size)||size.QuadPart<0) fail("input-read-failed");
    return static_cast<uint64_t>(size.QuadPart);
}
Bytes readAt(HANDLE h,uint64_t offset,uint32_t len) {
    const auto size=fileSize(h);
    if(offset>size||len>size-offset) fail("input-range");
    LARGE_INTEGER pos{}; pos.QuadPart=static_cast<LONGLONG>(offset);
    if(!SetFilePointerEx(h,pos,nullptr,FILE_BEGIN)) fail("input-read-failed");
    Bytes bytes(len);
    for(uint32_t read=0;read<len;) {
        DWORD n{};
        if(!ReadFile(h,bytes.data()+read,std::min<uint32_t>(65536,len-read),&n,nullptr)||!n)
            fail("input-read-failed");
        read+=n;
    }
    return bytes;
}
template<class T> T get(const Bytes& b,uint64_t pos) {
    if(pos>b.size()||sizeof(T)>b.size()-pos) fail("invalid-pe");
    T result{}; std::memcpy(&result,b.data()+pos,sizeof(T)); return result;
}
uint64_t aligned(uint64_t size) {return (size+Page-1)&~uint64_t(Page-1);}
bool rawRange(const Image& image,uint32_t rva,uint64_t len) {
    if(uint64_t(rva)+len<=image.headers) return true;
    for(const auto& s:image.sections)
        if(rva>=s.rva&&uint64_t(rva)-s.rva+len<=s.rawBytes) return true;
    return false;
}
bool nonExecDataSection(const Image& image,uint32_t rva,uint64_t len) {
    if(!len||rva<aligned(image.headers)||uint64_t(rva)+len>image.size) return false;
    bool inSection=false;
    for(const auto& s:image.sections) {
        if(rva>=s.rva&&uint64_t(rva)-s.rva+len<=s.rawBytes) {
            if(!(s.prot&UC_PROT_READ)||(s.prot&UC_PROT_EXEC)) return false;
            inSection=true;
            break;
        }
    }
    if(!inSection) return false;
    for(uint64_t p=rva/Page;p<aligned(uint64_t(rva)+len)/Page;++p) {
        const auto perm=image.permissions[static_cast<size_t>(p)];
        if(!image.mappedPages[static_cast<size_t>(p)]||!(perm&UC_PROT_READ)||(perm&UC_PROT_EXEC)) return false;
    }
    return true;
}
Text readName(const Image& image,uint32_t rva) {
    Text s;
    for(uint64_t p=rva;p<AddressEnd&&s.size()<256;++p) {
        if(!nonExecDataSection(image,static_cast<uint32_t>(p),1)) fail("invalid-pe");
        const auto c=image.data[static_cast<size_t>(p)];
        if(!c) {if(s.empty()) fail("invalid-pe"); return s;}
        if(c<32||c>126) fail("invalid-pe");
        s.push_back(static_cast<char>(c));
    }
    fail("invalid-pe");
}
void imports(Image& image,const IMAGE_DATA_DIRECTORY& dir) {
    if(!dir.VirtualAddress&&!dir.Size) return;
    if(!dir.VirtualAddress||(dir.VirtualAddress&3)||dir.Size<20||!nonExecDataSection(image,dir.VirtualAddress,dir.Size)) fail("invalid-pe");
    std::set<uint32_t> slots;
    for(uint64_t pos=dir.VirtualAddress;pos+20<=uint64_t(dir.VirtualAddress)+dir.Size;pos+=20) {
        const auto d=get<IMAGE_IMPORT_DESCRIPTOR>(image.data,pos);
        if(!d.OriginalFirstThunk&&!d.FirstThunk&&!d.Name&&!d.TimeDateStamp&&!d.ForwarderChain) return;
        if(!d.Name||!d.FirstThunk||(d.FirstThunk&3)||(d.OriginalFirstThunk&3)||(!d.OriginalFirstThunk&&d.TimeDateStamp)) fail("invalid-pe");
        auto dll=readName(image,d.Name);
        for(char& c:dll) if(c>='A'&&c<='Z') c=static_cast<char>(c-'A'+'a');
        const uint32_t src=d.OriginalFirstThunk?d.OriginalFirstThunk:d.FirstThunk;
        for(uint64_t index=0;;index+=4) {
            const uint64_t from=uint64_t(src)+index, dest=uint64_t(d.FirstThunk)+index;
            if(from>=AddressEnd||dest>=AddressEnd||!nonExecDataSection(image,static_cast<uint32_t>(from),4)||
                !nonExecDataSection(image,static_cast<uint32_t>(dest),4)) fail("invalid-pe");
            const auto thunk=get<uint32_t>(image.data,from);
            if(!thunk) break;
            if(image.imports.size()>=4096||!slots.insert(static_cast<uint32_t>(dest)).second) fail("invalid-pe");
            Text symbol;
            if(thunk&IMAGE_ORDINAL_FLAG32) symbol="#"+std::to_string(thunk&0xffff);
            else {
                if((thunk&1)||thunk>UINT32_MAX-2||!nonExecDataSection(image,thunk,2)) fail("invalid-pe");
                symbol=readName(image,thunk+2);
            }
            image.imports.push_back({static_cast<uint32_t>(dest),dll,std::move(symbol)});
        }
    }
    fail("invalid-pe");
}
}
PinnedRoot::PinnedRoot(const Text& path):root(widen(path)) {
    if(!absolute(root)||root.size()<=3) fail("invalid-path");
    if(root.back()==L'\\') root.pop_back();
    safeParts(root,3);
    if(GetDriveTypeW(root.substr(0,3).c_str())!=DRIVE_FIXED) fail("invalid-path");
    pin(root,false);
}
HANDLE PinnedRoot::pin(const Wide& path,bool fileLeaf) {
    // Pin sampleRoot directly (never opening host parent directories above sampleRoot,
    // which an AppContainer token rightly cannot access). FileNameInfo returns the
    // volume-relative canonical path, so any reparse/junction above sampleRoot still
    // mismatches prefix.substr(2) and is rejected. For targets inside sampleRoot,
    // walk and pin every subdirectory component strictly below sampleRoot down to leaf.
    size_t end=path.size();
    if(path.size()>root.size()) {
        const auto first=path.find(L'\\',root.size()+1);
        end=first==Wide::npos?path.size():first;
    }
    for(;;) {
        const bool leaf=end==path.size();
        const bool file=leaf&&fileLeaf;
        const Wide prefix=path.substr(0,end);
        const Wide extended=L"\\\\?\\"+prefix;
        Handle h(CreateFileW(extended.c_str(),file?GENERIC_READ:FILE_READ_ATTRIBUTES,
            file?FILE_SHARE_READ:FILE_SHARE_READ|FILE_SHARE_WRITE,nullptr,OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT|FILE_FLAG_BACKUP_SEMANTICS,nullptr));
        BY_HANDLE_FILE_INFORMATION info{};
        if(!h||!GetFileInformationByHandle(h.value,&info)) fail("path-open-failed");
        if((info.dwFileAttributes&FILE_ATTRIBUTE_REPARSE_POINT)||
            ((info.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY)!=0)==file||
            (file&&info.nNumberOfLinks!=1)) fail("unsafe-path");
        if(pins.empty()) rootVolume=info.dwVolumeSerialNumber;
        else if(info.dwVolumeSerialNumber!=rootVolume) fail("unsafe-path");
        // FileNameInfo is volume-relative and does not require a lowbox token
        // to query the host mount manager.
        alignas(DWORD) std::array<wchar_t,32770> name{};
        if(!GetFileInformationByHandleEx(h.value,FileNameInfo,name.data(),static_cast<DWORD>(sizeof(name))))
            fail("path-name-failed");
        const auto* infoName=reinterpret_cast<const FILE_NAME_INFO*>(name.data());
        const auto bytes=infoName->FileNameLength;
        if(bytes%sizeof(wchar_t)||bytes>sizeof(name)-offsetof(FILE_NAME_INFO,FileName)) fail("unsafe-path");
        const Wide canonical(infoName->FileName,bytes/sizeof(wchar_t));
        if(!equal(canonical,prefix.substr(2))) fail("path-name-mismatch");
        const HANDLE result=h.value;
        pins.push_back(std::move(h));
        if(leaf) return result;
        const auto next=path.find(L'\\',end+1);
        end=next==Wide::npos?path.size():next;
    }
}
HANDLE PinnedRoot::file(const Text& path,bool absoluteAllowed) {
    Wide candidate=widen(path);
    if(absolute(candidate)) {
        if(!absoluteAllowed||candidate.size()<=root.size()||candidate[root.size()]!=L'\\'||
            !equal(candidate.substr(0,root.size()),root)) fail("invalid-path");
        safeParts(candidate,3);
    } else {
        safeParts(candidate,0);
        candidate=root+L"\\"+candidate;
    }
    return pin(candidate,true);
}
Bytes PinnedRoot::readPe(const Text& path) {
    const auto h=file(path,true);
    const auto size=fileSize(h);
    if(!size||size>(64u<<20)) fail("invalid-pe");
    return readAt(h,0,static_cast<uint32_t>(size));
}
Bytes PinnedRoot::slice(const Text& path,uint64_t offset,uint32_t length) {
    return readAt(file(path,false),offset,length);
}
bool Image::mappedRange(uint32_t rva,uint64_t len) const {
    uint64_t p=rva;
    const uint64_t end=p+std::max<uint64_t>(1,len);
    if(end>size) return false;
    while(p<end) {
        if(p<headers) {p=headers;continue;}
        bool found=false;
        for(const auto& s:sections)
            if(p>=s.rva&&p<uint64_t(s.rva)+s.mapped) {p=uint64_t(s.rva)+s.mapped;found=true;break;}
        if(!found) return false;
    }
    return true;
}
bool Image::entry(uint32_t rva) const {
    for(const auto& s:sections)
        if((s.prot&UC_PROT_EXEC)&&rva>=s.rva&&rva-s.rva<s.rawBytes) return true;
    return false;
}
Image loadPe(const Bytes& file) {
    const auto dos=get<IMAGE_DOS_HEADER>(file,0);
    if(dos.e_magic!=IMAGE_DOS_SIGNATURE||dos.e_lfanew<static_cast<LONG>(sizeof(dos))) fail("invalid-pe");
    const uint64_t nt=static_cast<uint32_t>(dos.e_lfanew);
    if(get<uint32_t>(file,nt)!=IMAGE_NT_SIGNATURE) fail("invalid-pe");
    const auto coff=get<IMAGE_FILE_HEADER>(file,nt+4);
    const uint64_t opt=nt+4+sizeof(coff);
    if(coff.Machine!=IMAGE_FILE_MACHINE_I386||!coff.NumberOfSections||coff.NumberOfSections>96||
        coff.SizeOfOptionalHeader<sizeof(IMAGE_OPTIONAL_HEADER32)||coff.SizeOfOptionalHeader>4096) fail("invalid-pe");
    const auto h=get<IMAGE_OPTIONAL_HEADER32>(file,opt);
    const uint64_t sec=opt+coff.SizeOfOptionalHeader, end=sec+uint64_t(coff.NumberOfSections)*sizeof(IMAGE_SECTION_HEADER);
    const auto size=aligned(h.SizeOfImage);
    if(h.Magic!=IMAGE_NT_OPTIONAL_HDR32_MAGIC||h.ImageBase<0x10000||h.ImageBase%Page||!size||size>(64u<<20)||
        uint64_t(h.ImageBase)+size>AddressEnd||h.SizeOfHeaders<end||h.SizeOfHeaders>file.size()||
        h.SizeOfHeaders>h.SizeOfImage||h.NumberOfRvaAndSizes>IMAGE_NUMBEROF_DIRECTORY_ENTRIES) fail("invalid-pe");
    Image image;
    image.base=h.ImageBase; image.size=static_cast<uint32_t>(size); image.headers=h.SizeOfHeaders;
    image.data.resize(image.size);
    image.permissions.resize(image.size/Page);
    image.mappedPages.resize(image.size/Page);
    auto mark=[&](uint32_t offset,uint32_t length,uint32_t prot) {
        for(uint64_t p=offset/Page;p<aligned(uint64_t(offset)+length)/Page;++p) {
            auto& permissions=image.permissions[static_cast<size_t>(p)];
            permissions=static_cast<uint8_t>(permissions|prot);
            if((permissions&UC_PROT_WRITE)&&(permissions&UC_PROT_EXEC)) fail("rwx-section-unsupported");
            image.mappedPages[static_cast<size_t>(p)]=true;
        }
    };
    std::memcpy(image.data.data(),file.data(),image.headers);
    mark(0,image.headers,UC_PROT_READ);
    for(uint16_t i=0;i<coff.NumberOfSections;++i) {
        const auto s=get<IMAGE_SECTION_HEADER>(file,sec+uint64_t(i)*sizeof(IMAGE_SECTION_HEADER));
        const auto length=s.Misc.VirtualSize;
        if(uint64_t(s.PointerToRawData)+s.SizeOfRawData>file.size()||
            uint64_t(s.VirtualAddress)+length>h.SizeOfImage) fail("invalid-pe");
        if(!length) continue;
        if(s.VirtualAddress<aligned(image.headers)) fail("invalid-pe");
        for(const auto& prior:image.sections)
            if(uint64_t(s.VirtualAddress)<uint64_t(prior.rva)+prior.mapped&&prior.rva<uint64_t(s.VirtualAddress)+length)
                fail("invalid-pe");
        uint32_t prot=0;
        if(s.Characteristics&IMAGE_SCN_MEM_READ) prot|=UC_PROT_READ;
        if(s.Characteristics&IMAGE_SCN_MEM_WRITE) prot|=UC_PROT_WRITE;
        if(s.Characteristics&IMAGE_SCN_MEM_EXECUTE) prot|=UC_PROT_EXEC;
        const auto raw=std::min(length,s.SizeOfRawData);
        if(raw) std::memcpy(image.data.data()+s.VirtualAddress,file.data()+s.PointerToRawData,raw);
        image.sections.push_back({s.VirtualAddress,length,s.PointerToRawData,raw,prot});
        mark(s.VirtualAddress,length,prot);
    }
    if(h.NumberOfRvaAndSizes>IMAGE_DIRECTORY_ENTRY_IMPORT) imports(image,h.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT]);
    return image;
}
} // namespace emu
