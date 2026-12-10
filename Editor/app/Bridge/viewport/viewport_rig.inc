// Rigging support - included at the end of hengine_viewport.cpp.
//
//  * Skinning: an entity can carry per-vertex bone influences (4 per vertex) against its current mesh.
//    SetEntityPose uploads one 4x4 matrix per bone (row-vector convention, like .NET's Matrix4x4:
//    p' = p * M) and the mesh is deformed on the CPU from the rest positions (linear blend skinning).
//    Only matrices cross the IPC link per frame, so animation playback stays cheap.
//  * Bones overlay: line segments (head -> tail, object space) drawn on top, active bone highlighted.
//  * Weight Paint: the sculpt mask channel doubles as the painted weight; weightViz draws it as a heatmap.

extern "C" {

__declspec(dllexport) int Aetheris_Viewport_SetEntitySkin(const char* id, const int* idx4, const float* w4, int vcount) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(id ? id : "");
    if (!e) return 0;
    if (!idx4 || !w4 || vcount <= 0 || (size_t)vcount * 3 != e->positions.size()) { e->skinIdx.clear(); e->skinW.clear(); e->skinOn = false; return 0; }
    e->skinIdx.assign(idx4, idx4 + (size_t)vcount * 4);
    e->skinW.assign(w4, w4 + (size_t)vcount * 4);
    e->skinRest = e->positions;
    e->skinOn = true;
    return 1;
}

__declspec(dllexport) void Aetheris_Viewport_ClearEntitySkin(const char* id) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(id ? id : "");
    if (!e || !e->skinOn) return;
    // back to the rest shape
    if (e->skinRest.size() == e->positions.size()) {
        std::vector<int> F = e->faces;
        std::vector<float> R = e->skinRest;
        e->SetMesh(R.data(), (int)R.size() / 3, F.data(), (int)F.size() / 3);
    }
    e->skinOn = false;
    e->skinIdx.clear(); e->skinW.clear(); e->skinRest.clear();
}

// mats: 16 floats per bone, row-major Matrix4x4 (p' = p * M), in the entity's local space.
__declspec(dllexport) int Aetheris_Viewport_SetEntityPose(const char* id, const float* mats, int bones) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(id ? id : "");
    if (!e || !e->skinOn || !mats || bones <= 0) return 0;
    size_t vc = e->skinRest.size() / 3;
    if (e->skinIdx.size() != vc * 4 || e->positions.size() != vc * 3) return 0;
    std::vector<float> P(vc * 3, 0.0f);
    for (size_t v = 0; v < vc; ++v) {
        float x = e->skinRest[v * 3], y = e->skinRest[v * 3 + 1], z = e->skinRest[v * 3 + 2];
        float ox = 0, oy = 0, oz = 0, wsum = 0;
        for (int k = 0; k < 4; ++k) {
            int b = e->skinIdx[v * 4 + k];
            float w = e->skinW[v * 4 + k];
            if (b < 0 || b >= bones || w <= 0) continue;
            const float* M = mats + (size_t)b * 16;
            ox += w * (x * M[0] + y * M[4] + z * M[8] + M[12]);
            oy += w * (x * M[1] + y * M[5] + z * M[9] + M[13]);
            oz += w * (x * M[2] + y * M[6] + z * M[10] + M[14]);
            wsum += w;
        }
        if (wsum < 1e-6f) { P[v * 3] = x; P[v * 3 + 1] = y; P[v * 3 + 2] = z; continue; }
        float inv = 1.0f / wsum;
        P[v * 3] = ox * inv; P[v * 3 + 1] = oy * inv; P[v * 3 + 2] = oz * inv;
    }
    std::vector<int> F = e->faces;
    std::vector<float> rest = e->skinRest;   // SetMesh must not reset the skin
    auto idx = e->skinIdx; auto w = e->skinW;
    e->SetMesh(P.data(), (int)vc, F.data(), (int)F.size() / 3);
    e->skinRest = rest; e->skinIdx = idx; e->skinW = w; e->skinOn = true;
    return 1;
}

// segs: 6 floats per bone (head xyz, tail xyz) in the entity's local space; active = highlighted bone.
__declspec(dllexport) void Aetheris_Viewport_SetEntityBones(const char* id, const float* segs, int count, int active) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(id ? id : "");
    if (!e) return;
    if (!segs || count <= 0) { e->boneSegs.clear(); return; }
    e->boneSegs.assign(segs, segs + (size_t)count * 6);
    e->activeBone = active;
}

// Weight Paint: per-vertex values into / out of the mask channel of the selected entity's mesh.
__declspec(dllexport) int Aetheris_Viewport_SetEntityMask(const char* id, const float* values, int count) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(id ? id : "");
    if (!e || !values || (size_t)count * 3 != e->positions.size()) return 0;
    e->mask.assign(values, values + count);
    return 1;
}

__declspec(dllexport) int Aetheris_Viewport_GetEntityMask(const char* id, float* out, int count) {
    std::lock_guard<std::mutex> lock(g_mutex);
    Entity* e = g_vp.Find(id ? id : "");
    if (!e) return -1;
    int vc = (int)e->positions.size() / 3;
    if (!out) return vc;
    if (count < vc) return -1;
    for (int i = 0; i < vc; ++i) out[i] = i < (int)e->mask.size() ? e->mask[i] : 0.0f;
    return vc;
}

