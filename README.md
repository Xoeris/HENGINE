# HENGINE (Horizone Engine)

HENGINE is a cross-platform game engine and 3D content creation tool from Xoeris. It is two programs and a library:
a Hub that manages projects and engine versions, a Blender-style 3D Editor, and a C++ engine host that does the actual
rendering, simulation and scripting. The engine runtime itself (core, shader compiler, graphics abstraction, scene,
renderer) now lives in [HLIB](../../../libraries/open-source/HLIB) as `HLIB.Engine`, so that other software can reuse it;
HENGINE builds on it.

The goal is one engine and one architecture over many kinds of hardware: HENGINE owns its API, its shader language
(HSL), its renderer and its scene formats, and uses Vulkan and OpenGL ES only as the way to reach the GPU.
Compatibility has priority over peak features. Target platforms are Windows, Linux and Android.

The source is public and the license is proprietary: you can read, build and run it for yourself, but you cannot
redistribute it or reuse it. See [License](#license).

> Status: in active rebuild, not production ready. The Hub and Editor come from an earlier HENGINE code base, and the
> engine under them is being rewritten module by module. Linux x64 is the only platform where the rebuilt engine has been
> built and tested. Android builds the engine libraries and tests but not the Editor. The rebuilt code has not been
> built on Windows. Phase by phase state is in [ROADMAP.md](ROADMAP.md).

## What it can do

| Part | What you do with it | What does the work |
|---|---|---|
| Hub | Create and open projects, pick an engine version, start from a template, change settings | C#, Avalonia |
| Editor | Model, sculpt, paint, rig, animate, light, simulate weather and particles, render, test a game in game mode | C#, Avalonia, over the engine host |
| Engine host (`HENGINECore`) | Hold the scene, run the viewport renderer, physics, offline renders and scripts for the Editor | C++, separate process, protocol HIPC |
| Viewport | See the scene live in hybrid, native or legacy mode | `libHENGINERender` (new) and `libHENGINEViewport` (earlier) |
| Offline renderers | Produce a path-traced image (F12) | Aetheris and Volcane back ends |
| Scripting | Write game logic in C#, C++ or Java | three script runtimes in the host |
| HSL and the shader node graph | Author materials as nodes or as text, and see the generated HSL | HSL compiler in HLIB |
| Engine library | Compile shaders, talk to Vulkan or OpenGL ES through one interface, store a scene, cull, render | `HLIB.Engine` |
| File formats | Open and save `.hetrd`, `.hzproj`, `.hscene` and exchange glTF, FBX, OBJ, STL, PLY, Collada, Alembic, USD, X3D and STEP | Editor and engine host |
| Installer and uninstaller | Put HENGINE on a machine and remove it | C#, Avalonia |

Engine systems in one place: logging, errors and memory tracking; a job system; the HSL compiler with reflection; a render
hardware interface with Vulkan and OpenGL ES backends and a conformance test between them; an entity-component scene with
hierarchy, serialization and frustum culling; and an application layer. Planned and not built: asset pipeline, world
streaming, physics as an engine module, animation, audio, input and a build system. The Editor's physics and animation
tools exist today in the earlier host code.

## Contents

- [What it can do](#what-it-can-do)
- [What the Editor contains](#what-the-editor-contains)
- [How the pieces fit together](#how-the-pieces-fit-together)
- [The engine in HLIB](#the-engine-in-hlib)
- [HSL, the shader language](#hsl-the-shader-language)
- [Viewport renderers](#viewport-renderers)
- [Platform support](#platform-support)
- [Repository layout](#repository-layout)
- [Building](#building)
- [Running](#running)
- [Testing](#testing)
- [Not included in this repository](#not-included-in-this-repository)
- [Documentation](#documentation)
- [License](#license)

## What the Editor contains

The Hub is the front door: projects, engine versions, templates and settings. It launches the Editor.

The Editor is a Blender-style workspace. The code base contains tools for the areas below. Most of them come from the
earlier code base, and the automated tests cover only part of them (see [Testing](#testing)), so read the table as what
the Editor includes, not as a list of verified features.

| Area | Tools |
| --- | --- |
| Modeling | Object Mode transforms with gizmos and pivot modes, Edit Mode (vertex, edge, face), modifiers, geometry nodes, shape keys |
| Sculpting and painting | Sculpt brushes and masks, 2D paint window, Grease Pencil, UV editing (3D texture paint is not available yet) |
| Characters and animation | Rigging, skinning and weight paint, timeline, keyframes, drivers, non-linear animation, sequencer |
| Look development | Materials, shader node graph, lights, physical sky, volumetric clouds, post-processing, compositor |
| Simulation and effects | Physics, particles, VFX objects, weather (rain, snow, lightning, fog), storm and tornado, time control |
| Rendering | Real-time viewport, offline path-traced render (F12) |
| Game development | Game mode with physics, scripting in C#, C++ and Java |
| Production | Motion tracking, video textures, project save and load with autosave |
| Import and export | `.hetrd`, `.hzproj`, glTF and GLB, FBX, OBJ, STL, PLY, Collada, Alembic, USD, X3D, STEP |

Keyboard shortcuts and navigation follow Blender conventions, see the [user guide](Documentation/UserGuide). The
interface is translated through language packs in `shared/Languages`. The Hub and the Editor contain a sign-in flow for a Xoeris
account (`hub/app/Services/Auth`).

## How the pieces fit together

```
 HENGINE Hub  (C#, Avalonia)
      |  launches with a signed token
      v
 HENGINE Editor  (C#, Avalonia)
      |  HIPC: one JSON message per line over stdin / stdout
      |  viewport pixels: shared memory (Linux) or a child window (Windows)
      v
 HENGINECore  (C++ engine host, separate process)
      |-- libHENGINERender     new renderer: HLIB.Engine Rendering + Shaders + RHI
      |-- libHENGINEViewport   earlier OpenGL viewport (still the default, see below)
      |-- offline renderers    Aetheris / Volcane
      '-- script runtimes      C#, C++, Java
```

The Editor and the engine host are separate processes on purpose. An engine crash does not take the Editor down, and the .NET runtime stays out of the engine, which is also what lets
the engine run without a UI in tests and on Android. The price is a protocol: HIPC is deliberately plain, one JSON object per line over
the child's standard streams, so it can be driven from a script. The `Tests/e5_*.py` checks do exactly that, with no
UI at all. Pixels do not go through the protocol: on Linux the host writes the frame into shared memory and the Editor
reads it, on Windows the host owns a child window. The Hub starts the Editor with a short-lived signed token in `HENGINE_HUB_TOKEN`, and the Editor refuses to start
without a valid one unless `HENGINE_ALLOW_DIRECT=1` is set for development.

## The engine in HLIB

`Source/` in this repository now holds only the CMake entry point and the sample program. It finds HLIB through the
`HLIB_DIR` CMake variable (a relative path by default, `libraries/open-source/HLIB` in the Xoeris workspace) and builds
`HLIB.Engine` from there, using the Khronos Vulkan headers vendored in `ThirdParty/`.

| Module | Role | State |
| --- | --- | --- |
| Core (`HLIB::Engine::Core`, `Memory`, `Threading`, `Serialization`, `Platform`) | Logging, errors, platform detection, memory tracking, job system, math, JSON | Working on Linux and Android |
| Shaders (`HLIB::Engine::Shaders`) | HSL compiler and the `hslc` tool | HSL 1.1 working |
| RHI (`HLIB::Engine::RHI`) | Vulkan 1.0 and OpenGL ES 3.0 backends, buffers, textures, render targets, MSAA, readback | Partial: no swapchain presentation or mipmaps yet |
| Scene (`HLIB::Engine::Scene`, `ECS`, `Components`) | Generational entity handles, sparse-set components, hierarchy, `.hscene` and `.hzproj` | Core working |
| API (`HLIB::Engine::API`) | Application-facing C++ layer | Early |
| Rendering | Editor viewport renderer, native scene, Edit Mode mesh code | In progress |
| Prototype001 (`Source/Samples`) | Lit, textured scene with distance level of detail and culling | Working |

How each module works is described in the HLIB README. Two details worth knowing here: entity handles carry a 12-bit
generation so a stale handle never aliases a new entity, and Prototype001 culls about 37 of its 225 towers per frame with
a six-plane sphere test. Planned modules (asset pipeline, world streaming, physics, animation, audio, input and a build
system) are specified in [ARCHITECTURE.md](Documentation/ARCHITECTURE.md).

## HSL, the shader language

HSL (Horizone Shading Language) is HENGINE's own shading language. One source compiles to SPIR-V for Vulkan and GLSL ES
for OpenGL ES, and the compiler returns the resource layout (reflection) with a std140 offset for every material property,
so a material can set a property by name without parsing shader text. Shaders can be compiled into variants with
`#ifdef`, and three hardware profiles restrict the language so a shader meant for a weak GPU fails at compile time.

```
shader EditorBackground {
    properties { color Top; color Bottom; }
    attributes { float2 position; }
    varyings   { float t; }
    vertex {
        vary.t = attr.position.y * 0.5 + 0.5;
        return float4(attr.position, 0.999, 1.0);
    }
    fragment {
        return float4(mix(Bottom.rgb, Top.rgb, smoothstep(0.35, 1.0, vary.t)), 1.0);
    }
}
```

Specification: [HSL-1.1.md](Documentation/HSL-1.1.md), written to match the compiler. In the Editor, the shader node graph
generates HSL, and View, Show HSL displays it. SPIR-V output needs glslang at build time; without it only GLSL ES is
produced.

## Viewport renderers

The Editor viewport is moving from the earlier OpenGL renderer to the new one. Select a mode with the `HENGINE_RENDERER`
environment variable:

| Value | What happens |
| --- | --- |
| not set (default) | Hybrid. The new renderer draws the viewport with 4x MSAA; the earlier library keeps the scene and editing features and draws what the new one cannot yet. |
| `native` | Preview. Only the new renderer and its own scene; the earlier library is never loaded. |
| `legacy` | Only the earlier renderer. |

Native mode handles Object Mode editing, Edit Mode, sculpting, weight paint, particles, rain, snow, fog, lightning, VFX
objects and Grease Pencil. Some visuals are still missing in it (rain splashes and wet ground, lightning sparks and
bloom, tornado debris among them), which is why it is not the default. The current list is in [ROADMAP.md](ROADMAP.md).

## Architecture and flows

The diagrams follow `hub/app/EngineLauncher.cs`, `shared/HubToken.cs`, `editor/app/Core`, and `editor/intern/engine-host`.

### Processes and layers

```mermaid
flowchart TD
    Hub["HENGINE Hub, Avalonia: projects, engine versions, templates"] -->|"starts with HENGINE_HUB_TOKEN"| Ed["HENGINE Editor, Avalonia"]
    Ed --> Ctl["HENGINEController"]
    Ctl -->|"stdin: one JSON line per message"| Core["HENGINECore, C++ engine host, child process"]
    Core -->|"stdout: events and logs"| Ctl
    Core --> HR["libHENGINERender, new renderer on HLIB.Engine"]
    Core --> VP["libHENGINEViewport, earlier OpenGL viewport"]
    Core --> Off["Offline renderers: Aetheris, Volcane"]
    Core --> Scr["Script runtimes: C#, C++, Java"]
    Core -->|"Linux: shared memory frames"| Ov["OffscreenViewport control in the Editor"]
    Core -->|"Windows: child window"| Vh["ViewportHost in the Editor"]
    Ed --> Ov
    Ed --> Vh
```

### Starting the Editor from the Hub

```mermaid
sequenceDiagram
    participant U as User
    participant H as Hub, EngineLauncher
    participant E as Editor, HubGate
    participant C as HENGINEController
    participant K as HENGINECore
    U->>H: open a project, a template or an engine version
    H->>H: find an installed HEEditor, else a dev build
    H->>E: start it with HENGINE_HUB_TOKEN = unixSeconds.HMAC-SHA256
    E->>E: HENGINE_ALLOW_DIRECT=1?
    alt not set
        E->>E: token valid: age from -60 s to 600 s and the MAC matches
        opt token missing or invalid
            E-->>U: message "can only be started from HENGINE Hub", exit
        end
    end
    E->>C: StartEngineAsync
    C->>K: start the host process
    C->>K: {"type": "ipc_hello", "protocol": 1}
    K-->>C: protocol version
    alt versions differ
        C-->>E: log a mismatch, update the Editor and HENGINECore together
    end
```

### HIPC command dispatch

```mermaid
flowchart TD
    A["Editor action, for example move a vertex"] --> B["SendMessage: one JSON object, one line, to the host's stdin"]
    B --> C["Host reads a line and parses the JSON"]
    C --> D{"Handler registered for the type?"}
    D -->|"ipc_* in a table"| E["Run it: view, scene, mode or game command"]
    D -->|no| F["Log the unknown type"]
    E --> G["Update scene state and the active renderer"]
    G --> H["Emit events as JSON lines: selection_update, render_device, first_frame, viewport_ready"]
    H --> I["Controller raises MessageReceived, the UI updates"]
```

About a hundred commands are registered, grouped as View (navigation, selection, gizmo, scene camera), Scene (meshes, materials, rig, lights, VFX, world, weather, particles), Modes (Edit, Sculpt, Grease Pencil, F12 render) and Game (play, physics, scripts).

### Viewport frames on Linux

```mermaid
sequenceDiagram
    participant E as OffscreenViewport
    participant K as Host
    participant R as Render thread
    E->>K: ipc_attach_viewport with offscreen, shm path, width, height
    K->>K: start the native renderer, or load the viewport library
    K->>R: StartOffscreenRenderLoop
    loop at the display refresh rate, from xrandr, HENGINE_MAX_FPS overrides
        R->>R: size changed? resize the renderer
        R->>R: NavStep, camera advances once per frame
        R->>R: render into the next of 3 slots in the mapped file
        R->>R: write width, height and a sequence number in the 32-byte header
        E->>E: read the newest slot straight from the mapping into a WriteableBitmap
    end
    R-->>E: first_frame once a frame at the requested size was presented
```

The file starts with the magic `HZVP`. On Windows there is no copy: the host owns a window and the Editor re-parents it into its own.

### Choosing the viewport renderer

```mermaid
flowchart TD
    A["Viewport attach"] --> B{"HENGINE_RENDERER"}
    B -->|native| N["Load libHENGINERender only, bind the native scene to every Editor command, legacy library never loaded"]
    B -->|legacy| L["HENGINEViewport only"]
    B -->|"not set: hybrid"| C["Load libHENGINERender and HENGINEViewport"]
    C --> D{"Render library and read-only state exports present?"}
    D -->|no| L
    D -->|yes| E["HR_Create with a scene source reading from HENGINEViewport"]
    E --> F["New renderer draws, 4x MSAA"]
    E --> G["Legacy library keeps the scene and editing and draws what the new one cannot yet"]
```

### HSL shader pipeline

```mermaid
flowchart LR
    S["HSL source: properties, attributes, varyings, vertex, fragment"] --> P["hslc front end, #ifdef variants"]
    P --> Prof["Hardware profile check, fails at compile time"]
    Prof --> G["GLSL ES"]
    Prof --> V["SPIR-V, only when glslang is available at build time"]
    Prof --> Ref["Reflection: std140 offset per material property"]
    G --> GL["OpenGL ES backend"]
    V --> VK["Vulkan backend"]
    Ref --> Mat["Material sets a property by name"]
    NG["Shader node graph in the Editor"] --> S
```

### User flows

```mermaid
flowchart LR
    subgraph U1["Open a project"]
        a1["Hub, Projects"] --> a2["Choose a project or a template"] --> a3["Editor opens with the scene"]
    end
    subgraph U2["Edit a scene"]
        b1["Pick Object, Edit, Sculpt or Paint mode"] --> b2["Work in the viewport, Blender-style keys"] --> b3["Each action goes to the host as a HIPC command"] --> b4["Autosave, save as .hzproj"]
    end
    subgraph U3["Render"]
        c1["Set up lights, materials and camera"] --> c2["F12"] --> c3["Offline path-traced render window"]
    end
    subgraph U4["Test without the UI"]
        d1["python3 Tests/e5_name.py HENGINECore"] --> d2["Script sends HIPC lines to the host"] --> d3["Check the replies"]
    end
```

## Platform support

| Platform | Engine | Editor and Hub |
| --- | --- | --- |
| Linux x64 | Built and tested (NVIDIA RTX 4060, Vulkan and OpenGL ES) | Main development platform |
| Android arm64 | Builds; core tests and the prototype ran on an Adreno 825 (OpenGL ES) | Not applicable |
| Windows | Not yet built in this rebuild | Project files and Windows code paths exist; not verified in this rebuild |

After the engine moved into HLIB, the migration log records the Linux CTest run as passing. This README did not rerun
it. The Editor behaviour checks (`e5_*`), the golden screenshots, Android and Windows were not rerun.

## Repository layout

| Path | Contents |
| --- | --- |
| `hub/app` | HENGINE Hub (Avalonia) |
| `editor/app` | HENGINE Editor (Avalonia) |
| `editor/app/Bridge` | Native build script and third-party geometry libraries (Eigen, libigl, Manifold) |
| `editor/intern/engine-host` | `HENGINECore`, the engine host process |
| `editor/intern/aetheris`, `editor/intern/volcane` | Offline rendering back ends |
| `editor/intern/script-*` | C#, C++ and Java scripting runtimes |
| `Source/` | CMake entry point and Prototype001; the engine itself is in HLIB |
| `shared/` | UI code, icons and language packs shared by the Hub and the Editor |
| `installer`, `uninstaller` | Installer and uninstaller (Avalonia) |
| `Tests/` | Screenshot, protocol and editor behaviour tests |
| `ThirdParty/` | Khronos Vulkan headers, used when the system has none |
| `Documentation/` | Architecture, shader language specification, user guide, backlog |

## Building

Requirements: .NET 8 SDK for the Hub and Editor, .NET 10 SDK for the installer and uninstaller, a C++20 compiler (Clang or
GCC), CMake 3.22 or newer, Ninja (recommended), Python 3, a Vulkan loader and driver and/or OpenGL ES 3.0 (EGL), and SDL3
for windowed engine programs. HLIB must be present next to this repository as in the Xoeris workspace, or `HLIB_DIR` must
point to it. Android also needs the NDK.

```sh
dotnet build hub/app/HENGINEHub.csproj
dotnet build editor/app/HENGINE.csproj          # also builds the native binaries (editor/app/sync-natives.py)

python3 editor/app/Bridge/build-posix.py linux-x64   # only the engine host and renderer libraries

cmake -S Source -B build -G Ninja
cmake --build build
ctest --test-dir build --output-on-failure
```

Options: `HENGINE_VULKAN`, `HENGINE_GLES`, `HENGINE_SDL` (all on by default). For Android:

```sh
NDK=/opt/android-sdk/ndk/<version>
cmake -S Source -B build-android -G Ninja -DCMAKE_TOOLCHAIN_FILE=$NDK/build/cmake/android.toolchain.cmake \
      -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=android-26 -DHENGINE_SDL=OFF
cmake --build build-android
```

Run the binaries over `adb` with `HENGINE_SHADER_DIR` pointing to the pushed `Shaders/` folder.

## Running

```sh
dotnet run --project hub/app/HENGINEHub.csproj                                      # Hub, which launches the Editor
HENGINE_ALLOW_DIRECT=1 dotnet run --project editor/app/HENGINE.csproj -- --scene   # Editor alone, development only

build/Samples/Prototype001/Prototype001                                  # sample; --headless --screenshot out.ppm
build/Tools/HShaderCompiler/hslc <file>.hsl --print glsles               # compile an HSL shader
```

| Environment variable | Effect |
| --- | --- |
| `HENGINE_RENDERER` | Viewport mode: unset (hybrid), `native`, `legacy` |
| `HENGINE_BACKEND` | `vulkan` or `gles` |
| `HENGINE_GPU` | `integrated` or `discrete` |
| `HENGINE_VK_VALIDATION=1` | Enable Vulkan validation |
| `HENGINE_SHADER_DIR` | Folder with HSL shaders |
| `HENGINE_ALLOW_DIRECT=1` | Start the Editor without the Hub (development only) |

## Testing

| Test | Command | Checks |
| --- | --- | --- |
| Engine unit and conformance | `ctest --test-dir build` | Core, Shaders, Scene, and that Vulkan and OpenGL ES produce the same image |
| Editor behaviour | `python3 Tests/e5_<name>.py /absolute/path/to/HENGINECore` | Drives the engine host over HIPC: editing, Edit Mode, sculpt and rig, scene camera, offline render, on-screen visuals. `HENGINE_RENDERER` selects the mode (the scripts default to `native`). |
| Screenshots | `Tests/golden.sh` | The four Avalonia applications against reference images (needs Xvfb and ImageMagick) |
| Protocol | `Tests/hipc_version.sh` | The Editor and the engine host agree on the HIPC version |

Known baseline: `e5_edit_mode` failed once in five runs in hybrid mode, and `golden.sh` passes four screens and fails
the uninstaller screen because it shows the install path, which differs from the reference image's.

## Not included in this repository

Prebuilt native binaries, build output, the earlier retired code in `Legacy/`, signing keys and local build settings are
not part of this tree. The Editor's native binaries are built by `editor/app/Bridge`.

## Documentation

- [Architecture specification](Documentation/ARCHITECTURE.md): the full design, module by module
- [Roadmap](ROADMAP.md): what exists and what remains
- [HSL 1.1 specification](Documentation/HSL-1.1.md)
- [User guide](Documentation/UserGuide): keyboard shortcuts and navigation

## License

HENGINE is proprietary software with public source, distributed under the [HENGINE Source-Visible Proprietary
License](LICENSE.md). You may read, build and run it for your own use. You may not redistribute it, fork it or reuse its
code in another product. Third-party components keep their own licenses.

Copyright (c) 2018 - 2026 Xoeris. All rights reserved.
