using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// Replaces WinUI's thick rectangular keyboard focus border with a whole-button
/// frosted-glass Acrylic blur highlight (falling back to system focus visuals in High Contrast).
/// </summary>
internal sealed class LauncherFocusFrost
{
    private sealed class FrostEntry
    {
        public required Button Button { get; init; }
        public required Grid Wrapper { get; init; }
        public required ContentPresenter ContentHost { get; init; }
        public required Border FrostLayer { get; init; }
        public required AcrylicBrush FrostBrush { get; init; }
        public required bool IsPrimaryAccent { get; init; }
        // 极速档用的实色替代笔刷：与 FrostBrush 同色同透明度，只是不再参与模糊合成。
        public SolidColorBrush? FrostTint { get; set; }
        public SolidColorBrush? FocusBorderBrush { get; set; }
        public Brush? OriginalBorderBrush { get; set; }
        public bool HasLocalOriginalBorderBrush { get; set; }
        public long ContentCallbackToken { get; set; }
        public long CornerRadiusCallbackToken { get; set; }
        public long BorderThicknessCallbackToken { get; set; }
        public bool IsRewrapping { get; set; }
        public Brush? OriginalBackground { get; set; }
        public Storyboard? OpacityStoryboard { get; set; }
        public bool IsKeyboardFocused { get; set; }
        public bool IsPinnedHighlight { get; set; }
        public bool IsActive => IsKeyboardFocused || IsPinnedHighlight;
    }

    private readonly List<FrostEntry> _entries = new();
    private readonly ConditionalWeakTable<Button, FrostEntry> _lookup = new();
    private LauncherPalette _palette;
    private bool _hasPalette;
    private bool _highContrast;
    private bool _reduceMotion;
    private AppearanceMotionEffects _motionEffects = AppearanceMotionEffects.Full;

    private static bool HasLocalOrStyledValue(FrameworkElement element, DependencyProperty property)
    {
        if (element.ReadLocalValue(property) != DependencyProperty.UnsetValue)
            return true;

        for (var style = element.Style; style is not null; style = style.BasedOn)
        {
            foreach (var setterBase in style.Setters)
            {
                if (setterBase is Setter setter && ReferenceEquals(setter.Property, property))
                    return true;
            }
        }
        return false;
    }

    private static bool HasBorder(Thickness border) =>
        border.Left > 0 || border.Top > 0 || border.Right > 0 || border.Bottom > 0;

    /// <summary>
    /// Computes the concentric inner corner radius for a FrostLayer laid out inside a Button's
    /// ContentPresenter border (<c>R_inner = max(0, R_outer - BorderThickness)</c>) so the frosted
    /// fill stays flush against the button border at every corner with no gap or corner clipping.
    /// </summary>
    internal static CornerRadius InnerCornerRadius(CornerRadius outer, Thickness border) => new(
        Math.Max(0, outer.TopLeft - Math.Max(border.Left, border.Top)),
        Math.Max(0, outer.TopRight - Math.Max(border.Right, border.Top)),
        Math.Max(0, outer.BottomRight - Math.Max(border.Right, border.Bottom)),
        Math.Max(0, outer.BottomLeft - Math.Max(border.Left, border.Bottom)));

    private static void SyncEntryGeometry(FrostEntry entry)
    {
        entry.FrostLayer.CornerRadius = InnerCornerRadius(entry.Button.CornerRadius, entry.Button.BorderThickness);
        // Bordered buttons already draw their own outer rounded border; adding a second inner border
        // on FrostLayer creates a bright seam/double-border gap between the outer stroke and fill.
        entry.FrostLayer.BorderThickness = HasBorder(entry.Button.BorderThickness)
            ? new Thickness(0)
            : new Thickness(entry.IsPrimaryAccent ? 1.5 : 1);
    }

    private static void SaveOriginalBorderBrush(FrostEntry entry)
    {
        object local = entry.Button.ReadLocalValue(Control.BorderBrushProperty);
        entry.HasLocalOriginalBorderBrush = local != DependencyProperty.UnsetValue;
        entry.OriginalBorderBrush = entry.HasLocalOriginalBorderBrush ? local as Brush : null;
    }

    private static void RestoreOriginalBorderBrush(FrostEntry entry)
    {
        if (entry.FocusBorderBrush is null || !ReferenceEquals(entry.Button.BorderBrush, entry.FocusBorderBrush))
            return;

        if (entry.HasLocalOriginalBorderBrush)
            entry.Button.BorderBrush = entry.OriginalBorderBrush;
        else
            entry.Button.ClearValue(Control.BorderBrushProperty);
    }

