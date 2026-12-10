// HENGINE Core - the Java script runtime (HENGINEScriptJava.dll / libHENGINEScriptJava.so / .dylib), the native half.
//
// HENGINECore loads every HENGINEScript* runtime next to it and calls HzGetScriptRuntime (hz_script_api.h). This one starts a
// JVM in the engine process (jvm.dll / libjvm.so / libjvm.dylib of the installed JDK), with java/hengine.jar on the class path,
// binds hengine.Native's methods to the engine's script API (RegisterNatives) and runs scripts through hengine.ScriptHost.
// JVM messages go to the Console (the vfprintf hook), never to stdout, which is the editor's command pipe.
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#define HZ_EXPORT __declspec(dllexport)
#else
#include <dirent.h>
#include <dlfcn.h>
#include <limits.h>
#include <sys/stat.h>
#include <unistd.h>
#define HZ_EXPORT __attribute__((visibility("default")))
#endif

#include <jni.h>

#include <algorithm>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

#include "../engine-host/hz_script_api.h"

namespace {

const HzScriptApi* g_api = nullptr;
JavaVM* g_vm = nullptr;
jclass g_host = nullptr, g_stringClass = nullptr;
jmethodID g_check = nullptr, g_create = nullptr, g_call = nullptr, g_reload = nullptr, g_destroy = nullptr;
HzScriptRuntime g_runtime{};

void Log(const std::string& m) { if (g_api && g_api->Log) g_api->Log("Java", m.c_str()); }

// ── Portable UTF-8 <-> UTF-16 (jchar is always 16-bit even when wchar_t is 32-bit on Linux/macOS) ──
std::u16string Utf8To16(const char* s) {
    if (!s) return {};
    std::u16string out;
    const unsigned char* p = (const unsigned char*)s;
    while (*p) {
        uint32_t cp = 0;
        if (*p < 0x80) { cp = *p++; }
        else if ((*p & 0xE0) == 0xC0 && p[1]) { cp = ((p[0] & 0x1Fu) << 6) | (p[1] & 0x3Fu); p += 2; }
        else if ((*p & 0xF0) == 0xE0 && p[1] && p[2]) { cp = ((p[0] & 0x0Fu) << 12) | ((p[1] & 0x3Fu) << 6) | (p[2] & 0x3Fu); p += 3; }
        else if ((*p & 0xF8) == 0xF0 && p[1] && p[2] && p[3]) {
            cp = ((p[0] & 0x07u) << 18) | ((p[1] & 0x3Fu) << 12) | ((p[2] & 0x3Fu) << 6) | (p[3] & 0x3Fu);
            p += 4;
        } else { cp = 0xFFFD; ++p; }
        if (cp <= 0xFFFF) out.push_back((char16_t)cp);
        else {
            cp -= 0x10000;
            out.push_back((char16_t)(0xD800 + (cp >> 10)));
            out.push_back((char16_t)(0xDC00 + (cp & 0x3FF)));
        }
    }
    return out;
}

std::string Utf16To8(const jchar* c, jsize len) {
    if (!c || len <= 0) return {};
    std::string out;
    out.reserve((size_t)len);
    for (jsize i = 0; i < len; ++i) {
        uint32_t cp = c[i];
        if (cp >= 0xD800 && cp <= 0xDBFF && i + 1 < len && c[i + 1] >= 0xDC00 && c[i + 1] <= 0xDFFF) {
            cp = 0x10000 + (((cp - 0xD800) << 10) | (c[++i] - 0xDC00));
        }
        if (cp < 0x80) out.push_back((char)cp);
        else if (cp < 0x800) {
            out.push_back((char)(0xC0 | (cp >> 6)));
            out.push_back((char)(0x80 | (cp & 0x3F)));
        } else if (cp < 0x10000) {
            out.push_back((char)(0xE0 | (cp >> 12)));
            out.push_back((char)(0x80 | ((cp >> 6) & 0x3F)));
            out.push_back((char)(0x80 | (cp & 0x3F)));
        } else {
            out.push_back((char)(0xF0 | (cp >> 18)));
            out.push_back((char)(0x80 | ((cp >> 12) & 0x3F)));
            out.push_back((char)(0x80 | ((cp >> 6) & 0x3F)));
            out.push_back((char)(0x80 | (cp & 0x3F)));
        }
    }
    return out;
}

jstring J(JNIEnv* e, const char* s) {
    std::u16string u = Utf8To16(s ? s : "");
    return e->NewString((const jchar*)u.data(), (jsize)u.size());
}

std::string S(JNIEnv* e, jstring s) {
    if (!s) return {};
    const jchar* c = e->GetStringChars(s, nullptr);
    std::string out = Utf16To8(c, e->GetStringLength(s));
    e->ReleaseStringChars(s, c);
    return out;
}

std::string ReadOut(int (*fn)(char*, int)) {
    int n = fn(nullptr, 0);
    if (n <= 0) return {};
    std::string s((size_t)n + 1, '\0');
    fn(s.data(), n + 1);
    s.resize((size_t)n);
    return s;
}

std::string ReadOutId(int (*fn)(const char*, char*, int), const std::string& id) {
    int n = fn(id.c_str(), nullptr, 0);
    if (n <= 0) return {};
    std::string s((size_t)n + 1, '\0');
    fn(id.c_str(), s.data(), n + 1);
    s.resize((size_t)n);
    return s;
}

// ════════════════════════════════════════ hengine.Native -> the engine ════════════════════════════════════════

void JNICALL N_log(JNIEnv* e, jclass, jstring tag, jstring msg) { g_api->Log(S(e, tag).c_str(), S(e, msg).c_str()); }
jboolean JNICALL N_exists(JNIEnv* e, jclass, jstring id) { return g_api->ObjectExists(S(e, id).c_str()) ? JNI_TRUE : JNI_FALSE; }
jstring JNICALL N_list(JNIEnv* e, jclass) { return J(e, ReadOut(g_api->ListObjects).c_str()); }
jboolean JNICALL N_getTransform(JNIEnv* e, jclass, jstring id, jfloatArray out) {
    float t[9] = {0, 0, 0, 0, 0, 0, 1, 1, 1};
    int ok = g_api->GetTransform(S(e, id).c_str(), t);
    e->SetFloatArrayRegion(out, 0, 9, t);
    return ok ? JNI_TRUE : JNI_FALSE;
}
void JNICALL N_setTransform(JNIEnv* e, jclass, jstring id, jfloatArray in) {
    float t[9];
    e->GetFloatArrayRegion(in, 0, 9, t);
    g_api->SetTransform(S(e, id).c_str(), t);
}
jboolean JNICALL N_hasBody(JNIEnv* e, jclass, jstring id) { return g_api->HasBody(S(e, id).c_str()) ? JNI_TRUE : JNI_FALSE; }
jboolean JNICALL N_getVec(JNIEnv* e, jclass, jint which, jstring id, jfloatArray out) {
    float v[3] = {};
    std::string s = S(e, id);
    int ok = which == 0 ? g_api->GetVelocity(s.c_str(), v) : g_api->GetAngularVelocity(s.c_str(), v);
    e->SetFloatArrayRegion(out, 0, 3, v);
    return ok ? JNI_TRUE : JNI_FALSE;
}
jboolean JNICALL N_setVec(JNIEnv* e, jclass, jint which, jstring id, jfloatArray in) {
    float v[3];
    e->GetFloatArrayRegion(in, 0, 3, v);
    std::string s = S(e, id);
    int (*fns[])(const char*, const float*) = {g_api->SetVelocity, g_api->SetAngularVelocity, g_api->AddForce, g_api->AddImpulse, g_api->AddTorque};
    return which >= 0 && which < 5 && fns[which](s.c_str(), v) ? JNI_TRUE : JNI_FALSE;
}
jboolean JNICALL N_getPhysicsEnabled(JNIEnv* e, jclass, jstring id) { return g_api->GetPhysicsEnabled(S(e, id).c_str()) ? JNI_TRUE : JNI_FALSE; }
void JNICALL N_setPhysicsEnabled(JNIEnv* e, jclass, jstring id, jboolean on) { g_api->SetPhysicsEnabled(S(e, id).c_str(), on ? 1 : 0); }
jstring JNICALL N_collisions(JNIEnv* e, jclass, jstring id) { return J(e, ReadOutId(g_api->GetCollisions, S(e, id)).c_str()); }
jboolean JNICALL N_keyDown(JNIEnv* e, jclass, jstring n) { return g_api->KeyDown(S(e, n).c_str()) ? JNI_TRUE : JNI_FALSE; }
jboolean JNICALL N_keyPressed(JNIEnv* e, jclass, jstring n) { return g_api->KeyPressed(S(e, n).c_str()) ? JNI_TRUE : JNI_FALSE; }
void JNICALL N_mouse(JNIEnv* e, jclass, jint which, jfloatArray out) {
    float v[2] = {};
    if (which == 0) g_api->MouseDelta(v); else g_api->MousePos(v);
    e->SetFloatArrayRegion(out, 0, 2, v);
}
jboolean JNICALL N_mouseButton(JNIEnv*, jclass, jint n) { return g_api->MouseButton(n) ? JNI_TRUE : JNI_FALSE; }
jfloat JNICALL N_scroll(JNIEnv*, jclass) { return g_api->Scroll(); }
void JNICALL N_lockCursor(JNIEnv*, jclass, jboolean on) { g_api->LockCursor(on ? 1 : 0); }
jdouble JNICALL N_time(JNIEnv*, jclass) { return g_api->Time(); }
jlong JNICALL N_frame(JNIEnv*, jclass) { return (jlong)g_api->Frame(); }
jfloat JNICALL N_deltaTime(JNIEnv*, jclass) { return g_api->DeltaTime(); }
jboolean JNICALL N_vfxStrike(JNIEnv* e, jclass, jstring n) { return g_api->VfxStrike(S(e, n).c_str()) ? JNI_TRUE : JNI_FALSE; }
jboolean JNICALL N_vfxSet(JNIEnv* e, jclass, jstring n, jstring j) { return g_api->VfxSet(S(e, n).c_str(), S(e, j).c_str()) ? JNI_TRUE : JNI_FALSE; }
jstring JNICALL N_vfxGet(JNIEnv* e, jclass, jstring n) { return J(e, ReadOutId(g_api->VfxGet, S(e, n)).c_str()); }

// ════════════════════════════════════════ the JVM ════════════════════════════════════════

jint JNICALL VfprintfHook(FILE*, const char* format, va_list args) {
    char buf[2048];
    int n = std::vsnprintf(buf, sizeof buf, format, args);
    std::string s(buf);
    while (!s.empty() && (s.back() == '\n' || s.back() == '\r')) s.pop_back();
    if (!s.empty()) Log(s);
    return n;
}

using CreateJavaVmFn = jint(JNICALL*)(JavaVM**, void**, void*);

#ifdef _WIN32

std::string Narrow(const std::wstring& w) {
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s((size_t)n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.c_str(), (int)w.size(), s.data(), n, nullptr, nullptr);
    return s;
}

std::wstring ModuleDirW() {
    HMODULE self = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)&ModuleDirW, &self);
    wchar_t path[MAX_PATH] = {};
    GetModuleFileNameW(self, path, MAX_PATH);
    std::wstring dir = path;
    return dir.substr(0, dir.find_last_of(L"\\/") + 1);
}

