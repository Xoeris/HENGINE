"""Bring HENGINE's native pieces up to date before the editor builds / publishes.

Run automatically by app/HENGINE.csproj (target SyncNatives, before every build) on Windows, Linux, and macOS so
`dotnet build`, `dotnet publish` and Builder/Xalme all ship current natives without requiring Windows to build.
Only stale pieces are rebuilt:

  * Windows host + win-* RID:
      - HENGINEAetheris.dll, HENGINEVolcane.dll, HENGINEEditMesh.dll, HENGINEViewport.dll, HENGINECore.exe,
        HENGINEScriptCSharp.dll, HENGINEScriptCpp.dll, HENGINEScriptJava.dll (MSBuild, Release x64)
      - HIDEEditorCore.dll (intern/editor-core, MSBuild)
  * Linux / macOS host (or any host targeting linux-* / osx-*):
      - Bridge/build-posix.py builds libHENGINEViewport, libHENGINEBridgeModeling, libHENGINETwoD,
        HENGINECore, libHENGINEScriptCSharp, libHENGINEScriptCpp, and (with JDK) libHENGINEScriptJava into
        Bridge/Binaries/<rid>/ (using native clang++/g++ on Linux/macOS, or Zig when cross-compiling)
  * All platforms:
      - HENGINE.Scripting (dotnet publish -> Bridge/Binaries/csharp + Binaries/csharp)
      - C++ script API headers (hengine.hpp + hz_script_api.h -> Binaries/cpp)
      - Java script API JAR (java/hengine.jar -> Bridge/Binaries/java + Binaries/java, when JDK is installed)

Usage: python3 sync-natives.py [--rid <RuntimeIdentifier>]
"""
import glob
import os
import platform
import shutil
import subprocess
import sys
import tempfile

APP = os.path.dirname(os.path.abspath(__file__))
VIEWPORT = os.path.join(APP, "Bridge", "viewport")
BRIDGE_BIN = os.path.join(APP, "Bridge", "Binaries")
DEST = [os.path.join(APP, "Binaries")]

AETHERIS = os.path.join(APP, "..", "intern", "aetheris")
VOLCANE = os.path.join(APP, "..", "intern", "volcane")
CORE_HOST = os.path.join(APP, "..", "intern", "engine-host")
SCRIPT_CS = os.path.join(APP, "..", "intern", "script-csharp")
SCRIPT_CPP = os.path.join(APP, "..", "intern", "script-cpp")
SCRIPT_JAVA = os.path.join(APP, "..", "intern", "script-java")
EDITOR_CORE = os.path.join(APP, "..", "intern", "editor-core")


def log(msg):
    print(f"[sync-natives] {msg}", flush=True)


def mtime(path):
    return os.path.getmtime(path) if os.path.exists(path) else 0.0


def newest(paths):
    return max((mtime(p) for p in paths), default=0.0)


def host_rid():
    s = platform.system().lower()
    m = platform.machine().lower()
    arch = "arm64" if m in ("aarch64", "arm64") else "x64"
    if s == "windows":
        return f"win-{arch}"
    if s == "darwin":
        return f"osx-{arch}"
    if s == "linux":
        return f"linux-{arch}"
    return ""


def normalize_rid(rid):
    if not rid:
        return host_rid()
    r = rid.lower()
    # Arch/Fedora/Ubuntu SDKs report arch-x64, fedora-x64, etc. when no -r is passed
    if r.startswith(("win-", "linux-", "osx-")):
        return r
    return host_rid()


def _sources(dirs, exts=("*.cpp", "*.h", "*.inc", "*.vcxproj")):
    return [p for d in dirs for ext in exts for p in glob.glob(os.path.join(d, ext))]


def viewport_sources():
    return _sources([VIEWPORT, AETHERIS, VOLCANE])


