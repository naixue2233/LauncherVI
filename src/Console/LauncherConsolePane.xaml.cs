using System.IO;
using System.Text;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;
using Color = Windows.UI.Color;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

/// <summary>
/// 运行日志的二级界面（与设置面板同级的应用内覆盖页），由标题栏右侧的日志按钮打开。
/// <para>
/// 这一页只读两个会话：上一次启动（<c>launcherlog_old.txt</c> 的最后一段）和这一次启动
/// （<c>launcher.log</c>），各自只取尾部若干行。以前是把整份 launcher.log 读进控件，
/// 文件长到几 MB 之后点开就是几秒的卡死，所以现在：读盘在后台线程、字节数和行数都有上限、
/// 打开时先显示「正在载入…」再填内容。
/// </para>
/// 关闭只影响视图，永远不会停止它正在观察的任务。
/// </summary>
public sealed partial class LauncherConsolePane : UserControl
{
    private const double PaneWidthValue = 660;

    /// <summary>
    /// 每个会话最多显示的行数：两个会话合起来 800 行，够看清一次启动的来龙去脉，
    /// 又不至于把 UI 树撑到掉帧。
    /// </summary>
    private const int MaxLinesPerSession = 400;

    /// <summary>
    /// 每个会话最多读的字节数。400 行中文日志大约 40–70 KB，256 KB 是给超长行留的余量；
    /// 这条上限也挡住了「一行几十 KB」的端口输出。
    /// </summary>
    private const int MaxBytesPerSession = 256 * 1024;

    /// <summary>实时追加时每次最多读的字节数：一次预编译可能瞬间刷上千行，读多了解析就卡 UI。</summary>
    private const int MaxBytesPerPump = 64 * 1024;

    /// <summary>正文里已渲染的「本次会话」行。超过上限就从最老的开始丢。</summary>
    private readonly List<string> _currentLines = [];
    private readonly List<TextBlock> _currentBlocks = [];
    /// <summary>「上次会话」的行。它是历史，不会增长，只在重读时整体替换。</summary>
    private readonly List<string> _previousLines = [];

    /// <summary>打开面板的时刻（Stopwatch 时间戳）。载入完成后写一行耗时进日志，
    /// 验收「点开多久有内容」靠它，而不是靠外部 UIA 轮询的进程启动开销。</summary>
    private long _openTimestamp;

    private DispatcherQueueTimer? _pumpTimer;
    private Storyboard? _activeStoryboard;
    private bool _isOpen;
    private bool _isClosing;
    private bool _loaded;
    private long _currentOffset;
    private int _loadToken;
    private DateTime _previousAt;
    private DateTime _currentAt;
    private bool _previousTruncated;
    private bool _currentTruncated;
    private HintState _hint = HintState.None;
    private bool _reduceMotion;
    private AppearanceMotionEffects _motionEffects = AppearanceMotionEffects.Full;
    private bool _highContrast;
    private SolidColorBrush? _backdropSpeedTint;
    private SolidColorBrush? _paneSpeedTint;
    private int _animationGeneration;
    private Func<string, string> _text = key => key;

    private Brush _logTextBrush = new SolidColorBrush(Colors.White);
    private Color _levelInfo;
    private Color _levelWarn;
    private Color _levelError;
    private Color _levelDebug;

    private Control? _returnFocus;

    /// <summary>正文中央那条提示现在在说什么 —— 换语言 / 换主题时按它重取文案。</summary>
    private enum HintState
    {
        None,
        Loading,
        Empty,
        Cleared,
    }

    public LauncherConsolePane()
    {
        InitializeComponent();
        FollowCheck.IsChecked = true;
        LogModeCheck.IsChecked = LauncherRuntime.Settings.Ui.LogMode;
        LogModeCheck.Checked += (_, _) => SetLogMode(true);
        LogModeCheck.Unchecked += (_, _) => SetLogMode(false);
        // 自动滚动是阅读偏好，只活在这个面板里：勾上就跟着末尾走，不写进设置文件。
        FollowCheck.Checked += (_, _) => ScrollToEnd();
        PaneTranslation.X = PaneWidthValue;
        Loaded += (_, _) =>
        {
            if (_isOpen)
                StartPump();
        };
        Unloaded += (_, _) => StopPump();
    }

    internal event EventHandler? Dismissed;

