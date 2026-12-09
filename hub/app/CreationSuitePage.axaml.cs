using System;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using HENGINE.Engine.App.Ui.Bridge;   // EditorProject.Extension (shared with the engine)

namespace HENGINE;

public partial class CreationSuitePage : UserControl
{
    public CreationSuitePage()
    {
        InitializeComponent();
        TxtProjectLocation.Text = RecentProjects.DefaultLocation;
        TxtProjectName.TextChanged += (_, _) => UpdatePreview();
        TxtProjectLocation.TextChanged += (_, _) => UpdatePreview();
        UpdatePreview();
    }

    private void Back_Click(object? sender, RoutedEventArgs e)
    {
        if (NewProjectForm.IsVisible) { ShowForm(false); return; }
        HubWindow.Instance.NavigateToProjects();
    }

    // ── New 3D / Game project ──
    private string _suite = "3D";   // 3D or Game: which editor the project opens in
    private void ThreeD_Click(object? sender, RoutedEventArgs e) { _suite = "3D"; TxtFormTitle.Text = "NEW 3D PROJECT"; ShowForm(true); }
    private void Game_Click(object? sender, RoutedEventArgs e) { _suite = "Game"; TxtFormTitle.Text = "NEW GAME PROJECT"; ShowForm(true); }
    private void CancelForm_Click(object? sender, RoutedEventArgs e) => ShowForm(false);

    private void ShowForm(bool on)
    {
        NewProjectForm.IsVisible = on;
        SuiteList.IsVisible = !on;
        TxtProjectError.IsVisible = false;
        if (on) { TxtProjectName.Focus(); TxtProjectName.SelectAll(); }
    }

    private void ProjectForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CreateProject_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.Escape) { ShowForm(false); e.Handled = true; }
    }

    private async void BrowseLocation_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Project location" });
        if (dirs.Count > 0 && dirs[0].TryGetLocalPath() is string path) TxtProjectLocation.Text = path;
    }

    private string ProjectName => (TxtProjectName.Text ?? "").Trim();
    private string ProjectFolder => Path.Combine((TxtProjectLocation.Text ?? "").Trim(), ProjectName);

    private void UpdatePreview() =>
        TxtProjectPreview.Text = ProjectName.Length > 0 ? "Creates " + Path.Combine(ProjectFolder, ProjectName + EditorProject.Extension) : "";

    private string? Validate()
    {
        if (ProjectName.Length == 0) return "Enter a project name.";
        if (ProjectName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "The name contains characters that can't be in a folder name.";
        string loc = (TxtProjectLocation.Text ?? "").Trim();
        if (loc.Length == 0 || !Path.IsPathRooted(loc)) return "Choose a location (a full folder path).";
        if (Directory.Exists(ProjectFolder) && Directory.EnumerateFileSystemEntries(ProjectFolder).Any())
            return "That folder already exists and isn't empty. Pick another name or location.";
        return null;
    }

    private void CreateProject_Click(object? sender, RoutedEventArgs e)
    {
        if (Validate() is string err) { TxtProjectError.Text = err; TxtProjectError.IsVisible = true; return; }
        string file = Path.Combine(ProjectFolder, ProjectName + EditorProject.Extension);
        try
        {
            Directory.CreateDirectory(ProjectFolder);
            foreach (var sub in new[] { "Assets", "Renders" }) Directory.CreateDirectory(Path.Combine(ProjectFolder, sub));
        }
        catch (Exception ex) { TxtProjectError.Text = "Can't create the folder: " + ex.Message; TxtProjectError.IsVisible = true; return; }

        RecentProjects.Add(file, _suite);
        if (!EngineLauncher.Start("--new", file, "--suite", _suite.ToLowerInvariant()))   // the editor saves the default scene there once it is up
        { TxtProjectError.Text = "Can't start the editor (no HENGINE Editor is installed)."; TxtProjectError.IsVisible = true; return; }
        ShowForm(false);
        HubWindow.Instance.NavigateToProjects();
        HubWindow.Instance.Close();
    }
}
