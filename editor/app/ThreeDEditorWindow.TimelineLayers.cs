using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HENGINE;

/// <summary>
/// Layer-row timeline (EffectCraft-style): one row per scene layer in the bottom Timeline, a list on the left
/// (eye, color label, number, name) lined up with a bar per layer in <see cref="TimelineControl"/>.
/// The selected layer's row carries its keyframes; clicking another row selects that layer in the Hierarchy.
/// </summary>
public partial class ThreeDEditorWindow
{
    private static readonly string[] LayerPalette = { "#E0B040", "#3BA3E0", "#2EA87A", "#4FB3C0", "#8E4FD0", "#D0504F", "#C9A97A", "#5A7BE0" };
    private string _timelineLayerSig = "";
    private string _timelineShownSelection = "";
    private int _timelineLayerCount;

    private void InitTimelineLayers()
    {
        AnimTimeline.RowClicked += id =>
        {
            var item = _layerItems.TryGetValue(id, out var li) ? li : FindLayerItem(HierarchyTree.Items, id);
            if (item != null) HierarchyTree.SelectedItem = item;
        };
        AnimTimeline.Scrolled += y => Canvas.SetTop(TimelineLayerList, -y);
        TimelineLayerViewport.PointerWheelChanged += (_, e) => { AnimTimeline.ScrollTo(AnimTimeline.ScrollY - e.Delta.Y * TimelineControl.RowH); e.Handled = true; };
        TimelineSearch.TextChanged += (_, _) => RefreshTimelineLayers();
        TimelineSearch.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { TimelineSearch.Text = ""; AnimTimeline.Focus(); e.Handled = true; } };
        Closed += (_, _) => _closedForGood = true;
        // layers are added by several code paths (objects, lights, cameras, VFX, scenes): re-sync twice a second;
        // RefreshTimelineLayers only rebuilds the list when the layer set or selection actually changed
        Avalonia.Threading.DispatcherTimer.Run(() => { RefreshTimelineLayers(); return !_closedForGood; }, TimeSpan.FromMilliseconds(500));
    }
    private bool _closedForGood;

    private static TreeViewItem? FindLayerItem(IEnumerable<object?> items, string id)
    {
        foreach (var it in items.OfType<TreeViewItem>())
        {
            if (it.Tag is string s && s == id) return it;
            var hit = FindLayerItem(it.Items, id);
            if (hit != null) return hit;
        }
        return null;
    }

    private readonly Dictionary<string, TreeViewItem> _layerItems = new();
    private void CollectLayers(IEnumerable<object?> items, List<(string Id, string Name)> into)
    {
        foreach (var it in items.OfType<TreeViewItem>())
        {
            // world entries (lights, sky, weather) carry no Tag: key them by their row name
            if (HeaderText(it.Header) is string name && name.Trim().Length > 0)
            {
                string id = it.Tag is string t && t.Length > 0 ? t : "row:" + name.Trim();
                _layerItems[id] = it;
                into.Add((id, name.Trim()));
            }
            CollectLayers(it.Items, into);
        }
    }

    // The Hierarchy decorates its rows (icon, name, eye ...), so a header can be a string or a panel holding the name
    private static string? HeaderText(object? header) => header switch
    {
        string s => s,
        TextBlock tb => tb.Text,
        Panel p => p.Children.Select(ch => HeaderText(ch)).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)),
        Decorator d => HeaderText(d.Child),
        ContentControl cc => HeaderText(cc.Content),
        _ => null,
    };

    /// <summary>Rebuilds the layer rows (cheap when nothing changed) and the big timecode.</summary>
    private void RefreshTimelineLayers()
    {
        if (AnimTimeline == null || TimelineLayerList == null) return;
        var layers = new List<(string Id, string Name)>();
        _layerItems.Clear();
        try { CollectLayers(SceneRootNode.Items, layers); } catch { }
        string selected = GetSelectedEntityId();
        if (HierarchyTree.SelectedItem is TreeViewItem sel) selected = _layerItems.FirstOrDefault(kv => kv.Value == sel).Key ?? selected;
        // Search narrows the rows; each layer keeps its number and color
        string query = TimelineSearch.Text?.Trim() ?? "";
        var shown = layers.Select((l, i) => (l.Id, l.Name, Number: i + 1))
            .Where(l => l.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        var rows = shown.Select(l => new TimelineControl.LayerRow(l.Id, l.Name, Color.Parse(LayerPalette[(l.Number - 1) % LayerPalette.Length]), l.Id == selected)).ToList();
        AnimTimeline.Fps = _anim.Fps;
        if (!rows.SequenceEqual(AnimTimeline.Rows)) AnimTimeline.SetRows(rows);

        string sig = selected + "|" + string.Join("|", shown.Select(l => l.Number + ":" + l.Id + "=" + l.Name));
        if (sig != _timelineLayerSig)
        {
            _timelineLayerSig = sig;
            TimelineLayerList.Children.Clear();
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var line = new Grid
                {
                    Height = TimelineControl.RowH,
                    Width = 240,
                    Background = new SolidColorBrush(Color.Parse(row.IsSelected ? "#2C3A52" : i % 2 == 0 ? "#222222" : "#1E1E1E")),
                };
                var cells = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                cells.Children.Add(new SvgIcon { Source = "avares://HENGINE/resources/svg/xoeris_eye.svg", Width = 12, Height = 12, Foreground = new SolidColorBrush(Color.Parse("#9A9AA2")) });
                cells.Children.Add(new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(row.Color), VerticalAlignment = VerticalAlignment.Center });
                cells.Children.Add(new TextBlock { Text = shown[i].Number.ToString(), FontSize = 11, Width = 16, Foreground = new SolidColorBrush(Color.Parse("#9A9AA2")), VerticalAlignment = VerticalAlignment.Center });
                cells.Children.Add(new TextBlock { Text = row.Name, FontSize = 12, MaxWidth = 200, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.White, FontWeight = row.IsSelected ? FontWeight.SemiBold : FontWeight.Normal, VerticalAlignment = VerticalAlignment.Center });
                line.Children.Add(cells);
                string id = row.Id;
                line.PointerPressed += (_, e) => { var item = _layerItems.TryGetValue(id, out var li) ? li : FindLayerItem(HierarchyTree.Items, id); if (item != null) HierarchyTree.SelectedItem = item; e.Handled = true; };
                TimelineLayerList.Children.Add(line);
            }
            // bring a newly selected layer into view, without fighting the user's own scrolling
            if (selected != _timelineShownSelection)
            {
                _timelineShownSelection = selected;
                AnimTimeline.ShowRow(rows.FindIndex(r => r.IsSelected));
            }
        }
        _timelineLayerCount = layers.Count;
        UpdateTimelineTimecode(_anim.Frame);
    }

    private void UpdateTimelineTimecode(float frame)
    {
        if (TxtTimelineTimecode == null) return;
        double fps = Math.Max(_anim.Fps, 1);
        static string Tc(double sec) => $"{(int)(sec / 60):00}:{sec % 60:00.00}";
        TxtTimelineTimecode.Text = $"{Tc(Math.Max(0, frame - _anim.FrameStart) / fps)} / {Tc(Math.Max(0, _anim.FrameEnd - _anim.FrameStart) / fps)}";
        TxtTimelineFps.Text = $"{fps:0.##} fps · {_timelineLayerCount} layers";
    }
}
