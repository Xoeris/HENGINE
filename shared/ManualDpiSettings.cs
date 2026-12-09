using System;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace Xoeris.Shared;

/// <summary>Per-application, user-selectable UI scaling for Avalonia desktop applications.</summary>
public static class ManualDpiScale
{
    public const double Minimum = 100;
    public const double Maximum = 200;

    private static string SettingsPath(string appName) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Xoeris", appName, "settings.json");

    private static string LegacySettingsPath(string appName) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Xoeris",
        appName.Replace("Voltrix", "XIME4L", StringComparison.Ordinal), "settings.json");

    public static double Load(string appName)
    {
        try
        {
            var path = SettingsPath(appName);
            if (!File.Exists(path))
            {
                var legacyPath = LegacySettingsPath(appName);
                if (File.Exists(legacyPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.Copy(legacyPath, path);
                }
            }
            if (File.Exists(path))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.TryGetProperty("dpiPercent", out var value) && value.TryGetDouble(out var percent))
                    return Math.Clamp(percent, Minimum, Maximum);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return 100;
    }

    public static void ApplySaved(Window window) => Apply(window, Load(AppName(window)), persist: false);

    public static void Apply(Window window, double percent, bool persist = true)
    {
        percent = Math.Clamp(percent, Minimum, Maximum);
        if (window.Content is LayoutTransformControl existing)
        {
            existing.LayoutTransform = Transform(percent);
        }
        else if (window.Content is Control content)
        {
            window.Content = null;
            window.Content = new LayoutTransformControl
            {
                Child = content,
                LayoutTransform = Transform(percent),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
        }

        if (!persist) return;
        try
        {
            var path = SettingsPath(AppName(window));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new { dpiPercent = percent }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static ScaleTransform Transform(double percent)
    {
        var scale = percent / 100d;
        return new ScaleTransform(scale, scale);
    }

    private static string AppName(Window window) => window.GetType().Assembly.GetName().Name ?? window.GetType().Name;
}

/// <summary>Reusable DPI preference card. Add it to an app's existing Settings or Preferences content.</summary>
public sealed class DpiSettingsSection : Border
{
    private readonly Slider _slider;
    private readonly TextBox _percentBox;
    private readonly TextBlock _error;
    private bool _syncing;

    public DpiSettingsSection()
    {
        Background = Brush.Parse("#1C1C22");
        BorderBrush = Brush.Parse("#353545");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(18);
        Margin = new Thickness(0, 0, 0, 18);

        _slider = new Slider { Minimum = ManualDpiScale.Minimum, Maximum = ManualDpiScale.Maximum, TickFrequency = 10, TickPlacement = TickPlacement.BottomRight, IsSnapToTickEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        _percentBox = new TextBox { Width = 90, PlaceholderText = "100–200%", VerticalContentAlignment = VerticalAlignment.Center };
        _error = new TextBlock { FontSize = 11, Foreground = Brush.Parse("#FFFF6B6B"), VerticalAlignment = VerticalAlignment.Center };

        var heading = new TextBlock { Text = "Display scale", FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#F0F0F5") };
        var description = new TextBlock { Text = "Adjust the size of this app's interface. Choose a preset or enter any percentage from 100% to 200%.",
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#9E9EA8"), Margin = new Thickness(0, 4, 0, 12) };
        var edit = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        edit.Children.Add(_slider);
        Grid.SetColumn(_percentBox, 1);
        edit.Children.Add(_percentBox);
        var apply = new Button { Content = "Apply", Padding = new Thickness(14, 6), Background = Brush.Parse("#FFC94A"), Foreground = Brush.Parse("#151515"), CornerRadius = new CornerRadius(5) };
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 12, 0, 0) };
        footer.Children.Add(_error);
        Grid.SetColumn(apply, 1);
        footer.Children.Add(apply);
        Child = new StackPanel { Spacing = 2, Children = { heading, description, edit, footer } };

        var appName = AppName();
        _syncing = true;
        _slider.Value = ManualDpiScale.Load(appName);
        _percentBox.Text = _slider.Value.ToString("0.#", CultureInfo.InvariantCulture);
        _syncing = false;
        _slider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || _syncing) return;
            _percentBox.Text = _slider.Value.ToString("0.#", CultureInfo.InvariantCulture);
            ApplyValue(_slider.Value);
        };
        apply.Click += (_, _) => ApplyTyped();
        _percentBox.KeyDown += (_, e) =>
        {
            if (e.Key != Avalonia.Input.Key.Enter) return;
            ApplyTyped();
            e.Handled = true;
        };
    }

    public static void Attach(UserControl settingsPage)
    {
        if (settingsPage.Content is ScrollViewer { Content: StackPanel stack })
        {
            stack.Children.Add(new DpiSettingsSection());
            return;
        }
        if (settingsPage.Content is StackPanel direct)
        {
            direct.Children.Add(new DpiSettingsSection());
            return;
        }
        settingsPage.Loaded += (_, _) =>
        {
            if (settingsPage.Content is Panel panel && !panel.Children.OfType<DpiSettingsSection>().Any())
                panel.Children.Add(new DpiSettingsSection());
        };
    }

    private void ApplyTyped()
    {
        var text = _percentBox.Text?.Trim().TrimEnd('%');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) || !double.IsFinite(percent) || percent is < ManualDpiScale.Minimum or > ManualDpiScale.Maximum)
        {
            _error.Text = "Enter a value from 100% to 200%.";
            return;
        }
        _syncing = true;
        _slider.Value = percent;
        _syncing = false;
        ApplyValue(percent);
    }

    private void ApplyValue(double percent)
    {
        _error.Text = "";
        var window = TargetWindow ?? TopLevel.GetTopLevel(this) as Window;
        if (window != null) ManualDpiScale.Apply(window, percent);
    }

    public Window? TargetWindow { get; set; }

    public static void ShowDialog(Window owner)
    {
        var section = new DpiSettingsSection { TargetWindow = owner, Margin = new Thickness(18) };
        var dialog = new Window
        {
            Title = "Display scale",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#141418"),
            Content = section,
        };
        _ = dialog.ShowDialog(owner);
    }

    private string AppName()
    {
        // The Settings page and window belong to the same app assembly.
        return GetType().Assembly.GetName().Name ?? "XoerisApp";
    }
}
