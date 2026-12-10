// HENGINE Core - the C# script runtime (HENGINEScriptCSharp.dll / libHENGINEScriptCSharp.so / .dylib), the native half.
//
// HENGINECore loads every HENGINEScript* runtime next to it and calls HzGetScriptRuntime (hz_script_api.h). This one starts
// .NET in the engine process through hostfxr (the installed .NET 8+ runtime), loads csharp/HENGINE.Scripting.dll and lets
// its Bridge.Init fill in the runtime table: Roslyn compiles each script, and the script calls back into the engine through
// the same HzScriptApi table. Everything after Init is managed code; this file only gets .NET running.
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#else
#include <dirent.h>
#include <dlfcn.h>
#include <limits.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

#include <cctype>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

#include "../engine-host/hz_script_api.h"

namespace {

#ifdef _WIN32
using char_t = wchar_t;
#define HZ_CALL_CDECL __cdecl
#define HZ_CALL_STDCALL __stdcall
#define HZ_EXPORT __declspec(dllexport)
#else
using char_t = char;
#define HZ_CALL_CDECL
#define HZ_CALL_STDCALL
#define HZ_EXPORT __attribute__((visibility("default")))
#endif

// hostfxr (from the .NET hosting headers; declared here so nothing but the installed runtime is needed)
using hostfxr_handle = void*;
using hostfxr_initialize_for_runtime_config_fn = int(HZ_CALL_CDECL*)(const char_t* runtimeConfigPath, const void* parameters, hostfxr_handle* handle);
using hostfxr_get_runtime_delegate_fn = int(HZ_CALL_CDECL*)(hostfxr_handle handle, int type, void** delegate);
using hostfxr_close_fn = int(HZ_CALL_CDECL*)(hostfxr_handle handle);
using load_assembly_and_get_function_pointer_fn = int(HZ_CALL_STDCALL*)(const char_t* assemblyPath, const char_t* typeName, const char_t* methodName,
                                                                        const char_t* delegateTypeName, void* reserved, void** delegate);
const int hdt_load_assembly_and_get_function_pointer = 5;
const char_t* const UNMANAGEDCALLERSONLY_METHOD = (const char_t*)-1;

// Bridge.Init(const HzScriptApi* api, HzScriptRuntime* runtime): fills the runtime's functions, 1 on success
using ManagedInitFn = int(HZ_CALL_STDCALL*)(const HzScriptApi* api, HzScriptRuntime* runtime);

HzScriptRuntime g_runtime{};
const HzScriptApi* g_api = nullptr;

void Log(const std::string& message) {
    if (g_api && g_api->Log) g_api->Log("C#", message.c_str());
}

std::string Hex(int rc) {
    char buf[16];
    std::snprintf(buf, sizeof buf, "0x%08X", (unsigned)rc);
    return buf;
}

#ifdef _WIN32

std::string Narrow(const std::wstring& w) {
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s((size_t)n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), s.data(), n, nullptr, nullptr);
    return s;
}

std::wstring ModuleDir() {
    HMODULE self = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)&ModuleDir, &self);
    wchar_t path[MAX_PATH] = {};
    GetModuleFileNameW(self, path, MAX_PATH);
    std::wstring dir = path;
    return dir.substr(0, dir.find_last_of(L"\\/") + 1);
}

// "10.0.12" > "8.0.31": numeric, part by part
bool VersionLess(const std::wstring& a, const std::wstring& b) {
    size_t i = 0, j = 0;
    while (i < a.size() || j < b.size()) {
        long x = 0, y = 0;
        while (i < a.size() && iswdigit(a[i])) x = x * 10 + (a[i++] - L'0');
        while (j < b.size() && iswdigit(b[j])) y = y * 10 + (b[j++] - L'0');
        if (x != y) return x < y;
        while (i < a.size() && !iswdigit(a[i])) ++i;
        while (j < b.size() && !iswdigit(b[j])) ++j;
    }
    return false;
}

// the newest host\fxr\<version>\hostfxr.dll of the installed .NET
std::wstring FindHostFxr() {
    std::vector<std::wstring> roots;
    wchar_t env[MAX_PATH] = {};
    if (GetEnvironmentVariableW(L"DOTNET_ROOT", env, MAX_PATH)) roots.push_back(env);
    wchar_t pf[MAX_PATH] = {};
    if (GetEnvironmentVariableW(L"ProgramFiles", pf, MAX_PATH)) roots.push_back(std::wstring(pf) + L"\\dotnet");
    roots.push_back(L"C:\\Program Files\\dotnet");
    for (const std::wstring& root : roots) {
        std::wstring fxr = root + L"\\host\\fxr\\";
        WIN32_FIND_DATAW fd;
        HANDLE f = FindFirstFileW((fxr + L"*").c_str(), &fd);
        if (f == INVALID_HANDLE_VALUE) continue;
        std::wstring best;
        do {
            if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) && fd.cFileName[0] != L'.' &&
                GetFileAttributesW((fxr + fd.cFileName + L"\\hostfxr.dll").c_str()) != INVALID_FILE_ATTRIBUTES &&
                (best.empty() || VersionLess(best, fd.cFileName)))
                best = fd.cFileName;
        } while (FindNextFileW(f, &fd));
        FindClose(f);
        if (!best.empty()) return fxr + best + L"\\hostfxr.dll";
    }
    return {};
}

