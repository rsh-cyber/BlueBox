// SPDX-License-Identifier: GPL-2.0-only
#pragma once
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <unicorn/unicorn.h>
#include <unicorn/x86.h>
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <limits>
#include <map>
#include <memory>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace emu {
using Bytes = std::vector<uint8_t>;
using Text = std::string;
using Wide = std::wstring;
constexpr size_t MaxRequest = 560u << 10, MaxResponse = 256u << 10;
constexpr uint64_t AddressEnd = 0x100000000ULL;
constexpr uint32_t Page = 4096;

struct Failure { const char* code; };
[[noreturn]] inline void fail(const char* code) { throw Failure{code}; }

struct Handle {
    HANDLE value{};
    explicit Handle(HANDLE h = nullptr) noexcept : value(h) {}
    ~Handle() { if (*this) CloseHandle(value); }
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    Handle(Handle&& other) noexcept : value(std::exchange(other.value, nullptr)) {}
    explicit operator bool() const noexcept { return value && value != INVALID_HANDLE_VALUE; }
};

struct Limits { uint32_t maxInstructions{}, maxMemOps{}, timeoutMs{}; };
struct Input {
    Text id, kind, relPath;
    Bytes bytes;
    uint64_t offset{};
    uint32_t length{}, address{};
};
struct Buffer {
    uint32_t size{}, address{};
    Bytes init;
    Text from;
};
struct Arg {
    Text kind, id;
    uint32_t offset{}, rva{}, value{};
};
struct Call {
    uint32_t entryRva{};
    Text convention;
    std::optional<Arg> thisArg;
    std::vector<Arg> args;
};
struct Write { uint32_t rva{}; Bytes bytes; };
struct Readback {
    Text kind, id;
    uint32_t rva{}, offset{}, length{};
};
struct Request {
    Text sampleRoot, targetPe;
    Limits limits;
    bool allowMemoryCrt{};
    std::vector<Input> inputs;
    Buffer output, scratch;
    std::vector<Write> memoryWrites;
    std::vector<Call> calls;
    std::vector<Readback> readbacks;
};
struct CallResult {
    uint32_t entryRva{}, eax{}, edx{}, esp{};
    uint64_t insnCount{}, memOps{};
    const char* stopReason = "cpu-fault";
};
struct ReadbackResult {
    size_t index{};
    Bytes bytes;
};
struct Response {
    bool ok{};
    const char* code = "invalid-request";
    const char* stopReason = "invalid-request";
    Text stopDetail;
    uint64_t insnCount{}, memOps{}, elapsedMs{};
    std::vector<CallResult> calls;
    std::vector<ReadbackResult> readbacks;
};
struct Section {
    uint32_t rva{}, mapped{}, raw{}, rawBytes{}, prot{};
};
struct Import {
    uint32_t iatRva{};
    Text dll, symbol;
};
struct Image {
    uint32_t base{}, size{}, headers{};
    Bytes data;
    std::vector<Section> sections;
    std::vector<uint8_t> permissions;
    std::vector<bool> mappedPages;
    std::vector<Import> imports;
    bool mappedRange(uint32_t rva, uint64_t len) const;
    bool entry(uint32_t rva) const;
};
struct MemRegion {
    uint64_t base{}, end{};
    uint32_t prot{};
    enum Kind { Image, Stack, Input, Output, Scratch, Heap, Sentinel, Stub } kind{};
};

Request parse(std::string_view text);
Text json(const Response& response);
Bytes decodeHex(std::string_view text, size_t max);
Text hex(const Bytes& bytes);
Text sha256(const Bytes& bytes);
bool shaSelfTest();

class PinnedRoot {
    Wide root;
    DWORD rootVolume{};
    std::vector<Handle> pins;
    HANDLE pin(const Wide& absolute, bool file);
public:
    explicit PinnedRoot(const Text& path);
    HANDLE file(const Text& path, bool absoluteAllowed);
    Bytes readPe(const Text& path);
    Bytes slice(const Text& path, uint64_t offset, uint32_t length);
};
Image loadPe(const Bytes& file);
Response run(Request& request, Image& image);
} // namespace emu
