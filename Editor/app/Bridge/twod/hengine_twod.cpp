// HENGINETwoD.dll - raster paint engine for the editor's PAINT window.
//
// A canvas is a stack of layers (premultiplied RGBA8). Brush strokes are accumulated into a float
// coverage mask (max of each dab's coverage), so a stroke's opacity is a ceiling that overlapping dabs
// can't exceed - the same model as Photoshop/Krita "opacity". The mask is shown live by the compositor
// and baked into the active layer when the stroke ends. Every edit is undoable: pixel edits store the
// before/after of just the touched rectangle; layer-stack edits snapshot the (shared) layer list.
//
// All functions take the handle from TwoD_Create. Not thread-safe per handle (the UI thread owns it).
// Coordinates are canvas pixels, x right / y down; pixel (i, j) covers [i, i+1) x [j, j+1).
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#else
#include <cstring>
#define __declspec(x) __attribute__((visibility("default")))
#define _TRUNCATE ((size_t)-1)
static inline int strncpy_s(char* dst, size_t size, const char* src, size_t) {
    if (!dst || size == 0) return 22;
    size_t n = std::strlen(src);
    if (n >= size) n = size - 1;
    std::memcpy(dst, src, n);
    dst[n] = 0;
    return 0;
}
#endif

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <memory>
#include <string>
#include <vector>

namespace {

struct Rect {
    int x0 = 0, y0 = 0, x1 = 0, y1 = 0;  // half-open
    bool Empty() const { return x0 >= x1 || y0 >= y1; }
    void Add(const Rect& r) {
        if (r.Empty()) return;
        if (Empty()) { *this = r; return; }
        x0 = std::min(x0, r.x0); y0 = std::min(y0, r.y0); x1 = std::max(x1, r.x1); y1 = std::max(y1, r.y1);
    }
    Rect Clip(int w, int h) const { return {std::max(x0, 0), std::max(y0, 0), std::min(x1, w), std::min(y1, h)}; }
    size_t Area() const { return Empty() ? 0 : (size_t)(x1 - x0) * (y1 - y0); }
};

struct Layer {
    std::vector<uint8_t> px;  // premultiplied RGBA8, row-major
};

struct LayerState {  // one entry of the layer stack (props live here so stack snapshots capture them)
    std::shared_ptr<Layer> layer;
    std::string name;
    float opacity = 1;
    bool visible = true;
};

struct UndoEntry {
    enum Kind { Pixels, Stack } kind = Pixels;
    // Pixels
    std::shared_ptr<Layer> layer;
    Rect rect;
    std::vector<uint8_t> before, after;
    // Stack
    std::vector<LayerState> stackBefore, stackAfter;
    int activeBefore = 0, activeAfter = 0;
    size_t Bytes() const { return before.size() + after.size() + 64 * (stackBefore.size() + stackAfter.size()); }
};

struct Brush {
    float size = 24, hardness = 0.7f, opacity = 1, spacing = 0.12f;
    float r = 0, g = 0, b = 0;
    bool eraser = false;
};

struct Canvas {
    int w = 0, h = 0;
    std::vector<LayerState> layers;  // index 0 = bottom
    int active = 0;
    Brush brush;
    std::vector<float> mask;  // stroke coverage, w*h
    Rect strokeRect, dirty;
    bool stroking = false;
    float lastX = 0, lastY = 0, lastP = 1, toNextDab = 0;
    std::vector<UndoEntry> undo, redo;
    int nextLayerNo = 1;

    std::shared_ptr<Layer> NewLayer(bool white) {
        auto l = std::make_shared<Layer>();
        l->px.assign((size_t)w * h * 4, white ? 255 : 0);
        return l;
    }
    Rect Full() const { return {0, 0, w, h}; }

    void PushUndo(UndoEntry&& e) {
        redo.clear();
        undo.push_back(std::move(e));
        // cap history: 100 steps or ~768 MB
        size_t total = 0;
        for (auto& u : undo) total += u.Bytes();
        while (undo.size() > 100 || (total > (768u << 20) && undo.size() > 1)) {
            total -= undo.front().Bytes();
            undo.erase(undo.begin());
        }
    }