bool StartDotNet() {
    std::wstring fxrPath = FindHostFxr();
    if (fxrPath.empty()) { Log("C# scripts need the .NET 8 (or newer) runtime: no hostfxr.dll found (install .NET or set DOTNET_ROOT)"); return false; }
    HMODULE fxr = LoadLibraryW(fxrPath.c_str());
    if (!fxr) { Log("could not load " + Narrow(fxrPath)); return false; }
    auto init = (hostfxr_initialize_for_runtime_config_fn)GetProcAddress(fxr, "hostfxr_initialize_for_runtime_config");
    auto getDelegate = (hostfxr_get_runtime_delegate_fn)GetProcAddress(fxr, "hostfxr_get_runtime_delegate");
    auto close = (hostfxr_close_fn)GetProcAddress(fxr, "hostfxr_close");
    if (!init || !getDelegate || !close) { Log(Narrow(fxrPath) + " is too old to host .NET in-process"); return false; }

    std::wstring dir = ModuleDir() + L"csharp\\";
    std::wstring config = dir + L"HENGINE.Scripting.runtimeconfig.json", assembly = dir + L"HENGINE.Scripting.dll";
    if (GetFileAttributesW(assembly.c_str()) == INVALID_FILE_ATTRIBUTES) { Log("missing " + Narrow(assembly)); return false; }

    hostfxr_handle h = nullptr;
    int rc = init(config.c_str(), nullptr, &h);
    if (rc < 0 || !h) { Log("could not start .NET (" + Hex(rc) + ") from " + Narrow(config)); if (h) close(h); return false; }
    void* loadFn = nullptr;
    rc = getDelegate(h, hdt_load_assembly_and_get_function_pointer, &loadFn);
    close(h);
    if (rc < 0 || !loadFn) { Log("could not get the .NET loader (" + Hex(rc) + ")"); return false; }

    void* initFn = nullptr;
    rc = ((load_assembly_and_get_function_pointer_fn)loadFn)(assembly.c_str(), L"HENGINE.Scripting.Bridge, HENGINE.Scripting", L"Init",
                                                             UNMANAGEDCALLERSONLY_METHOD, nullptr, &initFn);
    if (rc < 0 || !initFn) { Log("could not load HENGINE.Scripting.Bridge.Init (" + Hex(rc) + ")"); return false; }
    return ((ManagedInitFn)initFn)(g_api, &g_runtime) == 1;
}

#else  // Linux / macOS

bool FileExists(const std::string& p) {
    struct stat st{};
    return stat(p.c_str(), &st) == 0 && S_ISREG(st.st_mode);
}

std::string ModuleDir() {
    Dl_info info{};
    if (dladdr((void*)&ModuleDir, &info) && info.dli_fname) {
        char real[PATH_MAX] = {};
        std::string p = realpath(info.dli_fname, real) ? real : info.dli_fname;
        size_t slash = p.find_last_of('/');
        if (slash != std::string::npos) return p.substr(0, slash + 1);
    }
    return "./";
}

bool VersionLess(const std::string& a, const std::string& b) {
    size_t i = 0, j = 0;
    while (i < a.size() || j < b.size()) {
        long x = 0, y = 0;
        while (i < a.size() && std::isdigit((unsigned char)a[i])) x = x * 10 + (a[i++] - '0');
        while (j < b.size() && std::isdigit((unsigned char)b[j])) y = y * 10 + (b[j++] - '0');
        if (x != y) return x < y;
        while (i < a.size() && !std::isdigit((unsigned char)a[i])) ++i;
        while (j < b.size() && !std::isdigit((unsigned char)b[j])) ++j;
    }
    return false;
}

