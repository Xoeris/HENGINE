using System.Collections.Generic;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Snapshot undo/redo for the 3D editor. Each state is a whole-editor snapshot (the .hzproj JSON, see
    // EditorProject), so geometry, sculpt, material, particles, scripts and object transforms all undo
    // through one history in the order they happened. Labels name the edit that led INTO a state.
    public sealed class EditorHistory
    {
        public const int DefaultLimit = 50;

        readonly List<(string State, string Label)> _undo = new();  // oldest first
        readonly List<(string State, string Label)> _redo = new();  // next redo last
        readonly int _limit;

        public EditorHistory(int limit = DefaultLimit) => _limit = limit;

        public string? Current { get; private set; }
        public bool CanUndo => _undo.Count > 0;
        public bool CanRedo => _redo.Count > 0;
        public string? UndoLabel => CanUndo ? _undo[^1].Label : null;
        public string? RedoLabel => CanRedo ? _redo[^1].Label : null;
        public int UndoCount => _undo.Count;

        // Starts over from `state` (a freshly opened or created scene): nothing to undo or redo.
        public void Reset(string state)
        {
            _undo.Clear();
            _redo.Clear();
            Current = state;
        }

        // Records the state after an edit. Returns false (and keeps redo) when nothing actually changed,
        // e.g. a click that didn't move anything. The first record without a baseline becomes the baseline.
        public bool Record(string state, string label)
        {
            if (Current == null) { Current = state; return false; }
            if (state == Current) return false;
            _undo.Add((Current, label));
            if (_undo.Count > _limit) _undo.RemoveAt(0);
            _redo.Clear();
            Current = state;
            return true;
        }

        // Returns the state to restore, or null when there's nothing to undo.
        public string? Undo()
        {
            if (!CanUndo) return null;
            var (prev, label) = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            _redo.Add((Current!, label));
            Current = prev;
            return prev;
        }

        public string? Redo()
        {
            if (!CanRedo) return null;
            var (next, label) = _redo[^1];
            _redo.RemoveAt(_redo.Count - 1);
            _undo.Add((Current!, label));
            Current = next;
            return next;
        }
    }
}