    internal void Attach(Button button, bool isPrimaryAccent = false)
    {
        if (_lookup.TryGetValue(button, out _))
            return;

        var originalContent = button.Content;
        var originalPadding = HasLocalOrStyledValue(button, Control.PaddingProperty)
            ? button.Padding
            : new Thickness(12, 6, 12, 6);
        var originalHAlign = HasLocalOrStyledValue(button, Control.HorizontalContentAlignmentProperty)
            ? button.HorizontalContentAlignment
            : HorizontalAlignment.Center;
        var originalVAlign = HasLocalOrStyledValue(button, Control.VerticalContentAlignmentProperty)
            ? button.VerticalContentAlignment
            : VerticalAlignment.Center;

        var frostBrush = new AcrylicBrush
        {
            TintColor = ColorHelper.FromArgb(255, 214, 43, 108),
            TintOpacity = isPrimaryAccent ? 0.56 : 0.34,
            TintLuminosityOpacity = isPrimaryAccent ? 0.66 : 0.56,
            FallbackColor = ColorHelper.FromArgb(168, 214, 43, 108)
        };

        var frostLayer = new Border
        {
            Background = frostBrush,
            BorderThickness = HasBorder(button.BorderThickness)
                ? new Thickness(0)
                : new Thickness(isPrimaryAccent ? 1.5 : 1),
            BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(110, 255, 255, 255)),
            CornerRadius = InnerCornerRadius(button.CornerRadius, button.BorderThickness),
            Opacity = 0,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        // FrostLayer derives its concentric inner radius from the parent Button; exclude it from
        // LauncherCornerStyle.Sweep so Root.Loaded / panel sweeps never stomp it back to a stale literal.
        LauncherCornerStyle.Exclude(frostLayer);

        var contentHost = new ContentPresenter
        {
            Content = originalContent,
            Padding = originalPadding,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = originalHAlign,
            VerticalContentAlignment = originalVAlign
        };

        var wrapper = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        wrapper.Children.Add(frostLayer);
        wrapper.Children.Add(contentHost);

        button.Padding = new Thickness(0);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        button.Content = wrapper;
        button.UseSystemFocusVisuals = _highContrast;

        var entry = new FrostEntry
        {
            Button = button,
            Wrapper = wrapper,
            ContentHost = contentHost,
            FrostLayer = frostLayer,
            FrostBrush = frostBrush,
            IsPrimaryAccent = isPrimaryAccent,
            OriginalBackground = button.Background
        };

        // Keep localized/dynamic button.Content updates wrapped inside ContentHost so padding,
        // centering, and the frosted focus layer stay intact whenever callers assign button.Content.
        entry.ContentCallbackToken = button.RegisterPropertyChangedCallback(ContentControl.ContentProperty, (_, _) =>
        {
            if (entry.IsRewrapping || ReferenceEquals(button.Content, entry.Wrapper))
                return;

            entry.IsRewrapping = true;
            try
            {
                var updatedContent = button.Content;
                button.Content = entry.Wrapper;
                entry.ContentHost.Content = updatedContent;
            }
            finally
            {
                entry.IsRewrapping = false;
            }
        });

        entry.CornerRadiusCallbackToken = button.RegisterPropertyChangedCallback(
            Control.CornerRadiusProperty, (_, _) => SyncEntryGeometry(entry));
        entry.BorderThicknessCallbackToken = button.RegisterPropertyChangedCallback(
            Control.BorderThicknessProperty, (_, _) => SyncEntryGeometry(entry));

        _entries.Add(entry);
        _lookup.Add(button, entry);

        button.GotFocus += (_, _) =>
        {
            // Only bloom the frosted glass focus pill on keyboard focus (never on stray pointer clicks).
            entry.IsKeyboardFocused = button.FocusState == FocusState.Keyboard;
            ApplyEntryState(entry, animate: true);
        };
        button.LostFocus += (_, _) =>
        {
            entry.IsKeyboardFocused = false;
            ApplyEntryState(entry, animate: true);
        };

        if (_hasPalette)
            ApplyEntryPalette(entry);
        else
            ApplyEntryBrush(entry);
    }

    internal void Detach(Button button)
    {
        if (!_lookup.TryGetValue(button, out var entry))
            return;

        entry.OpacityStoryboard?.Stop();
        RestoreOriginalBorderBrush(entry);
        if (entry.IsPrimaryAccent && entry.OriginalBackground is not null &&
            entry.Button.Background is SolidColorBrush { Color.A: 0 })
        {
            entry.Button.Background = entry.OriginalBackground;
        }
        if (entry.ContentCallbackToken != 0)
        {
            button.UnregisterPropertyChangedCallback(ContentControl.ContentProperty, entry.ContentCallbackToken);
            entry.ContentCallbackToken = 0;
        }
        if (entry.CornerRadiusCallbackToken != 0)
        {
            button.UnregisterPropertyChangedCallback(Control.CornerRadiusProperty, entry.CornerRadiusCallbackToken);
            entry.CornerRadiusCallbackToken = 0;
        }
        if (entry.BorderThicknessCallbackToken != 0)
        {
            button.UnregisterPropertyChangedCallback(Control.BorderThicknessProperty, entry.BorderThicknessCallbackToken);
            entry.BorderThicknessCallbackToken = 0;
        }
        _lookup.Remove(button);
        _entries.Remove(entry);
    }

