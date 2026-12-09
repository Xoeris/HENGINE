// HENGINE Core - loading HENGINEViewport (.dll / .so / .dylib) and resolving its exports.
#include "hz_viewport_api.h"

#include <mutex>

namespace hz {

ViewportApi g_vp;

#ifdef _WIN32
static std::wstring ExeDir() {
    wchar_t path[MAX_PATH * 4];
    DWORD n = GetModuleFileNameW(nullptr, path, (DWORD)(sizeof path / sizeof path[0]));
    std::wstring s(path, n);
    size_t slash = s.find_last_of(L"\\/");
    return slash == std::wstring::npos ? L"." : s.substr(0, slash);
}

bool LoadViewportApi(std::string* err) {
    static std::mutex m;
    std::lock_guard<std::mutex> lock(m);
    if (g_vp.dll) return true;
    // the viewport DLL links HENGINEAetheris / HENGINEVolcane / HENGINEEditMesh, which sit next to it
    std::wstring dir = ExeDir();
    SetDllDirectoryW(dir.c_str());
    HMODULE h = LoadLibraryW((dir + L"\\HENGINEViewport.dll").c_str());
    if (!h) {
        if (err) *err = "HENGINEViewport.dll could not be loaded (error " + std::to_string(GetLastError()) + ")";
        return false;
    }
#define HZ_VP_RESOLVE(ret, name, params) g_vp.name = reinterpret_cast<ret(*) params>(GetProcAddress(h, "Aetheris_Viewport_" #name));
    HZ_VIEWPORT_EXPORTS(HZ_VP_RESOLVE)
#undef HZ_VP_RESOLVE
    g_vp.dll = h;   // published last: other threads test dll before using the table
    if (!g_vp.Attach || !g_vp.RenderFrame || !g_vp.Present) {
        if (err) *err = "HENGINEViewport.dll is missing Attach / RenderFrame / Present";
        return false;
    }
    return true;
}
#else
bool LoadViewportApi(std::string* err) {
    static std::mutex m;
    std::lock_guard<std::mutex> lock(m);
    if (g_vp.dll) return true;
    std::string libName = std::string("libHENGINEViewport") + SharedLibExt();
    std::string path = ExeDirUtf8() + "/" + libName;
    std::string dlErr;
    LibHandle h = OpenLib(path, &dlErr);
    if (!h) {
        if (err) *err = libName + " could not be loaded (" + dlErr + ")";
        return false;
    }
#define HZ_VP_RESOLVE(ret, name, params) g_vp.name = reinterpret_cast<ret(*) params>(FindSym(h, "Aetheris_Viewport_" #name));
    HZ_VIEWPORT_EXPORTS(HZ_VP_RESOLVE)
#undef HZ_VP_RESOLVE
    g_vp.dll = h;   // published last: other threads test dll before using the table
    if (!g_vp.AttachOffscreen || !g_vp.RenderOffscreen) {
        if (err) *err = libName + " is missing AttachOffscreen / RenderOffscreen";
        return false;
    }
    return true;
}
#endif

void BindNativeViewportApi(LibHandle h) {
    if (!h || g_vp.dll) return;
#define HZ_VP_RESOLVE(ret, name, params) g_vp.name = reinterpret_cast<ret(*) params>(FindSym(h, "HR_Vp_" #name));
    HZ_VIEWPORT_EXPORTS(HZ_VP_RESOLVE)
#undef HZ_VP_RESOLVE
    g_vp.dll = h;   // published last, as in LoadViewportApi
}

}  // namespace hz