bool ExistsW(const std::wstring& p) { return GetFileAttributesW(p.c_str()) != INVALID_FILE_ATTRIBUTES; }

std::wstring FindJvmW(std::wstring& home) {
    std::vector<std::wstring> homes;
    wchar_t env[MAX_PATH] = {};
    if (GetEnvironmentVariableW(L"JAVA_HOME", env, MAX_PATH)) homes.push_back(env);
    wchar_t java[MAX_PATH] = {};
    if (SearchPathW(nullptr, L"java.exe", nullptr, MAX_PATH, java, nullptr)) {
        std::wstring p = java;
        p = p.substr(0, p.find_last_of(L"\\/"));
        homes.push_back(p.substr(0, p.find_last_of(L"\\/")));
    }
    wchar_t pf[MAX_PATH] = {};
    GetEnvironmentVariableW(L"ProgramFiles", pf, MAX_PATH);
    for (const wchar_t* vendor : {L"Java", L"Microsoft", L"Eclipse Adoptium", L"Zulu", L"Amazon Corretto", L"BellSoft", L"OpenJDK"}) {
        std::wstring dir = std::wstring(pf[0] ? pf : L"C:\\Program Files") + L"\\" + vendor + L"\\";
        WIN32_FIND_DATAW fd;
        HANDLE f = FindFirstFileW((dir + L"*jdk*").c_str(), &fd);
        if (f == INVALID_HANDLE_VALUE) continue;
        do {
            if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) homes.push_back(dir + fd.cFileName);
        } while (FindNextFileW(f, &fd));
        FindClose(f);
    }
    for (std::wstring h : homes) {
        while (!h.empty() && (h.back() == L'\\' || h.back() == L'/')) h.pop_back();
        if (ExistsW(h + L"\\bin\\server\\jvm.dll")) { home = h; return h + L"\\bin\\server\\jvm.dll"; }
    }
    return {};
}

