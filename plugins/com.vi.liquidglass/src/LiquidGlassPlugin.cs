using System.Numerics;
using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherV.LiquidGlass;

/// <summary>
/// Liquid Glass 的插件实现（契约 v5），不再 fork 宿主代码。
///
/// 双通道：
/// 1) 配色走官方 <see cref="IThemeService"/>：<c>OverrideBrush</c> 换的是宿主自己用来画
///    表面/描边的同一套调色板，宿主自己重绘，跨版本最稳；
/// 2) 质感走 overlay 视觉树：亚克力、1px 边、ThemeShadow 浮起、大圆角，以及往
///    「窗口风格」下拉里追加第四项——官方通道没有这些（<c>AppearanceWindowStyle</c> 是
///    internal 枚举，快照的 WindowStyle 只读）。
///
/// 不写 appearance.json：宿主按名字反序列化枚举（allowIntegerValues:false），上游没有
/// LiquidGlass 这个名字，写进去会让宿主下次启动直接抛。状态只存插件自己的 settings。
/// 下拉项的 Tag 落到宿主 SelectionChanged 里 Enum.TryParse 失败会被静默忽略。
/// </summary>
public sealed class LiquidGlassPlugin : ILauncherPlugin, IOverlaySurfaceProvider
{
    private const string GlassTag = "LiquidGlass";
    private const string GlassLabel = "Liquid Glass";
    private const string SettingKey = "windowStyle";
    private const string GlassValue = "liquid-glass";
    private const string HostValue = "host";

    private const double CardRadius = 16;
    private const double ControlRadius = 10;
    private const double GlowZ = 18;

    private IPluginHost? _host;
    private IOverlayContext? _overlay;
    private IThemeService? _theme;
    private Canvas? _anchor;
    private DispatcherQueue? _queue;
    private DispatcherQueueTimer? _timer;
    private ComboBox? _combo;
    private ElementTheme _appliedTheme;
    private bool _glassOn;
    private bool _silent;
    private bool _themeDeniedLogged;
    private bool _restoreGlass;
    private FrameworkElement? _paintedPage;
    private int _misses;

    private readonly List<PaintedBorder> _borders = [];
    private readonly List<PaintedCombo> _combos = [];

    public void Initialize(IPluginHost host)
    {
        _host = host;

        try
        {
            _theme = host.Theme;
            _theme.Changed += Theme_Changed;

            // 宿主自己会持久化调色板覆盖：只要有 Soft 这一键，上次就是玻璃档，直接恢复。
            _restoreGlass = _theme.BrushOverrides.ContainsKey(ThemeBrushKeys.Soft);
        }
        catch (Exception ex)
        {
            // 宿主是契约 v3/v4（没有 Theme 成员）时这里会 MissingMethodException。
            // 插件照常按视觉树刷玻璃，只是不碰调色板。
            _theme = null;
            host.Log.Info($"[liquid-glass] 宿主没有 IThemeService（{ex.GetType().Name}），配色退化为视觉树直改");
        }
    }

    public FrameworkElement? CreateOverlay(IOverlayContext context)
    {
        _overlay = context;
        _queue = DispatcherQueue.GetForCurrentThread();

        // 1x1 透明 Canvas 只是"我在视觉树里"的锚点：不占位、不吃点击。
        _anchor = new Canvas
        {
            Width = 1,
            Height = 1,
            IsHitTestVisible = false,
            Opacity = 0,
        };
        context.SetHitTestVisible(false);

        _anchor.Loaded += (_, _) => Start();
        _anchor.Unloaded += (_, _) => Stop();
        return _anchor;
    }

    public void Shutdown()
    {
        if (_theme is not null)
            _theme.Changed -= Theme_Changed;

        Stop();
        Restore();
        _theme = null;
        _anchor = null;
        _overlay = null;
        _host = null;
    }

    private void Theme_Changed(object? sender, ThemeChangedEventArgs args)
    {
        if (!_glassOn)
            return;
        if (_anchor?.XamlRoot?.Content is FrameworkElement page)
            Apply(page);
    }

    private void Start()
    {
        if (_queue is null)
        {
            _overlay?.Log.Warn("[liquid-glass] 没有 UI 线程队列，浮层不启动");
            return;
        }

        _timer ??= CreateTimer();
        _timer.Start();
        _overlay?.Log.Info($"[liquid-glass] 浮层已启动 xamlRoot={(_anchor?.XamlRoot is null ? "null" : "ok")}");
        Tick();
    }

    private void Stop()
    {
        _timer?.Stop();
        DetachCombo();
        Restore();
    }

    private DispatcherQueueTimer CreateTimer()
    {
        DispatcherQueueTimer timer = _queue!.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(400);
        timer.IsRepeating = true;
        timer.Tick += (_, _) => Tick();
        return timer;
    }

