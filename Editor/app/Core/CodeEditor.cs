using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;

namespace HENGINE;

/// <summary>
/// The GAME Mode script editor: a drawn code editor (not a TextBox) in HIDE's dark editor look.
/// C-family highlighting (C#, C++, Java scripts), line-number gutter, current-line band, caret / selection, auto-indent, block indent /
/// outdent, Ctrl+/ comments, undo / redo, clipboard, mouse selection and wheel scrolling.
/// Text / CaretIndex / IsReadOnly / TextChanged match the old TextBox so the script code did not change.
/// </summary>
public sealed class CodeEditor : Control
{
    // ── look (HIDE / Dark+) ──
    private static readonly IBrush Bg = new SolidColorBrush(Color.Parse("#1E1E1E"));
    private static readonly IBrush GutterBg = new SolidColorBrush(Color.Parse("#1E1E1E"));
    private static readonly IBrush LineNo = new SolidColorBrush(Color.Parse("#6E7681"));
    private static readonly IBrush LineNoActive = new SolidColorBrush(Color.Parse("#CCCCCC"));
    private static readonly IBrush CurrentLine = new SolidColorBrush(Color.Parse("#282828"));
    private static readonly IBrush Selection = new SolidColorBrush(Color.Parse("#264F78"));
    private static readonly IBrush Caret = new SolidColorBrush(Color.Parse("#FFC94A"));
    private static readonly IBrush Plain = new SolidColorBrush(Color.Parse("#D4D4D4"));
    private static readonly IBrush Keyword = new SolidColorBrush(Color.Parse("#C586C0"));
    private static readonly IBrush KeywordDef = new SolidColorBrush(Color.Parse("#569CD6"));
    private static readonly IBrush Str = new SolidColorBrush(Color.Parse("#CE9178"));
    private static readonly IBrush Num = new SolidColorBrush(Color.Parse("#B5CEA8"));
    private static readonly IBrush Comment = new SolidColorBrush(Color.Parse("#6A9955"));
    private static readonly IBrush Func = new SolidColorBrush(Color.Parse("#DCDCAA"));
    private static readonly IBrush Self = new SolidColorBrush(Color.Parse("#9CDCFE"));
    private static readonly IBrush Builtin = new SolidColorBrush(Color.Parse("#4EC9B0"));
    private static readonly IBrush Guide = new SolidColorBrush(Color.Parse("#404040"));

    // control flow and statements (purple)
    private static readonly HashSet<string> Keywords = new()
    {
        "if", "else", "for", "foreach", "while", "do", "switch", "case", "default", "break", "continue", "return", "goto", "try", "catch",
        "finally", "throw", "throws", "new", "using", "import", "package", "namespace", "in", "is", "as", "await", "async", "yield",
        "lock", "delete", "typeof", "sizeof", "instanceof", "assert",
    };
    // declarations, modifiers, types and literals (blue)
    private static readonly HashSet<string> DefKeywords = new()
    {
        "class", "struct", "interface", "enum", "record", "public", "private", "protected", "internal", "static", "const", "readonly", "final",
        "virtual", "override", "abstract", "sealed", "extends", "implements", "partial", "unsafe", "volatile", "synchronized", "template", "typename",
        "void", "int", "uint", "long", "ulong", "short", "byte", "sbyte", "float", "double", "decimal", "bool", "boolean", "char", "string",
        "var", "auto", "object", "out", "ref", "params", "get", "set", "operator", "explicit", "implicit", "using",
        "true", "false", "null", "nullptr", "this", "base", "super",
    };
    private static readonly HashSet<string> Builtins = new()
    {
        "Behaviour", "GameObject", "Vec3", "Input", "Time", "Vfx", "Debug", "Log", "Math", "MathF", "Console", "String", "List", "Dictionary",
        "Random", "System", "Linq", "Object", "Integer", "Float", "Double", "Boolean", "ArrayList", "HashMap", "Exception", "std", "vector",
        "string_view", "hz",
    };

    private readonly Typeface _face = new("Cascadia Mono, Consolas, Courier New, monospace");
    private double FontSize = 13, LineH = 19;
    private const double PadX = 10, PadTop = 6;

    // ── text zoom: Ctrl+wheel / Ctrl+Up / Ctrl+Down / Ctrl+0, separate from the window's UI scale ──
    public const double DefaultFontSize = 6.5, MinFontSize = 2.6, MaxFontSize = 26;   // 100% = the old 50%; zoom 40% - 400%
    public event Action<double>? FontSizeChanged;
    public double CodeFontSize
    {
        get => FontSize;
        set
        {
            double v = Math.Clamp(value, MinFontSize, MaxFontSize);
            if (Math.Abs(v - FontSize) < 0.01) return;
            FontSize = v;
            LineH = Math.Max(4, Math.Round(v * 1.45));
            var probe = new FormattedText("MMMMMMMMMM", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _face, FontSize, Plain);
            _charW = probe.WidthIncludingTrailingWhitespace / 10.0;
            RebuildWrap();
            ClampScroll(); ScrollToCaret(); InvalidateVisual();
            FontSizeChanged?.Invoke(FontSize);
        }
    }
    public void Zoom(int steps) => CodeFontSize = DefaultFontSize * Math.Round(FontSize / DefaultFontSize + steps * 0.1, 1);   // 10% steps
    private const int IndentSize = 4;
    private double _charW = 7.8;

