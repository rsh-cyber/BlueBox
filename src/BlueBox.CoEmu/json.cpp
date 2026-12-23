// SPDX-License-Identifier: GPL-2.0-only
#include "emu.h"
#include <initializer_list>

namespace emu {
namespace {
int digit(char c) noexcept {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}
[[noreturn]] void bad() { fail("invalid-request"); }

struct Value {
    enum Kind { Object, Array, String, Integer, Boolean, Null } kind = Null;
    std::map<Text, Value> fields;
    std::vector<Value> elements;
    Text text;
    uint64_t number{};
    bool flag{};
};

class Parser {
    std::string_view source;
    size_t next{}, nodes{};
    void spaces() {
        while (next < source.size() && (source[next] == ' ' || source[next] == '\t' || source[next] == '\r')) ++next;
    }
    bool take(char c) {
        spaces();
        if (next < source.size() && source[next] == c) { ++next; return true; }
        return false;
    }
    void require(char c) { if (!take(c)) bad(); }
    bool literal(std::string_view s) {
        if (source.substr(next,s.size()) != s) return false;
        next += s.size();
        return true;
    }
    unsigned escapeUnit() {
        if (source.size() - next < 4) bad();
        unsigned result = 0;
        for (unsigned i = 0; i < 4; ++i) {
            int n = digit(source[next++]);
            if (n < 0) bad();
            result = result * 16u + static_cast<unsigned>(n);
        }
        return result;
    }
    static void appendUtf8(Text& result, unsigned code) {
        if (code < 32 || (code >= 127 && code <= 159) || code > 0x10ffff ||
            (code >= 0xd800 && code <= 0xdfff)) bad();
        if (code < 0x80) result += static_cast<char>(code);
        else if (code < 0x800) {
            result += static_cast<char>(0xc0 | (code >> 6));
            result += static_cast<char>(0x80 | (code & 63));
        } else if (code < 0x10000) {
            result += static_cast<char>(0xe0 | (code >> 12));
            result += static_cast<char>(0x80 | ((code >> 6) & 63));
            result += static_cast<char>(0x80 | (code & 63));
        } else {
            result += static_cast<char>(0xf0 | (code >> 18));
            result += static_cast<char>(0x80 | ((code >> 12) & 63));
            result += static_cast<char>(0x80 | ((code >> 6) & 63));
            result += static_cast<char>(0x80 | (code & 63));
        }
    }
    static void validateUtf8(const Text& value) {
        if (value.empty()) return;
        int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(),
            static_cast<int>(value.size()), nullptr, 0);
        if (length <= 0) bad();
        Wide wide(static_cast<size_t>(length), L'\0');
        if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(),
            static_cast<int>(value.size()), wide.data(), length)) bad();
        for (wchar_t c : wide) if (c < 32 || (c >= 127 && c <= 159)) bad();
    }
    Text string() {
        require('"');
        Text result;
        while (next < source.size()) {
            unsigned char c = static_cast<unsigned char>(source[next++]);
            if (c == '"') { validateUtf8(result); return result; }
            if (c < 32) bad();
            if (c != '\\') { result += static_cast<char>(c); continue; }
            if (next == source.size()) bad();
            switch (source[next++]) {
            case '"': result += '"'; break;
            case '\\': result += '\\'; break;
            case '/': result += '/'; break;
            case 'u': {
                unsigned code = escapeUnit();
                if (code >= 0xd800 && code <= 0xdbff) {
                    if (!literal("\\u")) bad();
                    unsigned low = escapeUnit();
                    if (low < 0xdc00 || low > 0xdfff) bad();
                    code = 0x10000 + ((code - 0xd800) << 10) + low - 0xdc00;
                }
                appendUtf8(result,code);
                break;
            }
            default: bad(); // escaped controls are also forbidden
            }
        }
        bad();
    }
    uint64_t integer() {
        if (next == source.size() || source[next] < '0' || source[next] > '9') bad();
        if (source[next] == '0') {
            ++next;
            if (next < source.size() && source[next] >= '0' && source[next] <= '9') bad();
            return 0;
        }
        uint64_t value = 0;
        while (next < source.size() && source[next] >= '0' && source[next] <= '9') {
            unsigned n = static_cast<unsigned>(source[next++] - '0');
            if (value > (UINT64_MAX - n) / 10) bad();
            value = value * 10 + n;
        }
        return value;
    }
    Value value(unsigned depth) {
        if (depth > 12 || ++nodes > 4096) bad();
        spaces();
        if (next == source.size()) bad();
        Value result;
        if (take('{')) {
            result.kind = Value::Object;
            if (!take('}')) {
                do {
                    Text name = string();
                    require(':');
                    Value child = value(depth + 1);
                    if (!result.fields.emplace(std::move(name), std::move(child)).second) bad();
                } while (take(','));
                require('}');
            }
        } else if (take('[')) {
            result.kind = Value::Array;
            if (!take(']')) {
                do { result.elements.push_back(value(depth + 1)); } while (take(','));
                require(']');
            }
        } else if (source[next] == '"') {
            result.kind = Value::String;
            result.text = string();
        } else if (literal("true")) { result.kind = Value::Boolean; result.flag = true; }
        else if (literal("false")) { result.kind = Value::Boolean; }
        else if (literal("null")) { result.kind = Value::Null; }
        else { result.kind = Value::Integer; result.number = integer(); }
        return result;
    }