    /// <summary>
    /// 面板请求一声界面音效（当前只有 "back"）。播放器、音效档位和包查找都只在外壳
    /// （MainWindow.PlayThemeSound）里有一份，这里只报告「用户做了这个手势」，
    /// 免得每个面板自己造一套播放逻辑。
    /// </summary>
    internal event EventHandler<string>? SoundRequested;

    internal bool IsOpen => _isOpen;

    private string Text(string key) => _text(key);

    /// <summary>应用文案与调色板。外壳在初始化与主题切换时调用。</summary>
    internal void ApplyLocalization(LauncherText text)
    {
        _text = text.Get;
        PaneHeading.Text = Text("consoleHeading");
        PaneSubtitle.Text = Text("consoleSubtitle");
        ClearButton.Content = Text("consoleClear");
        CopyButton.Content = Text("consoleCopy");
        ExportButton.Content = Text("consoleExport");
        CancelAllButton.Content = Text("moreCancelAll");
        FollowCheck.Content = Text("consoleFollow");
        LogModeCheck.Content = Text("consoleLogMode");
        // 返回与关闭都用图标，读屏 / 自动验收只能靠名字区分，所以两个名字不能一样。
        AutomationProperties.SetName(BackButton, Text("back"));
        AutomationProperties.SetName(CloseButton, Text("consoleClose"));
        ToolTipService.SetToolTip(BackButton, Text("back"));
        AutomationProperties.SetName(ClearButton, Text("consoleClear"));
        AutomationProperties.SetName(CopyButton, Text("consoleCopy"));
        AutomationProperties.SetName(CancelAllButton, Text("moreCancelAll"));
        AutomationProperties.SetName(FollowCheck, Text("consoleFollow"));
        AutomationProperties.SetName(LogModeCheck, Text("consoleLogMode"));
        ToolTipService.SetToolTip(LogModeCheck, Text("consoleLogModeHint"));
        ToolTipService.SetToolTip(CloseButton, Text("consoleClose"));
        // 文案换了以后分段头和提示都要重取：已渲染的日志行本身不用重画。
        UpdateSectionHeaders();
        ApplyHint();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, Brush accentSoft, Brush logSurface, Brush logText,
        Brush? backdrop = null, bool isDark = true, bool highContrast = false)
    {
        // 必须原地改 Color，不能替换 Resources 里的条目：
        // XAML 里的 {StaticResource} 在加载时就把 brush 对象抓走了，
        // 换字典条目只会让它们继续指向最初那个透明 brush，日志正文就看不见了。
        SetBrushColor("ConsoleSurfaceBrush", surface);
        SetBrushColor("ConsoleLineBrush", line);
        SetBrushColor("ConsoleTitleBrush", title);
        SetBrushColor("ConsoleTextBrush", text);
        SetBrushColor("ConsoleMutedBrush", muted);
        SetBrushColor("ConsoleAccentBrush", accent);
        SetBrushColor("ConsoleAccentSoftBrush", accentSoft);
        SetBrushColor("ConsoleLogBrush", logSurface);
        SetBrushColor("ConsoleLogTextBrush", logText);
        // 勾选框（自动滚动 / 日志模式）：未勾选用弱化描边，勾上用主题强调色 + 反色对勾。
        // 这三处颜色不进 Foreground —— 方框和对勾是模板里的主题笔刷，Foreground 只管文字。
        SetBrushColor("ConsoleCheckStrokeBrush", muted);
        SetBrushColor("ConsoleCheckFillBrush", accentSoft);
        SetBrushColor("ConsoleCheckAccentBrush", accent);
        SetBrushColor("ConsoleCheckGlyphBrush", surface);

        var surfaceBrush = (Brush)Resources["ConsoleSurfaceBrush"];
        var lineBrush = (Brush)Resources["ConsoleLineBrush"];
        var titleBrush = (Brush)Resources["ConsoleTitleBrush"];
        var textBrush = (Brush)Resources["ConsoleTextBrush"];
        var mutedBrush = (Brush)Resources["ConsoleMutedBrush"];
        var accentBrush = (Brush)Resources["ConsoleAccentBrush"];
        var accentSoftBrush = (Brush)Resources["ConsoleAccentSoftBrush"];
        _logTextBrush = (Brush)Resources["ConsoleLogTextBrush"];

        var logColor = ((SolidColorBrush)_logTextBrush).Color;
        // 级别色从正文色派生，保证任何主题下都能在深色面板上读清。
        _levelInfo = logColor;
        _levelWarn = Color.FromArgb(255, 255, 199, 107);
        _levelError = Color.FromArgb(255, 255, 143, 143);
        _levelDebug = LauncherPalette.Mix(logColor, ((SolidColorBrush)logSurface).Color, 0.35);

        PaneSurface.BorderBrush = lineBrush;
        Color elevatedColor = ((SolidColorBrush)surfaceBrush).Color;
        Color backdropBase = (backdrop as SolidColorBrush)?.Color ?? elevatedColor;
        Color backdropTint = highContrast
            ? backdropBase
            : isDark
                ? backdropBase
                : LauncherPalette.Mix(elevatedColor, backdropBase, 0.30);
        PaneAcrylic.TintColor = elevatedColor;
        PaneAcrylic.TintOpacity = highContrast ? 1 : isDark ? 0.88 : 0.88;
        PaneAcrylic.TintLuminosityOpacity = highContrast ? 1 : isDark ? 0.90 : 0.95;
        PaneAcrylic.FallbackColor = elevatedColor;
        BackdropAcrylic.TintColor = backdropTint;
        BackdropAcrylic.TintOpacity = highContrast ? 1 : isDark ? 0.48 : 0.50;
        BackdropAcrylic.TintLuminosityOpacity = highContrast ? 1 : isDark ? 0.62 : 0.82;
        BackdropAcrylic.FallbackColor = highContrast
            ? backdropBase
            : LauncherPalette.WithAlpha(LauncherPalette.Mix(backdropTint, elevatedColor, 0.18), isDark ? (byte)214 : (byte)222);
        _highContrast = highContrast;
        ApplySurfaceEffects();
        PaneHeading.Foreground = titleBrush;
        PaneSubtitle.Foreground = mutedBrush;
        HintText.Foreground = mutedBrush;
        PreviousHeader.Foreground = mutedBrush;
        CurrentHeader.Foreground = mutedBrush;
        FollowCheck.Foreground = mutedBrush;
        LogModeCheck.Foreground = mutedBrush;
        foreach (var button in new[] { CopyButton, ClearButton, CancelAllButton })
        {
            button.Background = accentSoftBrush;
            button.Foreground = textBrush;
            button.FocusVisualPrimaryBrush = accentBrush;
            button.FocusVisualSecondaryBrush = accentSoftBrush;
        }
        // 两个图标按钮（返回 / 关闭）保持无底色，只跟着弱化色走。
        foreach (var button in new[] { BackButton, CloseButton })
        {
            button.Background = new SolidColorBrush(Colors.Transparent);
            button.Foreground = mutedBrush;
            button.FocusVisualPrimaryBrush = accentBrush;
            button.FocusVisualSecondaryBrush = accentSoftBrush;
        }
        // 已渲染行的颜色也要跟着换（不重读文件，只按缓存的行重画）。
        if (_isOpen && _loaded)
            RebuildBlocks();
    }

