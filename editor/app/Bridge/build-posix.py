"""Builds the Linux / macOS native binaries and shared libraries.

    python3 build-posix.py [rid ...]     (default: current host RID on Linux/macOS, or all 4 POSIX RIDs when cross-compiling)

On Linux / macOS, building for the current host RID uses the native C++ compiler (clang++ / g++) directly with zero
external dependencies. Cross-compiling for another RID (or from Windows) uses Zig (`python -m ziglang` or `zig` on PATH).

Output: Bridge/Binaries/<rid>/
  - libHENGINEViewport(.so/.dylib)
  - libHENGINEBridgeModeling(.so/.dylib)
  - libHENGINETwoD(.so/.dylib)
  - HENGINECore (executable)
  - libHENGINEScriptCSharp(.so/.dylib)
  - libHENGINEScriptCpp(.so/.dylib)
  - libHENGINEScriptJava(.so/.dylib)   [when JDK headers (jni.h) are available]

HENGINE.csproj packages Bridge/Binaries/<rid>/ for that RID.
"""
import glob
import os
import platform
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
INTERN = os.path.abspath(os.path.join(HERE, "..", "..", "intern"))
AETHERIS = os.path.join(INTERN, "aetheris")
VOLCANE = os.path.join(INTERN, "volcane")
CORE_HOST = os.path.join(INTERN, "engine-host")
SCRIPT_CS = os.path.join(INTERN, "script-csharp")
SCRIPT_CPP = os.path.join(INTERN, "script-cpp")
SCRIPT_JAVA = os.path.join(INTERN, "script-java")

TARGETS = {
    "linux-x64": ("x86_64-linux-gnu.2.17", ".so"),
    "linux-arm64": ("aarch64-linux-gnu.2.17", ".so"),
    "osx-x64": ("x86_64-macos.11.0", ".dylib"),
    "osx-arm64": ("aarch64-macos.11.0", ".dylib"),
}
COMMON_SHARED = ["-shared", "-fPIC", "-O2", "-g0", "-std=c++17", "-fvisibility=hidden"]
COMMON_EXE = ["-O2", "-g0", "-std=c++17"]
EXPORT = '-D__declspec(x)=__attribute__((visibility("default")))'


def host_rid() -> str:
    sys_name = platform.system().lower()
    mach = platform.machine().lower()
    arch = "arm64" if mach in ("aarch64", "arm64") else "x64"
    if sys_name == "linux":
        return f"linux-{arch}"
    if sys_name == "darwin":
        return f"osx-{arch}"
    return ""


def find_zig_cmd():
    r = subprocess.run([sys.executable, "-c", "import ziglang"], capture_output=True)
    if r.returncode == 0:
        return [sys.executable, "-m", "ziglang", "c++"]
    zig = shutil.which("zig")
    if zig:
        return [zig, "c++"]
    return None


def find_native_cxx():
    env_cxx = os.environ.get("CXX")
    if env_cxx and shutil.which(env_cxx):
        return env_cxx
    for c in ("clang++", "g++", "c++"):
        p = shutil.which(c)
        if p:
            return p
    return None


def find_jdk_includes(rid: str):
    """Returns include flags for jni.h + platform jni_md.h when a JDK matching rid's OS is installed."""
    plat_dir = "darwin" if rid.startswith("osx-") else "linux"
    homes = []
    if os.environ.get("JAVA_HOME"):
        homes.append(os.environ["JAVA_HOME"])
    javac = shutil.which("javac")
    if javac:
        homes.append(os.path.dirname(os.path.dirname(os.path.realpath(javac))))
    if sys.platform == "darwin":
        homes += sorted(glob.glob("/Library/Java/JavaVirtualMachines/*/Contents/Home"), reverse=True)
        homes += sorted(glob.glob("/opt/homebrew/opt/openjdk*/libexec/openjdk.jdk/Contents/Home"), reverse=True)
    else:
        homes += sorted(glob.glob("/usr/lib/jvm/*"), reverse=True)
    for h in homes:
        inc = os.path.join(h, "include")
        md = os.path.join(inc, plat_dir)
        if os.path.isfile(os.path.join(inc, "jni.h")) and os.path.isfile(os.path.join(md, "jni_md.h")):
            return ["-I" + inc, "-I" + md]
    return None


def mtime(path: str) -> float:
    return os.path.getmtime(path) if os.path.exists(path) else 0.0