    static std::vector<uint8_t> CopyRect(const Layer& l, int w, Rect r) {
        std::vector<uint8_t> out(r.Area() * 4);
        size_t row = (size_t)(r.x1 - r.x0) * 4;
        for (int y = r.y0; y < r.y1; ++y)
            std::memcpy(out.data() + (size_t)(y - r.y0) * row, l.px.data() + ((size_t)y * w + r.x0) * 4, row);
        return out;
    }
    static void PasteRect(Layer& l, int w, Rect r, const std::vector<uint8_t>& src) {
        size_t row = (size_t)(r.x1 - r.x0) * 4;
        for (int y = r.y0; y < r.y1; ++y)
            std::memcpy(l.px.data() + ((size_t)y * w + r.x0) * 4, src.data() + (size_t)(y - r.y0) * row, row);
    }

    // ── stack edits ──
    template <class F> void EditStack(F&& f) {
        UndoEntry e;
        e.kind = UndoEntry::Stack;
        e.stackBefore = layers;
        e.activeBefore = active;
        f();
        active = std::clamp(active, 0, (int)layers.size() - 1);
        e.stackAfter = layers;
        e.activeAfter = active;
        PushUndo(std::move(e));
        dirty.Add(Full());
    }

    // ── brush ──
    float Coverage(float d, float r) const {
        if (d >= r + 0.5f) return 0;
        float aa = std::clamp(r - d + 0.5f, 0.0f, 1.0f);  // 1px anti-aliased edge even for hard brushes
        float hard = std::clamp(brush.hardness, 0.0f, 1.0f);
        float t = d / std::max(r, 1e-3f);
        float soft = 1;
        if (t > hard && hard < 0.999f) {  // a fully hard brush keeps just the 1px anti-aliased rim
            float u = std::clamp((t - hard) / std::max(1.0f - hard, 1e-3f), 0.0f, 1.0f);
            soft = 1 - u * u * (3 - 2 * u);
        }
        return std::min(aa, soft);
    }

    void Dab(float x, float y, float pressure) {
        float r = std::max(0.5f, brush.size * 0.5f * std::clamp(pressure, 0.05f, 1.0f));
        Rect b = Rect{(int)std::floor(x - r - 1), (int)std::floor(y - r - 1), (int)std::ceil(x + r + 1), (int)std::ceil(y + r + 1)}.Clip(w, h);
        if (b.Empty()) return;
        for (int j = b.y0; j < b.y1; ++j)
            for (int i = b.x0; i < b.x1; ++i) {
                float dx = i + 0.5f - x, dy = j + 0.5f - y;
                float c = Coverage(std::sqrt(dx * dx + dy * dy), r);
                float& m = mask[(size_t)j * w + i];
                if (c > m) m = c;
            }
        strokeRect.Add(b);
        dirty.Add(b);
    }

    // premultiplied result of applying the current stroke (coverage m) to one layer pixel
    void ApplyStroke(const uint8_t* src, float m, float out[4]) const {
        float a = m * std::clamp(brush.opacity, 0.0f, 1.0f);
        if (brush.eraser) {
            for (int k = 0; k < 4; ++k) out[k] = src[k] * (1 - a);
        } else {
            out[0] = brush.r * 255 * a + src[0] * (1 - a);
            out[1] = brush.g * 255 * a + src[1] * (1 - a);
            out[2] = brush.b * 255 * a + src[2] * (1 - a);
            out[3] = 255 * a + src[3] * (1 - a);
        }
    }

    void BakeStroke() {
        Rect r = strokeRect.Clip(w, h);
        if (r.Empty() || layers.empty()) return;
        Layer& l = *layers[active].layer;
        UndoEntry e;
        e.kind = UndoEntry::Pixels;
        e.layer = layers[active].layer;
        e.rect = r;
        e.before = CopyRect(l, w, r);
        for (int j = r.y0; j < r.y1; ++j)
            for (int i = r.x0; i < r.x1; ++i) {
                size_t idx = (size_t)j * w + i;
                float m = mask[idx];
                if (m <= 0) continue;
                float o[4];
                ApplyStroke(&l.px[idx * 4], m, o);
                for (int k = 0; k < 4; ++k) l.px[idx * 4 + k] = (uint8_t)std::clamp((int)std::lround(o[k]), 0, 255);
                mask[idx] = 0;
            }
        e.after = CopyRect(l, w, r);
        PushUndo(std::move(e));
        dirty.Add(r);
    }