CreateJavaVmFn LoadJvmFactory(std::string& homeOut, std::string& jarOut) {
    std::wstring home, jvm = FindJvmW(home);
    if (jvm.empty()) { Log("Java scripts need a JDK (17 or newer): none found (install one or set JAVA_HOME)"); return nullptr; }
    std::wstring jar = ModuleDirW() + L"java\\hengine.jar";
    if (!ExistsW(jar)) { Log("missing " + Narrow(jar)); return nullptr; }
    HMODULE m = LoadLibraryExW(jvm.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!m) { Log("could not load " + Narrow(jvm) + " (" + std::to_string(GetLastError()) + ")"); return nullptr; }
    auto create = (CreateJavaVmFn)GetProcAddress(m, "JNI_CreateJavaVM");
    if (!create) { Log(Narrow(jvm) + " has no JNI_CreateJavaVM"); return nullptr; }
    homeOut = Narrow(home);
    jarOut = Narrow(jar);
    return create;
}

void PinSelf() {
    HMODULE self = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&PinSelf, &self);
}

#else  // Linux / macOS

bool FileExists(const std::string& p) {
    struct stat st{};
    return stat(p.c_str(), &st) == 0 && S_ISREG(st.st_mode);
}

std::string ModulePath() {
    Dl_info info{};
    if (dladdr((void*)&ModulePath, &info) && info.dli_fname) {
        char real[PATH_MAX] = {};
        return realpath(info.dli_fname, real) ? real : info.dli_fname;
    }
    return "";
}

