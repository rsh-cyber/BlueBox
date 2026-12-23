// SPDX-License-Identifier: GPL-2.0-only
#include "emu.h"

namespace {
using namespace emu;
Text readLine() {
    Text line;
    std::array<char,8192> buffer{};
    for (;;) {
        DWORD got{};
        if (!ReadFile(GetStdHandle(STD_INPUT_HANDLE), buffer.data(), static_cast<DWORD>(buffer.size()), &got, nullptr) || !got)
            fail("invalid-request");
        auto end = std::find(buffer.begin(), buffer.begin() + got, '\n');
        size_t count = static_cast<size_t>(end - buffer.begin());
        if (count > MaxRequest - line.size()) fail("invalid-request");
        line.append(buffer.data(), count);
        if (end != buffer.begin() + got) {
            if (end + 1 != buffer.begin() + got) fail("invalid-request");
            DWORD pending{};
            if (PeekNamedPipe(GetStdHandle(STD_INPUT_HANDLE), nullptr, 0, nullptr, &pending, nullptr) && pending != 0)
                fail("invalid-request");
            return line;
        }
    }
}
bool writeLine(const Text& line) {
    HANDLE output = GetStdHandle(STD_OUTPUT_HANDLE);
    size_t offset = 0;
    while (offset < line.size()) {
        DWORD wrote{};
        DWORD count = static_cast<DWORD>(std::min<size_t>(line.size() - offset, 8192));
        if (!WriteFile(output, line.data() + offset, count, &wrote, nullptr) || !wrote) return false;
        offset += wrote;
    }
    DWORD wrote{};
    const char newline = '\n';
    return WriteFile(output, &newline, 1, &wrote, nullptr) && wrote == 1;
}
} // namespace

int wmain(int argc, wchar_t**) {
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    if (argc != 1 || GetFileType(GetStdHandle(STD_INPUT_HANDLE)) != FILE_TYPE_PIPE ||
        GetFileType(GetStdHandle(STD_OUTPUT_HANDLE)) != FILE_TYPE_PIPE) return 2;
    Response response;
    ULONGLONG start = GetTickCount64();
    try {
        if (!shaSelfTest()) fail("sha256-self-test");
        auto request = parse(readLine());
        PinnedRoot files(request.sampleRoot);
        Image image = loadPe(files.readPe(request.targetPe));
        for (auto& input : request.inputs)
            if (input.kind == "file-slice") input.bytes = files.slice(input.relPath,input.offset,input.length);
        if (!request.output.from.empty()) {
            auto found = std::find_if(request.inputs.begin(), request.inputs.end(),
                [&](const Input& in) { return in.id == request.output.from; });
            if (found == request.inputs.end()) fail("invalid-request");
            size_t count = std::min<size_t>(request.output.size,found->bytes.size());
            request.output.init.assign(found->bytes.begin(),found->bytes.begin() + count);
        }
        response = run(request,image);
    } catch (const Failure& e) {
        response.code = response.stopReason = e.code;
    } catch (...) {
        response.code = response.stopReason = "internal-error";
    }
    // Engine run returns its execution wall time; failures before run still have
    // a finite, meaningful elapsed time.
    if (response.calls.empty()) response.elapsedMs = GetTickCount64() - start;
    Text result;
    try { result = json(response); }
    catch (...) { result.clear(); }
    if (result.empty() || result.size() + 1 > MaxResponse) {
        response = Response{};
        response.code = response.stopReason = "response-too-large";
        result = json(response);
    }
    if (!writeLine(result)) return 4;
    return response.ok ? 0 : 3;
}