    // ── word wrap (HIDE style, Alt+Z): long logical lines fold into visual rows ──
    private bool _wrap = true;
    private readonly List<int> _wrapFirst = new();   // first visual row of each logical line
    private int _wrapTotal;
    public event EventHandler? WordWrapChanged;

    public bool WordWrap
    {
        get => _wrap;
        set
        {
            if (value == _wrap) return;
            _wrap = value;
            _scroll = new Vector(0, _scroll.Y);   // horizontal offset is meaningless wrapped
            RebuildWrap();
            ClampScroll();
            ScrollToCaret();
            InvalidateVisual();
            WordWrapChanged?.Invoke(this, EventArgs.Empty);
        }
    }
    public void ToggleWordWrap() => WordWrap = !WordWrap;

    private string _text = "";
    private readonly List<int> _lineStarts = new() { 0 };
    private int _caret, _anchor;                 // selection = [min(anchor, caret), max)
    private double _preferredX = -1;             // column kept on up / down
    private Vector _scroll;
    private bool _caretOn = true;
    private readonly DispatcherTimer _blink;
    private bool _dragging;
    private readonly List<(string Text, int Caret)> _undo = new(), _redo = new();
    private DateTime _lastEdit;

    public static readonly DirectProperty<CodeEditor, string> TextProperty =
        AvaloniaProperty.RegisterDirect<CodeEditor, string>(nameof(Text), o => o.Text, (o, v) => o.Text = v);
    public static readonly StyledProperty<bool> IsReadOnlyProperty = AvaloniaProperty.Register<CodeEditor, bool>(nameof(IsReadOnly));

    public event EventHandler? TextChanged;
    public event EventHandler? CaretMoved;
    public event EventHandler? ApplyRequested;   // Ctrl+Enter

    public CodeEditor()
    {
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        ClipToBounds = true;
        _blink = new DispatcherTimer(TimeSpan.FromMilliseconds(530), DispatcherPriority.Background, (_, _) => { _caretOn = !_caretOn; InvalidateVisual(); });
        var probe = new FormattedText("MMMMMMMMMM", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _face, FontSize, Plain);
        _charW = probe.WidthIncludingTrailingWhitespace / 10.0;
        GotFocus += (_, _) => { _caretOn = true; _blink.Start(); InvalidateVisual(); };
        LostFocus += (_, _) => { _blink.Stop(); InvalidateVisual(); };
        RebuildWrap();
    }

    public string Text
    {
        get => _text;
        set
        {
            value ??= "";
            value = value.Replace("\r\n", "\n").Replace('\t', ' ');
            if (value == _text) return;
            string old = _text;
            _text = value;
            _undo.Clear(); _redo.Clear();       // a new document (target switched / project loaded)
            _caret = _anchor = Math.Min(_caret, _text.Length);
            RebuildLines();
            RaisePropertyChanged(TextProperty, old, _text);
            TextChanged?.Invoke(this, EventArgs.Empty);
            CaretMoved?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
        }
    }

    public bool IsReadOnly { get => GetValue(IsReadOnlyProperty); set => SetValue(IsReadOnlyProperty, value); }
    public int CaretIndex { get => _caret; set { _caret = _anchor = Math.Clamp(value, 0, _text.Length); ScrollToCaret(); InvalidateVisual(); } }
    public (int Line, int Col) CaretPosition { get { int l = LineOf(_caret); return (l + 1, _caret - _lineStarts[l] + 1); } }

    // ── model ──
    private void RebuildLines()
    {
        _lineStarts.Clear(); _lineStarts.Add(0);
        for (int i = 0; i < _text.Length; i++) if (_text[i] == '\n') _lineStarts.Add(i + 1);
        RebuildWrap();
    }

    // Visual rows per logical line under the current width / wrap mode. Rebuilt on text,
    // font, width and mode changes; scripts are small so a full recompute is cheap.
    private double _arrangedW;

    private int WrapCols
    {
        get
        {
            double w = (_arrangedW > 0 ? _arrangedW : Bounds.Width) - TextX - 8;   // Bounds is still the old size inside ArrangeOverride (0 on first launch)
            return Math.Max(8, (int)(w / _charW));
        }
    }

