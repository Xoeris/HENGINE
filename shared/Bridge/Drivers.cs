using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Drivers (Blender's scripted-expression drivers): a property of an object is computed every frame from
    // an expression. Variables: frame, time (seconds), pi, e, and other objects' properties written as
    // Name.loc.x / Name.rot.z / Name.scale.y / Name.shape.KeyName (object names as in the Outliner).
    public sealed class DriverData
    {
        public string TargetId { get; set; } = "";
        public string Path { get; set; } = "location";   // location | rotation | scale | shape:<key>
        public int Index { get; set; }                     // 0..2 for transforms
        public string Expression { get; set; } = "sin(frame / 10)";
        public bool Enabled { get; set; } = true;

        public DriverData Clone() => (DriverData)MemberwiseClone();
        public bool IsShape => Path.StartsWith("shape:", StringComparison.Ordinal);
        public int Channel => IsShape ? -1 : (Path switch { "rotation" => 3, "scale" => 6, _ => 0 }) + Index;
        public string Title => IsShape ? "Shape " + Path[6..] : $"{Path switch { "rotation" => "Rotation", "scale" => "Scale", _ => "Location" }} {"XYZ"[Math.Clamp(Index, 0, 2)]}";
    }

    // A small expression language: + - * / % ^, unary minus, parentheses, comparisons (< > <= >= == !=, 1 or 0),
    // the ternary "a if cond else b" is spelled cond ? a : b, and functions sin cos tan asin acos atan atan2
    // sqrt abs floor ceil round min max clamp lerp pow exp log sign fract noise.
    public static class DriverExpr
    {
        public static double Evaluate(string text, Func<string, double?> variable)
        {
            var p = new Parser(text, variable);
            double v = p.Ternary();
            p.SkipWs();
            if (p.Pos < text.Length) throw new FormatException($"unexpected '{text[p.Pos]}' at {p.Pos + 1}");
            return v;
        }

        sealed class Parser
        {
            readonly string _s;
            readonly Func<string, double?> _var;
            public int Pos;
            public Parser(string s, Func<string, double?> v) { _s = s; _var = v; }

            public void SkipWs() { while (Pos < _s.Length && char.IsWhiteSpace(_s[Pos])) Pos++; }
            bool Eat(string t)
            {
                SkipWs();
                if (string.CompareOrdinal(_s, Pos, t, 0, t.Length) != 0) return false;
                Pos += t.Length;
                return true;
            }

            public double Ternary()
            {
                double c = Compare();
                if (!Eat("?")) return c;
                double a = Ternary();
                if (!Eat(":")) throw new FormatException("expected ':'");
                double b = Ternary();
                return c != 0 ? a : b;
            }

            double Compare()
            {
                double a = Sum();
                while (true)
                {
                    if (Eat("<=")) a = a <= Sum() ? 1 : 0;
                    else if (Eat(">=")) a = a >= Sum() ? 1 : 0;
                    else if (Eat("==")) a = Math.Abs(a - Sum()) < 1e-9 ? 1 : 0;
                    else if (Eat("!=")) a = Math.Abs(a - Sum()) >= 1e-9 ? 1 : 0;
                    else if (Eat("<")) a = a < Sum() ? 1 : 0;
                    else if (Eat(">")) a = a > Sum() ? 1 : 0;
                    else return a;
                }
            }

            double Sum()
            {
                double a = Product();
                while (true)
                {
                    if (Eat("+")) a += Product();
                    else if (Eat("-")) a -= Product();
                    else return a;
                }
            }

            double Product()
            {
                double a = Unary();
                while (true)
                {
                    if (Eat("*")) a *= Unary();
                    else if (Eat("/")) a /= Unary();
                    else if (Eat("%")) { double b = Unary(); a = b == 0 ? 0 : a - b * Math.Floor(a / b); }
                    else return a;
                }
            }

            double Unary()
            {
                if (Eat("-")) return -Unary();
                if (Eat("+")) return Unary();
                double a = Atom();
                if (Eat("^") || Eat("**")) return Math.Pow(a, Unary());
                return a;
            }

            double Atom()
            {
                SkipWs();
                if (Pos >= _s.Length) throw new FormatException("unexpected end of expression");
                if (Eat("(")) { double v = Ternary(); if (!Eat(")")) throw new FormatException("expected ')'"); return v; }
                char c = _s[Pos];
                if (char.IsDigit(c) || c == '.')
                {
                    int st = Pos;
                    while (Pos < _s.Length && (char.IsDigit(_s[Pos]) || _s[Pos] == '.')) Pos++;
                    if (Pos < _s.Length && (_s[Pos] == 'e' || _s[Pos] == 'E') && Pos + 1 < _s.Length && (char.IsDigit(_s[Pos + 1]) || _s[Pos + 1] is '-' or '+'))
                    {
                        Pos += 2;
                        while (Pos < _s.Length && char.IsDigit(_s[Pos])) Pos++;
                    }
                    return double.Parse(_s[st..Pos], CultureInfo.InvariantCulture);
                }
                if (char.IsLetter(c) || c == '_')
                {
                    int st = Pos;
                    // names may contain dots (Cube.loc.x, Sphere.001.rot.z)
                    while (Pos < _s.Length && (char.IsLetterOrDigit(_s[Pos]) || _s[Pos] is '_' or '.')) Pos++;
                    string name = _s[st..Pos];
                    if (Eat("("))
                    {
                        var args = new List<double>();
                        if (!Eat(")"))
                        {
                            do args.Add(Ternary()); while (Eat(","));
                            if (!Eat(")")) throw new FormatException("expected ')'");
                        }
                        return Call(name, args);
                    }
                    switch (name)
                    {
                        case "pi": return Math.PI;
                        case "e": return Math.E;
                        case "True" or "true": return 1;
                        case "False" or "false": return 0;
                    }
                    return _var(name) ?? throw new FormatException($"unknown variable '{name}'");
                }
                throw new FormatException($"unexpected '{c}' at {Pos + 1}");
            }

            static double Call(string f, List<double> a)
            {
                double A(int i) => i < a.Count ? a[i] : throw new FormatException($"{f}() needs {i + 1} argument(s)");
                return f switch
                {
                    "sin" => Math.Sin(A(0)), "cos" => Math.Cos(A(0)), "tan" => Math.Tan(A(0)),
                    "asin" => Math.Asin(A(0)), "acos" => Math.Acos(A(0)), "atan" => Math.Atan(A(0)), "atan2" => Math.Atan2(A(0), A(1)),
                    "sqrt" => Math.Sqrt(A(0)), "abs" => Math.Abs(A(0)), "floor" => Math.Floor(A(0)), "ceil" => Math.Ceiling(A(0)),
                    "round" => Math.Round(A(0)), "sign" => Math.Sign(A(0)), "fract" => A(0) - Math.Floor(A(0)),
                    "exp" => Math.Exp(A(0)), "log" => a.Count > 1 ? Math.Log(A(0), A(1)) : Math.Log(A(0)), "pow" => Math.Pow(A(0), A(1)),
                    "min" => a.Count > 0 ? a.Min() : throw new FormatException("min() needs arguments"),
                    "max" => a.Count > 0 ? a.Max() : throw new FormatException("max() needs arguments"),
                    "clamp" => Math.Clamp(A(0), a.Count > 1 ? A(1) : 0, a.Count > 2 ? A(2) : 1),
                    "lerp" => A(0) + (A(1) - A(0)) * A(2),
                    "radians" => A(0) * Math.PI / 180, "degrees" => A(0) * 180 / Math.PI,
                    "noise" => Noise(A(0)),
                    _ => throw new FormatException($"unknown function '{f}'"),
                };
            }

            // smooth 1D value noise in -1..1
            static double Noise(double x)
            {
                static double H(double i) { double s = Math.Sin(i * 127.1 + 311.7) * 43758.5453; return (s - Math.Floor(s)) * 2 - 1; }
                double i0 = Math.Floor(x), f = x - i0, u = f * f * (3 - 2 * f);
                return H(i0) + (H(i0 + 1) - H(i0)) * u;
            }
        }
    }
}
