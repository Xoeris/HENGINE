// HENGINE Core - GAME mode (see hz_game.h) and the script API table every language runtime calls (hz_script_api.h).
#include "hz_game.h"

#ifdef _WIN32
#include <tlhelp32.h>
#endif

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "hz_ipc.h"
#include "hz_nav.h"
#include "hz_physics.h"
#include "hz_scene.h"
#include "hz_script_api.h"
#include "hz_state.h"
#include "hz_viewport_api.h"

namespace hz {

using hzjson::Value;

static const double GAME_DT = 1.0 / 60.0;

// One lock for everything the game thread shares (the Python host's game_lock): input, the script store, the live instances.
// Taken after g_stateMutex when both are needed, never the other way round.
static std::recursive_mutex g_gameMutex;
using GameLock = std::lock_guard<std::recursive_mutex>;

static std::atomic<bool> g_playing{false};
static GamePhysics g_physics;
static std::map<std::string, std::vector<float>> g_snapshot;   // entity -> transform at Play
static std::thread* g_gameThread = nullptr;                    // never destroyed while joinable (no terminate at exit)
static std::thread::id g_gameThreadId;

// ── time (written by the game thread only) ──
static double g_time = 0.0;
static long long g_frame = 0;
static float g_dt = (float)GAME_DT;

static std::string Num(double v) {
    char buf[32];
    std::snprintf(buf, sizeof buf, "%.9g", v);
    return buf;
}

static std::string Round(double v, int decimals) {
    char buf[48];
    std::snprintf(buf, sizeof buf, "%.*f", decimals, std::round(v * std::pow(10.0, decimals)) / std::pow(10.0, decimals));
    std::string s = buf;
    while (s.size() > 1 && s.back() == '0' && s.find('.') != std::string::npos) s.pop_back();
    if (!s.empty() && s.back() == '.') s += '0';
    return s;
}

// ════════════════════════════════════════ input ════════════════════════════════════════
// input.key("W") while held, input.pressed("SPACE") on the tick it went down, mouse_delta() pixels moved since the previous
// tick, lock_cursor(True) hides the cursor and holds it in the window (relative mode: turning never stops at the screen edge),
// mouse_pos(), mouse_button(n), scroll(). The cursor is let go by itself when Play stops, the window loses focus or the Time
// object pauses the scene.

struct GameInput {
    std::set<std::string> down, just;
    bool wantLock = false, locked = false, skip = true;
    double dx = 0, dy = 0, adx = 0, ady = 0;
    POINT pos{0, 0};
    bool haveLast = false;
    POINT last{0, 0};
    bool btn[3] = {false, false, false};
    double wheel = 0, scroll = 0;
};
static GameInput g_input;
static bool g_ctrlHeld = false;     // message-driven Ctrl state for the stop key (GetKeyState lies on some threads / sessions)
static bool g_ctrlPPrev = false, g_np0Prev = false;
static double g_camToggleT = -1.0;

static void ReleaseCursor() {
    bool was = g_input.locked;
    g_input.locked = false;
    g_input.skip = true;
    g_input.haveLast = false;
#ifdef _WIN32
    if (was) ClipCursor(nullptr);
#else
    (void)was;
#endif
}

#ifdef _WIN32
// PIDs whose windows count as "ours": this engine process plus its ancestors (the editor that started it)
static std::set<DWORD> OwnPids() {
    static std::set<DWORD> cache;
    static double at = -1e9;
    double now = NowSeconds();
    if (!cache.empty() && now - at < 5.0) return cache;
    std::set<DWORD> pids{GetCurrentProcessId()};
    std::map<DWORD, DWORD> parent;
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap != INVALID_HANDLE_VALUE) {
        PROCESSENTRY32W pe{};
        pe.dwSize = sizeof pe;
        for (BOOL ok = Process32FirstW(snap, &pe); ok; ok = Process32NextW(snap, &pe)) parent[pe.th32ProcessID] = pe.th32ParentProcessID;
        CloseHandle(snap);
    }
    DWORD cur = GetCurrentProcessId();
    for (int i = 0; i < 8; ++i) {
        auto it = parent.find(cur);
        cur = it == parent.end() ? 0 : it->second;
        if (!cur || pids.count(cur)) break;
        pids.insert(cur);
    }
    cache = pids;
    at = now;
    return cache;
}

static bool OwnWindowForeground() {
    HWND fg = GetForegroundWindow();
    if (!fg) return false;
    DWORD pid = 0;
    GetWindowThreadProcessId(fg, &pid);
    return OwnPids().count(pid) != 0;
}