    private int RowsOf(int l)
    {
        if (!_wrap) return 1;
        int len = LineEnd(l) - LineStart(l);
        return Math.Max(1, (len + WrapCols - 1) / WrapCols);
    }

    private void RebuildWrap()
    {
        _wrapFirst.Clear();
        int v = 0;
        for (int l = 0; l < LineCount; l++)
        {
            _wrapFirst.Add(v);
            v += RowsOf(l);
        }
        _wrapTotal = v;
    }

    private int VRowOf(int index)
    {
        if (_wrapFirst.Count != LineCount) RebuildWrap();
        int l = LineOf(index);
        return _wrapFirst[l] + (_wrap ? (index - LineStart(l)) / WrapCols : 0);
    }

    private int LineFromVRow(int v)
    {
        if (_wrapFirst.Count != LineCount) RebuildWrap();
        int lo = 0, hi = _wrapFirst.Count - 1;
        while (lo < hi) { int mid = (lo + hi + 1) / 2; if (_wrapFirst[mid] <= v) lo = mid; else hi = mid - 1; }
        return lo;
    }

    private int LineCount => _lineStarts.Count;
    private int LineStart(int l) => _lineStarts[l];
    private int LineEnd(int l) => l + 1 < _lineStarts.Count ? _lineStarts[l + 1] - 1 : _text.Length;
    private string LineText(int l) => _text.Substring(LineStart(l), LineEnd(l) - LineStart(l));

    private int LineOf(int index)
    {
        int lo = 0, hi = _lineStarts.Count - 1;
        while (lo < hi) { int mid = (lo + hi + 1) / 2; if (_lineStarts[mid] <= index) lo = mid; else hi = mid - 1; }
        return lo;
    }

    private bool HasSelection => _caret != _anchor;
    private int SelStart => Math.Min(_caret, _anchor);
    private int SelEnd => Math.Max(_caret, _anchor);

    private void Edit(int start, int end, string insert, int caretAfter, bool mergeTyping = false)
    {
        if (IsReadOnly) return;
        bool merge = mergeTyping && (DateTime.UtcNow - _lastEdit).TotalMilliseconds < 800 && _undo.Count > 0;
        if (!merge) _undo.Add((_text, _caret));
        if (_undo.Count > 300) _undo.RemoveAt(0);
        _redo.Clear();
        _lastEdit = DateTime.UtcNow;
        string old = _text;
        _text = _text.Substring(0, start) + insert + _text.Substring(end);
        _caret = _anchor = Math.Clamp(caretAfter, 0, _text.Length);
        _preferredX = -1;
        RebuildLines();
        RaisePropertyChanged(TextProperty, old, _text);
        TextChanged?.Invoke(this, EventArgs.Empty);
        AfterCaretMove();
    }

    private void ReplaceSelection(string s, bool mergeTyping = false) => Edit(SelStart, SelEnd, s, SelStart + s.Length, mergeTyping);

