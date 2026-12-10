using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HENGINE;

// The interaction mode dropdown (Object / Edit / Sculpt / Vertex Paint / Weight Paint / Texture Paint).
public partial class ThreeDEditorWindow
{
    // ── interaction mode dropdown (Object / Edit / Sculpt / Vertex Paint / Weight Paint / Texture Paint) ──
    private void InteractionMode_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string mode }) return;
        if (!ModeSupports(mode)) { AppendLog($"[EDITOR] {ModeLabel(_mode)} mode supports Object and Edit mode only"); RefreshInteractionMode(); return; }
        // leave whatever mode is on first
        if (mode != "edit" && _editMode) SetEditMode(false);
        if (mode != "sculpt" && ChkSculpt?.IsChecked == true) ChkSculpt.IsChecked = false;
        if (mode != "weight" && _rigMode == RigMode.WeightPaint) SetRigMode(RigMode.Object);
        switch (mode)
        {
            case "edit":
                if (!_editMode && BtnEditMode != null) BtnEditMode.IsChecked = true;
                break;
            case "sculpt":
                if (ChkSculpt != null) ChkSculpt.IsChecked = true;
                break;
            case "weight":
                if (RigObject == null) AppendLog("[EDITOR] Weight Paint needs an object with an armature (Object Data > Rigging)");
                else SetRigMode(RigMode.WeightPaint);
                break;
        }
        UpdateEditUi();
        RefreshInteractionMode();
    }

    // the dropdown's label / icon / check mark follow the actual mode
    private void RefreshInteractionMode()
    {
        if (TxtInteractionMode == null) return;
        string key = _editMode ? "edit" : ChkSculpt?.IsChecked == true ? "sculpt" : _rigMode == RigMode.WeightPaint ? "weight" : "object";
        if (BtnInteractionMode?.Flyout is MenuFlyout f)
            foreach (var mi in f.Items.OfType<MenuItem>())
            {
                // set every item: a MenuFlyout's radio GroupName doesn't uncheck the others (they live in a popup)
                mi.IsChecked = mi.Tag as string == key;
                mi.IsEnabled = mi.Tag is not string tag || ModeSupports(tag);   // Animation / Node mode: Object and Edit only
                if (!mi.IsChecked) continue;
                TxtInteractionMode.Text = mi.Header as string ?? "";
                if (mi.Icon is SvgIcon ic && TxtModeIcon != null) TxtModeIcon.Source = ic.Source;
            }
    }
}
