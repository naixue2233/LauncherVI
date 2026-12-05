using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;
using Windows.UI;

namespace LauncherVI;

public sealed partial class LauncherThemePlayback : UserControl
{
    private const int DefaultFrameDurationMilliseconds = 160;
    private const string RendererOrigin = "https://launcher-theme.local";
    private const string ThemeAssetHost = "theme-assets.local";
    private static readonly string[] RendererFiles =
        ["index.html", "main.js", "loading-indicator.css", "loading-indicator.js", "iv-renderer.js",
         "v-renderer.js", "edition-renderers.js", "vi-renderer.js"];

    private const string StopWebFrames = "window.stopThemePlayback?.();";
    private static readonly TimeSpan WebStartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan IntroWatchdog = TimeSpan.FromMinutes(2);

    /// <summary>
    /// 帧计数多久没涨就认定画面停摆。3 秒足够跨过最小化回来后的第一拍，
    /// 又短到用户还来不及觉得「卡死了」。
    /// </summary>
    private const int FrameStallThresholdMilliseconds = 3000;

    /// <summary>自愈连续几次没用之后放宽重试间隔，免得对着「窗口真被挡住」一直戳。</summary>
    private const int FastRepairAttempts = 3;
    private const int SlowRepairIntervalMilliseconds = 15000;

    /// <summary>
    /// 主题播放的失败原因原先只写 Debug 输出，用户机器上等于没有；这里统一落进
    /// launcher.log，出了问题才有据可查。
    /// </summary>
    private static void ThemeLog(string message) => Engine.LauncherLog.Write("theme", message);

    private bool _surfaceSuspended;
    // 窗口是不是真的最小化了。自愈只在「窗口可见、非最小化」时才敢动场景层。
    private bool _windowMinimized;
    // 帧心跳看门狗：每秒看一眼渲染器报上来的累计帧数，长时间不涨就自愈一次。
    // loading（mode=game）和开场（mode=launcher）共用这个控件和这套判定，
    // 所以 loading 层卡住时它同样会被覆盖到。
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _frameWatchdog;

    private readonly LauncherThemeRenderClock _renderClock = new();
    private readonly Dictionary<string, BitmapImage> _frameBitmaps = new(StringComparer.OrdinalIgnoreCase);
    private Grid? _windowRoot;
    private PlaybackRun? _run;
    private Storyboard? _surfaceStoryboard;
    private TaskCompletionSource? _surfaceCompletion;
    private Func<string, string> _text = static key => key;
    private string[] _frames = Array.Empty<string>();
    private int _loopStartIndex;
    private int _frameDurationMilliseconds;
    private string? _displayedFrontPath;
    private string? _displayedBackPath;
    private double _statusBarScale = 1;
    private bool _highContrast;
    private bool _reduceMotion;
    private bool _disposed;
    private Color _fallbackBackground = Color.FromArgb(255, 16, 17, 21);

    public LauncherThemePlayback()
    {
        InitializeComponent();
        _renderClock.Tick += RenderClock_Tick;
        SceneFront.ImageOpened += Frame_ImageOpened;
        SceneFront.ImageFailed += Frame_ImageFailed;
        SceneBack.ImageFailed += Frame_ImageFailed;
        _frameWatchdog = DispatcherQueue.CreateTimer();
        _frameWatchdog.Interval = TimeSpan.FromSeconds(1);
        _frameWatchdog.Tick += FrameWatchdog_Tick;
    }

    internal event EventHandler? ReturnRequested;
    internal event Action<bool>? PlaybackPresentationChanged;
    /// <summary>
    /// 帧停摆时请宿主按「窗口到底可不可见」重新裁决一次场景层。
    /// 折叠/恢复的唯一真相在 MainWindow 的 _themeSurfaceSuspended，自愈不能自己另立一套，
    /// 否则两边状态一错位，最小化就再也折叠不下去了。
    /// </summary>
    internal event Action<string>? SurfaceRepairRequested;
    internal string CaptionLanguage { get; set; } = "zh-CN";
    internal bool IsOpen => _run is { IsPresented: true };

    /// <summary>
    /// 是否正有一份 launcher 模式的渲染器（开场场景）在跑。主题包在运行期换掉时要靠它判断
    /// 该不该重建 —— 已经有一份在播就别再叠一份上去。
    /// </summary>
    internal bool HasLauncherRun => _run is { IsIntro: true, IsClosing: false };

    internal void SetPalette(LauncherPalette palette, bool highContrast, string? themeAccentOverride = null)
    {
        _highContrast = highContrast;
        Color accent = palette.Accent;
        if (!highContrast && themeAccentOverride is { } themeAccent && LauncherPalette.TryParseColor(themeAccent, out var parsed))
            accent = parsed;

        SetBrush("AccentBrush", accent);
        SetBrush("TextBrush", palette.Text);
        FallbackProgressRing.Foreground = new SolidColorBrush(accent);
        _fallbackBackground = palette.Background;
        if (_run is { IsIntro: false, Renderer: null })
            PlaybackRoot.Background = new SolidColorBrush(_fallbackBackground);
    }

    internal void SetLoadingScale(int scalePercent)
    {
        double scale = Math.Clamp(scalePercent, 75, 140) / 100d;
        if (scale == _statusBarScale)
            return;
        _statusBarScale = scale;
        if (_run is { IsIntro: false } run)
            PublishLoadingStatus(run);
    }

    /// <summary>
    /// 记录窗口是否真的最小化（由 MainWindow 按 Presenter 状态判定后传进来）。
    /// 自愈逻辑靠它避开有意的折叠：最小化时折叠是对的，不该被「复原」。
    /// </summary>
    internal void SetWindowMinimized(bool minimized) => _windowMinimized = minimized;

    /// <summary>
    /// 折叠/恢复整个场景层。最小的那个"从合成树里摘出去"动作就够了：控件不再参与合成，
    /// DWM 也就不会为它每帧提交。音频在独立的 MediaPlayer 上，不受影响。
    /// </summary>
    internal void SetSurfaceSuspended(bool suspended)
    {
        if (_surfaceSuspended == suspended)
        {
            // 折叠/恢复是事件配对的。只要漏掉一次「恢复」，场景层就永远折叠着，
            // WebView 一直报 document.hidden，渲染器时间轴停在 0（幕布压成全黑）。
            // 所以同值的恢复请求也照样把可见性对一遍，成本只是两次属性比较。
            if (!suspended)
                EnsureSurfaceVisible("重复的恢复请求");
            return;
        }

        _surfaceSuspended = suspended;
        SceneHost.Visibility = suspended ? Visibility.Collapsed : Visibility.Visible;
        ThemeLog($"场景层{(suspended ? "折叠" : "恢复")}：sceneHost={SceneHost.Visibility} run={(_run?.Mode ?? "(无)")}");
    }

