// HENGINE Core - JSON parser (recursive descent, RFC 8259) and string quoting for the IPC channel.
#include "hz_json.h"

#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>

namespace hzjson {

static const Value kNull;

const Value* Value::Find(const char* key) const {
    if (type != Object) return nullptr;
    for (const auto& kv : obj)
        if (kv.first == key) return &kv.second;
    return nullptr;
}

const Value& Value::operator[](const char* key) const {
    const Value* v = Find(key);
    return v ? *v : kNull;
}

double Value::Num(double fallback) const {
    switch (type) {
    case Number: return n;
    case Bool: return b ? 1.0 : 0.0;
    case String: {   // the editor sometimes sends numbers as text
        char* end = nullptr;
        double v = std::strtod(s.c_str(), &end);
        return end && end != s.c_str() ? v : fallback;
    }
    default: return fallback;
    }
}

bool Value::Truthy(bool fallback) const {
    switch (type) {
    case Null: return fallback;
    case Bool: return b;
    case Number: return n != 0.0;
    case String: return !s.empty();
    case Array: return !arr.empty();
    case Object: return !obj.empty();
    }
    return fallback;
}

std::string Value::Str(const std::string& fallback) const {
    switch (type) {
    case String: return s;
    case Number: {
        char buf[64];
        if (std::fabs(n - std::round(n)) < 1e-9 && std::fabs(n) < 1e15) std::snprintf(buf, sizeof buf, "%lld", (long long)std::llround(n));
        else std::snprintf(buf, sizeof buf, "%.17g", n);
        return buf;
    }
    case Bool: return b ? "True" : "False";   // what Python's str() would give the old host
    default: return fallback;
    }
}

namespace {

struct Parser {
    const char* p;
    const char* end;
    std::string err;

    void Ws() { while (p < end && (*p == ' ' || *p == '\t' || *p == '\n' || *p == '\r')) ++p; }
    bool Fail(const char* what) { if (err.empty()) err = what; return false; }

    static void AppendUtf8(std::string& o, unsigned cp) {
        if (cp < 0x80) o += (char)cp;
        else if (cp < 0x800) { o += (char)(0xC0 | (cp >> 6)); o += (char)(0x80 | (cp & 0x3F)); }
        else if (cp < 0x10000) { o += (char)(0xE0 | (cp >> 12)); o += (char)(0x80 | ((cp >> 6) & 0x3F)); o += (char)(0x80 | (cp & 0x3F)); }
        else { o += (char)(0xF0 | (cp >> 18)); o += (char)(0x80 | ((cp >> 12) & 0x3F)); o += (char)(0x80 | ((cp >> 6) & 0x3F)); o += (char)(0x80 | (cp & 0x3F)); }
    }

    bool Hex4(unsigned& out) {
        if (end - p < 4) return Fail("truncated \\u escape");
        out = 0;
        for (int i = 0; i < 4; ++i) {
            char c = *p++;
            out <<= 4;
            if (c >= '0' && c <= '9') out |= (unsigned)(c - '0');
            else if (c >= 'a' && c <= 'f') out |= (unsigned)(c - 'a' + 10);
            else if (c >= 'A' && c <= 'F') out |= (unsigned)(c - 'A' + 10);
            else return Fail("bad \\u escape");
        }
        return true;
    }

    bool String(std::string& o) {
        ++p;   // opening quote
        while (p < end) {
            char c = *p++;
            if (c == '"') return true;
            if (c != '\\') { o += c; continue; }
            if (p >= end) break;
            char e = *p++;
            switch (e) {
            case '"': o += '"'; break;
            case '\\': o += '\\'; break;
            case '/': o += '/'; break;
            case 'b': o += '\b'; break;
            case 'f': o += '\f'; break;
            case 'n': o += '\n'; break;
            case 'r': o += '\r'; break;
            case 't': o += '\t'; break;
            case 'u': {
                unsigned cp;
                if (!Hex4(cp)) return false;
                if (cp >= 0xD800 && cp <= 0xDBFF && end - p >= 6 && p[0] == '\\' && p[1] == 'u') {   // surrogate pair
                    p += 2;
                    unsigned lo;
                    if (!Hex4(lo)) return false;
                    if (lo >= 0xDC00 && lo <= 0xDFFF) cp = 0x10000 + ((cp - 0xD800) << 10) + (lo - 0xDC00);
                }
                AppendUtf8(o, cp);
                break;
            }
            default: return Fail("bad escape");
            }
        }
        return Fail("unterminated string");
    }

