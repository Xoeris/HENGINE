// edit_mesh.h - polygon mesh for Edit Mode (vertices + n-gon faces + loose edges) with Blender-style
// selection and modelling operators. Pure geometry: no OpenGL, no locking - the viewport owns the lock.
//
// Conventions: faces are vertex-index loops, counter-clockwise seen from outside (right-handed normal).
// Selection is stored per element (vertex / edge / face) and kept consistent by Flush(mode), which
// follows Blender's rules: in vertex mode edges and faces are selected when all their vertices are; in
// edge mode faces are selected when all their edges are and vertices follow edges; in face mode edges
// and vertices follow the selected faces.
#pragma once

// Export macro: HENGINEEditMesh.dll is built with HZEDIT_BUILD, the viewport links it with HZEDIT_SHARED; Linux / macOS
// compile edit_mesh.cpp straight into the viewport library (neither defined: nothing).
#if defined(_WIN32) && defined(HZEDIT_BUILD)
#  define HZEDIT_API __declspec(dllexport)
#elif defined(_WIN32) && defined(HZEDIT_SHARED)
#  define HZEDIT_API __declspec(dllimport)
#else
#  define HZEDIT_API
#endif
#include <cstdint>
#include <map>
#include <set>
#include <utility>
#include <vector>

namespace hzedit {

struct P3 { float x = 0, y = 0, z = 0; };
inline P3 operator+(P3 a, P3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
inline P3 operator-(P3 a, P3 b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
inline P3 operator*(P3 a, float s) { return {a.x * s, a.y * s, a.z * s}; }
HZEDIT_API float Dot(P3 a, P3 b);
HZEDIT_API P3 Cross(P3 a, P3 b);
HZEDIT_API float Length(P3 a);
HZEDIT_API P3 Normalize(P3 a);

enum SelectMode { SelVert = 0, SelEdge = 1, SelFace = 2 };
using Edge = std::pair<int, int>;  // always (min, max)
inline Edge MakeEdge(int a, int b) { return a < b ? Edge{a, b} : Edge{b, a}; }

struct HZEDIT_API PolyMesh {
    std::vector<P3> v;
    std::vector<std::vector<int>> f;
    std::vector<Edge> loose;          // edges not used by any face (from vertex extrude / fill of 2 verts)
    std::vector<char> vsel, fsel;     // per vertex / per face
    std::set<Edge> esel;

    // ── building / queries ──
    void Clear();
    void SetFromPolys(const std::vector<float>& verts, const std::vector<int>& faceSizes, const std::vector<int>& indices);
    // Triangles -> polygons, merging coplanar triangle pairs into quads (Blender's Tris to Quads)
    void SetFromTriangles(const std::vector<float>& verts, const std::vector<int>& tris, float maxAngleDeg = 2.0f);
    void GetPolys(std::vector<float>& verts, std::vector<int>& faceSizes, std::vector<int>& indices) const;
    // Ear-clipped triangulation of every face; triFace[t] = face that triangle t came from.
    void Triangulate(std::vector<int>& tris, std::vector<int>* triFace = nullptr) const;
    std::vector<Edge> Edges() const;                          // unique edges (face edges + loose)
    std::map<Edge, std::vector<int>> EdgeFaces() const;       // edge -> faces using it
    P3 FaceNormal(int fi) const;                              // Newell normal, unit
    P3 FaceCenter(int fi) const;
    bool Valid() const;                                       // indices in range, faces >= 3 distinct verts

    // ── selection ──
    void SelectAll(bool on);
    void InvertSelection(SelectMode mode);
    void Flush(SelectMode mode);
    int SelectedVertCount() const;
    std::vector<int> SelectedVerts() const;
    std::vector<int> SelectedFaces() const;
    P3 SelectionCenter() const;                               // median of selected vertices
    void SelectLinked(SelectMode mode);                       // grow selection to whole connected islands
    void SelectMore(SelectMode mode);
    void SelectLess(SelectMode mode);
    // Edge loop through quads, starting at edge (a, b); extend adds to the selection.
    void SelectEdgeLoop(int a, int b, SelectMode mode, bool extend);
    std::vector<Edge> EdgeRing(int a, int b) const;           // edges crossed by a loop cut through (a, b)

    // ── operators (act on the current selection; leave the new geometry selected, like Blender) ──
    // Extrude: faces -> region extrude, else edges -> edge extrude, else verts -> vertex extrude.
    // Returns the extruded region's average normal (for "move along normal"), or (0,0,0).
    P3 Extrude(SelectMode mode);
    void Inset(float thickness, float depth, bool individual);
    void Bevel(float width);                                  // selected edges, 1 segment
    void LoopCut(int a, int b, int cuts, float slide);        // cuts through the ring of edge (a, b)
    void Subdivide(int cuts);                                 // selected faces (and their edges)
    // Reverse of a quad Subdivide on the selected faces: each face centre and its ring of quads becomes one
    // face again, edge midpoints go. Needs an all-quad subdivided grid; returns false (mesh untouched) otherwise.
    bool Unsubdivide(int iterations);
    void MergeAtCenter();
    void MergeCollapse();                                     // each connected selected island -> its centre
    int  MergeByDistance(float dist);                         // welds selected verts closer than dist; returns removed count
    void DeleteVerts();
    void DeleteEdges();
    void DeleteFaces();
    void DeleteOnlyFaces();
    void DissolveVerts();
    void DissolveEdges();
    void DissolveFaces();
    bool Fill();                                              // new face (or edge) from the selection
    void FlipNormals();                                       // selected faces
    void RecalcNormalsOutside();                              // consistent winding, outward per island
    void TranslateSelected(P3 d);
    // knife / bridge
    int  SplitEdge(int a, int b, P3 pos);                    // new vertex on edge (a, b), inserted into every face using it
    bool SplitFace(int fi, int va, int vb);                   // cut face fi along its vertices va, vb (appends the second half)
    bool BridgeEdgeLoops();                                   // two selected loops -> a band of quads (faces: tunnel)

    // Removes vertices used by nothing and remaps everything (selection kept).
    void RemoveUnusedVerts(bool keepSelected = false);
};

// Ear clipping of one polygon given its 3D points; returns local index triples.
HZEDIT_API void TriangulatePolygon(const std::vector<P3>& pts, std::vector<int>& outLocalTris);

}  // namespace hzedit
