using Avalonia.Interactivity;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Post-production: the Compositor (effects on renders, edited in the Render window) and the Video Sequencer.
// Both are saved with the project; the sequencer is left out of undo (like the motion tracking clip).
public partial class ThreeDEditorWindow
{
    private CompositorSettings _compositor = new();
    private SequencerData _sequencer = new();
    private SequencerWindow? _sequencerWindow;

    private void BtnSequencer_Click(object? sender, RoutedEventArgs e)
    {
        if (_sequencerWindow != null) { _sequencerWindow.Activate(); return; }
        if (_sequencer.Clips.Count == 0) { _sequencer.Fps = _anim.Fps; _sequencer.FrameStart = _anim.FrameStart; _sequencer.FrameEnd = _anim.FrameEnd; }
        _sequencerWindow = new SequencerWindow(_sequencer, () => MarkChanged("Sequencer"));
        _sequencerWindow.Closed += (_, _) => _sequencerWindow = null;
        _sequencerWindow.Show(this);
    }
}