    /// <summary>把资源里的 SolidColorBrush 改成目标颜色（保持对象标识不变）。</summary>
    private void SetBrushColor(string key, Brush source)
    {
        if (Resources[key] is SolidColorBrush brush && source is SolidColorBrush incoming)
            brush.Color = incoming.Color;
    }

    internal void SetReduceMotion(bool reduceMotion) => _reduceMotion = reduceMotion;

    /// <summary>
    /// 「启动器动态效果」的极速档：把遮罩和日志面板的 AcrylicBrush 换成等效的半透明实色。
    /// 换的是 Background 本身而不是只调 TintOpacity —— 极速档要求这些面上不再有毛玻璃参与合成。
    /// </summary>
    internal void SetMotionEffects(AppearanceMotionEffects effects)
    {
        _motionEffects = effects;
        ApplySurfaceEffects();
    }

    private void ApplySurfaceEffects()
    {
        // 整窗遮罩在完整档用毛玻璃：它压在云母上，做成实色 tint 就把桌面糊成一片白，
        // 用户看到的是「打开面板后背景没有模糊了」。极速档 / 高对比度才退成实色。
        _backdropSpeedTint ??= new SolidColorBrush();
        var backdropTint = _highContrast
            ? LauncherPalette.OpaqueSpeedTint(BackdropAcrylic)
            : LauncherPalette.SpeedTint(BackdropAcrylic);
        if (_backdropSpeedTint.Color != backdropTint)
            _backdropSpeedTint.Color = backdropTint;
        // 遮罩固定实色：亚克力层做透明度动画 / 反复挂摘会让合成层重建（见 SettingsPane 注释）。
        Brush backdropWanted = _backdropSpeedTint;
        if (!ReferenceEquals(Backdrop.Background, backdropWanted))
            Backdrop.Background = backdropWanted;

        if (!_highContrast && _motionEffects == AppearanceMotionEffects.Full)
        {
            if (!ReferenceEquals(PaneSurface.Background, PaneAcrylic))
                PaneSurface.Background = PaneAcrylic;
            return;
        }

        _paneSpeedTint ??= new SolidColorBrush();
        var paneTint = LauncherPalette.OpaqueSpeedTint(PaneAcrylic);
        if (_paneSpeedTint.Color != paneTint)
            _paneSpeedTint.Color = paneTint;
        if (!ReferenceEquals(PaneSurface.Background, _paneSpeedTint))
            PaneSurface.Background = _paneSpeedTint;
    }

