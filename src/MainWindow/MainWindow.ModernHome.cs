using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool ModernRailCompact { get; set; }
    private double SettingsRailWidth => !_appearance.ShowSettingsRail ? 0
        : !_appearance.ModernHome ? 80 : ModernRailCompact ? 56 : 120;
    private bool _appliedModernHome;

    private void SyncWidgetDockHeight()
    {
        if (BottomDock.ActualHeight > 0)
            _widgetsSurface?.SetDockHeight(BottomDock.ActualHeight + BottomDock.Margin.Bottom);
    }

    // Both layouts reuse the same controls so a change of layout preserves focus, menus and live data.
    private void ApplyHomeLayout(bool rounded)
    {
        bool modern = _appearance.ModernHome;
        bool changed = _appliedModernHome != modern;
        _appliedModernHome = modern;

        // Keep the native tall caption and its drag rectangles aligned with the system buttons.
        ModernBrandMark.Visibility = modern ? Visibility.Visible : Visibility.Collapsed;
        TitleBarContent.Margin = new Thickness(modern ? 16 : 26, 0, 0, 0);
        TitleBrand.Spacing = modern ? 9 : 11;
        BrandTitle.FontSize = modern ? 18 : 22;
        BrandSuffix.Foreground = (Brush)Root.Resources[modern ? "TextBrush" : "GreetingAccentBrush"];
        VersionBadge.Background = (Brush)Root.Resources[modern && !_highContrast ? "SurfaceBrush" : "BadgeBrush"];
        VersionBadgeText.Foreground = (Brush)Root.Resources[modern && !_highContrast ? "MutedBrush" : "BadgeLabelBrush"];
        ApplyDesignCornerRadius(VersionBadge, Border.CornerRadiusProperty, modern ? 11 : VersionBadgeDesignCornerRadius, rounded);

        GreetingProfileRow.Margin = new Thickness(0, modern ? 9 : 15, 0, 0);
        NicknameBadgesPanel.VerticalAlignment = modern ? VerticalAlignment.Center : VerticalAlignment.Top;
        NicknameBadgesPanel.Margin = modern ? default : new Thickness(0, 4, 0, 0);
        // The square template has no visible frame. Align the picture with the greeting in both layouts.
        GreetingAvatarButton.Margin = rounded ? default : new Thickness(modern ? -6 : -9, 0, 0, 0);
        GreetingAvatarButton.MinHeight = modern ? 34 : 58;
        GreetingAvatarContent.Margin = modern ? new Thickness(5, 4, 11, 4) : new Thickness(8, 6, 14, 6);
        GreetingAvatarContent.ColumnSpacing = modern ? 7 : 10;
        GreetingAvatar.Width = GreetingAvatar.Height = modern ? 24 : 44;
        GreetingUidText.FontSize = modern ? 12 : 14;
        GreetingUidText.Foreground = (Brush)Root.Resources[modern ? "TextBrush" : "GreetingAccentBrush"];
        GreetingSummary.ColumnSpacing = modern ? 10 : 0;
        GreetingSummary.RowSpacing = modern ? 0 : 2;
        Grid.SetRow(GreetingPresenceRow, modern ? 0 : 1);
        Grid.SetColumn(GreetingPresenceRow, modern ? 1 : 0);
        FitNicknameColumn(GreetingPanel.ActualWidth);

        // Let long localized status lines grow vertically without clipping them on a compact dock.
        ControlPanel.RowDefinitions[1].Height = new GridLength(modern ? 48 : 54);
        ControlPanel.RowDefinitions[2].Height = modern ? GridLength.Auto : new GridLength(74);
        ControlPanel.RowDefinitions[2].MinHeight = modern ? 44 : 0;
        ControlPanel.ColumnDefinitions[2].Width = new GridLength(modern ? 36 : 44);
        LaunchLabel.FontSize = modern ? 16 : 21;
        if (modern)
        {
            SettingsButton.Width = SettingsButton.Height = 42;
            SettingsGearIcon.FontSize = 18;
        }
        else if (changed)
        {
            ApplySquareDockAlignment(rounded);
            SettingsGearIcon.FontSize = 21;
        }
        if (changed && _homeCanvasInitialized)
            RefreshDanmakuLayout();
    }

    private void UpdateModernBackdrop(bool visible)
    {
        ModernBackdrop.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;

        // Two soft, static tints leave the center quiet and keep the system backdrop visible.
        var background = LauncherPalette.Mix(_palette.Background, _palette.Accent, _palette.IsDark ? 0.035 : 0.018);
        var strength = _palette.IsDark ? 0.13 : 0.085;
        byte alpha = _backdropController is null ? byte.MaxValue : (byte)170;
        var wash = new RadialGradientBrush
        {
            Center = new(0.9, 0.06), GradientOrigin = new(0.9, 0.06), RadiusX = 0.67, RadiusY = 0.86
        };
        var top = LauncherPalette.Mix(background, _palette.Accent, strength);
        wash.GradientStops.Add(new GradientStop { Color = LauncherPalette.WithAlpha(top, alpha), Offset = 0 });
        wash.GradientStops.Add(new GradientStop { Color = LauncherPalette.WithAlpha(background, alpha), Offset = 1 });
        ModernBackdrop.Background = wash;

        var glow = new RadialGradientBrush
        {
            Center = new(0.28, 0.80), GradientOrigin = new(0.28, 0.80), RadiusX = 0.49, RadiusY = 0.73
        };
        var tint = LauncherPalette.TryGetAccentPresetColor("star-scout", out var violet)
            ? LauncherPalette.Mix(_palette.Accent, violet, 0.68) : _palette.Accent;
        glow.GradientStops.Add(new GradientStop { Color = LauncherPalette.WithAlpha(tint, _palette.IsDark ? (byte)39 : (byte)20), Offset = 0 });
        glow.GradientStops.Add(new GradientStop { Color = LauncherPalette.WithAlpha(tint, 0), Offset = 1 });
        ModernBackdropGlow.Background = glow;
    }
}
