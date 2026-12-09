using System;
using Avalonia.Threading;
using HENGINE.Core;

namespace HENGINE;

// Auto save: while a project that already has a file has unsaved changes, it is saved every N minutes
// (Preferences > File Paths > Save & Auto Save). Untitled projects are never auto saved: they have nowhere to go.
public partial class ThreeDEditorWindow
{
    private DispatcherTimer? _autoSaveTimer;
    private bool _autoSaveDirty;
    private DateTime _autoSaveSince = DateTime.UtcNow;

    // called by MarkChanged: remembers that there is something to save and makes sure the timer runs
    private void NoteAutoSaveChange()
    {
        if (!_autoSaveDirty) _autoSaveSince = DateTime.UtcNow;
        _autoSaveDirty = true;
        if (_autoSaveTimer != null) return;
        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _autoSaveTimer.Tick += async (_, _) => await AutoSaveTick();
        _autoSaveTimer.Start();
    }

    private async System.Threading.Tasks.Task AutoSaveTick()
    {
        if (!_autoSaveDirty || _projectPath == null || _isPlaying || _loadingProject || _switchingScene) return;
        if (!EngineSettings.GetBool(EngineSettings.AutoSave, true)) return;
        double minutes = Math.Clamp(EngineSettings.GetDouble(EngineSettings.AutoSaveMinutes, 5), 1, 240);
        if (DateTime.UtcNow - _autoSaveSince < TimeSpan.FromMinutes(minutes)) return;
        _autoSaveDirty = false;
        await SaveProjectTo(_projectPath, auto: true);
    }
}