std::string FindHostFxr() {
#if defined(__APPLE__)
    const char* libName = "libhostfxr.dylib";
#else
    const char* libName = "libhostfxr.so";
#endif
    std::vector<std::string> roots;
    if (const char* env = std::getenv("DOTNET_ROOT"); env && *env) roots.push_back(env);
    // Resolve `dotnet` on PATH (handles symlinks like /usr/bin/dotnet -> /usr/share/dotnet/dotnet)
    if (const char* pathEnv = std::getenv("PATH")) {
        std::string pe = pathEnv;
        for (size_t a = 0; a <= pe.size();) {
            size_t b = pe.find(':', a);
            if (b == std::string::npos) b = pe.size();
            std::string dir = pe.substr(a, b - a);
            if (!dir.empty()) {
                std::string cand = dir + "/dotnet";
                if (access(cand.c_str(), X_OK) == 0) {
                    char real[PATH_MAX] = {};
                    std::string resolved = realpath(cand.c_str(), real) ? real : cand;
                    size_t sl = resolved.find_last_of('/');
                    if (sl != std::string::npos) roots.push_back(resolved.substr(0, sl));
                }
            }
            a = b + 1;
        }
    }
    if (const char* home = std::getenv("HOME"); home && *home) roots.push_back(std::string(home) + "/.dotnet");
#if defined(__APPLE__)
    roots.push_back("/usr/local/share/dotnet");
    roots.push_back("/opt/homebrew/share/dotnet");
#else
    roots.push_back("/usr/share/dotnet");
    roots.push_back("/usr/lib/dotnet");
    roots.push_back("/usr/local/share/dotnet");
#endif
    for (const std::string& root : roots) {
        std::string fxr = root + "/host/fxr/";
        DIR* d = opendir(fxr.c_str());
        if (!d) continue;
        std::string best;
        while (struct dirent* e = readdir(d)) {
            if (e->d_name[0] == '.') continue;
            std::string cand = fxr + e->d_name + "/" + libName;
            if (FileExists(cand) && (best.empty() || VersionLess(best, e->d_name))) best = e->d_name;
        }
        closedir(d);
        if (!best.empty()) return fxr + best + "/" + libName;
    }
    return {};
}

bool StartDotNet() {
    std::string fxrPath = FindHostFxr();
    if (fxrPath.empty()) { Log("C# scripts need the .NET 8 (or newer) runtime: no libhostfxr found (install .NET or set DOTNET_ROOT)"); return false; }
    void* fxr = dlopen(fxrPath.c_str(), RTLD_NOW | RTLD_LOCAL);
    if (!fxr) { Log("could not load " + fxrPath); return false; }
    auto init = (hostfxr_initialize_for_runtime_config_fn)dlsym(fxr, "hostfxr_initialize_for_runtime_config");
    auto getDelegate = (hostfxr_get_runtime_delegate_fn)dlsym(fxr, "hostfxr_get_runtime_delegate");
    auto close = (hostfxr_close_fn)dlsym(fxr, "hostfxr_close");
    if (!init || !getDelegate || !close) { Log(fxrPath + " is too old to host .NET in-process"); return false; }

    std::string dir = ModuleDir() + "csharp/";
    std::string config = dir + "HENGINE.Scripting.runtimeconfig.json", assembly = dir + "HENGINE.Scripting.dll";
    if (!FileExists(assembly)) { Log("missing " + assembly); return false; }

    hostfxr_handle h = nullptr;
    int rc = init(config.c_str(), nullptr, &h);
    if (rc < 0 || !h) { Log("could not start .NET (" + Hex(rc) + ") from " + config); if (h) close(h); return false; }
    void* loadFn = nullptr;
    rc = getDelegate(h, hdt_load_assembly_and_get_function_pointer, &loadFn);
    close(h);
    if (rc < 0 || !loadFn) { Log("could not get the .NET loader (" + Hex(rc) + ")"); return false; }

    void* initFn = nullptr;
    rc = ((load_assembly_and_get_function_pointer_fn)loadFn)(assembly.c_str(), "HENGINE.Scripting.Bridge, HENGINE.Scripting", "Init",
                                                             UNMANAGEDCALLERSONLY_METHOD, nullptr, &initFn);
    if (rc < 0 || !initFn) { Log("could not load HENGINE.Scripting.Bridge.Init (" + Hex(rc) + ")"); return false; }
    return ((ManagedInitFn)initFn)(g_api, &g_runtime) == 1;
}

#endif

}  // namespace

extern "C" HZ_EXPORT const HzScriptRuntime* HzGetScriptRuntime(const HzScriptApi* api) {
    if (!api || api->version != HZ_SCRIPT_API_VERSION) return nullptr;
    g_api = api;
    g_runtime.version = HZ_SCRIPT_API_VERSION;
    g_runtime.language = "csharp";
    g_runtime.name = "C# (.NET, Roslyn)";
    if (!StartDotNet()) return nullptr;
    return g_runtime.Create && g_runtime.Update ? &g_runtime : nullptr;
}
