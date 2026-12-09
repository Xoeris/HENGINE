# **HENGINE**

**Horizone Engine — Final Architecture Baseline**

Architecture C · Approved design decisions · **Revision 2 — merged with the legacy HENGINE source (Avalonia Hub / Editor / Installer and the C++ engine host)**

| Foundation        | Final decision                                                                 |
| ----------------- | ------------------------------------------------------------------------------ |
| Core language     | C++20                                                                          |
| Shader language   | Proprietary HSL                                                                |
| Graphics backends | Vulkan + OpenGL ES                                                             |
| Editor            | Native HENGINE Editor — Avalonia UI shell (existing design preserved) over the C++20 engine |
| Tool UI toolkit   | Avalonia 12 on .NET 8 (Hub, Editor, Installer, Uninstaller)                    |
| Platforms         | Windows, Linux, Android                                                        |
| Priority          | Maximum compatibility                                                          |
| Architecture      | Proprietary hybrid                                                             |

One particularly important decision: HSL will be proprietary from the beginning, including its language specification, compiler frontend, type system and shader intermediate representation. It will not be a renamed HLSL or GLSL.

For practical hardware compatibility, HSL will compile into backend-specific shader outputs. HENGINE will own the language and compilation pipeline while relying on established GPU interfaces.

## What changed in Revision 2

Tags used throughout this document: **[Legacy]** = found in the old source archive and checked there. **[New]** = proposed in this revision.

1. **The Avalonia App UI is now a protected part of the architecture** (§26, Appendix B). The Hub, Editor, Installer and Uninstaller keep their look, layout, design tokens and control library. Engine changes are absorbed behind HIPC / HAPI-C, not by redesigning the UI.
2. **"Native HEDITOR" is defined** as the existing Avalonia UI shell plus a C++20 engine host running as a separate process. Revision 1 said "native editor" without naming a UI toolkit; the old source already contains a working Avalonia editor, so Avalonia is adopted as the toolkit.
3. **A Tooling Tier** (§4.1) sits beside the six runtime layers. New modules: HHUB, HHOST, HIPC, HSCRIPT, HOFFLINE (§2, §9.1, §15.1, §26).
4. **Legacy formats and importers** (`.hzproj` v2, `.hetrd`, glTF/FBX/OBJ/STL/PLY) are carried into HASSET (§21).
5. **Repository structure merged** (§33, Appendix A) and the roadmap gets a **Phase 00** (§34).
6. **Engineering rules 16–22** added (§35).
7. Appendix C lists stale legacy documents; Appendix D lists decisions made on your behalf and gaps in the archive.


# HENGINE

## Horizone Engine — Official Architecture Specification

**Document Type:** Technical Architecture Specification\
**Architecture:** C — Hybrid Proprietary Architecture\
**Status:** Finalized Design Baseline — Revision 2 (legacy source merged)\
**Core Language:** C++20\
**Shader Language:** HSL (Horizone Shading Language)\
**Graphics APIs:** Vulkan + OpenGL ES\
**Editor:** Native HENGINE Editor (Avalonia UI shell + C++20 engine host)\
**Tool UI Toolkit:** Avalonia 12.1.2 on .NET 8\
**Target Platforms:** Windows, Linux, Android\
**Primary Objective:** Maximum Hardware Compatibility

---

# 1. Project Vision

HENGINE (Horizone Engine) is a proprietary, cross-platform Game Engine and 3D Engine developed within the Horizone ecosystem.

HENGINE is designed to provide an independent technology ecosystem consisting of its own:

- Engine architecture.
- Developer API.
- Graphics architecture.
- Shader language.
- Shader compiler.
- Rendering systems.
- Scene management.
- World management.
- Asset pipeline.
- Physics and simulation systems.
- Development environment.
- Runtime and deployment tools.

HENGINE uses established graphics APIs as hardware communication backends while maintaining ownership of its internal architecture and developer-facing interfaces.

### Core Philosophy

**One Engine. One Architecture. Multiple Hardware Backends.**

Developers should interact with HENGINE technologies rather than directly depending on Vulkan, OpenGL ES, or operating-system-specific graphics implementations.

# 2. Foundational Architecture Decisions