def newest(paths) -> float:
    return max((mtime(p) for p in paths), default=0.0)


def targets_for(rid: str):
    """Returns list of (name, is_exe, srcs, deps_for_mtime, flags, link_libs)."""
    vp = os.path.join(HERE, "viewport")
    twod = os.path.join(HERE, "twod")
    tp = os.path.join(HERE, "thirdparty")
    is_linux = rid.startswith("linux-")
    dl_libs = ["-lpthread", "-ldl"] if is_linux else ["-lpthread"]

    manifold_src = [
        os.path.join(tp, "manifold", "src", f)
        for f in sorted(os.listdir(os.path.join(tp, "manifold", "src")))
        if f.endswith(".cpp")
    ]
    vp_srcs = (
        [os.path.join(vp, "hengine_viewport.cpp"), os.path.join(vp, "edit_mesh.cpp")]
        + [os.path.join(AETHERIS, f"aetheris_{m}.cpp") for m in ("bvh", "material", "light", "integrator", "film", "job", "gpu")]
        + [os.path.join(VOLCANE, f"volcane_{m}.cpp") for m in ("bvh", "cluster", "film", "gpu", "integrator", "job", "light", "material")]
    )
    vp_deps = vp_srcs + [p for d in (vp, AETHERIS, VOLCANE) for ext in ("*.h", "*.inc") for p in glob.glob(os.path.join(d, ext))]

    core_srcs = [
        os.path.join(CORE_HOST, f)
        for f in (
            "hz_json.cpp", "hz_main.cpp", "hz_ipc.cpp", "hz_render_loop.cpp", "hz_viewport_api.cpp",
            "hz_state.cpp", "hz_nav.cpp", "hz_input.cpp", "hz_cmd_view.cpp", "hz_cmd_scene.cpp",
            "hz_modes.cpp", "hz_physics.cpp", "hz_game.cpp", "hz_hrender.cpp",
        )
    ]
    core_deps = core_srcs + glob.glob(os.path.join(CORE_HOST, "*.h"))

    items = [
        ("libHENGINEViewport", False, vp_srcs, vp_deps, [], dl_libs),
        (
            "libHENGINEBridgeModeling",
            False,
            [os.path.join(HERE, f) for f in ("ui_bridge_modeling_libigl.cpp", "ui_bridge_modeling_manifold.cpp", "ui_bridge_modeling_remesh.cpp")]
            + manifold_src,
            [os.path.join(HERE, f) for f in ("ui_bridge_modeling_libigl.cpp", "ui_bridge_modeling_manifold.cpp", "ui_bridge_modeling_remesh.cpp")]
            + manifold_src,
            [
                EXPORT,
                "-DMANIFOLD_PAR=-1",
                "-DNDEBUG",
                "-D_USE_MATH_DEFINES",
                "-I" + os.path.join(tp, "eigen"),
                "-I" + os.path.join(tp, "libigl", "include"),
                "-I" + os.path.join(tp, "manifold", "include"),
            ],
            ["-lpthread"],
        ),
        (
            "libHENGINETwoD",
            False,
            [os.path.join(twod, "hengine_twod.cpp")],
            [os.path.join(twod, "hengine_twod.cpp")],
            [],
            [],
        ),
        ("HENGINECore", True, core_srcs, core_deps, [], dl_libs),
        (
            "libHENGINEScriptCSharp",
            False,
            [os.path.join(SCRIPT_CS, "hz_script_csharp.cpp")],
            [os.path.join(SCRIPT_CS, "hz_script_csharp.cpp"), os.path.join(CORE_HOST, "hz_script_api.h")],
            [],
            dl_libs,
        ),
        (
            "libHENGINEScriptCpp",
            False,
            [os.path.join(SCRIPT_CPP, "hz_script_cpp.cpp")],
            [os.path.join(SCRIPT_CPP, "hz_script_cpp.cpp"), os.path.join(CORE_HOST, "hz_script_api.h")],
            [],
            dl_libs,
        ),
    ]

    jni_flags = find_jdk_includes(rid)
    if jni_flags:
        items.append((
            "libHENGINEScriptJava",
            False,
            [os.path.join(SCRIPT_JAVA, "hz_script_java.cpp")],
            [os.path.join(SCRIPT_JAVA, "hz_script_java.cpp"), os.path.join(CORE_HOST, "hz_script_api.h")],
            jni_flags,
            dl_libs,
        ))
    else:
        print(f"== {rid}: skipping libHENGINEScriptJava (no JDK jni.h for {rid})", flush=True)

    return items