__declspec(dllexport) void Aetheris_Viewport_SetWeightViz(int on) {
    std::lock_guard<std::mutex> lock(g_mutex);
    g_vp.weightViz = on != 0;
}

}  // extern "C"

// Bones overlay (all entities with bones), drawn on top like Blender's "In Front".
static void DrawBonesLocked(const M4& vpm) {
    bool any = false;
    for (auto& e : g_vp.entities) if (!e.boneSegs.empty()) { any = true; break; }
    if (!any) return;
    p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
    p_glUniform1i(g_gl.uLit, 0);
    p_glUniform1f(g_gl.uFade, 0);
    glDisable(GL_DEPTH_TEST);
    for (auto& e : g_vp.entities) {
        if (e.boneSegs.empty()) continue;
        M4 model = e.Model();
        int n = (int)e.boneSegs.size() / 6;
        std::vector<float> lines, act, joints;
        auto put = [](std::vector<float>& b, V3 p) { float d[6] = {p.x, p.y, p.z, 0, 0, 0}; b.insert(b.end(), d, d + 6); };
        for (int i = 0; i < n; ++i) {
            const float* s = &e.boneSegs[(size_t)i * 6];
            V3 h = XformPoint(model, v3(s[0], s[1], s[2])), t = XformPoint(model, v3(s[3], s[4], s[5]));
            // octahedral bone: a diamond around the first tenth of the bone, then to the tail
            V3 d = t - h;
            float L = len(d);
            if (L < 1e-6f) continue;
            V3 y = d * (1 / L);
            V3 x = norm(cross(std::fabs(y.y) < 0.95f ? v3(0, 1, 0) : v3(1, 0, 0), y)), z = cross(y, x);
            float r = L * 0.1f;
            V3 m = h + y * (L * 0.1f);
            V3 ring[4] = {m + x * r, m + z * r, m - x * r, m - z * r};
            auto& b = i == e.activeBone ? act : lines;
            for (int k = 0; k < 4; ++k) {
                put(b, h); put(b, ring[k]);
                put(b, ring[k]); put(b, t);
                put(b, ring[k]); put(b, ring[(k + 1) % 4]);
            }
            put(joints, h); put(joints, t);
        }
        const float col[4] = {0.55f, 0.62f, 0.72f, 0.95f}, acol[4] = {1.0f, 0.62f, 0.16f, 1.0f}, jcol[4] = {0.9f, 0.9f, 0.95f, 1.0f};
        glLineWidth(1.4f);
        DrawPrims(GL_LINES, lines, col);
        glLineWidth(2.2f);
        DrawPrims(GL_LINES, act, acol);
        glLineWidth(1.0f);
        glPointSize(5.0f);
        DrawPrims(GL_POINTS, joints, jcol);
        glPointSize(1.0f);
    }
    glEnable(GL_DEPTH_TEST);
}

// Weight Paint heatmap: the mask value per triangle (average), Blender's blue -> green -> yellow -> red.
static void DrawWeightHeatLocked(Entity& e, const M4& vpm) {
    int vc = (int)e.positions.size() / 3;
    std::vector<float> mask = e.mask;
    if ((int)mask.size() != vc) mask.assign(vc, 0.0f);
    M4 model = e.Model();
    const int NB = 10;
    std::vector<float> buckets[NB];
    for (size_t t = 0; t + 2 < e.faces.size(); t += 3) {
        float m = (mask[e.faces[t]] + mask[e.faces[t + 1]] + mask[e.faces[t + 2]]) / 3.0f;
        int b = std::clamp((int)(m * NB), 0, NB - 1);
        for (int k = 0; k < 3; ++k) {
            V3 p = XformPoint(model, e.Pos(e.faces[t + k]));
            float d[6] = {p.x, p.y, p.z, 0, 0, 0};
            buckets[b].insert(buckets[b].end(), d, d + 6);
        }
    }
    p_glUniformMatrix4fv(g_gl.uMVP, 1, GL_FALSE, vpm.m);
    p_glUniform1i(g_gl.uLit, 0);
    p_glUniform1f(g_gl.uFade, 0);
    glEnable(GL_BLEND);
    glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
    glDepthMask(GL_FALSE);
    glEnable(GL_POLYGON_OFFSET_FILL);
    glPolygonOffset(-1, -1);
    for (int b = 0; b < NB; ++b) {
        float w = (b + 0.5f) / NB;
        // Blender's weight colours: blue (0) -> cyan -> green (0.5) -> yellow -> red (1)
        static const float stops[5][3] = {{0, 0, 1}, {0, 1, 1}, {0, 1, 0}, {1, 1, 0}, {1, 0, 0}};
        float s = w * 4;
        int k0 = std::min(3, (int)s);
        float f = s - k0;
        float r = stops[k0][0] + (stops[k0 + 1][0] - stops[k0][0]) * f;
        float g = stops[k0][1] + (stops[k0 + 1][1] - stops[k0][1]) * f;
        float bl = stops[k0][2] + (stops[k0 + 1][2] - stops[k0][2]) * f;
        float col[4] = {r, g, bl, 0.78f};
        DrawPrims(GL_TRIANGLES, buckets[b], col);
    }
    glDisable(GL_POLYGON_OFFSET_FILL);
    glDepthMask(GL_TRUE);
}