    /// <summary>
    /// 幂等地把场景层拉回可见（窗口激活 / 尺寸恢复非零时调用）。
    /// <para>
    /// 页面侧 document.visibilityState 跟着 WebView 的实际可见性走：祖先链上任何一层被折叠过
    /// 而没再恢复，Chromium 就一直把页面当隐藏，渲染器每帧早退，时间轴永远停在 0。
    /// 这里不依赖事件配对，直接把整条链对齐一遍，折叠状态一律以 _surfaceSuspended 为准。
    /// </para>
    /// </summary>
    internal void EnsureSurfaceVisible(string reason)
    {
        if (_disposed || _surfaceSuspended)
            return;

        bool repaired = false;
        if (SceneHost.Visibility != Visibility.Visible)
        {
            SceneHost.Visibility = Visibility.Visible;
            repaired = true;
        }
        // 控件本身只在还有播放运行时才对：空闲时 ResetPlayback 故意把它折叠着。
        if (_run is not null && Visibility != Visibility.Visible)
        {
            Visibility = Visibility.Visible;
            repaired = true;
        }
        if (repaired)
            ThemeLog($"场景层可见性兜底复原（{reason}）：run={(_run?.Mode ?? "(无)")} sceneHost={SceneHost.Visibility} self={Visibility}");
    }

