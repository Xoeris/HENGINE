using System.Collections.Generic;
using System.Text;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HENGINE;

/// <summary>
/// Symbol characters (play / pause / key diamonds / chevrons / mode marks ...) are drawn as SVG icons, never as font glyphs:
/// which of them a font has differs per machine, and a missing one shows as an empty box or as mojibake. The icons are
/// resources/svg/xoeris_*.svg; one table maps each symbol to its file, so code can keep passing the symbol it means.
///   Glyph.Icon("play", 12)           an icon by name
///   Glyph.Set(icon, "⏸")        swap an icon to the one for a symbol (play / pause toggles, chevrons)
///   Glyph.Content("▶ Play")     Button / CheckBox content: symbols become icons, the rest stays text
/// </summary>
public static class Glyph
{
    private static readonly Dictionary<int, string> Table = new()
    {
        [0x25B6] = "play",          // ▶
        [0x23F8] = "pause",         // ⏸
        [0x275A] = "pause",         // ❚  (a pair of them is one pause icon)
        [0x25A0] = "stop",          // ■
        [0x25CF] = "record",        // ●
        [0x23FA] = "record",        // ⏺
        [0x25C6] = "key",           // ◆
        [0x25C7] = "key_empty",     // ◇
        [0x25C0] = "play_back",     // ◀
        [0x25C2] = "play_back",     // ◂
        [0x25B2] = "triangle_up",   // ▲
        [0x25BC] = "triangle_down", // ▼
        [0x2715] = "window_close",  // ✕
        [0x25B8] = "chevron_right", // ▸
        [0x25BE] = "chevron_down",  // ▾
        [0x2303] = "chevron_up",    // ⌃
        [0x2304] = "chevron_down",  // ⌄
        [0x23EE] = "skip_back",     // ⏮
        [0x23ED] = "skip_forward",  // ⏭
        [0x270E] = "pencil",        // ✎
        [0x232B] = "eraser",        // ⌫
        [0x1F512] = "lock",         // 🔒
        [0x2014] = "window_minimize", // —  (Set only: an em dash inside text stays a dash)
        [0x25A1] = "window_maximize", // □  (Set only)
        [0x25A3] = "mode_object",   // ▣
        [0x2B1A] = "mode_edit",     // ⬚
        [0x25D0] = "mode_vertex",   // ◐
        [0x25A4] = "mode_weight",   // ▤
        [0x25A6] = "mode_texture",  // ▦
    };

    // the Hub compiles this file too, with its own resource assembly: resolve through the icon's own assembly
    private static string Uri(string name) =>
        "avares://" + typeof(SvgIcon).Assembly.GetName().Name + "/resources/svg/xoeris_" + name + ".svg";

    public static SvgIcon Icon(string name, double size = 12, IBrush? foreground = null)
    {
        var icon = new SvgIcon { Source = Uri(name), Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        if (foreground != null) icon.Foreground = foreground;
        return icon;
    }

    /// <summary>Points an existing icon at the one for this symbol (e.g. play -> pause).</summary>
    public static void Set(SvgIcon? icon, string symbol)
    {
        if (icon == null || symbol.Length == 0) return;
        if (Table.TryGetValue(char.ConvertToUtf32(symbol, 0), out var name)) icon.Source = Uri(name);
    }

    /// <summary>
    /// Content for a Button / CheckBox: every symbol in the text becomes an icon, everything else stays text, side by side.
    /// Text without symbols comes back unchanged (a string), so it can replace Content = text directly.
    /// </summary>
    public static object Content(string text, double size = 12)
    {
        var parts = new List<Control>();
        var run = new StringBuilder();
        bool any = false;

        void Flush()
        {
            var t = run.ToString().Trim();
            run.Clear();
            if (t.Length > 0) parts.Add(new TextBlock { Text = t, VerticalAlignment = VerticalAlignment.Center });
        }

        for (int i = 0; i < text.Length;)
        {
            int cp = char.ConvertToUtf32(text, i);
            int len = char.IsSurrogatePair(text, i) ? 2 : 1;
            if (cp != 0x2014 && cp != 0x25A1 && Table.TryGetValue(cp, out var name))
            {
                if (cp == 0x275A && i + len < text.Length && text[i + len] == '❚') len++;   // ❚❚ -> one pause icon
                Flush();
                parts.Add(Icon(name, size));
                any = true;
            }
            else run.Append(text, i, len);
            i += len;
        }
        if (!any) return text;
        Flush();
        if (parts.Count == 1) return parts[0];

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var p in parts) row.Children.Add(p);
        return row;
    }
}
