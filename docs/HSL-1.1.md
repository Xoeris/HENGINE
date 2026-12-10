# HSL 1.1 — Horizone Shading Language Specification

Status: implemented by `source/Shaders` (`HEngineShaders` compiler library, namespace `HEngine::Shaders`) and `hslc` (command line). ARCHITECTURE §10.
HSL 1.1 is a strict superset of 1.0: every 1.0 shader compiles unchanged. Additions are marked **(1.1)** and listed in §9.

## 1. Lexical structure

- Source is UTF-8. Comments: `// line` and `/* block */`.
- Identifiers: `[A-Za-z_][A-Za-z0-9_]*`. Identifiers starting with `h_` or `gl_` are reserved.
- Literals: integer `42`, float `1.0`, `.5`, `2e-3` (a float literal has a `.` or an exponent), `true`, `false`.
- Keywords: `shader properties attributes varyings vertex fragment compute fn out let var const return if else for in break continue discard true false`
  (`out`, `break`, `continue` are new in 1.1).
- Punctuation: `{ } ( ) [ ] ; , . .. : -> = += -= *= /= + - * / % < <= > >= == != && || !`.

### 1.1 Conditional compilation

Line directives, evaluated before lexing against the defines given to the compiler (`CompileOptions::defines`):
`#define NAME`, `#ifdef NAME`, `#ifndef NAME`, `#if NAME` (true when defined and not `0`), `#else`, `#endif`.
Every combination of defines is a **shader variant**; the compiler output is per variant.

## 2. Types

| HSL | Meaning | std140 size / align |
| --- | --- | --- |
| `bool` | boolean | 4 / 4 |
| `int` | 32-bit signed integer | 4 / 4 |
| `float` | 32-bit float | 4 / 4 |
| `float2` `float3` `float4` | float vectors | 8/8, 12/16, 16/16 |
| `int2` `int3` `int4` | integer vectors | 8/8, 12/16, 16/16 |
| `float2x2` `float3x3` `float4x4` | column-major float matrices | 32/16, 48/16, 64/16 |
| `color` | alias of `float4` (marks an sRGB-authored value for tools) | 16 / 16 |
| `texture2D` | sampled 2D texture; only in `properties` | — |
| `texture3D` | sampled 3D (volume) texture; only in `properties` **(1.1)** | — |

There are no implicit conversions except an integer **literal** used where a float is expected.
Constructors: `float3(x, y, z)`, `float4(v3, w)`, `float4(s)` (splat), `float3x3(c0, c1, c2)`, `float(i)`, `int(f)`.
Swizzles on vectors: any 1–4 of `xyzw` or `rgba` (not mixed). Assigning to a swizzle requires distinct components.
Indexing: `v[i]` on vectors (scalar), `m[i]` on matrices (column vector).

## 3. Shader structure

```hsl
shader Name
{
    properties { color Tint = float4(1.0); float Strength = 1.0; texture2D Albedo; }
    attributes { float3 position; float2 uv; }     // vertex inputs, location = declaration order
    varyings   { float2 uv; }                      // vertex -> fragment, interpolated
    const float PI = 3.14159265;                   // compile-time constant, folded
    fn luminance(float3 c) -> float { return dot(c, float3(0.2126, 0.7152, 0.0722)); }
    fn split(float3 c, out float l, out float3 chroma) { l = luminance(c); chroma = c - float3(l); }  // (1.1)

    vertex   { vary.uv = attr.uv; return float4(attr.position, 1.0); }      // returns the clip-space position
    fragment { return sample(Albedo, vary.uv) * Tint; }                       // returns the color of target 0
}
```

- One `shader` per file. `vertex` and `fragment` are required. `compute` is reserved and reported as not supported (1.0 and 1.1).
- Function parameters are inputs (read-only) unless marked `out` **(1.1)**. An `out` parameter is write-and-read inside the
  function and its value is copied back to the caller on return; the argument at the call site must be an assignable
  lvalue (a `var`, an `out` parameter, a swizzle or an index of one) of exactly the parameter type. Textures cannot be
  passed as parameters; they are read through properties.
- `properties` become one uniform block (std140) plus one binding per texture. Properties are read by bare name.
  A default (`= const-expr`) is recorded in reflection; it is not applied by the GPU.
- `attr.<name>` reads an attribute (vertex stage only). `vary.<name>` is written in `vertex` and read in `fragment`.
- Clip space follows the HSL convention on every backend: +Y up, depth −1..1 (the Vulkan backend converts).

## 4. Statements

`let n = e;` (immutable) · `var n: T = e;` / `var n = e;` (mutable) · `lvalue = e;` and `+= -= *= /=` ·
`if (c) { } else if (c) { } else { }` · `for i in a..b { }` (int, `a` inclusive, `b` exclusive) ·
`break;` · `continue;` **(1.1)** — only inside a `for` loop; they apply to the innermost loop ·
`return e;` · `discard;` (fragment only). Conditions must be `bool`. There is no ternary operator; use `if` or `mix`/`step`.

