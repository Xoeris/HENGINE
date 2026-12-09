using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;

namespace HENGINE;

// Inspector look (flat dark cards, Title Case sections with +/- on the right, soft rounded fields, one number-well
// look for every slider). The templates and field styles are in ThreeDEditorWindow.axaml; the panels' XAML and the
// code that builds their rows carry upper-case titles and inline colours, so every control that shows up in an
// inspector panel - at startup and whenever a tab rebuilds its rows - is normalised once, here.
public partial class ThreeDEditorWindow
{
    private static readonly string[] InspectorPanelNames = { "MeshInspectorPanel", "CameraInspectorPanel", "LightObjPanel", "LightInspectorPanel", "SkyObjPanel", "WeatherObjPanel" };
    private static readonly HashSet<string> KeepUpper = new(StringComparer.OrdinalIgnoreCase)
        { "UV", "IK", "HDRI", "PBR", "LOD", "SSS", "GPU", "CPU", "FPS", "AO", "HDR", "3D", "2D", "VR", "FOV", "DOF", "NLA", "GLB", "FBX", "OBJ", "STL", "PLY", "SDF", "BVH", "RGB", "XYZ", "ID", "PX", "MP4", "PNG", "EXR", "JPG" };

    internal static string TitleCase(string s)
    {
        var sb = new StringBuilder();
        foreach (var word in s.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            bool keep = word.Any(char.IsLower) || word.Any(char.IsDigit) || KeepUpper.Contains(word.Trim('(', ')', ':', ','));
            sb.Append(keep ? word : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(word.ToLowerInvariant())).Append(' ');
        }
        return sb.ToString().TrimEnd();
    }

    private const double InspectorScale = 0.85;   // inspector UI scale: 1.0 = the window's DPI

    private void ApplyInspectorTheme()
    {
        foreach (var name in InspectorPanelNames)
            if (this.FindControl<ScrollViewer>(name) is { } sv) ThemeInspector(sv);
    }

    private static readonly Color InspLabelFg = Color.Parse("#F0F0F5"), Accent = Color.Parse("#FFC94A");
    private static readonly HashSet<Color> InspNavy = new()
    {
        Color.Parse("#0E0E1A"), Color.Parse("#0C0C14"), Color.Parse("#08080F"), Color.Parse("#121220"), Color.Parse("#14141E"),
        Color.Parse("#0A0A0F"), Color.Parse("#10101A"), Color.Parse("#0D0D16"), Color.Parse("#16161F"),
    };
    private static readonly ConditionalWeakTable<Control, object> InspThemed = new();

    private void ThemeInspector(ScrollViewer sv)
    {
        sv.Classes.Add("inspector");
        // Inspector-only UI scale (the rest of the window keeps its DPI): the content is laid out smaller, not clipped.
        if (sv.Content is Control content && content.Parent is not LayoutTransformControl)
        {
            sv.Content = null;
            sv.Content = new LayoutTransformControl { LayoutTransform = new ScaleTransform(InspectorScale, InspectorScale), Child = content };
        }
        sv.Background = new SolidColorBrush(Color.Parse("#1B1B1D"));

        // sliders: a slim rounded track, soft accent fill, small white thumb
        sv.Resources["SliderTrackFill"] = new SolidColorBrush(Color.Parse("#2E2E32"));
        sv.Resources["SliderTrackFillPointerOver"] = new SolidColorBrush(Color.Parse("#38383D"));
        sv.Resources["SliderTrackValueFill"] = new SolidColorBrush(Accent);
        sv.Resources["SliderTrackValueFillPointerOver"] = new SolidColorBrush(Accent);
        sv.Resources["SliderThumbBackground"] = Brushes.White;
        sv.Resources["SliderThumbBackgroundPointerOver"] = Brushes.White;
        sv.Resources["SliderThumbBackgroundPressed"] = new SolidColorBrush(Color.Parse("#FFE9A8"));
        sv.Resources["SliderTrackThemeHeight"] = 4.0;

        ThemeNow(sv);
        // rows are rebuilt at runtime (tab switches, selection changes): theme whatever new controls appear
        bool pending = false;
        sv.LayoutUpdated += (_, _) =>
        {
            if (pending) return;
            pending = true;
            DispatcherTimer.RunOnce(() => { pending = false; ThemeNow(sv); }, TimeSpan.FromMilliseconds(120));   // throttled: layout passes can be frequent
        };
    }