public:
    explicit Parser(std::string_view s) : source(s) {}
    Value parse() {
        if (source.size() > MaxRequest) bad();
        Value result = value(1);
        spaces();
        if (next != source.size()) bad();
        return result;
    }
};

using Keys = std::initializer_list<std::string_view>;
void shape(const Value& v, Keys keys) {
    if (v.kind != Value::Object) bad();
    for (const auto& item : v.fields)
        if (std::find(keys.begin(),keys.end(),item.first) == keys.end()) bad();
}
const Value* optional(const Value& v, const char* key) {
    auto it = v.fields.find(key);
    return it == v.fields.end() ? nullptr : &it->second;
}
const Value& required(const Value& v, const char* key) {
    auto p = optional(v,key);
    if (!p) bad();
    return *p;
}
const Text& str(const Value& v, bool empty = false) {
    if (v.kind != Value::String || (!empty && v.text.empty())) bad();
    return v.text;
}
Text name(const Value& v, const char* key) { return str(required(v,key)); }
bool boolean(const Value& v) {
    if (v.kind != Value::Boolean) bad();
    return v.flag;
}
uint64_t number(const Value& v, uint64_t min, uint64_t max) {
    if (v.kind != Value::Integer || v.number < min || v.number > max) bad();
    return v.number;
}
uint32_t u32(const Value& v, const char* key, uint32_t min = 0, uint32_t max = UINT32_MAX) {
    return static_cast<uint32_t>(number(required(v,key),min,max));
}
uint32_t offset(const Value& v) {
    auto p = optional(v,"offset");
    return p ? static_cast<uint32_t>(number(*p,0,UINT32_MAX)) : 0;
}
const std::vector<Value>& array(const Value& v, size_t min, size_t max) {
    if (v.kind != Value::Array || v.elements.size() < min || v.elements.size() > max) bad();
    return v.elements;
}
Text id(const Value& v, const char* key = "id") {
    Text result = name(v,key);
    if (result.size() > 16 || !std::all_of(result.begin(),result.end(),[](char c) {
        return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
            (c >= '0' && c <= '9') || c == '_' || c == '-';
    })) bad();
    return result;
}
bool pathShape(const Text& path) { return !path.empty() && path.size() <= 32767 * 4u; }

