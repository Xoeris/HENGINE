Please update automatically by AI agents if any modification accurs!

This is for AI agents only!

This file should be updated in real time as AI agents make changes to the project, so that AI agents can always see the latest features to implement.

Please add more features if any accurs!  and update automatically by AI agents if any modification accurs! Use the most efficient way to implement the features. 

*Note for AI agent: If any features are already successfully implemented, mark with checkbox ✔ symbol for easy to remember.*

# HENGINE ENGINE — 25 FEATURES TO IMPLEMENT

---

**CORE ENGINE**

1. Smart Asset Streaming — Assets load and unload automatically based on camera distance and scene priority. Never load everything into memory at once. Use a background thread pool to stream textures, meshes, and audio in chunks while the engine runs without freezing the viewport.

2. Live Scene Collaboration — Multiple users edit the same scene simultaneously over the network. Each user has a colored cursor visible to others. Changes sync in real time via USD delta updates. Conflict resolution uses last-write-wins per entity component, not per entire entity.

3. Infinite World System — The world has no size limit. Space is divided into tiles that activate and deactivate as the camera moves. Each tile is an independent USD layer. The engine loads neighboring tiles predictively based on camera velocity direction.

4. Hot Swap Scripting — Python scripts attached to entities reload instantly when the file is saved on disk. The engine preserves entity state across the reload so position, health, and custom data survive the script change without restarting the scene.

5. Unified Undo History — Every action across all 16 engines is recorded into a single linear undo stack. Sculpting a mesh, adjusting a color grade, moving an entity, and editing a shader node are all undoable in one consistent Ctrl+Z chain regardless of which engine made the change.

---

**RENDERING**

6. Nanite-Style Virtual Geometry — Meshes with millions of polygons render at full detail without manual LOD creation. The renderer dynamically selects the right triangle density per mesh based on screen-space pixel coverage per frame.

7. Global Illumination Baking — One-click lightmap bake using path tracing on the CPU or GPU. Baked results are stored per scene tile as EXR textures and blended with real-time direct lighting at runtime for a hybrid GI result.

8. Temporal Anti-Aliasing with AI Upscaling — The renderer renders at half resolution and uses an ONNX-based upscaler to reconstruct full resolution each frame. Ghost reduction uses velocity buffers per entity to discard stale samples on fast-moving objects.

9. Volumetric Atmosphere System — Real-time sky, fog, clouds, and god rays driven by a physically based atmospheric scattering model. Time of day is animated on a 24-hour cycle. Cloud density and wind direction are controllable parameters from the scene inspector.

10. Multi-Camera Render Pipeline — Run up to 16 cameras simultaneously in one scene. Each camera has independent resolution, post-process stack, and color grade. Used for split-screen games, security camera systems, rear-view mirrors, and cinematic multi-angle capture.

---

**EDITOR**

11. Procedural Layout Generator — Type a description like "a medieval village with a market square and outer wall" and the AI engine generates a fully populated USD scene with placeholder meshes, navmesh, lighting, and audio zones placed realistically.

12. Smart Snapping System — Objects snap to surfaces, edges, vertices, grid, angles, and custom guides simultaneously. The snapping target is predicted from the drag direction and highlighted before the drop. Snapping rules are configurable per project.

13. Timeline-Driven Scene States — The scene has named states (Intro, Gameplay, Cutscene, Credits) each stored as a USD variant. Switching states on the timeline transitions all entity properties, camera positions, lighting, and audio smoothly using interpolated curves.

14. Reference Image Overlay — Drop a concept art image or blueprint into the viewport and it sticks as a semi-transparent overlay at a locked world position. Useful for modeling and blocking out scenes against reference without leaving the engine.

15. Collaborative Review Mode — Invite a reviewer into the project as a read-only observer. They can place sticky note annotations on entities, frames of the timeline, or nodes in the shader graph. Annotations are stored as USD metadata and show up in the hierarchy panel.

---

**AI ENGINE**

16. AI Texture Synthesis — Paint a rough color block on a mesh and the AI engine generates a full PBR material set (base color, roughness, metallic, normal map) from it using a local ONNX diffusion model. No internet required. Results are editable in the material node graph.

