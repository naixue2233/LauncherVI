using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// 宿主侧的「插件浮层」：和主页舞台是两回事。
///
/// <see cref="ISurfaceProvider"/> 只有一个槽位（<c>ApplyPluginSurface</c> 取第一个），
/// 那是画布插件的地盘；弹幕、录制指示这类东西要盖在整窗上，又不能把画布挤掉，所以走这里。
/// 浮层可以同时挂多个，不参与主页布局，尺寸跟着窗口走。
///
/// 层级：<c>PluginOverlayHost</c> 在 <c>Canvas.ZIndex="25"</c>，高于主题播放层（20）——
/// 后者是一整块盖满窗口的 WebView2 画面，浮层低于它就会被主题视频吞掉。设置 / 控制台 /
/// 仓库选择器这几个面板在自己的 <c>ScaledContent</c> 里（本地 z 7–9），全局 z 比浮层低，
/// 所以「浮层在面板之下」不靠 z 序实现，而是面板一露头就把浮层压下去（见
/// <see cref="ApplyOverlayVisibility"/>）：用户打开设置时必须能看清设置，弹幕不该压在
/// 上面。
///
/// 事件全部收敛到 UI 线程；任何一个插件抛错都只影响它自己那一条挂载。
/// </summary>
public sealed partial class MainWindow
{
    private readonly HostWindowState _hostWindowState = new();
    private readonly List<OverlayMount> _overlayMounts = [];

    /// <summary>设置 / 控制台 / 仓库选择器有没有盖在主页上。</summary>
    private bool _overlayPanelsOpen;

    /// <summary>One mounted overlay: who owns it and what it asked for.</summary>
    private sealed class OverlayMount
    {
        internal LoadedPlugin Plugin = null!;
        internal FrameworkElement Element = null!;
        internal PluginOverlayContext Context = null!;
        internal bool WantsHitTest;
        internal bool HiddenByPlugin;

        /// <summary>上次落进元素上的可见性，避免每次事件都重写一遍属性。</summary>
        internal bool AppliedVisible = true;
    }

    /// <summary>
    /// 挂好窗口状态与浮层容器的监听。必须在插件宿主 <c>Start()</c> 之前调用：
    /// 插件在 <c>Initialize</c> 里就能读到窗口状态。
    /// </summary>
    private void InitializePluginOverlays()
    {
        foreach (FrameworkElement panel in new FrameworkElement[] { PreferencesPane, ConsolePane, RepositoryPickerPanel })
            panel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, OnOverlayPanelVisibilityChanged);

        PluginOverlayHost.SizeChanged += (_, _) => SyncOverlayGeometry();

        // 前台判定沿用宿主已有的一条：Activated 的 Deactivated 才是「不在前台」，
        // 窗口还没显示出来的那种 Activated 也会带 NonClientActivated，这里只关心前台/后台。
        Activated += (_, args) =>
            _hostWindowState.SetActive(args.WindowActivationState != WindowActivationState.Deactivated);

