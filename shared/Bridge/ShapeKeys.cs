using System;
using System.Collections.Generic;
using System.Linq;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Shape keys (Blender's relative shape keys): each key stores a full copy of the cage's vertex positions;
    // the shown shape is Basis + sum(value * (key - Basis)). Values are animatable ("shape:<name>" curves) and
    // drivable. A key only applies while the cage still has the vertex count it was made with.
    public sealed class ShapeKeyData
    {
        public string Name { get; set; } = "Key 1";
        public float[] Verts { get; set; } = Array.Empty<float>();
        public float Value { get; set; }
        public float Min { get; set; }
        public float Max { get; set; } = 1;
        public bool Mute { get; set; }

        public ShapeKeyData Clone() => new() { Name = Name, Verts = (float[])Verts.Clone(), Value = Value, Min = Min, Max = Max, Mute = Mute };
    }

    public static class ShapeKeyMath
    {
        public static bool AnyActive(IReadOnlyList<ShapeKeyData> keys, int vertFloats) =>
            keys.Any(k => !k.Mute && Math.Abs(k.Value) > 1e-6f && k.Verts.Length == vertFloats);

        // The cage with the keys mixed in (a new PolyData), or `basis` itself when no key is active.
        public static PolyData Apply(PolyData basis, IReadOnlyList<ShapeKeyData> keys)
        {
            if (!AnyActive(keys, basis.Verts.Length)) return basis;
            var p = basis.Clone();
            foreach (var k in keys)
            {
                if (k.Mute || k.Verts.Length != p.Verts.Length) continue;
                float v = Math.Clamp(k.Value, k.Min, k.Max);
                if (Math.Abs(v) < 1e-6f) continue;
                for (int i = 0; i < p.Verts.Length; i++) p.Verts[i] += v * (k.Verts[i] - basis.Verts[i]);
            }
            return p;
        }

        public static string UniqueName(IEnumerable<ShapeKeyData> keys, string baseName)
        {
            var names = new HashSet<string>(keys.Select(k => k.Name));
            if (!names.Contains(baseName)) return baseName;
            for (int i = 1; ; i++) if (!names.Contains($"{baseName}.{i:D3}")) return $"{baseName}.{i:D3}";
        }
    }
}