    /// <summary>
    /// 帧心跳看门狗。页面每 500ms 报一次「节流层放行过的帧数」，计数不涨就说明时间轴停了：
    /// 要么场景层被折叠（WebView 不进合成树，Chromium 停掉 rAF），要么可见性通知整轮丢了、
    /// 元素自己以为还是隐藏的。两种情况都不该等用户去最小化/还原——这里主动救一次。
    /// <para>
    /// mode=launcher 的开场和 mode=game 的 loading 共用一个控件、一套判定、一条心跳，
    /// 所以 loading 层同样被覆盖（它的 WebView 是另一个实例，但归同一次 run 管）。
    /// </para>
    /// </summary>
    private void FrameWatchdog_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _run is not { } run || !IsActive(run) || !run.IsPresented)
            return;

        long now = Environment.TickCount64;
        if (run.Video is { } video)
        {
            LogVideoProgress(run, video, now);
            return;
        }
        // 帧序列 / 还没收到第一次心跳：没有可判的帧计数。
        if (run.WebFrames < 0)
            return;

        if (run.WebFrames != run.WebFramesAtLastProgress)
        {
            run.WebFramesAtLastProgress = run.WebFrames;
            run.LastProgressTicks = now;
            run.RepairAttempts = 0;
        }

        // 帧在动不等于画面在动：主循环可能每帧都在画同一格（时间轴被卡住时就是这样，
        // 现场表现是画面完全静止）。所以时间轴位置不动同样算停摆。
        if (run.TimelineElapsed >= 0 && run.TimelineElapsed != run.TimelineAtLastProgress)
        {
            run.TimelineAtLastProgress = run.TimelineElapsed;
            run.LastProgressTicks = now;
            run.RepairAttempts = 0;
        }

        // 有意的停：最小化或场景层挂起时什么都不做，也别把人家的停摆时间攒成"该自愈了"。
        if (_windowMinimized || _surfaceSuspended)
        {
            run.LastProgressTicks = now;
            return;
        }

        if (now - run.LastLogTicks >= 2000)
        {
            run.LastLogTicks = now;
            ThemeLog($"渲染器心跳（mode={run.Mode}）：累计帧={run.WebFrames}（+{run.WebFrames - run.WebFramesAtLastLog}）" +
                $" hidden={run.WebHidden} 距上次推进={now - run.LastProgressTicks}ms" +
                $" cue帧={run.CueFrames}（+{run.CueFrames - run.CueFramesAtLastLog}） cue挂起={run.CueSuspended}" +
                $" 时间轴={run.TimelineElapsed:0.00}s 本幕={run.TimelineSceneElapsed:0.00}s");
            run.WebFramesAtLastLog = run.WebFrames;
            run.CueFramesAtLastLog = run.CueFrames;
        }

        long stalled = now - run.LastProgressTicks;
        int threshold = run.RepairAttempts < FastRepairAttempts
            ? FrameStallThresholdMilliseconds
            : SlowRepairIntervalMilliseconds;
        if (stalled < threshold)
            return;

        RepairStalledFrames(run, stalled);
    }

    /// <summary>开场视频走原生 MediaPlayerElement，没有帧计数可看，只能记播放进度当活性证据。</summary>
    private void LogVideoProgress(PlaybackRun run, MediaPlayer video, long now)
    {
        if (now - run.LastLogTicks < 2000)
            return;
        run.LastLogTicks = now;
        try
        {
            var session = video.PlaybackSession;
            ThemeLog($"开场视频心跳（mode={run.Mode}）：state={session.PlaybackState} position={session.Position.TotalSeconds:0.0}s");
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme video session could not be read: {error.Message}");
        }
    }

    /// <summary>
    /// 帧停摆的一次自愈：先让宿主按真实窗口状态重判场景层，再把 WebView 的可见性脉冲一次，
    /// 最后敲一下页面让它重新排队。三件事合起来才覆盖两种成因（场景层被折叠 / 可见性通知丢失）。
    /// </summary>
    private void RepairStalledFrames(PlaybackRun run, long stalledMilliseconds)
    {
        run.LastProgressTicks = Environment.TickCount64;
        run.RepairAttempts++;
        ThemeLog($"帧停摆自愈（第{run.RepairAttempts}次）：mode={run.Mode} 停摆={stalledMilliseconds}ms " +
            $"hidden={run.WebHidden} sceneHost={SceneHost.Visibility} self={Visibility} " +
            $"windowMinimized={_windowMinimized} surfaceSuspended={_surfaceSuspended}");

        // 场景层到底该不该折叠只有宿主知道（它才拿得到 Presenter 状态）。
        SurfaceRepairRequested?.Invoke("帧停摆自愈");
        EnsureSurfaceVisible("帧停摆自愈");
        PulseRendererVisibility(run);
        NudgeRenderer(run);
    }

    /// <summary>
    /// 给 WebView 元素做一次「隐藏→显示」的脉冲。
    /// <para>
    /// WebView2 的页面可见性跟的是元素自身的可见性通知：祖先被折叠过而元素自己没变过时，
    /// 这一轮通知可能整轮丢掉，页面就一直以为自己是 hidden，rAF 不再回调。
    /// 改一次元素自己的 Visibility 一定会再发一次通知，Chromium 随即恢复做帧。
    /// </para>
    /// </summary>
    private void PulseRendererVisibility(PlaybackRun run)
    {
        if (run.Renderer is not { } renderer || renderer.Visibility != Visibility.Visible)
            return;
        renderer.Visibility = Visibility.Collapsed;
        _ = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (IsActive(run) && ReferenceEquals(run.Renderer, renderer))
                renderer.Visibility = Visibility.Visible;
        });
    }

    /// <summary>告诉页面「该重新排队了」：它只会重置节流基准 + 触发一次 visibilitychange。</summary>
    private void NudgeRenderer(PlaybackRun run)
    {
        if (run.Core is not { } core)
            return;
        try
        {
            core.PostWebMessageAsJson("{\"type\":\"nudge\"}");
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme renderer could not be nudged: {error.Message}");
        }
    }

    internal async Task PlayLauncherIntroAsync(LauncherThemePack theme, Func<string, string> text, bool reduceMotion)
    {
        bool useLayeredRenderer = theme.SupportsLayeredScenePlayback;
        if (reduceMotion || _highContrast || (!useLayeredRenderer && theme.LauncherIntroVideo is null && theme.LauncherIntroFrames.Count == 0))
            return;

        if (_run is { IsIntro: true } existing)
        {
            await existing.Closed.Task;
            return;
        }
        if (BeginPlayback(theme, text, isIntro: true, reduceMotion: reduceMotion) is not { } run)
            return;
        try
        {
            PrepareSoundtrack(run, theme);
            await OpenSurfaceAsync(run);
            if (!IsActive(run))
                return;

            // These editions have an authored scene 00 video with its own audio.
            // Use one native A/V clock rather than backing unrelated artwork with that track.
            if (theme.LauncherIntroVideo is { } video)
                StartVideo(run, ResolvePath(theme, video));
            else if (useLayeredRenderer)
                await StartWebRendererAsync(run, theme);
            else if (!TryStartFrames(run, theme.FrameDurationMilliseconds, ResolveFrames(theme, theme.LauncherIntroFrames), []))
                return;

            await run.Finished.Task.WaitAsync(IntroWatchdog, run.Token);
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested) { }
        catch (Exception error) when (IsPlaybackError(error))
        {
            ThemeLog($"开场动画未能播放：{error}");
            Debug.WriteLine($"Launcher theme intro could not play: {error.Message}");
        }
        finally
        {
            await ClosePlaybackAsync(run);
        }
    }

    internal async Task<bool> ShowGameLaunchAsync(LauncherThemePack? theme, Func<string, string> text,
        bool reduceMotion, int statusBarScalePercent)
    {
        if (BeginPlayback(theme, text, isIntro: false, reduceMotion) is not { } run)
            return false;

        SetLoadingScale(statusBarScalePercent);
        try
        {
            if (theme is not null && !reduceMotion && !_highContrast)
                PrepareSoundtrack(run, theme);

            // 先把场景层显示出来再建渲染器，顺序不能反。
            // 开场那条路径一直是先 OpenSurfaceAsync 再 StartWebRendererAsync；
            // loading 这条以前是先建 WebView、最后才开场景层（那时 PlaybackRoot.Opacity 还是 0）。
            // WebView2 在「祖先不可见」的状态下初始化，内部 controller 可能是不可见的，
            // 之后页面照常跑、画布照常重画，合成树上却未必出现 —— 属于「没必要冒的险」。
            // 统一成先开层、后建渲染器，两条路径就同一个形状了。
            await OpenSurfaceAsync(run);
            if (!IsActive(run))
                return false;

            if (theme is null || reduceMotion || _highContrast)
            {
                // 这里只出状态条、没有场景画面 —— 屏幕看起来就是「黑底 + 角标」。
                ThemeLog($"加载画面走了兜底分支：theme={(theme is null ? "null" : theme.Id)} " +
                    $"reduceMotion={reduceMotion} highContrast={_highContrast}");
                ShowStatusPanel("themeLoadingFallbackTitle");
            }
            else if (theme.SupportsLayeredScenePlayback)
            {
                await StartWebRendererAsync(run, theme);
            }
            else if (TryStartFrames(run, theme.FrameDurationMilliseconds, ResolveFrames(theme, theme.GameLaunchIntroFrames),
                         ResolveFrames(theme, theme.GameLaunchLoopFrames)))
            {
                await run.FirstFrame.Task.WaitAsync(WebStartupTimeout, run.Token);
            }
            else
            {
                // 既不是分层场景、也没有帧序列可用 —— 同样只剩状态条。
                ThemeLog($"加载画面无可用素材：pack={theme.Id} layered={theme.SupportsLayeredScenePlayback} " +
                    $"frames={theme.GameLaunchIntroFrames.Count}/{theme.GameLaunchLoopFrames.Count}");
                ReleaseSoundtrack(run);
                ShowStatusPanel("themeLoadingFallbackTitle");
            }
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested) { }
        catch (Exception error) when (IsPlaybackError(error))
        {
            ThemeLog($"加载画面未能播放：{error}");
            Debug.WriteLine($"Game theme could not play: {error.Message}");
            if (IsActive(run))
            {
                ReleaseSoundtrack(run);
                ReleaseWebRenderer(run);
                ClearFrames();
                ShowStatusPanel("themeLoadingFallbackTitle");
            }
        }

        // Readiness or a real fallback can present; cancellation retires the run instead.
        if (IsActive(run))
            await OpenSurfaceAsync(run);
        // 首帧未就绪时 PublishLoadingStatus 会丢掉状态，主题页就会一直停在「正在准备」；
        // 这里等它就绪（最多 5 秒）再补推一次当前值。
        for (int attempt = 0; attempt < 50 && IsActive(run); attempt++)
        {
            if (run.FirstFrame.Task.IsCompletedSuccessfully)
            {
                PublishLoadingStatus(run);
                break;
            }
            await Task.Delay(100);
        }
        return true;
    }

    internal void SetLoadingStatus(string? information, double? percentage)
    {
        ValidateLoadingPercentage(percentage);
        if (_run is not { IsIntro: false } run || !IsActive(run))
            return;
        if (run.LoadingInformation == information && run.LoadingPercentage == percentage)
            return;
        run.LoadingInformation = information;
        run.LoadingPercentage = percentage;
        // Only the caption update restarts. Do not navigate the WebView,
        // rewind the scene timeline or restart the soundtrack for each tick.
        PublishLoadingStatus(run);
    }

    private void PublishLoadingStatus(PlaybackRun run)
    {
        if (!IsActive(run) || !run.FirstFrame.Task.IsCompletedSuccessfully || run.WebFailed || run.Core is not { } core)
            return;

        string information = NormalizeLoadingInformation(run.LoadingInformation, _text);
        try
        {
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = "loadingStatus",
                layout = run.LoadingTextLayout.ToString(),
                information = information[..Math.Min(information.Length, 512)],
                percentage = run.LoadingPercentage,
                entering = _text("themeLoadingEntering"),
                scale = _statusBarScale
            }));
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Could not update the theme's loading indicator: {error.Message}");
        }
    }

    private static void ValidateLoadingPercentage(double? percentage)
    {
        if (percentage is { } value && (!double.IsFinite(value) || value is < 0 or > 100))
            throw new ArgumentOutOfRangeException(nameof(percentage), "Loading progress must be between 0 and 100.");
    }

    private static string NormalizeLoadingInformation(string? information, Func<string, string> text)
    {
        string info = information?.Trim().TrimEnd('.', '。', '．').TrimEnd() ?? string.Empty;
        return info.Length > 0 ? info : text("themeLoadingProgressUnknown");
    }

    internal static string FormatLoadingStatus(LauncherThemeLoadingTextLayout layout, string? information,
        double? percentage, Func<string, string> text)
    {
        ValidateLoadingPercentage(percentage);
        string info = NormalizeLoadingInformation(information, text);
        string percent = percentage is { } value
            ? $"{Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 0, 100)}%"
            : string.Empty;
        return layout switch
        {
            LauncherThemeLoadingTextLayout.Iv => string.IsNullOrEmpty(percent)
                ? $"{text("themeLoadingEntering")} - {info}"
                : $"{percent} {text("themeLoadingEntering")} - {info}",
            LauncherThemeLoadingTextLayout.V => string.IsNullOrEmpty(percent)
                ? $"{info}…"
                : $"{info} {percent}...",
            _ => string.IsNullOrEmpty(percent) ? info : $"{percent} {info}"
        };
    }

    internal Task HideAsync() => _run is { } run ? ClosePlaybackAsync(run) : Task.CompletedTask;

    internal void DisposePlayback()
    {
        if (_disposed)
            return;
        _disposed = true;
        ResetPlayback();
        _frameWatchdog.Tick -= FrameWatchdog_Tick;
        _renderClock.Tick -= RenderClock_Tick;
        _renderClock.Dispose();
        _windowRoot = null;
    }

    private PlaybackRun? BeginPlayback(LauncherThemePack? theme, Func<string, string> text, bool isIntro, bool reduceMotion)
    {
        if (_disposed || !EnsurePlaybackLayer())
            return null;

        ResetPlayback();
        var run = new PlaybackRun(isIntro, reduceMotion);
        _run = run;
        _windowRoot!.PreviewKeyDown += Playback_PreviewKeyDown;
        _windowRoot.PreviewKeyUp += Playback_PreviewKeyUp;
        _text = text;
        _reduceMotion = reduceMotion;
        run.LoadingTextLayout = theme?.LoadingTextLayout ?? LauncherThemeLoadingTextLayout.Vi;
        PlaybackRoot.Background = new SolidColorBrush(Color.FromArgb(255, 0, 0, 0));
        // Keep a laid-out, visible WebView so it can draw and report its first frame.
        // The transparent playback root does not cover or interact with the launcher yet.
        Visibility = Visibility.Visible;
        _frameWatchdog.Start();
        return run;
    }

    private bool EnsurePlaybackLayer()
    {
        if (Parent is not Panel parent || (parent.XamlRoot ?? XamlRoot)?.Content is not Grid root)
            return false;
        if (!ReferenceEquals(parent, root))
        {
            // Lift the player out of the fading Viewbox. The window collapses
            // the title row for intros; game playback still occupies the body.
            DependencyObject? branch = parent;
            while (branch is not null && !ReferenceEquals(VisualTreeHelper.GetParent(branch), root))
                branch = VisualTreeHelper.GetParent(branch);
            if (branch is not FrameworkElement viewport)
                return false;

            parent.Children.Remove(this);
            Grid.SetRow(this, Grid.GetRow(viewport));
            Grid.SetRowSpan(this, Grid.GetRowSpan(viewport));
            Grid.SetColumn(this, Grid.GetColumn(viewport));
            Grid.SetColumnSpan(this, Grid.GetColumnSpan(viewport));
            root.Children.Add(this);
        }

        _windowRoot = root;
        return true;
    }

    private bool IsActive(PlaybackRun run) => ReferenceEquals(_run, run) && !run.IsClosing;

    private async Task OpenSurfaceAsync(PlaybackRun run)
    {
        if (!IsActive(run) || run.IsPresented)
            return;

        run.IsPresented = true;
        IsTabStop = true;
        IsHitTestVisible = true;
        PlaybackPresentationChanged?.Invoke(true);
        if (!run.IsIntro && _frames.Length != 0)
            _renderClock.Start();
        if (!run.SoundtrackSuspended)
            SetSoundtrackSuspended(run, false);
        if (!Focus(FocusState.Programmatic))
        {
            _ = DispatcherQueue.TryEnqueue(() =>
            {
                if (IsActive(run))
                    Focus(FocusState.Programmatic);
            });
        }
        await AnimateSurfaceAsync(opening: true, run.ReduceMotion);
        if (IsActive(run) && FocusState == FocusState.Unfocused)
            Focus(FocusState.Programmatic);
    }

    private async Task ClosePlaybackAsync(PlaybackRun run)
    {
        if (!ReferenceEquals(_run, run))
            return;
        if (run.IsClosing)
        {
            await run.Closed.Task;
            return;
        }

        run.IsClosing = true;
        run.Cancellation.Cancel();
        _renderClock.Stop();
        ReleaseSoundtrack(run);
        if (run.Renderer is { } renderer && run.FirstFrame.Task.IsCompletedSuccessfully && !run.WebFailed)
            _ = StopWebFramesAsync(renderer);
        try
        {
            if (run.Video is { } video)
            {
                try { video.Pause(); }
                catch (Exception error) when (IsPlaybackError(error))
                {
                    Debug.WriteLine($"Theme video could not pause: {error.Message}");
                }
            }
            if (run.IsPresented)
                await AnimateSurfaceAsync(opening: false, run.ReduceMotion);
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme surface could not animate out: {error.Message}");
        }
        finally
        {
            if (ReferenceEquals(_run, run))
                ResetPlayback();
        }
    }

    private static async Task StopWebFramesAsync(WebView2 renderer)
    {
        try
        {
            await renderer.ExecuteScriptAsync(StopWebFrames);
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme renderer is no longer available: {error.Message}");
        }
    }

    private void ResetPlayback()
    {
        var run = _run;
        _run = null;
        try
        {
            if (_windowRoot is { } root)
            {
                root.PreviewKeyDown -= Playback_PreviewKeyDown;
                root.PreviewKeyUp -= Playback_PreviewKeyUp;
            }
            run?.Cancellation.Cancel();
            _frameWatchdog.Stop();
            StopSurfaceAnimation();
            IsTabStop = false;
            IsHitTestVisible = false;
            Visibility = Visibility.Collapsed;
            PlaybackRoot.Opacity = 0;
            ClearFrames();
            if (run is not null)
            {
                ReleaseSoundtrack(run);
                ReleaseVideo(run);
                ReleaseWebRenderer(run);
            }
            HideStatusPanel();
        }
        finally
        {
            try
            {
                if (run is { IsPresented: true })
                    PlaybackPresentationChanged?.Invoke(false);
            }
            finally
            {
                run?.Cancellation.Dispose();
                run?.Closed.TrySetResult();
            }
        }
    }

    private async Task StartWebRendererAsync(PlaybackRun run, LauncherThemePack theme)
    {
        string rendererRoot = Path.Combine(AppContext.BaseDirectory, "assets", "themeplayer");
        var files = RendererFiles.ToDictionary(name => "/" + name,
            name => File.ReadAllBytes(Path.Combine(rendererRoot, name)), StringComparer.Ordinal);
        ThemeLog($"启动渲染器：mode={run.Mode} pack={theme.Id} variant={theme.GameVariant} root={theme.RootPath}");
        // 场景层还没显示出来就建 WebView，是「画面永远不出现」的已知成因（见 ShowGameLaunchAsync 的注释）。
        // 记下来：万一以后又有人把顺序改回去，首帧到达时还能补一次可见性脉冲救回来。
        run.RendererCreatedWhileClosed = !run.IsPresented || PlaybackRoot.Opacity < 0.99;
        ThemeLog($"渲染器创建时场景层状态：presented={run.IsPresented} opacity={PlaybackRoot.Opacity:0.00} " +
            $"sceneHost={SceneHost.Visibility} size={SceneHost.ActualWidth:0}x{SceneHost.ActualHeight:0}");

        // Each run owns its controller and page, so disposal or late browser
        // callbacks from a previous preview cannot change the next one.
        var renderer = new WebView2
        {
            IsHitTestVisible = false,
            IsTabStop = false,
            DefaultBackgroundColor = Color.FromArgb(255, 0, 0, 0)
        };
        run.Renderer = renderer;
        ThemeLog("渲染器对象已创建");
        SceneHost.Children.Add(renderer);
        ThemeLog("渲染器已加入可视树");
        run.WebInitialization = renderer.EnsureCoreWebView2Async().AsTask();
        ThemeLog("已发起 CoreWebView2 初始化");
        await run.WebInitialization.WaitAsync(WebStartupTimeout, run.Token);
        ThemeLog("CoreWebView2 初始化完成");
        if (!IsActive(run))
            return;

        CoreWebView2 core = renderer.CoreWebView2 ?? throw new InvalidOperationException("The theme renderer did not initialize.");
        core.Settings.IsScriptEnabled = true;
        core.Settings.IsWebMessageEnabled = true;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.SetVirtualHostNameToFolderMapping(ThemeAssetHost, theme.RootPath, CoreWebView2HostResourceAccessKind.Allow);
        // The app origin is event-served, not folder-mapped: a folder mapping
        // bypasses WebResourceRequested. The image/data origin stays mapped.
        run.Core = core;
        run.ResourceRequest = (_, args) => ServeRendererFile(core, args, files);
        core.WebResourceRequested += run.ResourceRequest;
        core.AddWebResourceRequestedFilter(RendererOrigin + "/*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.Document);

        string themeBase = Uri.EscapeDataString($"https://{ThemeAssetHost}/");
        run.DocumentUri = new Uri($"{RendererOrigin}/index.html?themeBase={themeBase}" +
            $"&mode={run.Mode}&variant={Uri.EscapeDataString(theme.GameVariant)}" +
            $"&lang={Uri.EscapeDataString(CaptionLanguage)}&run={Guid.NewGuid():N}");
        renderer.NavigationStarting += ThemeRenderer_NavigationStarting;
        renderer.NavigationCompleted += ThemeRenderer_NavigationCompleted;
        renderer.CoreProcessFailed += ThemeRenderer_ProcessFailed;
        renderer.WebMessageReceived += ThemeRenderer_WebMessageReceived;
        core.Navigate(run.DocumentUri.AbsoluteUri);
        await run.FirstFrame.Task.WaitAsync(WebStartupTimeout, run.Token);
    }

    private static void ServeRendererFile(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args,
        IReadOnlyDictionary<string, byte[]> files)
    {
        if (args.Request.Method != "GET" || !Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) ||
            uri.GetLeftPart(UriPartial.Authority) != RendererOrigin || !files.TryGetValue(uri.AbsolutePath, out var content))
        {
            args.Response = core.Environment.CreateWebResourceResponse(null!, 404, "Not Found", "Cache-Control: no-store");
            return;
        }

        string contentType = Path.GetExtension(uri.AbsolutePath) switch
        {
            ".html" => "text/html",
            ".css" => "text/css",
            _ => "text/javascript"
        };
        // The WebView reads this in-memory response after the event returns.
        args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(content, writable: false).AsRandomAccessStream(),
            200, "OK", $"Content-Type: {contentType}; charset=utf-8\r\nCache-Control: no-store");
    }

    private PlaybackRun? FindRendererRun(WebView2 sender) => _run is { } run && IsActive(run) &&
        ReferenceEquals(run.Renderer, sender) ? run : null;

    private static bool IsRunDocument(PlaybackRun run, string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var candidate) && run.DocumentUri?.Equals(candidate) == true;

    private void ThemeRenderer_NavigationStarting(WebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (FindRendererRun(sender) is { } run && IsRunDocument(run, args.Uri))
        {
            run.NavigationId = args.NavigationId;
            return;
        }
        args.Cancel = true;
    }

    private void ThemeRenderer_NavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess && FindRendererRun(sender) is { } run && run.NavigationId == args.NavigationId)
            ReportWebFailure(run, $"Navigation failed: {args.WebErrorStatus}");
    }

    private void ThemeRenderer_ProcessFailed(WebView2 sender, CoreWebView2ProcessFailedEventArgs args)
    {
        if (FindRendererRun(sender) is { } run && args.ProcessFailedKind is
            (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited or
             CoreWebView2ProcessFailedKind.RenderProcessUnresponsive))
            ReportWebFailure(run, $"Renderer process failed: {args.ProcessFailedKind}");
    }

    private void ThemeRenderer_WebMessageReceived(WebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (FindRendererRun(sender) is not { WebFailed: false } run)
            return;
        if (!IsRunDocument(run, args.Source))
        {
            Debug.WriteLine("Theme renderer ignored a message from an unexpected document.");
            return;
        }

        try
        {
            using var message = JsonDocument.Parse(args.WebMessageAsJson);
            var data = message.RootElement;
            if (data.ValueKind != JsonValueKind.Object || ReadString(data, "source") != "launcher-theme-player" ||
                ReadString(data, "mode") != run.Mode || !data.TryGetProperty("schemaVersion", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int schemaVersion) || schemaVersion != 1)
                return;

            string? messageType = ReadString(data, "type");
            switch (messageType)
            {
                case "firstFrame":
                    ThemeLog($"渲染器首帧到达（mode={run.Mode}）");
                    MarkFirstFrame(run);
                    break;
                case "sceneSelected":
                case "sceneReady":
                case "frameDrawn":
                    if (messageType == "sceneSelected")
                        ThemeLog($"渲染器选中场景：{ReadString(data, "sceneId")}（mode={run.Mode}）");
                    break;
                case "visibility":
                    // 页面报告自身隐藏（窗口最小化）时不再顺着停掉声音：最小化只留音乐。
                    // 画布由 SetSurfaceSuspended 在窗口不可见时折叠掉。
                    break;
                case "heartbeat":
                    // 看门狗的输入：节流层放行的帧数 + 页面自己以为的可见性。
                    if (data.TryGetProperty("frames", out var frames) && frames.TryGetInt32(out int frameCount))
                        run.WebFrames = frameCount;
                    run.WebHidden = data.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True;
                    if (data.TryGetProperty("cueFrames", out var cueFrames) && cueFrames.TryGetInt32(out int cueFrameCount))
                        run.CueFrames = cueFrameCount;
                    run.CueSuspended = data.TryGetProperty("cueSuspended", out var cueSuspended) && cueSuspended.ValueKind == JsonValueKind.True;
                    if (data.TryGetProperty("elapsed", out var timelineElapsed) && timelineElapsed.TryGetDouble(out double elapsed))
                        run.TimelineElapsed = elapsed;
                    if (data.TryGetProperty("sceneElapsed", out var sceneElapsed) && sceneElapsed.TryGetDouble(out double sceneTime))
                        run.TimelineSceneElapsed = sceneTime;
                    if (run.LastProgressTicks == 0)
                        run.LastProgressTicks = Environment.TickCount64;
                    break;
                case "completed" when run.IsIntro:
                    run.FirstFrame.TrySetResult();
                    run.Finished.TrySetResult();
                    break;
                case "error":
                    ReportWebFailure(run, ReadString(data, "message") ?? "The theme renderer reported an error.");
                    break;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed renderer messages.
        }
    }

    private static string? ReadString(JsonElement data, string key) =>
        data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private void ReportWebFailure(PlaybackRun run, string message)
    {
        if (run.WebFailed)
            return;
        ThemeLog($"渲染器失败（mode={run.Mode}）：{message}");
        run.WebFailed = true;
        ReleaseSoundtrack(run);
        if (!run.IsIntro)
        {
            if (run.Renderer is { } renderer)
                renderer.Visibility = Visibility.Collapsed;
            ShowStatusPanel("themeLoadingFallbackTitle");
            // Do not close a WebView from inside its own ProcessFailed callback.
            _ = DispatcherQueue.TryEnqueue(() =>
            {
                if (IsActive(run))
                    ReleaseWebRenderer(run);
            });
        }
        run.FirstFrame.TrySetResult();
        run.Finished.TrySetResult();
    }

    private void ReleaseWebRenderer(PlaybackRun run)
    {
        if (run.Renderer is not { } renderer)
            return;
        run.Renderer = null;
        renderer.NavigationStarting -= ThemeRenderer_NavigationStarting;
        renderer.NavigationCompleted -= ThemeRenderer_NavigationCompleted;
        renderer.CoreProcessFailed -= ThemeRenderer_ProcessFailed;
        renderer.WebMessageReceived -= ThemeRenderer_WebMessageReceived;
        try
        {
            if (run.Core is { } core)
            {
                if (run.ResourceRequest is { } request)
                    core.WebResourceRequested -= request;
                core.ClearVirtualHostNameToFolderMapping(ThemeAssetHost);
            }
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme renderer subscription could not detach: {error.Message}");
        }
        run.Core = null;
        run.ResourceRequest = null;
        SceneHost.Children.Remove(renderer);
        // Retire it immediately. Close after pending WinRT initialization so it
        // cannot create a controller after being closed and detached.
        _ = CloseWebRendererAsync(renderer, run.WebInitialization);
    }

    private static async Task CloseWebRendererAsync(WebView2 renderer, Task? initialization)
    {
        if (initialization is not null)
        {
            try { await initialization; }
            catch (Exception error) when (IsPlaybackError(error) || error is OperationCanceledException)
            {
                Debug.WriteLine($"Theme renderer initialization ended: {error.Message}");
            }
        }
        try { renderer.Close(); }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme renderer could not close: {error.Message}");
        }
    }

    private void MarkFirstFrame(PlaybackRun run)
    {
        if (!IsActive(run) || !run.FirstFrame.TrySetResult())
            return;
        HideStatusPanel();
        if (!run.IsIntro)
            PublishLoadingStatus(run);
        if (!run.SoundtrackSuspended)
            SetSoundtrackSuspended(run, false);
        // 兜底：渲染器是在场景层不可见时建的 —— 它内部很可能一直以为自己不可见。
        // 首帧既然到了，就趁这时候给元素一次可见性脉冲，让 WebView2 重新同步可见性。
        if (run.RendererCreatedWhileClosed)
        {
            run.RendererCreatedWhileClosed = false;
            ThemeLog($"渲染器是在场景层不可见时创建的（mode={run.Mode}），首帧到达后补一次可见性脉冲");
            PulseRendererVisibility(run);
            NudgeRenderer(run);
        }
    }

    private void PrepareSoundtrack(PlaybackRun run, LauncherThemePack theme)
    {
        IReadOnlyList<string> tracks = run.IsIntro
            ? theme.LauncherIntroAudio is { } intro ? [intro] : []
            : theme.GameLaunchAudioTracks;
        if (tracks.Count == 0)
            return;

        try
        {
            var player = new MediaPlayer
            {
                AutoPlay = false,
                IsLoopingEnabled = !run.IsIntro && tracks.Count == 1,
                // These are launcher background music tracks, not in-game effects.
                AudioCategory = MediaPlayerAudioCategory.Media,
                Volume = run.IsIntro ? 1 : 0.7
            };
            // This transient player has no transport UI; keep it out of the global
            // system media controls so they cannot take ownership of playback.
            player.CommandManager.IsEnabled = false;
            run.Soundtrack = player;
            player.MediaFailed += (sender, args) =>
            {
                Debug.WriteLine($"Theme soundtrack could not play: {args.ErrorMessage}");
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (IsActive(run) && ReferenceEquals(run.Soundtrack, player))
                        ReleaseSoundtrack(run);
                });
            };
            foreach (string track in tracks)
            {
                string path = ResolvePath(theme, track);
                run.SoundtrackSources.Add(MediaSource.CreateFromUri(new Uri(path, UriKind.Absolute)));
            }

            if (run.SoundtrackSources.Count == 1)
                player.Source = run.SoundtrackSources[0];
            else
            {
                // Randomize once per launch. Each track is heard before any repeats,
                // and the last/first track of the repeating list are different.
                var shuffled = run.SoundtrackSources.ToArray();
                Random.Shared.Shuffle(shuffled.AsSpan());
                // AutoRepeatEnabled joins the playlist tail back to its head. Keep
                // that boundary different too, or a shuffle may repeat one track.
                if (ReferenceEquals(shuffled[0], shuffled[^1]))
                {
                    int differentTrack = Array.FindIndex(shuffled, 0, shuffled.Length - 1,
                        source => !ReferenceEquals(source, shuffled[^1]));
                    (shuffled[0], shuffled[differentTrack]) = (shuffled[differentTrack], shuffled[0]);
                }
                var playlist = new MediaPlaybackList { AutoRepeatEnabled = true };
                foreach (var source in shuffled)
                    playlist.Items.Add(new MediaPlaybackItem(source));
                player.Source = playlist;
            }
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Could not prepare theme soundtrack: {error.Message}");
            ReleaseSoundtrack(run);
        }
    }

    private static void SetSoundtrackSuspended(PlaybackRun run, bool suspended)
    {
        if (!run.IsPresented || !run.FirstFrame.Task.IsCompletedSuccessfully)
        {
            run.SoundtrackSuspended = suspended;
            return;
        }
        if (run.Soundtrack is not { } player)
            return;
        if (suspended == run.SoundtrackSuspended && (suspended || run.SoundtrackStarted))
            return;

        run.SoundtrackSuspended = suspended;
        try
        {
            if (suspended)
                player.Pause();
            else
            {
                // firstFrame is emitted only after the renderer has drawn its
                // first scene, so authored music starts on that same timeline tick.
                player.Play();
                run.SoundtrackStarted = true;
            }
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Could not change theme soundtrack state: {error.Message}");
            ReleaseSoundtrack(run);
        }
    }

    private static void ReleaseSoundtrack(PlaybackRun run)
    {
        var player = run.Soundtrack;
        run.Soundtrack = null;
        if (player is not null)
        {
            try { player.Dispose(); }
            catch (Exception error) when (IsPlaybackError(error))
            {
                Debug.WriteLine($"Theme soundtrack could not close: {error.Message}");
            }
        }
        foreach (var source in run.SoundtrackSources)
        {
            try { source.Dispose(); }
            catch (Exception error) when (IsPlaybackError(error))
            {
                Debug.WriteLine($"Theme soundtrack source could not close: {error.Message}");
            }
        }
        run.SoundtrackSources.Clear();
        run.SoundtrackStarted = false;
        run.SoundtrackSuspended = false;
    }

    private void StartVideo(PlaybackRun run, string path)
    {
        var player = new MediaPlayer { AutoPlay = false, AudioCategory = MediaPlayerAudioCategory.Movie };
        run.Video = player;
        player.MediaEnded += (_, _) => run.Finished.TrySetResult();
        player.MediaFailed += (_, args) =>
        {
            Debug.WriteLine($"Theme intro video could not play: {args.ErrorMessage}");
            run.Finished.TrySetResult();
        };
        var element = new MediaPlayerElement
        {
            Stretch = Stretch.UniformToFill,
            AreTransportControlsEnabled = false,
            IsHitTestVisible = false,
            IsTabStop = false
        };
        run.VideoElement = element;
        SceneHost.Children.Add(element);
        element.SetMediaPlayer(player);
        run.VideoSource = MediaSource.CreateFromUri(new Uri(path, UriKind.Absolute));
        element.Source = run.VideoSource;
        player.Play();
    }

    private void ReleaseVideo(PlaybackRun run)
    {
        if (run.Video is not { } player)
            return;
        var source = run.VideoSource;
        var element = run.VideoElement;
        run.Video = null;
        run.VideoSource = null;
        run.VideoElement = null;

        try
        {
            if (player.PlaybackSession.CanPause)
                player.Pause();
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme video could not pause before detaching: {error.Message}");
        }

        bool detached = element is null;
        if (element is not null)
        {
            bool sourceCleared = false;
            bool playerDetached = false;
            try
            {
                element.Source = null;
                sourceCleared = true;
            }
            catch (Exception error) when (IsPlaybackError(error))
            {
                Debug.WriteLine($"Theme video source could not be cleared: {error.Message}");
            }
            try
            {
                element.SetMediaPlayer(null);
                playerDetached = true;
            }
            catch (Exception error) when (IsPlaybackError(error))
            {
                Debug.WriteLine($"Theme video presenter could not detach its player: {error.Message}");
            }

            detached = sourceCleared && playerDetached;
            if (detached)
            {
                SceneHost.Children.Remove(element);
            }
        }

        if (!detached)
        {
            run.Video = player;
            run.VideoSource = source;
            run.VideoElement = element;
            if (run.VideoDetachAttempts++ < 1 && DispatcherQueue.TryEnqueue(() => ReleaseVideo(run)))
                return;

            Debug.WriteLine("Theme video remains attached; disposal was skipped to protect the presenter.");
            return;
        }

        try { player.Dispose(); }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme video could not close: {error.Message}");
        }
        try { source?.Dispose(); }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme video source could not close: {error.Message}");
        }
    }

    private static bool IsPlaybackError(Exception error) => error is InvalidOperationException or IOException or
        UnauthorizedAccessException or COMException or ArgumentException or TimeoutException or NotSupportedException;

    private static string[] ResolveFrames(LauncherThemePack theme, IReadOnlyList<string> frames) =>
        frames.Select(frame => ResolvePath(theme, frame)).ToArray();

    private static string ResolvePath(LauncherThemePack theme, string relativePath) =>
        Path.GetFullPath(Path.Combine(theme.RootPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    // Only use an explicitly supplied sequence, not screenshots in place of a
    // layered renderer that failed to load.
    private bool TryStartFrames(PlaybackRun run, int intervalMilliseconds, string[] intro, string[] loop)
    {
        string[] frames = [.. intro, .. loop];
        if (frames.Length < 2 || !frames.All(File.Exists))
            return false;

        _frames = frames;
        _loopStartIndex = intro.Length;
        _frameDurationMilliseconds = Math.Clamp(intervalMilliseconds > 0 ? intervalMilliseconds : DefaultFrameDurationMilliseconds, 16, 10_000);
        if (!run.IsIntro)
        {
            // Bind readiness to this run's bitmap, not to events on the shared Image control.
            var first = new BitmapImage();
            first.ImageOpened += (_, _) => MarkFirstFrame(run);
            first.ImageFailed += (_, args) => ReportFrameFailure(run, args.ErrorMessage);
            _frameBitmaps.Add(frames[0], first);
            RenderFrameBlend(0, 0, 0);
            first.UriSource = new Uri(frames[0], UriKind.Absolute);
            return true;
        }
        RenderFrameBlend(0, 0, 0);
        return true;
    }

    private void ClearFrames()
    {
        _renderClock.Stop();
        _frames = Array.Empty<string>();
        _frameBitmaps.Clear();
        _displayedFrontPath = _displayedBackPath = null;
        SceneFront.Source = SceneBack.Source = null;
        SceneFront.Visibility = SceneBack.Visibility = Visibility.Collapsed;
    }

    private void RenderClock_Tick(object? sender, LauncherThemeRenderTickEventArgs args)
    {
        if (_run is not { } run || !IsActive(run) || _frames.Length == 0)
            return;

        double position = args.Elapsed.TotalMilliseconds / _frameDurationMilliseconds;
        int loopCount = _frames.Length - _loopStartIndex;
        if (loopCount > 0 && position >= _loopStartIndex)
        {
            double offset = (position - _loopStartIndex) % loopCount;
            int index = (int)offset;
            int next = (index + 1) % loopCount;
            RenderFrameBlend(_loopStartIndex + index, _loopStartIndex + next, FadeFraction(offset - index));
            return;
        }

        if (position >= _frames.Length)
        {
            FinishFrames(run);
            return;
        }

        int frame = (int)position;
        RenderFrameBlend(frame, Math.Min(frame + 1, _frames.Length - 1), FadeFraction(position - frame));
    }

    private void Frame_ImageOpened(object sender, RoutedEventArgs args)
    {
        if (_frames.Length == 0 || _renderClock.IsRunning || _run is not { IsIntro: true } run || !IsActive(run))
            return;
        MarkFirstFrame(run);
        _renderClock.Start();
    }

    private void Frame_ImageFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (_run is not { } run || (!run.IsIntro && !run.IsPresented))
            return;
        ReportFrameFailure(run, args.ErrorMessage);
    }

    private void ReportFrameFailure(PlaybackRun run, string message)
    {
        if (_frames.Length == 0 || !IsActive(run))
            return;
        Debug.WriteLine($"Theme frame could not be decoded: {message}");
        FinishFrames(run);
    }

    private void FinishFrames(PlaybackRun run)
    {
        _renderClock.Stop();
        ReleaseSoundtrack(run);
        if (run.IsIntro)
        {
            run.Finished.TrySetResult();
        }
        else
        {
            ClearFrames();
            ShowStatusPanel("themeLoadingFallbackTitle");
            run.FirstFrame.TrySetResult();
        }
    }

    private static double FadeFraction(double frameFraction) => Math.Clamp(frameFraction * 2, 0, 1);

    private void RenderFrameBlend(int index, int nextIndex, double blend)
    {
        string frontPath = _frames[index];
        string backPath = _frames[nextIndex];
        if (!string.Equals(_displayedFrontPath, frontPath, StringComparison.OrdinalIgnoreCase))
        {
            SceneFront.Source = GetFrameBitmap(frontPath);
            _displayedFrontPath = frontPath;
        }
        SceneFront.Visibility = Visibility.Visible;
        if (blend <= 0 || string.Equals(frontPath, backPath, StringComparison.OrdinalIgnoreCase))
        {
            SceneBack.Visibility = Visibility.Collapsed;
            return;
        }

        if (!string.Equals(_displayedBackPath, backPath, StringComparison.OrdinalIgnoreCase))
        {
            SceneBack.Source = GetFrameBitmap(backPath);
            _displayedBackPath = backPath;
        }
        SceneBack.Opacity = blend;
        SceneBack.Visibility = Visibility.Visible;
    }

    private BitmapImage GetFrameBitmap(string path)
    {
        if (_frameBitmaps.TryGetValue(path, out var bitmap))
            return bitmap;

        bitmap = new BitmapImage(new Uri(path, UriKind.Absolute));
        _frameBitmaps[path] = bitmap;
        return bitmap;
    }

    private Task AnimateSurfaceAsync(bool opening, bool reduceMotion)
    {
        // 这一层是整窗的 Grid，Background 是实色：**哪怕 Opacity=0 也照样吃指针**。
        // 它 ZIndex 比主界面的仓库面板、参数浮层都高，所以只要它保留命中测试，
        // 那几层就收不到滚轮和点击（表现为"列表滚不动、点了没反应"）。
        // 只在真正播放（opening）时接指针，收起时立刻放行。
        PlaybackRoot.IsHitTestVisible = opening;
        double from = PlaybackRoot.Opacity;
        StopSurfaceAnimation();
        double target = opening ? 1 : 0;
        if (reduceMotion || Math.Abs(from - target) < 0.001)
        {
            PlaybackRoot.Opacity = target;
            return Task.CompletedTask;
        }

        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = from,
            To = target,
            Duration = TimeSpan.FromMilliseconds(opening ? 300 : 240),
            EasingFunction = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn },
        };
        Storyboard.SetTarget(fade, PlaybackRoot);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _surfaceCompletion = completion;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_surfaceStoryboard, storyboard))
                return;
            _surfaceStoryboard = null;
            _surfaceCompletion = null;
            storyboard.Stop();
            // Stop removes the animated value; retain the final opacity in layout.
            PlaybackRoot.Opacity = target;
            completion.TrySetResult();
        };
        _surfaceStoryboard = storyboard;
        try
        {
            storyboard.Begin();
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            StopSurfaceAnimation();
            PlaybackRoot.Opacity = target;
            Debug.WriteLine($"Theme surface transition skipped: {error.Message}");
        }
        return completion.Task;
    }

    private void StopSurfaceAnimation()
    {
        var storyboard = _surfaceStoryboard;
        var completion = _surfaceCompletion;
        _surfaceStoryboard = null;
        _surfaceCompletion = null;
        try
        {
            storyboard?.Stop();
        }
        finally
        {
            completion?.TrySetResult();
        }
    }

    private void ShowStatusPanel(string titleKey)
    {
        PlaybackRoot.Background = new SolidColorBrush(_fallbackBackground);
        FallbackTitle.Text = _text(titleKey);
        FallbackPanel.Visibility = Visibility.Visible;
        FallbackProgressRing.IsActive = !_reduceMotion;
    }

    private void HideStatusPanel()
    {
        FallbackProgressRing.IsActive = false;
        FallbackPanel.Visibility = Visibility.Collapsed;
    }

    private void SetBrush(string key, Color color)
    {
        if (Resources[key] is SolidColorBrush brush)
            brush.Color = color;
    }

    private void Playback_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_run is not { } run || args.Handled)
            return;
        if (run.IsIntro)
        {
            if (args.Key is VirtualKey.Space or VirtualKey.Tab or VirtualKey.Enter or VirtualKey.Escape or VirtualKey.Back
                or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)
                args.Handled = true;
            if (args.Key == VirtualKey.Space && !args.KeyStatus.WasKeyDown && IsActive(run))
                run.SkipArmed = true;
            return;
        }
        if (args.Key is not (VirtualKey.Escape or VirtualKey.Back))
            return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown)
            RequestReturn();
    }

    private void Playback_PreviewKeyUp(object sender, KeyRoutedEventArgs args)
    {
        if (_run is not { IsIntro: true } run || args.Key != VirtualKey.Space)
            return;
        // Close after release so the matching key-up never reaches the launcher.
        args.Handled = true;
        if (run.SkipArmed)
            RequestReturn();
    }

    private void PlaybackRoot_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (_run is not { IsIntro: true })
            return;
        args.Handled = true;
        RequestReturn();
    }

    private void RequestReturn()
    {
        if (_run is not { } run || !IsActive(run))
            return;
        if (!run.IsIntro)
            ReturnRequested?.Invoke(this, EventArgs.Empty);
        // The shell normally calls HideAsync synchronously from the event.
        if (IsActive(run))
            _ = ClosePlaybackAsync(run);
    }

    private sealed class PlaybackRun
    {
        internal PlaybackRun(bool isIntro, bool reduceMotion)
        {
            IsIntro = isIntro;
            ReduceMotion = reduceMotion;
            Token = Cancellation.Token;
        }

        internal bool IsIntro { get; }
        internal string Mode => IsIntro ? "launcher" : "game";
        internal bool ReduceMotion { get; }
        internal CancellationTokenSource Cancellation { get; } = new();
        internal CancellationToken Token { get; }
        internal TaskCompletionSource FirstFrame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool IsClosing { get; set; }
        internal bool IsPresented { get; set; }
        internal bool SkipArmed { get; set; }
        internal LauncherThemeLoadingTextLayout LoadingTextLayout { get; set; }
        internal string? LoadingInformation { get; set; }
        internal double? LoadingPercentage { get; set; }
        internal MediaPlayer? Soundtrack { get; set; }
        internal List<MediaSource> SoundtrackSources { get; } = new();
        internal bool SoundtrackSuspended { get; set; }
        /// <summary>渲染器报上来的累计帧数；-1 = 还没有渲染器心跳（视频 / 帧序列）。</summary>
        internal int WebFrames { get; set; } = -1;
        internal int WebFramesAtLastProgress { get; set; } = -1;
        internal int WebFramesAtLastLog { get; set; }
        internal bool WebHidden { get; set; }
        /// <summary>上一次帧计数上涨（或有意停摆重置）的时刻，Environment.TickCount64。</summary>
        internal long LastProgressTicks { get; set; }
        internal long LastLogTicks { get; set; }
        internal int RepairAttempts { get; set; }
        /// <summary>转圈（loading cue）自己画了多少帧，-1 = 这个变体没有动态 cue。</summary>
        internal int CueFrames { get; set; } = -1;
        internal int CueFramesAtLastLog { get; set; }
        internal bool CueSuspended { get; set; }
        /// <summary>渲染器创建时场景层还没显示（Opacity&lt;1 / 未 present）。</summary>
        internal bool RendererCreatedWhileClosed { get; set; }
        /// <summary>页面自报的时间轴位置（秒）；-1 = 这个变体不上报。</summary>
        internal double TimelineElapsed { get; set; } = -1;
        internal double TimelineSceneElapsed { get; set; } = -1;
        internal double TimelineAtLastProgress { get; set; } = -1;
        internal bool SoundtrackStarted { get; set; }
        internal WebView2? Renderer { get; set; }
        internal Task? WebInitialization { get; set; }
        internal CoreWebView2? Core { get; set; }
        internal Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2WebResourceRequestedEventArgs>? ResourceRequest { get; set; }
        internal Uri? DocumentUri { get; set; }
        internal ulong? NavigationId { get; set; }
        internal bool WebFailed { get; set; }
        internal MediaPlayer? Video { get; set; }
        internal MediaSource? VideoSource { get; set; }
        internal MediaPlayerElement? VideoElement { get; set; }
        internal int VideoDetachAttempts { get; set; }
    }
}
