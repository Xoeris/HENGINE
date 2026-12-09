using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Alembic (.abc) import: the Ogawa container (Alembic 1.5+; the old HDF5 files are not read), with the Xform hierarchy
    // baked into the meshes and PolyMesh / SubD geometry (positions, face counts / indices, UVs) as the objects. Time samples
    // are read at the first sample (a static pose); Alembic carries no shading, so meshes get the default Aureon USR material.
    public static partial class SceneIO
    {
        static class Abc
        {
            sealed class Header
            {
                public string Name = "";
                public int Type;            // 0 compound, 1 scalar, 2 array
                public int Pod, Extent;
                public string Meta = "";
            }

            sealed class File_
            {
                public byte[] D = Array.Empty<byte>();
                public List<string> MetaTable = new();
                public ulong U64(long o) => BitConverter.ToUInt64(D, (int)o);
                public ulong[] Kids(ulong child)
                {
                    long o = (long)(child & 0x7FFFFFFFFFFFFFFF);
                    if (o == 0) return Array.Empty<ulong>();
                    int n = (int)U64(o);
                    var r = new ulong[n];
                    for (int i = 0; i < n; i++) r[i] = U64(o + 8 + i * 8);
                    return r;
                }
                public static bool IsData(ulong c) => (c >> 63) != 0;
                public ReadOnlySpan<byte> Data(ulong c)
                {
                    long o = (long)(c & 0x7FFFFFFFFFFFFFFF);
                    if (o == 0) return ReadOnlySpan<byte>.Empty;
                    long size = (long)U64(o);
                    return new ReadOnlySpan<byte>(D, (int)o + 8, (int)size);
                }
            }

            static int PodSize(int pod) => pod switch { 0 or 1 or 2 => 1, 3 or 4 or 9 => 2, 5 or 6 or 10 => 4, 7 or 8 or 11 => 8, _ => 0 };

            public static IOScene Read(string path)
            {
                var f = new File_ { D = System.IO.File.ReadAllBytes(path) };
                var d = f.D;
                if (d.Length >= 4 && d[0] == 0x89 && d[1] == 'H' && d[2] == 'D' && d[3] == 'F') throw new NotSupportedException("this is an HDF5-based Alembic file (pre 1.5); re-export it as Ogawa");
                if (d.Length < 16 || Encoding.ASCII.GetString(d, 0, 5) != "Ogawa") throw new InvalidDataException("not an Alembic (Ogawa) file");
                ulong root = f.U64(8);
                var rootKids = f.Kids(root);
                if (rootKids.Length < 3) throw new InvalidDataException("empty Alembic archive");
                // indexed metadata strings: [len][text] ...
                if (rootKids.Length > 5 && File_.IsData(rootKids[5]))
                {
                    var m = f.Data(rootKids[5]);
                    for (int i = 0; i < m.Length;) { int len = m[i++]; if (i + len > m.Length) break; f.MetaTable.Add(Encoding.UTF8.GetString(m.Slice(i, len))); i += len; }
                }
                var scene = new IOScene();
                var used = new HashSet<string>();
                int skipped = 0;
                // Alembic is Y-up in metres; the top object is the archive root
                Walk(f, rootKids[2], Matrix4x4.Identity, scene, used, ref skipped, 0);
                if (skipped > 0) scene.Warnings.Add($"{skipped} Alembic object(s) that are not polygon meshes (curves, points, cameras, lights) were skipped");
                if (scene.Objects.Count == 0) scene.Warnings.Add("the Alembic file has no polygon meshes");
                return scene;
            }

            static string MetaOf(File_ f, int idx, string inline) => idx == 0 ? "" : idx == 255 ? inline : idx - 1 < f.MetaTable.Count ? f.MetaTable[idx - 1] : "";

            // ── headers ──
            static List<(string name, string meta)> ObjectHeaders(File_ f, byte[] h)
            {
                var res = new List<(string, string)>();
                int p = 0;
                while (h.Length - p > 32)
                {
                    int n = BitConverter.ToInt32(h.AsSpan(p, 4)); p += 4;
                    if (n < 0 || p + n + 1 > h.Length) break;
                    string name = Encoding.UTF8.GetString(h.AsSpan(p, n)); p += n;
                    int mi = h[p++]; string inline = "";
                    if (mi == 255) { int ml = BitConverter.ToInt32(h.AsSpan(p, 4)); p += 4; inline = Encoding.UTF8.GetString(h.AsSpan(p, ml)); p += ml; }
                    res.Add((name, MetaOf(f, mi, inline)));
                }
                return res;
            }

            static List<Header> PropHeaders(File_ f, byte[] h)
            {
                var res = new List<Header>();
                int p = 0;
                while (p + 4 <= h.Length)
                {
                    uint info = BitConverter.ToUInt32(h.AsSpan(p, 4)); p += 4;
                    var hd = new Header { Type = (int)(info & 3) };
                    int w = ((info >> 2) & 3) switch { 0 => 1, 1 => 2, _ => 4 };
                    uint Rd() { uint v = w == 1 ? h[p] : w == 2 ? BitConverter.ToUInt16(h.AsSpan(p, 2)) : BitConverter.ToUInt32(h.AsSpan(p, 4)); p += w; return v; }
                    if (hd.Type != 0)
                    {
                        hd.Pod = (int)((info >> 4) & 0xF);
                        hd.Extent = (int)((info >> 12) & 0xFF);
                        Rd();                                       // next sample index
                        if ((info & 0x200) != 0) { Rd(); Rd(); }    // first / last changed index
                        if ((info & 0x100) != 0) Rd();              // time sampling index
                    }
                    uint nl = Rd();
                    hd.Name = Encoding.UTF8.GetString(h.AsSpan(p, (int)nl)); p += (int)nl;
                    int mi = (int)((info >> 20) & 0xFF); string inline = "";
                    if (mi == 255) { uint ml = Rd(); inline = Encoding.UTF8.GetString(h.AsSpan(p, (int)ml)); p += (int)ml; }
                    hd.Meta = MetaOf(f, mi, inline);
                    res.Add(hd);
                }
                return res;
            }

            // a compound property group -> its properties and where each one lives
            static List<(Header h, ulong child)> Compound(File_ f, ulong group)
            {
                var res = new List<(Header, ulong)>();
                var kids = f.Kids(group);
                if (kids.Length == 0 || !File_.IsData(kids[^1])) return res;
                var hs = PropHeaders(f, f.Data(kids[^1]).ToArray());
                for (int i = 0; i < hs.Count && i < kids.Length - 1; i++) res.Add((hs[i], kids[i]));
                return res;
            }

            // the first sample's bytes of a scalar / array property (without the 16 byte key)
            static byte[] Sample(File_ f, ulong propChild)
            {
                var k = f.Kids(propChild);
                if (k.Length == 0 || !File_.IsData(k[0])) return Array.Empty<byte>();
                var s = f.Data(k[0]);
                return s.Length > 16 ? s.Slice(16).ToArray() : Array.Empty<byte>();
            }

            static float[] Floats32(byte[] b, int pod)
            {
                if (pod == 10) { var r = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, r, 0, r.Length * 4); return r; }
                if (pod == 11) { var r = new float[b.Length / 8]; for (int i = 0; i < r.Length; i++) r[i] = (float)BitConverter.ToDouble(b, i * 8); return r; }
                return Array.Empty<float>();
            }

            static int[] Ints(byte[] b, int pod)
            {
                var r = new int[b.Length / 4];
                Buffer.BlockCopy(b, 0, r, 0, r.Length * 4);
                return r;
            }

            // ── the object tree ──
            static void Walk(File_ f, ulong objChild, Matrix4x4 parent, IOScene scene, HashSet<string> used, ref int skipped, int depth, string name = "", string meta = "")
            {
                if (depth > 64) return;
                var kids = f.Kids(objChild);
                if (kids.Length == 0) return;
                var world = parent;
                // properties
                var props = Compound(f, kids[0]);
                // an object's property group holds one root compound that lists the schema property (.xform / .geom)
                var rootProps = kids.Length > 0 ? Compound(f, kids[0]) : props;
                (Header h, ulong child)? schema = null;
                foreach (var pr in rootProps) if (pr.h.Name is ".xform" or ".geom") { schema = pr; break; }
                if (meta.Contains("AbcGeom_Xform") && schema is { } xs)
                {
                    var xp = Compound(f, xs.child);
                    byte[]? vals = null, ops = null;
                    foreach (var (h, c) in xp) { if (h.Name == ".vals") vals = Sample(f, c); else if (h.Name == ".ops") ops = Sample(f, c); }
                    if (vals != null) world = XformMatrix(ops, vals) * parent;
                }
                else if ((meta.Contains("AbcGeom_PolyMesh") || meta.Contains("AbcGeom_SubD")) && schema is { } gs)
                    Mesh(f, gs.child, world, name, scene, used);
                else if (meta.Contains("AbcGeom_") && !meta.Contains("AbcGeom_Xform")) skipped++;

                // children
                if (kids.Length >= 2 && File_.IsData(kids[^1]))
                {
                    var hdrs = ObjectHeaders(f, f.Data(kids[^1]).ToArray());
                    for (int i = 0; i < hdrs.Count && 1 + i < kids.Length - 1; i++)
                        Walk(f, kids[1 + i], world, scene, used, ref skipped, depth + 1, hdrs[i].name, hdrs[i].meta);
                }
            }

            // ops: one byte per operation (type in the high nibble); vals: the channels of all operations in order
            static Matrix4x4 XformMatrix(byte[]? ops, byte[] vals)
            {
                var v = new double[vals.Length / 8];
                for (int i = 0; i < v.Length; i++) v[i] = BitConverter.ToDouble(vals, i * 8);
                if (ops == null || ops.Length == 0 || (v.Length == 16 && ops.Length == 1))
                    return v.Length >= 16 ? new Matrix4x4((float)v[0], (float)v[1], (float)v[2], (float)v[3], (float)v[4], (float)v[5], (float)v[6], (float)v[7], (float)v[8], (float)v[9], (float)v[10], (float)v[11], (float)v[12], (float)v[13], (float)v[14], (float)v[15]) : Matrix4x4.Identity;
                var local = Matrix4x4.Identity; int p = 0;
                foreach (byte op in ops)
                {
                    int type = op >> 4;
                    Matrix4x4 n;
                    switch (type)
                    {
                        case 0 when p + 3 <= v.Length: n = Matrix4x4.CreateScale((float)v[p], (float)v[p + 1], (float)v[p + 2]); p += 3; break;
                        case 1 when p + 3 <= v.Length: n = Matrix4x4.CreateTranslation((float)v[p], (float)v[p + 1], (float)v[p + 2]); p += 3; break;
                        case 2 when p + 4 <= v.Length:
                        {
                            var ax = new Vector3((float)v[p], (float)v[p + 1], (float)v[p + 2]);
                            n = ax.LengthSquared() > 0 ? Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(ax), (float)(v[p + 3] * Math.PI / 180)) : Matrix4x4.Identity; p += 4; break;
                        }
                        case 3 when p + 16 <= v.Length:
                            n = new Matrix4x4((float)v[p], (float)v[p + 1], (float)v[p + 2], (float)v[p + 3], (float)v[p + 4], (float)v[p + 5], (float)v[p + 6], (float)v[p + 7], (float)v[p + 8], (float)v[p + 9], (float)v[p + 10], (float)v[p + 11], (float)v[p + 12], (float)v[p + 13], (float)v[p + 14], (float)v[p + 15]); p += 16; break;
                        case 4 when p + 1 <= v.Length: n = Matrix4x4.CreateRotationX((float)(v[p++] * Math.PI / 180)); break;
                        case 5 when p + 1 <= v.Length: n = Matrix4x4.CreateRotationY((float)(v[p++] * Math.PI / 180)); break;
                        case 6 when p + 1 <= v.Length: n = Matrix4x4.CreateRotationZ((float)(v[p++] * Math.PI / 180)); break;
                        default: continue;
                    }
                    local = n * local;
                }
                return local;
            }

            static void Mesh(File_ f, ulong geomGroup, Matrix4x4 world, string name, IOScene scene, HashSet<string> used)
            {
                float[] pos = Array.Empty<float>(); int[] counts = Array.Empty<int>(), idx = Array.Empty<int>();
                float[] uv = Array.Empty<float>(); int[] uvIdx = Array.Empty<int>(); bool uvFaceVarying = true;
                foreach (var (h, c) in Compound(f, geomGroup))
                {
                    switch (h.Name)
                    {
                        case "P": pos = Floats32(Sample(f, c), h.Pod); break;
                        case ".faceCounts": counts = Ints(Sample(f, c), h.Pod); break;
                        case ".faceIndices": idx = Ints(Sample(f, c), h.Pod); break;
                        case "uv":
                            uvFaceVarying = !h.Meta.Contains("geoScope=vtx");
                            if (h.Type == 0)
                            {
                                foreach (var (uh, uc) in Compound(f, c))
                                {
                                    if (uh.Name == ".vals") uv = Floats32(Sample(f, uc), uh.Pod);
                                    else if (uh.Name == ".indices") uvIdx = Ints(Sample(f, uc), uh.Pod);
                                }
                            }
                            else uv = Floats32(Sample(f, c), h.Pod);
                            break;
                    }
                }
                if (pos.Length < 3 || counts.Length == 0 || idx.Length == 0) return;
                var acc = new MeshAcc();
                for (int i = 0; i + 2 < pos.Length; i += 3) acc.P.Add(Vector3.Transform(new Vector3(pos[i], pos[i + 1], pos[i + 2]), world));
                bool flip = FlipsWinding(world) ^ true;   // Alembic stores clockwise faces
                int ci = 0;
                foreach (int n in counts)
                {
                    if (ci + n > idx.Length) break;
                    var fv = new int[n]; Vector2[]? fuv = uv.Length >= 2 ? new Vector2[n] : null;
                    for (int k = 0; k < n; k++)
                    {
                        fv[k] = idx[ci + k];
                        if (fuv != null)
                        {
                            int t = uvFaceVarying ? (uvIdx.Length > 0 ? uvIdx[ci + k] : ci + k) : (uvIdx.Length > 0 ? uvIdx[fv[k]] : fv[k]);
                            fuv[k] = t >= 0 && t * 2 + 1 < uv.Length ? new Vector2(uv[t * 2], uv[t * 2 + 1]) : Vector2.Zero;
                        }
                    }
                    acc.Face(fv, fuv, flip);
                    ci += n;
                }
                var o = acc.Build(name.Length > 0 ? name : "Mesh", used);
                if (o != null) scene.Objects.Add(o);
            }
        }
    }
}