## 5. Expressions and operators

Precedence (high → low): postfix `()` `.` `[]` · unary `-` `!` · `* / %` · `+ -` · `< <= > >=` · `== !=` · `&&` · `||`.
Arithmetic needs matching types, except vector∘scalar and matrix∘scalar; `matrix * vector` and `matrix * matrix` are
linear-algebra products. `%` is integer-only. Comparisons yield `bool` (scalars only); `&& || !` take `bool`.

## 6. Built-in functions

`T` = `float`, `float2`, `float3` or `float4` (all arguments the same `T`, or `float` where written).

| Function | Signature |
| --- | --- |
| `abs sign floor ceil fract sqrt exp log sin cos tan` | `T f(T)` |
| `asin acos degrees radians` **(1.1)** | `T f(T)` (angles in radians; `degrees`/`radians` convert) |
| `atan` **(1.1)** | `T atan(T)` · `T atan(T y, T x)` (two-argument form: full-circle angle of `(x, y)`) |
| `min max` | `T f(T, T)` |
| `pow` | `T pow(T, T)` |
| `clamp` | `T clamp(T, T, T)` · `T clamp(T, float, float)` |
| `saturate` | `T saturate(T)` |
| `mix` | `T mix(T, T, T)` · `T mix(T, T, float)` |
| `step` | `T step(T, T)` |
| `smoothstep` | `T smoothstep(T, T, T)` · `T smoothstep(float, float, T)` |
| `dot` | `float dot(T, T)` |
| `length` | `float length(T)` |
| `distance` | `float distance(T, T)` |
| `normalize` | `T normalize(T)` |
| `reflect` | `T reflect(T, T)` |
| `cross` | `float3 cross(float3, float3)` |
| `transpose` | `M transpose(M)` |
| `sample` | `float4 sample(texture2D, float2)` · `float4 sample(texture3D, float3)` **(1.1)** |
| `front_facing` | `bool front_facing()` — fragment block only; true for the side facing the viewer (two-sided lighting) |
| `frag_coord` **(1.1)** | `float4 frag_coord()` — fragment block only; window-space pixel position: `xy` = pixel centre (`+0.5`), `z` = depth 0..1, `w` = 1/w. The `y` origin is the first framebuffer row, which is the **top** on Vulkan and the **bottom** on OpenGL ES: use it for per-pixel noise and dithering, not for screen-space positions |

## 7. Hardware profiles (Rule 12)

The compiler validates the shader against the selected profile **before** code generation (ARCHITECTURE §31):

| Profile | Textures | Attributes | Varying vec4 slots | Property block |
| --- | --- | --- | --- | --- |
| Basic (OpenGL ES 3.0 class) | 8 | 8 | 8 | 16 KiB |
| Standard | 16 | 16 | 15 | 16 KiB |
| Advanced | 32 | 16 | 31 | 64 KiB |

## 8. Compiler pipeline and outputs

Preprocessor → lexer → parser (AST) → semantic analysis → **HIR** → optimisation → code generation.

- HIR (1.0 and 1.1) is the resolved, typed and constant-folded tree: every name is bound to a property, attribute, varying, local,
  constant, function or built-in, and every expression carries its type. (An SSA form is future work.)
- Optimisation: constant folding; functions not reachable from a stage are not emitted.
- Backends: **SPIR-V** (Vulkan 1.0; generated GLSL 450 compiled with glslang, an established toolchain per §10.4) and
  **GLSL ES 3.00** (OpenGL ES 3.0). Bindings: Vulkan set 0, binding 0 = property block, textures from binding 1;
  OpenGL ES uses uniform block binding 0 and texture units from 1, set by the RHI backend from reflection.
- Reflection: property names, types, offsets, sizes and defaults; block size; texture bindings; attribute locations.
- Diagnostics: `file:line:col: error|warning: message`.

## 9. Changes in 1.1

| Addition | Section | Backends |
| --- | --- | --- |
| `texture3D` property type; `sample(texture3D, float3)` | §2, §6 | GLSL `sampler3D` / `texture()`; one binding per texture like `texture2D`; counts against the profile texture limit |
| `out` function parameters | §3 | GLSL `out` parameters |
| `break;` / `continue;` inside `for` | §4 | GLSL `break` / `continue`; outside a loop it is a compile error |
| `asin acos atan(T) atan(T, T) degrees radians` | §6 | GLSL built-ins of the same name |
| `frag_coord()` (fragment only) | §6 | `gl_FragCoord` |

Not in 1.1 (future): compute stage, ternary operator, `while` loops, `inout`, texture-size queries, SSA HIR.
