using System;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HENGINE;

// How a text box behaves in this window, everywhere (the number fields keep their own, identical, behaviour):
//   click outside it   the box loses focus and what was typed is applied
//   Enter              applies it and leaves the box
//   Esc                gives the old text back and leaves the box
public partial class ThreeDEditorWindow
{
    private readonly ConditionalWeakTable<TextBox, string> _textBefore = new();

    private static bool Governed(TextBox tb) => !tb.Classes.Contains("bare") && tb.IsEnabled && !tb.IsReadOnly;

    // the window itself takes the focus: the box lets go (and applies), the keyboard shortcuts keep working
    private void ClearTextFocus() => this.Focus();

    private void InstallTextBoxBehavior()
    {
        Focusable = true;
        // what the box held when it got focus (Esc puts it back)
        AddHandler(GotFocusEvent, (_, e) =>
        {
            if (e.Source is TextBox tb && Governed(tb)) { _textBefore.Remove(tb); _textBefore.Add(tb, tb.Text ?? ""); }
        }, RoutingStrategies.Bubble, true);

        // Esc / Enter: after the box's own handlers have run (so a field that applies on Enter still does), let go of the focus;
        // applying happens as the focus leaves (or, for Esc, by the old text going back)
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Source is not TextBox tb || !Governed(tb)) return;
            if (e.Key == Key.Escape)
            {
                Dispatcher.UIThread.Post(() => { if (_textBefore.TryGetValue(tb, out var before)) tb.Text = before; ClearTextFocus(); });
            }
            else if (e.Key == Key.Enter && !tb.AcceptsReturn)
            {
                Dispatcher.UIThread.Post(ClearTextFocus);
            }
        }, RoutingStrategies.Bubble, true);

        // a click anywhere else takes the focus out of the box
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox tb || !Governed(tb)) return;
            if (e.Source is Visual v && (ReferenceEquals(v, tb) || tb.IsVisualAncestorOf(v))) return;
            ClearTextFocus();
        }, RoutingStrategies.Tunnel, true);
    }
}