Arg argument(const Value& v, bool isThis) {
    Arg a;
    if (v.kind != Value::Object) bad();
    a.kind = name(v,"kind");
    if (a.kind == "const") {
        shape(v,{"kind","value"}); a.value = u32(v,"value");
    } else if (a.kind == "image-rva") {
        shape(v,{"kind","rva"}); a.rva = u32(v,"rva");
    } else if (isThis && a.kind == "scratch") {
        shape(v,{"kind","offset"}); a.offset = offset(v); a.kind = "scratch-ptr";
    } else if (!isThis) {
        if (a.kind == "input-ptr") {
            shape(v,{"kind","id","offset"}); a.id = id(v); a.offset = offset(v);
        } else if (a.kind == "input-len") {
            shape(v,{"kind","id"}); a.id = id(v);
        } else if (a.kind == "output-ptr" || a.kind == "scratch-ptr") {
            shape(v,{"kind","offset"}); a.offset = offset(v);
        } else if (a.kind == "output-len" || a.kind == "scratch-len") shape(v,{"kind"});
        else bad();
    } else bad();
    return a;
}
Buffer buffer(const Value& v, uint32_t limit, bool output) {
    if (output) shape(v,{"size","initHex","initFromInput"});
    else shape(v,{"size","initHex"});
    Buffer result;
    result.size = u32(v,"size",0,limit);
    if (auto data = optional(v,"initHex")) result.init = decodeHex(str(*data,true),result.size);
    if (auto from = optional(v,"initFromInput")) {
        if (!output || optional(v,"initHex")) bad();
        result.from = id(v,"initFromInput");
        (void)from;
    }
    return result;
}
Text quote(const Text& value) {
    Text result = "\"";
    for (unsigned char c : value) {
        if (c == '"' || c == '\\') { result += '\\'; result += static_cast<char>(c); }
        else if (c >= 32 && c <= 126) result += static_cast<char>(c);
        else result += '?';
    }
    result += '"';
    return result;
}
} // namespace

Bytes decodeHex(std::string_view text, size_t max) {
    if (text.size() % 2 || text.size() / 2 > max) bad();
    Bytes result(text.size() / 2);
    for (size_t i = 0; i < result.size(); ++i) {
        int hi = digit(text[i * 2]), lo = digit(text[i * 2 + 1]);
        if (hi < 0 || lo < 0) bad();
        result[i] = static_cast<uint8_t>(16 * hi + lo);
    }
    return result;
}