| Component                          | Final Specification     |
| ---------------------------------- | ----------------------- |
| Engine Type                        | Game Engine + 3D Engine |
| Core Language                      | C++20                   |
| Public API                         | HAPI                    |
| SDK                                | HSDK                    |
| Graphics Architecture              | HGRAPH                  |
| Rendering System                   | HRENDER                 |
| Hardware Abstraction               | HHAL                    |
| Primary Graphics Backend           | Vulkan                  |
| Secondary Graphics Backend         | OpenGL ES               |
| Shader Language                    | HSL                     |
| Shader Compiler                    | HSL Compiler            |
| Shader Intermediate Representation | HIR                     |
| Scene System                       | HSCENE                  |
| Entity System                      | HENTITY                 |
| World System                       | HWORLD                  |
| Streaming System                   | HSTREAM                 |
| Asset System                       | HASSET                  |
| Editor                             | Native HEDITOR (Avalonia UI shell) |
| Project Hub                        | HHUB (Avalonia)         |
| Installer / Uninstaller            | HINSTALL / HUNINSTALL (Avalonia) |
| Engine Host Process                | HHOST (C++20; legacy name HENGINECore) |
| Editor ↔ Engine Protocol           | HIPC                    |
| Scripting                          | HSCRIPT (C#, C++, Java over one C ABI) |
| Offline Renderer                   | HOFFLINE (legacy Aetheris / Volcane) |
| Physics                            | HPHYSICS                |
| Animation                          | HANIM                   |
| Audio                              | HAUDIO                  |
| Input                              | HINPUT                  |
| Build System                       | HBUILD                  |

# 3. Platform Architecture

HENGINE officially targets three operating-system families.

## 3.1 Windows

- Native Windows integration.
- Vulkan graphics backend.
- Desktop GPU support.
- Keyboard, mouse and controller input.
- Window and display management.
- Native filesystem integration.
- Runtime and editor deployment.

## 3.2 Linux

- Native Linux integration.
- Vulkan graphics backend.
- Wayland support.
- X11 compatibility where available.
- NVIDIA, AMD and Intel GPU support.
- Native filesystem integration.
- Runtime and editor deployment.

## 3.3 Android

- Native Android integration.
- Vulkan graphics backend.
- OpenGL ES compatibility backend.
- Touch input.
- Mobile GPU support.
- Android application lifecycle integration.
- Mobile memory management.
- Surface recreation.
- Thermal and power-aware performance management.

## 3.4 Platform Role Matrix [New]

| Component                                  | Windows | Linux | Android                          |
| ------------------------------------------ | ------- | ----- | -------------------------------- |
| HENGINE Runtime (HAPI, HGRAPH, HRENDER …)  | Yes     | Yes   | Yes                              |
| HENGINE Hub                                | Yes     | Yes   | No                               |
| HENGINE Editor                             | Yes     | Yes   | No                               |
| Installer / Uninstaller                    | Yes     | Yes   | No (packaged by HBUILD as an APK) |
| HSL compiler and asset tools               | Yes     | Yes   | No (shaders and assets are cooked offline) |
| Offline path tracer (HOFFLINE)             | Yes     | Yes   | No                               |

- Android is a runtime / player target. The editor is a desktop tool; an Android editor is not a goal of this baseline.
- **macOS** is not a target of this baseline. The legacy code contains macOS paths (installer, POSIX native build, shared-memory viewport). They stay isolated and receive no new work.
- **Linux:** the Hub and Editor already reference `Avalonia.Wayland` alongside `Avalonia.Desktop` **[Legacy]**, so Wayland and X11 are both covered by the UI toolkit.

### Graphics Backend Selection

| Platform | Primary Backend | Secondary Backend |
| -------- | --------------- | ----------------- |
| Windows  | Vulkan          | None initially    |
| Linux    | Vulkan          | None initially    |
| Android  | Vulkan          | OpenGL ES         |

Backend selection must consider actual hardware capabilities, driver reliability, supported extensions, and available presentation surfaces.

The engine must never assume that every Vulkan implementation supports identical features.

# 4. Six-Layer Architecture and Tooling Tier

HENGINE is organized into six primary architectural layers.

## Layer 1 — Developer Interface

Contains:

- HAPI
- HSDK
- Public application interfaces
- Developer interfaces
- Scripting interfaces
- Plugin interfaces

Purpose: Provide a stable interface for developers and applications.

## Layer 2 — Engine Systems

Contains:

- HCORE
- HENTITY
- HPHYSICS
- HANIM
- HAUDIO
- HINPUT
- HASSET

Purpose: Provide the fundamental functionality of the engine.

## Layer 3 — World and Scene Management

Contains:

- HSCENE
- HWORLD
- HSTREAM
- HPARTITION
- HLOD
- HCULL

Purpose: Manage scenes, environments, large worlds, and dynamic loading.

## Layer 4 — Graphics Architecture

Contains:

- HGRAPH
- HRENDER
- HSHADER
- HMATERIAL
- HMESH
- HTEXTURE
- HPOSTFX

Purpose: Manage graphics resources, rendering operations, shaders, and visual output.

## Layer 5 — Hardware Abstraction

Contains:

- HHAL
- Vulkan backend
- OpenGL ES backend
- Device capability detection
- GPU resource translation
- Hardware synchronization

Purpose: Translate HENGINE operations into hardware-supported graphics operations.

## Layer 6 — Platform Integration

Contains:

- Windows platform layer
- Linux platform layer
- Android platform layer
- Operating-system services
- Window management
- Filesystem integration
- Native input integration

Purpose: Provide operating-system compatibility.

## 4.1 Tooling Tier (outside the six runtime layers) [Legacy → New]

The six layers describe what ships inside a running HENGINE application. The programs that create and manage projects sit beside them and consume the engine through HAPI-C and HIPC.

| Program             | Toolkit / language | Role                                                                                   |
| ------------------- | ------------------ | -------------------------------------------------------------------------------------- |
| HENGINE Hub         | Avalonia, .NET 8   | Projects, engine versions, templates, settings, account, updates; launches the Editor  |
| HENGINE Editor      | Avalonia, .NET 8   | The native development environment (HEDITOR, §26)                                       |
| HENGINE Installer   | Avalonia, .NET 8   | Per-user or all-users installation of Hub and Editor                                    |
| HENGINE Uninstaller | Avalonia, .NET 8   | Removal                                                                                |
| HHOST (HENGINECore) | C++20              | Engine host process the Editor starts; renders the viewport, runs play mode and scripts |

Dependency rules:

- The Tooling Tier may depend on Layer 1 (HAPI-C) and on HIPC.
- Layers 1–6 must never depend on Avalonia, .NET, or any UI toolkit.
- HHOST contains no UI code.

# 5. HAPI — Horizone Application Programming Interface

HAPI is the official developer-facing API.

It must provide a consistent interface regardless of the selected graphics backend.

### Responsibilities

- Application lifecycle.
- Window management.
- Graphics initialization.
- Scene management.
- Camera management.
- Mesh rendering.
- Material management.
- Texture management.
- Lighting.
- Physics.
- Audio.
- Input.
- Asset management.
- World management.
- Resource management.

### API Design Requirements

1. Backend-independent public interfaces.
2. Stable resource handles.
3. Explicit resource ownership.
4. Consistent error handling.
5. Versioned public interfaces.
6. Clear documentation.
7. No mandatory knowledge of Vulkan or OpenGL ES.

### Conceptual API

```
#include <HEngine/HEngine.hpp>

int main()
{
    HEngine::Application app({
        .name = "Horizone Application",
        .graphicsBackend =
            HEngine::GraphicsBackend::Automatic
    });

    app.Initialize();

    while (app.IsRunning())
    {
        app.BeginFrame();
        app.Render();
        app.EndFrame();
    }

    app.Shutdown();

    return 0;
}
```

### HAPI Native Interfaces [New]

HAPI's C++20 surface serves C++ applications. The Avalonia tools and the script runtimes are not C++, so HAPI also publishes:

1. **HAPI-C** — a flat `extern "C"` ABI: opaque handles, plain-data structs, an explicit version field, and the output-buffer convention (call with capacity 0 to learn the required size). The legacy script API already follows this convention **[Legacy]**.
2. **HIPC** — the process protocol the Editor uses to drive HHOST (§26.5).

Both are versioned (`HAPI_ABI_VERSION`, `HIPC_PROTOCOL_VERSION`) and are kept in sync with the C++ headers by generation or by tests, never by hand.

# 6. HCORE — Horizone Core

HCORE is the foundation of HENGINE.

In code this module is `Source/Core`, target `HEngineCore`, with the namespaces `HEngine::Core`, `HEngine::Memory`,
`HEngine::Threading`, `HEngine::Serialization` and `HEngine::Platform` (migrated 2026-11-30). The name HCORE below
means that module.

### Modules

- Application lifecycle.
- Logging.
- Error handling.
- Memory management.
- Job scheduling.
- Thread management.
- Event system.
- Configuration management.
- Time management.
- Serialization.
- Platform detection.
- Resource ownership.

### Requirements

- C++20.
- RAII-based resource management.
- Thread-safe interfaces where required.
- Deterministic initialization and shutdown.
- Structured logging.
- Memory diagnostics.
- Exception and error-handling policy.
- Platform-independent core functionality.

HCORE must not depend on Vulkan, OpenGL ES, or editor-specific implementation details.

# 7. HHAL — Horizone Hardware Abstraction Layer

HHAL manages hardware-facing implementations.

In code this module is `Source/RHI`, target `HEngineRHI`, with the namespace `HEngine::RHI` (migrated 2026-12-01).
The name HHAL below means that module.

It is responsible for translating HENGINE's internal graphics operations into supported backend operations.

### Backends

**HHAL Vulkan**

- Device initialization.
- Physical GPU discovery.
- Logical device creation.
- Command buffers.
- GPU memory management.
- Buffers and images.
- Resource synchronization.
- Presentation.
- Shader modules.

**HHAL OpenGL ES**

- Graphics context management.
- GPU resource creation.
- Buffer management.
- Texture management.
- Shader program management.
- Rendering operations.
- Presentation.

### Requirements

- Backend-independent resource handles.
- Runtime capability detection.
- Explicit resource lifetime management.
- Error reporting.
- Driver compatibility handling.
- Device-loss handling.
- Surface recreation.
- Backend conformance tests.

No Vulkan or OpenGL ES implementation types should leak into HAPI.

# 8. HGRAPH — Horizone Graphics Architecture

HGRAPH is HENGINE's proprietary graphics architecture.

It defines how the engine represents, schedules, manages, and executes graphics operations.

### Internal Components

| Component    | Responsibility              |
| ------------ | --------------------------- |
| HDevice      | Graphics device management  |
| HQueue       | GPU queue abstraction       |
| HBuffer      | Buffer management           |
| HImage       | Image resources             |
| HMemory      | Graphics memory management  |
| HCommand     | Graphics command management |
| HDescriptor  | Resource binding            |
| HSync        | Synchronization             |
| HSwapchain   | Presentation                |
| HRenderGraph | Rendering dependencies      |
| HResource    | Resource lifecycle          |

### Core Requirements

- Graphics resource abstraction.
- Rendering command abstraction.
- Resource synchronization.
- GPU memory allocation.
- Render graph execution.
- Backend capability negotiation.
- Resource lifetime tracking.

HGRAPH must remain independent of the underlying graphics API.

# 9. HRENDER — Horizone Renderer

HRENDER is responsible for rendering 3D environments and visual scenes.

### Initial Rendering Architecture

Forward Rendering.

### Future Rendering Architecture

Forward+ and GPU-driven rendering.

### Rendering Pipeline

1. Scene collection.
2. Visibility processing.
3. Frustum culling.
4. Geometry processing.
5. LOD selection.
6. Shadow rendering.
7. Main geometry rendering.
8. Lighting.
9. Transparency.
10. Post-processing.
11. Final presentation.

### Supported Features

**Foundational**

- Mesh rendering.
- Perspective and orthographic cameras.
- PBR materials.
- Directional lighting.
- Point lighting.
- Spot lighting.
- Shadow mapping.
- Normal mapping.
- Texture mapping.
- Tone mapping.
- MSAA.
- Basic anti-aliasing.

**Advanced**

- Forward+ rendering.
- GPU instancing.
- Occlusion culling.
- Clustered lighting.
- Temporal anti-aliasing.
- Screen-space effects.
- Advanced shadow rendering.
- GPU-driven rendering.

**Experimental**

- Ray tracing.
- Mesh shaders.
- Virtual geometry.
- Hardware-accelerated denoising.

Advanced features must remain optional.

## 9.1 HOFFLINE — Offline Path-Traced Renderer [Legacy → New]

The old source contains an in-house path tracer used for the editor's *Rendered* view and the F12 offline render. It appears twice in the archive, as `intern/aetheris` and `intern/volcane`. Volcane is the same code plus a Nanite-style cluster DAG builder (`volcane_cluster`), and the viewport API declares its exports as `Aetheris_Viewport_*` while also resolving `Volcane_Viewport_*` and `HENGINE_Viewport_*` names, so an Aetheris → Volcane rename appears to be in progress.

Existing capabilities **[Legacy]**: CPU unidirectional path tracer; binned-SAH BVH; GGX microfacet specular plus Lambert diffuse; physical sky environment map, sun, point, spot and area lights with next-event estimation; Russian roulette after three bounces; progressive passes over all cores; ACES tone mapping; a GPU path written as an OpenGL 4.3 compute kernel.

Decisions **[New]**:

1. One module, HOFFLINE, built from the Volcane codebase.
2. The CPU path stays as-is. It has no graphics-API dependency, so it fits the compatibility priority.
3. The OpenGL 4.3 compute kernel cannot ship as-is: HENGINE targets Vulkan and OpenGL ES only. It must be re-expressed as an HSL compute shader (Vulkan compute, or ES 3.1 compute where available) and stay optional (Rule 4). The CPU path is the fallback.
4. HRENDER (real-time) never depends on HOFFLINE.


# 10. HSL — Horizone Shading Language

HSL is HENGINE's proprietary shader programming language.

In code the compiler module is `Source/Shaders`, target `HEngineShaders`, with the namespace `HEngine::Shaders`
(migrated 2026-12-01). The language itself is still called HSL and its CLI tool is `hslc`.

HSL is designed and owned by Horizone.

It must have its own:

- Language specification.
- Syntax.
- Grammar.
- Type system.
- Compiler frontend.
- Semantic analyzer.
- Intermediate representation.
- Optimization pipeline.
- Backend code generators.
- Reflection system.
- Diagnostics.
- Shader debugging support.

HSL is not simply a wrapper or renamed version of HLSL or GLSL.

## 10.1 HSL Compiler Architecture

```
HSL Source Code
       |
       v
    Lexer
       |
       v
    Parser
       |
       v
  Abstract Syntax Tree
       |
       v
 Semantic Analysis
       |
       v
      HIR
       |
       v
 Optimization Pipeline
       |
       v
 Backend Code Generation
       |
       +------------------+
       |                  |
       v                  v
    SPIR-V             GLSL ES
       |                  |
       v                  v
   Vulkan             OpenGL ES
```

HIR means Horizone Intermediate Representation.

The compiler should have its own frontend and semantic rules while using established toolchains where useful for final backend generation and validation.

## 10.2 HSL Language Requirements

- Strong typing.
- Vector and matrix types.
- Scalar types.
- Structures.
- Functions.
- Shader stages.
- Resource declarations.
- Texture sampling.
- Uniform and parameter management.
- Constant expressions.
- Conditional compilation.
- Shader variants.
- Compiler diagnostics.
- Reflection metadata.

## 10.3 HSL Shader Stages

Initial stages:

- Vertex.
- Fragment.

Future stages:

- Compute.
- Geometry, where supported.
- Tessellation control.
- Tessellation evaluation.
- Mesh and task stages, where supported.

Unsupported stages must produce clear compiler diagnostics or select an appropriate fallback.

## 10.4 HSL Backend Strategy

**Vulkan:** Generate validated SPIR-V.

**OpenGL ES:** Generate compatible GLSL ES output through an established translation pipeline.

The compiler must validate the selected shader feature profile before generating backend output.

## 10.5 HSL Example

```
shader HStandardSurface
{
    properties
    {
        color BaseColor;
        texture2D Albedo;
        float Roughness;
        float Metallic;
    }

    vertex HStandardVertex;
    fragment HStandardFragment;
}
```

This represents proposed HSL syntax and must be formalized in the language specification.

## 10.6 HSL in the Editor [Legacy → New]

The old editor has a node-based shader graph (`ShaderGraphWindow`, `Bridge/ShaderGraph.cs`, a shader-node view-model). In HENGINE it becomes a visual front end for HSL: HShaderEditor offers a text view (HSL) and a graph view, and the graph is converted to HSL source that goes through the normal compiler. The graph never emits GLSL or SPIR-V directly.


# 11. HMATERIAL — Horizone Material System

HMATERIAL manages the appearance and surface properties of 3D objects.

### Features

- PBR materials.
- Base color.
- Metallic.
- Roughness.
- Normal maps.
- Ambient occlusion.
- Emissive materials.
- Transparency.
- Shader assignment.
- Material instances.
- Material inheritance.
- Shader variants.

Materials must remain independent of backend-specific shader objects.

# 12. HMESH — Horizone Mesh System

HMESH manages geometry and mesh resources.

### Features

- Vertex buffers.
- Index buffers.
- Mesh loading.
- Mesh optimization.
- Mesh instancing.
- Mesh LOD.
- Mesh collision data.
- Static geometry.
- Skinned geometry.
- Geometry batching.

Support for mesh optimization and compression should be integrated into the asset import pipeline.

# 13. HTEXTURE — Horizone Texture System

HTEXTURE manages texture resources.

### Features

- Texture loading.
- Texture caching.
- Texture streaming.
- Mipmaps.
- Texture compression.
- Texture atlases.
- Cubemaps.
- Normal maps.
- HDR textures.
- Virtual texturing as a future capability.

Support appropriate GPU texture formats according to detected hardware capabilities.

KTX2 should be supported for packaged GPU-friendly textures.

# 14. HSCENE — Horizone Scene System

HSCENE manages scene organization and serialization.

### Features

- Scene hierarchy.
- Object management.
- Transform hierarchy.
- Scene serialization.
- Scene loading.
- Scene unloading.
- Prefabs.
- Scene references.
- Scene transitions.

Editor organization must be separated from runtime data storage.

# 15. HENTITY — Horizone Entity System

HENTITY provides entity and component management.

### Architecture

Use a hybrid Entity Component System and scene hierarchy.

### Initial Components

- Transform.
- Mesh.
- Material.
- Camera.
- Light.
- Physics.
- Animation.
- Audio.
- Input.
- Script.

The runtime should use data-oriented storage where it benefits performance.

## 15.1 HSCRIPT — Scripting Runtimes [Legacy]

**Contract** (`hz_script_api.h`, plain C, `HZ_SCRIPT_API_VERSION 1`): a script runtime is a library named `HENGINEScript*` next to the host that exports `HzGetScriptRuntime(const HzScriptApi*)`. The host hands over the API table and runs that language's scripts through it. Scripts run on the game thread at 60 ticks per second, scaled by the Time object.

API groups seen in the header: log; objects (existence, listing, transform as 9 floats — position xyz, rotation xyz in degrees, scale xyz); game physics (velocity, angular velocity, force, impulse, torque, collisions); input (keys by name, mouse delta, position and buttons, scroll, cursor lock); time (seconds, frame). The header continues beyond what was reviewed (VFX access, among others). Output-buffer calls return the length needed, so a call with capacity 0 asks for the size.

**Runtimes:**

| Language | Form                                                                                              |
| -------- | ------------------------------------------------------------------------------------------------- |
| C#       | `HENGINE.Scripting` managed project (`Api.cs`, `Bridge.cs`, `ScriptCompiler.cs`) behind `HENGINEScriptCSharp` |
| C++      | `hengine.hpp`: a class derives from `Script` and overrides `OnStart` / `OnUpdate` / `OnReload`; each script compiles to its own library, so a crash stops only that script |
| Java     | `HENGINEScriptJava` over JNI plus `hengine.jar`; built only when a JDK is present                 |

Hot reload: the edited script replaces the object's script; `OnStart` runs again, then `OnReload`.

Changes in Revision 2 **[New]**:

1. **Python is gone.** The old Python engine host was replaced by the C++ HENGINECore. `features_to-do.md` still lists "Python hot-swap scripting"; it should read "hot-swap scripting".
2. The C++ per-script compiler is documented as MSVC (C++17, `/EHsc`); POSIX status was not verified. Linux needs a clang/gcc path. Android cannot compile scripts on the device, so scripts are cooked ahead of time by HBUILD.
3. C# scripting on Android depends on shipping a .NET runtime in the Android runtime. That is not part of this baseline; see Appendix D.

# 16. HWORLD — Horizone World System

HWORLD manages large-scale environments.

### Features

- World coordinates.
- Spatial partitioning.
- Terrain management.
- World cells.
- Environment data.
- World serialization.
- World metadata.
- World editing.
- World visibility.

### Spatial Architecture

Use configurable spatial cells.

An initial prototype may use 256 m × 256 m cells.

This is a starting configuration, not a fixed limitation.

World coordinates should support double precision where needed, with camera-relative rendering to preserve GPU precision at large distances.

# 17. HSTREAM — Horizone Streaming System

HSTREAM manages dynamic loading and unloading.

### Features

- Asynchronous asset loading.
- World-cell loading.
- Memory budgeting.
- Loading priorities.
- Background decompression.
- Prefetching.
- Resource dependencies.
- Cancellation.
- Asset unloading.
- Cache management.

### Resource Lifecycle

```
UNLOADED
   |
REQUESTED
   |
LOADING
   |
READY
   |
ACTIVE
   |
UNLOADING
   |
UNLOADED
```

HSTREAM must not block the main rendering thread during normal asset loading.

# 18. HPARTITION — Horizone Partition System

HPARTITION divides environments into manageable spatial sections.

### Features

- Spatial grids.
- Cell-based world organization.
- Spatial queries.
- Object registration.
- Visibility grouping.
- Streaming integration.
- World boundaries.
- Hierarchical spatial structures.

# 19. HLOD — Horizone Level of Detail

HLOD controls geometry complexity according to viewing distance and rendering requirements.

### Features

- Mesh LOD.
- Automatic LOD selection.
- Hierarchical LOD.
- Distant object simplification.
- Impostors.
- LOD transitions.
- Asset generation tools.

LOD selection must be configurable and should not depend exclusively on fixed distance thresholds.

# 20. HCULL — Horizone Culling System

HCULL determines which objects need rendering.

### Features

- Frustum culling.
- Distance culling.
- Occlusion culling.
- Visibility queries.
- Hierarchical visibility.
- GPU-assisted culling where supported.

# 21. HASSET — Horizone Asset System

HASSET manages external assets and runtime resources.

### Supported Import Formats

- glTF 2.0.
- GLB.
- FBX.
- PNG.
- JPEG.
- KTX2.
- WAV.
- FLAC.
- OGG.

### Proprietary Runtime Format

HAsset.

HAsset must support:

- Versioning.
- Metadata.
- Dependencies.
- Compression.
- Integrity validation.
- Resource identifiers.
- Asset references.
- Platform-specific cooked data.

Original source files must remain recoverable.

### Legacy Formats Carried Forward [Legacy]

| Format    | Use                              | Policy                                                                                   |
| --------- | -------------------------------- | ---------------------------------------------------------------------------------------- |
| `.hzproj` | Editor project file (JSON). `Version` is 2; version 1 (a single default cube) is upgraded on read; mesh arrays are stored as base64 of little-endian bytes | The reader supports v1 and v2 permanently. Saving migrates content toward HAsset. |
| `.hetrd`  | HENGINE 3D scene export          | Read and write kept as an interchange format.                                            |

Editor menu formats **[Legacy]**: import glTF / GLB, FBX, OBJ, STL, PLY; export of the whole scene or the selection as GLB / glTF (with animation), FBX, OBJ, STL, PLY. The code also contains `SceneIO` partial files named for USD, Alembic, STEP and XML. Their completeness was not verified; treat them as importer candidates.


# 22. HPHYSICS — Horizone Physics System

HPHYSICS manages physical simulation.

### Features

- Rigid bodies.
- Collision detection.
- Collision shapes.
- Raycasting.
- Physics constraints.
- Character controllers.
- Vehicle physics.
- Trigger volumes.
- Physics materials.
- Simulation synchronization.

Jolt Physics may be used as the initial implementation foundation behind HENGINE-owned interfaces.

A proprietary physics implementation can be considered independently in the future.

### Legacy Physics [Legacy → New]

The old source has its own solver (`hz_physics`) in two forms: **animation physics** baked ahead over the timeline range (deterministic, scrubbable cache) and **game physics** stepped live each tick after scripts run (impulses with friction and restitution, box–box by separating axes; Active / Passive / Collision body types; ocean buoyancy, tornado lift; the Time object slows, pauses and rewinds bodies).

Plan **[New]**: both stay behind the HPHYSICS interface. Jolt arrives behind the same interface. The legacy solver remains as a conformance reference and for deterministic baked playback until Jolt matches it. Time-object rewind must be re-validated against Jolt before the legacy solver is retired.


# 23. HANIM — Horizone Animation System

HANIM manages animated objects and characters.

### Features

- Skeletal animation.
- Animation clips.
- Animation blending.
- Animation state machines.
- Inverse kinematics.
- Root motion.
- Morph targets.
- Procedural animation.
- Animation events.

# 24. HAUDIO — Horizone Audio System

HAUDIO manages sound playback and spatial audio.

### Features

- Audio loading.
- Audio playback.
- Spatial audio.
- Audio sources.
- Audio listeners.
- Distance attenuation.
- Environmental audio.
- Audio mixing.
- Audio effects.
- Streaming audio.

# 25. HINPUT — Horizone Input System

HINPUT provides platform-independent input management.

### Supported Devices

- Keyboard.
- Mouse.
- Touchscreen.
- Game controllers.
- Gamepads.
- Mobile sensors.

### Features

- Input mapping.
- Input actions.
- Input contexts.
- Device detection.
- Configurable controls.
- Controller vibration where supported.

# 26. HEDITOR — Native HENGINE Editor

HEDITOR is the official native development environment.

It must use HENGINE's own runtime and graphics architecture.

It must not depend on Unreal Editor or Unity Editor.

### Editor Modules

| Module           | Responsibility            |
| ---------------- | ------------------------- |
| HViewport        | 3D scene visualization    |
| HHierarchy       | Scene hierarchy           |
| HInspector       | Object properties         |
| HAssetBrowser    | Asset management          |
| HMaterialEditor  | Material editing          |
| HShaderEditor    | HSL development           |
| HWorldEditor     | Large-world editing       |
| HTerrainEditor   | Terrain editing           |
| HAnimationEditor | Animation editing         |
| HProfilerUI      | Performance visualization |
| HBuildUI         | Build and deployment      |

### Editor Requirements

- Scene manipulation.
- Object selection.
- Transform tools.
- Asset importing.
- Material editing.
- HSL editing.
- Scene saving and loading.
- World editing.
- Runtime preview.
- Debugging.
- Performance profiling.

The editor and runtime must share the same rendering and resource-management implementations.

## 26.1 Process Model [Legacy]

| Program        | Location in an installation                                    | Notes                                                    |
| -------------- | -------------------------------------------------------------- | -------------------------------------------------------- |
| HENGINE Hub    | `<install>/hub/HENGINE Hub[.exe]`                              | Front door of the product                                |
| HENGINE Editor | `<install>/editor/HEEditor<N>/HENGINE Editor[.exe]`            | `<N>` is the engine-version slot; versions live side by side |
| HENGINECore    | next to the Editor                                             | C++ engine host, started by the Editor as a child process |

**Hub → Editor launch contract:** arguments `--open <file.hzproj>`, `--new <file.hzproj>` (create the project, then open it) and `--scene` (new empty scene). The Hub passes a short-lived signed token in the environment variable `HENGINE_HUB_TOKEN`. The Editor refuses to run without a valid token (`HubGate`); `HENGINE_ALLOW_DIRECT=1` bypasses it for developing the editor itself. The Editor shows its own loading window.

**Why the split stays:** an engine crash does not take the editor down; scripts, the native viewport and the path tracer live in the child process; the per-process GPU preference works (`GpuPreference` marks HENGINECore as "High performance" on dual-GPU Windows laptops); and the .NET runtime stays out of the engine.

## 26.2 UI Preservation Contract [New — normative]

The look, layout, interaction and control set of the existing Avalonia programs are preserved. Appendix B holds the exact tokens. In practice:

1. **Window chrome.** `WindowDecorations="Full"` with `ExtendClientAreaToDecorationsHint`, a 37.5 px title bar, custom-drawn caption buttons (minimize and maximize hover `#2D3139`, close hover `#E81123`), OS-native drag and snap through `WindowDecorationProperties.ElementRole`, Windows 11 corner handling through `WindowCorners` / `WindowFrame`.
2. **Hub layout.** A 220 px sidebar and a content area; a File / Edit / View menu in the title bar; the account button and popup; the title-bar settings gear; the update banner. Pages present in the source: Overview (shown as *Projects*), Engines, Analytics (shown as *Templates*), Creation Suite, Settings, Logs, Commands, About.
3. **Editor layout.** Title-bar menus (File, Edit, View, Window, Viewport and others); a narrow left activity bar with the Select / Translate / Rotate / Scale tools; a viewport column with an interaction-mode dropdown (Object, Edit, Sculpt, Vertex Paint, Weight Paint, Texture Paint), view and camera menus, render-mode buttons (Unshaded, Shaded, Material, Rendered), X-Ray, Play and Render; a right panel with Hierarchy / Assets tabs and inspector tabs on a right-hand activity bar (Tool, Scene, Object, Modifiers, Particles, Physics, Object Data, Material); a bottom panel with Host, Console and Speed tabs plus Timeline and Sculpt pages; a Game split with a docked script pane; a UV pane.
4. **Density.** Blender-like: 11 px text, 22 px fields, no spinner buttons on number fields (type, scroll, or use the arrow keys); tree rows 20–22 px.
5. **Control library (XIME).** `ValueWell` (30 px, drag-to-scrub, right-click to reset), `XimeProgressBar`, `XimeColorPicker`, `XoerisDialog` and toasts, `PanelGradient` (gold gradient borders), `SvgIcon` and `Glyph`, `TimelineControl`, `CodeEditor` / `NativeCodeEditor`, `PreferencesView`.
6. **Icons.** The `xoeris_*.svg` set (about 100 files) loaded through `avares://` URIs.
7. **Typography.** Inter (`Avalonia.Fonts.Inter`) on `FluentTheme`, dark variant.
8. **Localization.** 26 language packs (JSON, embedded resources) loaded through `Loc.cs`, with a `languages.json` index and a generator script.
9. **Style classes.** camelCase classes (`navButton`, `pillYellow`, `dashCard`, `viewAllButton`, `toolButton`, `panelTab`, …) defined once in `App.axaml`. New UI reuses them; it does not invent parallel ones.

**Rule:** a change to the engine that would force a visible change to the UI needs a decision recorded in this document first.

## 26.3 Viewport Hosting

**[Legacy]**

- **Windows.** `ViewportHost` (an Avalonia `NativeControlHost`) creates a child window. Its handle goes to HENGINECore in the `ipc_attach_viewport` message and the engine renders straight into it. Resize is forwarded as `ipc_resize_viewport`. There is exactly one renderer per window.
- **Linux (and macOS).** `OffscreenViewport` maps a shared-memory file (`HZVP`): a 32-byte header (`"HZVP"`, uint32 frame counter, width, height, slot, 0) followed by two RGBA8 frames. The UI copies the latest complete frame into a `WriteableBitmap` in step with `TopLevel.RequestAnimationFrame`. Input travels back as `ipc_vp_input`, using Win32-style message and key constants (`hz_platform.h` emulates the Win32 types on POSIX). High-rate pointer moves are coalesced.
- The old WPF-era second host (`UiBridgeViewportView`) was a mock and was never wired in.

**[New]**

1. **Windows:** keep the child-window handshake unchanged, so the UI does not change. HHOST creates its Vulkan surface on that window through HHAL.
2. **Linux:** keep the shared-memory path as the baseline, since it already works under both X11 and Wayland. HHOST renders to an offscreen Vulkan image and reads it back into the ring buffer. Per-frame readback costs bandwidth, so evaluate DMA-BUF / external-memory sharing later.
3. **Neutral input.** Define platform-neutral input events (key names, as `EditKey` already uses, plus pointer and wheel events) in HIPC, and retire the Win32 message emulation from HHOST.

## 26.4 Viewport Navigation and Transform Behaviour [Legacy specification]

`doc/KEYBOARD_SHORTCUTS.md` (Blender-style: Q select, G move, R rotate, S scale, axis locking, Enter to confirm, Esc to cancel) and `doc/navigations/blender_navigations.md` describe the intended input behaviour. `bugs.md` records two open defects against it: world navigation (orbit by default, with the trackpad, middle-mouse and modifier combinations listed there) and object transforms (default Free Transform with 3D XYZ arrow, rotation-ring and scale gizmos). These documents are the behavioural specification for HViewport and carry over unchanged.

## 26.5 HIPC — Editor ↔ Engine Protocol

**[Legacy]**

- HENGINECore is started with redirected stdin / stdout. The Editor sends **one JSON object per line** (`ipc_*` commands) and receives events the same way; a non-JSON line is a log line. ANSI escapes are stripped.
- HHOST threads: main thread owns the viewport window and message loop; a command thread reads stdin and runs handlers; a render thread presents once per display refresh.
- Commands register in a table (`hz::Register("ipc_…", handler)`), grouped by module: view, scene, modes (edit, sculpt, grease pencil, offline render), game.
- Examples: commands `ipc_attach_viewport`, `ipc_resize_viewport`, `ipc_vp_input`, `ipc_set_vfx`, `ipc_set_game_physics`, `ipc_play`, `ipc_reveal_when_ready`; events `first_frame`, `viewport_ready`, `mesh_edited`, `mesh_sculpted`, `gp_stroke`, `render_done`.

**[New]**

1. A version handshake (`ipc_hello` with `HIPC_PROTOCOL_VERSION` and a capability list), so a mismatched Editor and HHOST fail clearly.
2. A message catalog defined once (schema) with generated C# and C++ types, so the two sides cannot drift.
3. JSON lines stay the control channel. High-rate or bulk data (viewport pixels, input streams, mesh edits) moves to shared memory or binary frames.
4. The UI thread never blocks on HIPC; all calls are asynchronous.
5. HIPC and HAPI-C expose the same engine operations, so a C++ game and the Editor drive the engine through the same semantics.

## 26.6 Editor Module Map

Roles below are inferred from file names; each window was not read in full.

| Legacy file(s)                                                                 | HEDITOR module                         | Backing system   |
| ------------------------------------------------------------------------------ | -------------------------------------- | ---------------- |
| `ThreeDEditorWindow` and its ~40 partial files (Camera, Lights, Modes, Modifiers, Particles, Physics, Rig, Scenes, Scripting, Sky, Time, UV, Vfx, Weather, World, Workspaces, Layouts, IO, …) | HViewport, HHierarchy, HInspector, HWorldEditor | HAPI / HIPC |
| `AssetBrowserWindow`                                                           | HAssetBrowser                          | HASSET           |
| `ThreeDEditorWindow.Material`                                                  | HMaterialEditor                        | HMATERIAL        |
| `ShaderGraphWindow`, `Bridge/ShaderGraph.cs`                                   | HShaderEditor (graph view, §10.6)      | HSL              |
| `TimelineControl`, `NlaWindow`, `SequencerWindow`, `GraphEditorWindow`         | HAnimationEditor                       | HANIM            |
| `UVEditorWindow`                                                               | HUVEditor *(new module)*               | HMESH            |
| `GeometryNodesWindow`                                                          | HGeometryNodes *(new module)*          | HMESH            |
| `PaintWindow`, `Bridge/TwoDNative.cs`, `Bridge/twod/hengine_twod.cpp`          | HPaint *(new module)*                  | HTEXTURE         |
| `MotionTrackingWindow`, `Bridge/Tracking.cs`                                   | HTracking *(new module)*               | HHOST            |
| `RenderWindow`                                                                 | HRenderWindow                          | HOFFLINE         |
| `ScriptEditorWindow`, `CodeEditor`, `NativeCodeEditor`, `intern/editor-core`   | HScriptEditor                          | HSCRIPT          |
| `GameWindow`, `ThreeDEditorWindow.GameMode`                                    | HPlay (play in editor)                 | HHOST            |
| `PreferencesView`                                                              | HPreferences                           | —                |
| Bottom panel Host / Console / Speed tabs                                       | HProfilerUI and console                | HPROFILER (the Speed tab was not inspected) |

`intern/editor-core` (`HIDEEditorCore`) is a flat C API over a text-editor view, document and renderer. Its name points to the sibling HIDE product; confirm it is shared code before adopting it (Appendix D).

## 26.7 HHUB, Installer and Uninstaller [Legacy]

- **HHUB** enumerates installed editors (`editor/HEEditor<N>`, newest first, then a development build from `HENGINE_EDITOR_PATH` or the project output) and starts one with the launch contract in §26.1. Building the Hub also publishes the Editor beside it in the installed layout.
- **Account / licensing:** the Hub holds `AuthWindow` and `XoerisAuthService`; `LicenseManager` (hardware-ID and activation flow) is source shared by both programs.
- **Installer** screens: License Agreement → End User Agreement → Installation Options (just for me, or all users with admin / root) → Install Location → Installing (extracts the payload) → Complete. Locations: per-user `%LocalAppData%\HENGINE`, `~/.local/share/HENGINE` (Linux); all-users `Program Files\HENGINE`, `/opt/HENGINE` (Linux). Shortcuts and menu entries per platform. About 300 MB. A separate **Uninstaller** program exists.
- The Hub project currently compiles Editor source files by file link (`$(EngineApp)…`). In the merged layout those files become the shared library **HShared** (Appendix A).

## 26.8 Avalonia Coding Rules [Legacy, normative]

Carried from `avalonia_port_plan.md`, which was written against an earlier Avalonia version. Re-verify each on Avalonia 12.1.2 before relying on it.

1. Assembly names have no spaces (`HENGINE`, `HENGINEHub`) so `avares://` URIs need no encoding. Publishing renames the launcher to `HENGINE Editor` / `HENGINE Hub`.
2. Images and icons use `avares://` URIs and live under a folder listed as `AvaloniaResource`. A bare relative path compiles but fails at run time.
3. Clipboard: `TopLevel.GetTopLevel(this)?.Clipboard` and `SetTextAsync`. File pickers: `StorageProvider`. Always null-check `TopLevel`.
4. `ColumnDefinition` / `RowDefinition` cannot be named; index into `Grid.ColumnDefinitions` instead.
5. A file that draws XAML `Path` shapes and also uses `System.IO.Path` needs `using IO = System.IO;`.
6. Observe a property with `PropertyChanged` and a check on `e.Property`, not `GetObservable(...).Subscribe(lambda)`.
7. The old rule "no `MessageBox.Show`, log to the console" is superseded: `XoerisDialog` now provides dialogs and toasts. Use it.

## 26.9 Editor Migration Path [New]

| Step | Milestone                                                                                                  | UI change |
| ---- | ---------------------------------------------------------------------------------------------------------- | --------- |
| E0   | Import the Hub, Editor and HHOST as they are. Capture golden screenshots of every screen and a smoke test that launches Hub → Editor → viewport. | none |
| E1   | Move shared UI files into HShared; the Hub no longer links Editor sources.                                | none |
| E2   | HHOST renders through HHAL / HGRAPH / HRENDER behind the existing HIPC commands. Windows child window and Linux shared memory stay.              | none |
| E3   | `.hzproj` loads into HSCENE / HENTITY; scene commands call HAPI.                                           | none |
| E4   | HSL replaces legacy shader paths; HShaderEditor gets its text view.                                        | additive |
| E5   | The legacy viewport library is no longer loaded. Golden screenshots still match.                           | none |

Every step must keep the golden screenshots passing (Rule 21).

# 27. HPROFILER — Horizone Profiler

HPROFILER provides performance diagnostics.

### Features

- CPU profiling.
- GPU profiling.
- Frame-time monitoring.
- Memory tracking.
- VRAM monitoring where available.
- Asset-loading diagnostics.
- Rendering statistics.
- Draw-call monitoring.
- Resource tracking.
- Thread activity.
- Performance reports.

# 28. HBUILD — Horizone Build System

HBUILD manages engine and application compilation, packaging and deployment.

### Features

- Project configuration.
- Platform selection.
- Asset cooking.
- Shader compilation.
- Runtime packaging.
- Dependency resolution.
- Debug builds.
- Release builds.
- Build caching.
- Version management.

# 29. Threading Architecture

HENGINE must use a job-based multithreading architecture.

### Logical Responsibilities

- Main thread: Application lifecycle.
- Render thread: Rendering preparation.
- Worker pool: Parallel engine tasks.
- Streaming workers: Asset loading.
- Physics worker: Simulation.
- Audio worker: Audio processing.

Thread counts must adapt to available hardware.

Avoid unnecessary thread creation and synchronization.

# 30. Memory Architecture

HENGINE must distinguish:

1. CPU system memory.
2. GPU device-local memory.
3. GPU upload memory.
4. Asset cache memory.
5. Streaming memory.
6. Temporary frame memory.

### Memory Requirements

- Memory budgets.
- Allocation tracking.
- Resource lifetime management.
- Memory pooling.
- Cache eviction.
- Asset unloading.
- Resource validation.
- Out-of-memory handling.

Android devices must account for shared system and GPU memory.

# 31. Hardware Capability Profiles

HENGINE must support automatic hardware capability detection.

### Profile 1 — Basic

- Basic forward rendering.
- Standard materials.
- Basic shadows.
- Conservative texture settings.
- CPU-assisted culling.

### Profile 2 — Standard

- GPU instancing.
- Dynamic shadows.
- Higher texture quality.
- Compute-assisted effects where available.
- Advanced material support.

### Profile 3 — Advanced

- GPU-driven rendering.
- Advanced lighting.
- High-quality shadows.
- Advanced post-processing.
- Optional advanced GPU features.

These profiles are configurable feature collections rather than fixed GPU classifications.

# 32. Technology Stack

| Component                          | Technology     |
| ---------------------------------- | -------------- |
| Core Language                      | C++20          |
| Build System                       | CMake          |
| Primary Graphics API               | Vulkan         |
| Secondary Graphics API             | OpenGL ES      |
| Shader Language                    | HSL            |
| Shader Intermediate Representation | HIR            |
| Vulkan Shader Output               | SPIR-V         |
| OpenGL ES Shader Output            | GLSL ES        |
| Vulkan Memory Allocation           | VMA            |
| Vulkan Function Loading            | volk           |
| Platform Integration (runtime)     | SDL3 initially |
| Tool UI Toolkit                    | Avalonia 12.1.2 on .NET 8 (with Avalonia.Desktop, Wayland, Fluent theme, Inter font) |
| Tool Build Orchestration           | MSBuild/`dotnet publish` plus CMake; legacy `sync-natives.py` until CMake covers it |
| Editor ↔ Engine Protocol           | HIPC (JSON lines + shared memory) |
| Script API                         | HAPI-C style C ABI (`hz_script_api.h`) |
| Physics Foundation                 | Jolt Physics   |
| Graphics Debugging                 | RenderDoc      |
| CPU/GPU Profiling                  | Tracy          |
| Testing                            | GoogleTest     |
| Asset Interchange                  | glTF 2.0 / GLB |
| Texture Container                  | KTX2           |

Third-party dependencies must remain behind HENGINE-owned interfaces wherever practical.

All dependencies require license, platform and compatibility review.

# 33. Official Repository Structure

```
HENGINE/
│
├── Source/
│   ├── HCore/
│   ├── HAPI/
│   ├── HSDK/
│   │
│   ├── HPlatform/
│   │   ├── Windows/
│   │   ├── Linux/
│   │   └── Android/
│   │
│   ├── HGraphics/
│   │   ├── HGRAPH/
│   │   ├── HRENDER/
│   │   ├── HHAL/
│   │   ├── Vulkan/
│   │   ├── OpenGLES/
│   │   ├── HShader/
│   │   ├── HMaterial/
│   │   ├── HMesh/
│   │   └── HTexture/
│   │
│   ├── HWorld/
│   │   ├── HScene/
│   │   ├── HEntity/
│   │   ├── HPartition/
│   │   ├── HStreaming/
│   │   ├── HLOD/
│   │   └── HCulling/
│   │
│   ├── HSystems/
│   │   ├── HPhysics/
│   │   ├── HAnimation/
│   │   ├── HAudio/
│   │   └── HInput/
│   │
│   ├── HAsset/
│   ├── HProfiler/
│   │
│   ├── HHost/                 # HHOST (legacy intern/engine-host): IPC, command table, game loop
│   ├── HScript/               # HSCRIPT: script API header + C#, C++, Java runtimes
│   ├── HOffline/              # HOFFLINE (legacy Aetheris / Volcane)
│   │
│   └── HApps/                 # Avalonia tooling tier
│       ├── HShared/           # shared UI library: XIME controls, icons, Loc, dialogs, licensing
│       ├── HHub/
│       ├── HEditor/
│       ├── HInstaller/
│       └── HUninstaller/
│
├── HSL/
│   ├── Language/
│   ├── Lexer/
│   ├── Parser/
│   ├── Semantic/
│   ├── HIR/
│   ├── Optimizer/
│   ├── Codegen/
│   │   ├── SPIRV/
│   │   └── GLSLES/
│   ├── Reflection/
│   └── Tests/
│
├── Tools/
│   ├── HAssetCompiler/
│   ├── HShaderCompiler/
│   ├── HWorldCompiler/
│   ├── HPackageBuilder/
│   └── HDiagnostics/
│
├── Runtime/
├── SDK/
├── Samples/
├── Tests/
├── ThirdParty/
├── Documentation/
├── Legacy/                    # read-only copy of the old source, kept during migration
│
├── CMakeLists.txt
├── README.md
├── ARCHITECTURE.md
├── ROADMAP.md
└── CONTRIBUTING.md
```

# 34. Development Roadmap

## Phase 00 — Legacy Baseline Import [New]

- Place the old source under `Legacy/` untouched.
- Move Hub, Editor, Installer, Uninstaller, HHOST, HSCRIPT and HOFFLINE into the new layout (Appendix A) without behaviour changes.
- Editor migration steps E0–E1 (§26.9): golden screenshots, smoke test, HShared extraction.
- Retire Python-era leftovers listed in Appendix C.

Completion criteria: the Hub launches the Editor, the Editor shows the viewport, and every golden screenshot matches the legacy build.

## Phase 01 — HCORE Foundation

- C++20 infrastructure.
- Logging.
- Error handling.
- Platform detection.
- Window creation.
- Job system.
- Memory tracking.

Completion criteria: HENGINE launches on Windows, Linux and Android.

## Phase 02 — HHAL and HGRAPH

- Vulkan initialization.
- Device detection.
- GPU resources.
- Buffers and images.
- Command management.
- Synchronization.
- Presentation.

Completion criteria: A basic 3D scene renders on supported target devices.

## Phase 03 — HRENDER

- Mesh rendering.
- Camera.
- Materials.
- Lighting.
- Shadows.
- PBR.
- Post-processing.

Completion criteria: A realistic 3D environment renders reliably.

## Phase 04 — HSL

- Language specification.
- Lexer.
- Parser.
- Semantic analysis.
- HIR.
- SPIR-V backend.
- GLSL ES backend.
- Shader reflection.
- Compiler diagnostics.

Completion criteria: One HSL shader can compile and render correctly through both supported graphics backends.

## Phase 05 — Compatibility

- OpenGL ES backend.
- Runtime capability detection.
- Hardware profiles.
- Backend selection.
- Device testing.
- Driver compatibility.

Completion criteria: HENGINE selects and operates an appropriate graphics backend.

## Phase 06 — HSCENE and HENTITY

- Scene hierarchy.
- Entity Component System.
- Transforms.
- Serialization.
- Scene loading.

Completion criteria: Complete scenes can be saved and restored.

## Phase 07 — HASSET

- Asset importers.
- Asset database.
- Asset validation.
- HAsset format.
- Texture processing.
- Mesh optimization.

Completion criteria: External assets can be imported and used by the runtime.

## Phase 08 — HWORLD and HSTREAM

- Spatial partitioning.
- Asynchronous loading.
- LOD.
- Instancing.
- Culling.
- Memory budgets.

Completion criteria: A large world can be traversed without loading every asset simultaneously.

## Phase 09 — Game Systems

- Physics.
- Animation.
- Audio.
- Input.
- Scripting.

Completion criteria: A playable game prototype operates through HAPI.

## Phase 10 — HEDITOR

The Avalonia editor already exists **[Legacy]**. This phase finishes its migration (§26.9 steps E2–E5) and adds the remaining modules; it does not rebuild it.

- Viewport.
- Hierarchy.
- Inspector.
- Asset browser.
- Material editor.
- HSL editor.
- World editor.
- Profiler.
- Build interface.

Completion criteria: Developers can build and manage HENGINE projects through the native editor.

## Phase 11 — Production Readiness

- Automated testing.
- Crash diagnostics.
- Platform testing.
- Performance optimization.
- SDK documentation.
- Versioning.
- Release packaging.
- Compatibility guarantees.

Completion criteria: External developers can build, package and deploy complete applications using HENGINE.

# 35. Engineering Rules

The following rules are mandatory architectural constraints.

1. No direct Vulkan calls outside the Vulkan backend.
2. No direct OpenGL ES calls outside the OpenGL ES backend.
3. No backend-specific objects exposed through HAPI.
4. No mandatory advanced GPU features.
5. No assumption of dedicated VRAM.
6. No requirement to load entire worlds into memory.
7. No platform-specific dependencies in HCORE.
8. All runtime assets must be versioned.
9. GPU resources must have explicit ownership and lifetime management.
10. All backends must pass shared conformance tests.
11. HSL must maintain its own language specification and compiler frontend.
12. HSL must validate target hardware capabilities before code generation.
13. The editor and runtime must share the same core rendering architecture.
14. Third-party dependencies must remain replaceable.
15. Platform-specific workarounds must be isolated from public engine interfaces.
16. The Avalonia UI design (Appendix B) is preserved. Engine changes are absorbed behind HIPC / HAPI-C.
17. Layers 1–6 and HHOST never reference Avalonia, .NET UI types, or any UI toolkit.
18. HIPC and HAPI-C are versioned and defined once; both sides are generated or tested against that definition.
19. The UI thread never blocks on the engine.
20. Shared UI code lives in HShared. No project compiles another program's source files by file link.
21. Every UI-affecting change keeps the golden screenshots passing, or updates them in the same change with a recorded reason.
22. A crash in HHOST, a script, or the path tracer must not terminate the Editor.

# 36. Initial Development Target

The first complete HENGINE prototype must demonstrate:

- Windows execution.
- Linux execution.
- Android execution.
- Vulkan initialization.
- OpenGL ES rendering on Android.
- Automatic graphics backend selection.
- HSL shader compilation.
- 3D building rendering.
- Material and texture loading.
- Camera movement.
- Multiple instances of the same building.
- Basic LOD.
- CPU and GPU profiling.
- Hub launches the Editor on Windows and Linux with the preserved Avalonia design.
- The Editor viewport shows the building rendered by HRENDER through HHAL (Windows child window; Linux shared memory).

This prototype is the foundation for all subsequent engine development.

# 37. Long-Term Vision

HENGINE is intended to become an independent proprietary technology ecosystem.

Its long-term development may include:

- Advanced GPU-driven rendering.
- Proprietary HSL compiler optimizations.
- Advanced world streaming.
- Large-scale open-world simulation.
- Procedural environment generation.
- Advanced physics.
- Proprietary asset compression.
- Advanced animation.
- Expanded platform support.
- Additional native graphics backends.
- Experimental low-level graphics technology.

A proprietary hardware-facing graphics implementation is a possible future research direction, not a prerequisite for HENGINE's independence.

---

# FINAL ARCHITECTURAL STATEMENT

HENGINE is a proprietary hybrid Game Engine and 3D Engine developed by Horizone.

It owns its developer-facing APIs, graphics architecture, rendering systems, shader language, shader compiler, world management, asset pipeline, runtime, and native development environment.

Vulkan and OpenGL ES provide hardware-facing graphics compatibility.

HSL provides the proprietary shader programming foundation.

HEDITOR provides the native development environment, built on Avalonia UI with the existing HENGINE Hub and Editor design preserved.

HENGINE is designed to scale across Windows, Linux and Android, prioritizing maximum hardware compatibility, stability, modularity and long-term technological independence.

**HENGINE — Powered by Horizone. Built independently. Designed to scale.**

## **Final implementation recommendation**

There is one decision I'd make immediately after adopting this specification: establish the HSL language specification before building its compiler.

The compiler should be developed in stages:

1. HSL grammar and language specification.
2. Lexer and parser.
3. Semantic analyzer.
4. HIR definition.
5. SPIR-V code generation.
6. GLSL ES code generation.
7. Validation and reflection.
8. Integration with HRENDER.

This prevents HSL from becoming a collection of shader syntax without a consistent language architecture.

**The first engineering milestone should be HENGINE Prototype 001**, not the entire engine at once: launch on all three platforms, render one realistic building, compile one HSL shader, and demonstrate both graphics backends.

That's the first tangible proof that Horizone Engine is becoming a real proprietary technology. ❤️


---

# Appendix A — Legacy → HENGINE Mapping

Paths are relative to the archive root `HENGINE-old/`.

| Legacy path                                                                 | New location                                   | Action                               |
| --------------------------------------------------------------------------- | ---------------------------------------------- | ------------------------------------ |
| `editor/app/` (Avalonia Editor, `HENGINE.csproj`)                            | `Source/HApps/HEditor`                          | Carry; UI preserved                  |
| `hub/app/` (`HENGINEHub.csproj`)                                             | `Source/HApps/HHub`                             | Carry; UI preserved                  |
| `installer/`, `uninstaller/`                                                 | `Source/HApps/HInstaller`, `HUninstaller`       | Carry                                |
| Shared UI files the Hub links from the editor folder: `EngineSettings`, `LicenseManager`, `SliderTyping`, `RenderDevices`, `RecentProjects`, `SvgIcon`, `Glyph`, `WindowFrame`, `WindowCorners`, `HubToken`, `PanelGradient`, `XoerisDialog`, `XimeProgressBar`, `PreferencesView`, `Loc`, `Languages/*.json`, `resources/svg`, `Bridge/*.cs` | `Source/HApps/HShared` | Refactor into a real library (Rule 20) |
| `editor/app/Core/HENGINEController.cs`                                       | `HShared` (HIPC client)                         | Carry                                |
| `editor/app/Core/ViewportHost.cs`, `OffscreenViewport.cs`                    | `HEditor/Viewport`                              | Carry (§26.3)                        |
| `editor/app/Bridge/*.cs` (view-models, `SceneIO*`, `EditorProject`, physics and animation data) | view-models stay in HEditor; scene and project I/O move toward `Source/HAsset` and `HWorld/HScene` | Split |
| `editor/app/Bridge/ui_bridge_modeling_{libigl,manifold,remesh}.cpp` (113–351 lines, `HENGINEBridgeModeling`) | `Source/HGraphics/HMesh` (geometry processing) | Carry                                |
| other `editor/app/Bridge/ui_bridge_*.cpp` (20–123 lines each)                | `Legacy/`                                       | Not audited; keep only what a gap requires |
| `editor/app/Bridge/twod/hengine_twod.cpp` (`HENGINETwoD`)                    | `HPaint` backend                                | Carry                                |
| `editor/intern/engine-host/`                                                 | `Source/HHost`                                  | Carry; drop Win32 emulation (§26.3)  |
| `editor/intern/aetheris/`, `editor/intern/volcane/`                          | `Source/HOffline`                               | Merge (§9.1)                         |
| `editor/intern/script-csharp/`, `script-cpp/`, `script-java/`                | `Source/HScript`                                | Carry (§15.1)                        |
| `editor/intern/editor-core/`                                                 | `HScriptEditor` native text engine              | Confirm origin first                 |
| `editor/source/` (CMake for `HENGINEBridge` and the `hengine_native` pybind11 module) | `Legacy/`                              | Retire: Python-era; paths are stale (`app/ui/Bridge`), C++17 |
| `editor/intern/xesc/`, `editor/app/scripts/xesc.*`, `.md/xesc_rules.md`      | `Legacy/`                                       | Retire: Electron / Python bundle format |
| `editor/app/sync-natives.py`, `Bridge/build-posix.py`                        | `HBUILD` scripts                                | Keep until CMake covers every native |
| `doc/KEYBOARD_SHORTCUTS.md`, `doc/navigations/`                              | `Documentation/UserGuide`                       | Carry (§26.4)                        |
| `.md/bugs.md`, `.md/features_to-do.md`                                       | `Documentation/Backlog`                         | Carry; fix Python references         |

# Appendix B — Avalonia UI Design Specification (normative)

Values come from `hub/app/App.axaml`, `HubWindow.axaml`, `editor/app/ThreeDEditorWindow.axaml`, `XIMEStyle.cs` and the Editor's tab definitions. Where the Hub's `App.axaml` and a window's local style differ, the window's local style wins in that window.

## B.1 Colors

| Token                          | Value     | Use                                         |
| ------------------------------ | --------- | ------------------------------------------- |
| Window background              | `#0A0A0F` | Hub and Editor window background            |
| BgMain                         | `#1B1B1F` | Main surface                                |
| BgCard                         | `#242428` | Cards                                       |
| BgSidebar                      | `#111116` | Sidebar                                     |
| BgSidebarActive                | `#1E2030` | Default active nav item                     |
| AccentYellow                   | `#FFC94A` | Primary accent                              |
| AccentYellowDark               | `#FFB020` | Accent hover                                |
| AccentGreen                    | `#6DBE47` | Success                                     |
| TextPrimary                    | `#F0F0F5` | Primary text                                |
| TextSecondary                  | `#888899` | Secondary text                              |
| TextMuted                      | `#4A4A5A` | Muted text                                  |
| Border                         | `#2E2E38` | Borders                                     |
| Popup / menu / tooltip panel   | `#1F1F1F` | Border `#333333`, tooltip text `#ECECEC`    |
| Icon hover / pressed           | `#2D3139` / `#252830` | Caption and icon buttons       |
| Close button hover / pressed   | `#E81123` / `#F1707A` | Caption close                  |
| Tree and list hover / pressed  | `#22222C` / `#2A2A36` |                                |
| Tree and list selected         | `#34290F`, hover `#3E3113`, text `#FFC94A` |           |
| Nav hover                      | `#18181E`, text `#BBBBCC` |                            |
| Hub active nav                 | `#18140A` (hover `#201A0C`), text `#FFC94A`, 2 px left accent border |  |
| Log-out text                   | `#666677` |                                             |
| Outline pill hover             | `#1E1E26` |                                             |
| "View all" pill                | `#2A2A35` |                                             |
| Flat accent button             | `#FFC94A`, hover `#FFD770`, pressed `#E6B23F`, text `#1E1E1E` |        |
| Popup item hover               | `#2A2A38`, text `#FFFFFF` (normal `#CCCCCC`) |                         |
| Splitter                       | `#1A1A24`, hover `#FFC94A` | 4 px                         |
| Tool button hover / checked    | `#1C1C2A` / `#FFC94A` with icon `#0A0A0F` |                |
| Value well                     | `#2A2A2D` | Inspector field background                  |

Creation-suite accents: GAME `#FFC94A`, VIDEO `#FF5F5F`, VFX `#3B82F6`, ANIM `#A855F7`, MODEL `#F97316`, SCULPT `#10B981`, COLOR `#EC4899`, PHOTO `#06B6D4`. Inspector tab accents: Tool `#B0B0C0`, Scene `#C8C8D8`, Object `#F0A040`, Modifiers `#5AA0F0`, Particles `#E0B040`, Physics `#6AC0E0`, Object Data `#60D080`, Material `#E06060`.

## B.2 Shape and Size

| Element                         | Value                                   |
| ------------------------------- | --------------------------------------- |
| Hub window / Editor window      | 1280 × 720 / 1400 × 900                 |
| Title bar height                | 37.5 px (drawn decorations default 38)  |
| Hub sidebar width               | 220 px                                  |
| Corner radius: controls / overlays | 4 / 6                                |
| Corner radius: nav item / dashboard card | 10 / 14                        |
| Corner radius: pill buttons     | 20 (View-all pill 16)                   |
| Corner radius: tool button / value well / popup item | 5 / 8 / 4          |
| Tool button                     | 31 × 31 px                              |
| Activity bar button             | 32 px square when collapsed             |
| Editor field height / text      | 22 px / 11 px                           |
| Tree row                        | 20–22 px, text 11.5–12 px               |
| Nav text                        | 13.5 px                                 |
| Value well                      | 30 px tall, 8 px radius, 10 px padding  |
| Theme / fonts                   | `FluentTheme`, dark variant; Inter      |

## B.3 Behaviors That Define the Feel

- Gold hover on splitters; gold fill on the active tool; gold text on the selected tree row.
- Custom thin scrollbar; rounded list, tree and menu states instead of Fluent's blue boxes.
- Animated blob ellipses behind the Hub content (`BlobCanvas`).
- Number fields: type, drag across to scrub, scroll or arrow keys to nudge, right-click to reset.
- Hub's active-page indicator and the editor's `Tag="Active"` state on activity buttons.

# Appendix C — Stale or Conflicting Legacy Material

| File                                   | Problem                                                                                       | Action                               |
| -------------------------------------- | --------------------------------------------------------------------------------------------- | ------------------------------------ |
| `README.md` (root)                     | Empty                                                                                          | Replace with this plan's summary     |
| `doc/README.md`                        | Describes an **Electron** UI and a "Python scripting" stack                                    | Rewrite: Avalonia UI, C++ host       |
| `.md/hengine_prompt.md`                | A **WPF / C++/CLI** bridge prompt (10 bridge modules, 151 third-party libraries, `HwndHost`)   | Archive as history                   |
| `.md/avalonia_port_plan.md`            | Phase 0 and the "3D editor is a stub" status are out of date: the editor is ported (about 40 partial files) | Archive; keep §26.8 rules       |
| `.md/xesc_rules.md`                    | Electron-builder pipeline for `.xesc` bundles                                                  | Archive                              |
| `.md/features_to-do.md`                | Names Python hot-swap scripting; a status note says "all 16 engines fully integrated with Python APIs"; only that line is marked done | Refresh against this plan |
| `editor/source/CMakeLists.txt`         | Refers to `app/ui/Bridge` (a path that no longer exists) and C++17                              | Retire or fix (Appendix A)           |
| `.md/assistant.md`, `doc/.private/assistant_prompt.md` | An AI-agent persona prompt; unrelated to the engine                                  | Keep out of the engine repo          |
| `.md/file_directory_list.md`           | Listing of an older tree that includes build objects and Python files                          | Archive                              |

# Appendix D — Decisions Made and Gaps

## D.1 Decisions this revision made for you (change them if wrong)

1. **Avalonia is the editor's UI toolkit**, and "native" means the C++20 engine behind it (§2, §26).
2. **Android is runtime-only**; no Android editor (§3.4).
3. **macOS is out of scope** though its code paths remain (§3.4).
4. **Aetheris and Volcane become one module, HOFFLINE**, based on Volcane (§9.1).
5. **Legacy physics stays behind HPHYSICS** until Jolt matches it (§22).
6. **JSON-lines IPC stays** as the control channel, with a version handshake and a shared schema added (§26.5).

## D.2 Questions only you can answer

1. **Brand.** The UI, license text and account service say *Xoeris* ("Xoeris Account", `xoeris_*.svg`, "Copyright (c) 2018 - 2026 Xoeris"), while this plan says *Horizone*. Preserving the UI keeps the Xoeris wording. Rebrand, or keep both (Horizone Engine under the Xoeris umbrella)?
2. **Scope of the Creation Suite page.** The Hub offers eight suites (Game, Video, VFX, Anim, Model, Sculpt, Color, Photo). This plan covers a game and 3D engine. Keep all eight cards, or mark Video, Color and Photo as not part of HENGINE?
3. **C# scripting on Android.** Ship a .NET runtime in the Android runtime, or limit Android scripting to C++ (cooked ahead of time)?
4. **`intern/editor-core` (HIDEEditorCore).** Is it shared code from your HIDE product, and should HENGINE depend on it?
5. **Licensing of the embedded engines.** The old build references third-party libraries (`extern/`, not in the archive). Each needs the license review §32 requires.

## D.3 Gaps in the archive

- **Not included:** `extern/` (third-party libraries), `Bridge/viewport/` (the source of `HENGINEViewport.dll`, which HHOST loads and which does the real-time drawing and edit/sculpt geometry), `intern/xesc` sources beyond its CMake file, and `Bridge/Binaries`. The real-time renderer that HRENDER replaces could not be inspected; its behaviour must be captured with golden screenshots (E0) rather than read from code.
- The Hub and Editor were read for structure, styles and menus. Individual windows (Paint, Sequencer, NLA, Geometry Nodes, UV, Motion Tracking) were mapped from their names and sizes, not read in full.
- `VERSION.md` contains the text `1.01.01`, which is not a valid version string, while both programs declare `1.0.0`. Decide the numbering HENGINE adopts.
