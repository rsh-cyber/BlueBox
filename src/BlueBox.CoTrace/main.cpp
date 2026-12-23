#include "trace.h"
#include <cstdio>
#include <cstring>
#include <stdexcept>

namespace trace {
static Wide wide(const Text& raw) {
    if (raw.empty()) return {};
    const int n = static_cast<int>(raw.size());
    int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, raw.data(), n, nullptr, 0);
    if (!count) throw std::invalid_argument("encoding");
    Wide out(count, 0);
    if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, raw.data(), n, out.data(), count))
        throw std::invalid_argument("encoding");
    return out;
}

Text quotedUtf8(const Wide& input) {
    const int n = static_cast<int>(input.size());
    int size = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, input.data(), n, nullptr, 0, nullptr, nullptr);
    if (size <= 0 || size > 1500) return "\"unknown\"";
    Text raw(size, 0);
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, input.data(), n, raw.data(), size, nullptr, nullptr))
        return "\"unknown\"";
    Text result = "\"";
    for (unsigned char c : raw) {
        if (c < 32 || c == 127 || c == ':' || c == '\\') return "\"unknown\"";
        if (c == '"') result += '\\';
        result += static_cast<char>(c);
    }
    return result + '"';
}

Text hex(uint64_t value, int width) {
    char buf[32]{};
    sprintf_s(buf, "0x%0*llX", width, static_cast<unsigned long long>(value));
    return buf;
}

// WriteFile is unbuffered at the application boundary. Do not wait for the
// host to consume a whole pipe with FlushFileBuffers between debug events.
static bool send(const Text& line) {
    if (line.size() + 1 > MaxLine) return false;
    const Text data = line + '\n';
    DWORD sent{};
    return WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), data.data(), static_cast<DWORD>(data.size()),
        &sent, nullptr) && sent == data.size();
}

void Report::emit(const Text& event) {
    if (!send(event)) throw std::runtime_error("output");
    ++events;
}
bool Report::summary() const {
    return send(Text("{\"type\":\"summary\",\"ok\":") + (ok ? "true" : "false") +
        ",\"code\":\"" + code + "\",\"stopReason\":\"" + stop +
        "\",\"elapsedMs\":" + std::to_string(GetTickCount64() - start) +
        ",\"exitCode\":" + std::to_string(exitCode) + ",\"events\":" + std::to_string(events) +
        ",\"truncated\":" + (truncated ? "true}" : "false}"));
}

class Parser {
    Wide data;
    size_t p{};
    void spaces() { while (p < data.size() && data[p] == ' ') ++p; }
    bool take(const wchar_t* literal) {
        spaces();
        const size_t n = wcslen(literal);
        if (data.compare(p, n, literal)) return false;
        p += n;
        return true;
    }
    bool string(Wide& output) {
        if (!take(L"\"")) return false;
        while (p < data.size()) {
            wchar_t ch = data[p++];
            if (ch == '"') {
                return !output.empty() && WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS,
                    output.c_str(), -1, nullptr, 0, nullptr, nullptr) > 0;
            }
            if (ch == '\\') {
                if (p == data.size()) return false;
                ch = data[p++];
                if (ch == 'u') {
                    unsigned val{};
                    for (int i = 0; i != 4; ++i) {
                        if (p == data.size()) return false;
                        const wchar_t h = data[p++];
                        if (h >= '0' && h <= '9') val = val * 16 + (h - '0');
                        else if (h >= 'a' && h <= 'f') val = val * 16 + (h - 'a' + 10);
                        else if (h >= 'A' && h <= 'F') val = val * 16 + (h - 'A' + 10);
                        else return false;
                    }
                    ch = static_cast<wchar_t>(val);
                } else if (ch != '\\' && ch != '/' && ch != '"') return false;
            }
            if (ch < 32 || (ch >= 127 && ch <= 159)) return false;
            output += ch;
        }
        return false;
    }
    bool number(DWORD& val, DWORD low, DWORD high) {
        spaces();
        if (p == data.size() || data[p] == '0') return false;
        while (p < data.size() && data[p] >= '0' && data[p] <= '9') {
            val = val * 10 + (data[p++] - '0');
            if (val > high) return false;
        }
        return val >= low;
    }
public:
    bool parse(Request& r) {
        Text bytes;
        char ch{};
        DWORD got{};
        while (ReadFile(GetStdHandle(STD_INPUT_HANDLE), &ch, 1, &got, nullptr) && got == 1) {
            if (ch == '\n') {
                if (!bytes.empty() && bytes.back() == '\r') bytes.pop_back();
                data = wide(bytes);
                return take(L"{") && take(L"\"targetExe\"") && take(L":") && string(r.exe) &&
                    take(L",") && take(L"\"sampleRoot\"") && take(L":") && string(r.root) &&
                    take(L",") && (take(L"\"scratchRoot\"") ? (take(L":") && string(r.scratch) && take(L",")) : true) &&
                    take(L"\"appContainerSid\"") && take(L":") && string(r.sid) &&
                    take(L",") && take(L"\"timeoutMs\"") && take(L":") && number(r.timeout, 500, 15000) &&
                    take(L",") && take(L"\"memoryLimitMb\"") && take(L":") && number(r.memory, 64, 1024) &&
                    take(L",") && take(L"\"maxEvents\"") && take(L":") && number(r.limit, 16, 8192) &&
                    take(L"}") && (spaces(), p == data.size());
            }
            if (bytes.size() >= MaxRequest) return false;
            bytes += ch;
        }
        return false;
    }
};
} // namespace trace

int wmain(int argc, wchar_t**) {
    using namespace trace;
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    Report report;
    const bool pipeOut = GetFileType(GetStdHandle(STD_OUTPUT_HANDLE)) == FILE_TYPE_PIPE;
    if (argc != 1 || !pipeOut || GetFileType(GetStdHandle(STD_INPUT_HANDLE)) != FILE_TYPE_PIPE) {
        if (pipeOut) report.summary();
        return 2;
    }
    try {
        Request request;
        if (Parser().parse(request)) {
            report.start = GetTickCount64();
            Sandbox sandbox;
            if (sandbox.launch(request, report)) observe(sandbox, request, report);
        }
    } catch (const std::invalid_argument&) { report.fail("invalid-request"); }
      catch (...) { report.fail("trace-failed"); }
    if (!report.summary()) return 4;
    return report.ok ? 0 : 3;
}