    private void AfterCaretMove()
    {
        _caretOn = true;
        _blink.Stop(); if (IsFocused) _blink.Start();
        ScrollToCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private void MoveCaret(int to, bool extend, bool keepColumn = false)
    {
        _caret = Math.Clamp(to, 0, _text.Length);
        if (!extend) _anchor = _caret;
        if (!keepColumn) _preferredX = -1;
        AfterCaretMove();
    }

    // ── geometry ──
    private double GutterW => Math.Max(3, LineCount.ToString(CultureInfo.InvariantCulture).Length) * _charW + 26;
    private double TextX => GutterW + PadX;

    private Point PointOf(int index)
    {
        int l = LineOf(index);
        int col = _wrap ? (index - LineStart(l)) % WrapCols : index - LineStart(l);
        return new Point(TextX + col * _charW - _scroll.X, PadTop + VRowOf(index) * LineH - _scroll.Y);
    }

    private int IndexAt(Point p)
    {
        int total = Math.Max(1, _wrapTotal);
        int v = Math.Clamp((int)Math.Floor((p.Y + _scroll.Y - PadTop) / LineH), 0, total - 1);
        int l = LineFromVRow(v);
        int sliceStart = 0, sliceLen = LineEnd(l) - LineStart(l);
        if (_wrap)
        {
            sliceStart = (v - _wrapFirst[l]) * WrapCols;
            sliceLen = Math.Max(0, Math.Min(WrapCols, LineEnd(l) - LineStart(l) - sliceStart));
        }
        int col = (int)Math.Round((p.X + _scroll.X - TextX) / _charW);
        return LineStart(l) + sliceStart + Math.Clamp(col, 0, sliceLen);
    }

    private double ContentW
    {
        get
        {
            if (_wrap) return Math.Max(0, Bounds.Width);   // no horizontal scroll when wrapped
            int max = 0; for (int l = 0; l < LineCount; l++) max = Math.Max(max, LineEnd(l) - LineStart(l)); return TextX + max * _charW + 40;
        }
    }
    private double ContentH => PadTop + (_wrap ? _wrapTotal : LineCount) * LineH + Bounds.Height * 0.5;   // scroll past the end, like the IDE

    private void ClampScroll()
    {
        double maxX = Math.Max(0, ContentW - Bounds.Width), maxY = Math.Max(0, ContentH - Bounds.Height);
        _scroll = new Vector(Math.Clamp(_scroll.X, 0, maxX), Math.Clamp(_scroll.Y, 0, maxY));
    }

    private void ScrollToCaret()
    {
        if (Bounds.Height <= 0) return;
        double y = PadTop + VRowOf(_caret) * LineH;
        double sx = _wrap ? 0 : _scroll.X, sy = _scroll.Y;
        if (y < sy) sy = y - PadTop;
        if (y + LineH > sy + Bounds.Height) sy = y + LineH - Bounds.Height + PadTop;
        if (!_wrap)
        {
            int l = LineOf(_caret);
            double x = TextX + (_caret - LineStart(l)) * _charW;
            if (x - GutterW - PadX < sx) sx = Math.Max(0, x - TextX - 4 * _charW);
            if (x + 2 * _charW > sx + Bounds.Width) sx = x + 2 * _charW - Bounds.Width + 4 * _charW;
        }
        _scroll = new Vector(sx, sy);
        ClampScroll();
    }

    // ── rendering (visual rows when wrapped; the gutter numbers only the first row of each line, like the IDE) ──
    public override void Render(DrawingContext ctx)
    {
        var b = new Rect(Bounds.Size);
        ctx.FillRectangle(Bg, b);
        if (LineCount == 0) return;
        if (_wrapFirst.Count != LineCount) RebuildWrap();
        int total = Math.Max(1, _wrapTotal);
        int first = Math.Max(0, (int)((_scroll.Y - PadTop) / LineH));
        int last = Math.Min(total - 1, (int)((_scroll.Y + b.Height) / LineH) + 1);
        int caretLine = LineOf(_caret);

        using (ctx.PushClip(new Rect(GutterW, 0, Math.Max(0, b.Width - GutterW), b.Height)))
        {
            // current line band (the whole logical line, like the IDE)
            if (!HasSelection)
            {
                int rows = RowsOf(caretLine);
                ctx.FillRectangle(CurrentLine, new Rect(GutterW, PadTop + _wrapFirst[caretLine] * LineH - _scroll.Y, b.Width, rows * LineH));
            }
            // selection
            if (HasSelection)
            {
                int s = SelStart, e = SelEnd, vs = VRowOf(s), ve = VRowOf(e);
                for (int v = Math.Max(vs, first); v <= Math.Min(ve, last); v++)
                {
                    int l = LineFromVRow(v);
                    int rowStart = _wrap ? (v - _wrapFirst[l]) * WrapCols : 0;
                    int rowEnd = rowStart + (_wrap ? Math.Min(WrapCols, Math.Max(0, LineEnd(l) - LineStart(l) - rowStart)) : LineEnd(l) - LineStart(l));
                    int a = Math.Max(s, LineStart(l) + rowStart), z = Math.Min(e, LineStart(l) + rowEnd);
                    double x0 = TextX + (a - LineStart(l) - rowStart) * _charW - _scroll.X;
                    double x1 = TextX + (z - LineStart(l) - rowStart) * _charW - _scroll.X + (v != ve ? _charW * 0.6 : 0);
                    ctx.FillRectangle(Selection, new Rect(x0, PadTop + v * LineH - _scroll.Y, Math.Max(1, x1 - x0), LineH));
                }
            }
            // text + indent guides (guides only on each line's first row)
            for (int v = first; v <= last; v++)
            {
                int l = LineFromVRow(v);
                string line = LineText(l);
                int sliceStart = 0, sliceLen = line.Length;
                if (_wrap)
                {
                    sliceStart = (v - _wrapFirst[l]) * WrapCols;
                    sliceLen = Math.Max(0, Math.Min(WrapCols, line.Length - sliceStart));
                }
                double y = PadTop + v * LineH - _scroll.Y;
                if (v == _wrapFirst[l])
                {
                    int indent = 0; while (indent < line.Length && line[indent] == ' ') indent++;
                    for (int g = IndentSize; g < indent || (line.Length == 0 && g < GuideFor(l)); g += IndentSize)
                        ctx.FillRectangle(Guide, new Rect(TextX + g * _charW - _scroll.X - IndentSize * _charW + 0.5, y, 1, LineH));
                }
                if (sliceLen == 0) continue;
                string slice = line.Substring(sliceStart, sliceLen);
                var ft = new FormattedText(slice, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _face, FontSize, Plain);
                foreach (var (start, len, brush) in Tokenize(line))
                {
                    int a = Math.Max(start, sliceStart), z = Math.Min(start + len, sliceStart + sliceLen);
                    if (z > a) ft.SetForegroundBrush(brush, a - sliceStart, z - a);
                }
                ctx.DrawText(ft, new Point(TextX - _scroll.X, y + (LineH - ft.Height) / 2));
            }
            // caret
            if (IsFocused && _caretOn && !IsReadOnly)
            {
                var p = PointOf(_caret);
                ctx.FillRectangle(Caret, new Rect(Math.Round(p.X), p.Y + 1, 2, LineH - 2));
            }
        }

        // gutter
        ctx.FillRectangle(GutterBg, new Rect(0, 0, GutterW, b.Height));
        for (int v = first; v <= last; v++)
        {
            int l = LineFromVRow(v);
            if (v != _wrapFirst[l]) continue;   // continuation rows stay numberless, like the IDE
            var n = new FormattedText((l + 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _face, FontSize,
                                      l == caretLine ? LineNoActive : LineNo);
            ctx.DrawText(n, new Point(GutterW - 14 - n.Width, PadTop + v * LineH - _scroll.Y + (LineH - n.Height) / 2));
        }
    }

    // empty lines inside a block keep the guides of the block around them
    private int GuideFor(int l)
    {
        int Ind(int k) { string t = LineText(k); int i = 0; while (i < t.Length && t[i] == ' ') i++; return t.Trim().Length == 0 ? -1 : i; }
        int up = -1, down = -1;
        for (int k = l - 1; k >= 0 && up < 0; k--) up = Ind(k);
        for (int k = l + 1; k < LineCount && down < 0; k++) down = Ind(k);
        return Math.Min(Math.Max(up, 0), Math.Max(down, 0));
    }

    private static IEnumerable<(int, int, IBrush)> Tokenize(string line)
    {
        int i = 0, n = line.Length;
        string prevWord = "";
        while (i < n)
        {
            char c = line[i];
            if (c == '/' && i + 1 < n && line[i + 1] == '/') { yield return (i, n - i, Comment); yield break; }
            if (c == '/' && i + 1 < n && line[i + 1] == '*')
            {   // block comment: to its end on this line, else to the end of the line (a comment spanning lines colours each line that starts it or a leading * )
                int e2 = line.IndexOf("*/", i + 2, StringComparison.Ordinal);
                int end = e2 < 0 ? n : e2 + 2;
                yield return (i, end - i, Comment);
                i = end;
                continue;
            }
            if (i == 0 && c == '*' && line.TrimStart().StartsWith("*")) { yield return (0, n, Comment); yield break; }
            if (c == '#' && line.TrimStart().StartsWith("#")) { yield return (i, n - i, KeywordDef); yield break; }   // #include, #pragma
            if (c == '"' || c == '\'')
            {
                int s = i++;
                while (i < n && line[i] != c) { if (line[i] == '\\') i++; i++; }
                i = Math.Min(n, i + 1);
                yield return (s, i - s, Str);
                continue;
            }
            if (char.IsDigit(c) || (c == '.' && i + 1 < n && char.IsDigit(line[i + 1])))
            {
                int s = i;
                while (i < n && (char.IsLetterOrDigit(line[i]) || line[i] == '.' || line[i] == '_')) i++;
                yield return (s, i - s, Num);
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                int s = i;
                while (i < n && (char.IsLetterOrDigit(line[i]) || line[i] == '_')) i++;
                string w = line.Substring(s, i - s);
                int k = i; while (k < n && line[k] == ' ') k++;
                bool call = k < n && line[k] == '(';
                IBrush? br = Keywords.Contains(w) ? Keyword
                           : DefKeywords.Contains(w) && w is not ("this" or "base" or "super") ? KeywordDef
                           : w is "this" or "base" or "super" ? Self
                           : prevWord is "class" or "struct" or "interface" or "enum" or "record" ? Func
                           : Builtins.Contains(w) ? Builtin
                           : call ? Func : null;
                if (br != null) yield return (s, i - s, br);
                prevWord = w;
                continue;
            }
            i++;
        }
    }

    // ── focus / pointer ──

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        var p = e.GetPosition(this);
        if (p.X < GutterW)
        {   // gutter click: the whole line
            int l = LineOf(IndexAt(new Point(GutterW + 1, p.Y)));
            _anchor = LineStart(l);
            MoveCaret(l + 1 < LineCount ? LineStart(l + 1) : LineEnd(l), extend: true);
        }
        else if (e.ClickCount == 2) SelectWordAt(IndexAt(p));
        else if (e.ClickCount >= 3) { int l = LineOf(IndexAt(p)); _anchor = LineStart(l); MoveCaret(LineEnd(l), extend: true); }
        else MoveCaret(IndexAt(p), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        _dragging = e.ClickCount == 1;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        MoveCaret(IndexAt(e.GetPosition(this)), extend: true);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
        e.Pointer.Capture(null);
    }

    private double _zoomAccum;

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            _zoomAccum += e.Delta.Y;   // touchpads send fractions of a notch
            while (_zoomAccum >= 1) { _zoomAccum -= 1; Zoom(1); }
            while (_zoomAccum <= -1) { _zoomAccum += 1; Zoom(-1); }
            e.Handled = true;
            return;
        }
        bool horiz = e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y);
        double d = (horiz ? (e.Delta.X != 0 ? e.Delta.X : e.Delta.Y) : e.Delta.Y) * LineH * 3;
        _scroll = horiz ? new Vector(_scroll.X - d, _scroll.Y) : new Vector(_scroll.X, _scroll.Y - d);
        ClampScroll();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override Size ArrangeOverride(Size finalSize) { var r = base.ArrangeOverride(finalSize); _arrangedW = finalSize.Width; RebuildWrap(); ClampScroll(); InvalidateVisual(); return r; }