    private void ThemeNow(ScrollViewer sv)
    {
        var label = new SolidColorBrush(Color.Parse("#A4A4AD"));
        foreach (var c in sv.GetLogicalDescendants().OfType<Control>().ToList())
        {
            if (InspThemed.TryGetValue(c, out _)) continue;
            InspThemed.Add(c, c);
            ThemeControl(c, label);
        }
    }

    private static void ThemeControl(Control c, IBrush label)
    {
        switch (c)
        {
            case Expander { Header: TextBlock h } ex when ex.Classes.Contains("inspectorSection"):
                h.Text = TitleCase(h.Text ?? "");
                h.Foreground = new SolidColorBrush(Color.Parse("#F2F2F4")); h.FontSize = 13; h.FontWeight = FontWeight.SemiBold; h.LetterSpacing = 0;
                break;
            case XimeProgressBar pb when pb.ProgressStyle == XimeProgressStyle.Pill:
                pb.Height = double.NaN; pb.MinHeight = 30;   // the well look is 30px tall, like every other field
                break;
            case TextBox tb when !tb.Classes.Contains("bare"):
                tb.ClearValue(TemplatedControl.BackgroundProperty); tb.ClearValue(TemplatedControl.BorderBrushProperty);
                break;
            case ComboBox or NumericUpDown:
                ((TemplatedControl)c).ClearValue(TemplatedControl.BackgroundProperty);
                ((TemplatedControl)c).ClearValue(TemplatedControl.BorderBrushProperty);
                c.ClearValue(Layoutable.HeightProperty); c.MinHeight = 30;
                break;
            case CheckBox cb:
                cb.FontSize = 12; cb.Foreground = new SolidColorBrush(Color.Parse("#E6E6EA")); cb.ClearValue(Layoutable.MinHeightProperty);
                break;
            case Border b when b.Background is ISolidColorBrush { Color: var col } && InspNavy.Contains(col) && b.Child != null:
                // the dark navy cards of the old design: a flat soft card
                b.Background = new SolidColorBrush(Color.Parse("#222226")); b.CornerRadius = new CornerRadius(10); b.BorderThickness = new Thickness(0);
                if (b.Padding == default) b.Padding = new Thickness(10, 8);
                break;
            case Border b when b.BorderBrush is ISolidColorBrush { Color: var bc } && InspNavy.Contains(bc) && b.Child != null:
                b.BorderBrush = new SolidColorBrush(Color.Parse("#2A2A2E"));
                break;
            case TextBlock t when t.FontSize <= 10.5 && t.FontWeight >= FontWeight.Bold && t.Foreground is ISolidColorBrush { Color: var yc } && yc == Accent:
                t.Text = TitleCase(t.Text ?? ""); t.Foreground = new SolidColorBrush(Color.Parse("#F2F2F4")); t.FontSize = 12; t.FontWeight = FontWeight.SemiBold;   // sub-headings
                break;
            case TextBlock t when t.FontWeight == FontWeight.Bold && Math.Abs(t.FontSize - 12) < 0.1 && t.Foreground is ISolidColorBrush:
                t.FontSize = 16; t.FontWeight = FontWeight.SemiBold; t.Text = TitleCase(t.Text ?? "");   // the object's name card
                break;
            case TextBlock t when t.FontWeight >= FontWeight.Bold && t.FontSize <= 10.5 && t.Foreground is ISolidColorBrush { Color: var fc } && fc == InspLabelFg:
                t.FontSize = 11.5; t.FontWeight = FontWeight.Normal; t.Foreground = label;   // field labels
                break;
            case TextBlock t when t.FontSize is > 0 and < 11 && t.FontWeight < FontWeight.SemiBold && t.Foreground is ISolidColorBrush { Color: var hc } && hc != Accent && (t.Name == null || !t.Name.StartsWith("Txt", StringComparison.Ordinal)):
                t.FontSize = 11;   // hints and values: nothing smaller than 11
                break;
        }
    }
}