    /// <summary>
    /// 设置页是懒加载的（关掉后整棵子树会被丢掉、再打开是新的 ComboBox），所以每 400ms
    /// 重新找一次，比挂事件更稳：上游改刷新时机也不会漏。
    /// </summary>
    private void Tick()
    {
        try
        {
            XamlRoot? root = _anchor?.XamlRoot;
            if (root is null)
                return;

            _combo ??= FindCombo(root);
            if (_combo is null)
            {
                if (_misses++ < 3)
                    _overlay?.Log.Warn("[liquid-glass] 还没找到 WindowStyleComboBox，浮层宿主可能还没进视觉树");
                if (_glassOn)
                    Restore();
                return;
            }

            EnsureGlassItem(_combo);

            // 宿主重建设置页/重画外观会把 SelectedIndex 写回枚举值，脏掉的是"选中项"而不是
            // 我们的意图；这里按回玻璃项，并顺手把漆重新刷一遍（宿主刷新会把子元素换成新的）。
            bool pageRebuilt = root.Content is FrameworkElement current &&
                (!ReferenceEquals(current, _paintedPage) || AnyDetached());

            if ((_restoreGlass || _glassOn) && !IsGlassSelected(_combo))
            {
                _restoreGlass = false;
                _silent = true;
                _combo.SelectedItem = FindGlassItem(_combo);
                _silent = false;
            }

            if (_glassOn && root.Content is FrameworkElement page)
            {
                if (pageRebuilt || page.ActualTheme != _appliedTheme)
                    Apply(page);
            }
        }
        catch (Exception ex)
        {
            _overlay?.Log.Warn($"[liquid-glass] tick: {ex.Message}");
        }
    }

    private static ComboBox? FindCombo(XamlRoot root)
    {
        if (root.Content is not DependencyObject content)
            return null;
        foreach (ComboBox combo in Descendants<ComboBox>(content))
        {
            if (AutomationProperties.GetAutomationId(combo) == "WindowStyleComboBox")
                return combo;
        }
        return null;
    }

    private void EnsureGlassItem(ComboBox combo)
    {
        if (FindGlassItem(combo) is not null)
            return;

        combo.Items.Add(new ComboBoxItem
        {
            Tag = GlassTag,
            Content = GlassLabel,
        });
        combo.SelectionChanged += Combo_SelectionChanged;
        _overlay?.Log.Info("[liquid-glass] 已把 Liquid Glass 追加到窗口风格下拉");
    }

    private void DetachCombo()
    {
        if (_combo is not null)
            _combo.SelectionChanged -= Combo_SelectionChanged;
        _combo = null;
    }

