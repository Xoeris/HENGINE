// HENGINE Core - the C++ script runtime (HENGINEScriptCpp.dll / libHENGINEScriptCpp.so / .dylib).
//
// Each script compiles to its own shared library (MSVC on Windows, clang++/g++ on Linux & macOS) against cpp/hengine.hpp,
// the C++ API over the engine's script API (hz_script_api.h). A generated glue file includes the script, so compiler errors
// name the script's own file and line, and exports C functions the runtime calls: HzSetApi, HzCreate, HzCall (Start / Update /
// OnReload, catching C++ exceptions), HzDestroy. Built binaries are cached in temp/HENGINE/cpp/<hash>, so unchanged scripts
// load at once.
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#define HZ_EXPORT __declspec(dllexport)
#else
#include <dlfcn.h>
#include <fcntl.h>
#include <limits.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>
#define HZ_EXPORT __attribute__((visibility("default")))
#endif

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <map>
#include <mutex>
#include <regex>
#include <sstream>
#include <string>
#include <vector>

#include "../engine-host/hz_script_api.h"

namespace {

const HzScriptApi* g_api = nullptr;
std::mutex g_compileMutex;

void Log(const std::string& m) { if (g_api && g_api->Log) g_api->Log("C++", m.c_str()); }

unsigned long long Fnv(const std::string& s, unsigned long long h = 1469598103934665603ULL) {
    for (unsigned char c : s) { h ^= c; h *= 1099511628211ULL; }
    return h;
}

void WriteErr(char* err, int cap, int* line, const std::string& msg, int ln) {
    if (err && cap > 0) {
        size_t n = std::min(msg.size(), (size_t)cap - 1);
        std::memcpy(err, msg.data(), n);
        err[n] = 0;
    }
    if (line) *line = ln;
}

std::string SafeName(const std::string& asset) {
    std::string s;
    for (char c : asset) if (isalnum((unsigned char)c) || c == '_') s += c;
    if (s.empty() || isdigit((unsigned char)s[0])) s = "Script" + s;
    return s;
}

// the script's Script class: the one named like the asset, else the first
std::string FindClass(const std::string& source, const std::string& asset) {
    static const std::regex re(R"((?:class|struct)\s+(\w+)\s*(?:final\s*)?:\s*(?:public\s+)?(?:hz::)?Script\b)");
    std::string first;
    for (std::sregex_iterator it(source.begin(), source.end(), re), end; it != end; ++it) {
        std::string name = (*it)[1];
        if (name == SafeName(asset)) return name;
        if (first.empty()) first = name;
    }
    return first;
}

const char* kGlue =
    "// generated: the script, then the C entry points the runtime calls\n"
    "#include \"hengine.hpp\"\n"
    "#include <cstring>\n"
    "#include <exception>\n"
    "#include <typeinfo>\n"
    "#include \"%FILE%\"\n"
    "#ifdef _WIN32\n"
    "#define HZ_SCRIPT_EXPORT __declspec(dllexport)\n"
    "#else\n"
    "#define HZ_SCRIPT_EXPORT __attribute__((visibility(\"default\")))\n"
    "#endif\n"
    "static void HzErr(char* e, int cap, const std::string& m) { if (e && cap > 0) { size_t n = m.size() < (size_t)cap - 1 ? m.size() : (size_t)cap - 1; std::memcpy(e, m.data(), n); e[n] = 0; } }\n"
    "static std::string HzWhat(const std::exception& x) { std::string t = typeid(x).name(); if (t.rfind(\"class \", 0) == 0) t = t.substr(6); return t + \": \" + x.what(); }\n"
    "extern \"C\" HZ_SCRIPT_EXPORT int HzSetApi(const HzScriptApi* api) { hz::g_api = api; return HZ_SCRIPT_API_VERSION; }\n"
    "extern \"C\" HZ_SCRIPT_EXPORT hz::Script* HzCreate(const char* id, const char* tag, char* e, int cap) {\n"
    "    try { hz::g_tag = tag; auto* b = new %CLASS%(); b->entity = hz::Entity(id); return b; }\n"
    "    catch (const std::exception& x) { HzErr(e, cap, HzWhat(x)); } catch (...) { HzErr(e, cap, \"unknown C++ exception\"); }\n"
    "    return nullptr;\n"
    "}\n"
    "extern \"C\" HZ_SCRIPT_EXPORT int HzCall(hz::Script* b, int what, float dt, const char* tag, char* e, int cap) {\n"
    "    try { hz::g_tag = tag; if (what == 0) b->OnStart(); else if (what == 1) b->OnUpdate(dt); else b->OnReload(); return 1; }\n"
    "    catch (const std::exception& x) { HzErr(e, cap, HzWhat(x)); } catch (...) { HzErr(e, cap, \"unknown C++ exception\"); }\n"
    "    return 0;\n"
    "}\n"
    "extern \"C\" HZ_SCRIPT_EXPORT void HzDestroy(hz::Script* b) { delete b; }\n";

std::string Replace(std::string s, const std::string& a, const std::string& b) {
    for (size_t p = s.find(a); p != std::string::npos; p = s.find(a, p + b.size())) s.replace(p, a.size(), b);
    return s;
}

using SetApiFn = int (*)(const HzScriptApi*);
using CreateFn = void* (*)(const char* id, const char* tag, char* err, int cap);
using CallFn = int (*)(void* b, int what, float dt, const char* tag, char* err, int cap);
using DestroyFn = void (*)(void* b);

#ifdef _WIN32

std::wstring Wide(const std::string& s) {
    if (s.empty()) return {};
    int n = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), (int)s.size(), nullptr, 0);
    std::wstring w((size_t)n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.c_str(), (int)s.size(), w.data(), n);
    return w;
}

