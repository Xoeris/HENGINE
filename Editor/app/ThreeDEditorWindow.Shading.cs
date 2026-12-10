using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Core;

namespace HENGINE;

// Viewport shading (Solid / Shaded / Material / Rendered) is remembered: projects save the mode they were in,
// and new scenes open in the last mode used. Rendered path-traces continuously, so saving or closing in it
// asks first: a project that reopens in Rendered keeps the GPU busy from the moment it loads.
public partial class ThreeDEditorWindow
{
    private bool _restoringShading;
    private bool _closeConfirmed;

    private string CurrentShading =>
        BtnModeRendered?.IsChecked == true ? "rendered" :
        BtnModeMaterial?.IsChecked == true ? "material" :
        BtnModeUnshaded?.IsChecked == true ? "solid" : "shaded";

    private void SetShading(string mode)
    {
        var b = mode switch { "rendered" => BtnModeRendered, "material" => BtnModeMaterial, "solid" => BtnModeUnshaded, _ => BtnModeShaded };
        if (b != null && b.IsChecked != true) b.IsChecked = true;   // RenderMode_CheckedChanged tells the engine
    }

    private void RestoreLastShading()
    {
        _restoringShading = true;
        try { SetShading(EngineSettings.GetString(EngineSettings.LastShading, "shaded")); }
        finally { _restoringShading = false; }
    }

    // Closing while in Rendered: the next session would start path tracing straight away.
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closeConfirmed || e.Cancel || CurrentShading != "rendered") return;
        e.Cancel = true;
        var choice = await RenderedModeWarning("exit");
        if (choice == null) return;                                                   // stay open
        if (choice == false) EngineSettings.Set(EngineSettings.LastShading, "shaded"); // next session starts in Shaded
        _closeConfirmed = true;
        Close();
    }

    // true = keep Rendered, false = use Shaded instead, null = cancel. Skipped (true) once the user ticks "don't ask again".
    private async Task<bool?> RenderedModeWarning(string action)
    {
        if (!EngineSettings.GetBool(EngineSettings.WarnRenderedSave, true)) return true;

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock { Text = "The viewport is in Rendered mode", Foreground = new SolidColorBrush(Color.Parse("#FFFFFF")), FontSize = 13, FontWeight = FontWeight.SemiBold });
        body.Children.Add(XoerisDialog.Message(
            (action == "save" ? "This project will reopen in Rendered mode. " : "The next scene you open will start in Rendered mode. ") +
            "Rendered path-traces the scene continuously on your GPU, so it starts working hard as soon as the editor opens: " +
            "your device may lag, heat up, get loud, and drain its battery faster, especially on laptops and big scenes.\n\n" +
            "Shaded is recommended; you can switch to Rendered any time you need it."));
        var dontAsk = new CheckBox { Content = "Don't ask me again", FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#AAAAAA")) };
        body.Children.Add(dontAsk);

        var id = await XoerisDialog.ShowCustomAsync(this, action == "save" ? "Save in Rendered mode?" : "Exit in Rendered mode?", body, XoerisKind.Warning, null,
            new XoerisButton("Cancel", "cancel", XoerisButtonStyle.Inactive, IsCancel: true),
            new XoerisButton(action == "save" ? "Save in Rendered" : "Exit in Rendered", "rendered", XoerisButtonStyle.Inactive),
            new XoerisButton(action == "save" ? "Save in Shaded" : "Exit, next time Shaded", "shaded", XoerisButtonStyle.Primary, IsDefault: true));
        if (id is "rendered" or "shaded" && dontAsk.IsChecked == true) EngineSettings.Set(EngineSettings.WarnRenderedSave, false);
        return id switch { "rendered" => true, "shaded" => false, _ => null };
    }
}
