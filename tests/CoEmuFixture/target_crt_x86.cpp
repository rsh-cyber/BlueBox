// SPDX-License-Identifier: GPL-2.0-only
#include <cstdlib>
#include <cstring>
#include <stdint.h>
#define EXPORT extern "C" __declspec(dllexport)
// Volatile function pointers force real imports even under /O2.
static void* (__cdecl *volatile copyBytes)(void*,const void*,size_t)=std::memcpy;
static void* (__cdecl *volatile moveBytes)(void*,const void*,size_t)=std::memmove;
static void* (__cdecl *volatile setBytes)(void*,int,size_t)=std::memset;
static int (__cdecl *volatile compareBytes)(const void*,const void*,size_t)=std::memcmp;
EXPORT uint32_t MemorySequence(uint8_t* output,const uint8_t* input) {
    auto p=static_cast<uint8_t*>(std::malloc(16));
    auto zero=static_cast<uint8_t*>(std::calloc(4,4));
    if(!p||!zero) return 0;
    copyBytes(p,input,8);
    moveBytes(p+2,p,6);
    setBytes(p+8,0x5a,8);
    const auto result=compareBytes(p+2,input,6)==0&&zero[0]==0;
    copyBytes(output,p,16);
    std::free(zero);
    std::free(p);
    return result?1u:0u;
}
EXPORT void CopyTo(void* dst,const void* src) {copyBytes(dst,src,4);}
EXPORT void SetTo(void* dst) {setBytes(dst,0x41,4);}
EXPORT void DoubleFree() {
    auto p=std::malloc(8);
    std::free(p);
    std::free(p);
}
EXPORT void InteriorFree() {
    auto p=static_cast<uint8_t*>(std::malloc(8));
    if(p) std::free(p+1);
}