std::string ModuleDir() {
    std::string p = ModulePath();
    size_t slash = p.find_last_of('/');
    return slash == std::string::npos ? "./" : p.substr(0, slash + 1);
}

std::string FindJvm(std::string& home) {
#if defined(__APPLE__)
    const char* relJvm = "/lib/server/libjvm.dylib";
#else
    const char* relJvm = "/lib/server/libjvm.so";
#endif
    std::vector<std::string> homes;
    if (const char* env = std::getenv("JAVA_HOME"); env && *env) homes.push_back(env);
    if (const char* pe = std::getenv("PATH")) {
        std::string path = pe;
        for (size_t a = 0; a <= path.size();) {
            size_t b = path.find(':', a);
            if (b == std::string::npos) b = path.size();
            std::string dir = path.substr(a, b - a);
            if (!dir.empty()) {
                std::string cand = dir + "/java";
                if (access(cand.c_str(), X_OK) == 0) {
                    char real[PATH_MAX] = {};
                    std::string resolved = realpath(cand.c_str(), real) ? real : cand;
                    size_t s1 = resolved.find_last_of('/');
                    if (s1 != std::string::npos) {
                        std::string bin = resolved.substr(0, s1);
                        size_t s2 = bin.find_last_of('/');
                        if (s2 != std::string::npos) homes.push_back(bin.substr(0, s2));
                    }
                }
            }
            a = b + 1;
        }
    }
#if defined(__APPLE__)
    const char* scanDirs[] = {"/Library/Java/JavaVirtualMachines"};
    for (const char* base : scanDirs) {
        if (DIR* d = opendir(base)) {
            while (struct dirent* e = readdir(d)) {
                if (e->d_name[0] != '.') homes.push_back(std::string(base) + "/" + e->d_name + "/Contents/Home");
            }
            closedir(d);
        }
    }
#else
    if (DIR* d = opendir("/usr/lib/jvm")) {
        while (struct dirent* e = readdir(d)) {
            if (e->d_name[0] != '.') homes.push_back(std::string("/usr/lib/jvm/") + e->d_name);
        }
        closedir(d);
    }
#endif
    for (std::string h : homes) {
        while (!h.empty() && h.back() == '/') h.pop_back();
        if (FileExists(h + relJvm)) { home = h; return h + relJvm; }
    }
    return {};
}