    private static ComboBoxItem? FindGlassItem(ComboBox combo)
    {
        foreach (object? item in combo.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && tag == GlassTag)
                return (ComboBoxItem)item;
        }
        return null;
    }

    private static bool IsGlassSelected(ComboBox combo) =>
        combo.SelectedItem is ComboBoxItem { Tag: string tag } && tag == GlassTag;

    private void Combo_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_silent)
            return;

        bool want = sender is ComboBox combo && IsGlassSelected(combo);
        _overlay?.Settings.Set(SettingKey, want ? GlassValue : HostValue);
        _overlay?.Settings.Save();

        if (want)
            Apply(_anchor?.XamlRoot?.Content as FrameworkElement);
        else
            Restore();
    }

    // ---------------------------------------------------------------- 玻璃配方

    private void Apply(FrameworkElement? page)
    {
        if (page is null)
            return;

        Restore();
        _glassOn = true;
        _appliedTheme = page.ActualTheme;
        _paintedPage = page;

        bool dark = _theme?.Current.IsDark ?? page.ActualTheme == ElementTheme.Dark;
        Color tint = Tint(dark);
        Color ink = dark ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 22, 24, 32);

        ApplyPalette(tint, ink, dark);

        foreach (Border border in Descendants<Border>(page))
        {
            if (!LooksLikeCard(border))
                continue;

            _borders.Add(new PaintedBorder(border));
            border.Background = Acrylic(tint, dark ? 0.34 : 0.42);
            border.BorderBrush = Solid(WithAlpha(ink, dark ? 0.18 : 0.14));
            border.BorderThickness = new Thickness(1);
            if (border.CornerRadius.TopLeft < CardRadius)
                border.CornerRadius = new CornerRadius(CardRadius);

            // 浮起：ThemeShadow + Z 位移。
            try
            {
                border.Shadow = new ThemeShadow();
                border.Translation = new Vector3(0, 0, (float)GlowZ);
            }
            catch
            {
                // 个别运行时版本对 ThemeShadow 有限制，失败就只保留玻璃、不要阴影。
            }
        }

        foreach (ComboBox combo in Descendants<ComboBox>(page))
        {
            _combos.Add(new PaintedCombo(combo));
            combo.Background = Acrylic(tint, dark ? 0.30 : 0.36);
            combo.BorderBrush = Solid(WithAlpha(ink, dark ? 0.22 : 0.16));
            combo.BorderThickness = new Thickness(1);
            if (combo.CornerRadius.TopLeft < ControlRadius)
                combo.CornerRadius = new CornerRadius(ControlRadius);
        }
    }

    /// <summary>
    /// 契约 v5 的官方通道：换宿主自己画表面/描边用的两个调色板键，宿主会自己重绘
    /// （主页卡片、面板、设置页外壳都跟着走同一套玻璃色），不必逐个控件去改。
    /// 需要 <c>theme.override</c> 能力 + 玩家「允许插件替换界面主题的颜色」开关，否则
    /// <c>OverrideBrush</c> 直接返回 false。
    /// </summary>
    private void ApplyPalette(Color tint, Color ink, bool dark)
    {
        if (_theme is null)
            return;

        try
        {
            Color soft = WithAlpha(tint, dark ? 0.55 : 0.78);
            Color line = WithAlpha(ink, dark ? 0.16 : 0.12);

            bool granted = _theme.OverrideBrush(ThemeBrushKeys.Soft, soft);
            _theme.OverrideBrush(ThemeBrushKeys.Line, line);

            if (!granted && !_themeDeniedLogged)
            {
                _themeDeniedLogged = true;
                _overlay?.Log.Warn(
                    "[liquid-glass] 调色板覆盖被拒（缺 theme.override 能力，或玩家没开主题替换开关），配色只留在视觉树这一层");
            }
        }
        catch (Exception ex)
        {
            _overlay?.Log.Warn($"[liquid-glass] OverrideBrush 失败：{ex.Message}");
        }
    }

    private void Restore()
    {
        foreach (PaintedBorder p in _borders)
            p.Restore();
        _borders.Clear();
        foreach (PaintedCombo p in _combos)
            p.Restore();
        _combos.Clear();

        try
        {
            _theme?.ClearBrushOverrides();
        }
        catch
        {
            // 宿主没有该能力时忽略：视觉树已经还原干净了。
        }

        _glassOn = false;
    }

    /// <summary>
    /// 卡片判定：定义了自己的 Style、圆角 ≥ 10、内边距 ≥ 12。头像胶囊是 8,6 的
    /// Padding、按钮虽然半径 32 但内边距小，都会被这条排掉。
    /// </summary>
    private static bool LooksLikeCard(Border border) =>
        border.Style is not null &&
        border.CornerRadius.TopLeft >= 10 &&
        border.Padding.Left >= 12;

    private static AcrylicBrush Acrylic(Color tint, double opacity) => new()
    {
        TintColor = tint,
        TintOpacity = opacity,
        FallbackColor = WithAlpha(tint, 0.92),
    };

    private static SolidColorBrush Solid(Color color) => new(color);

    private static Color Tint(bool dark) => dark
        ? Color.FromArgb(255, 32, 30, 38)
        : Color.FromArgb(255, 252, 250, 253);

    private static Color WithAlpha(Color color, double alpha) => Color.FromArgb(
        (byte)Math.Clamp(alpha * 255, 0, 255), color.R, color.G, color.B);

    // ---------------------------------------------------------------- 视觉树

    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (T nested in Descendants<T>(child))
                yield return nested;
        }
    }

    /// <summary>宿主刷新后子元素会被换掉，用 XamlRoot 是否还在判断漆有没有失效。</summary>
    private bool AnyDetached() => _borders.Count > 0 && _borders[0].IsAttached is false;

    private sealed class PaintedBorder(Border target)
    {
        private readonly Brush? _background = target.Background;
        private readonly Brush? _borderBrush = target.BorderBrush;
        private readonly Thickness _borderThickness = target.BorderThickness;
        private readonly CornerRadius _cornerRadius = target.CornerRadius;
        private readonly Shadow? _shadow = target.Shadow;
        private readonly Vector3 _translation = target.Translation;

        public bool IsAttached => target.XamlRoot is not null;

        public void Restore()
        {
            target.Background = _background;
            target.BorderBrush = _borderBrush;
            target.BorderThickness = _borderThickness;
            target.CornerRadius = _cornerRadius;
            target.Shadow = _shadow;
            target.Translation = _translation;
        }
    }

    private sealed class PaintedCombo(ComboBox target)
    {
        private readonly Brush? _background = target.Background;
        private readonly Brush? _borderBrush = target.BorderBrush;
        private readonly Thickness _borderThickness = target.BorderThickness;
        private readonly CornerRadius _cornerRadius = target.CornerRadius;

        public void Restore()
        {
            target.Background = _background;
            target.BorderBrush = _borderBrush;
            target.BorderThickness = _borderThickness;
            target.CornerRadius = _cornerRadius;
        }
    }
}