17. Motion Matching System — Characters animate by searching a library of motion capture clips at runtime and blending the best match for the current velocity, direction, and terrain. No manually authored state machine needed. The AI picks transitions automatically.

18. Dialogue and Lip Sync Generation — Type a line of dialogue, select a character, and the AI engine generates matching mouth shapes, head movement, and eye blinks automatically using whisper.cpp for timing analysis and a local face animation model.

19. Auto Rigger — Import any humanoid, quadruped, or creature mesh and the AI engine places a skeleton, weights the skin, and sets up IK handles automatically. Takes under 10 seconds for a standard character mesh. The result is fully editable.

20. Predictive Performance Profiler — The AI engine monitors frame time, draw call count, and memory usage and predicts which assets or systems will cause a performance bottleneck before it happens. It suggests specific fixes like merge these meshes, reduce this texture resolution, or cache this calculation.

---

**PIPELINE & INTEGRATION**

21. One-Click Platform Parity Testing — Run the current scene simultaneously in Windows, Linux, Web, and Android simulation modes side by side in split viewport panels. Differences in shading, physics, or audio are highlighted automatically so cross-platform bugs are caught before export.

22. Version Diffing for Scenes — Compare any two saved versions of a USD scene visually. Changed entities are highlighted in the viewport. Added entities show in green, removed in red, modified in yellow. Individual component changes are listed in the inspector diff panel.

23. Asset Dependency Graph — Click any asset and see a visual node graph showing every other asset, script, shader, and scene that references it. Deleting or modifying the asset shows exactly what will break before you confirm the change.

24. Live Performance Capture Stage — Connect a phone camera or webcam as a live input device. The AI engine extracts face tracking, body pose, and hand gestures in real time and streams them directly onto a rigged character in the viewport using mediapipe and a custom retargeting layer.

25. Distributed Simulation — Split a large physics or fluid simulation across multiple machines on the same network. Each machine simulates a spatial partition of the scene. Results are merged back into the main HENGINE instance each frame via the networking engine. Useful for crowd simulations with thousands of agents or large-scale fluid sims that exceed single-machine memory.


**RENDERING (continued)**

26. Ray Traced Reflections — Screen-space reflections fall back to ray traced reflections automatically when the reflected surface leaves the screen. The transition between SSR and RTX is seamless with no pop. Reflection quality is per-material, not global.

27. Subsurface Scattering — Skin, wax, marble, and translucent materials simulate light penetrating the surface and scattering internally. Scattering radius and color are PBR parameters in the material node graph. Rendered in real time using a separable screen-space SSS pass.

28. Adaptive Resolution Scaling — The renderer monitors GPU frame time every 16ms and dynamically raises or lowers internal render resolution to maintain a target FPS. The scaling is per-region using a foveated approach, keeping the center of the viewport at full resolution.

29. Geometry Instancing System — Place millions of identical objects like trees, rocks, grass blades, and crowd characters with a single draw call using GPU instancing. Each instance has independent transform, color tint, and animation offset. Managed through a dedicated instancer component in the ECS.

30. Decal Projection System — Project textures onto any surface in world space without modifying the mesh UV or geometry. Decals support PBR channels, opacity masks, and normal blending. Used for bullet holes, blood splatter, graffiti, weathering, and environmental storytelling.

31. Portal Rendering — Define two portal planes in the scene and the renderer draws what is visible through one portal from the perspective of the other in real time. Supports recursive portals up to four levels deep. Used for mirrors, teleporters, impossible spaces, and magic doorways.

32. Procedural Sky System — A fully dynamic sky driven by physical parameters including sun position, atmospheric density, ozone layer thickness, and Mie scattering coefficients. The sky automatically drives ambient light color, shadow color, and fog color so the entire scene lighting updates when you move the sun.

33. Depth of Field with Bokeh Shapes — Camera focus blur with physically accurate bokeh using custom aperture shapes loaded as alpha textures. Supports hexagonal, circular, anamorphic, and custom hand-drawn bokeh blades. Focus distance is animatable and can be locked to an entity.