def find_msbuild():
    vswhere = os.path.join(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"), "Microsoft Visual Studio", "Installer", "vswhere.exe")
    if os.path.exists(vswhere):
        out = subprocess.run([vswhere, "-latest", "-products", "*", "-requires", "Microsoft.Component.MSBuild",
                              "-find", r"MSBuild\**\Bin\MSBuild.exe"], capture_output=True, text=True).stdout.strip().splitlines()
        if out:
            return out[0]
    hits = glob.glob(r"C:\Program Files\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\MSBuild.exe")
    return hits[0] if hits else None


def find_jdk():
    """A JDK (javac + jni.h): JAVA_HOME, javac on PATH, or standard install paths on Windows / Linux / macOS."""
    javac_name = "javac.exe" if os.name == "nt" else "javac"
    homes = []
    if os.environ.get("JAVA_HOME"):
        homes.append(os.environ["JAVA_HOME"])
    javac = shutil.which("javac")
    if javac:
        homes.append(os.path.dirname(os.path.dirname(os.path.realpath(javac))))
    if os.name == "nt":
        pf = os.environ.get("ProgramFiles", r"C:\Program Files")
        for vendor in ("Java", "Microsoft", "Eclipse Adoptium", "Zulu", "Amazon Corretto", "BellSoft", "OpenJDK"):
            homes += sorted(glob.glob(os.path.join(pf, vendor, "*jdk*")), reverse=True)
    elif sys.platform == "darwin":
        homes += sorted(glob.glob("/Library/Java/JavaVirtualMachines/*/Contents/Home"), reverse=True)
        homes += sorted(glob.glob("/opt/homebrew/opt/openjdk*/libexec/openjdk.jdk/Contents/Home"), reverse=True)
    else:
        homes += sorted(glob.glob("/usr/lib/jvm/*"), reverse=True)
    for h in homes:
        h = h.rstrip("\\/")
        if os.path.exists(os.path.join(h, "include", "jni.h")) and os.path.exists(os.path.join(h, "bin", javac_name)):
            os.environ["JAVA_HOME"] = h
            return h
    return None


def native_modules():
    java = [("HENGINEScriptJava", os.path.join(SCRIPT_JAVA, "HENGINEScriptJava.vcxproj"),
             _sources([SCRIPT_JAVA]) + [os.path.join(CORE_HOST, "hz_script_api.h")])] if find_jdk() else []
    return [
        ("HENGINEAetheris", os.path.join(AETHERIS, "HENGINEAetheris.vcxproj"), _sources([AETHERIS])),
        ("HENGINEVolcane", os.path.join(VOLCANE, "HENGINEVolcane.vcxproj"), _sources([VOLCANE])),
        ("HENGINEEditMesh", os.path.join(VIEWPORT, "HENGINEEditMesh.vcxproj"),
         [os.path.join(VIEWPORT, f) for f in ("edit_mesh.cpp", "edit_mesh.h", "HENGINEEditMesh.vcxproj")]),
        ("HENGINEViewport", os.path.join(VIEWPORT, "HENGINEViewport.vcxproj"), viewport_sources()),
        ("HENGINECore.exe", os.path.join(CORE_HOST, "HENGINECore.vcxproj"), _sources([CORE_HOST])),
        ("HENGINEScriptCSharp", os.path.join(SCRIPT_CS, "HENGINEScriptCSharp.vcxproj"),
         _sources([SCRIPT_CS]) + [os.path.join(CORE_HOST, "hz_script_api.h")]),
        ("HENGINEScriptCpp", os.path.join(SCRIPT_CPP, "HENGINEScriptCpp.vcxproj"),
         _sources([SCRIPT_CPP]) + [os.path.join(CORE_HOST, "hz_script_api.h")]),
    ] + java


def sync_windows_natives():
    for name, project, sources in native_modules():
        if not name.endswith(".exe"):
            name += ".dll"
        dll = os.path.join(BRIDGE_BIN, name)
        deps = [os.path.join(BRIDGE_BIN, d + ".dll") for d in ("HENGINEAetheris", "HENGINEVolcane", "HENGINEEditMesh")] if name == "HENGINEViewport.dll" else []
        if max(newest(sources), newest(deps)) > mtime(dll):
            msbuild = find_msbuild()
            if not msbuild:
                sys.exit(f"[sync-natives] MSBuild not found: install Visual Studio Build Tools (C++) to build {name}")
            log(f"building {name} (sources changed)")
            r = subprocess.run([msbuild, project, "-p:Configuration=Release", "-p:Platform=x64", "-v:m", "-nologo"])
            if r.returncode != 0:
                sys.exit(f"[sync-natives] {name} failed to build")
        for d in DEST:
            target = os.path.join(d, name)
            if os.path.isdir(d) and mtime(dll) > mtime(target):
                shutil.copy2(dll, target)
                log(f"copied {name} -> {os.path.relpath(target, APP)}")


def sync_editor_core_dll():
    dll = os.path.join(BRIDGE_BIN, "HIDEEditorCore.dll")
    sources = [p for ext in ("*.cpp", "*.h") for p in glob.glob(os.path.join(EDITOR_CORE, "src", ext))]
    sources.append(os.path.join(EDITOR_CORE, "HIDEEditorCore.vcxproj"))
    if newest(sources) > mtime(dll):
        msbuild = find_msbuild()
        if not msbuild:
            sys.exit("[sync-natives] MSBuild not found: install Visual Studio Build Tools (C++) to build HIDEEditorCore.dll")
        log("building HIDEEditorCore.dll (editor core sources changed)")
        r = subprocess.run([msbuild, os.path.join(EDITOR_CORE, "HIDEEditorCore.vcxproj"), "-p:Configuration=Release", "-p:Platform=x64", "-v:m", "-nologo"])
        if r.returncode != 0:
            sys.exit("[sync-natives] HIDEEditorCore.dll failed to build")
    for d in DEST:
        target = os.path.join(d, "HIDEEditorCore.dll")
        if os.path.isdir(d) and mtime(dll) > mtime(target):
            shutil.copy2(dll, target)
            log(f"copied HIDEEditorCore.dll -> {os.path.relpath(target, APP)}")


def sync_csharp_runtime():
    """HENGINE.Scripting (the managed half of the C# script runtime) and Roslyn: published into Bridge/Binaries/csharp,
    then copied into Binaries/csharp."""
    managed = os.path.join(SCRIPT_CS, "managed")
    out_dir = os.path.join(BRIDGE_BIN, "csharp")
    dll = os.path.join(out_dir, "HENGINE.Scripting.dll")
    if newest(_sources([managed], ("*.cs", "*.csproj"))) > mtime(dll):
        log("publishing HENGINE.Scripting (C# script runtime sources changed)")
        r = subprocess.run(["dotnet", "publish", os.path.join(managed, "HENGINE.Scripting.csproj"), "-c", "Release", "-o", out_dir, "--nologo", "-v:q"])
        if r.returncode != 0:
            sys.exit("[sync-natives] HENGINE.Scripting failed to build")
    for d in DEST:
        os.makedirs(d, exist_ok=True)
        target_dir = os.path.join(d, "csharp")
        os.makedirs(target_dir, exist_ok=True)
        copied = 0
        for src in glob.glob(os.path.join(out_dir, "*")):
            target = os.path.join(target_dir, os.path.basename(src))
            if os.path.isfile(src) and mtime(src) > mtime(target):
                shutil.copy2(src, target)
                copied += 1
        if copied:
            log(f"copied {copied} C# runtime file(s) -> {os.path.relpath(target_dir, APP)}")


def sync_java_runtime():
    """java/hengine.jar: compiled with javac --release 17 into Bridge/Binaries/java, then copied into Binaries/java."""
    jdk = find_jdk()
    if not jdk:
        log("no JDK found: Java scripts need one (javac + jni.h); skipping the Java runtime")
        return
    ext = ".exe" if os.name == "nt" else ""
    sources = glob.glob(os.path.join(SCRIPT_JAVA, "java", "hengine", "*.java"))
    out_dir = os.path.join(BRIDGE_BIN, "java")
    jar = os.path.join(out_dir, "hengine.jar")
    if newest(sources) > mtime(jar):
        log("building hengine.jar (Java script runtime sources changed)")
        with tempfile.TemporaryDirectory() as tmp:
            r = subprocess.run([os.path.join(jdk, "bin", "javac" + ext), "-g", "-encoding", "UTF-8", "--release", "17", "-d", tmp] + sources)
            if r.returncode != 0:
                sys.exit("[sync-natives] hengine.jar failed to compile")
            os.makedirs(out_dir, exist_ok=True)
            r = subprocess.run([os.path.join(jdk, "bin", "jar" + ext), "--create", "--file", jar, "-C", tmp, "."])
            if r.returncode != 0:
                sys.exit("[sync-natives] hengine.jar failed to pack")
    for d in DEST:
        os.makedirs(d, exist_ok=True)
        target = os.path.join(d, "java", "hengine.jar")
        os.makedirs(os.path.dirname(target), exist_ok=True)
        if mtime(jar) > mtime(target):
            shutil.copy2(jar, target)
            log(f"copied hengine.jar -> {os.path.relpath(target, APP)}")


def sync_cpp_headers():
    """The C++ script API that C++ GAME scripts compile against: hengine.hpp + hz_script_api.h into Binaries/cpp."""
    for d in DEST:
        os.makedirs(d, exist_ok=True)
        target_dir = os.path.join(d, "cpp")
        os.makedirs(target_dir, exist_ok=True)
        for src in (os.path.join(SCRIPT_CPP, "include", "hengine.hpp"), os.path.join(CORE_HOST, "hz_script_api.h")):
            target = os.path.join(target_dir, os.path.basename(src))
            if mtime(src) > mtime(target):
                shutil.copy2(src, target)
                log(f"copied {os.path.basename(src)} -> {os.path.relpath(target, APP)}")


def sync_posix(rid):
    log(f"syncing POSIX natives for {rid}")
    for attempt in range(3):
        r = subprocess.run([sys.executable, os.path.join(APP, "Bridge", "build-posix.py"), rid], cwd=os.path.join(APP, "Bridge"))
        if r.returncode == 0:
            return
        log(f"build-posix.py failed (attempt {attempt + 1}/3), retrying")
    sys.exit(f"[sync-natives] build-posix.py failed for {rid}")


def main():
    rid_arg = ""
    if "--rid" in sys.argv:
        i = sys.argv.index("--rid")
        rid_arg = sys.argv[i + 1] if i + 1 < len(sys.argv) else ""
    rid = normalize_rid(rid_arg)

    if os.name == "nt" and rid.startswith("win"):
        sync_windows_natives()
        sync_editor_core_dll()
    elif rid and not rid.startswith("win"):
        sync_posix(rid)

    sync_csharp_runtime()
    sync_cpp_headers()
    sync_java_runtime()
    log(f"natives up to date ({rid})")


if __name__ == "__main__":
    main()
