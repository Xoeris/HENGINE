using System;
using Avalonia.Controls;

namespace HENGINE;

/// <summary>
/// The Game suite's editor: everything the 3D editor has plus the game-making tools (scripting in C#, C++ and Java: the Scripts panel,
/// script assets, the script pane, the Inspector's SCRIPTS section, and the Game mode). The 3D editor (ThreeDEditorWindow) has none of
/// those. Started by the Hub for Game projects (App.OpenFromCommandLine).
/// </summary>
public sealed class GameWindow : ThreeDEditorWindow
{
    public GameWindow()
    {
        Title = "HENGINE Game Editor";
    }

    protected override bool SupportsGameTools => true;

    // the XAML styles of ThreeDEditorWindow are keyed on Window
    protected override Type StyleKeyOverride => typeof(Window);
}