        ApplyOverlayVisibility();
    }

    private void OnOverlayPanelVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        bool open = PreferencesPane.Visibility == Visibility.Visible
            || ConsolePane.Visibility == Visibility.Visible
            || RepositoryPickerPanel.Visibility == Visibility.Visible;
        if (open == _overlayPanelsOpen)
            return;
        _overlayPanelsOpen = open;
        ApplyOverlayVisibility();
    }

    /// <summary>
    /// 按当前插件集合挂载 / 卸载浮层。插件的启用、停用、安装、移除都走这里，
    /// 所以「关掉插件 → 元素回收」不是靠插件自觉，而是宿主真的把元素摘下来。
    /// </summary>
    private void ApplyPluginOverlays()
    {
        if (_pluginHost is null || PluginOverlayHost is null)
            return;

        var live = _pluginHost.OverlayPlugins().ToList();

        // 已经不在列表里的（停用 / 移除 / 加载失败）先摘掉。
        for (int index = _overlayMounts.Count - 1; index >= 0; index--)
        {
            var mount = _overlayMounts[index];
            if (live.Any(plugin => ReferenceEquals(plugin, mount.Plugin)))
                continue;
            UnmountOverlay(mount);
            _overlayMounts.RemoveAt(index);
            LauncherLog.Write("plugins", $"已卸载插件浮层：{mount.Plugin.Manifest.Id}");
        }

        foreach (var plugin in live)
        {
            if (_overlayMounts.Any(mount => ReferenceEquals(mount.Plugin, plugin)))
                continue;
            if (MountOverlay(plugin) is { } mounted)
                _overlayMounts.Add(mounted);
        }

        PluginOverlayHost.Visibility = _overlayMounts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SyncOverlayGeometry();
        ApplyOverlayVisibility();
    }

    private OverlayMount? MountOverlay(LoadedPlugin plugin)
    {
        if (plugin.OverlayProvider is null || _pluginHost is null)
            return null;

        var mount = new OverlayMount { Plugin = plugin };
        try
        {
            var services = new LauncherPluginServices(() => _text.Language, () => GreetingText.Text);
            services.AttachLoadSampler(SampleMachineLoad);

            var context = new PluginOverlayContext(
                key => (Brush)ResolvePaletteBrush(key),
                _text.Get,
                _text.Language,
                services.Snapshot(),
                _pluginHost.SettingsFor(plugin.Manifest.Id),
                new PluginLogger(plugin.Manifest.Id),
                LauncherPaths.DataDir,
                _hostWindowState)
            {
                HitTestRequested = wanted =>
                {
                    mount.WantsHitTest = wanted;
                    ApplyOverlayVisibility();
                },
                VisibleRequested = visible =>
                {
                    mount.HiddenByPlugin = !visible;
                    ApplyOverlayVisibility();
                },
            };
            mount.Context = context;

            var element = plugin.OverlayProvider.CreateOverlay(context);
            if (element is null)
                return null;

            mount.Element = element;
            PluginOverlayHost.Children.Add(element);
            LauncherLog.Write("plugins", $"已挂载插件浮层：{plugin.Manifest.Id}");
            return mount;
        }
        catch (Exception error)
        {
            // 浮层建不起来只是少一层画面，不能把主页带走。
            LauncherLog.Write("plugins", $"{plugin.Manifest.Id} 浮层构建失败：{error}");
            try
            {
                if (mount.Element is not null)
                    PluginOverlayHost.Children.Remove(mount.Element);
            }
            catch (Exception detachError) when (detachError is InvalidOperationException or ArgumentException)
            {
                // Already gone; nothing to undo.
            }
            return null;
        }
    }

    private void UnmountOverlay(OverlayMount mount)
    {
        try
        {
            PluginOverlayHost?.Children.Remove(mount.Element);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // Already detached.
        }

        // 让插件自己收尾（断流、停定时器）。停用路径上 Shutdown 已经由宿主调过一次，
        // 这里的调用只是保底，插件那边必须幂等。
        try
        {
            mount.Plugin.Instance?.Shutdown();
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"{mount.Plugin.Manifest.Id} 浮层收尾失败：{error.Message}");
        }
    }

    /// <summary>窗口尺寸变了就把浮层重新撑满，并通知插件重算轨道 / 坐标。</summary>
    private void SyncOverlayGeometry()
    {
        if (PluginOverlayHost is null || _overlayMounts.Count == 0)
            return;

        double width = PluginOverlayHost.ActualWidth;
        double height = PluginOverlayHost.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        double scale = PluginOverlayHost.XamlRoot?.RasterizationScale ?? 1;
        foreach (var mount in _overlayMounts)
        {
            mount.Element.Width = width;
            mount.Element.Height = height;
            mount.Context.UpdateGeometry(width, height, scale);
        }
    }

    /// <summary>
    /// 浮层的可见性由三件事决定：宿主是否最小化、宿主面板是否打开、插件自己是否要求隐藏。
    /// 最小化时折叠（不进合成树，DWM 不再为它合成），恢复时放回来 —— 和主题画布同一套理由。
    /// </summary>
    private void ApplyOverlayVisibility()
    {
        if (PluginOverlayHost is null)
            return;

        bool hiddenByHost = _hostWindowState.IsMinimized || _overlayPanelsOpen;
        bool anyHitTest = false;

        foreach (var mount in _overlayMounts)
        {
            bool visible = !hiddenByHost && !mount.HiddenByPlugin;
            if (visible != mount.AppliedVisible)
            {
                mount.AppliedVisible = visible;
                mount.Element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
            anyHitTest |= visible && mount.WantsHitTest;
        }

        // 整块容器默认不吃鼠标；只有真的挂着「要点击」的浮层时才打开，
        // 否则一个铺满窗口的 Canvas 会把主页的按钮全挡掉。
        PluginOverlayHost.IsHitTestVisible = anyHitTest;
    }
}
