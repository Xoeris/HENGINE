using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace HENGINE;

public partial class CommandsPage : UserControl
{
    public CommandsPage() => InitializeComponent();

    private void RunCommandButton_Click(object? sender, RoutedEventArgs e) =>
        OutputTextBox.Text += $"\nRunning: {CommandInputBox.Text}\n$ _";

    private void PresetCommand_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string cmd)
            CommandInputBox.Text = cmd;
    }

    private void CommandInputBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) RunCommandButton_Click(sender, e);
    }

    private void ClearOutputButton_Click(object? sender, RoutedEventArgs e) =>
        OutputTextBox.Text = "HENGINE ready.\n$ _";

    private void SelectAllButton_Click(object? sender, RoutedEventArgs e)
    {
        OutputTextBox.Focus();
        OutputTextBox.SelectAll();
    }

    private void CopyButton_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(OutputTextBox.SelectedText))
            OutputTextBox.SelectAll();
        OutputTextBox.Copy();
    }
}
