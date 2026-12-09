// HENGINE Core - a small JSON value, parser and string quoting for the editor <-> engine IPC (one JSON object per line).
// The editor sends commands like {"type": "ipc_set_grid", "enabled": true} or {"type": "...", "data": {...}}; the engine answers
// with {"type": "log", "message": "..."} and the other events. Numbers are doubles, as in the Python host this replaces.
#pragma once
#include <string>
#include <utility>
#include <vector>

namespace hzjson {

struct Value {
    enum Type { Null, Bool, Number, String, Array, Object };
    Type type = Null;
    bool b = false;
    double n = 0.0;
    std::string s;
    std::vector<Value> arr;
    std::vector<std::pair<std::string, Value>> obj;

    bool IsObject() const { return type == Object; }
    bool IsArray() const { return type == Array; }
    // member lookup; a missing member (or a non-object) gives a shared null value, so lookups chain like Python's .get(k, {})
    const Value& operator[](const char* key) const;
    const Value* Find(const char* key) const;
    bool Has(const char* key) const { return Find(key) != nullptr; }

    // typed reads with a fallback, with Python's truthiness / int() / float() conversions for the values the editor sends
    double Num(double fallback = 0.0) const;
    int Int(int fallback = 0) const { return type == Null ? fallback : (int)Num((double)fallback); }
    bool Truthy(bool fallback = false) const;
    std::string Str(const std::string& fallback = "") const;

    double Num(const char* key, double fallback) const { return (*this)[key].Num(fallback); }
    int Int(const char* key, int fallback) const { return (*this)[key].Int(fallback); }
    bool Truthy(const char* key, bool fallback) const { return (*this)[key].Truthy(fallback); }
    std::string Str(const char* key, const std::string& fallback) const { return (*this)[key].Str(fallback); }
    // the "data" object most commands carry; commands without one keep their fields at the top level (data.get("data", data))
    const Value& DataOrSelf() const { const Value* d = Find("data"); return d && d->IsObject() ? *d : *this; }
};

// Parses one JSON document; false (and *err set) on malformed input.
bool Parse(const std::string& text, Value& out, std::string* err = nullptr);

// "text" -> "\"text\"" with JSON escapes (control characters as \uXXXX; UTF-8 passes through)
std::string Quote(const std::string& text);

}  // namespace hzjson
