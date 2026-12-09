using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 弹窗配色：主窗口调色板（或设置页画刷）转成 ContentDialog 需要的颜色集合。
/// 圆角跟随窗口风格，暗色跟随调色板，避免弹窗和主界面两套观感。
/// </summary>
internal readonly record struct LauncherDialogTheme(
    Color Surface,
    Color Line,
    Color Title,
    Color Text,
    Color Muted,
    Color Accent,
    Color OnAccent,
    bool IsDark,
    bool Rounded)
{
    internal static LauncherDialogTheme FromPalette(LauncherPalette palette, bool rounded) =>
        new(palette.Surface, palette.Line, palette.Text, palette.Text, palette.Muted, palette.AccentStrong,
            palette.AccentText, palette.IsDark, rounded);

    /// <summary>设置页只有画刷：暗色按卡片底色的亮度推断，圆角默认跟主窗口一致。</summary>
    internal static LauncherDialogTheme FromBrushes(Brush surface, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, bool rounded)
    {
        Color card = ColorOf(surface, Colors.White);
        Color accentColor = ColorOf(accent, Colors.DodgerBlue);
        return new LauncherDialogTheme(
            card,
            ColorOf(line, Colors.Gray),
            ColorOf(title, Colors.Black),
            ColorOf(text, Colors.Black),
            ColorOf(muted, Colors.Gray),
            accentColor,
            ContrastOn(accentColor),
            Luminance(card) < 0.45,
            rounded);
    }

    /// <summary>外壳把 ControlCornerRadius 写成 0 就是直角模式，弹窗跟着走。</summary>
    internal static bool RoundedFromResources() =>
        Application.Current.Resources.TryGetValue("ControlCornerRadius", out object? value)
        && value is CornerRadius radius
        && radius.TopLeft > 0;

    internal static Color ColorOf(Brush? brush, Color fallback) =>
        brush is SolidColorBrush solid ? solid.Color : fallback;

    /// <summary>强调色上的文字颜色：亮底用黑字，暗底用白字。</summary>
    internal static Color ContrastOn(Color background) => Luminance(background) > 0.55 ? Colors.Black : Colors.White;

    internal static double Luminance(Color color) =>
        (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255d;
}

/// <summary>
/// 所有应用内弹窗的统一工厂：背景 / 边框 / 标题字色 / 正文 / 按钮强调色都走调色板，
/// 主题跟随 <see cref="LauncherDialogTheme.IsDark"/>，圆角跟随窗口风格。
/// </summary>
internal static class LauncherDialog
{
    internal static ContentDialog Create(XamlRoot root, LauncherDialogTheme theme, string title, object content,
        string? primaryButtonText = null, string? secondaryButtonText = null, string? closeButtonText = null,
        ContentDialogButton defaultButton = ContentDialogButton.Primary)
    {
        // 液态玻璃档：弹窗是 HIG 里最典型的玻璃层（sheet / alert），背景换成亚克力、
        // 边缘换成高光渐变、圆角按玻璃系数放大；其余档保持原来的实色面板。
        bool glass = LauncherGlass.Active;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = theme.IsDark ? ElementTheme.Dark : ElementTheme.Light,
            Background = glass
                ? LauncherGlass.Surface(theme.Surface, LauncherGlass.Variant.Regular)
                : new SolidColorBrush(theme.Surface),
            BorderBrush = glass
                ? LauncherGlass.EdgeStroke(theme.IsDark)
                : new SolidColorBrush(theme.Line),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(theme.Rounded ? LauncherGlass.Radius(10) : 0),
            Title = new TextBlock
            {
                Text = title,
                FontSize = 18,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(theme.Title),
                TextWrapping = TextWrapping.Wrap,
            },
            Content = content,
            DefaultButton = defaultButton,
        };

        if (primaryButtonText is not null)
            dialog.PrimaryButtonText = primaryButtonText;
        if (secondaryButtonText is not null)
            dialog.SecondaryButtonText = secondaryButtonText;
        if (closeButtonText is not null)
            dialog.CloseButtonText = closeButtonText;

        // 模板里的默认画刷不会因为我们给元素赋值就跟着变，这里直接覆盖模板用到的几个键。
        // 玻璃档复用 dialog.Background 那个实例：模板再画一层同色实底会把玻璃压成实色。
        SolidColorBrush accent = new(theme.Accent);
        SolidColorBrush onAccent = new(theme.OnAccent);
        dialog.Resources["ContentDialogBackground"] = dialog.Background;
        dialog.Resources["ContentDialogBorderBrush"] = dialog.BorderBrush;
        dialog.Resources["ContentDialogTopOverlay"] = new SolidColorBrush(Colors.Transparent);
        dialog.Resources["ContentDialogSeparatorBorderBrush"] = new SolidColorBrush(theme.Line);
        dialog.Resources["AccentButtonBackground"] = accent;
        dialog.Resources["AccentButtonBackgroundPointerOver"] = accent;
        dialog.Resources["AccentButtonBackgroundPressed"] = accent;
        dialog.Resources["AccentButtonForeground"] = onAccent;
        dialog.Resources["AccentButtonForegroundPointerOver"] = onAccent;
        dialog.Resources["AccentButtonForegroundPressed"] = onAccent;
        return dialog;
    }

    /// <summary>可滚动的正文（错误详情、更新日志都走这里）。</summary>
    internal static ScrollViewer Scroll(object content, double maxHeight = 340) => new()
    {
        Content = content,
        MaxHeight = maxHeight,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    /// <summary>一段弹窗正文：默认正文字号，<paramref name="monospace"/> 时用等宽（日志 / 堆栈）。</summary>
    internal static TextBlock Text(string text, LauncherDialogTheme theme, bool monospace = false, double fontSize = 13) =>
        new()
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontSize = monospace ? Math.Min(fontSize, 12) : fontSize,
            Foreground = new SolidColorBrush(theme.Text),
            FontFamily = monospace
                ? new FontFamily("Consolas, Segoe UI Variable Text, Segoe UI")
                : new FontFamily("Segoe UI Variable Text, Segoe UI"),
        };
}