CreateJavaVmFn LoadJvmFactory(std::string& homeOut, std::string& jarOut) {
    std::string home, jvm = FindJvm(home);
    if (jvm.empty()) { Log("Java scripts need a JDK (17 or newer): none found (install one or set JAVA_HOME)"); return nullptr; }
    std::string jar = ModuleDir() + "java/hengine.jar";
    if (!FileExists(jar)) { Log("missing " + jar); return nullptr; }
    void* m = dlopen(jvm.c_str(), RTLD_NOW | RTLD_GLOBAL);
    if (!m) {
        const char* de = dlerror();
        Log("could not load " + jvm + " (" + (de ? de : "dlopen failed") + ")");
        return nullptr;
    }
    auto create = (CreateJavaVmFn)dlsym(m, "JNI_CreateJavaVM");
    if (!create) { Log(jvm + " has no JNI_CreateJavaVM"); return nullptr; }
    homeOut = home;
    jarOut = jar;
    return create;
}

void PinSelf() {
    std::string p = ModulePath();
    if (!p.empty()) dlopen(p.c_str(), RTLD_NOW | RTLD_NODELETE);
}

#endif

JNIEnv* Env() {
    JNIEnv* e = nullptr;
    if (g_vm->GetEnv((void**)&e, JNI_VERSION_10) == JNI_OK) return e;
    if (g_vm->AttachCurrentThreadAsDaemon((void**)&e, nullptr) != JNI_OK) return nullptr;
    return e;
}

std::string PendingException(JNIEnv* e) {
    if (!e->ExceptionCheck()) return {};
    jthrowable t = e->ExceptionOccurred();
    e->ExceptionClear();
    jclass c = e->GetObjectClass(t);
    jmethodID toString = e->GetMethodID(c, "toString", "()Ljava/lang/String;");
    std::string s = toString ? S(e, (jstring)e->CallObjectMethod(t, toString)) : "Java exception";
    e->ExceptionClear();
    return s.empty() ? "Java exception" : s;
}

