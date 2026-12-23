// SPDX-License-Identifier: GPL-2.0-only
#include <windows.h>
#include <stdint.h>

#define EXPORT extern "C" __declspec(dllexport)
struct CipherEngine {
    uint32_t bias;
    __declspec(dllexport) __declspec(noinline) uint32_t InitSbox(uint32_t seed);
    __declspec(dllexport) __declspec(noinline) uint32_t Decode(uint8_t* data,uint32_t length);
};
EXPORT CipherEngine g_engine={3};
EXPORT uint8_t g_sbox[256]={1};
EXPORT uint32_t g_bss[64]={};
uint32_t CipherEngine::InitSbox(uint32_t seed) {
    for(uint32_t i=0;i<256;++i) g_sbox[i]=static_cast<uint8_t>(i+seed+bias);
    return 256;
}
uint32_t CipherEngine::Decode(uint8_t* data,uint32_t length) {
    for(uint32_t i=0;i<length;++i) data[i]^=g_sbox[(i+bias)&255];
    return length;
}
EXPORT uint32_t __cdecl AddCdecl(uint32_t a,uint32_t b) {return a+b;}
EXPORT uint32_t __stdcall AddStdcall(uint32_t a,uint32_t b) {return a+b;}
EXPORT uint32_t __cdecl StackCookie(uint32_t v) {
    volatile char buf[32];
    buf[0]=static_cast<char>(v);buf[31]=static_cast<char>(v+1);
    return static_cast<uint8_t>(buf[0])+static_cast<uint8_t>(buf[31]);
}
EXPORT void __cdecl MixedMath(uint32_t* output) {
    const uint64_t a=0x0000000400000003ULL,b=0x0000000800000007ULL;
    int result=0;const int n=17;
    __asm {
        movq mm0,a
        movq mm1,b
        paddd mm0,mm1
        pxor mm0,mm1
        mov eax,output
        movq [eax],mm0
        emms
        finit
        fild n
        fild n
        faddp st(1),st(0)
        fistp result
    }
    output[2]=static_cast<uint32_t>(result);
}
EXPORT __declspec(naked) void RepBomb(uint8_t*,const uint8_t*) {
    __asm {
        push edi
        push esi
        mov edi,[esp+12]
        mov esi,[esp+16]
        mov ecx,10000000h
        rep movsb
        pop esi
        pop edi
        ret
    }
}
EXPORT DWORD Tick() {return GetTickCount();}
EXPORT void WriteByte(uint8_t* p) {*p=0x5a;}
EXPORT __declspec(naked) void Guard() {
    __asm { sub esp,10000h }
    __asm { mov [esp],eax }
    __asm { ret }
}
EXPORT void Int2e() {__asm { int 2eh }}
EXPORT void Invalid() {__asm { _emit 0fh } __asm { _emit 0bh }}
EXPORT void Cli() {__asm { cli }}
EXPORT void Hlt() {__asm { hlt }}
EXPORT void PortIn() {__asm { in al,dx }}
EXPORT void PortOut() {__asm { out dx,al }}
EXPORT void Sysenter() {__asm { _emit 0fh } __asm { _emit 34h }}
EXPORT void Syscall() {__asm { _emit 0fh } __asm { _emit 05h }}
EXPORT void Determinism(uint32_t* output) {
    __asm {
        mov esi,output
        xor eax,eax
        cpuid
        mov [esi],eax
        mov [esi+4],ebx
        mov [esi+8],ecx
        mov [esi+12],edx
        rdtsc
        mov [esi+16],eax
        mov [esi+20],edx
        _emit 0fh
        _emit 01h
        _emit 0f9h
        mov [esi+24],eax
        mov [esi+28],edx
        mov [esi+32],ecx
    }
}
EXPORT __declspec(naked) void Spin() {__asm {again: jmp again}}
EXPORT uint32_t BssRead() {return g_bss[0];}
#pragma code_seg(push,".itext")
EXPORT __declspec(noinline) uint32_t OtherSection() {return 123;}
#pragma code_seg(pop)
