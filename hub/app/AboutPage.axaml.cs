using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

public partial class AboutPage : UserControl
{
    private readonly MeshInfoViewModel _bridgeMeshViewModel;

    public AboutPage()
    {
        InitializeComponent();
        _bridgeMeshViewModel = new MeshInfoViewModel();
        Loaded += (_, _) => { UpdateLicenseUI(); VerifyBridgeConnection(); };
    }

    private void VerifyBridgeConnection()
    {
        // Log that the mathematical bridge structures are fully loaded on the About Page
        _bridgeMeshViewModel.VertexCount = 0;
    }

    // version, newest installed engine and system details of this installation
    private void UpdateInstallInfo()
    {
        string hub = typeof(AboutPage).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        TxtHubVersion.Text = "Hub " + hub;
        TxtHub.Text = hub;
        var engines = EngineLauncher.Installed();
        TxtEngine.Text = engines.Count == 0 ? "None installed" : engines[0].Name;
        TxtOs.Text = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
        TxtRuntime.Text = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
    }

    public void UpdateLicenseUI()
    {
        UpdateInstallInfo();
        HwidTextBox.Text = LicenseManager.HWID;

        if (LicenseManager.IsPro)
        {
            LicenseBadge.Background = new SolidColorBrush(Color.Parse("#1A2A0A"));
            LicenseText.Text = "PRO VERSION";
            LicenseText.Foreground = new SolidColorBrush(Color.Parse("#6DBE47"));
            ActivationPanel.IsVisible = false;
        }
        else
        {
            LicenseBadge.Background = new SolidColorBrush(Color.Parse("#3A1414"));
            LicenseText.Text = "FREE VERSION";
            LicenseText.Foreground = new SolidColorBrush(Color.Parse("#FF6B6B"));
            ActivationPanel.IsVisible = true;
        }
    }

    private async void CopyHwid_Click(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null) await clipboard.SetTextAsync(LicenseManager.HWID);
        Console.WriteLine("[HENGINE] Hardware ID copied to clipboard.");
    }

    private async void BrowseLicenseButton_Click(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select HENGINE.key License File",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("License Files (*.key)") { Patterns = new[] { "*.key" } },
                FilePickerFileTypes.All,
            },
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrEmpty(path)) LicenseInputBox.Text = path;
    }

    private void ActivateButton_Click(object? sender, RoutedEventArgs e)
    {
        string keyPath = (LicenseInputBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(keyPath) || !File.Exists(keyPath))
        {
            Console.WriteLine("[HENGINE] Activation: please select a valid HENGINE.key file.");
            return;
        }

        try
        {
            string key = File.ReadAllText(keyPath).Trim();
            if (LicenseManager.Activate(key))
            {
                HubWindow.Instance.ApplyLicenseState();
                Console.WriteLine("[HENGINE] Activated successfully.");
            }
            else
            {
                Console.WriteLine("[HENGINE] Invalid license key - keys are locked to your specific Hardware ID.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HENGINE] Failed to read the license file: {ex.Message}");
        }
    }
}