bool StartJvm() {
    std::string home, jar;
    CreateJavaVmFn create = LoadJvmFactory(home, jar);
    if (!create) return false;

    std::string cp = "-Djava.class.path=" + jar;
    std::vector<JavaVMOption> opts;
    opts.push_back({(char*)cp.c_str(), nullptr});
    opts.push_back({(char*)"-Xrs", nullptr});                    // no Ctrl+C / signal handlers in the engine process
    opts.push_back({(char*)"-Dfile.encoding=UTF-8", nullptr});
    opts.push_back({(char*)"-Dstdout.encoding=UTF-8", nullptr});
    opts.push_back({(char*)"-Dstderr.encoding=UTF-8", nullptr});
    opts.push_back({(char*)"vfprintf", (void*)VfprintfHook});
    JavaVMInitArgs args{};
    args.version = JNI_VERSION_10;
    args.nOptions = (jint)opts.size();
    args.options = opts.data();
    args.ignoreUnrecognized = JNI_TRUE;
    JNIEnv* e = nullptr;
    jint rc = create(&g_vm, (void**)&e, &args);
    if (rc != JNI_OK || !g_vm) { Log("could not start the JVM (" + std::to_string(rc) + ") from " + home); return false; }

    jclass native = e->FindClass("hengine/Native");
    jclass host = e->FindClass("hengine/ScriptHost");
    jclass str = e->FindClass("java/lang/String");
    if (!native || !host || !str) { Log("hengine.jar is incomplete: " + PendingException(e)); return false; }
    static const JNINativeMethod methods[] = {
        {(char*)"log", (char*)"(Ljava/lang/String;Ljava/lang/String;)V", (void*)N_log},
        {(char*)"exists", (char*)"(Ljava/lang/String;)Z", (void*)N_exists},
        {(char*)"list", (char*)"()Ljava/lang/String;", (void*)N_list},
        {(char*)"getTransform", (char*)"(Ljava/lang/String;[F)Z", (void*)N_getTransform},
        {(char*)"setTransform", (char*)"(Ljava/lang/String;[F)V", (void*)N_setTransform},
        {(char*)"hasBody", (char*)"(Ljava/lang/String;)Z", (void*)N_hasBody},
        {(char*)"getVec", (char*)"(ILjava/lang/String;[F)Z", (void*)N_getVec},
        {(char*)"setVec", (char*)"(ILjava/lang/String;[F)Z", (void*)N_setVec},
        {(char*)"getPhysicsEnabled", (char*)"(Ljava/lang/String;)Z", (void*)N_getPhysicsEnabled},
        {(char*)"setPhysicsEnabled", (char*)"(Ljava/lang/String;Z)V", (void*)N_setPhysicsEnabled},
        {(char*)"collisions", (char*)"(Ljava/lang/String;)Ljava/lang/String;", (void*)N_collisions},
        {(char*)"keyDown", (char*)"(Ljava/lang/String;)Z", (void*)N_keyDown},
        {(char*)"keyPressed", (char*)"(Ljava/lang/String;)Z", (void*)N_keyPressed},
        {(char*)"mouse", (char*)"(I[F)V", (void*)N_mouse},
        {(char*)"mouseButton", (char*)"(I)Z", (void*)N_mouseButton},
        {(char*)"scroll", (char*)"()F", (void*)N_scroll},
        {(char*)"lockCursor", (char*)"(Z)V", (void*)N_lockCursor},
        {(char*)"time", (char*)"()D", (void*)N_time},
        {(char*)"frame", (char*)"()J", (void*)N_frame},
        {(char*)"deltaTime", (char*)"()F", (void*)N_deltaTime},
        {(char*)"vfxStrike", (char*)"(Ljava/lang/String;)Z", (void*)N_vfxStrike},
        {(char*)"vfxSet", (char*)"(Ljava/lang/String;Ljava/lang/String;)Z", (void*)N_vfxSet},
        {(char*)"vfxGet", (char*)"(Ljava/lang/String;)Ljava/lang/String;", (void*)N_vfxGet},
    };
    if (e->RegisterNatives(native, methods, (jint)(sizeof methods / sizeof methods[0])) != JNI_OK) {
        Log("could not bind hengine.Native: " + PendingException(e));
        return false;
    }
    g_host = (jclass)e->NewGlobalRef(host);
    g_stringClass = (jclass)e->NewGlobalRef(str);
    g_check = e->GetStaticMethodID(host, "check", "(Ljava/lang/String;Ljava/lang/String;)Ljava/lang/String;");
    g_create = e->GetStaticMethodID(host, "create", "(Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;)Ljava/lang/Object;");
    g_call = e->GetStaticMethodID(host, "call", "(Ljava/lang/Object;IF)Ljava/lang/String;");
    g_reload = e->GetStaticMethodID(host, "reload", "(Ljava/lang/Object;Ljava/lang/String;)Ljava/lang/String;");
    g_destroy = e->GetStaticMethodID(host, "destroy", "(Ljava/lang/Object;)V");
    jmethodID version = e->GetStaticMethodID(host, "version", "()Ljava/lang/String;");
    if (!g_check || !g_create || !g_call || !g_reload || !g_destroy || !version) { Log("hengine.ScriptHost is incomplete: " + PendingException(e)); return false; }
    std::string v = S(e, (jstring)e->CallStaticObjectMethod(host, version));
    std::string err = PendingException(e);
    if (!err.empty()) { Log("the Java script host failed to start: " + err); return false; }
    Log(v + " ready");
    e->DeleteLocalRef(native);
    e->DeleteLocalRef(host);
    e->DeleteLocalRef(str);
    return true;
}

// ════════════════════════════════════════ the runtime table ════════════════════════════════════════