34. Motion Blur Per Object — Each entity has independent motion blur based on its velocity vector per frame. Fast-moving objects blur along their direction of travel. Static objects never blur even if the camera rotates. Shutter angle is configurable per camera.

35. Light Baking with Denoising — Path-traced lightmap bakes use an ONNX-based denoiser to produce clean results in seconds instead of hours. Bakes at 4K per tile with configurable sample counts. Baked lightmaps are stored in EXR and automatically assigned to the mesh material.

---

**VFX ENGINE (continued)**

36. Pyro FX Solver — A full voxel-based fire and explosion solver running on the GPU. Fuel burns, temperature rises, buoyancy lifts smoke, and wind advects the volume. Compatible with the OpenVDB pipeline so simulations cache to disk and play back at any speed.

37. Flip Fluid Simulator — Hybrid particle-grid fluid simulation for water, lava, honey, and blood. Surface tension, viscosity, and density are physically parameterized. The fluid surface is automatically meshed each frame using marching cubes and fed into the renderer as a dynamic mesh.

38. Destruction System — Meshes shatter into procedurally generated fragments driven by a stress simulation. Fracture patterns are pre-computed at authoring time using Voronoi, brick, or custom crack patterns. Impact force, direction, and material hardness control how the mesh breaks at runtime.

39. Rigid Body Simulation in VFX — Secondary VFX elements like debris, sparks, shell casings, and glass shards simulate as rigid bodies inside the VFX engine and interact with the physics scene. Collision with the scene mesh feeds back into the particle system for realistic scatter.

40. Vector Field Forces — Author a 3D vector field in the viewport using a visual brush. The field is stored as a 3D texture and used to push particles, fluids, and volumes. Combine multiple fields with blend weights for complex swirling, spiraling, and tunneling effects.

41. Strand-Based Hair and Fur — Simulate thousands of individual hair strands with full physics including gravity, wind, collision with the body mesh, and inter-strand friction. Hair is rendered using a dedicated strand renderer with anisotropic highlights and deep opacity shadow maps.

42. Pyro Cached Playback — All pyro, fluid, and cloth simulations export to OpenVDB sequence caches automatically. The timeline scrubs through cached frames instantly. Cache files are stored per simulation object and referenced by the scene so assets are portable across machines.

43. GPU Crowd Simulation — Simulate thousands of unique characters on the GPU simultaneously. Each agent has independent animation state, velocity, avoidance steering, and goal pathfinding. The crowd is rendered using GPU instancing with per-instance animation offset and LOD.

---

**CINEMATIC ENGINE (continued)**

44. Virtual Camera System — A virtual camera controlled by gamepad or phone in real time during scene playback. Camera shake, handheld wobble, and lens breathing are physically simulated. Recorded takes are stored as animation curves on the camera entity and editable in the timeline.

45. Anamorphic Lens Simulation — Cinematic lens effects including horizontal lens flares, anamorphic bokeh ovals, lens breathing on focus pulls, chromatic aberration, and barrel distortion. Each effect is parameterized per camera and animatable on the timeline.

46. Multi-Layer Compositing — Stack render passes including beauty, diffuse, specular, AO, depth, normal, motion vector, cryptomatte, and emission as separate layers in the compositing graph. Adjust each pass independently before combining the final image.

47. Sequence Rendering Queue — Queue multiple scenes, camera angles, frame ranges, and resolution targets into a single render batch. Each job specifies its own output format, color space, and post-process settings. The queue runs overnight and outputs directly to the pipeline folder structure.

48. Subtitles and Closed Captions — A dedicated subtitle track in the NLE timeline with typed text, font, size, position, and fade animation per line. Exports to SRT, VTT, and burned-in video. Supports right-to-left text and Unicode for all languages.

49. Green Screen Keying — A real-time chroma key node in the compositing graph. Spill suppression, edge softening, and despill color correction are separate controls. Works on both pre-recorded footage and live camera feeds brought in via GStreamer.

