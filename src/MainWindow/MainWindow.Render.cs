using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace LauncherVI;

/// <summary>
/// 窗口最小化时把主题画布停掉，声音照常放。
/// <para>
/// 主题场景是一个铺满整窗、每帧都在变的 WebView2 画布。最小化之后它照样在渲染，
/// DWM 也照样为它做合成 —— 实测启动器开着时 dwm 从 27% 涨到 68%。所以最小化就把整个
/// 场景层折叠起来（从合成树里摘出去），恢复时再放回来。
/// </para>
/// <para>
/// 只在最小化时停，切到后台/失焦不停 —— 那样画面会在用户点别处时莫名其妙冻住。
/// 音频是独立的 MediaPlayer，不受这里影响：最小化时只剩音乐在放。
/// </para>
/// <para>
/// 折叠/恢复不能只看 VisibilityChanged 的 Visible：那个值说的是「窗口此刻是不是可见」，
/// 里面混着不止「最小化」一种情况（窗口还没真正显示出来、正在隐藏时它也会报 false）。
/// 一报 false 就折叠，WebView2 立刻掉出合成树、Chromium 停掉 rAF，JS 侧任何兜底都没机会跑，
/// 表现就是画面静止。所以判定以 OverlappedPresenter 的状态为准：只有真的最小化才挂起。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    private bool _renderSuspendWired;
    private bool _themeSurfaceSuspended;

    /// <summary>装好最小化暂停/恢复的钩子；重复调用无副作用。</summary>
    internal void WireRenderSuspension()
    {
        if (_renderSuspendWired)
            return;

        _renderSuspendWired = true;
        // 帧停摆自愈要问的就是「窗口到底可不可见」，只有窗口拿得到 Presenter 状态，
        // 所以折叠/恢复的裁决留在这一侧，播放控件只发出请求。
        ThemePlayback.SurfaceRepairRequested += reason => EnsureThemeSurfaceVisible(reason);
        // AppWindow.Changed 的 DidVisibilityChange 在最小化时并不报给我们（实测没触发），
        // Window.VisibilityChanged 才是专门为这个状态开的。
        VisibilityChanged += (_, args) =>
        {
            Engine.LauncherLog.Write("theme",
                $"窗口可见性变化：visible={args.Visible} {WindowStateText()} 场景层已挂起={_themeSurfaceSuspended}");
            ApplyThemeSurfaceState(args.Visible ? "可见性事件：显示" : "可见性事件：隐藏");
        };
        // 兜底二：窗口被激活说明它确实在屏幕上（最小化时不会走到这里），把场景层对一遍。
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
                return;
            Engine.LauncherLog.Write("theme", $"窗口激活：{WindowStateText()}");
            ApplyThemeSurfaceState("窗口激活");
            EnsureThemeSurfaceVisible("窗口激活");
        };
        // 兜底三：布局从 0 恢复成真实尺寸时同理 —— 有些恢复路径只报尺寸不报可见性。
        Root.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0 || args.NewSize.Height <= 0)
                return;
            ApplyThemeSurfaceState("窗口尺寸恢复");
            EnsureThemeSurfaceVisible("窗口尺寸恢复");
        };
        Engine.LauncherLog.Write("theme", "已装好最小化暂停钩子");
    }

    /// <summary>
    /// 按「窗口是不是真的最小化了」决定挂起与否。
    /// <para>
    /// Visible=false 不等于最小化：窗口还没显示出来、正在隐藏的时候它也会报 false，
    /// 而那些时候折叠场景层等于把渲染器关在盒子外面（折叠的元素不进合成树，rAF 直接停）。
    /// 用 Presenter.State == Minimized 当唯一判据，这类「假隐藏」就不再折叠任何东西；
    /// 事件到达时 Presenter 状态可能还没翻到 Minimized，所以延后一拍再确认。
    /// 恢复方向（窗口回来了）立刻生效，不延后。
    /// </para>
    /// </summary>
    private void ApplyThemeSurfaceState(string reason)
    {
        bool minimized = IsWindowMinimized();
        SetThemeSurfaceSuspended(minimized, $"{reason}·最小化={minimized}");
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);

    private bool IsWindowMinimized()
    {
        // Presenter 状态是 WinUI 侧对窗口状态的权威描述；自绘标题栏时这个 Presenter 一直还在。
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            return presenter.State == OverlappedPresenterState.Minimized;

        // 极端情况下（Presenters 换过）退到 HWND 状态：IsIconic 只认真正的 WS_MINIMIZE。
        return IsIconic(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
    }

    private string WindowStateText()
    {
        string presenterState = AppWindow.Presenter is OverlappedPresenter presenter ? presenter.State.ToString() : "(非 Overlapped)";
        return $"presenter={presenterState} appWindowVisible={AppWindow.IsVisible} " +
            $"size={Root.ActualWidth:0}x{Root.ActualHeight:0}";
    }

    private void SetThemeSurfaceSuspended(bool suspended, string reason)
    {
        if (_themeSurfaceSuspended == suspended)
        {
            // 同值的「恢复」也要对一遍：这个事件漏报过一次，画面就永久冻住。
            if (!suspended)
                EnsureThemeSurfaceVisible($"重复的恢复请求（{reason}）");
            return;
        }

        _themeSurfaceSuspended = suspended;
        ThemePlayback.SetWindowMinimized(suspended);
        ThemePlayback.SetSurfaceSuspended(suspended);
        // 插件浮层要的「窗口有没有最小化」就取这一个判定：这里已经是全启动器唯一的权威
        // 来源（Presenter.State + IsIconic 兜底），插件再自己 P/Invoke 一遍只会得出不一样的答案。
        _hostWindowState.SetMinimized(suspended);
        ApplyOverlayVisibility();
        Engine.LauncherLog.Write("theme",
            suspended
                ? $"窗口最小化，已停止主题画布渲染（音乐继续）：{reason}"
                : $"窗口恢复，继续主题画布渲染：{reason}");
    }

    /// <summary>把场景层拉回可见；真在最小化时不抢，折叠是有意的。</summary>
    private void EnsureThemeSurfaceVisible(string reason)
    {
        if (_closed)
            return;
        if (_themeSurfaceSuspended && IsWindowMinimized())
            return;
        // 走到这里说明窗口是真在屏幕上的：哪怕挂起标记还是 true（例如某次假隐藏留下的），
        // 也得放开 —— 折叠着的场景层等于把渲染器关在盒子外面。
        if (_themeSurfaceSuspended)
        {
            Engine.LauncherLog.Write("theme", $"挂起标记已过期（窗口确实可见），撤销：{reason}");
            _themeSurfaceSuspended = false;
            ThemePlayback.SetWindowMinimized(false);
            ThemePlayback.SetSurfaceSuspended(false);
        }
        ThemePlayback.EnsureSurfaceVisible(reason);
    }
}