static bool ChordDown(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

void UpdateVirtualMouseButtons(WPARAM) {}

// Reads the mouse (every loop pass): motion adds up until the next tick takes it.
static void PollInput(bool suspended) {
    HWND hwnd = g_window.hwnd;
    if (!hwnd) return;
    POINT pt;
    GetCursorPos(&pt);
    POINT cl = pt;
    ScreenToClient(hwnd, &cl);
    g_input.pos = cl;
    g_input.btn[0] = ChordDown(VK_LBUTTON);
    g_input.btn[1] = ChordDown(VK_RBUTTON);
    g_input.btn[2] = ChordDown(VK_MBUTTON);
    if (g_input.wantLock && !suspended && OwnWindowForeground()) {
        RECT rc;
        GetClientRect(hwnd, &rc);
        POINT c{rc.right / 2, rc.bottom / 2};
        ClientToScreen(hwnd, &c);
        if (!g_input.locked) {
            g_input.locked = true;
            g_input.skip = true;
            POINT tl{0, 0}, br{rc.right, rc.bottom};
            ClientToScreen(hwnd, &tl);
            ClientToScreen(hwnd, &br);
            RECT clip{tl.x, tl.y, br.x, br.y};
            ClipCursor(&clip);
        }
        if (g_input.skip) g_input.skip = false;
        else { g_input.adx += pt.x - c.x; g_input.ady += pt.y - c.y; }
        SetCursorPos(c.x, c.y);   // back to the middle: relative motion, never stopped by an edge
        g_input.last = c;
        g_input.haveLast = true;
    } else {
        if (g_input.locked) ReleaseCursor();   // focus lost / paused: the cursor is the editor's again
        if (g_input.haveLast) { g_input.adx += pt.x - g_input.last.x; g_input.ady += pt.y - g_input.last.y; }
        g_input.last = pt;
        g_input.haveLast = true;
    }
}
#else
static bool OwnWindowForeground() { return false; }
static bool ChordDown(int vk) { return KeyDown(vk); }

void UpdateVirtualMouseButtons(WPARAM wp) {
    GameLock lock(g_gameMutex);
    g_input.btn[0] = (wp & MK_LBUTTON) != 0;
    g_input.btn[1] = (wp & MK_RBUTTON) != 0;
    g_input.btn[2] = (wp & MK_MBUTTON) != 0;
}

static void PollInput(bool) {
    float x = 0, y = 0;
    if (!RealCursor(x, y)) return;
    POINT pt{(long)x, (long)y};
    g_input.pos = pt;
    if (g_input.haveLast) { g_input.adx += pt.x - g_input.last.x; g_input.ady += pt.y - g_input.last.y; }
    g_input.last = pt;
    g_input.haveLast = true;
}
#endif

// A new tick: what was gathered becomes this tick's motion and wheel
static void BeginFrame() {
    g_input.dx = g_input.adx; g_input.dy = g_input.ady;
    g_input.adx = g_input.ady = 0;
    g_input.scroll = g_input.wheel;
    g_input.wheel = 0;
}

static std::string Upper(std::string s) {
    for (char& c : s) c = (char)toupper((unsigned char)c);
    return s;
}

static std::string GameVkName(int vk) {
    if ((vk >= 'A' && vk <= 'Z') || (vk >= '0' && vk <= '9')) return std::string(1, (char)vk);
    switch (vk) {
    case VK_LEFT: return "LEFT"; case VK_UP: return "UP"; case VK_RIGHT: return "RIGHT"; case VK_DOWN: return "DOWN";
    case VK_SPACE: return "SPACE"; case VK_SHIFT: return "SHIFT"; case VK_CONTROL: return "CTRL"; case VK_RETURN: return "ENTER";
    case VK_ESCAPE: return "ESCAPE"; case VK_TAB: return "TAB";
    }
    return "";
}

static void GameKey(const std::string& name, bool down) {
    if (name.empty()) return;
    GameLock lock(g_gameMutex);
    if (down) {
        if (!g_input.down.count(name)) g_input.just.insert(name);
        g_input.down.insert(name);
    } else {
        g_input.down.erase(name);
    }
}

// ════════════════════════════════════════ scripts ════════════════════════════════════════

static std::map<std::string, std::string> g_assets;                   // standalone scripts: asset name -> source
static std::map<std::string, std::string> g_assetLang;                // asset name -> language ("csharp" when not given)
static std::map<std::string, std::vector<std::string>> g_attach;      // entity -> asset names, in run order
static std::map<std::string, std::string> g_objectScripts;            // legacy per-object sources
static const char* kDefaultLanguage = "csharp";

struct Instance {
    std::string eid, label, src, tag;
    const HzScriptRuntime* rt = nullptr;
    void* handle = nullptr;
    bool updateOk = true;
};
static std::vector<Instance> g_instances;

static const HzScriptApi* Api();

// the runtimes: HENGINEScript<Language> (.dll / .so / .dylib) next to HENGINECore, each exporting HzGetScriptRuntime. A runtime starts a whole
// language (a .NET or a Java VM) and is loaded the first time a script of that language is checked or run, never otherwise.
static std::map<std::string, const HzScriptRuntime*> g_runtimes;   // language -> runtime (null = tried and failed)

#ifdef _WIN32
static const HzScriptRuntime* LoadRuntime(const std::string& baseName) {
    wchar_t exe[MAX_PATH] = {};
    GetModuleFileNameW(nullptr, exe, MAX_PATH);
    std::wstring dir = exe;
    dir = dir.substr(0, dir.find_last_of(L"\\/") + 1);
    std::wstring file(baseName.begin(), baseName.end());
    std::wstring path = dir + file + L".dll";
    if (GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES) return nullptr;
    HMODULE m = LoadLibraryW(path.c_str());
    auto get = m ? (HzGetScriptRuntimeFn)GetProcAddress(m, "HzGetScriptRuntime") : nullptr;
    const HzScriptRuntime* rt = get ? get(Api()) : nullptr;
    if (rt && rt->version == HZ_SCRIPT_API_VERSION && rt->language) {
        EmitLog(std::string("[CORE] Script runtime: ") + (rt->name ? rt->name : rt->language));
        return rt;
    }
    if (m) FreeLibrary(m);
    return nullptr;
}
#else
static const HzScriptRuntime* LoadRuntime(const std::string& baseName) {
    std::string path = ExeDirUtf8() + "/lib" + baseName + SharedLibExt();
    if (access(path.c_str(), R_OK) != 0) return nullptr;
    LibHandle m = OpenLib(path);
    auto get = m ? (HzGetScriptRuntimeFn)FindSym(m, "HzGetScriptRuntime") : nullptr;
    const HzScriptRuntime* rt = get ? get(Api()) : nullptr;
    if (rt && rt->version == HZ_SCRIPT_API_VERSION && rt->language) {
        EmitLog(std::string("[CORE] Script runtime: ") + (rt->name ? rt->name : rt->language));
        return rt;
    }
    if (m) CloseLib(m);
    return nullptr;
}
#endif

static const HzScriptRuntime* RuntimeFor(const std::string& language) {
    auto it = g_runtimes.find(language);
    if (it != g_runtimes.end()) return it->second;
    static const std::map<std::string, std::string> files = {
        {"csharp", "HENGINEScriptCSharp"}, {"cpp", "HENGINEScriptCpp"}, {"java", "HENGINEScriptJava"}};
    auto f = files.find(language);
    const HzScriptRuntime* rt = f != files.end() ? LoadRuntime(f->second) : nullptr;
    if (rt && language != rt->language) rt = nullptr;
    g_runtimes[language] = rt;
    return rt;
}

static std::string LanguageOf(const std::string& label) {
    auto it = g_assetLang.find(label);
    return it != g_assetLang.end() ? it->second : kDefaultLanguage;
}

static std::string NoRuntime(const std::string& language) {
    if (language == "python")
        return "Python scripts are no longer supported: rewrite this script in C#, C++ or Java (+ New script)";
    return "No " + language + " script runtime is installed (HENGINEScript*.dll next to HENGINECore.exe)";
}

static void ScriptError(const std::string& eid, const std::string& phase, int line, const std::string& message, const std::string& asset) {
    std::string o = "{\"type\": \"script_error\", \"entity_id\": " + hzjson::Quote(eid) + ", \"phase\": " + hzjson::Quote(phase) +
                    ", \"line\": " + (line > 0 ? std::to_string(line) : std::string("null")) + ", \"message\": " + hzjson::Quote(message);
    if (!asset.empty()) o += ", \"asset\": " + hzjson::Quote(asset);
    Emit(o + "}");
}

// "script_status" for one asset ("asset") or legacy per-object script ("entity_id")
static void ReportStatus(const char* key, const std::string& name, const std::string& source, const std::string& language, size_t count) {
    const HzScriptRuntime* rt = RuntimeFor(language);
    std::string head = std::string("{\"type\": \"script_status\", \"") + key + "\": " + hzjson::Quote(name);
    if (!rt) {
        Emit(head + ", \"ok\": false, \"line\": null, \"message\": " + hzjson::Quote(NoRuntime(language)) + "}");
        return;
    }
    char err[1024] = {};
    int line = 0;
    if (!rt->Check || rt->Check(name.c_str(), source.c_str(), err, (int)sizeof err, &line))
        Emit(head + ", \"ok\": true, \"scripts\": " + std::to_string(count) + "}");
    else
        Emit(head + ", \"ok\": false, \"line\": " + (line > 0 ? std::to_string(line) : std::string("null")) + ", \"message\": " + hzjson::Quote(err) + "}");
}

static bool CreateInstance(const std::string& eid, const std::string& label, const std::string& src, Instance& out) {
    if (src.find_first_not_of(" \t\r\n") == std::string::npos) return false;
    std::string asset = label == eid ? "" : label;
    std::string language = label == eid ? kDefaultLanguage : LanguageOf(label);
    const HzScriptRuntime* rt = RuntimeFor(language);
    if (!rt || !rt->Create) { ScriptError(eid, "load", 0, NoRuntime(language), asset); return false; }
    char err[1024] = {};
    int line = 0;
    void* h = rt->Create(eid.c_str(), label.c_str(), src.c_str(), err, (int)sizeof err, &line);
    if (!h) { ScriptError(eid, "load", line, err, asset); return false; }
    out.eid = eid;
    out.label = label;
    out.src = src;
    out.tag = label == eid ? eid : eid + ":" + label;
    out.rt = rt;
    out.handle = h;
    return true;
}

// Hot reload: every live instance whose source changed switches to the new code; errors keep the old code running.
static void HotReload() {
    std::map<std::string, int> swapped;
    {
        GameLock lock(g_gameMutex);
        if (!g_playing) return;
        for (Instance& inst : g_instances) {
            const std::map<std::string, std::string>& store = inst.label == inst.eid ? g_objectScripts : g_assets;
            auto it = store.find(inst.label == inst.eid ? inst.eid : inst.label);
            if (it == store.end() || it->second == inst.src || !inst.rt->Reload) continue;
            char err[1024] = {};
            int line = 0;
            if (!inst.rt->Reload(inst.handle, it->second.c_str(), err, (int)sizeof err, &line)) {
                ScriptError(inst.eid, "load", line, err, inst.label == inst.eid ? "" : inst.label);
                continue;
            }
            inst.src = it->second;
            inst.updateOk = true;   // a script that crashed is revived by fixing it
            swapped[inst.label]++;
        }
    }
    for (auto& kv : swapped)
        EmitLog("[SCRIPT] Hot reloaded '" + kv.first + "' on " + std::to_string(kv.second) + " object" + (kv.second != 1 ? "s" : ""));
}

// ════════════════════════════════════════ the script API ════════════════════════════════════════

static int OutStr(const std::string& s, char* out, int cap) {
    if (out && cap > 0) {
        size_t n = std::min(s.size(), (size_t)cap - 1);
        std::memcpy(out, s.data(), n);
        out[n] = 0;
    }
    return (int)s.size();
}

static std::vector<std::string> AllEntityIds() {
    std::vector<std::string> ids;
    if (!g_vp.GetEntityCount || !g_vp.GetEntityId) return ids;
    int n = g_vp.GetEntityCount();
    for (int i = 0; i < n; ++i) {
        char buf[128] = {};
        if (g_vp.GetEntityId(i, buf, (int)sizeof buf)) ids.push_back(buf);
    }
    return ids;
}

static Body* DynBody(const char* id) {
    Body* b = g_physics.Find(id ? id : "");
    return b && b->dynamic ? b : nullptr;
}
static void Out3(V3 v, float* o) { o[0] = (float)v.x; o[1] = (float)v.y; o[2] = (float)v.z; }
static V3 In3(const float* v) { return {v[0], v[1], v[2]}; }

static void Api_Log(const char* tag, const char* message) {
    EmitLog(std::string("[") + (tag ? tag : "") + "] " + (message ? message : ""));
}
static int Api_ObjectExists(const char* id) {
    std::vector<std::string> ids = AllEntityIds();
    return std::find(ids.begin(), ids.end(), id ? id : "") != ids.end();
}
static int Api_ListObjects(char* out, int cap) {
    std::string s;
    for (const std::string& id : AllEntityIds()) s += (s.empty() ? "" : "\n") + id;
    return OutStr(s, out, cap);
}
static int Api_GetTransform(const char* id, float out9[9]) { return id && Api_ObjectExists(id) && GetEntityTransform(id, out9); }
static int Api_SetTransform(const char* id, const float in9[9]) {
    if (!id || !in9) return 0;
    SetEntityTransform(id, in9);
    return 1;
}
static int Api_HasBody(const char* id) { return g_physics.Find(id ? id : "") != nullptr; }
static int Api_GetVelocity(const char* id, float o[3]) {
    Body* b = g_physics.Find(id ? id : "");
    Out3(b ? b->v : V3{}, o);
    return b != nullptr;
}
static int Api_SetVelocity(const char* id, const float v[3]) { Body* b = DynBody(id); if (b) b->v = In3(v); return b != nullptr; }
static int Api_GetAngularVelocity(const char* id, float o[3]) {
    Body* b = g_physics.Find(id ? id : "");
    Out3(b ? b->w : V3{}, o);
    return b != nullptr;
}
static int Api_SetAngularVelocity(const char* id, const float v[3]) { Body* b = DynBody(id); if (b) b->w = In3(v); return b != nullptr; }
static int Api_AddForce(const char* id, const float f[3]) { Body* b = DynBody(id); if (b) b->force = b->force + In3(f); return b != nullptr; }
static int Api_AddImpulse(const char* id, const float j[3]) { Body* b = DynBody(id); if (b) b->v = b->v + In3(j) * b->invMass; return b != nullptr; }
static int Api_AddTorque(const char* id, const float t[3]) { Body* b = DynBody(id); if (b) b->torque = b->torque + In3(t); return b != nullptr; }
static int Api_GetPhysicsEnabled(const char* id) { Body* b = g_physics.Find(id ? id : ""); return b && b->enabled; }
static int Api_SetPhysicsEnabled(const char* id, int on) {
    Body* b = g_physics.Find(id ? id : "");
    if (!b) return 0;
    b->enabled = on != 0;
    b->haveWritten = false;
    return 1;
}
static int Api_GetCollisions(const char* id, char* out, int cap) {
    std::string me = id ? id : "", s;
    for (const auto& c : g_physics.collisions) {
        std::string other;
        if (c.first == me) other = c.second.empty() ? "ground" : c.second;
        else if (c.second == me) other = c.first;
        else continue;
        s += (s.empty() ? "" : "\n") + other;
    }
    return OutStr(s, out, cap);
}
static int Api_KeyDown(const char* name) { GameLock l(g_gameMutex); return g_input.down.count(Upper(name ? name : "")) != 0; }
static int Api_KeyPressed(const char* name) { GameLock l(g_gameMutex); return g_input.just.count(Upper(name ? name : "")) != 0; }
static void Api_MouseDelta(float o[2]) { GameLock l(g_gameMutex); o[0] = (float)g_input.dx; o[1] = (float)g_input.dy; }
static void Api_MousePos(float o[2]) { GameLock l(g_gameMutex); o[0] = (float)g_input.pos.x; o[1] = (float)g_input.pos.y; }
static int Api_MouseButton(int n) { GameLock l(g_gameMutex); return n >= 0 && n < 3 && g_input.btn[n]; }
static float Api_Scroll() { GameLock l(g_gameMutex); return (float)g_input.scroll; }
static void Api_LockCursor(int on) {
    GameLock l(g_gameMutex);
    g_input.wantLock = on != 0;
    if (!on) ReleaseCursor();
}
static double Api_Time() { return g_time; }
static long long Api_Frame() { return g_frame; }
static float Api_DeltaTime() { return g_dt; }

// ── VFX ──
static std::string VfxId(const char* nameOrId) {
    std::string s = nameOrId ? nameOrId : "";
    std::lock_guard<std::mutex> lock(g_scene.mutex);
    auto it = g_scene.vfxIdByName.find(s);
    return it != g_scene.vfxIdByName.end() ? it->second : s;
}
static bool VfxSettings(const std::string& id, Value& out) {
    std::lock_guard<std::mutex> lock(g_scene.mutex);
    auto it = g_scene.vfxSettings.find(id);
    if (it == g_scene.vfxSettings.end()) return false;
    out = it->second;
    return true;
}
static void SetMember(Value& obj, const std::string& key, const Value& v) {
    if (!obj.IsObject()) { obj = Value(); obj.type = Value::Object; }
    for (auto& kv : obj.obj) if (kv.first == key) { kv.second = v; return; }
    obj.obj.push_back({key, v});
}
static Value NumV(double n) { Value v; v.type = Value::Number; v.n = n; return v; }
static Value BoolV(bool b) { Value v; v.type = Value::Bool; v.b = b; return v; }
static Value StrV(const std::string& s) { Value v; v.type = Value::String; v.s = s; return v; }
static std::string Dump(const Value& v) {
    switch (v.type) {
    case Value::Null: return "null";
    case Value::Bool: return v.b ? "true" : "false";
    case Value::Number: return Num(v.n);
    case Value::String: return hzjson::Quote(v.s);
    case Value::Array: { std::string s = "["; for (size_t i = 0; i < v.arr.size(); ++i) s += (i ? ", " : "") + Dump(v.arr[i]); return s + "]"; }
    case Value::Object: {
        std::string s = "{";
        for (size_t i = 0; i < v.obj.size(); ++i) s += (i ? ", " : "") + hzjson::Quote(v.obj[i].first) + ": " + Dump(v.obj[i].second);
        return s + "}";
    }
    }
    return "null";
}

static int Api_VfxStrike(const char* nameOrId) {
    if (!g_vp.VfxStrike) return 0;
    g_vp.VfxStrike(VfxId(nameOrId).c_str());
    return 1;
}
static int Api_VfxSet(const char* nameOrId, const char* json) {
    Value d;
    if (!VfxSettings(VfxId(nameOrId), d)) return 0;
    Value kw;
    std::string perr;
    if (!hzjson::Parse(json ? json : "{}", kw, &perr) || !kw.IsObject()) { EmitLog("[SCRIPT] vfx_set: settings are not a JSON object"); return 0; }
    static const char* kinds[] = {"Lightning", "Fire", "Water", "Wind"};
    static const std::map<std::string, int> modes = {{"Strike", 0}, {"Surround", 1}, {"Dynamic", 2}, {"Statical", 3}, {"Strand", 4}};
    bool allKnown = true;
    for (const auto& kv : kw.obj) {
        const std::string& k = kv.first;
        const Value& v = kv.second;
        if (k == "kind") {
            int kind = 1;
            if (v.type == Value::String) { for (int i = 0; i < 4; ++i) if (v.s == kinds[i]) kind = i + 1; }
            else kind = v.Int(1);
            SetMember(d, "kind", NumV(kind));
        } else if (k == "mode") {
            int mode = 1;
            if (v.type == Value::String) { auto it = modes.find(v.s); mode = it != modes.end() ? it->second : 1; }
            else mode = v.Int(1);
            SetMember(d, "mode", NumV(mode));
        } else if (k == "target") {
            SetMember(d, "target", StrV(v.type == Value::Null ? "" : v.Str("")));
        } else if (k == "player" || k == "source") {
            SetMember(d, "source", StrV(v.type == Value::Null ? "" : v.Str("")));
        } else if (k == "surround_player" || k == "aura") {
            SetMember(d, "aura", BoolV(v.Truthy(false)));
        } else if (k == "color") {
            Value c; c.type = Value::Array;
            for (int i = 0; i < 3; ++i) c.arr.push_back(NumV(v.IsArray() && (size_t)i < v.arr.size() ? v.arr[i].Num(1) : 1.0));
            SetMember(d, "color", c);
        } else if (k == "intensity" || k == "size" || k == "speed" || k == "rate" || k == "inner_glow" || k == "outer_glow") {
            SetMember(d, k, NumV(v.Num(0)));
        } else if (k == "playing") {
            SetMember(d, "playing", BoolV(v.Truthy(false)));
        } else {
            EmitLog("[SCRIPT] vfx_set: unknown setting '" + k + "'");
            allKnown = false;
        }
    }
    PushVfx(d);
    return allKnown ? 1 : 0;
}
static int Api_VfxGet(const char* nameOrId, char* out, int cap) {
    Value d;
    if (!VfxSettings(VfxId(nameOrId), d)) return 0;
    return OutStr(Dump(d), out, cap);
}

static const HzScriptApi* Api() {
    static HzScriptApi api = [] {
        HzScriptApi a{};
        a.version = HZ_SCRIPT_API_VERSION;
        a.Log = Api_Log;
        a.ObjectExists = Api_ObjectExists;
        a.ListObjects = Api_ListObjects;
        a.GetTransform = Api_GetTransform;
        a.SetTransform = Api_SetTransform;
        a.HasBody = Api_HasBody;
        a.GetVelocity = Api_GetVelocity;
        a.SetVelocity = Api_SetVelocity;
        a.GetAngularVelocity = Api_GetAngularVelocity;
        a.SetAngularVelocity = Api_SetAngularVelocity;
        a.AddForce = Api_AddForce;
        a.AddImpulse = Api_AddImpulse;
        a.AddTorque = Api_AddTorque;
        a.GetPhysicsEnabled = Api_GetPhysicsEnabled;
        a.SetPhysicsEnabled = Api_SetPhysicsEnabled;
        a.GetCollisions = Api_GetCollisions;
        a.KeyDown = Api_KeyDown;
        a.KeyPressed = Api_KeyPressed;
        a.MouseDelta = Api_MouseDelta;
        a.MousePos = Api_MousePos;
        a.MouseButton = Api_MouseButton;
        a.Scroll = Api_Scroll;
        a.LockCursor = Api_LockCursor;
        a.Time = Api_Time;
        a.Frame = Api_Frame;
        a.DeltaTime = Api_DeltaTime;
        a.VfxStrike = Api_VfxStrike;
        a.VfxSet = Api_VfxSet;
        a.VfxGet = Api_VfxGet;
        return a;
    }();
    return &api;
}

// ════════════════════════════════════════ Play / Stop / the loop ════════════════════════════════════════

bool GamePlaying() { return g_playing; }

bool GameSnapshotTransform(const std::string& id, float out[9]) {
    if (!g_playing) return false;
    GameLock lock(g_gameMutex);
    auto it = g_snapshot.find(id);
    if (it == g_snapshot.end() || it->second.size() != 9) return false;
    std::memcpy(out, it->second.data(), 9 * sizeof(float));
    return true;
}

void PlayCameraToggle(bool ctrlAlt) {
    double now = NowSeconds();
    bool fresh = now - g_camToggleT > 0.6;
    g_camToggleT = now;   // refreshed by every attempt: auto-repeat and the several delivery paths can't double-fire it
    if (!fresh) { EmitLog("[GAME] Numpad 0 ignored (debounce)"); return; }
    if (!g_vp.SetCameraView || !g_vp.GetCameraView) { EmitLog("[GAME] Numpad 0: viewport DLL has no camera-view API"); return; }
    if (ctrlAlt) {
        StateLock lock(g_stateMutex);
        CameraKey(true, true);
        return;
    }
    int before = g_vp.GetCameraView(), after = g_vp.SetCameraView(2);
    EmitLog("[GAME] Camera view " + std::to_string(before) + " -> " + std::to_string(after) +
            (before == after ? "  (unchanged: no scene camera / CameraNode hidden?)" : ""));
    CameraPoll();
}

// the physical Ctrl+P chord, edge-triggered, while one of our windows has the foreground: Stop must work whatever path keys take
static bool CtrlPEdge() {
    if (!OwnWindowForeground()) { g_ctrlPPrev = false; return false; }
    bool down = ChordDown('P') && (ChordDown(VK_CONTROL) || ChordDown(VK_LCONTROL) || ChordDown(VK_RCONTROL));
    bool edge = down && !g_ctrlPPrev;
    g_ctrlPPrev = down;
    return edge;
}

static bool Numpad0Edge() {
    if (!OwnWindowForeground()) { g_np0Prev = false; return false; }
    bool emu;
    { StateLock lock(g_stateMutex); emu = g_state.emulateNumpad; }
    bool down = ChordDown(VK_NUMPAD0) || (emu && ChordDown('0') && !(ChordDown(VK_CONTROL) || ChordDown(VK_SHIFT) || ChordDown(VK_MENU)));
    bool edge = down && !g_np0Prev;
    g_np0Prev = down;
    return edge;
}

static void GameStop();

static void GameLoop() {
    {
        GameLock lock(g_gameMutex);
        for (Instance& inst : g_instances) {   // Start()
            if (!inst.rt->Start) continue;
            char err[1024] = {};
            int line = 0;
            if (!inst.rt->Start(inst.handle, err, (int)sizeof err, &line)) {
                ScriptError(inst.eid, "start", line, err, inst.label == inst.eid ? "" : inst.label);
                inst.updateOk = false;
            }
        }
    }
    double nxt = NowSeconds(), lastReport = 0.0;
    while (g_playing) {
        double now = NowSeconds();
        int steps = 0;
        double spd0 = g_physics.TimeSpeed();
        {
            GameLock lock(g_gameMutex);
            PollInput(spd0 == 0.0);
        }
        while (nxt <= now && steps < 5 && g_playing) {   // fixed timestep, at most 5 catch-up steps
            double spd;
            {
                GameLock lock(g_gameMutex);
                BeginFrame();
                spd = g_physics.TimeSpeed();   // the Time object: slow motion, pause, rewind
                g_dt = (float)(GAME_DT * spd);
                for (Instance& inst : g_instances) {
                    if (!inst.updateOk || spd <= 0.0 || !inst.rt->Update) continue;
                    char err[1024] = {};
                    int line = 0;
                    if (!inst.rt->Update(inst.handle, g_dt, err, (int)sizeof err, &line)) {
                        ScriptError(inst.eid, "update", line, err, inst.label == inst.eid ? "" : inst.label);
                        inst.updateOk = false;
                    }
                }
                g_physics.Step(GAME_DT, spd);   // the live world moves after the scripts, every tick
                g_input.just.clear();
            }
            g_time += GAME_DT * std::max(spd, 0.0);
            g_frame++;
            nxt += GAME_DT;
            steps++;
        }
        if (steps == 5 && nxt < now) nxt = now;   // far behind (breakpoint, hitch): drop time instead of spiralling
        if (CtrlPEdge()) {
            EmitLog("[GAME] Ctrl+P stop (polled)");
            GameStop();
            break;
        }
        if (Numpad0Edge()) {
            EmitLog("[GAME] Numpad 0 (polled)");
            PlayCameraToggle(ChordDown(VK_CONTROL) && ChordDown(VK_MENU));
        }
        if (now - lastReport >= 0.25) {   // keep the inspector in sync with the selected object
            lastReport = now;
            {
                StateLock lock(g_stateMutex);
                if (!g_state.selected.empty()) EmitEntityTransform("transform_update", g_state.selected);
            }
            Emit("{\"type\": \"play_state\", \"playing\": true, \"time\": " + Round(g_time, 3) + ", \"frame\": " + std::to_string(g_frame) + "}");
        }
        double wait = std::max(0.0, std::min(nxt - NowSeconds(), 0.01));
        if (wait > 0) std::this_thread::sleep_for(std::chrono::duration<double>(wait));
    }
    GameLock lock(g_gameMutex);
    ReleaseCursor();
    for (Instance& inst : g_instances)
        if (inst.rt->Destroy) inst.rt->Destroy(inst.handle);
    g_instances.clear();
}

static void GamePlay() {
    if (g_playing || !g_vp.Loaded()) return;
    if (g_gameThread) {   // the previous loop has ended (or is finishing a Stop it made itself)
        if (g_gameThread->joinable()) g_gameThread->join();
        delete g_gameThread;
        g_gameThread = nullptr;
    }
    std::vector<std::string> ids = AllEntityIds();
    size_t scripts = 0, bodies = 0;
    {
        GameLock lock(g_gameMutex);
        g_ctrlHeld = false;   // no stale modifier from before play started
        // Ctrl+P / Numpad 0 may still be held (Ctrl+P is also what STARTS play): the polls only fire on a fresh press
        g_ctrlPPrev = g_np0Prev = true;
        EmitLog("[GAME] Play: " + std::to_string(g_assets.size()) + " script asset(s), " + std::to_string(ids.size()) + " object(s)");
        g_snapshot.clear();
        for (const std::string& id : ids) {
            std::vector<float> t(9);
            GetEntityTransform(id, t.data());
            g_snapshot[id] = t;
        }
        ReleaseCursor();
        g_input = GameInput();
        g_time = 0.0;
        g_frame = 0;
        g_dt = (float)GAME_DT;
        g_physics.Start(std::set<std::string>(ids.begin(), ids.end()));
        g_instances.clear();
        for (const std::string& eid : ids) {   // shared assets first, in attach order
            auto at = g_attach.find(eid);
            if (at == g_attach.end()) continue;
            for (const std::string& name : at->second) {
                auto src = g_assets.find(name);
                Instance inst;
                if (CreateInstance(eid, name, src != g_assets.end() ? src->second : "", inst)) g_instances.push_back(inst);
            }
        }
        for (const auto& kv : g_objectScripts) {   // legacy per-object sources run last
            if (std::find(ids.begin(), ids.end(), kv.first) == ids.end()) continue;
            Instance inst;
            if (CreateInstance(kv.first, kv.first, kv.second, inst)) g_instances.push_back(inst);
        }
        scripts = g_instances.size();
        bodies = g_physics.BodyCount();
        g_playing = true;
    }
    {
        StateLock lock(g_stateMutex);
        g_state.playing = true;
    }
    Emit("{\"type\": \"play_state\", \"playing\": true, \"time\": 0.0, \"frame\": 0, \"scripts\": " + std::to_string(scripts) +
         ", \"bodies\": " + std::to_string(bodies) + "}");
    g_gameThread = new std::thread(GameLoop);
    g_gameThreadId = g_gameThread->get_id();
}

static void GameStop() {
    if (!g_playing.exchange(false)) {   // one Stop wins when the loop's Ctrl+P and the editor's ipc_stop race
        GameLock lock(g_gameMutex);
        ReleaseCursor();   // whatever happened, the editor never keeps a locked cursor
        return;
    }
    {
        GameLock lock(g_gameMutex);
        ReleaseCursor();
    }
    // the loop finishes its tick and destroys the script instances; a Stop made by the loop itself (Ctrl+P) can't wait for it
    if (g_gameThread && std::this_thread::get_id() != g_gameThreadId && g_gameThread->joinable()) g_gameThread->join();
    std::map<std::string, std::vector<float>> snap;
    {
        GameLock lock(g_gameMutex);
        g_physics.Clear();
        snap.swap(g_snapshot);
    }
    for (const auto& kv : snap) SetEntityTransform(kv.first, kv.second.data());
    std::string sel;
    {
        StateLock lock(g_stateMutex);
        g_state.playing = false;
        sel = g_state.selected;
    }
    Emit("{\"type\": \"play_state\", \"playing\": false, \"time\": " + Round(g_time, 3) + ", \"frame\": " + std::to_string(g_frame) + "}");
    auto it = snap.find(sel);
    if (it != snap.end()) {
        const std::vector<float>& o = it->second;
        Emit("{\"type\": \"transform_update\", \"entity_id\": " + hzjson::Quote(sel) + ", \"px\": " + Num(o[0]) + ", \"py\": " + Num(o[1]) +
             ", \"pz\": " + Num(o[2]) + ", \"rx\": " + Num(o[3]) + ", \"ry\": " + Num(o[4]) + ", \"rz\": " + Num(o[5]) +
             ", \"sx\": " + Num(o[6]) + ", \"sy\": " + Num(o[7]) + ", \"sz\": " + Num(o[8]) + "}");
    }
}

bool GameWindowInput(UINT msg, WPARAM wp, LPARAM lp, LRESULT& result) {
    if (!g_playing) return false;
    int vk = (int)wp;
    bool ctrlKey = vk == VK_CONTROL || vk == VK_LCONTROL || vk == VK_RCONTROL;
    if (msg == WM_KEYUP) {
        if (ctrlKey) g_ctrlHeld = false;
        GameKey(GameVkName(vk), false);
        return true;
    }
    if (msg == WM_KEYDOWN) {   // input for scripts
        if (ctrlKey) g_ctrlHeld = true;
        if (vk == 'P') {   // Ctrl+P stops the game (the editor's GAME playback toggle); either Ctrl key counts
            bool ctrl = g_ctrlHeld || KeyDown(VK_CONTROL) || KeyDown(VK_LCONTROL) || KeyDown(VK_RCONTROL);
            EmitLog(std::string("[GAME] P pressed in viewport (ctrl=") + (ctrl ? "True" : "False") + ")");
            if (ctrl) {
                Emit("{\"type\": \"editor_shortcut\", \"key\": \"P\", \"shift\": false, \"ctrl\": true, \"alt\": false}");
                return true;
            }
        }
        if (vk == VK_NUMPAD0 || (vk == '0' && g_state.emulateNumpad)) {   // Numpad 0 toggles the camera view (Ctrl+Alt: camera to view)
            if (!((lp >> 30) & 1)) PlayCameraToggle(KeyDown(VK_CONTROL) && KeyDown(VK_MENU));   // not on auto-repeat
            return true;
        }
        GameKey(GameVkName(vk), true);
        return true;
    }
    if (msg == WM_SETCURSOR && LOWORD(lp) == HTCLIENT) {
        GameLock lock(g_gameMutex);
        if (g_input.locked) {   // input.lock_cursor(True): no cursor
#ifdef _WIN32
            SetCursor(nullptr);
#endif
            result = 1;
            return true;
        }
        return false;
    }
    if (msg == WM_MOUSEWHEEL) {   // input.scroll() for scripts; the wheel still navigates
        GameLock lock(g_gameMutex);
        g_input.wheel += GET_WHEEL_DELTA_WPARAM(wp) / 120.0;
    }
    return false;
}

// ════════════════════════════════════════ commands ════════════════════════════════════════

void RegisterGameCommands() {
    Register("ipc_set_game_physics", [](const Value& m) {   // the PHYSICS settings of every object, for GAME play's live world
        GameLock lock(g_gameMutex);
        g_physics.Configure(m.DataOrSelf());
    });
    Register("ipc_play", [](const Value&) { GamePlay(); });
    Register("ipc_stop", [](const Value&) { GameStop(); });
    Register("ipc_play_key", [](const Value& m) {   // keys forwarded by the editor window (it has keyboard focus more often)
        if (g_playing) GameKey(Upper(m.Str("key", "")), m.Truthy("down", false));
    });

    // {"assets": {name: source}, "languages": {name: "csharp" | "cpp" | "java"}?}: replaces the whole standalone-script table.
    // Empty sources delete. Every asset is checked now and reported per asset; a running game switches to the edited code.
    Register("ipc_set_script_assets", [](const Value& m) {
        const Value& p = m.DataOrSelf();
        std::vector<std::pair<std::string, std::string>> check;
        {
            GameLock lock(g_gameMutex);
            g_assets.clear();
            g_assetLang.clear();
            const Value& assets = p["assets"];
            if (assets.IsObject())
                for (const auto& kv : assets.obj)
                    if (!kv.first.empty() && kv.second.type == Value::String && kv.second.s.find_first_not_of(" \t\r\n") != std::string::npos)
                        g_assets[kv.first] = kv.second.s;
            const Value& langs = p["languages"];
            if (langs.IsObject())
                for (const auto& kv : langs.obj)
                    if (kv.second.type == Value::String && !kv.second.s.empty()) g_assetLang[kv.first] = kv.second.s;
            for (const auto& kv : g_assets) check.push_back(kv);
        }
        for (const auto& kv : check) ReportStatus("asset", kv.first, kv.second, LanguageOf(kv.first), check.size());
        if (g_playing) HotReload();
    });
    Register("ipc_attach_script", [](const Value& m) {   // {"entity_id", "scripts": [asset names]}: replaces what it runs (empty clears)
        const Value& p = m.DataOrSelf();
        std::string eid = p.Str("entity_id", "");
        std::vector<std::string> names;
        const Value& s = p["scripts"];
        if (s.IsArray())
            for (const Value& n : s.arr)
                if (n.type == Value::String && !n.s.empty()) names.push_back(n.s);
        GameLock lock(g_gameMutex);
        if (eid.empty()) return;
        if (names.empty()) g_attach.erase(eid);
        else g_attach[eid] = names;
    });
    Register("ipc_set_script", [](const Value& m) {   // legacy {"entity_id", "source"}: stored for the next Play, checked now
        const Value& p = m.DataOrSelf();
        std::string eid = p.Str("entity_id", ""), src = p.Str("source", "");
        size_t count;
        {
            GameLock lock(g_gameMutex);
            if (src.find_first_not_of(" \t\r\n") != std::string::npos) g_objectScripts[eid] = src;
            else g_objectScripts.erase(eid);
            count = g_objectScripts.size();
        }
        if (src.find_first_not_of(" \t\r\n") != std::string::npos) ReportStatus("entity_id", eid, src, kDefaultLanguage, count);
        else Emit("{\"type\": \"script_status\", \"entity_id\": " + hzjson::Quote(eid) + ", \"ok\": true, \"scripts\": " + std::to_string(count) + "}");
        if (g_playing) HotReload();
    });
    // the editor's scripting console: C# (Roslyn scripting) over the scene snapshot; the result is an "editor_script_result"
    Register("ipc_run_editor_script", [](const Value& m) {
        const Value& d = m.DataOrSelf();
        std::string mode = d.Str("mode", "exec");
        const HzScriptRuntime* rt = RuntimeFor("csharp");
        if (!rt || !rt->EditorScript || !rt->EditorScriptResult) {
            Emit("{\"type\": \"editor_script_result\", \"ok\": false, \"ops\": [], \"output\": \"\", \"mode\": " + hzjson::Quote(mode) +
                 ", \"error\": \"The scripting console needs the C# script runtime (HENGINEScriptCSharp.dll and csharp\\\\ next to HENGINECore.exe)\"}");
            return;
        }
        int n = rt->EditorScript(d.Str("source", "").c_str(), Dump(d["scene"]).c_str(), mode.c_str());
        std::string out((size_t)std::max(n, 0) + 1, '\0');
        rt->EditorScriptResult(out.data(), (int)out.size());
        out.resize((size_t)std::max(n, 0));
        Emit(out);
    });
    Register("ipc_pyrelume_export", [](const Value&) { EmitLog("[CORE] Pyrelume bundles are Python-only; HENGINE Core runs C#, C++ and Java scripts"); });
    Register("ipc_pyrelume_load", [](const Value&) { EmitLog("[CORE] Pyrelume bundles are Python-only; HENGINE Core runs C#, C++ and Java scripts"); });
}

}  // namespace hz