Request parse(std::string_view text) {
    const auto v = Parser(text).parse();
    shape(v,{"sampleRoot","targetPe","limits","allowMemoryCrt","inputs","output","scratch","memoryWrites","calls","readbacks"});
    Request r;
    r.sampleRoot = name(v,"sampleRoot"); r.targetPe = name(v,"targetPe");
    if (!pathShape(r.sampleRoot) || !pathShape(r.targetPe)) bad();
    const auto& limits = required(v,"limits");
    shape(limits,{"maxInstructions","maxMemOps","timeoutMs"});
    r.limits = {u32(limits,"maxInstructions",1,5000000),u32(limits,"maxMemOps",1,20000000),u32(limits,"timeoutMs",50,3000)};
    if (auto memory = optional(v,"allowMemoryCrt")) r.allowMemoryCrt = boolean(*memory);
    std::set<Text> ids;
    if (auto inputs = optional(v,"inputs")) {
        for (const auto& in : array(*inputs,0,2)) {
            if (in.kind != Value::Object) bad();
            Input parsed;
            parsed.id = id(in); parsed.kind = name(in,"kind");
            if (!ids.insert(parsed.id).second) bad();
            if (parsed.kind == "hex") {
                shape(in,{"id","kind","hex"});
                parsed.bytes = decodeHex(str(required(in,"hex"),true),65536);
            } else if (parsed.kind == "file-slice") {
                shape(in,{"id","kind","relPath","offset","length"});
                parsed.relPath = name(in,"relPath");
                if (!pathShape(parsed.relPath)) bad();
                parsed.offset = number(required(in,"offset"),0,UINT64_MAX);
                parsed.length = u32(in,"length",1,65536);
                if (parsed.offset > UINT64_MAX - parsed.length) bad();
            } else bad();
            r.inputs.push_back(std::move(parsed));
        }
    }
    if (auto out = optional(v,"output")) r.output = buffer(*out,65536,true);
    if (!r.output.from.empty() && !ids.count(r.output.from)) bad();
    if (auto scratch = optional(v,"scratch")) r.scratch = buffer(*scratch,4096,false);
    if (auto writes = optional(v,"memoryWrites")) {
        size_t left = 4096;
        for (const auto& write : array(*writes,0,8)) {
            shape(write,{"rva","hex"});
            auto data = decodeHex(str(required(write,"hex")),left);
            if (data.empty()) bad();
            left -= data.size();
            r.memoryWrites.push_back({u32(write,"rva"),std::move(data)});
        }
    }
    for (const auto& call : array(required(v,"calls"),1,3)) {
        shape(call,{"entryRva","callingConvention","thisArg","args"});
        Call parsed;
        parsed.entryRva = u32(call,"entryRva");
        parsed.convention = name(call,"callingConvention");
        auto thisArg = optional(call,"thisArg");
        if (parsed.convention == "thiscall") {
            if (!thisArg) bad();
            parsed.thisArg = argument(*thisArg,true);
        } else if ((parsed.convention != "cdecl" && parsed.convention != "stdcall") || thisArg) bad();
        for (const auto& arg : array(required(call,"args"),0,8)) {
            auto a = argument(arg,false);
            if (!a.id.empty() && !ids.count(a.id)) bad();
            parsed.args.push_back(std::move(a));
        }
        r.calls.push_back(std::move(parsed));
    }
    if (auto backs = optional(v,"readbacks")) {
        uint32_t left = 32768;
        for (const auto& back : array(*backs,0,4)) {
            if (back.kind != Value::Object) bad();
            Readback parsed;
            parsed.kind = name(back,"kind");
            if (parsed.kind == "input") {
                shape(back,{"kind","id","offset","length"});
                parsed.id = id(back);
                if (!ids.count(parsed.id)) bad();
            } else if (parsed.kind == "image-rva") {
                shape(back,{"kind","rva","offset","length"});
                parsed.rva = u32(back,"rva");
            } else if (parsed.kind == "output" || parsed.kind == "scratch") shape(back,{"kind","offset","length"});
            else bad();
            parsed.offset = offset(back);
            parsed.length = u32(back,"length",1,left);
            left -= parsed.length;
            r.readbacks.push_back(std::move(parsed));
        }
    }
    return r;
}

Text json(const Response& r) {
    Text out = "{\"ok\":" + Text(r.ok ? "true" : "false") + ",\"code\":" + quote(r.code) +
        ",\"stopReason\":" + quote(r.stopReason) + ",\"stopDetail\":" + quote(r.stopDetail) +
        ",\"elapsedMs\":" + std::to_string(r.elapsedMs) + ",\"insnCount\":" + std::to_string(r.insnCount) +
        ",\"memOps\":" + std::to_string(r.memOps) + ",\"calls\":[";
    bool first = true;
    for (const auto& call : r.calls) {
        if (!first) out += ',';
        first = false;
        out += "{\"entryRva\":" + std::to_string(call.entryRva) + ",\"eax\":" + std::to_string(call.eax) +
            ",\"edx\":" + std::to_string(call.edx) + ",\"esp\":" + std::to_string(call.esp) +
            ",\"insnCount\":" + std::to_string(call.insnCount) + ",\"memOps\":" + std::to_string(call.memOps) +
            ",\"stopReason\":" + quote(call.stopReason) + "}";
    }
    out += "],\"readbacks\":[";
    first = true;
    if (r.ok) for (const auto& back : r.readbacks) {
        if (!first) out += ',';
        first = false;
        out += "{\"index\":" + std::to_string(back.index) + ",\"length\":" + std::to_string(back.bytes.size()) +
            ",\"hex\":" + quote(hex(back.bytes)) + ",\"sha256\":" + quote(sha256(back.bytes)) + "}";
    }
    out += "]}";
    return out;
}
} // namespace emu
