using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // CAD import: STEP (ISO 10303-21, .step / .stp) - AP203 / AP214 / AP242. Boundary-representation solids are tessellated
    // (planes, cylinders, cones, spheres, tori, B-spline / NURBS surfaces, surfaces of revolution and extrusion, with holes),
    // faceted breps and AP242 tessellated geometry are used as they are, and assembly placements (mapped items and
    // representation relationships) are applied. Part names and colours (STYLED_ITEM) come across.
    // Not read: IGES (export STEP or a mesh from the CAD program), product structure beyond placements, PMI, and trimmed
    // surfaces of types not listed above (they are reported and skipped).
    public static partial class SceneIO
    {
        static class Step
        {
            // ── small double precision vector ──
            readonly record struct D3(double X, double Y, double Z)
            {
                public static D3 operator +(D3 a, D3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
                public static D3 operator -(D3 a, D3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
                public static D3 operator *(D3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
                public double Dot(D3 b) => X * b.X + Y * b.Y + Z * b.Z;
                public D3 Cross(D3 b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
                public double Len => Math.Sqrt(X * X + Y * Y + Z * Z);
                public D3 Norm() { double l = Len; return l > 1e-300 ? new D3(X / l, Y / l, Z / l) : this; }
                public Vector3 V => new((float)X, (float)Y, (float)Z);
            }
            readonly record struct P2(double X, double Y);

            sealed class Frame
            {
                public D3 O = new(0, 0, 0), X = new(1, 0, 0), Y = new(0, 1, 0), Z = new(0, 0, 1);
                public D3 Local(D3 p) { var d = p - O; return new D3(d.Dot(X), d.Dot(Y), d.Dot(Z)); }
                public D3 World(double x, double y, double z) => O + X * x + Y * y + Z * z;
                // row-vector matrix mapping this frame's local coordinates to its parent (the frame's placement)
                public Matrix4x4 Matrix => new((float)X.X, (float)X.Y, (float)X.Z, 0, (float)Y.X, (float)Y.Y, (float)Y.Z, 0, (float)Z.X, (float)Z.Y, (float)Z.Z, 0, (float)O.X, (float)O.Y, (float)O.Z, 1);
            }

            // ── part 21 data model ──
            readonly record struct Ref(int Id);
            sealed class Typed { public string Name = ""; public List<object?> Args = new(); }
            sealed class Part { public string Type = ""; public List<object?> A = new(); }
            sealed class Ent { public int Id; public List<Part> Parts = new(); public string Type => Parts[0].Type; public List<object?> A => Parts[0].A; }

            sealed class Reader
            {
                public readonly Dictionary<int, Ent> Ents = new();
                public readonly IOScene Scene;
                public Reader(IOScene s) { Scene = s; }

                public Ent? E(object? r) => r is Ref rf && Ents.TryGetValue(rf.Id, out var e) ? e : null;
                public static Part? P(Ent e, string type) { foreach (var p in e.Parts) if (p.Type == type) return p; return null; }
                public static bool Is(Ent e, string type) => P(e, type) != null;
                public static double Num(object? o) => o is double d ? d : o is Typed t && t.Args.Count > 0 ? Num(t.Args[0]) : 0;
                public static List<object?> L(object? o) => o as List<object?> ?? new List<object?>();
                public static string S(object? o) => o as string ?? "";

                public void Load(string path)
                {
                    string text = File.ReadAllText(path, Encoding.Latin1);
                    int data = text.IndexOf("DATA;", StringComparison.Ordinal);
                    if (data < 0) throw new InvalidDataException("not a STEP file (no DATA section)");
                    int p = data + 5;
                    var sb = new StringBuilder();
                    int n = text.Length;
                    while (p < n)
                    {
                        // statements, skipping comments and string contents
                        sb.Clear();
                        while (p < n)
                        {
                            char c = text[p];
                            if (c == '/' && p + 1 < n && text[p + 1] == '*') { int e = text.IndexOf("*/", p + 2, StringComparison.Ordinal); p = e < 0 ? n : e + 2; continue; }
                            if (c == '\'') { sb.Append(c); p++; while (p < n) { sb.Append(text[p]); if (text[p] == '\'') { if (p + 1 < n && text[p + 1] == '\'') { p++; sb.Append('\''); } else { p++; break; } } p++; } continue; }
                            if (c == ';') { p++; break; }
                            if (!char.IsWhiteSpace(c)) sb.Append(c);
                            p++;
                        }
                        if (sb.Length == 0) continue;
                        string st = sb.ToString();
                        if (st.StartsWith("ENDSEC")) break;
                        if (st[0] != '#') continue;
                        int eq = st.IndexOf('=');
                        if (eq < 0 || !int.TryParse(st.AsSpan(1, eq - 1), out int id)) continue;
                        int q = eq + 1;
                        var ent = new Ent { Id = id };
                        try
                        {
                            if (st[q] == '(')
                            {
                                // complex entity: (NAME(args)NAME(args))
                                q++;
                                while (q < st.Length && st[q] != ')')
                                {
                                    var t = Value(st, ref q) as Typed;
                                    if (t != null) ent.Parts.Add(new Part { Type = t.Name, A = t.Args });
                                }
                            }
                            else if (Value(st, ref q) is Typed t) ent.Parts.Add(new Part { Type = t.Name, A = t.Args });
                        }
                        catch { continue; }
                        if (ent.Parts.Count > 0) Ents[id] = ent;
                    }
                }

                static object? Value(string s, ref int p)
                {
                    char c = s[p];
                    switch (c)
                    {
                        case '#': { int st = ++p; while (p < s.Length && char.IsDigit(s[p])) p++; return new Ref(int.Parse(s.AsSpan(st, p - st))); }
                        case '\'':
                        {
                            var sb = new StringBuilder(); p++;
                            while (p < s.Length) { if (s[p] == '\'') { if (p + 1 < s.Length && s[p + 1] == '\'') { sb.Append('\''); p += 2; continue; } p++; break; } sb.Append(s[p++]); }
                            return sb.ToString();
                        }
                        case '.': { int st = p++; while (p < s.Length && s[p] != '.') p++; p++; return s.Substring(st, p - st); }
                        case '$': p++; return null;
                        case '*': p++; return "*";
                        case '(':
                        {
                            p++;
                            var l = new List<object?>();
                            while (p < s.Length && s[p] != ')') { if (s[p] == ',') { p++; continue; } l.Add(Value(s, ref p)); }
                            p++;
                            return l;
                        }
                        default:
                            if (char.IsLetter(c) || c == '_')
                            {
                                int st = p; while (p < s.Length && s[p] != '(' && s[p] != ',' && s[p] != ')') p++;
                                string name = s.Substring(st, p - st).ToUpperInvariant();
                                var t = new Typed { Name = name };
                                if (p < s.Length && s[p] == '(') t.Args = (List<object?>)Value(s, ref p)!;
                                return t;
                            }
                            else
                            {
                                int st = p; while (p < s.Length && s[p] != ',' && s[p] != ')') p++;
                                return double.TryParse(s.AsSpan(st, p - st), NumberStyles.Float, CI, out double d) ? d : 0.0;
                            }
                    }
                }

                // ── geometry accessors ──
                public D3 Point(object? r)
                {
                    var e = E(r); if (e == null) return default;
                    var a = L(e.A.Count > 1 ? e.A[1] : null);
                    return a.Count >= 3 ? new D3(Num(a[0]), Num(a[1]), Num(a[2])) : default;
                }
                public D3 Dir(object? r)
                {
                    var e = E(r); if (e == null) return default;
                    var a = L(e.A.Count > 1 ? e.A[1] : null);
                    return a.Count >= 3 ? new D3(Num(a[0]), Num(a[1]), Num(a[2])) : default;
                }
                public Frame Axis(object? r)
                {
                    var f = new Frame(); var e = E(r);
                    if (e == null) return f;
                    // AXIS2_PLACEMENT_3D(name, location, axis, ref_direction)   AXIS1_PLACEMENT(name, location, axis)
                    f.O = Point(e.A.Count > 1 ? e.A[1] : null);
                    var z = e.A.Count > 2 && E(e.A[2]) != null ? Dir(e.A[2]).Norm() : new D3(0, 0, 1);
                    D3 x;
                    if (e.A.Count > 3 && E(e.A[3]) != null) x = Dir(e.A[3]).Norm();
                    else x = Math.Abs(z.X) < 0.9 ? new D3(1, 0, 0) : new D3(0, 1, 0);
                    x = (x - z * x.Dot(z)).Norm();
                    f.Z = z; f.X = x; f.Y = z.Cross(x).Norm();
                    return f;
                }
            }

            // ════════════ curves ════════════
            abstract class Curve
            {
                public abstract D3 Eval(double t);
                public virtual (double a, double b) Domain => (0, 1);
                public virtual bool Periodic => false;
                public virtual double Period => 0;
                // the parameter of the point nearest to p
                public virtual double Closest(D3 p)
                {
                    var (a, b) = Domain; double best = a, bd = double.MaxValue;
                    const int n = 256;
                    for (int i = 0; i <= n; i++) { double t = a + (b - a) * i / n; double d = (Eval(t) - p).Len; if (d < bd) { bd = d; best = t; } }
                    double step = (b - a) / n;
                    for (int it = 0; it < 24; it++)
                    {
                        step *= 0.5;
                        foreach (double t in new[] { best - step, best + step }) { if (t < a || t > b) continue; double d = (Eval(t) - p).Len; if (d < bd) { bd = d; best = t; } }
                    }
                    return best;
                }
            }

            sealed class LineCurve : Curve
            {
                public D3 O, Dv;
                public override D3 Eval(double t) => O + Dv * t;
                public override (double, double) Domain => (-1e6, 1e6);
                public override double Closest(D3 p) => Dv.Len > 0 ? (p - O).Dot(Dv) / Dv.Dot(Dv) : 0;
            }

            sealed class EllipseCurve : Curve
            {
                public Frame F = new(); public double A, B;
                public override D3 Eval(double t) => F.World(A * Math.Cos(t), B * Math.Sin(t), 0);
                public override (double, double) Domain => (0, 2 * Math.PI);
                public override bool Periodic => true;
                public override double Period => 2 * Math.PI;
                public override double Closest(D3 p) { var l = F.Local(p); return Math.Atan2(l.Y / B, l.X / A); }
            }

            sealed class PolyCurve : Curve
            {
                public List<D3> Pts = new();
                public override D3 Eval(double t)
                {
                    double x = Math.Clamp(t, 0, Pts.Count - 1); int i = Math.Min((int)x, Pts.Count - 2); double f = x - i;
                    return Pts[i] * (1 - f) + Pts[i + 1] * f;
                }
                public override (double, double) Domain => (0, Math.Max(1, Pts.Count - 1));
            }

            sealed class BSplineCurve : Curve
            {
                public int Deg; public D3[] Cp = Array.Empty<D3>(); public double[]? W; public double[] Knots = Array.Empty<double>();
                public bool Closed;
                public override (double, double) Domain => (Knots[Deg], Knots[Knots.Length - 1 - Deg]);
                public override bool Periodic => false;
                public override D3 Eval(double t)
                {
                    var (a, b) = Domain; t = Math.Clamp(t, a, b);
                    return BSpline.Eval1(Deg, Knots, Cp, W, t);
                }
            }

            static class BSpline
            {
                public static int Span(int n, int p, double[] U, double u)
                {
                    if (u >= U[n + 1]) return n;
                    if (u <= U[p]) return p;
                    int lo = p, hi = n + 1, mid = (lo + hi) / 2;
                    while (u < U[mid] || u >= U[mid + 1]) { if (u < U[mid]) hi = mid; else lo = mid; mid = (lo + hi) / 2; }
                    return mid;
                }
                public static double[] Basis(int span, double u, int p, double[] U)
                {
                    var N = new double[p + 1]; var left = new double[p + 1]; var right = new double[p + 1];
                    N[0] = 1;
                    for (int j = 1; j <= p; j++)
                    {
                        left[j] = u - U[span + 1 - j]; right[j] = U[span + j] - u;
                        double saved = 0;
                        for (int r = 0; r < j; r++)
                        {
                            double den = right[r + 1] + left[j - r]; double tmp = den != 0 ? N[r] / den : 0;
                            N[r] = saved + right[r + 1] * tmp; saved = left[j - r] * tmp;
                        }
                        N[j] = saved;
                    }
                    return N;
                }
                public static D3 Eval1(int p, double[] U, D3[] cp, double[]? w, double u)
                {
                    int n = cp.Length - 1; int span = Span(n, p, U, u); var N = Basis(span, u, p, U);
                    double x = 0, y = 0, z = 0, ww = 0;
                    for (int i = 0; i <= p; i++)
                    {
                        int k = span - p + i; double b = N[i] * (w != null ? w[k] : 1);
                        x += b * cp[k].X; y += b * cp[k].Y; z += b * cp[k].Z; ww += b;
                    }
                    return ww != 0 ? new D3(x / ww, y / ww, z / ww) : default;
                }
            }

            static double[] ExpandKnots(List<object?> mult, List<object?> knots)
            {
                var r = new List<double>();
                for (int i = 0; i < knots.Count && i < mult.Count; i++) for (int m = 0; m < (int)Reader.Num(mult[i]); m++) r.Add(Reader.Num(knots[i]));
                return r.ToArray();
            }

            // ════════════ surfaces ════════════
            abstract class Surf
            {
                public abstract D3 Eval(double u, double v);
                public bool UPer, VPer; public double UPeriod = 2 * Math.PI, VPeriod = 2 * Math.PI;
                public virtual P2 Inverse(D3 p, P2 hint)
                {
                    // nearest point on a sampled grid, then a few coordinate descent steps
                    var (u0, u1, v0, v1) = Domain;
                    double bu = u0, bv = v0, bd = double.MaxValue; const int n = 24;
                    for (int i = 0; i <= n; i++) for (int j = 0; j <= n; j++)
                    {
                        double u = u0 + (u1 - u0) * i / n, v = v0 + (v1 - v0) * j / n; double d = (Eval(u, v) - p).Len;
                        if (d < bd) { bd = d; bu = u; bv = v; }
                    }
                    double su = (u1 - u0) / n, sv = (v1 - v0) / n;
                    for (int it = 0; it < 40; it++)
                    {
                        bool moved = false;
                        foreach (var (du, dv) in new[] { (su, 0.0), (-su, 0.0), (0.0, sv), (0.0, -sv), (su, sv), (-su, -sv), (su, -sv), (-su, sv) })
                        {
                            double u = Math.Clamp(bu + du, u0, u1), v = Math.Clamp(bv + dv, v0, v1); double d = (Eval(u, v) - p).Len;
                            if (d < bd - 1e-12) { bd = d; bu = u; bv = v; moved = true; }
                        }
                        if (!moved) { su *= 0.5; sv *= 0.5; }
                    }
                    return new P2(bu, bv);
                }
                public virtual (double, double, double, double) Domain => (0, 1, 0, 1);
                public D3 Normal(double u, double v)
                {
                    var (u0, u1, v0, v1) = Domain;
                    double hu = Math.Max(1e-5, (u1 - u0) * 1e-4), hv = Math.Max(1e-5, (v1 - v0) * 1e-4);
                    var du = Eval(u + hu, v) - Eval(u - hu, v); var dv = Eval(u, v + hv) - Eval(u, v - hv);
                    return du.Cross(dv).Norm();
                }
            }

            sealed class PlaneS : Surf
            {
                public Frame F = new();
                public override D3 Eval(double u, double v) => F.World(u, v, 0);
                public override P2 Inverse(D3 p, P2 h) { var l = F.Local(p); return new P2(l.X, l.Y); }
                public override (double, double, double, double) Domain => (-1e6, 1e6, -1e6, 1e6);
            }

            sealed class CylS : Surf
            {
                public Frame F = new(); public double R;
                public CylS() { UPer = true; }
                public override D3 Eval(double u, double v) => F.World(R * Math.Cos(u), R * Math.Sin(u), v);
                public override P2 Inverse(D3 p, P2 h) { var l = F.Local(p); return new P2(Math.Atan2(l.Y, l.X), l.Z); }
                public override (double, double, double, double) Domain => (0, 2 * Math.PI, -1e4, 1e4);
            }

            sealed class ConeS : Surf
            {
                public Frame F = new(); public double R, Ang;
                public ConeS() { UPer = true; }
                public override D3 Eval(double u, double v) { double r = R + v * Math.Tan(Ang); return F.World(r * Math.Cos(u), r * Math.Sin(u), v); }
                public override P2 Inverse(D3 p, P2 h) { var l = F.Local(p); return new P2(Math.Atan2(l.Y, l.X), l.Z); }
                public override (double, double, double, double) Domain => (0, 2 * Math.PI, -1e4, 1e4);
            }

            sealed class SphS : Surf
            {
                public Frame F = new(); public double R;
                public SphS() { UPer = true; }
                public override D3 Eval(double u, double v) => F.World(R * Math.Cos(v) * Math.Cos(u), R * Math.Cos(v) * Math.Sin(u), R * Math.Sin(v));
                public override P2 Inverse(D3 p, P2 h) { var l = F.Local(p); double r = l.Len; return new P2(Math.Atan2(l.Y, l.X), r > 0 ? Math.Asin(Math.Clamp(l.Z / r, -1, 1)) : 0); }
                public override (double, double, double, double) Domain => (0, 2 * Math.PI, -Math.PI / 2, Math.PI / 2);
            }

            sealed class TorS : Surf
            {
                public Frame F = new(); public double R, r;
                public TorS() { UPer = true; VPer = true; }
                public override D3 Eval(double u, double v) { double k = R + r * Math.Cos(v); return F.World(k * Math.Cos(u), k * Math.Sin(u), r * Math.Sin(v)); }
                public override P2 Inverse(D3 p, P2 h) { var l = F.Local(p); double rho = Math.Sqrt(l.X * l.X + l.Y * l.Y) - R; return new P2(Math.Atan2(l.Y, l.X), Math.Atan2(l.Z, rho)); }
                public override (double, double, double, double) Domain => (0, 2 * Math.PI, 0, 2 * Math.PI);
            }

            sealed class BSplS : Surf
            {
                public int DU, DV; public D3[,] Cp = new D3[0, 0]; public double[,]? W; public double[] KU = Array.Empty<double>(), KV = Array.Empty<double>();
                public override (double, double, double, double) Domain => (KU[DU], KU[KU.Length - 1 - DU], KV[DV], KV[KV.Length - 1 - DV]);
                public override D3 Eval(double u, double v)
                {
                    var (u0, u1, v0, v1) = Domain; u = Math.Clamp(u, u0, u1); v = Math.Clamp(v, v0, v1);
                    int nu = Cp.GetLength(0) - 1, nv = Cp.GetLength(1) - 1;
                    int su = BSpline.Span(nu, DU, KU, u), sv = BSpline.Span(nv, DV, KV, v);
                    var Nu = BSpline.Basis(su, u, DU, KU); var Nv = BSpline.Basis(sv, v, DV, KV);
                    double x = 0, y = 0, z = 0, ww = 0;
                    for (int i = 0; i <= DU; i++) for (int j = 0; j <= DV; j++)
                    {
                        int a = su - DU + i, b = sv - DV + j; double w = Nu[i] * Nv[j] * (W != null ? W[a, b] : 1);
                        x += w * Cp[a, b].X; y += w * Cp[a, b].Y; z += w * Cp[a, b].Z; ww += w;
                    }
                    return ww != 0 ? new D3(x / ww, y / ww, z / ww) : default;
                }
            }

            sealed class SweepS : Surf   // surface of revolution / linear extrusion
            {
                public Curve C = null!; public Frame? Axis; public D3 Ext; public bool Revolve;
                public override (double, double, double, double) Domain
                {
                    get { var (a, b) = C.Domain; return Revolve ? (0, 2 * Math.PI, a, b) : (a, b, -1e4, 1e4); }
                }
                public override D3 Eval(double u, double v)
                {
                    if (!Revolve) return C.Eval(u) + Ext * v;
                    var p = C.Eval(v); var l = Axis!.Local(p); double r = Math.Sqrt(l.X * l.X + l.Y * l.Y);
                    double a0 = Math.Atan2(l.Y, l.X);
                    return Axis.World(r * Math.Cos(a0 + u), r * Math.Sin(a0 + u), l.Z);
                }
                public SweepS() { }
            }

            // ════════════ the importer ════════════
            sealed class Importer
            {
                readonly Reader r; readonly IOScene scene;
                double unit = 0.001;
                readonly Dictionary<int, float[]> colorOf = new();
                int skippedFaces, failedFaces;
                readonly HashSet<string> notes = new();
                readonly Dictionary<int, Curve?> curveCache = new();
                readonly Dictionary<int, Surf?> surfCache = new();

                public Importer(Reader rd, IOScene s) { r = rd; scene = s; }

                public void Run()
                {
                    FindUnit();
                    FindColors();
                    // representations and what they contain
                    var reps = new Dictionary<int, List<int>>();         // rep -> geometry item ids (solids / shells / tessellated)
                    var repItems = new Dictionary<int, List<object?>>();
                    foreach (var e in r.Ents.Values)
                    {
                        if (!e.Parts.Any(p => p.Type.EndsWith("REPRESENTATION") && p.A.Count >= 2 && p.A[1] is List<object?>)) continue;
                        var part = e.Parts.First(p => p.Type.EndsWith("REPRESENTATION") && p.A.Count >= 2 && p.A[1] is List<object?>);
                        if (part.Type is "REPRESENTATION_MAP") continue;
                        repItems[e.Id] = (List<object?>)part.A[1]!;
                    }
                    foreach (var (id, items) in repItems)
                    {
                        var geo = new List<int>();
                        foreach (var it in items)
                        {
                            var ie = r.E(it); if (ie == null) continue;
                            if (IsGeometryItem(ie)) geo.Add(ie.Id);
                        }
                        if (geo.Count > 0) reps[id] = geo;
                    }
                    // placements: child rep -> (parent rep, child-to-parent transform)
                    var edges = new List<(int child, int parent, Matrix4x4 t)>();
                    foreach (var e in r.Ents.Values)
                    {
                        var rel = Reader.P(e, "REPRESENTATION_RELATIONSHIP_WITH_TRANSFORMATION");
                        var rr = Reader.P(e, "REPRESENTATION_RELATIONSHIP");
                        if (rel == null || rr == null || rr.A.Count < 4) continue;
                        var idt = rel.A.Count > 0 ? r.E(rel.A[0]) : null;
                        if (idt == null || idt.A.Count < 4) continue;
                        if (r.E(rr.A[2]) is not { } ra || r.E(rr.A[3]) is not { } rb) continue;
                        if (Reader.P(idt, "ITEM_DEFINED_TRANSFORMATION") == null) continue;
                        var f1 = r.Axis(idt.A[2]); var f2 = r.Axis(idt.A[3]);
                        if (!Matrix4x4.Invert(f1.Matrix, out var inv1)) continue;
                        var t = inv1 * f2.Matrix;   // child coordinates relative to item 1 -> the same relative position in item 2
                        bool aHas = reps.ContainsKey(ra.Id), bHas = reps.ContainsKey(rb.Id);
                        // the part is the one with geometry (rep_1 by convention)
                        if (aHas || !bHas) edges.Add((ra.Id, rb.Id, t)); else edges.Add((rb.Id, ra.Id, t));
                    }
                    // mapped items: an instance of another representation placed by origin / target
                    var mapped = new List<(int owner, int source, Matrix4x4 t)>();
                    foreach (var (id, items) in repItems)
                        foreach (var it in items)
                        {
                            var me = r.E(it);
                            if (me == null || !Reader.Is(me, "MAPPED_ITEM")) continue;
                            var mi = Reader.P(me, "MAPPED_ITEM")!;
                            if (mi.A.Count < 3) continue;
                            var map = r.E(mi.A[1]); if (map == null || map.A.Count < 2) continue;
                            var origin = r.Axis(map.A[0]); var target = r.Axis(mi.A[2]);
                            if (r.E(map.A[1]) is not { } src) continue;
                            if (!Matrix4x4.Invert(origin.Matrix, out var inv)) continue;
                            mapped.Add((id, src.Id, inv * target.Matrix));
                        }

                    var names = ProductNames();
                    var used = new HashSet<string>();
                    var memo = new Dictionary<int, List<Matrix4x4>>();
                    List<Matrix4x4> Worlds(int rep, int depth)
                    {
                        if (memo.TryGetValue(rep, out var m)) return m;
                        var res = new List<Matrix4x4>();
                        if (depth > 32) return res;
                        var ups = edges.Where(e => e.child == rep).ToList();
                        var maps = mapped.Where(e => e.source == rep).ToList();
                        if (ups.Count == 0 && maps.Count == 0) res.Add(Matrix4x4.Identity);
                        foreach (var e in ups) foreach (var w in Worlds(e.parent, depth + 1)) res.Add(e.t * w);
                        foreach (var e in maps) foreach (var w in Worlds(e.owner, depth + 1)) res.Add(e.t * w);
                        return memo[rep] = res;
                    }

                    // a part that is both used as a child somewhere and has no geometry of its own is just a container
                    int made = 0;
                    var geoCache = new Dictionary<int, List<(string name, List<Tri> tris, float[]? color)>>();
                    foreach (var (rep, solids) in reps)
                    {
                        var worlds = Worlds(rep, 0);
                        if (worlds.Count == 0) continue;
                        if (!geoCache.TryGetValue(rep, out var parts))
                        {
                            parts = new();
                            foreach (int sid in solids)
                            {
                                var se = r.Ents[sid];
                                var tris = new List<Tri>();
                                var faceColors = new Dictionary<string, List<Tri>>();
                                Tessellate(se, tris, faceColors, 0);
                                string nm = names.TryGetValue(rep, out var pn) && pn.Length > 0 ? pn : (se.A.Count > 0 && se.A[0] is string sn && sn.Length > 0 ? sn : "Part");
                                if (faceColors.Count > 0)
                                {
                                    foreach (var (key, list) in faceColors) parts.Add((nm, list, key.Length == 0 ? colorOf.GetValueOrDefault(sid) : key.Split(',').Select(x => float.Parse(x, CI)).ToArray()));
                                }
                                else if (tris.Count > 0) parts.Add((nm, tris, colorOf.GetValueOrDefault(sid)));
                            }
                            geoCache[rep] = parts;
                        }
                        foreach (var w in worlds)
                        {
                            var world = w * Matrix4x4.CreateScale((float)unit) * ZUpMatrix;
                            foreach (var (name, tris, color) in parts)
                            {
                                var o = Build(tris, world, name, color, used);
                                if (o != null) { scene.Objects.Add(o); made++; }
                            }
                        }
                    }
                    if (skippedFaces > 0) scene.Warnings.Add($"{skippedFaces} face(s) on surface types that are not supported were skipped");
                    if (failedFaces > 0) scene.Warnings.Add($"{failedFaces} face(s) could not be tessellated and were skipped");
                    foreach (var n in notes) scene.Warnings.Add(n);
                    if (made == 0) scene.Warnings.Add("no solids or tessellated geometry were found in the STEP file");
                }

                static bool IsGeometryItem(Ent e) =>
                    e.Parts.Any(p => p.Type is "MANIFOLD_SOLID_BREP" or "BREP_WITH_VOIDS" or "FACETED_BREP" or "SHELL_BASED_SURFACE_MODEL" or "TESSELLATED_SOLID" or "TESSELLATED_SHELL" or "TESSELLATED_GEOMETRIC_SET"
                        or "TRIANGULATED_FACE" or "COMPLEX_TRIANGULATED_FACE" or "TRIANGULATED_SURFACE_SET" or "ADVANCED_FACE" or "FACE_SURFACE" or "CLOSED_SHELL" or "OPEN_SHELL" or "MANIFOLD_SURFACE_SHAPE_REPRESENTATION_ITEM" or "FACETED_BREP_WITH_VOIDS");

                // ── units ──
                void FindUnit()
                {
                    foreach (var e in r.Ents.Values)
                    {
                        if (!Reader.Is(e, "LENGTH_UNIT")) continue;
                        var si = Reader.P(e, "SI_UNIT");
                        if (si != null && si.A.Count >= 2 && si.A[1] is string name && name.Contains("METRE"))
                        {
                            string pre = si.A[0] as string ?? "";
                            unit = pre switch { ".MILLI." => 1e-3, ".CENTI." => 1e-2, ".KILO." => 1e3, ".MICRO." => 1e-6, ".DECI." => 0.1, _ => 1.0 };
                            return;
                        }
                        var cb = Reader.P(e, "CONVERSION_BASED_UNIT");
                        if (cb != null && cb.A.Count >= 1 && cb.A[0] is string un)
                        {
                            un = un.ToUpperInvariant();
                            unit = un.Contains("INCH") ? 0.0254 : un.Contains("FOOT") || un.Contains("FEET") ? 0.3048 : un.Contains("MILLI") ? 1e-3 : 1.0;
                            return;
                        }
                    }
                }

                // ── colours: STYLED_ITEM -> ... -> COLOUR_RGB ──
                void FindColors()
                {
                    foreach (var e in r.Ents.Values)
                    {
                        var si = Reader.P(e, "STYLED_ITEM") ?? Reader.P(e, "OVER_RIDING_STYLED_ITEM") ?? Reader.P(e, "MECHANICAL_DESIGN_GEOMETRIC_PRESENTATION_REPRESENTATION");
                        if (si == null || si.A.Count < 3) continue;
                        if (r.E(si.A[2]) is not { } item) continue;
                        var col = FindRgb(si.A[1], 0);
                        if (col != null) colorOf[item.Id] = col;
                    }
                }

                float[]? FindRgb(object? o, int depth)
                {
                    if (depth > 8) return null;
                    if (o is List<object?> l) { foreach (var x in l) { var c = FindRgb(x, depth + 1); if (c != null) return c; } return null; }
                    var e = r.E(o); if (e == null) return null;
                    if (Reader.P(e, "COLOUR_RGB") is { } rgb && rgb.A.Count >= 4) return new[] { (float)Reader.Num(rgb.A[1]), (float)Reader.Num(rgb.A[2]), (float)Reader.Num(rgb.A[3]) };
                    foreach (var p in e.Parts)
                    {
                        if (p.Type == "COLOUR_RGB") continue;
                        foreach (var a in p.A) if (a is Ref || a is List<object?>) { var c = FindRgb(a, depth + 1); if (c != null) return c; }
                    }
                    return null;
                }

                // rep id -> product name (SHAPE_DEFINITION_REPRESENTATION -> PRODUCT_DEFINITION_SHAPE -> PRODUCT_DEFINITION -> formation -> PRODUCT)
                Dictionary<int, string> ProductNames()
                {
                    var res = new Dictionary<int, string>();
                    foreach (var e in r.Ents.Values)
                    {
                        var sdr = Reader.P(e, "SHAPE_DEFINITION_REPRESENTATION");
                        if (sdr == null || sdr.A.Count < 2) continue;
                        var pds = r.E(sdr.A[0]); var rep = r.E(sdr.A[1]);
                        if (pds == null || rep == null || pds.A.Count < 3) continue;
                        var pd = r.E(pds.A[2]);
                        var form = pd != null && pd.A.Count > 2 ? r.E(pd.A[2]) : null;
                        var prod = form != null && form.A.Count > 2 ? r.E(form.A[2]) : null;
                        string name = prod != null && prod.A.Count > 1 && prod.A[1] is string pn && pn.Length > 0 ? pn : (prod != null && prod.A.Count > 0 ? Reader.S(prod.A[0]) : "");
                        if (name.Length > 0) res[rep.Id] = name;
                    }
                    return res;
                }

                // ── mesh building ──
                sealed class Tri { public D3 A, B, C; }

                IOObject? Build(List<Tri> tris, Matrix4x4 world, string name, float[]? color, HashSet<string> used)
                {
                    var acc = new MeshAcc(); bool flip = FlipsWinding(world);
                    var map = new Dictionary<(long, long, long), int>();
                    int V(D3 p)
                    {
                        var v = Vector3.Transform(p.V, world);
                        var key = ((long)Math.Round(v.X * 1e5), (long)Math.Round(v.Y * 1e5), (long)Math.Round(v.Z * 1e5));
                        if (!map.TryGetValue(key, out int id)) { id = acc.P.Count; acc.P.Add(v); map[key] = id; }
                        return id;
                    }
                    foreach (var t in tris)
                    {
                        int a = V(t.A), b = V(t.B), c = V(t.C);
                        if (a == b || b == c || a == c) continue;
                        acc.Face(new[] { a, b, c }, null, flip);
                    }
                    if (color != null) acc.Mat = new IOMaterial { Base = (float[])color.Clone(), Roughness = 0.45f, Metallic = 0f };
                    return acc.Build(name, used);
                }

                // ── tessellation of one geometry item ──
                void Tessellate(Ent e, List<Tri> tris, Dictionary<string, List<Tri>> faceColors, int depth)
                {
                    if (depth > 8) return;
                    foreach (var part in e.Parts)
                    {
                        switch (part.Type)
                        {
                            case "MANIFOLD_SOLID_BREP" or "FACETED_BREP":
                                if (part.A.Count > 1 && r.E(part.A[1]) is { } sh) Tessellate(sh, tris, faceColors, depth + 1);
                                return;
                            case "BREP_WITH_VOIDS" or "FACETED_BREP_WITH_VOIDS":
                                if (part.A.Count > 1 && r.E(part.A[1]) is { } os) Tessellate(os, tris, faceColors, depth + 1);
                                if (part.A.Count > 2) foreach (var v in Reader.L(part.A[2])) if (r.E(v) is { } vs) Tessellate(vs, tris, faceColors, depth + 1);
                                return;
                            case "SHELL_BASED_SURFACE_MODEL":
                                foreach (var s in Reader.L(part.A.Count > 1 ? part.A[1] : null)) if (r.E(s) is { } se) Tessellate(se, tris, faceColors, depth + 1);
                                return;
                            case "CLOSED_SHELL" or "OPEN_SHELL" or "ORIENTED_CLOSED_SHELL":
                                foreach (var f in Reader.L(part.A.Count > 1 ? part.A[^1] : null)) if (r.E(f) is { } fe) Tessellate(fe, tris, faceColors, depth + 1);
                                return;
                            case "ADVANCED_FACE" or "FACE_SURFACE":
                            {
                                var list = new List<Tri>();
                                try { Face(part, list); } catch (Exception) { failedFaces++; }
                                if (list.Count == 0) return;
                                var c = colorOf.GetValueOrDefault(e.Id);
                                if (c != null) { string key = string.Join(",", c.Select(x => x.ToString(CI))); if (!faceColors.TryGetValue(key, out var fl)) faceColors[key] = fl = new List<Tri>(); fl.AddRange(list); }
                                else tris.AddRange(list);
                                return;
                            }
                            case "FACE":
                                FacetedFace(part, tris);
                                return;
                            case "TESSELLATED_SOLID" or "TESSELLATED_SHELL" or "TESSELLATED_GEOMETRIC_SET":
                                foreach (var it in Reader.L(part.A.Count > 1 ? part.A[1] : null)) if (r.E(it) is { } te) Tessellate(te, tris, faceColors, depth + 1);
                                return;
                            case "TRIANGULATED_FACE" or "TRIANGULATED_SURFACE_SET": Triangulated(part, tris); return;
                            case "COMPLEX_TRIANGULATED_FACE": ComplexTriangulated(part, tris); return;
                        }
                    }
                }

                List<D3> CoordList(object? o)
                {
                    var pts = new List<D3>();
                    var ce = r.E(o); if (ce == null) return pts;
                    foreach (var p in Reader.L(ce.A.Count > 2 ? ce.A[2] : null)) { var a = Reader.L(p); if (a.Count >= 3) pts.Add(new D3(Reader.Num(a[0]), Reader.Num(a[1]), Reader.Num(a[2]))); }
                    return pts;
                }

                void Triangulated(Part p, List<Tri> tris)
                {
                    // TRIANGULATED_FACE(name, coordinates, pnmax, normals, geometric_link, pnindex, triangles)
                    // TRIANGULATED_SURFACE_SET(name, coordinates, pnmax, normals, pnindex, triangles)
                    var pts = CoordList(p.A.Count > 1 ? p.A[1] : null);
                    var pnindex = Reader.L(p.A.Count > 0 ? p.A[p.Type == "TRIANGULATED_FACE" ? 5 : 4] : null);
                    var tl = Reader.L(p.A[^1]);
                    foreach (var t in tl)
                    {
                        var a = Reader.L(t); if (a.Count < 3) continue;
                        int Ix(object? o) { int i = (int)Reader.Num(o) - 1; if (pnindex.Count > 0 && i >= 0 && i < pnindex.Count) i = (int)Reader.Num(pnindex[i]) - 1; return i; }
                        int i0 = Ix(a[0]), i1 = Ix(a[1]), i2 = Ix(a[2]);
                        if (i0 < 0 || i1 < 0 || i2 < 0 || i0 >= pts.Count || i1 >= pts.Count || i2 >= pts.Count) continue;
                        tris.Add(new Tri { A = pts[i0], B = pts[i1], C = pts[i2] });
                    }
                }

                void ComplexTriangulated(Part p, List<Tri> tris)
                {
                    // COMPLEX_TRIANGULATED_FACE(name, coordinates, pnmax, normals, geometric_link, pnindex, triangle_strips, triangle_fans)
                    var pts = CoordList(p.A.Count > 1 ? p.A[1] : null);
                    var pnindex = Reader.L(p.A.Count > 5 ? p.A[5] : null);
                    int Ix(object? o) { int i = (int)Reader.Num(o) - 1; if (pnindex.Count > 0 && i >= 0 && i < pnindex.Count) i = (int)Reader.Num(pnindex[i]) - 1; return i; }
                    void Add(int a, int b, int c) { if (a >= 0 && b >= 0 && c >= 0 && a < pts.Count && b < pts.Count && c < pts.Count) tris.Add(new Tri { A = pts[a], B = pts[b], C = pts[c] }); }
                    foreach (var s in Reader.L(p.A.Count > 6 ? p.A[6] : null)) { var l = Reader.L(s); for (int i = 0; i + 2 < l.Count; i++) { if (i % 2 == 0) Add(Ix(l[i]), Ix(l[i + 1]), Ix(l[i + 2])); else Add(Ix(l[i + 1]), Ix(l[i]), Ix(l[i + 2])); } }
                    foreach (var s in Reader.L(p.A.Count > 7 ? p.A[7] : null)) { var l = Reader.L(s); for (int i = 1; i + 1 < l.Count; i++) Add(Ix(l[0]), Ix(l[i]), Ix(l[i + 1])); }
                }

                // FACE(name, bounds) of poly loops (faceted brep)
                void FacetedFace(Part p, List<Tri> tris)
                {
                    foreach (var b in Reader.L(p.A.Count > 1 ? p.A[1] : null))
                    {
                        var be = r.E(b); if (be == null || be.A.Count < 3) continue;
                        if (!Reader.Is(be, "FACE_OUTER_BOUND")) continue;
                        var loop = r.E(be.A[1]); if (loop == null || !Reader.Is(loop, "POLY_LOOP")) continue;
                        var pts = Reader.L(loop.A.Count > 1 ? loop.A[1] : null).Select(x => r.Point(x)).ToList();
                        if (be.A[2] is string o && o == ".F.") pts.Reverse();
                        for (int i = 1; i + 1 < pts.Count; i++) tris.Add(new Tri { A = pts[0], B = pts[i], C = pts[i + 1] });
                    }
                }

                // ── B-rep faces ──
                void Face(Part p, List<Tri> tris)
                {
                    // ADVANCED_FACE(name, bounds, face_geometry, same_sense)
                    if (p.A.Count < 4) return;
                    var surf = SurfaceOf(r.E(p.A[2]));
                    bool same = !(p.A[3] is string ss && ss == ".F.");
                    var loops = new List<(List<D3> pts, bool outer)>();
                    foreach (var b in Reader.L(p.A[1]))
                    {
                        var be = r.E(b); if (be == null) continue;
                        var bp = be.Parts.FirstOrDefault(x => x.Type is "FACE_OUTER_BOUND" or "FACE_BOUND");
                        if (bp == null || bp.A.Count < 3) continue;
                        var pts = LoopPoints(r.E(bp.A[1]));
                        if (pts.Count < 2) continue;
                        if (bp.A[2] is string o && o == ".F.") pts.Reverse();
                        loops.Add((pts, bp.Type == "FACE_OUTER_BOUND"));
                    }
                    if (surf == null) { skippedFaces++; return; }
                    if (loops.Count == 0)
                    {
                        // a bound that is only a vertex (a whole sphere / torus): the full parameter domain
                        var whole = new List<Tri>();
                        FullDomain(surf, same, whole);
                        tris.AddRange(whole);
                        return;
                    }
                    var faceTris = new List<Tri>();
                    TessellateFace(surf, loops, same, faceTris);
                    tris.AddRange(faceTris);
                }

                List<D3> LoopPoints(Ent? loop)
                {
                    var pts = new List<D3>();
                    if (loop == null) return pts;
                    if (Reader.Is(loop, "POLY_LOOP")) { foreach (var x in Reader.L(loop.A.Count > 1 ? loop.A[1] : null)) pts.Add(r.Point(x)); return pts; }
                    if (Reader.Is(loop, "VERTEX_LOOP")) return pts;
                    foreach (var oe in Reader.L(loop.A.Count > 1 ? loop.A[1] : null))
                    {
                        var o = r.E(oe); if (o == null || o.A.Count < 5) continue;
                        var edge = r.E(o.A[3]); if (edge == null) continue;
                        bool orient = !(o.A[4] is string os && os == ".F.");
                        var ep = EdgePoints(edge);
                        if (!orient) ep.Reverse();
                        for (int i = 0; i < ep.Count - 1; i++) pts.Add(ep[i]);
                        if (ep.Count == 1) pts.Add(ep[0]);
                    }
                    return pts;
                }

                List<D3> EdgePoints(Ent edge)
                {
                    // EDGE_CURVE(name, edge_start, edge_end, edge_geometry, same_sense) - the points from start to end
                    D3 Vtx(object? v) { var ve = r.E(v); return ve != null && ve.A.Count > 1 ? r.Point(ve.A[1]) : default; }
                    var a = Vtx(edge.A[1]); var b = Vtx(edge.A[2]);
                    bool same = !(edge.A.Count > 4 && edge.A[4] is string ss && ss == ".F.");
                    var curve = CurveOf(r.E(edge.A[3]));
                    var res = new List<D3>();
                    if (curve == null || curve is LineCurve) { res.Add(a); res.Add(b); return res; }
                    if (curve is PolyCurve pc)
                    {
                        double t0 = pc.Closest(a), t1 = pc.Closest(b);
                        res.Add(a);
                        if (t0 <= t1) for (int i = (int)Math.Floor(t0) + 1; i <= (int)Math.Ceiling(t1) - 1; i++) res.Add(pc.Pts[i]);
                        else for (int i = (int)Math.Ceiling(t0) - 1; i >= (int)Math.Floor(t1) + 1; i--) res.Add(pc.Pts[i]);
                        res.Add(b); return res;
                    }
                    double ta = curve.Closest(a), tb = curve.Closest(b);
                    bool closed = (a - b).Len < 1e-7 * Math.Max(1, a.Len);
                    double sweep;
                    if (curve.Periodic)
                    {
                        double per = curve.Period;
                        if (same) { sweep = tb - ta; while (sweep < 0) sweep += per; while (sweep >= per) sweep -= per; if (closed || sweep < 1e-9) sweep = per; }
                        else { sweep = tb - ta; while (sweep > 0) sweep -= per; while (sweep <= -per) sweep += per; if (closed || Math.Abs(sweep) < 1e-9) sweep = -per; }
                    }
                    else
                    {
                        sweep = tb - ta;
                        if (!same && sweep > 0 && false) sweep = -sweep;
                    }
                    int segs = curve is BSplineCurve bs ? Math.Max(8, (bs.Cp.Length - 1) * 8) : Math.Max(4, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 24)));
                    segs = Math.Min(segs, 400);
                    res.Add(a);
                    for (int i = 1; i < segs; i++) res.Add(curve.Eval(ta + sweep * i / segs));
                    res.Add(b);
                    return res;
                }

                Curve? CurveOf(Ent? e)
                {
                    if (e == null) return null;
                    if (curveCache.TryGetValue(e.Id, out var have)) return have;
                    curveCache[e.Id] = null;
                    Curve? c = null;
                    foreach (var part in e.Parts)
                    {
                        switch (part.Type)
                        {
                            case "LINE":
                            {
                                var ve = r.E(part.A.Count > 2 ? part.A[2] : null);
                                var dir = ve != null && ve.A.Count > 1 ? r.Dir(ve.A[1]) : new D3(1, 0, 0);
                                c = new LineCurve { O = r.Point(part.A[1]), Dv = dir.Norm() }; break;
                            }
                            case "CIRCLE": c = new EllipseCurve { F = r.Axis(part.A[1]), A = Reader.Num(part.A[2]), B = Reader.Num(part.A[2]) }; break;
                            case "ELLIPSE": c = new EllipseCurve { F = r.Axis(part.A[1]), A = Reader.Num(part.A[2]), B = Reader.Num(part.A[3]) }; break;
                            case "POLYLINE": c = new PolyCurve { Pts = Reader.L(part.A.Count > 1 ? part.A[1] : null).Select(x => r.Point(x)).ToList() }; break;
                            case "SURFACE_CURVE" or "SEAM_CURVE" or "INTERSECTION_CURVE" or "BOUNDED_SURFACE_CURVE":
                                c = CurveOf(r.E(part.A.Count > 1 ? part.A[1] : null)); break;
                            case "TRIMMED_CURVE": c = CurveOf(r.E(part.A.Count > 1 ? part.A[1] : null)); break;
                            case "B_SPLINE_CURVE_WITH_KNOTS" or "B_SPLINE_CURVE":
                                c = BSplineCurveOf(e); break;
                        }
                        if (c != null) break;
                    }
                    curveCache[e.Id] = c;
                    return c;
                }

                BSplineCurve? BSplineCurveOf(Ent e)
                {
                    var main = Reader.P(e, "B_SPLINE_CURVE"); var kn = Reader.P(e, "B_SPLINE_CURVE_WITH_KNOTS"); var rat = Reader.P(e, "RATIONAL_B_SPLINE_CURVE");
                    main ??= kn;
                    if (main == null || kn == null) { notes.Add("a B-spline curve without explicit knots was replaced by a straight edge"); return null; }
                    // simple entity: (name, degree, points, form, closed, self_intersect, mults, knots, spec); complex: no name
                    var a = main.A; int o = a.Count > 0 && a[0] is string ? 1 : 0;
                    var k = kn.A; int ko = k.Count > 0 && k[0] is string ? 1 : 0;
                    if (ReferenceEquals(main, kn)) { o = 1; ko = 1; }
                    int deg = (int)Reader.Num(a[o]);
                    var cps = Reader.L(a[o + 1]).Select(x => r.Point(x)).ToArray();
                    var mult = Reader.L(kn.A[ko + (ReferenceEquals(main, kn) ? 4 : 0)]);
                    var knots = Reader.L(kn.A[ko + (ReferenceEquals(main, kn) ? 5 : 1)]);
                    double[]? w = rat != null ? Reader.L(rat.A[^1]).Select(Reader.Num).ToArray() : null;
                    var uk = ExpandKnots(mult, knots);
                    if (uk.Length != cps.Length + deg + 1) return null;
                    return new BSplineCurve { Deg = deg, Cp = cps, W = w, Knots = uk };
                }

                Surf? SurfaceOf(Ent? e)
                {
                    if (e == null) return null;
                    if (surfCache.TryGetValue(e.Id, out var have)) return have;
                    surfCache[e.Id] = null;
                    Surf? s = null;
                    foreach (var part in e.Parts)
                    {
                        var a = part.A;
                        switch (part.Type)
                        {
                            case "PLANE": s = new PlaneS { F = r.Axis(a[1]) }; break;
                            case "CYLINDRICAL_SURFACE": s = new CylS { F = r.Axis(a[1]), R = Reader.Num(a[2]) }; break;
                            case "CONICAL_SURFACE": s = new ConeS { F = r.Axis(a[1]), R = Reader.Num(a[2]), Ang = Reader.Num(a[3]) }; break;
                            case "SPHERICAL_SURFACE": s = new SphS { F = r.Axis(a[1]), R = Reader.Num(a[2]) }; break;
                            case "TOROIDAL_SURFACE": s = new TorS { F = r.Axis(a[1]), R = Reader.Num(a[2]), r = Reader.Num(a[3]) }; break;
                            case "SURFACE_OF_REVOLUTION":
                            {
                                var c = CurveOf(r.E(a[1])); if (c == null) break;
                                s = new SweepS { C = c, Axis = r.Axis(a[2]), Revolve = true, UPer = true }; break;
                            }
                            case "SURFACE_OF_LINEAR_EXTRUSION":
                            {
                                var c = CurveOf(r.E(a[1])); if (c == null) break;
                                var ve = r.E(a[2]); var dir = ve != null && ve.A.Count > 1 ? r.Dir(ve.A[1]).Norm() : new D3(0, 0, 1);
                                s = new SweepS { C = c, Ext = dir, Revolve = false }; break;
                            }
                            case "B_SPLINE_SURFACE_WITH_KNOTS": s = BSplineSurfaceOf(e); break;
                            case "OFFSET_SURFACE" or "RECTANGULAR_TRIMMED_SURFACE": s = SurfaceOf(r.E(a.Count > 1 ? a[1] : null)); break;
                        }
                        if (s != null) break;
                    }
                    surfCache[e.Id] = s;
                    return s;
                }

                BSplS? BSplineSurfaceOf(Ent e)
                {
                    var main = Reader.P(e, "B_SPLINE_SURFACE"); var kn = Reader.P(e, "B_SPLINE_SURFACE_WITH_KNOTS"); var rat = Reader.P(e, "RATIONAL_B_SPLINE_SURFACE");
                    if (kn == null) return null;
                    bool simple = ReferenceEquals(main, kn) || main == null;
                    List<object?> a = (main ?? kn).A, k = kn.A;
                    int o = simple ? 1 : 0, ko = simple ? 8 : 0;
                    int du = (int)Reader.Num(a[o]), dv = (int)Reader.Num(a[o + 1]);
                    var rows = Reader.L(a[o + 2]);
                    int nu = rows.Count, nv = nu > 0 ? Reader.L(rows[0]).Count : 0;
                    var cp = new D3[nu, nv];
                    for (int i = 0; i < nu; i++) { var row = Reader.L(rows[i]); for (int j = 0; j < nv; j++) cp[i, j] = r.Point(row[j]); }
                    double[,]? w = null;
                    if (rat != null)
                    {
                        var wr = Reader.L(rat.A[^1]); w = new double[nu, nv];
                        for (int i = 0; i < nu; i++) { var row = Reader.L(wr[i]); for (int j = 0; j < nv; j++) w[i, j] = Reader.Num(row[j]); }
                    }
                    var ku = ExpandKnots(Reader.L(k[ko]), Reader.L(k[ko + 2])); var kv = ExpandKnots(Reader.L(k[ko + 1]), Reader.L(k[ko + 3]));
                    if (ku.Length != nu + du + 1 || kv.Length != nv + dv + 1) return null;
                    bool uc = a.Count > o + 4 && a[o + 4] is string s1 && s1 == ".T.", vc = a.Count > o + 5 && a[o + 5] is string s2 && s2 == ".T.";
                    return new BSplS { DU = du, DV = dv, Cp = cp, W = w, KU = ku, KV = kv, UPer = false, VPer = false };
                }

                // ── the face itself: loops in the surface's parameter space, triangulated, refined, lifted back ──
                void TessellateFace(Surf s, List<(List<D3> pts, bool outer)> loops, bool sameSense, List<Tri> outTris)
                {
                    // 1. loops -> UV
                    var uvLoops = new List<List<P2>>(); var loopPts = new List<List<D3>>();
                    foreach (var (pts, _) in loops)
                    {
                        var clean = new List<D3>();
                        foreach (var p in pts) if (clean.Count == 0 || (p - clean[^1]).Len > 1e-9) clean.Add(p);
                        if (clean.Count > 1 && (clean[0] - clean[^1]).Len < 1e-9) clean.RemoveAt(clean.Count - 1);
                        if (clean.Count < 3) continue;
                        var uv = new List<P2>(); P2 prev = default; bool first = true;
                        foreach (var p in clean)
                        {
                            var q = s.Inverse(p, prev);
                            if (!first)
                            {
                                if (s.UPer) q = new P2(Unwrap(q.X, prev.X, s.UPeriod), q.Y);
                                if (s.VPer) q = new P2(q.X, Unwrap(q.Y, prev.Y, s.VPeriod));
                            }
                            uv.Add(q); prev = q; first = false;
                        }
                        uvLoops.Add(uv); loopPts.Add(clean);
                    }
                    if (uvLoops.Count == 0) { FullDomain(s, sameSense, outTris); return; }

                    // 2. the outer loop is the one with the largest area; make it CCW, the holes CW
                    int outer = 0; double best = -1;
                    for (int i = 0; i < uvLoops.Count; i++) { double ar = Math.Abs(Area(uvLoops[i])); if (loops[Math.Min(i, loops.Count - 1)].outer && ar > 1e-12) { outer = i; best = double.MaxValue; break; } if (ar > best) { best = ar; outer = i; } }
                    if (Math.Abs(Area(uvLoops[outer])) < 1e-12) { FullDomain(s, sameSense, outTris); return; }
                    if (Area(uvLoops[outer]) < 0) { uvLoops[outer].Reverse(); loopPts[outer].Reverse(); }
                    var o = uvLoops[outer];
                    double cx = o.Average(p => p.X), cy = o.Average(p => p.Y);
                    var holes = new List<List<P2>>(); var holePts = new List<List<D3>>();
                    for (int i = 0; i < uvLoops.Count; i++)
                    {
                        if (i == outer) continue;
                        var h = uvLoops[i];
                        if (Math.Abs(Area(h)) < 1e-12) continue;
                        if (Area(h) > 0) { h.Reverse(); loopPts[i].Reverse(); }
                        // bring the hole next to the outer loop on a periodic surface
                        double hx = h.Average(p => p.X), hy = h.Average(p => p.Y);
                        double sx = 0, sy = 0;
                        if (s.UPer) sx = Math.Round((cx - hx) / s.UPeriod) * s.UPeriod;
                        if (s.VPer) sy = Math.Round((cy - hy) / s.VPeriod) * s.VPeriod;
                        if (sx != 0 || sy != 0) h = h.Select(p => new P2(p.X + sx, p.Y + sy)).ToList();
                        holes.Add(h); holePts.Add(loopPts[i]);
                    }

                    // 3. triangulate (ear clipping with the holes bridged in), measured in a metric where the surface is about isotropic
                    double msx = 0, msy = 0;
                    foreach (var q in o)
                    {
                        double hu = Math.Max(1e-6, 1e-4 * (s.UPer ? s.UPeriod : 1)), hv = Math.Max(1e-6, 1e-4 * (s.VPer ? s.VPeriod : 1));
                        msx += (s.Eval(q.X + hu, q.Y) - s.Eval(q.X - hu, q.Y)).Len / (2 * hu); msy += (s.Eval(q.X, q.Y + hv) - s.Eval(q.X, q.Y - hv)).Len / (2 * hv);
                    }
                    msx /= o.Count; msy /= o.Count;
                    if (!(msx > 1e-9)) msx = 1;
                    if (!(msy > 1e-9)) msy = 1;
                    var coords = new List<P2>(o); var ring = new List<int>(Enumerable.Range(0, o.Count));
                    var hole3d = new List<D3>(loopPts[outer]);
                    var scaled = o.Select(q => new P2(q.X * msx, q.Y * msy)).ToList();
                    foreach (var h in holes.Zip(holePts, (a, b) => (a, b)).OrderByDescending(x => x.a.Max(p => p.X)))
                    {
                        int baseIdx = coords.Count; coords.AddRange(h.a); hole3d.AddRange(h.b); scaled.AddRange(h.a.Select(q => new P2(q.X * msx, q.Y * msy)));
                        var hring = Enumerable.Range(baseIdx, h.a.Count).ToList();
                        Bridge(scaled, ring, hring);
                    }
                    var idx = EarClip(scaled, ring);
                    if (idx.Count == 0) { failedFaces++; return; }

                    // 4. refine: every triangle split in 4 until the chords lie on the surface (all triangles together, so neighbours agree)
                    var cache = new Dictionary<(long, long), D3>();
                    for (int i = 0; i < coords.Count; i++)
                        if (i < hole3d.Count) cache[Key(coords[i])] = hole3d[i];
                    D3 At(P2 uv)
                    {
                        var key = Key(uv);
                        if (cache.TryGetValue(key, out var v)) return v;
                        return cache[key] = s.Eval(uv.X, uv.Y);
                    }
                    var tris = new List<(P2 a, P2 b, P2 c)>();
                    for (int t = 0; t < idx.Count; t += 3) tris.Add((coords[idx[t]], coords[idx[t + 1]], coords[idx[t + 2]]));
                    if (s is not PlaneS)
                    {
                        double tol = Math.Max(BoundSize(hole3d) * 0.0025, 1e-9);
                        for (int lvl = 0; lvl < 6 && tris.Count * 4 <= 60000; lvl++)
                        {
                            double dev = 0;
                            foreach (var (a, b, c) in tris)
                            {
                                var pa = At(a); var pb = At(b); var pc = At(c);
                                dev = Math.Max(dev, (At(Mid(a, b)) - (pa + pb) * 0.5).Len);
                                dev = Math.Max(dev, (At(Mid(b, c)) - (pb + pc) * 0.5).Len);
                                dev = Math.Max(dev, (At(Mid(c, a)) - (pc + pa) * 0.5).Len);
                            }
                            if (dev <= tol) break;
                            var next = new List<(P2, P2, P2)>(tris.Count * 4);
                            foreach (var (a, b, c) in tris)
                            {
                                var ab = Mid(a, b); var bc = Mid(b, c); var ca = Mid(c, a);
                                next.Add((a, ab, ca)); next.Add((ab, b, bc)); next.Add((ca, bc, c)); next.Add((ab, bc, ca));
                            }
                            tris = next;
                        }
                    }
                    foreach (var (a, b, c) in tris)
                    {
                        D3 pa = At(a), pb = At(b), pc = At(c);
                        var n = (pb - pa).Cross(pc - pa);
                        if (n.Len < 1e-14) continue;
                        // orient by the surface normal at the triangle's centre (flipped when the face is reversed)
                        var cen = new P2((a.X + b.X + c.X) / 3, (a.Y + b.Y + c.Y) / 3);
                        var sn = s is PlaneS ps ? ps.F.Z : s.Normal(cen.X, cen.Y);
                        if (!sameSense) sn = sn * -1;
                        if (n.Dot(sn) < 0) { var tmp = pb; pb = pc; pc = tmp; }
                        outTris.Add(new Tri { A = pa, B = pb, C = pc });
                    }
                }

                static (long, long) Key(P2 p) => ((long)Math.Round(p.X * 1e7), (long)Math.Round(p.Y * 1e7));
                static P2 Mid(P2 a, P2 b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                static double BoundSize(List<D3> pts)
                {
                    double x0 = double.MaxValue, y0 = x0, z0 = x0, x1 = double.MinValue, y1 = x1, z1 = x1;
                    foreach (var p in pts) { x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z); }
                    return new D3(x1 - x0, y1 - y0, z1 - z0).Len;
                }
                static D3 Lift(Surf s, P2 uv, List<P2> coords, List<D3> pts, int i) => i < pts.Count ? pts[i] : s.Eval(uv.X, uv.Y);
                static double Unwrap(double a, double prev, double period) { while (a - prev > period / 2) a -= period; while (a - prev < -period / 2) a += period; return a; }
                static double Area(List<P2> p) { double a = 0; for (int i = 0; i < p.Count; i++) { var q = p[(i + 1) % p.Count]; a += p[i].X * q.Y - q.X * p[i].Y; } return a / 2; }

                // a face whose loops are degenerate (a whole sphere, a closed torus, ...): the full parameter domain
                void FullDomain(Surf s, bool sameSense, List<Tri> outTris)
                {
                    if (s is not (SphS or TorS or CylS)) { failedFaces++; return; }
                    var (u0, u1, v0, v1) = s.Domain;
                    if (s is CylS) { failedFaces++; return; }
                    int nu = 48, nv = s is SphS ? 24 : 32;
                    for (int i = 0; i < nu; i++) for (int j = 0; j < nv; j++)
                    {
                        double ua = u0 + (u1 - u0) * i / nu, ub = u0 + (u1 - u0) * (i + 1) / nu, va = v0 + (v1 - v0) * j / nv, vb = v0 + (v1 - v0) * (j + 1) / nv;
                        D3 a = s.Eval(ua, va), b = s.Eval(ub, va), c = s.Eval(ub, vb), d = s.Eval(ua, vb);
                        var sn = s.Normal((ua + ub) / 2, (va + vb) / 2); if (!sameSense) sn = sn * -1;
                        void T(D3 p, D3 q, D3 w) { var n = (q - p).Cross(w - p); if (n.Len < 1e-14) return; if (n.Dot(sn) < 0) (q, w) = (w, q); outTris.Add(new Tri { A = p, B = q, C = w }); }
                        T(a, b, c); T(a, c, d);
                    }
                }

                // ── polygon triangulation ──
                // merge a hole (clockwise) into the ring (counter clockwise) through a bridge between the hole's rightmost vertex and a visible ring vertex
                static void Bridge(List<P2> pts, List<int> ring, List<int> hole)
                {
                    int hm = 0; for (int i = 1; i < hole.Count; i++) if (pts[hole[i]].X > pts[hole[hm]].X) hm = i;
                    var m = pts[hole[hm]];
                    // the ring edge hit by a ray from m to the right
                    int bestEdge = -1; double bestX = double.MaxValue; P2 hit = default;
                    for (int i = 0; i < ring.Count; i++)
                    {
                        var a = pts[ring[i]]; var b = pts[ring[(i + 1) % ring.Count]];
                        if ((a.Y > m.Y) == (b.Y > m.Y)) continue;
                        double x = a.X + (m.Y - a.Y) * (b.X - a.X) / (b.Y - a.Y);
                        if (x >= m.X - 1e-12 && x < bestX) { bestX = x; bestEdge = i; hit = new P2(x, m.Y); }
                    }
                    int pi;
                    if (bestEdge < 0)
                    {
                        // no edge to the right: nearest ring vertex
                        pi = 0; double bd = double.MaxValue;
                        for (int i = 0; i < ring.Count; i++) { double d = Sq(pts[ring[i]], m); if (d < bd) { bd = d; pi = i; } }
                    }
                    else
                    {
                        int ia = bestEdge, ib = (bestEdge + 1) % ring.Count;
                        pi = pts[ring[ia]].X > pts[ring[ib]].X ? ia : ib;
                        var p = pts[ring[pi]];
                        // reflex vertices inside the triangle (m, hit, p) block the view: take the one with the smallest angle
                        double bestAng = double.MaxValue;
                        for (int i = 0; i < ring.Count; i++)
                        {
                            var q = pts[ring[i]];
                            if (i == pi || q.X < m.X) continue;
                            if (InTri(m, hit.X < p.X ? hit : p, hit.X < p.X ? p : hit, q) || InTri(m, hit, p, q))
                            {
                                double ang = Math.Abs(Math.Atan2(q.Y - m.Y, q.X - m.X));
                                if (ang < bestAng || (ang == bestAng && q.X < pts[ring[pi]].X)) { bestAng = ang; pi = i; }
                            }
                        }
                    }
                    var nr = new List<int>(ring.Count + hole.Count + 2);
                    for (int i = 0; i <= pi; i++) nr.Add(ring[i]);
                    for (int i = 0; i <= hole.Count; i++) nr.Add(hole[(hm + i) % hole.Count]);
                    nr.Add(ring[pi]);
                    for (int i = pi + 1; i < ring.Count; i++) nr.Add(ring[i]);
                    ring.Clear(); ring.AddRange(nr);
                }

                static double Sq(P2 a, P2 b) => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);
                static double Cross(P2 a, P2 b, P2 c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                static bool InTri(P2 a, P2 b, P2 c, P2 p)
                {
                    double d1 = Cross(a, b, p), d2 = Cross(b, c, p), d3 = Cross(c, a, p);
                    bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
                    return !(neg && pos);
                }

                static List<int> EarClip(List<P2> pts, List<int> ringIn)
                {
                    var res = new List<int>();
                    var ring = new List<int>(ringIn);
                    int guard = ring.Count * 4 + 16;
                    while (ring.Count > 3 && guard-- > 0)
                    {
                        int n = ring.Count;
                        bool fast = n > 500;
                        int bestI = -1; double bestQ = -1;
                        for (int i = 0; i < n; i++)
                        {
                            int ip = ring[(i + n - 1) % n], ic = ring[i], inx = ring[(i + 1) % n];
                            var a = pts[ip]; var b = pts[ic]; var c = pts[inx];
                            double cr = Cross(a, b, c);
                            if (cr <= 1e-12 * Math.Max(1, Math.Abs(a.X) + Math.Abs(a.Y))) continue;   // reflex or flat
                            bool ear = true;
                            for (int j = 0; j < n && ear; j++)
                            {
                                int ij = ring[j]; if (ij == ip || ij == ic || ij == inx) continue;
                                var q = pts[ij];
                                if ((q.X == a.X && q.Y == a.Y) || (q.X == b.X && q.Y == b.Y) || (q.X == c.X && q.Y == c.Y)) continue;
                                if (InTri(a, b, c, q) && Cross(a, b, q) > 0 && Cross(b, c, q) > 0 && Cross(c, a, q) > 0) ear = false;
                            }
                            if (!ear) continue;
                            // prefer well shaped triangles: 4 sqrt(3) area / sum of squared edges (1 = equilateral)
                            double q2 = 4 * Math.Sqrt(3) * (cr / 2) / (Sq(a, b) + Sq(b, c) + Sq(c, a) + 1e-300);
                            if (q2 > bestQ) { bestQ = q2; bestI = i; }
                            if (fast) break;
                        }
                        if (bestI >= 0)
                        {
                            res.Add(ring[(bestI + n - 1) % n]); res.Add(ring[bestI]); res.Add(ring[(bestI + 1) % n]);
                            ring.RemoveAt(bestI);
                        }
                        else
                        {
                            // no proper ear (collinear runs / numerical trouble): drop the flattest vertex
                            int bi = 0; double bc = double.MaxValue;
                            for (int i = 0; i < n; i++) { double cr = Math.Abs(Cross(pts[ring[(i + n - 1) % n]], pts[ring[i]], pts[ring[(i + 1) % n]])); if (cr < bc) { bc = cr; bi = i; } }
                            ring.RemoveAt(bi);
                        }
                    }
                    if (ring.Count == 3) { res.Add(ring[0]); res.Add(ring[1]); res.Add(ring[2]); }
                    return res;
                }
            }

            public static IOScene Read(string path)
            {
                var scene = new IOScene();
                var rd = new Reader(scene);
                rd.Load(path);
                if (rd.Ents.Count == 0) throw new InvalidDataException("the STEP file has no entities");
                new Importer(rd, scene).Run();
                return scene;
            }
        }
    }
}