50. Scene Audio Mix Export — Export the full audio mix of the current timeline as a separate WAV or OPUS file alongside the video. Supports stems export, individual track isolation, and Dolby Atmos spatial audio metadata embedding.

---

**ANIMATION ENGINE (continued)**

51. Cloth Simulation on Characters — Capes, skirts, loose sleeves, and scarves simulate as cloth pinned to the skeleton at attachment points. Cloth collides with the character body and environment geometry. Wind from the simulation engine pushes the cloth naturally.

52. Procedural Walk Cycle — Generate a walk, run, sneak, and limp animation automatically from a skeleton definition without any keyframe authoring. The procedural system places feet on uneven terrain, adjusts hip sway for speed, and blends cycles based on velocity.

53. Spring Bone Secondary Motion — Ears, tails, ponytails, antennae, and accessories follow the skeleton with spring physics automatically. Stiffness, damping, gravity multiplier, and collision radius are per-bone parameters. No simulation required, runs analytically each frame.

54. Animation Compression — Animation curves are compressed using a delta encoding scheme that removes redundant keyframes within a configurable error threshold. A 30-second walk cycle goes from 2MB to under 80KB with no visible quality difference at normal viewing distance.

55. Mirroring and Symmetry Tools — Mirror a pose, animation clip, or entire retargeting session from left to right or right to left with one click. The system matches bones by naming convention and corrects rotation axes automatically for standard skeleton setups.

56. Crowd Animation Library — A library of base motion clips that the crowd simulation samples, blends, and varies to produce unique-looking characters. Clips include idle breathing, looking around, walking variations, reactions, and interactions. Variation is controlled per agent by seeded randomization.

---

**MODELING ENGINE (continued)**

57. Parametric Architecture Tools — Dedicated tools for building walls, floors, doors, windows, stairs, and roofs from parameters. Each element updates when dimensions change. The output is a clean polygon mesh that exports as a standard asset.

58. UV Unwrapping and Packing — Automatic UV unwrap using angle-based flattening with manual override for selected faces. UV islands are packed into the UV space efficiently using a bin-packing algorithm. Seam placement is suggested by the system based on surface curvature.

59. Normal Map Baking — Bake high-resolution mesh detail down to a normal map on a low-resolution mesh in one click. Cage offset, ray distance, and smoothing groups are configurable. Output supports DirectX and OpenGL normal conventions selectable per project.

60. Retopology Tools — Draw new edge loops over a high-resolution sculpt using a live retopology brush. The new mesh snaps to the sculpt surface. Symmetry and pole placement guides help produce animator-friendly topology. Output feeds directly into the rigging pipeline.

61. Procedural Scatter — Place objects across a surface driven by density maps, slope angle, altitude, and curvature. Painted weight maps control where objects appear. Scatter respects collision so objects never intersect each other or clip into the ground.

62. Edge Crease and Subdivision Weights — Control how subdivision smoothing treats individual edges and vertices. Sharp creases stay hard while the surrounding surface smooths. Crease values are stored per edge as a float so blending between sharp and soft is animatable.

---

**SCULPTING ENGINE (continued)**

63. Trim and Polish Brushes — Surface trim brushes flatten geometry against an imaginary plane at the brush center. Polish brushes smooth and regularize the surface while preserving sharp features. Both brushes support custom alpha stencils for patterned trimming.

64. Cloth Sculpting Mode — A dedicated sculpting mode that simulates cloth folding as you push and pull. Gravity drapes the mesh naturally and surface tension resists stretching. Used for sculpting realistic fabric, draping garments, and organic soft tissue.

65. Sculpt Layer Masking — Paint a mask on the sculpt surface to protect regions from brush strokes. Masked areas are shown with a visual overlay. Invert, blur, sharpen, and expand mask operations let you quickly define complex protected regions.

66. Multiresolution Sculpt Baking — Sculpt details at multiple subdivision levels simultaneously. Changes at a low level reshape the base form while changes at a high level add fine detail. Bake the difference between levels to a displacement or normal map for export.

67. 3D Texture Painting — Paint directly onto the 3D mesh surface in any of the PBR channels simultaneously. Brush strokes project correctly onto the surface accounting for surface normal. Works across UV seams without visible artifacts.