std::string Narrow(const std::wstring& w, UINT cp = CP_UTF8) {
    if (w.empty()) return {};
    int n = WideCharToMultiByte(cp, 0, w.c_str(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s((size_t)n, '\0');
    WideCharToMultiByte(cp, 0, w.c_str(), (int)w.size(), s.data(), n, nullptr, nullptr);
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

std::string ReadText(const std::wstring& path) {
    std::ifstream f(path, std::ios::binary);
    std::stringstream s;
    s << f.rdbuf();
    return s.str();
}

bool WriteText(const std::wstring& path, const std::string& text) {
    std::ofstream f(path, std::ios::binary);
    f << text;
    return (bool)f;
}

int Run(const std::wstring& cmd, const std::wstring& cwd, const std::vector<wchar_t>* env, std::string& out) {
    SECURITY_ATTRIBUTES sa{sizeof sa, nullptr, TRUE};
    HANDLE rd = nullptr, wr = nullptr;
    if (!CreatePipe(&rd, &wr, &sa, 0)) return -1;
    SetHandleInformation(rd, HANDLE_FLAG_INHERIT, 0);
    STARTUPINFOW si{};
    si.cb = sizeof si;
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdOutput = wr;
    si.hStdError = wr;
    si.hStdInput = nullptr;   // never the engine's stdin (the editor's command pipe)
    PROCESS_INFORMATION pi{};
    std::wstring line = cmd;
    BOOL ok = CreateProcessW(nullptr, line.data(), nullptr, nullptr, TRUE, CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
                             env ? (void*)env->data() : nullptr, cwd.empty() ? nullptr : cwd.c_str(), &si, &pi);
    CloseHandle(wr);
    if (!ok) { CloseHandle(rd); return -1; }
    char buf[4096];
    DWORD n = 0;
    while (ReadFile(rd, buf, sizeof buf, &n, nullptr) && n) out.append(buf, n);
    CloseHandle(rd);
    WaitForSingleObject(pi.hProcess, INFINITE);
    DWORD code = 1;
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hProcess);
    CloseHandle(pi.hThread);
    return (int)code;
}

std::vector<wchar_t> g_env;
std::wstring g_cl;
bool g_envTried = false;
std::string g_envError;

bool Toolchain() {
    if (g_envTried) return !g_env.empty();
    g_envTried = true;
    wchar_t pf86[MAX_PATH] = {};
    GetEnvironmentVariableW(L"ProgramFiles(x86)", pf86, MAX_PATH);
    std::wstring installer = std::wstring(pf86[0] ? pf86 : L"C:\\Program Files (x86)") + L"\\Microsoft Visual Studio\\Installer";
    std::string vs;
    Run(L"\"" + installer + L"\\vswhere.exe\" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath",
        L"", nullptr, vs);
    while (!vs.empty() && (vs.back() == '\r' || vs.back() == '\n' || vs.back() == ' ')) vs.pop_back();
    if (vs.empty()) { g_envError = "C++ scripts need Visual Studio (or Build Tools) with the \"Desktop development with C++\" workload"; return false; }
    std::wstring vcvars = Wide(vs) + L"\\VC\\Auxiliary\\Build\\vcvars64.bat";
    if (GetFileAttributesW(vcvars.c_str()) == INVALID_FILE_ATTRIBUTES) { g_envError = "no vcvars64.bat in " + vs; return false; }
    std::string out;
    std::wstring cmd = L"cmd.exe /d /s /c \"set \"PATH=" + installer + L";%PATH%\" && call \"" + vcvars + L"\" >nul && set\"";
    if (Run(cmd, L"", nullptr, out) != 0 || out.find("VCToolsInstallDir=") == std::string::npos) {
        g_envError = "vcvars64.bat failed: " + out.substr(0, 400);
        return false;
    }
    std::istringstream lines(out);
    std::string l;
    std::vector<std::wstring> vars;
    while (std::getline(lines, l)) {
        if (!l.empty() && l.back() == '\r') l.pop_back();
        if (l.find('=') == std::string::npos || l[0] == '=') continue;
        vars.push_back(Wide(l));
    }
    vars.push_back(L"VSLANG=1033");
    for (const std::wstring& v : vars) {
        if (_wcsnicmp(v.c_str(), L"PATH=", 5) != 0) continue;
        std::wstring path = v.substr(5);
        for (size_t a = 0; a <= path.size();) {
            size_t b = path.find(L';', a);
            if (b == std::wstring::npos) b = path.size();
            std::wstring dir = path.substr(a, b - a);
            if (!dir.empty() && GetFileAttributesW((dir + L"\\cl.exe").c_str()) != INVALID_FILE_ATTRIBUTES) { g_cl = dir + L"\\cl.exe"; break; }
            a = b + 1;
        }
    }
    if (g_cl.empty()) { g_envError = "cl.exe is not on the Visual Studio tools' PATH"; return false; }
    for (const std::wstring& v : vars) { g_env.insert(g_env.end(), v.begin(), v.end()); g_env.push_back(0); }
    g_env.push_back(0);
    return true;
}

struct Built {
    std::wstring dll;
    std::string cls;
};

void FirstError(const std::string& out, const std::string& file, std::string& msg, int& line) {
    static const std::regex re(R"(^(.*)\((\d+)(?:,\d+)?\)\s*:\s*(?:fatal\s+)?error\s+(\w+)\s*:\s*(.*)$)");
    std::istringstream lines(out);
    std::string l, otherMsg;
    while (std::getline(lines, l)) {
        if (!l.empty() && l.back() == '\r') l.pop_back();
        std::smatch m;
        if (!std::regex_match(l, m, re)) continue;
        std::string f = m[1], text = std::string(m[3]) + ": " + std::string(m[4]);
        bool mine = f.size() >= file.size() && _stricmp(f.c_str() + f.size() - file.size(), file.c_str()) == 0;
        if (mine) { msg = text; line = std::stoi(m[2]); return; }
        if (otherMsg.empty()) otherMsg = text;
    }
    if (!otherMsg.empty()) { msg = otherMsg; line = 0; return; }
    std::istringstream again(out);
    while (std::getline(again, l) && msg.size() < 300) {
        if (!l.empty() && l.back() == '\r') l.pop_back();
        if (l.find("error") != std::string::npos) msg += (msg.empty() ? "" : " | ") + l;
    }
    if (msg.empty()) msg = "the C++ compiler failed";
    line = 0;
}

bool Compile(const std::string& asset, const std::string& source, Built& out, std::string& err, int& line) {
    std::lock_guard<std::mutex> lock(g_compileMutex);
    err.clear();
    line = 0;
    std::string cls = FindClass(source, asset);
    if (cls.empty()) {
        err = "'" + asset + "' has no class deriving from Script (class " + SafeName(asset) + " : public Script { ... };)";
        return false;
    }
    std::wstring inc = ModuleDir() + L"cpp";
    std::string header = ReadText(inc + L"\\hengine.hpp") + ReadText(inc + L"\\hz_script_api.h");
    if (header.empty()) { err = "missing " + Narrow(inc) + "\\hengine.hpp"; return false; }
    char hash[32];
    std::snprintf(hash, sizeof hash, "%016llx", Fnv(source, Fnv(asset + "\n" + cls + "\n", Fnv(header))));
    wchar_t tmp[MAX_PATH] = {};
    GetTempPathW(MAX_PATH, tmp);
    std::wstring root = std::wstring(tmp) + L"HENGINE\\cpp\\", dir = root + Wide(hash) + L"\\";
    CreateDirectoryW((std::wstring(tmp) + L"HENGINE").c_str(), nullptr);
    CreateDirectoryW(root.c_str(), nullptr);
    CreateDirectoryW(dir.c_str(), nullptr);
    std::wstring dll = dir + L"script.dll";
    out.dll = dll;
    out.cls = cls;
    if (GetFileAttributesW(dll.c_str()) != INVALID_FILE_ATTRIBUTES) return true;

    if (!Toolchain()) { err = g_envError; return false; }
    std::string file = SafeName(asset) + ".cpp";
    WriteText(dir + Wide(file), source);
    WriteText(dir + L"glue.cpp", Replace(Replace(kGlue, "%FILE%", file), "%CLASS%", cls));
    std::wstring cmd = L"\"" + g_cl + L"\" /nologo /LD /MT /O2 /EHsc /std:c++17 /utf-8 /W3 /D_CRT_SECURE_NO_WARNINGS /I\"" + inc +
                       L"\" glue.cpp /Fe\"script.dll\" /link /NOLOGO";
    std::string log;
    int rc = Run(cmd, dir, &g_env, log);
    if (rc != 0 || GetFileAttributesW(dll.c_str()) == INVALID_FILE_ATTRIBUTES) {
        if (rc == -1) err = "could not run cl.exe";
        else FirstError(log, file, err, line);
        DeleteFileW(dll.c_str());
        return false;
    }
    return true;
}

struct Instance {
    std::string eid, asset, tag;
    HMODULE mod = nullptr;
    CallFn call = nullptr;
    DestroyFn destroy = nullptr;
    void* obj = nullptr;
};

void Unload(Instance& i) {
    if (i.obj && i.destroy) i.destroy(i.obj);
    i.obj = nullptr;
    if (i.mod) FreeLibrary(i.mod);
    i.mod = nullptr;
}

int Guarded(CallFn fn, void* b, int what, float dt, const char* tag, char* err, int cap, DWORD* code) {
    __try {
        return fn(b, what, dt, tag, err, cap);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *code = GetExceptionCode();
        return -1;
    }
}

void* GuardedCreate(CreateFn fn, const char* id, const char* tag, char* err, int cap, DWORD* code) {
    __try {
        return fn(id, tag, err, cap);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *code = GetExceptionCode();
        return nullptr;
    }
}

std::string Crash(DWORD code) {
    const char* what = code == EXCEPTION_ACCESS_VIOLATION ? "access violation (a bad pointer)"
                     : code == EXCEPTION_STACK_OVERFLOW ? "stack overflow"
                     : code == EXCEPTION_INT_DIVIDE_BY_ZERO ? "integer divide by zero"
                     : "crash";
    char buf[96];
    std::snprintf(buf, sizeof buf, " (0x%08lX)", code);
    return std::string("the script crashed: ") + what + buf;
}

bool Load(const Built& b, Instance& inst, char* err, int cap, int* line) {
    HMODULE m = LoadLibraryW(b.dll.c_str());
    if (!m) { WriteErr(err, cap, line, "could not load the compiled script (" + std::to_string(GetLastError()) + ")", 0); return false; }
    auto setApi = (SetApiFn)GetProcAddress(m, "HzSetApi");
    auto create = (CreateFn)GetProcAddress(m, "HzCreate");
    auto call = (CallFn)GetProcAddress(m, "HzCall");
    auto destroy = (DestroyFn)GetProcAddress(m, "HzDestroy");
    if (!setApi || !create || !call || !destroy) { FreeLibrary(m); WriteErr(err, cap, line, "the compiled script has no HENGINE entry points", 0); return false; }
    setApi(g_api);
    DWORD code = 0;
    if (err && cap > 0) err[0] = 0;
    void* obj = GuardedCreate(create, inst.eid.c_str(), inst.tag.c_str(), err, cap, &code);
    if (!obj) {
        FreeLibrary(m);
        if (code) WriteErr(err, cap, line, Crash(code), 0);
        else if (line) *line = 0;
        return false;
    }
    inst.mod = m;
    inst.call = call;
    inst.destroy = destroy;
    inst.obj = obj;
    return true;
}

int CallInto(Instance* i, int what, float dt, char* err, int cap, int* line) {
    if (!i || !i->obj) return 0;
    DWORD code = 0;
    if (err && cap > 0) err[0] = 0;
    int r = Guarded(i->call, i->obj, what, dt, i->tag.c_str(), err, cap, &code);
    if (r == -1) { WriteErr(err, cap, line, Crash(code), 0); return 0; }
    if (line) *line = 0;
    return r;
}

void Destroy(void* h) {
    auto* i = (Instance*)h;
    if (!i) return;
    DWORD code = 0;
    __try { Unload(*i); } __except (EXCEPTION_EXECUTE_HANDLER) { code = GetExceptionCode(); }
    delete i;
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

std::string ReadText(const std::string& path) {
    std::ifstream f(path, std::ios::binary);
    std::stringstream s;
    s << f.rdbuf();
    return s.str();
}

bool WriteText(const std::string& path, const std::string& text) {
    std::ofstream f(path, std::ios::binary);
    f << text;
    return (bool)f;
}

std::string FindOnPath(const std::string& name) {
    if (name.find('/') != std::string::npos) return access(name.c_str(), X_OK) == 0 ? name : "";
    const char* pe = std::getenv("PATH");
    if (!pe) return "";
    std::string path = pe;
    for (size_t a = 0; a <= path.size();) {
        size_t b = path.find(':', a);
        if (b == std::string::npos) b = path.size();
        std::string dir = path.substr(a, b - a);
        if (!dir.empty()) {
            std::string cand = dir + "/" + name;
            if (access(cand.c_str(), X_OK) == 0) return cand;
        }
        a = b + 1;
    }
    return "";
}

std::string g_cxx;
bool g_cxxTried = false;
std::string g_cxxError;

bool Toolchain() {
    if (g_cxxTried) return !g_cxx.empty();
    g_cxxTried = true;
    std::vector<std::string> cands;
    if (const char* env = std::getenv("CXX"); env && *env) cands.push_back(env);
    cands.push_back("clang++");
    cands.push_back("g++");
    cands.push_back("c++");
    for (const auto& c : cands) {
        std::string found = FindOnPath(c);
        if (!found.empty()) { g_cxx = found; return true; }
    }
    g_cxxError = "C++ scripts need a C++17 compiler (clang++ or g++) on PATH";
    return false;
}

int Run(const std::vector<std::string>& args, const std::string& cwd, std::string& out) {
    int pfd[2];
    if (pipe(pfd) != 0) return -1;
    pid_t pid = fork();
    if (pid < 0) { close(pfd[0]); close(pfd[1]); return -1; }
    if (pid == 0) {
        close(pfd[0]);
        int devnull = open("/dev/null", O_RDONLY);
        if (devnull >= 0) { dup2(devnull, STDIN_FILENO); close(devnull); }
        dup2(pfd[1], STDOUT_FILENO);
        dup2(pfd[1], STDERR_FILENO);
        close(pfd[1]);
        if (!cwd.empty() && chdir(cwd.c_str()) != 0) _exit(127);
        std::vector<char*> argv;
        argv.reserve(args.size() + 1);
        for (const auto& a : args) argv.push_back(const_cast<char*>(a.c_str()));
        argv.push_back(nullptr);
        execv(argv[0], argv.data());
        _exit(127);
    }
    close(pfd[1]);
    char buf[4096];
    ssize_t n = 0;
    while ((n = read(pfd[0], buf, sizeof buf)) > 0) out.append(buf, (size_t)n);
    close(pfd[0]);
    int status = 0;
    waitpid(pid, &status, 0);
    return WIFEXITED(status) ? WEXITSTATUS(status) : 1;
}

struct Built {
    std::string dll;
    std::string cls;
};

void FirstError(const std::string& out, const std::string& file, std::string& msg, int& line) {
    static const std::regex re(R"(^([^:\n]+):(\d+)(?::\d+)?:\s*(?:fatal\s+)?error:\s*(.*)$)");
    std::istringstream lines(out);
    std::string l, otherMsg;
    while (std::getline(lines, l)) {
        if (!l.empty() && l.back() == '\r') l.pop_back();
        std::smatch m;
        if (!std::regex_match(l, m, re)) continue;
        std::string f = m[1], text = m[3];
        bool mine = f.size() >= file.size() && f.compare(f.size() - file.size(), file.size(), file) == 0;
        if (mine) { msg = text; line = std::stoi(m[2]); return; }
        if (otherMsg.empty()) otherMsg = text;
    }
    if (!otherMsg.empty()) { msg = otherMsg; line = 0; return; }
    std::istringstream again(out);
    while (std::getline(again, l) && msg.size() < 300) {
        if (!l.empty() && l.back() == '\r') l.pop_back();
        if (l.find("error") != std::string::npos) msg += (msg.empty() ? "" : " | ") + l;
    }
    if (msg.empty()) msg = "the C++ compiler failed";
    line = 0;
}

bool Compile(const std::string& asset, const std::string& source, Built& out, std::string& err, int& line) {
    std::lock_guard<std::mutex> lock(g_compileMutex);
    err.clear();
    line = 0;
    std::string cls = FindClass(source, asset);
    if (cls.empty()) {
        err = "'" + asset + "' has no class deriving from Script (class " + SafeName(asset) + " : public Script { ... };)";
        return false;
    }
    std::string inc = ModuleDir() + "cpp";
    std::string header = ReadText(inc + "/hengine.hpp") + ReadText(inc + "/hz_script_api.h");
    if (header.empty()) { err = "missing " + inc + "/hengine.hpp"; return false; }
    char hash[32];
    std::snprintf(hash, sizeof hash, "%016llx", Fnv(source, Fnv(asset + "\n" + cls + "\n", Fnv(header))));
    const char* tmpEnv = std::getenv("TMPDIR");
    std::string tmp = (tmpEnv && *tmpEnv) ? tmpEnv : "/tmp";
    if (!tmp.empty() && tmp.back() != '/') tmp += '/';
    std::string top = tmp + "HENGINE";
    std::string root = top + "/cpp";
    std::string dir = root + "/" + hash;
    mkdir(top.c_str(), 0755);
    mkdir(root.c_str(), 0755);
    mkdir(dir.c_str(), 0755);
#if defined(__APPLE__)
    std::string libName = "script.dylib";
#else
    std::string libName = "script.so";
#endif
    std::string lib = dir + "/" + libName;
    out.dll = lib;
    out.cls = cls;
    if (FileExists(lib)) return true;

    if (!Toolchain()) { err = g_cxxError; return false; }
    std::string file = SafeName(asset) + ".cpp";
    WriteText(dir + "/" + file, source);
    WriteText(dir + "/glue.cpp", Replace(Replace(kGlue, "%FILE%", file), "%CLASS%", cls));
    std::vector<std::string> args = {g_cxx, "-shared", "-fPIC", "-O2", "-std=c++17", "-fvisibility=hidden",
                                     "-I" + inc, "glue.cpp", "-o", libName};
    std::string log;
    int rc = Run(args, dir, log);
    if (rc != 0 || !FileExists(lib)) {
        if (rc == -1) err = "could not run " + g_cxx;
        else FirstError(log, file, err, line);
        unlink(lib.c_str());
        return false;
    }
    return true;
}

struct Instance {
    std::string eid, asset, tag;
    void* mod = nullptr;
    CallFn call = nullptr;
    DestroyFn destroy = nullptr;
    void* obj = nullptr;
};

void Unload(Instance& i) {
    if (i.obj && i.destroy) i.destroy(i.obj);
    i.obj = nullptr;
    if (i.mod) dlclose(i.mod);
    i.mod = nullptr;
}

bool Load(const Built& b, Instance& inst, char* err, int cap, int* line) {
    void* m = dlopen(b.dll.c_str(), RTLD_NOW | RTLD_LOCAL);
    if (!m) {
        const char* de = dlerror();
        WriteErr(err, cap, line, std::string("could not load the compiled script (") + (de ? de : "dlopen failed") + ")", 0);
        return false;
    }
    auto setApi = (SetApiFn)dlsym(m, "HzSetApi");
    auto create = (CreateFn)dlsym(m, "HzCreate");
    auto call = (CallFn)dlsym(m, "HzCall");
    auto destroy = (DestroyFn)dlsym(m, "HzDestroy");
    if (!setApi || !create || !call || !destroy) {
        dlclose(m);
        WriteErr(err, cap, line, "the compiled script has no HENGINE entry points", 0);
        return false;
    }
    setApi(g_api);
    if (err && cap > 0) err[0] = 0;
    void* obj = create(inst.eid.c_str(), inst.tag.c_str(), err, cap);
    if (!obj) {
        dlclose(m);
        if (line) *line = 0;
        return false;
    }
    inst.mod = m;
    inst.call = call;
    inst.destroy = destroy;
    inst.obj = obj;
    return true;
}

int CallInto(Instance* i, int what, float dt, char* err, int cap, int* line) {
    if (!i || !i->obj) return 0;
    if (err && cap > 0) err[0] = 0;
    int r = i->call(i->obj, what, dt, i->tag.c_str(), err, cap);
    if (line) *line = 0;
    return r;
}

void Destroy(void* h) {
    auto* i = (Instance*)h;
    if (!i) return;
    Unload(*i);
    delete i;
}

#endif

// ── the runtime table ──
int Check(const char* asset, const char* source, char* err, int cap, int* line) {
    Built b;
    std::string e;
    int ln = 0;
    if (Compile(asset ? asset : "", source ? source : "", b, e, ln)) return 1;
    WriteErr(err, cap, line, e, ln);
    return 0;
}

void* Create(const char* entityId, const char* asset, const char* source, char* err, int cap, int* line) {
    Built b;
    std::string e;
    int ln = 0;
    if (!Compile(asset ? asset : "", source ? source : "", b, e, ln)) { WriteErr(err, cap, line, e, ln); return nullptr; }
    auto* inst = new Instance();
    inst->eid = entityId ? entityId : "";
    inst->asset = asset ? asset : "";
    inst->tag = inst->asset == inst->eid ? inst->eid : inst->eid + ":" + inst->asset;
    if (!Load(b, *inst, err, cap, line)) { delete inst; return nullptr; }
    return inst;
}

int Start(void* h, char* err, int cap, int* line) { return CallInto((Instance*)h, 0, 0.0f, err, cap, line); }
int Update(void* h, float dt, char* err, int cap, int* line) { return CallInto((Instance*)h, 1, dt, err, cap, line); }

int Reload(void* h, const char* source, char* err, int cap, int* line) {
    auto* old = (Instance*)h;
    Built b;
    std::string e;
    int ln = 0;
    if (!Compile(old->asset, source ? source : "", b, e, ln)) { WriteErr(err, cap, line, e, ln); return 0; }
    Instance fresh;
    fresh.eid = old->eid;
    fresh.asset = old->asset;
    fresh.tag = old->tag;
    if (!Load(b, fresh, err, cap, line)) return 0;
    if (!CallInto(&fresh, 0, 0.0f, err, cap, line)) { Unload(fresh); return 0; }
    Unload(*old);
    *old = fresh;
    char e2[512] = {};
    int l2 = 0;
    if (!CallInto(old, 2, 0.0f, e2, sizeof e2, &l2)) Log(old->tag + " OnReload: " + e2);
    return 1;
}

HzScriptRuntime g_runtime{};

}  // namespace

extern "C" HZ_EXPORT const HzScriptRuntime* HzGetScriptRuntime(const HzScriptApi* api) {
    if (!api || api->version != HZ_SCRIPT_API_VERSION) return nullptr;
    g_api = api;
    g_runtime.version = HZ_SCRIPT_API_VERSION;
    g_runtime.language = "cpp";
#ifdef _WIN32
    g_runtime.name = "C++ (MSVC)";
#elif defined(__APPLE__)
    g_runtime.name = "C++ (Clang)";
#else
    g_runtime.name = "C++ (GCC/Clang)";
#endif
    g_runtime.Check = Check;
    g_runtime.Create = Create;
    g_runtime.Start = Start;
    g_runtime.Update = Update;
    g_runtime.Reload = Reload;
    g_runtime.Destroy = Destroy;
    return &g_runtime;
}
