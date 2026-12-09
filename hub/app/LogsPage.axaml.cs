using System;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace HENGINE;

public partial class LogsPage : UserControl
{
    public LogsPage() => InitializeComponent();

    public void Log(string message)
    {
        LogTextBox.Text += "\n" + message;
        if (HENGINE.Core.EngineSettings.GetBool(HENGINE.Core.EngineSettings.LogAutoScroll, true))
            LogTextBox.CaretIndex = LogTextBox.Text?.Length ?? 0;
    }

    private void ClearOutputButton_Click(object? sender, RoutedEventArgs e) =>
        LogTextBox.Text = "[HENGINE] Log cleared.\n$ _";

    private async void ExportLogButton_Click(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null) await clipboard.SetTextAsync(LogTextBox.Text ?? "");
        Console.WriteLine("[HENGINE] Logs copied to clipboard.");
    }

    private void SelectAllButton_Click(object? sender, RoutedEventArgs e)
    {
        LogTextBox.Focus();
        LogTextBox.SelectAll();
    }

    private void CopyButton_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(LogTextBox.SelectedText))
            LogTextBox.SelectAll();
        LogTextBox.Copy();
    }
}