    /// <summary>打开日志页；若已打开则只把视图带到前台，不重放动画。</summary>
    internal void Open(Control? returnFocus, bool reduceMotion)
    {
        _returnFocus = returnFocus;
        _reduceMotion = reduceMotion;
        if (_isOpen && !_isClosing)
            return;

        _isClosing = false;
        _isOpen = true;
        _openTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _animationGeneration++;
        Visibility = Visibility.Visible;
        RestoreBackdropBrush();
        OverlayRoot.Opacity = 1;
        Backdrop.Opacity = 0;
        PaneTranslation.X = PaneWidthValue;
        StartPump();
        BeginLoad();
        Animate(opening: true, _animationGeneration);
        BackButton.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// 用户发起的返回：Esc、返回按钮、关闭按钮、点背板都走这里。
    /// 关闭中（<see cref="_isClosing"/>）直接退出 —— 连按 Esc 时音效只响一次，
    /// 不会跟着每次按键叠上一层。
    /// </summary>
    private void RequestBack()
    {
        if (!_isOpen || _isClosing)
            return;
        SoundRequested?.Invoke(this, "back");
        Dismiss();
    }

    internal void Dismiss()
    {
        if (!_isOpen || _isClosing)
            return;
        _isClosing = true;
        Animate(opening: false, ++_animationGeneration);
    }

    private void Animate(bool opening, int generation)
    {
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
        LogBackdropState(opening ? "打开动画开始" : "返回主界面动画开始", opening, generation);
        if (_reduceMotion)
        {
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = opening ? 1 : 0;
            PaneTranslation.X = opening ? 0 : PaneWidthValue;
            CompleteAnimation(opening, generation);
            return;
        }

        var duration = TimeSpan.FromMilliseconds(opening ? 300 : 220);
        var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var storyboard = new Storyboard();

        var slide = new DoubleAnimation
        {
            From = PaneTranslation.X,
            To = opening ? 0 : PaneWidthValue,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(slide, PaneTranslation);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(slide);

        if (ScrimSnapsInsteadOfFading)
        {
            Backdrop.Opacity = opening ? 1 : 0;
        }
        else
        {
            var fade = new DoubleAnimation
            {
                From = opening ? 0 : 1,
                To = opening ? 1 : 0,
                Duration = duration,
                EasingFunction = easing,
            };
            Storyboard.SetTarget(fade, Backdrop);
            Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(fade);
        }

        storyboard.Completed += (_, _) => CompleteAnimation(opening, generation);
        _activeStoryboard = storyboard;
        storyboard.Begin();
    }

    /// <summary>遮罩是亚克力/未知画刷时不做 Opacity 动画，直接置位，避免合成层重采样 backdrop。</summary>
    private bool ScrimSnapsInsteadOfFading => Backdrop.Background is not SolidColorBrush;

    private void CompleteAnimation(bool opening, int generation)
    {
        if (generation != _animationGeneration)
            return;

        if (opening)
        {
            PaneTranslation.X = 0;
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = 1;
            return;
        }

        // 收尾：实色遮罩归零并摘掉画刷（不留半透明残值），再把整层折叠。
        // 日志面板的 AcrylicBrush 只是被折叠，全程没有参加过 alpha 动画。
        PaneTranslation.X = PaneWidthValue;
        Backdrop.Opacity = 0;
        // 不摘画刷：见 SettingsPane，亚克力摘挂会重建合成层。
        OverlayRoot.Opacity = 1;
        LogBackdropState("返回主界面收尾（折叠）", opening: false, generation);
        _isOpen = false;
        _isClosing = false;
        _activeStoryboard = null;
        Visibility = Visibility.Collapsed;
        // 关闭只是停止观察：计时器要退掉，避免后台空转。
        StopPump();
        Dismissed?.Invoke(this, EventArgs.Empty);
        _returnFocus?.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// 返回主界面时背景闪不闪，取决于「谁在做 alpha 动画」。这行日志留下证据：
    /// 遮罩是不是实色、当前不透明度、日志面板的毛玻璃层有没有被动画碰过。
    /// </summary>
    private void LogBackdropState(string stage, bool opening, int generation) =>
        LauncherLog.Write("backdrop",
            $"console {stage}: opening={opening} gen={generation} " +
            $"overlayOpacity={OverlayRoot.Opacity:0.###} scrimOpacity={Backdrop.Opacity:0.###} " +
            $"scrimBrush={LauncherPaneDiagnostics.DescribeBrush(Backdrop.Background)} " +
            $"paneBrush={LauncherPaneDiagnostics.DescribeBrush(PaneSurface.Background)} " +
            $"paneOpacity={PaneSurface.Opacity:0.###}");

    /// <summary>收尾时摘掉了实色遮罩的画刷，重新打开要装回去（颜色由等效实色算好，不重算）。</summary>
    private void RestoreBackdropBrush()
    {
        if (Backdrop.Background is null)
            ApplySurfaceEffects();
    }

    private void StartPump()
    {
        _pumpTimer ??= CreatePumpTimer();
        if (_isOpen && !_pumpTimer.IsRunning)
            _pumpTimer.Start();
    }

    private DispatcherQueueTimer CreatePumpTimer()
    {
        // 700ms 是一个折中：够「近实时」，又不会因为每帧读文件把 UI 线程拖住。
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(700);
        timer.Tick += (_, _) => Pump();
        return timer;
    }

    private void StopPump() => _pumpTimer?.Stop();

    // ── 读取 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 开始异步载入。先立刻把「正在载入…」摆出来，再把读盘扔到后台线程 ——
    /// 面板从不可见变可见的这一刻必须在几十毫秒内完成，不能等 IO。
    /// </summary>
    private void BeginLoad()
    {
        _loadToken++;
        _loaded = false;
        _hint = HintState.Loading;
        ApplyHint();
        _ = LoadAsync(_loadToken);
    }

    private async Task LoadAsync(int token)
    {
        LauncherLogSessions? sessions = null;
        try
        {
            int lines = MaxLinesPerSession;
            int bytes = MaxBytesPerSession;
            sessions = await Task.Run(() => LauncherLog.ReadSessions(lines, bytes));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            sessions = null;
        }

        if (DispatcherQueue.HasThreadAccess)
            ApplySessions(sessions, token);
        else
            DispatcherQueue.TryEnqueue(() => ApplySessions(sessions, token));
    }

    private void ApplySessions(LauncherLogSessions? sessions, int token)
    {
        if (token != _loadToken || !_isOpen || _isClosing)
            return;

        _loaded = true;
        if (sessions is null)
        {
            _previousLines.Clear();
            _currentLines.Clear();
            _hint = HintState.Empty;
            RebuildBlocks();
            UpdateSectionHeaders();
            ApplyHint();
            return;
        }

        _previousAt = sessions.Previous.At;
        _previousTruncated = sessions.Previous.Truncated;
        _currentAt = sessions.Current.At;
        _currentTruncated = sessions.Current.Truncated;
        _previousLines.Clear();
        _previousLines.AddRange(sessions.Previous.Lines);
        _currentLines.Clear();
        _currentLines.AddRange(sessions.Current.Lines);

        _hint = _previousLines.Count == 0 && _currentLines.Count == 0 ? HintState.Empty : HintState.None;
        RebuildBlocks();
        UpdateSectionHeaders();
        ApplyHint();
        // 记下当前文件长度：之后只从这里往后追新行。
        _currentOffset = FileLength(LauncherPaths.LogFile);
        UpdateCancelState();
        if (FollowCheck.IsChecked == true)
            ScrollToEnd();

        // 「点开到有内容」的耗时写回日志本身：没有截图能力时，这是性能的唯一硬证据。
        double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_openTimestamp).TotalMilliseconds;
        LauncherLog.Write("console",
            $"日志面板载入完成：上次 {_previousLines.Count} 行 / 本次 {_currentLines.Count} 行" +
            $"（每会话上限 {MaxLinesPerSession} 行 · {MaxBytesPerSession / 1024} KB），耗时 {elapsed:0.0} ms");
    }

    private static long FileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    // ── 渲染 ────────────────────────────────────────────────────────────────

    /// <summary>按缓存的行重建两块正文（换主题 / 换语言 / 重新载入时都走这里）。</summary>
    private void RebuildBlocks()
    {
        PreviousBody.Children.Clear();
        CurrentBody.Children.Clear();
        _currentBlocks.Clear();
        foreach (string line in _previousLines)
        {
            if (Shows(LevelOf(line)))
                PreviousBody.Children.Add(NewLine(line));
        }
        foreach (string line in _currentLines)
        {
            if (!Shows(LevelOf(line)))
                continue;
            var block = NewLine(line);
            CurrentBody.Children.Add(block);
            _currentBlocks.Add(block);
        }
    }

    /// <summary>级别过滤：勾了才显示。日志文件本身永远写全，这里只管这一页。</summary>
    private bool Shows(LauncherLogLevel level) => level switch
    {
        LauncherLogLevel.Warn => WarnCheck.IsChecked != false,
        LauncherLogLevel.Error => ErrorCheck.IsChecked != false,
        _ => InfoCheck.IsChecked != false,
    };

    private void LevelCheck_Click(object sender, RoutedEventArgs args)
    {
        RebuildBlocks();
        UpdateSectionHeaders();
        if (FollowCheck.IsChecked == true)
            ScrollToEnd();
    }

    /// <summary>一行的级别：新格式读行里的标记，旧行照旧按文本判据兜底。</summary>
    private static LauncherLogLevel LevelOf(string line)
    {
        if (LauncherLog.TryParseLevel(line, out LauncherLogLevel level))
            return level;
        if (line.Contains("[crash:", StringComparison.Ordinal) ||
            line.Contains("] 失败", StringComparison.Ordinal) ||
            line.Contains("失败：", StringComparison.Ordinal))
            return LauncherLogLevel.Error;
        if (line.Contains("[warn", StringComparison.OrdinalIgnoreCase))
            return LauncherLogLevel.Warn;
        return LauncherLogLevel.Info;
    }

    private TextBlock NewLine(string text)
    {
        var block = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas, JetBrains Mono, Courier New"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        ApplyLine(block, text);
        return block;
    }

    private void ApplyLine(TextBlock block, string text)
    {
        block.Text = text;
        block.Foreground = new SolidColorBrush(LevelColor(text));
        // 要求用户动手的那类行（目前只有「导出日志」后的提示）单独放大加粗，
        // 混在一屏 [INFO ] 里也能一眼看到。
        string notice = Text("consoleExportLog");
        bool highlighted = notice.Length > 0 && text.Contains(notice, StringComparison.Ordinal);
        block.FontSize = highlighted ? 14.5 : 12.5;
        block.FontWeight = highlighted
            ? Microsoft.UI.Text.FontWeights.SemiBold
            : Microsoft.UI.Text.FontWeights.Normal;
        block.Margin = highlighted ? new Thickness(0, 6, 0, 6) : new Thickness(0);
    }

    /// <summary>
    /// 行首颜色的唯一依据。
    /// <para>
    /// 新格式是 <c>yyyy-MM-dd HH:mm:ss.fff [LEVEL] [area] message</c>，级别从标记里读；
    /// 没有标记的旧行（历史日志、端口输出）继续按文本判据兜底，观感不变。
    /// </para>
    /// </summary>
    private Color LevelColor(string line) => LevelOf(line) switch
    {
        LauncherLogLevel.Error => _levelError,
        LauncherLogLevel.Warn => _levelWarn,
        _ => line.Contains("[debug", StringComparison.OrdinalIgnoreCase) ? _levelDebug : _levelInfo,
    };

    private void UpdateSectionHeaders()
    {
        bool hasPrevious = _previousLines.Count > 0;
        PreviousHeader.Visibility = hasPrevious ? Visibility.Visible : Visibility.Collapsed;
        if (hasPrevious)
            PreviousHeader.Text = SectionTitle(Text("consoleSessionPrevious"), _previousAt, _previousTruncated);

        // 本次会话的头在有内容、或者这一页已经载入完成时都显示：
        // 用户点开就能看出「下面是本次会话」，哪怕现在还是空的。
        bool showCurrent = _loaded && (_currentLines.Count > 0 || _previousLines.Count == 0);
        CurrentHeader.Visibility = showCurrent ? Visibility.Visible : Visibility.Collapsed;
        if (showCurrent)
            CurrentHeader.Text = SectionTitle(Text("consoleSessionCurrent"), _currentAt, _currentTruncated);
    }

    private string SectionTitle(string name, DateTime at, bool truncated)
    {
        string title = $"{name} · {at:yyyy-MM-dd HH:mm}";
        return truncated ? $"{title} · {Text("consoleTruncated")}" : title;
    }

    private void ApplyHint()
    {
        HintText.Text = _hint switch
        {
            HintState.Loading => Text("consoleLoading"),
            HintState.Empty => Text("consoleNoOutput"),
            HintState.Cleared => Text("consoleCleared"),
            _ => string.Empty,
        };
        HintText.Visibility = _hint == HintState.None ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateCancelState()
    {
        // 取消全部：只在真的有多个任务在跑时出现，平时不占地方。
        CancelAllButton.Visibility = LauncherRuntime.Jobs.Active().Count > 1
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    // ── 实时追加 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 只追本次会话新写的那一段字节。上限 64 KB / 次：端口输出爆发式刷行时，
    /// 这里读进来的每一行都要建一个 TextBlock，读多了这一帧就卡住了。
    /// </summary>
    private void Pump()
    {
        if (!_isOpen || _isClosing || !_loaded)
            return;

        try
        {
            var info = new FileInfo(LauncherPaths.LogFile);
            if (!info.Exists)
                return;
            if (info.Length < _currentOffset)
            {
                // 文件被滚动或清空过（变短了），已有的行不再对应当前内容：整页重读。
                BeginLoad();
                return;
            }
            if (info.Length == _currentOffset)
            {
                UpdateCancelState();
                return;
            }

            int take = (int)Math.Min(info.Length - _currentOffset, MaxBytesPerPump);
            var buffer = new byte[take];
            using (var stream = new FileStream(LauncherPaths.LogFile, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan))
            {
                stream.Seek(_currentOffset, SeekOrigin.Begin);
                int read = 0;
                while (read < take)
                {
                    int chunk = stream.Read(buffer, read, take - read);
                    if (chunk <= 0)
                        break;
                    read += chunk;
                }
                take = read;
            }

            string text = Encoding.UTF8.GetString(buffer, 0, take);
            int lastNewline = text.LastIndexOf('\n');
            if (lastNewline < 0)
                return; // 这一行还没写完，下个周期接着读
            string complete = text[..lastNewline];
            _currentOffset += Encoding.UTF8.GetByteCount(text[..(lastNewline + 1)]);

            foreach (string raw in complete.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0)
                    continue;
                _currentLines.Add(line);
                // 被过滤掉的行仍然留在缓存里（切回勾选就能看到），只是不建 TextBlock。
                if (!Shows(LevelOf(line)))
                    continue;
                var block = NewLine(line);
                CurrentBody.Children.Add(block);
                _currentBlocks.Add(block);
            }

            TrimCurrent();
            UpdateSectionHeaders();
            if (_hint != HintState.Cleared)
            {
                _hint = _currentLines.Count == 0 && _previousLines.Count == 0 ? HintState.Empty : HintState.None;
                ApplyHint();
            }
            UpdateCancelState();
            if (FollowCheck.IsChecked == true)
                ScrollToEnd();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 文件正被滚动/占用：下个周期再来。
        }
    }

    /// <summary>「本次会话」只留最近 <see cref="MaxLinesPerSession"/> 行，超出从最老的开始丢。</summary>
    private void TrimCurrent()
    {
        int excess = _currentLines.Count - MaxLinesPerSession;
        if (excess <= 0)
            return;
        _currentLines.RemoveRange(0, excess);
        int remove = Math.Min(excess, Math.Min(CurrentBody.Children.Count, _currentBlocks.Count));
        for (int index = 0; index < remove; index++)
        {
            CurrentBody.Children.RemoveAt(0);
            _currentBlocks.RemoveAt(0);
        }
        _currentTruncated = true;
    }

    private void ScrollToEnd()
    {
        // 刚加进来的 TextBlock 还没参与布局，这时候 ScrollableHeight 仍是旧值（面板刚
        // 显示时甚至是 0），直接 ChangeView 会把人停在最上面。先强制跑一次布局再滚。
        OutputScroller.UpdateLayout();
        OutputScroller.ChangeView(null, OutputScroller.ScrollableHeight, null, true);
    }

    // ── 交互 ────────────────────────────────────────────────────────────────

    // 返回 / 关闭 / 点背板都算「退出这一页」：和 Esc 走同一个入口，音效于是只有一处发。
    private void BackButton_Click(object sender, RoutedEventArgs args) => RequestBack();

    private void CloseButton_Click(object sender, RoutedEventArgs args) => RequestBack();

    private void CancelAllButton_Click(object sender, RoutedEventArgs args)
    {
        LauncherRuntime.Jobs.CancelAll();
        UpdateCancelState();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs args)
    {
        // 只清视图，不动日志文件本身：清屏是阅读动作，不该毁掉排查证据。
        _previousLines.Clear();
        _currentLines.Clear();
        _currentBlocks.Clear();
        PreviousBody.Children.Clear();
        CurrentBody.Children.Clear();
        PreviousHeader.Visibility = Visibility.Collapsed;
        CurrentHeader.Visibility = Visibility.Collapsed;
        _hint = HintState.Cleared;
        ApplyHint();
    }

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs args) => RequestBack();

    private void Pane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape || _isClosing)
            return;
        args.Handled = true;
        RequestBack();
    }

