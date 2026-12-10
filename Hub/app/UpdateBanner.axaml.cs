using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HENGINE;

/// <summary>
/// A self-contained update/announcement banner.
/// Drop an &lt;UpdateBanner ... /&gt; anywhere to show a release notice.
///
/// Properties:
///   Title    — Bold left-hand text  (e.g. "HENGINE v3.1 IS HERE.")
///   Subtitle — Dimmed follow-on text (e.g. "New physics engine and more.")
///   CtaLabel — Button label          (default: "LEARN MORE")
///   CtaUrl   — URL opened on click   (e.g. "https://hengine.dev/changelog")
///   IsBannerVisible — show/hide the banner (default: true)
/// </summary>
public partial class UpdateBanner : UserControl
{
    public static readonly StyledProperty<string> TitleProperty =
        AvaloniaProperty.Register<UpdateBanner, string>(nameof(Title), string.Empty);

    public static readonly StyledProperty<string> SubtitleProperty =
        AvaloniaProperty.Register<UpdateBanner, string>(nameof(Subtitle), string.Empty);

    public static readonly StyledProperty<string> CtaLabelProperty =
        AvaloniaProperty.Register<UpdateBanner, string>(nameof(CtaLabel), "LEARN MORE");

    public static readonly StyledProperty<string> CtaUrlProperty =
        AvaloniaProperty.Register<UpdateBanner, string>(nameof(CtaUrl), string.Empty);

    public static readonly StyledProperty<bool> IsBannerVisibleProperty =
        AvaloniaProperty.Register<UpdateBanner, bool>(nameof(IsBannerVisible), true);

    public string Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public string CtaLabel
    {
        get => GetValue(CtaLabelProperty);
        set => SetValue(CtaLabelProperty, value);
    }

    public string CtaUrl
    {
        get => GetValue(CtaUrlProperty);
        set => SetValue(CtaUrlProperty, value);
    }

    public bool IsBannerVisible
    {
        get => GetValue(IsBannerVisibleProperty);
        set => SetValue(IsBannerVisibleProperty, value);
    }

    public UpdateBanner()
    {
        InitializeComponent();
        IsVisible = IsBannerVisible;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsBannerVisibleProperty)
                IsVisible = IsBannerVisible;
        };
    }

    private void CtaButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(CtaUrl))
        {
            try { Process.Start(new ProcessStartInfo(CtaUrl) { UseShellExecute = true }); }
            catch { /* silently ignore if URL fails */ }
        }
    }

    private void DismissButton_Click(object? sender, RoutedEventArgs e) => IsBannerVisible = false;
}