    private void SelectWordAt(int i)
    {
        static bool W(char ch) => char.IsLetterOrDigit(ch) || ch == '_';
        int s = i, e = i;
        while (s > 0 && W(_text[s - 1])) s--;
        while (e < _text.Length && W(_text[e])) e++;
        _anchor = s;
        MoveCaret(e, extend: true);
    }

    // ── keyboard ──
    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (IsReadOnly || string.IsNullOrEmpty(e.Text)) return;
        string t = e.Text.Replace("\r", "").Replace("\t", new string(' ', IndentSize));
        if (t.Length == 0 || char.IsControl(t[0]) && t != "\n") return;
        // closing brackets / quotes step over the one auto-inserted
        if (t.Length == 1 && !HasSelection && _caret < _text.Length && _text[_caret] == t[0] && t[0] is ')' or ']' or '}' or '"' or '\'')
        { MoveCaret(_caret + 1, false); e.Handled = true; return; }
        string pair = t switch { "(" => ")", "[" => "]", "{" => "}", _ => "" };
        if (pair.Length > 0 && !HasSelection) Edit(_caret, _caret, t + pair, _caret + 1, mergeTyping: true);
        else ReplaceSelection(t, mergeTyping: t != " ");
        e.Handled = true;
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        int l = LineOf(_caret);
        switch (e.Key)
        {
            case Key.Left:
                if (HasSelection && !shift) MoveCaret(SelStart, false);
                else MoveCaret(ctrl ? WordLeft(_caret) : _caret - 1, shift);
                break;
            case Key.Right:
                if (HasSelection && !shift) MoveCaret(SelEnd, false);
                else MoveCaret(ctrl ? WordRight(_caret) : _caret + 1, shift);
                break;
            case Key.Up when ctrl && !shift: Zoom(-1); break;     // Ctrl+Down zooms in, Ctrl+Up out
            case Key.Down when ctrl && !shift: Zoom(1); break;
            case Key.D0 or Key.NumPad0 when ctrl: CodeFontSize = DefaultFontSize; break;
            case Key.Up: MoveVertical(-1, shift); break;
            case Key.Down: MoveVertical(1, shift); break;
            case Key.PageUp: MoveVertical(-Math.Max(1, (int)(Bounds.Height / LineH) - 1), shift); break;
            case Key.PageDown: MoveVertical(Math.Max(1, (int)(Bounds.Height / LineH) - 1), shift); break;
            case Key.Home:
                if (ctrl) { MoveCaret(0, shift); break; }
                {   // smart home: first non-space, then column 0
                    int ls = LineStart(l), fn = ls; while (fn < LineEnd(l) && _text[fn] == ' ') fn++;
                    MoveCaret(_caret == fn ? ls : fn, shift);
                }
                break;
            case Key.End: MoveCaret(ctrl ? _text.Length : LineEnd(l), shift); break;
            case Key.Enter when ctrl: ApplyRequested?.Invoke(this, EventArgs.Empty); break;
            case Key.Enter:
                {
                    string before = _text.Substring(LineStart(l), _caret - LineStart(l));
                    int ind = 0; while (ind < before.Length && before[ind] == ' ') ind++;
                    string trimmed = before.Trim();
                    bool deeper = trimmed.EndsWith('{') || (trimmed.EndsWith(':') && (trimmed.StartsWith("case ") || trimmed.StartsWith("default")));
                    string indent = new(' ', ind + (deeper ? IndentSize : 0));
                    // between brackets: the closer goes on its own line
                    if (!HasSelection && _caret > 0 && _caret < _text.Length && "([{".IndexOf(_text[_caret - 1]) >= 0 && ")]}".IndexOf(_text[_caret]) >= 0)
                    {
                        string inner = new(' ', ind + IndentSize);
                        Edit(_caret, _caret, "\n" + inner + "\n" + new string(' ', ind), _caret + 1 + inner.Length);
                    }
                    else ReplaceSelection("\n" + indent);
                }
                break;
            case Key.Tab:
                if (shift || (HasSelection && LineOf(SelStart) != LineOf(SelEnd))) IndentLines(shift ? -1 : 1);
                else { int col = _caret - LineStart(l); ReplaceSelection(new string(' ', IndentSize - col % IndentSize)); }
                break;
            case Key.Back:
                if (HasSelection) ReplaceSelection("");
                else if (ctrl) Edit(WordLeft(_caret), _caret, "", WordLeft(_caret));
                else if (_caret > 0)
                {
                    int col = _caret - LineStart(l);
                    string head = _text.Substring(LineStart(l), col);
                    if (col > 0 && head.Trim().Length == 0)   // in the indent: back one indent level
                    {
                        int to = LineStart(l) + (col - 1) / IndentSize * IndentSize;
                        Edit(to, _caret, "", to);
                    }
                    else if (_caret < _text.Length && "([{\"'".IndexOf(_text[_caret - 1]) >= 0 && _text[_caret] == Closer(_text[_caret - 1]))
                        Edit(_caret - 1, _caret + 1, "", _caret - 1);   // an empty pair goes together
                    else Edit(_caret - 1, _caret, "", _caret - 1, mergeTyping: true);
                }
                break;
            case Key.Delete:
                if (HasSelection) ReplaceSelection("");
                else if (_caret < _text.Length) Edit(_caret, ctrl ? WordRight(_caret) : _caret + 1, "", _caret);
                break;
            case Key.A when ctrl: _anchor = 0; MoveCaret(_text.Length, true); break;
            case Key.C when ctrl: await CopyAsync(); break;
            case Key.X when ctrl: if (await CopyAsync()) { if (HasSelection) ReplaceSelection(""); else CutLine(l); } break;
            case Key.V when ctrl: await PasteAsync(); break;
            case Key.Z when ctrl && !shift: Undo(); break;
            case Key.Y when ctrl: Redo(); break;
            case Key.Z when ctrl && shift: Redo(); break;
            case Key.D when ctrl: DuplicateLine(); break;
            case Key.Oem2 when ctrl: ToggleComment(); break;   // Ctrl+/
            case Key.Z when e.KeyModifiers == KeyModifiers.Alt: ToggleWordWrap(); break;   // Alt+Z, like the IDE
            default: return;
        }
        e.Handled = true;
    }

    private static char Closer(char open) => open switch { '(' => ')', '[' => ']', '{' => '}', _ => open };

    private void MoveVertical(int lines, bool extend)
    {
        // Up/Down (and PageUp/Down) step through visual rows when wrapped, keeping the
        // visual column like the IDE; unwrapped they step logical lines as before.
        int v = VRowOf(_caret);
        if (_preferredX < 0)
        {
            int l0 = LineOf(_caret);
            _preferredX = _wrap ? (_caret - LineStart(l0)) % WrapCols : _caret - LineStart(l0);
        }
        int total = _wrap ? _wrapTotal : LineCount;
        int nv = Math.Clamp(v + lines, 0, Math.Max(0, total - 1));
        int to;
        if (nv == v) to = lines < 0 ? 0 : _text.Length;
        else
        {
            int nl = LineFromVRow(nv);
            int sliceStart = _wrap ? (nv - _wrapFirst[nl]) * WrapCols : 0;
            int sliceLen = _wrap ? Math.Min(WrapCols, Math.Max(0, LineEnd(nl) - LineStart(nl) - sliceStart)) : LineEnd(nl) - LineStart(nl);
            to = LineStart(nl) + sliceStart + Math.Min((int)_preferredX, sliceLen);
        }
        MoveCaret(to, extend, keepColumn: true);
    }

    private int WordLeft(int i)
    {
        while (i > 0 && _text[i - 1] == ' ') i--;
        bool w = i > 0 && (char.IsLetterOrDigit(_text[i - 1]) || _text[i - 1] == '_');
        while (i > 0 && _text[i - 1] != ' ' && _text[i - 1] != '\n' && (char.IsLetterOrDigit(_text[i - 1]) || _text[i - 1] == '_') == w) i--;
        return i == _caret && i > 0 ? i - 1 : i;
    }

    private int WordRight(int i)
    {
        int n = _text.Length;
        if (i < n && _text[i] == '\n') return i + 1;
        bool w = i < n && (char.IsLetterOrDigit(_text[i]) || _text[i] == '_');
        while (i < n && _text[i] != ' ' && _text[i] != '\n' && (char.IsLetterOrDigit(_text[i]) || _text[i] == '_') == w) i++;
        while (i < n && _text[i] == ' ') i++;
        return i;
    }

    private void IndentLines(int dir)
    {
        int l0 = LineOf(SelStart), l1 = LineOf(SelEnd);
        if (l1 > l0 && SelEnd == LineStart(l1)) l1--;   // a selection ending at column 0 leaves that line alone
        var deltas = new int[l1 - l0 + 1];
        var lines = new List<string>();
        for (int l = l0; l <= l1; l++)
        {
            string t = LineText(l);
            if (dir > 0) { lines.Add(new string(' ', IndentSize) + t); deltas[l - l0] = IndentSize; }
            else { int k = 0; while (k < IndentSize && k < t.Length && t[k] == ' ') k++; lines.Add(t.Substring(k)); deltas[l - l0] = -k; }
        }
        // where an index lands: every changed line above it, plus its own line's change (not past its line start)
        int Map(int idx)
        {
            int li = LineOf(idx), shift = 0;
            for (int l = l0; l <= l1 && l < li; l++) shift += deltas[l - l0];
            if (li >= l0 && li <= l1)
            {
                int col = idx - LineStart(li), d = deltas[li - l0];
                shift += dir > 0 ? d : -Math.Min(-d, col);
            }
            return idx + shift;
        }
        int c = Map(_caret), a = Map(_anchor);
        Edit(LineStart(l0), LineEnd(l1), string.Join("\n", lines), 0);
        _caret = Math.Clamp(c, 0, _text.Length);
        _anchor = Math.Clamp(a, 0, _text.Length);
        AfterCaretMove();
    }

    private void ToggleComment()
    {
        int l0 = LineOf(SelStart), l1 = LineOf(SelEnd);
        if (l1 > l0 && SelEnd == LineStart(l1)) l1--;
        bool allCommented = true;
        int minInd = int.MaxValue;
        for (int l = l0; l <= l1; l++)
        {
            string t = LineText(l);
            if (t.Trim().Length == 0) continue;
            minInd = Math.Min(minInd, t.Length - t.TrimStart(' ').Length);
            if (!t.TrimStart(' ').StartsWith("//")) allCommented = false;
        }
        if (minInd == int.MaxValue) return;
        var lines = new List<string>();
        for (int l = l0; l <= l1; l++)
        {
            string t = LineText(l);
            if (t.Trim().Length == 0) { lines.Add(t); continue; }
            if (allCommented)
            {
                int h = t.IndexOf("//", StringComparison.Ordinal);
                t = t.Remove(h, h + 2 < t.Length && t[h + 2] == ' ' ? 3 : 2);
            }
            else t = t.Insert(minInd, "// ");
            lines.Add(t);
        }
        int s = LineStart(l0);
        string joined = string.Join("\n", lines);
        Edit(s, LineEnd(l1), joined, 0);
        _anchor = s;
        _caret = s + joined.Length;
        AfterCaretMove();
    }

    private void DuplicateLine()
    {
        int l = LineOf(_caret), col = _caret - LineStart(l);
        string t = LineText(l);
        Edit(LineEnd(l), LineEnd(l), "\n" + t, LineEnd(l) + 1 + col);
    }

    private void CutLine(int l)
    {
        int s = LineStart(l), e = l + 1 < LineCount ? LineStart(l + 1) : LineEnd(l);
        if (e == s && s > 0) s--;
        Edit(s, e, "", s);
    }

    private async System.Threading.Tasks.Task<bool> CopyAsync()
    {
        var cb = TopLevel.GetTopLevel(this)?.Clipboard;
        if (cb == null) return false;
        string s = HasSelection ? _text.Substring(SelStart, SelEnd - SelStart) : LineText(LineOf(_caret)) + "\n";   // no selection: the line
        await cb.SetTextAsync(s.Replace("\n", Environment.NewLine));
        return true;
    }

    private async System.Threading.Tasks.Task PasteAsync()
    {
        var cb = TopLevel.GetTopLevel(this)?.Clipboard;
        if (cb == null || IsReadOnly) return;
        string? s = await cb.TryGetTextAsync();
        if (string.IsNullOrEmpty(s)) return;
        ReplaceSelection(s.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", new string(' ', IndentSize)));
    }

    public void Undo()
    {
        if (IsReadOnly || _undo.Count == 0) return;
        _redo.Add((_text, _caret));
        var (t, c) = _undo[^1]; _undo.RemoveAt(_undo.Count - 1);
        Restore(t, c);
    }

    public void Redo()
    {
        if (IsReadOnly || _redo.Count == 0) return;
        _undo.Add((_text, _caret));
        var (t, c) = _redo[^1]; _redo.RemoveAt(_redo.Count - 1);
        Restore(t, c);
    }

    private void Restore(string t, int c)
    {
        string old = _text;
        _text = t;
        _caret = _anchor = Math.Clamp(c, 0, _text.Length);
        _lastEdit = DateTime.MinValue;
        RebuildLines();
        RaisePropertyChanged(TextProperty, old, _text);
        TextChanged?.Invoke(this, EventArgs.Empty);
        AfterCaretMove();
    }
}