    private void CopyButton_Click(object sender, RoutedEventArgs args)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(BuildTranscript());
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    /// <summary>
    /// 一键导出：把「上次 + 本次」两段完整抄成一个文件，再打开日志目录。
    /// 导的是磁盘上的全量（不受 INFO/WARN/ERROR 勾选影响），因为目的就是发给别人排查。
    /// </summary>
    private void ExportButton_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            Directory.CreateDirectory(LauncherPaths.LogDir);
            string exportPath = Path.Combine(LauncherPaths.LogDir, $"launcher-export-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(exportPath, BuildTranscript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            LauncherPaths.OpenExternal(LauncherPaths.LogDir);
            LauncherLog.Write("console", $"{Text("consoleExportLog")}（{exportPath}）");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LauncherLog.Warn("console", $"导出日志失败：{error.GetType().Name}: {error.Message}");
        }
    }

    /// <summary>日志正文（两段会话全文），复制与导出共用。</summary>
    /// <summary>开发者栏「导出日志文件」用：和面板右下角那个按钮走同一段代码，不做第二套。</summary>
    internal void ExportForDeveloper() => ExportButton_Click(this, new RoutedEventArgs());

    /// <summary>开发者栏「复制诊断信息」用：只复制当前两段会话正文。</summary>
    internal void CopyTranscriptForDeveloper() => CopyButton_Click(this, new RoutedEventArgs());

    private string BuildTranscript()
    {
        var builder = new StringBuilder();
        if (_previousLines.Count > 0)
        {
            builder.AppendLine(PreviousHeader.Text);
            foreach (string line in _previousLines)
                builder.AppendLine(line);
            builder.AppendLine();
        }
        if (_currentLines.Count > 0)
        {
            builder.AppendLine(CurrentHeader.Text);
            foreach (string line in _currentLines)
                builder.AppendLine(line);
        }

        return builder.ToString();
    }

    /// <summary>日志模式开关：写回设置（要落盘，下次启动仍生效）。</summary>
    private static void SetLogMode(bool enabled)
    {
        if (LauncherRuntime.Settings.Ui.LogMode == enabled)
            return;

        LauncherRuntime.Settings.Ui.LogMode = enabled;
        LauncherRuntime.Save();
    }
}