    // ── compositing ──
    // out addresses pixel (ox, oy); rows are `stride` bytes apart
    void Composite(uint8_t* out, int stride, Rect r, bool checker, int ox = 0, int oy = 0) const {
        r = r.Clip(w, h);
        for (int j = r.y0; j < r.y1; ++j) {
            uint8_t* row = out + (size_t)(j - oy) * stride;
            for (int i = r.x0; i < r.x1; ++i) {
                float c[4];  // premultiplied RGBA accumulator
                if (checker) {
                    float v = (((i >> 3) + (j >> 3)) & 1) ? 204.0f : 255.0f;
                    c[0] = c[1] = c[2] = v; c[3] = 255;
                } else {
                    c[0] = c[1] = c[2] = c[3] = 0;
                }
                size_t idx = (size_t)j * w + i;
                for (int li = 0; li < (int)layers.size(); ++li) {
                    const LayerState& ls = layers[li];
                    if (!ls.visible || ls.opacity <= 0) continue;
                    const uint8_t* p = &ls.layer->px[idx * 4];
                    float s[4];
                    if (stroking && li == active && mask[idx] > 0) ApplyStroke(p, mask[idx], s);
                    else if (p[3] == 0) continue;  // transparent: nothing to add (premultiplied)
                    else if (p[3] == 255 && ls.opacity >= 1) { c[0] = p[0]; c[1] = p[1]; c[2] = p[2]; c[3] = 255; continue; }  // opaque: replaces
                    else for (int k = 0; k < 4; ++k) s[k] = p[k];
                    float op = ls.opacity;
                    float sa = s[3] * op / 255.0f;
                    for (int k = 0; k < 4; ++k) c[k] = s[k] * op + c[k] * (1 - sa);
                }
                // out: premultiplied BGRA8 (Avalonia Bgra8888 / Premul)
                uint8_t* o = row + (size_t)(i - ox) * 4;
                o[0] = (uint8_t)std::clamp((int)std::lround(c[2]), 0, 255);
                o[1] = (uint8_t)std::clamp((int)std::lround(c[1]), 0, 255);
                o[2] = (uint8_t)std::clamp((int)std::lround(c[0]), 0, 255);
                o[3] = (uint8_t)std::clamp((int)std::lround(c[3]), 0, 255);
            }
        }
    }
};

Canvas* C(void* h) { return static_cast<Canvas*>(h); }
bool ValidLayer(Canvas* c, int i) { return c && i >= 0 && i < (int)c->layers.size(); }

}  // namespace