68. Remesh by Feature — Automatically regenerate the mesh topology guided by surface curvature, feature edges, and a target polygon count. The result preserves sharp edges and smooth areas with appropriate density. Runs in under two seconds for meshes up to 10 million polygons.

---

**MATERIAL & SHADER ENGINE (continued)**

69. Substance-Style Layer Stack — Stack material layers with blend modes and masks on top of each other like Photoshop layers but for 3D materials. Each layer is a full PBR material with its own UV scale, rotation, and procedural generators. Layer order and opacity are animatable.

70. Procedural Texture Generators — Built-in nodes for noise (Perlin, Voronoi, Simplex, Worley), patterns (brick, tile, weave, hexagon), and natural surfaces (wood grain, marble veins, rust, concrete). All generators are resolution-independent and computed on the GPU.

71. Shader Graph Version Control — Every change to a shader graph is tracked with a timestamp and author name. Roll back to any previous version of the graph. Branch the graph to experiment with alternative approaches and merge changes back selectively.

72. Material Instancing — Define a master material with exposed parameters. Create lightweight instances that override only specific parameters without duplicating the full shader. Thousands of instances share one compiled shader program but each renders with unique values.

73. Cross-Engine Material Sharing — A material authored in the Material Engine is automatically available in the Game, VFX, Cinematic, and Sculpting engines without any export or conversion step. All engines reference the same MaterialX file and compile it for their own render context.

---

**COLOR GRADING ENGINE (continued)**

74. Per-Shot Color Memory — Each clip in the NLE timeline remembers its own color grade independently. Switching between clips in the timeline automatically loads that clip's grade into the color panels. A master grade layer sits above all shot grades and affects the whole timeline.

75. Color Trace — Click any pixel in the viewport or timeline preview and trace its exact color value through every stage of the OCIO pipeline from scene-linear through tone mapping to display output. Shows the numeric value at each transform step for color troubleshooting.

76. Automatic Color Match — Select two clips in the timeline and automatically match the color grade of one to the other using a statistical histogram matching algorithm. Adjustable per channel with a blend slider to dial in how strongly the match is applied.

77. HDR Display Calibration — Profile the connected display using a colorimeter and store the calibration as an OCIO display transform. All viewport and timeline previews use the calibrated profile so what you see matches the mastered output exactly.

---

**AUDIO ENGINE (continued)**

78. Procedural Audio Synthesis — Generate sound effects algorithmically from parameters instead of using pre-recorded samples. Footsteps on different surfaces, explosions of different sizes, and engine sounds at different RPMs all synthesize in real time and vary naturally on every playback.

79. Adaptive Music System — The music layer reacts to gameplay state. Define stems for each intensity level and the system crossfades between them based on engine events. Battle, exploration, stealth, and victory states each trigger smooth musical transitions without hard cuts.

80. Acoustic Ray Tracing — Sound bounces off surfaces realistically using ray casting through the scene geometry. Hard surfaces create sharp echoes and soft surfaces absorb sound. The acoustic simulation updates in real time as geometry changes or the listener moves.

81. Dialogue Priority System — When multiple characters speak simultaneously, a priority system ducks lower-priority voices, queues lines, and ensures the most important dialogue is always audible. Priority levels are set per audio source component and override-able by script.

82. Waveform Visualization in Timeline — Every audio clip in the NLE timeline shows its waveform as a rendered image in the track. Zoom level scales the waveform detail. Clicking a peak in the waveform scrubs the playhead to that exact frame.

---

**AI ENGINE (continued)**

83. AI Scene Critique — Analyze the current scene and return a written report on lighting quality, composition balance, polygon budget, texture memory usage, draw call count, and potential visual issues. The report links directly to the problem entity or asset.

84. Smart Object Placement — Drag a category label like "tree" or "lamp post" into the viewport and the AI places it in the most contextually appropriate location based on existing scene content, surface normals, and proximity to other objects of the same type.

85. Code Autocomplete for Scripts — The local LLM provides autocomplete suggestions as you type Python scripts in the script editor panel. Suggestions are context-aware, using the current scene entities, components, and engine API as the completion vocabulary.