def build_hrender(rid: str, failed: list) -> None:
    """libHENGINERender (the new engine's editor viewport, E2) from Source/ through CMake, for the host RID only.
    Optional: without CMake or Vulkan the Editor keeps using HENGINEViewport."""
    import glob as _glob
    cmake = shutil.which("cmake") or next(iter(sorted(_glob.glob("/opt/android-sdk/cmake/*/bin/cmake"), reverse=True)), None)
    if not cmake:
        print("== libHENGINERender skipped: no cmake (the Editor keeps using HENGINEViewport)")
        return
    root = os.path.abspath(os.path.join(HERE, "..", "..", ".."))
    bdir = os.path.join(root, "build-render")
    ext = TARGETS[rid][1]
    out = os.path.join(HERE, "Binaries", rid, "libHENGINERender" + ext)
    gen = ["-G", "Ninja"] if shutil.which("ninja") else []
    r = subprocess.run([cmake, "-S", os.path.join(root, "Source"), "-B", bdir, *gen, "-DCMAKE_BUILD_TYPE=Release", "-DHENGINE_SDL=OFF"], capture_output=True, text=True)
    if r.returncode == 0:
        r = subprocess.run([cmake, "--build", bdir, "--target", "HLIBEngineRendering"], capture_output=True, text=True)
    lib = os.path.join(bdir, "hlib", "engine", "Rendering", "libHENGINERender" + ext)
    if r.returncode != 0 or not os.path.isfile(lib):
        print((r.stdout or "")[-1500:] + (r.stderr or "")[-1500:])
        failed.append(f"{rid}/libHENGINERender")
        return
    if not os.path.isfile(out) or mtime(lib) > mtime(out):
        shutil.copy2(lib, out)
        print(f"== {rid}: libHENGINERender{ext} (cmake)")


def main() -> int:
    force = "--force" in sys.argv
    args = [a for a in sys.argv[1:] if a != "--force"]
    hrid = host_rid()
    if args:
        rids = args
    elif hrid in TARGETS:
        rids = [hrid]
    else:
        rids = list(TARGETS)

    zig_cmd = find_zig_cmd()
    native_cxx = find_native_cxx()
    failed = []

    for rid in rids:
        if rid not in TARGETS:
            print(f"Unknown POSIX RID: {rid}", file=sys.stderr)
            failed.append(rid)
            continue
        triple, ext = TARGETS[rid]
        out_dir = os.path.join(HERE, "Binaries", rid)
        os.makedirs(out_dir, exist_ok=True)

        use_native = (rid == hrid) and (native_cxx is not None)
        if not use_native and not zig_cmd:
            print(f"Cannot build {rid}: need native clang++/g++ (for host {hrid}) or zig/ziglang for cross-compilation", file=sys.stderr)
            failed.append(rid)
            continue

        for name, is_exe, srcs, deps, flags, link_libs in targets_for(rid):
            out = os.path.join(out_dir, name if is_exe else (name + ext))
            if not force and os.path.isfile(out) and newest(deps + [__file__]) <= mtime(out):
                continue

            base_flags = list(COMMON_EXE if is_exe else COMMON_SHARED)
            if not rid.startswith("osx-"):
                base_flags.append("-s")

            if use_native:
                cmd = [native_cxx, *base_flags, *flags, *srcs, "-o", out, *link_libs]
            else:
                cmd = [*zig_cmd, "-target", triple, *base_flags, *flags, *srcs, "-o", out, *link_libs]

            print(f"== {rid}: {os.path.basename(out)} ({'native ' + os.path.basename(native_cxx) if use_native else 'zig'})", flush=True)
            r = subprocess.run(cmd, capture_output=True, text=True)
            errors = [l for l in (r.stderr or "").splitlines() if " error:" in l]
            if r.returncode != 0 or not os.path.isfile(out):
                print("\n".join(errors[:25]) or r.stderr[-2500:])
                failed.append(f"{rid}/{name}")
            elif is_exe:
                os.chmod(out, 0o755)

    build_hrender(hrid, failed)
    print("failed: " + ", ".join(failed) if failed else "all built")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