extern "C" {

// New canvas: a white "Background" layer plus an empty "Layer 1" (active). Null if the size is invalid.
__declspec(dllexport) void* TwoD_Create(int width, int height) {
    if (width <= 0 || height <= 0 || (long long)width * height > 16384LL * 16384LL) return nullptr;
    auto* c = new Canvas;
    c->w = width;
    c->h = height;
    c->mask.assign((size_t)width * height, 0.0f);
    c->layers.push_back({c->NewLayer(true), "Background", 1, true});
    c->layers.push_back({c->NewLayer(false), "Layer 1", 1, true});
    c->nextLayerNo = 2;
    c->active = 1;
    c->dirty = c->Full();
    return c;
}

__declspec(dllexport) void TwoD_Destroy(void* h) { delete C(h); }

__declspec(dllexport) void TwoD_GetSize(void* h, int* w, int* hh) {
    if (!C(h)) return;
    if (w) *w = C(h)->w;
    if (hh) *hh = C(h)->h;
}

// ── brush ──
// size = diameter in px at full pressure; hardness 0 (soft) .. 1 (hard); opacity 0..1 (stroke ceiling);
// spacing = dab distance as a fraction of the diameter; rgb 0..1; eraser != 0 removes alpha instead.
__declspec(dllexport) void TwoD_SetBrush(void* h, float size, float hardness, float opacity, float spacing,
                                         float r, float g, float b, int eraser) {
    Canvas* c = C(h);
    if (!c) return;
    c->brush = {std::clamp(size, 1.0f, 2000.0f), std::clamp(hardness, 0.0f, 1.0f), std::clamp(opacity, 0.0f, 1.0f),
                std::clamp(spacing, 0.02f, 2.0f), std::clamp(r, 0.0f, 1.0f), std::clamp(g, 0.0f, 1.0f), std::clamp(b, 0.0f, 1.0f), eraser != 0};
}

__declspec(dllexport) void TwoD_BeginStroke(void* h, float x, float y, float pressure) {
    Canvas* c = C(h);
    if (!c || c->layers.empty()) return;
    if (c->stroking) c->BakeStroke();
    c->stroking = true;
    c->strokeRect = {};
    c->lastX = x; c->lastY = y; c->lastP = pressure;
    c->toNextDab = 0;
    c->Dab(x, y, pressure);
}

// Continues the stroke to (x, y): dabs are placed every spacing*diameter along the segment, with
// pressure interpolated, so stroke density doesn't depend on how often the mouse reports.
__declspec(dllexport) void TwoD_StrokeTo(void* h, float x, float y, float pressure) {
    Canvas* c = C(h);
    if (!c || !c->stroking) return;
    float dx = x - c->lastX, dy = y - c->lastY;
    float len = std::sqrt(dx * dx + dy * dy);
    float travelled = 0;
    while (true) {
        float p = c->lastP + (pressure - c->lastP) * (len > 0 ? travelled / len : 1);
        float step = std::max(0.5f, c->brush.spacing * c->brush.size * std::clamp(p, 0.05f, 1.0f));
        float need = step - c->toNextDab;
        if (travelled + need > len) { c->toNextDab += len - travelled; break; }
        travelled += need;
        c->toNextDab = 0;
        float t = len > 0 ? travelled / len : 1;
        c->Dab(c->lastX + dx * t, c->lastY + dy * t, c->lastP + (pressure - c->lastP) * t);
    }
    c->lastX = x; c->lastY = y; c->lastP = pressure;
}

__declspec(dllexport) void TwoD_EndStroke(void* h) {
    Canvas* c = C(h);
    if (!c || !c->stroking) return;
    c->BakeStroke();
    c->stroking = false;
}

// Contiguous fill of the active layer from (x, y): pixels whose premultiplied RGBA is within
// tolerance*255 of the seed on every channel get the brush colour laid over them at brush opacity.
// Returns the number of pixels filled.
__declspec(dllexport) int TwoD_FloodFill(void* h, int x, int y, float tolerance) {
    Canvas* c = C(h);
    if (!c || c->layers.empty() || x < 0 || y < 0 || x >= c->w || y >= c->h) return 0;
    Layer& l = *c->layers[c->active].layer;
    const int w = c->w, hh = c->h;
    uint8_t seed[4];
    std::memcpy(seed, &l.px[((size_t)y * w + x) * 4], 4);
    const int tol = (int)std::lround(std::clamp(tolerance, 0.0f, 1.0f) * 255);
    auto match = [&](size_t idx) {
        const uint8_t* p = &l.px[idx * 4];
        for (int k = 0; k < 4; ++k) if (std::abs((int)p[k] - (int)seed[k]) > tol) return false;
        return true;
    };
    std::vector<uint8_t> hit((size_t)w * hh, 0);
    std::vector<std::pair<int, int>> stack{{x, y}};
    Rect r;
    int count = 0;
    while (!stack.empty()) {  // scanline fill
        auto [sx, sy] = stack.back();
        stack.pop_back();
        size_t base = (size_t)sy * w;
        if (hit[base + sx] || !match(base + sx)) continue;
        int a = sx, b = sx;
        while (a > 0 && !hit[base + a - 1] && match(base + a - 1)) --a;
        while (b < w - 1 && !hit[base + b + 1] && match(base + b + 1)) ++b;
        for (int i = a; i <= b; ++i) {
            hit[base + i] = 1;
            ++count;
            for (int ny : {sy - 1, sy + 1})
                if (ny >= 0 && ny < hh && !hit[(size_t)ny * w + i] && match((size_t)ny * w + i)) stack.push_back({i, ny});
        }
        r.Add({a, sy, b + 1, sy + 1});
    }
    if (count == 0) return 0;
    UndoEntry e;
    e.kind = UndoEntry::Pixels;
    e.layer = c->layers[c->active].layer;
    e.rect = r;
    e.before = Canvas::CopyRect(l, w, r);
    for (int j = r.y0; j < r.y1; ++j)
        for (int i = r.x0; i < r.x1; ++i) {
            size_t idx = (size_t)j * w + i;
            if (!hit[idx]) continue;
            float o[4];
            c->ApplyStroke(&l.px[idx * 4], 1.0f, o);
            for (int k = 0; k < 4; ++k) l.px[idx * 4 + k] = (uint8_t)std::clamp((int)std::lround(o[k]), 0, 255);
        }
    e.after = Canvas::CopyRect(l, w, r);
    c->PushUndo(std::move(e));
    c->dirty.Add(r);
    return count;
}

// ── layers ──
__declspec(dllexport) int TwoD_GetLayerCount(void* h) { return C(h) ? (int)C(h)->layers.size() : 0; }
__declspec(dllexport) int TwoD_GetActiveLayer(void* h) { return C(h) ? C(h)->active : -1; }
__declspec(dllexport) void TwoD_SetActiveLayer(void* h, int i) { if (ValidLayer(C(h), i) && !C(h)->stroking) C(h)->active = i; }

__declspec(dllexport) int TwoD_GetLayerInfo(void* h, int i, char* name, int nameLen, float* opacity, int* visible) {
    Canvas* c = C(h);
    if (!ValidLayer(c, i)) return 0;
    const LayerState& l = c->layers[i];
    if (name && nameLen > 0) strncpy_s(name, (size_t)nameLen, l.name.c_str(), _TRUNCATE);
    if (opacity) *opacity = l.opacity;
    if (visible) *visible = l.visible ? 1 : 0;
    return 1;
}

// Adds an empty layer above the active one and makes it active. Returns its index.
__declspec(dllexport) int TwoD_AddLayer(void* h, const char* name) {
    Canvas* c = C(h);
    if (!c || c->stroking) return -1;
    c->EditStack([&] {
        std::string n = name && *name ? name : "Layer " + std::to_string(c->nextLayerNo);
        ++c->nextLayerNo;
        c->layers.insert(c->layers.begin() + c->active + 1, {c->NewLayer(false), n, 1, true});
        ++c->active;
    });
    return c->active;
}

// Deletes a layer (never the last one). Returns 1 on success.
__declspec(dllexport) int TwoD_DeleteLayer(void* h, int i) {
    Canvas* c = C(h);
    if (!ValidLayer(c, i) || c->layers.size() <= 1 || c->stroking) return 0;
    c->EditStack([&] {
        c->layers.erase(c->layers.begin() + i);
        if (c->active >= i && c->active > 0) --c->active;
    });
    return 1;
}

// Moves layer `from` to index `to` (0 = bottom); the active layer follows its content.
__declspec(dllexport) int TwoD_MoveLayer(void* h, int from, int to) {
    Canvas* c = C(h);
    if (!ValidLayer(c, from) || !ValidLayer(c, to) || from == to || c->stroking) return 0;
    c->EditStack([&] {
        auto activeLayer = c->layers[c->active].layer;
        LayerState moving = c->layers[from];
        c->layers.erase(c->layers.begin() + from);
        c->layers.insert(c->layers.begin() + to, moving);
        for (int k = 0; k < (int)c->layers.size(); ++k) if (c->layers[k].layer == activeLayer) c->active = k;
    });
    return 1;
}

// Sets opacity/visibility. recordUndo = 0 for live slider drags (then call once more with 1 on release).
__declspec(dllexport) int TwoD_SetLayerProps(void* h, int i, float opacity, int visible, int recordUndo) {
    Canvas* c = C(h);
    if (!ValidLayer(c, i)) return 0;
    auto apply = [&] { c->layers[i].opacity = std::clamp(opacity, 0.0f, 1.0f); c->layers[i].visible = visible != 0; };
    if (recordUndo) c->EditStack(apply);
    else { apply(); c->dirty.Add(c->Full()); }
    return 1;
}

// For live-drag + undo: records the stack as it was *before* the drag began (props given explicitly).
__declspec(dllexport) int TwoD_CommitLayerProps(void* h, int i, float oldOpacity, int oldVisible, float opacity, int visible) {
    Canvas* c = C(h);
    if (!ValidLayer(c, i)) return 0;
    c->layers[i].opacity = std::clamp(oldOpacity, 0.0f, 1.0f);
    c->layers[i].visible = oldVisible != 0;
    return TwoD_SetLayerProps(h, i, opacity, visible, 1);
}

__declspec(dllexport) int TwoD_RenameLayer(void* h, int i, const char* name) {
    Canvas* c = C(h);
    if (!ValidLayer(c, i) || !name || !*name) return 0;
    c->EditStack([&] { c->layers[i].name = name; });
    return 1;
}

// Clears a layer to transparent (the Background layer to white). Undoable.
__declspec(dllexport) int TwoD_ClearLayer(void* h, int i) {
    Canvas* c = C(h);
    if (!ValidLayer(c, i) || c->stroking) return 0;
    Layer& l = *c->layers[i].layer;
    UndoEntry e;
    e.kind = UndoEntry::Pixels;
    e.layer = c->layers[i].layer;
    e.rect = c->Full();
    e.before = l.px;
    std::fill(l.px.begin(), l.px.end(), (uint8_t)(i == 0 && c->layers[i].name == "Background" ? 255 : 0));
    e.after = l.px;
    c->PushUndo(std::move(e));
    c->dirty.Add(c->Full());
    return 1;
}

// ── undo ──
__declspec(dllexport) int TwoD_Undo(void* h) {
    Canvas* c = C(h);
    if (!c || c->undo.empty() || c->stroking) return 0;
    UndoEntry e = std::move(c->undo.back());
    c->undo.pop_back();
    if (e.kind == UndoEntry::Pixels) { Canvas::PasteRect(*e.layer, c->w, e.rect, e.before); c->dirty.Add(e.rect); }
    else { c->layers = e.stackBefore; c->active = e.activeBefore; c->dirty.Add(c->Full()); }
    c->redo.push_back(std::move(e));
    return 1;
}

__declspec(dllexport) int TwoD_Redo(void* h) {
    Canvas* c = C(h);
    if (!c || c->redo.empty() || c->stroking) return 0;
    UndoEntry e = std::move(c->redo.back());
    c->redo.pop_back();
    if (e.kind == UndoEntry::Pixels) { Canvas::PasteRect(*e.layer, c->w, e.rect, e.after); c->dirty.Add(e.rect); }
    else { c->layers = e.stackAfter; c->active = e.activeAfter; c->dirty.Add(c->Full()); }
    c->undo.push_back(std::move(e));
    return 1;
}

__declspec(dllexport) void TwoD_GetHistory(void* h, int* undoCount, int* redoCount) {
    Canvas* c = C(h);
    if (undoCount) *undoCount = c ? (int)c->undo.size() : 0;
    if (redoCount) *redoCount = c ? (int)c->redo.size() : 0;
}

// ── output ──
// Returns (and clears) the region changed since the last call; 0 if nothing changed.
__declspec(dllexport) int TwoD_TakeDirtyRect(void* h, int* rect4) {
    Canvas* c = C(h);
    if (!c) return 0;
    Rect r = c->dirty.Clip(c->w, c->h);
    c->dirty = {};
    if (r.Empty()) return 0;
    if (rect4) { rect4[0] = r.x0; rect4[1] = r.y0; rect4[2] = r.x1 - r.x0; rect4[3] = r.y1 - r.y0; }
    return 1;
}

// Composites the visible layers (including the live stroke) into a premultiplied BGRA8 image of the
// full canvas size (`stride` bytes per row), touching only the given rectangle. checker != 0 draws a
// transparency checkerboard underneath (for display); 0 leaves transparency (for export).
__declspec(dllexport) void TwoD_Composite(void* h, uint8_t* out, int stride, int x, int y, int w, int hh, int checker) {
    Canvas* c = C(h);
    if (!c || !out) return;
    c->Composite(out, stride, {x, y, x + w, y + hh}, checker != 0);
}

// Composited colour at a pixel as straight (non-premultiplied) RGBA 0..1 - the eyedropper.
__declspec(dllexport) int TwoD_SampleColor(void* h, int x, int y, float* rgba) {
    Canvas* c = C(h);
    if (!c || !rgba || x < 0 || y < 0 || x >= c->w || y >= c->h) return 0;
    uint8_t px[4];
    c->Composite(px, 4, {x, y, x + 1, y + 1}, false, x, y);
    float a = px[3] / 255.0f;
    rgba[3] = a;
    rgba[0] = a > 0 ? px[2] / 255.0f / a : 0;
    rgba[1] = a > 0 ? px[1] / 255.0f / a : 0;
    rgba[2] = a > 0 ? px[0] / 255.0f / a : 0;
    return 1;
}

// ── document load ──
// Empty canvas (no layers) to rebuild a saved document with TwoD_AppendLayer. Null if the size is invalid.
__declspec(dllexport) void* TwoD_CreateBlank(int width, int height) {
    auto* c = static_cast<Canvas*>(TwoD_Create(width, height));
    if (c) { c->layers.clear(); c->active = 0; }
    return c;
}

// Appends a layer on top from straight-alpha RGBA8 (width*height*4 bytes). Not recorded in the undo
// history - it's for loading. Returns the new layer's index, or -1.
__declspec(dllexport) int TwoD_AppendLayer(void* h, const char* name, const uint8_t* rgba, float opacity, int visible) {
    Canvas* c = C(h);
    if (!c || !rgba || c->stroking) return -1;
    auto l = c->NewLayer(false);
    for (size_t k = 0; k < l->px.size(); k += 4) {
        int a = rgba[k + 3];
        for (int ch = 0; ch < 3; ++ch) l->px[k + ch] = (uint8_t)((rgba[k + ch] * a + 127) / 255);  // to premultiplied
        l->px[k + 3] = (uint8_t)a;
    }
    c->layers.push_back({l, name && *name ? name : "Layer", std::clamp(opacity, 0.0f, 1.0f), visible != 0});
    c->active = (int)c->layers.size() - 1;
    c->nextLayerNo = std::max(c->nextLayerNo, (int)c->layers.size() + 1);
    c->undo.clear();
    c->redo.clear();
    c->dirty.Add(c->Full());
    return c->active;
}

// Raw premultiplied RGBA8 copy of one layer - lossless, for saving documents.
__declspec(dllexport) int TwoD_ReadLayerRaw(void* h, int i, uint8_t* rgba) {
    Canvas* c = C(h);
    if (!ValidLayer(c, i) || !rgba) return 0;
    std::memcpy(rgba, c->layers[i].layer->px.data(), c->layers[i].layer->px.size());
    return 1;
}

// Same as TwoD_AppendLayer but from premultiplied RGBA8 (what TwoD_ReadLayerRaw returns) - lossless.
__declspec(dllexport) int TwoD_AppendLayerRaw(void* h, const char* name, const uint8_t* rgba, float opacity, int visible) {
    Canvas* c = C(h);
    if (!c || !rgba || c->stroking) return -1;
    auto l = c->NewLayer(false);
    std::memcpy(l->px.data(), rgba, l->px.size());
    c->layers.push_back({l, name && *name ? name : "Layer", std::clamp(opacity, 0.0f, 1.0f), visible != 0});
    c->active = (int)c->layers.size() - 1;
    c->nextLayerNo = std::max(c->nextLayerNo, (int)c->layers.size() + 1);
    c->undo.clear();
    c->redo.clear();
    c->dirty.Add(c->Full());
    return c->active;
}

// Straight-alpha RGBA8 copy of one layer (tests / export of a single layer). Returns 1 on success.
__declspec(dllexport) int TwoD_ReadLayer(void* h, int i, uint8_t* rgba) {
    Canvas* c = C(h);
    if (!ValidLayer(c, i) || !rgba) return 0;
    const auto& px = c->layers[i].layer->px;
    for (size_t k = 0; k < px.size(); k += 4) {
        int a = px[k + 3];
        for (int ch = 0; ch < 3; ++ch) rgba[k + ch] = a ? (uint8_t)std::min(255, (px[k + ch] * 255 + a / 2) / a) : 0;
        rgba[k + 3] = (uint8_t)a;
    }
    return 1;
}

}  // extern "C"