86. Semantic Scene Search — Type a natural language query like "all red metallic objects near the door" into the asset browser and the AI returns matching entities from the scene. Search understands material properties, spatial relationships, and entity names without requiring exact matches.

87. Animation Style Transfer — Apply the motion style of one animation clip to another. Transfer the bouncy energy of a cartoon walk onto a mocap walk cycle, or the weight and hesitation of a tired walk onto an athletic run. Style blending is controlled by a single influence slider.

88. AI Background Removal — Remove the background from any image in the photo editing engine using a local segmentation model. The result is a clean alpha cutout with edge refinement. Works on complex hair, fur, and transparent materials.

89. Terrain Erosion Simulation — Generate geologically realistic terrain erosion using a hydraulic and thermal erosion simulation guided by an AI terrain model. River channels, alluvial fans, cliff faces, and talus slopes form automatically from a simple heightmap input.

90. Automatic Asset Tagging — When an asset is imported, the AI engine analyzes its geometry, texture, and material and automatically assigns searchable tags like outdoor, organic, destroyed, metallic, small, and architectural. Tags are stored as USD metadata and searchable in the asset browser.

---

**SIMULATION ENGINE (continued)**

91. Soft Body Deformation — Meshes deform physically under compression, stretching, and impact. Rubber balls squash and stretch on bounce. Flesh jiggles under acceleration. Stiffness, damping, and volume preservation are per-material parameters in the physics component.

92. Magnetic and Electrical Field Simulation — Define magnetic fields and electrical charge distributions in the scene. Metal objects are attracted, particles follow field lines, and lightning arcs between high-charge objects. Visualized as field lines in the editor and used in both gameplay and VFX contexts.

93. Ocean and Wave Simulation — A GPU-accelerated ocean surface using FFT-based wave synthesis. Swell height, choppiness, wind direction, and foam coverage are animatable parameters. The ocean mesh tiles infinitely and integrates with the fluid simulation for boat wakes and splashes.

94. Fracture and Stress Simulation — Structural engineering-style stress simulation on static meshes. Visualizes stress concentrations as a heat map overlay and predicts fracture lines before running the actual destruction simulation. Used for pre-authoring destruction in a physically plausible way.

95. Fabric and Textile Simulation — Dedicated cloth solver for flat woven fabric with thread-level detail. Different weave patterns produce different mechanical behavior. Denim resists stretching, silk flows freely, and leather holds shape. Fabric interacts with all rigid and soft body objects.

---

**NETWORKING ENGINE (continued)**

96. Lag Compensation System — The server rewinds entity state by the client's reported latency before processing hit detection. Fast-moving projectiles and melee attacks register correctly even on high-latency connections. Compensation window is configurable up to 200ms.

97. Deterministic Lockstep Mode — All clients run the exact same simulation using the same inputs at the same tick. No state synchronization needed because every machine produces identical results. Ideal for strategy games and simulations where perfect replay and desync detection are required.

98. Relay Server Integration — Automatically route connections through a relay server when a direct peer-to-peer connection fails NAT traversal. The relay is transparent to the game code and falls back automatically without any manual configuration by the user.

---

**BUILD & DEPLOYMENT ENGINE (continued)**

99. Delta Patching System — When a new version ships, only the changed `.xesc` files are downloaded by the user instead of the full build. A manifest file lists the hash of each bundle. The launcher compares hashes and downloads only what changed. Reduces update size by up to 95% for minor patches.

100. Build Analytics Dashboard — Every build records compile time per module, output file size, asset count, and compression ratio into a local database. A dashboard panel shows trends over time so you can spot which engine module is growing in size unexpectedly or which build step is slowing down the pipeline.

# HENGINE — 16-Engine Integration Tracker
> Status: **All 16 engines fully integrated with Python APIs and C++ native bindings.** ✅

## Engine Status