bool Result(const std::string& r, char* err, int cap, int* line) {
    if (r.empty()) { if (line) *line = 0; return true; }
    size_t nl = r.find('\n');
    int ln = nl == std::string::npos ? 0 : std::atoi(r.substr(0, nl).c_str());
    std::string msg = nl == std::string::npos ? r : r.substr(nl + 1);
    if (err && cap > 0) {
        size_t n = std::min(msg.size(), (size_t)cap - 1);
        std::memcpy(err, msg.data(), n);
        err[n] = 0;
    }
    if (line) *line = ln;
    return false;
}

template <class F>
std::string WithFrame(F body) {
    JNIEnv* e = Env();
    if (!e) return "0\nthis thread could not attach to the JVM";
    if (e->PushLocalFrame(32) != JNI_OK) return "0\n" + PendingException(e);
    std::string r = body(e);
    std::string ex = PendingException(e);
    e->PopLocalFrame(nullptr);
    return ex.empty() ? r : "0\n" + ex;
}

int Check(const char* asset, const char* source, char* err, int cap, int* line) {
    std::string r = WithFrame([&](JNIEnv* e) { return S(e, (jstring)e->CallStaticObjectMethod(g_host, g_check, J(e, asset), J(e, source))); });
    return Result(r, err, cap, line) ? 1 : 0;
}

void* Create(const char* entityId, const char* asset, const char* source, char* err, int cap, int* line) {
    std::string eid = entityId ? entityId : "", name = asset ? asset : "", tag = name == eid ? eid : eid + ":" + name;
    jobject handle = nullptr;
    std::string r = WithFrame([&](JNIEnv* e) -> std::string {
        jobject o = e->CallStaticObjectMethod(g_host, g_create, J(e, eid.c_str()), J(e, name.c_str()), J(e, tag.c_str()), J(e, source));
        if (!o) return "0\nthe Java script host returned nothing";
        if (e->IsInstanceOf(o, g_stringClass)) return S(e, (jstring)o);
        handle = e->NewGlobalRef(o);
        return "";
    });
    if (!Result(r, err, cap, line)) return nullptr;
    return handle;
}

int CallInto(void* h, int what, float dt, char* err, int cap, int* line) {
    std::string r = WithFrame([&](JNIEnv* e) { return S(e, (jstring)e->CallStaticObjectMethod(g_host, g_call, (jobject)h, (jint)what, (jfloat)dt)); });
    return Result(r, err, cap, line) ? 1 : 0;
}

int Start(void* h, char* err, int cap, int* line) { return CallInto(h, 0, 0.0f, err, cap, line); }
int Update(void* h, float dt, char* err, int cap, int* line) { return CallInto(h, 1, dt, err, cap, line); }

int Reload(void* h, const char* source, char* err, int cap, int* line) {
    std::string r = WithFrame([&](JNIEnv* e) { return S(e, (jstring)e->CallStaticObjectMethod(g_host, g_reload, (jobject)h, J(e, source))); });
    return Result(r, err, cap, line) ? 1 : 0;
}

void Destroy(void* h) {
    JNIEnv* e = Env();
    if (!e || !h) return;
    e->CallStaticVoidMethod(g_host, g_destroy, (jobject)h);
    PendingException(e);
    e->DeleteGlobalRef((jobject)h);
}

}  // namespace

extern "C" HZ_EXPORT const HzScriptRuntime* HzGetScriptRuntime(const HzScriptApi* api) {
    if (!api || api->version != HZ_SCRIPT_API_VERSION) return nullptr;
    g_api = api;
    // a JVM can't be unloaded, and its threads call back into this library (the vfprintf hook): never let the host free it
    PinSelf();
    if (!g_vm && !StartJvm()) return nullptr;
    g_runtime.version = HZ_SCRIPT_API_VERSION;
    g_runtime.language = "java";
    g_runtime.name = "Java (JVM, javac)";
    g_runtime.Check = Check;
    g_runtime.Create = Create;
    g_runtime.Start = Start;
    g_runtime.Update = Update;
    g_runtime.Reload = Reload;
    g_runtime.Destroy = Destroy;
    return &g_runtime;
}