    internal void SetPinnedHighlight(Button button, bool pinned)
    {
        if (!_lookup.TryGetValue(button, out var entry) || entry.IsPinnedHighlight == pinned)
            return;

        entry.IsPinnedHighlight = pinned;
        ApplyEntryState(entry, animate: true);
    }

    internal void SyncCornerRadius(Button button)
    {
        if (_lookup.TryGetValue(button, out var entry))
            SyncEntryGeometry(entry);
    }

    internal void SyncAllCornerRadii()
    {
        foreach (var entry in _entries)
            SyncEntryGeometry(entry);
    }

    internal void UpdateTheme(LauncherPalette palette, bool highContrast, bool reduceMotion)
    {
        _palette = palette;
        _hasPalette = true;
        _highContrast = highContrast;
        _reduceMotion = reduceMotion;

        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            ApplyEntryPalette(entry);
            ApplyEntryState(entry, animate: false);
        }
    }

    /// <summary>
    /// 「启动器动态效果」的极速档：焦点霜化本来是一层 AcrylicBrush 模糊，
    /// 这里换成同色同透明度的实色，焦点提示还在，但不再参与模糊合成。
    /// </summary>
    internal void SetMotionEffects(AppearanceMotionEffects effects)
    {
        if (_motionEffects == effects)
            return;

        _motionEffects = effects;
        foreach (var entry in _entries)
            ApplyEntryBrush(entry);
    }

    /// <summary>
    /// 焦点层当前挂的是不是真毛玻璃。AcrylicBrush 所在的节点只要参与 UIElement.Opacity 动画，
    /// WinUI 就把它塞进离屏 alpha 层，合成器取不到底图的那一帧退回近黑/空帧，
    /// 表现就是「弹幕展开、焦点切换时按钮上黑一下」。
    /// </summary>
    private static bool UsesAcrylic(FrostEntry entry) =>
        ReferenceEquals(entry.FrostLayer.Background, entry.FrostBrush);

    /// <summary>按当前档位决定焦点层用毛玻璃还是实色 tint；只在引用不同时才换，避免每帧重设背景。</summary>
    private void ApplyEntryBrush(FrostEntry entry)
    {
        if (_motionEffects == AppearanceMotionEffects.Speed)
        {
            entry.FrostTint ??= new SolidColorBrush();
            var tint = LauncherPalette.SpeedTint(entry.FrostBrush);
            if (entry.FrostTint.Color != tint)
                entry.FrostTint.Color = tint;
            if (!ReferenceEquals(entry.FrostLayer.Background, entry.FrostTint))
                entry.FrostLayer.Background = entry.FrostTint;
            return;
        }

        if (!ReferenceEquals(entry.FrostLayer.Background, entry.FrostBrush))
            entry.FrostLayer.Background = entry.FrostBrush;
    }

    private void ApplyEntryPalette(FrostEntry entry)
    {
        entry.Button.UseSystemFocusVisuals = _highContrast;
        SyncEntryGeometry(entry);

        if (_highContrast)
        {
            RestoreOriginalBorderBrush(entry);
            ApplyEntryBrush(entry);
            entry.FrostLayer.Opacity = 0;
            entry.FrostLayer.Visibility = Visibility.Collapsed;
            return;
        }

        Color focusBorderColor = entry.IsPrimaryAccent && _palette.IsDark
            ? LauncherPalette.Mix(_palette.Accent, Colors.White, 0.30)
            : _palette.AccentStrong;
        entry.FocusBorderBrush ??= new SolidColorBrush();
        if (entry.FocusBorderBrush.Color != focusBorderColor)
            entry.FocusBorderBrush.Color = focusBorderColor;

        if (entry.IsPrimaryAccent)
        {
            // Frosted Vice-Pink glass veil over the primary launch button.
            Color tint = _palette.IsDark
                ? LauncherPalette.Mix(_palette.Accent, Colors.White, 0.22)
                : LauncherPalette.Mix(_palette.Accent, Colors.White, 0.16);
            entry.FrostBrush.TintColor = tint;
            entry.FrostBrush.TintOpacity = _palette.IsDark ? 0.46 : 0.44;
            entry.FrostBrush.TintLuminosityOpacity = _palette.IsDark ? 0.56 : 0.62;
            entry.FrostBrush.FallbackColor = LauncherPalette.WithAlpha(tint, 210);
            entry.FrostLayer.BorderBrush = new SolidColorBrush(
                LauncherPalette.WithAlpha(Colors.White, _palette.IsDark ? (byte)165 : (byte)195));
        }
        else
        {
            // Whole-button translucent frosted glass highlight blurring the backdrop behind the button.
            Color tint = _palette.IsDark
                ? LauncherPalette.Mix(_palette.Surface, _palette.Accent, 0.34)
                : LauncherPalette.Mix(_palette.Surface, _palette.Accent, 0.26);
            entry.FrostBrush.TintColor = tint;
            entry.FrostBrush.TintOpacity = _palette.IsDark ? 0.46 : 0.38;
            entry.FrostBrush.TintLuminosityOpacity = _palette.IsDark ? 0.56 : 0.68;
            entry.FrostBrush.FallbackColor = LauncherPalette.WithAlpha(tint, _palette.IsDark ? (byte)196 : (byte)184);
            entry.FrostLayer.BorderBrush = new SolidColorBrush(
                LauncherPalette.WithAlpha(_palette.AccentStrong, _palette.IsDark ? (byte)115 : (byte)95));
        }

        ApplyEntryBrush(entry);
    }

    private void ApplyEntryState(FrostEntry entry, bool animate)
    {
        if (_highContrast)
        {
            entry.OpacityStoryboard?.Stop();
            entry.OpacityStoryboard = null;
            entry.FrostLayer.Opacity = 0;
            entry.FrostLayer.Visibility = Visibility.Collapsed;
            RestoreOriginalBorderBrush(entry);
            if (entry.IsPrimaryAccent && entry.OriginalBackground is not null)
                entry.Button.Background = entry.OriginalBackground;
            return;
        }

        bool active = entry.IsActive;
        SyncEntryGeometry(entry);
        if (HasBorder(entry.Button.BorderThickness) && entry.FocusBorderBrush is not null)
        {
            if (active)
            {
                if (!ReferenceEquals(entry.Button.BorderBrush, entry.FocusBorderBrush))
                    SaveOriginalBorderBrush(entry);
                entry.Button.BorderBrush = entry.FocusBorderBrush;
            }
            else
            {
                RestoreOriginalBorderBrush(entry);
            }
        }
        else
        {
            RestoreOriginalBorderBrush(entry);
        }

        if (entry.IsPrimaryAccent)
        {
            // Let the real AcrylicBrush blur through the button when focused; restore solid accent when unfocused.
            if (active)
            {
                if (entry.Button.Background is not SolidColorBrush { Color.A: 0 })
                    entry.OriginalBackground = entry.Button.Background;
                entry.Button.Background = new SolidColorBrush(Colors.Transparent);
            }
            else if (entry.OriginalBackground is not null)
            {
                entry.Button.Background = entry.OriginalBackground;
            }
        }

        double targetOpacity = active ? 1.0 : 0.0;
        entry.OpacityStoryboard?.Stop();
        entry.OpacityStoryboard = null;

        // 毛玻璃档干脆不做淡入淡出：AcrylicBrush 参与 UIElement.Opacity 动画时，
        // 合成器取不到底图的那一帧会闪黑，弹幕面板展开/收起这种高频焦点切换上肉眼可见。
        // 状态确定后一次性出现/消失，动画期窗口内霜化层始终是折叠的。
        if (!animate || _reduceMotion || !entry.FrostLayer.IsLoaded || UsesAcrylic(entry))
        {
            entry.FrostLayer.Opacity = targetOpacity;
            entry.FrostLayer.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        // Collapse dormant AcrylicBrush nodes whenever inactive so WinUI's PointerOver VisualState
        // on the parent Button never forces DirectComposition to re-sample an invisible backdrop brush.
        if (!active && entry.FrostLayer.Visibility == Visibility.Collapsed)
        {
            entry.FrostLayer.Opacity = 0;
            return;
        }

        if (active)
            entry.FrostLayer.Visibility = Visibility.Visible;

        var animation = new DoubleAnimation
        {
            From = entry.FrostLayer.Opacity,
            To = targetOpacity,
            Duration = TimeSpan.FromMilliseconds(active ? 185 : 150),
            EasingFunction = new CubicEase { EasingMode = active ? EasingMode.EaseOut : EasingMode.EaseIn },
        };
        Storyboard.SetTarget(animation, entry.FrostLayer);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        entry.OpacityStoryboard = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(entry.OpacityStoryboard, storyboard))
                return;
            entry.FrostLayer.Opacity = targetOpacity;
            if (!active)
                entry.FrostLayer.Visibility = Visibility.Collapsed;
            entry.OpacityStoryboard = null;
            storyboard.Stop();
            ApplyEntryBrush(entry);
        };
        storyboard.Begin();
    }
}