| # | Engine | Python Module | Libraries |
|---|--------|--------------|-----------|
| 01 | Game | `engines/game/__init__.py` ✅ | EnTT, Bullet, Jolt, Box2D, SDL2, GLFW, bgfx, RP3D, OGRE, PhysX |
| 02 | VFX | `engines/vfx/__init__.py` ✅ | OpenVDB, Effekseer, Field3D, partio, OpenEXR, Blosc, NanoVDB |
| 03 | Cinematic | `engines/cinematic/__init__.py` ✅ | FFmpeg, MLT, OTIO, GStreamer, OpenFX, x265, libvpx, libaom |
| 04 | Animation | `engines/animation/__init__.py` ✅ | ozz, Assimp, OpenFBX, Alembic, USD, BVHy, OAT |
| 05 | Modeling | `engines/modeling/__init__.py` ✅ | OpenMesh, CGAL, libigl, OpenSubdiv, Manifold, Open3D, MeshLib, Cork, Draco, TetWild |
| 06 | Sculpting | `engines/sculpting/__init__.py` ✅ | OpenVDB, libigl, CGAL, NanoVDB, InstantMeshes, QuadriFlow, Blosc |
| 07 | Material | `engines/material/__init__.py` ✅ | MaterialX, OSL, glslang, SPIRV-Cross, shaderc, Slang, SPIR-V Tools, naga |
| 08 | Color | `engines/color/__init__.py` ✅ | OCIO, OpenEXR, LittleCMS, colour-science, CTL, rawspeed, libraw, Imath |
| 09 | Photo | `engines/photo/__init__.py` ✅ | OIIO, GEGL, libvips, Pillow, libpng, libjpeg-turbo, OpenEXR, libwebp, Wand, skimage |
| 10 | Audio | `engines/audio/__init__.py` ✅ | SoLoud, OpenAL, miniaudio, PortAudio, libsndfile, RtAudio, SteamAudio, FFTW, Opus, RubberBand |
| 11 | AI | `engines/ai/__init__.py` ✅ | ONNX, LibTorch, TFLite, llama.cpp, whisper.cpp, ncnn, OpenCV, sd.cpp, MNN, mediapipe |
| 12 | Simulation | `engines/simulation/__init__.py` ✅ | Bullet, Jolt, PhysX, Chrono, Taichi, OpenFOAM, SPH-EXA, FEniCS, PyBullet |
| 13 | UI/UX | `engines/ui_ux/__init__.py` ✅ | RmlUI, Nuklear, Yoga, nanogui, FLTK, Qt, Avalonia, CEGUI, Clay |
| 14 | Networking | `engines/networking/__init__.py` ✅ | GNS, ENet, yojimbo, ZeroMQ, Asio, libwebsockets, SLikeNet, netcode.io, lz4, zstd |
| 15 | Build | `engines/build/__init__.py` ✅ | CMake, Ninja, vcpkg, Conan, PyInstaller, Nuitka, AppImage, Flatpak, electron-builder |
| 16 | Pipeline | `engines/pipeline/__init__.py` ✅ | OpenUSD, OTIO, Alembic, OpenAssetIO, OpenFX, Rez, OpenCue, Gaffer, OpenPype, AYON |

## Shared Library Map

| Library | Native binding in | Python engines using it |
|---------|------------------|------------------------|
| OpenVDB | pyopenvdb + `vfx_bindings.cpp` | VFX (02), Sculpting (06) |
| Blosc | blosc2 Python | VFX (02), Sculpting (06) |
| OpenEXR | OpenEXR Python wheel | VFX (02), Color (08), Photo (09) |
| Alembic | `animation_bindings.cpp` | Animation (04), Pipeline (16) |
| OpenTimelineIO | otio Python wheel | Cinematic (03), Pipeline (16) |
| OpenFX | `cinematic_bindings.cpp` | Cinematic (03), Pipeline (16) |
| Jolt Physics | `game_bindings.cpp` | Game (01), Simulation (12) |
| Bullet / PyBullet | `game_bindings.cpp` + pybullet | Game (01), Simulation (12) |
| PhysX | `game_bindings.cpp` | Game (01), Simulation (12) |
| OpenUSD | pxr wheel + native | Animation (04), Pipeline (16) |
