using System.Numerics;
using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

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
    private bool _armed;
    private bool _paletteSet;
    private Color _lastSoft;
    private Color _lastLine;
    private bool _restoreGlass;
    private bool _brushSaysGlass;
    private bool _themeDeniedLogged;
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

            // 兜底猜测：宿主会持久化调色板覆盖，有 Soft 键就说明上次在玻璃档。
            // 玩家显式选择在 CreateOverlay 里读到（那里才有 IPluginSettings）。
            _brushSaysGlass = _theme.BrushOverrides.ContainsKey(ThemeBrushKeys.Soft);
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

        // 玩家显式选过的档优先（host = 系统样式）；只有从没选过才回到调色板猜测，
        // 否则「选过 Windows 11、后来又残留画刷覆盖」的机器会一启动就跳回玻璃。
        string? saved = context.Settings.Get(SettingKey);
        if (saved is null ? _brushSaysGlass : string.Equals(saved, GlassValue, StringComparison.OrdinalIgnoreCase))
            _restoreGlass = true;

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
        if (_anchor?.XamlRoot?.Content is not FrameworkElement page)
            return;

        // 宿主是先改画刷、发 Changed、再继续给设置卡片套自己的样式；
        // 在事件里同步重刷会被它随后那一步盖回去。排到 Low 优先级，等它这一轮收工再刷。
        if (_queue is not null &&
            _queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                // 排队期间玩家可能已经切回宿主档：那时不能再把漆刷回去。
                if (_glassOn)
                    Apply(page, force: true);
            }))
        {
            // 宿主那一轮收工后还会再套一次自己的卡片样式（实测把漆盖掉，像素回到原色），
            // 所以再补一次延后重刷。只补一次，不做持续轮询，否则就是 400ms 一次的重绘风暴。
            ScheduleRepaint(300);
            return;
        }

        Apply(page, force: true);
    }

    /// <summary>
    /// 一次性延后重刷：抢在宿主最后一步样式套用之后落漆。
    /// </summary>
    private void ScheduleRepaint(int delayMs)
    {
        if (_queue is null)
            return;

        DispatcherQueueTimer timer = _queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(delayMs);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_glassOn && _anchor?.XamlRoot?.Content is FrameworkElement page)
                Apply(page, force: true);
        };
        timer.Start();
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
        // 窗口隐藏再显示时 Restore 会把漆清掉，但「玩家选的是玻璃档」这个意图要留住，
        // 否则重新加载后永久停在 Windows 11。
        _restoreGlass |= _glassOn;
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

            // 玩家正拉着下拉时绝不能动选中项：Tick 一旦把 SelectedItem 按回玻璃，
            // 等于替玩家重选，表现为「切到 Windows 11 又自己跳回 Liquid Glass」。
            if (_armed)
                return;

            // 设置页关掉后整棵子树被丢掉，缓存里那个 ComboBox 已经脱离视觉树：
            // 必须重新找，否则新下拉永远只有宿主那两项。
            if (_combo is null || _combo.XamlRoot is null)
            {
                DetachCombo();
                _combo = FindCombo(root);
            }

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
                _silent = true;
                try
                {
                    _combo.SelectedItem = FindGlassItem(_combo);
                }
                finally
                {
                    _silent = false;
                }

                // 静默换选中项不会走 Combo_DropDownClosed，光改下拉不改画面：
                // 只在"还没刷过漆"时补一次，避免宿主每次写回都触发一轮全量重刷。
                if (!_glassOn && root.Content is FrameworkElement restoredPage)
                    Apply(restoredPage, force: true);
            }

            // Stop() 里 Restore() 会把漆擦掉、但把意图留在 _restoreGlass；选中项此时
            // 可能已经是玻璃项，光靠 SelectionChanged 那条路就永远补不回来。
            bool wantPaint = _restoreGlass || _glassOn;
            _restoreGlass = false;

            if (wantPaint && root.Content is FrameworkElement page)
            {
                if (!_glassOn || pageRebuilt || page.ActualTheme != _appliedTheme)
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
        // 幂等重订阅：Stop() 里 DetachCombo 退过订，项已存在时不能跳过订阅。
        // 意图只认「玩家自己动手」：宿主重建设置页时程序化的开合也会走 Opened/Closed，
        // 拿 Opened 当信号会在启动那一刻就把玻璃档写成 host（实测启动即两条 want=False）。
        combo.PointerPressed -= Combo_UserPoked;
        combo.PointerPressed += Combo_UserPoked;
        combo.KeyDown -= Combo_UserKeyed;
        combo.KeyDown += Combo_UserKeyed;
        combo.DropDownClosed -= Combo_DropDownClosed;
        combo.DropDownClosed += Combo_DropDownClosed;

        if (FindGlassItem(combo) is not null)
            return;

        combo.Items.Add(new ComboBoxItem
        {
            Tag = GlassTag,
            Content = GlassLabel,
        });
        _overlay?.Log.Info("[liquid-glass] 已把 Liquid Glass 追加到窗口风格下拉");
    }

    private void DetachCombo()
    {
        if (_combo is not null)
        {
            _combo.PointerPressed -= Combo_UserPoked;
            _combo.KeyDown -= Combo_UserKeyed;
            _combo.DropDownClosed -= Combo_DropDownClosed;
        }
        _armed = false;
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

    // 意图只认「玩家自己按下下拉」：程序化开合（宿主重建面板时的写回）不该产生意图。
    private void Combo_UserPoked(object sender, PointerRoutedEventArgs e) => _armed = true;

    private void Combo_UserKeyed(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Space or VirtualKey.Enter or VirtualKey.F4)
            _armed = true;
    }

    private void Combo_DropDownClosed(object? sender, object args)
    {
        if (_silent || !_armed || sender is not ComboBox combo)
            return;

        _armed = false;
        bool want = IsGlassSelected(combo);
        _overlay?.Log.Info($"[liquid-glass] 选择变更：want={want}");
        _overlay?.Settings.Set(SettingKey, want ? GlassValue : HostValue);
        _overlay?.Settings.Save();

        if (want)
            Apply(_anchor?.XamlRoot?.Content as FrameworkElement);
        else
            Restore();

        // 实时生效：宿主这一轮还会套自己的样式，延后 120ms 补一次，
        // 玩家不用关掉设置页再重新打开才看到变化。
        ScheduleRepaint(120);
    }

    // ---------------------------------------------------------------- 玻璃配方

    private void Apply(FrameworkElement? page, bool force = false)
    {
        if (page is null)
            return;

        // 宿主每次重绘都会 RaiseThemeChanged，无条件全量重刷会掉帧：状态没变就不动。
        if (!force && _glassOn && ReferenceEquals(page, _paintedPage) &&
            page.ActualTheme == _appliedTheme && _borders.Count > 0 && !AnyDetached())
            return;

        Restore(keepPalette: true);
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

        _overlay?.Log.Info($"[liquid-glass] apply force={force} borders={_borders.Count} combos={_combos.Count} dark={dark}");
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

            // 值没变、且宿主手上还是这一套时才跳过：OverrideBrush 会让宿主重绘、重绘又回到
            // Theme_Changed，反复写同样的颜色会把这条链变成自激循环（日志里 180ms 一次的
            // apply 就是它）；但 Restore() 会清掉宿主的覆盖，所以必须确认覆盖还在才敢跳过。
            bool stillSet =
                _theme.BrushOverrides.TryGetValue(ThemeBrushKeys.Soft, out Color current) && current == soft;
            if (stillSet && _paletteSet && soft == _lastSoft && line == _lastLine)
                return;

            _paletteSet = true;
            _lastSoft = soft;
            _lastLine = line;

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

    private void Restore(bool keepPalette = false)
    {
        foreach (PaintedBorder p in _borders)
            p.Restore();
        _borders.Clear();
        foreach (PaintedCombo p in _combos)
            p.Restore();
        _combos.Clear();

        if (!keepPalette)
        {
            try
            {
                _theme?.ClearBrushOverrides();
            }
            catch
            {
                // 宿主没有该能力时忽略：视觉树已经还原干净了。
            }
        }

        _glassOn = false;
    }

    /// <summary>
    /// 卡片判定：圆角 ≥ 10、内边距 ≥ 12。不再要求带 Style —— 主页卡片是代码里 new 出来的
    /// Border（不带 Style），以前被这条排掉，主页只有调色板变色、没有玻璃。
    /// 头像胶囊是 8,6 的 Padding、按钮虽然半径 32 但内边距小，仍然被排掉。
    /// </summary>
    private static bool LooksLikeCard(Border border) =>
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
    private bool AnyDetached()
    {
        foreach (PaintedBorder painted in _borders)
        {
            if (!painted.IsAttached)
                return true;
        }

        return false;
    }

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