    bool Value_(Value& v, int depth) {
        if (depth > 256) return Fail("nesting too deep");
        Ws();
        if (p >= end) return Fail("unexpected end");
        char c = *p;
        if (c == '{') {
            ++p; v.type = Value::Object;
            Ws();
            if (p < end && *p == '}') { ++p; return true; }
            for (;;) {
                Ws();
                if (p >= end || *p != '"') return Fail("expected a key");
                std::string key;
                if (!String(key)) return false;
                Ws();
                if (p >= end || *p != ':') return Fail("expected ':'");
                ++p;
                Value item;
                if (!Value_(item, depth + 1)) return false;
                v.obj.emplace_back(std::move(key), std::move(item));
                Ws();
                if (p < end && *p == ',') { ++p; continue; }
                if (p < end && *p == '}') { ++p; return true; }
                return Fail("expected ',' or '}'");
            }
        }
        if (c == '[') {
            ++p; v.type = Value::Array;
            Ws();
            if (p < end && *p == ']') { ++p; return true; }
            for (;;) {
                Value item;
                if (!Value_(item, depth + 1)) return false;
                v.arr.push_back(std::move(item));
                Ws();
                if (p < end && *p == ',') { ++p; continue; }
                if (p < end && *p == ']') { ++p; return true; }
                return Fail("expected ',' or ']'");
            }
        }
        if (c == '"') { v.type = Value::String; return String(v.s); }
        if (end - p >= 4 && std::strncmp(p, "true", 4) == 0) { p += 4; v.type = Value::Bool; v.b = true; return true; }
        if (end - p >= 5 && std::strncmp(p, "false", 5) == 0) { p += 5; v.type = Value::Bool; v.b = false; return true; }
        if (end - p >= 4 && std::strncmp(p, "null", 4) == 0) { p += 4; v.type = Value::Null; return true; }
        // Python's json.dumps writes NaN / Infinity for non-finite floats: accept them too
        if (end - p >= 3 && std::strncmp(p, "NaN", 3) == 0) { p += 3; v.type = Value::Number; v.n = NAN; return true; }
        if (end - p >= 8 && std::strncmp(p, "Infinity", 8) == 0) { p += 8; v.type = Value::Number; v.n = INFINITY; return true; }
        if (end - p >= 9 && std::strncmp(p, "-Infinity", 9) == 0) { p += 9; v.type = Value::Number; v.n = -INFINITY; return true; }
        if (c == '-' || (c >= '0' && c <= '9')) {
            std::string num;
            while (p < end && (std::strchr("+-0123456789.eE", *p) != nullptr)) num += *p++;
            char* stop = nullptr;
            v.type = Value::Number;
            v.n = std::strtod(num.c_str(), &stop);
            return stop && *stop == '\0' ? true : Fail("bad number");
        }
        return Fail("unexpected character");
    }
};

}  // namespace

bool Parse(const std::string& text, Value& out, std::string* err) {
    Parser ps{text.data(), text.data() + text.size(), {}};
    out = Value();
    bool ok = ps.Value_(out, 0);
    if (ok) {
        ps.Ws();
        if (ps.p != ps.end) ok = ps.Fail("trailing characters");
    }
    if (!ok && err) *err = ps.err;
    return ok;
}

std::string Quote(const std::string& text) {
    std::string o;
    o.reserve(text.size() + 2);
    o += '"';
    for (unsigned char c : text) {
        switch (c) {
        case '"': o += "\\\""; break;
        case '\\': o += "\\\\"; break;
        case '\n': o += "\\n"; break;
        case '\r': o += "\\r"; break;
        case '\t': o += "\\t"; break;
        default:
            if (c < 0x20) { char buf[8]; std::snprintf(buf, sizeof buf, "\\u%04x", c); o += buf; }
            else o += (char)c;
        }
    }
    o += '"';
    return o;
}

}  // namespace hzjson
