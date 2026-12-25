using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// Host side of the home surface.
///
/// The launcher no longer implements a canvas: it discovers plugins, hands the first
/// surface provider a context, and places whatever element comes back. Everything about
/// widgets — layout, editing, persistence — belongs to the plugin.
/// </summary>
public sealed partial class MainWindow
{
    private readonly SystemMonitor _systemMonitor = new();
    private LauncherPluginHost? _pluginHost;
    private LauncherPluginServices? _pluginServices;
    private FrameworkElement? _pluginSurfaceElement;
    private PortWatchClient? _portWatchClient;
    private LauncherWidgetsSurface? _widgetsSurface;
    private FileSystemWatcher? _workshopRegistryWatcher;
    private int _modBridgeNotifyQueued;
    private bool _homeCanvasInitialized;

    // Stage geometry handed to the surface so it can lay itself out.
    private const double CanvasStageWidth = 1280;
    private const double CanvasStageHeight = 720;

    private int _pluginRepaintQueued;

    /// <summary>
    /// Repaints once for any number of plugin brush changes, always on a later dispatcher turn.
    /// </summary>
    private void QueuePluginRepaint()
    {
        if (_closed || Interlocked.Exchange(ref _pluginRepaintQueued, 1) != 0)
            return;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                Volatile.Write(ref _pluginRepaintQueued, 0);
                if (!_closed)
                    ApplyAppearance();
            }))
        {
            Volatile.Write(ref _pluginRepaintQueued, 0);
        }
    }

    /// <summary>The plugin host, exposed so the settings 插件 page can manage it.</summary>
    internal LauncherPluginHost? PluginHostForSettings => _pluginHost;

    private void InitializeHomeCanvas()
    {
        _pluginServices = new LauncherPluginServices(() => _text.Language, () => GreetingText.Text);
        _pluginServices.AttachLoadSampler(SampleMachineLoad);
        // Plugins get the window's own view of the theme, window state and machine load.
        _pluginServices.Bridge = this;

        // 插件网络走连接设置里的代理，窗口状态走同一套最小化判定：两者都是「能力」，
        // 在 Start() 之前就要挂上，否则插件在 Initialize 里读到的是空壳。
        _pluginHost = new LauncherPluginHost(_pluginServices)
        {
            Http = new PluginHttpAccess(),
            Window = _hostWindowState,
        };
        // 账号能力要在 Start() 之前挂上：插件在 Initialize 里就会读 IPluginHost.Account。
        // 这里只给「账号现在在哪」，登录 / 登出由 UpdateAccountDisplay 推一次变化通知。
        _pluginHost.AttachAccount(() => _account, HandlePluginAuthRejectedAsync);
        _pluginHost.AccountPreferencesUpdated += (_, _) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed)
                    RefreshAccountPreferences(force: true);
            });
        };

        // A theme plugin that restyles a brush asks for a repaint; ApplyAppearance rewrites
        // every palette brush, so the override reaches the shell without a restart.
        // Queued instead of called inline: a plugin may restyle a brush from any thread
        // (ApplyAppearance on a worker thread throws RPC_E_WRONG_THREAD), and a plugin that
        // restyles from inside a theme notification would otherwise re-enter ApplyAppearance
        // while the window is still laying out.
        _pluginHost.ThemeOverridesChanged = QueuePluginRepaint;
        _pluginHost.WidgetRefreshRequested += (_, pluginId) =>
        {
            if (pluginId == PluginStartupPolicy.DanmakuId)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_closed) return;
                    RefreshNicknameRankBadges();
                    PreferencesPane.RefreshRankStyles();
                });
                return;
            }
            DispatcherQueue.TryEnqueue(RefreshPluginSurfaceWidgets);
        };
        _pluginHost.CleanupRemoved();
        _pluginHost.Start();
        PreferencesPane.AttachPluginHost(_pluginHost);
        // Account restoration can finish before the widget settings are available.
        if (_account != null) RefreshNicknameRankBadges();

        _portWatchClient = new PortWatchClient(
            refreshInterval: () => TimeSpan.FromMinutes(Math.Clamp(LauncherWidgetSettingsStore.Load().RefreshMinutes, 2, 60)),
            onUpdated: () => _widgetsSurface?.RefreshPortWatch());
        Ai.AiV2Actions.Attach(_portWatchClient);
        if (!LauncherSingleInstance.NotificationProbe)
            _portWatchClient.Start();

        PreferencesPane.WidgetsSettingsChanged += (_, _) =>
        {
            _widgetsSurface?.ReloadSettings();
            RefreshDanmakuLayout();
        };
        PreferencesPane.WidgetsResetRequested += (_, _) =>
        {
            if (_widgetsSurface is not null)
                _widgetsSurface.ResetLayout();
            else
            {
                var settings = LauncherWidgetSettingsStore.Load();
                settings.PositionsFor(_appearance.ModernHome).Clear();
                LauncherWidgetSettingsStore.Save(settings);
                RefreshDanmakuLayout();
            }
        };

        // A plugin can be enabled, disabled, installed or removed from settings; any of
        // those can change which surface is on screen.
        PreferencesPane.PluginsChanged += (_, _) =>
        {
            ApplyPluginSurface();
            ApplySurfaceShell();
            ApplyPluginOverlays();
            QueueModBridgeChanged();
        };
        PreferencesPane.RepositoryStateChanged += (_, _) => QueueModBridgeChanged();
        PreferencesPane.WorkshopTransferChanged += activity =>
        {
            if (activity is null)
                QueueModBridgeChanged();
        };
        PreferencesPane.Dismissed += (_, _) => QueueModBridgeChanged();
        StartWorkshopRegistryWatcher();

        InitializePluginOverlays();
        ApplyPluginSurface();
        ApplyPluginOverlays();
        ApplySurfaceShell();
        _homeCanvasInitialized = true;
        // Ordinary startup has already begun moving the shell while plugins loaded.
        // Start these elements on their first frame, even after a slow update handshake.
        TransitionHomeWidgets(!_startupHomePending && !_themePlaybackHidesCaption);
        SyncDashboardCardsWithSurface();

        LogPluginSummary();

        // Dropping a plugin folder next to the exe is enough: re-scan whenever the window
        // comes back to the foreground, then mount whatever is new.
        Activated += (_, _) => RescanPlugins();
    }

    /// <summary>
    /// Pick up plugin folders added while the launcher is running, and mount a surface if
    /// one just appeared. This is what makes "drop the folder in and it works" true.
    /// </summary>
    private void RescanPlugins()
    {
        if (_pluginHost is null)
            return;

        var added = _pluginHost.ScanForNew();
        if (added.Count == 0)
            return;

        LauncherLog.Write("plugins", $"热加载 {added.Count} 个插件");
        ApplyPluginSurface();
        ApplyPluginOverlays();
        LogPluginSummary();
    }

    /// <summary>
    /// Build and place the surface from the first plugin that provides one.
    ///
    /// Only one surface is hosted: it owns the home stage, and a second full-stage element
    /// would have nowhere to go.
    /// </summary>
    private void ApplyPluginSurface()
    {
        if (_pluginHost is null || PluginSurfaceHost is null)
            return;

        var provider = _pluginHost.SurfacePlugins().FirstOrDefault();
        if (provider?.SurfaceProvider is null)
        {
            if (_widgetsSurface is null)
            {
                _widgetsSurface = CreateBuiltInWidgetsSurface();
                _widgetsSurface.SetModernHome(_appearance.ModernHome);
                SyncWidgetDockHeight();
                _widgetsSurface.LayoutReset += RefreshDanmakuLayout;
                _widgetsSurface.CardBoundsChanged += QueueSyncOverlayGeometry;
            }
            _pluginSurfaceElement = _widgetsSurface;
            if (!ReferenceEquals(PluginSurfaceHost.Content, _widgetsSurface))
                PluginSurfaceHost.Content = _widgetsSurface;
            PluginSurfaceHost.Visibility = Visibility.Visible;
            _widgetsSurface.SetSelectedRepo(SelectedRepository ?? string.Empty);
            _widgetsSurface.SetLanguage(_text.Language);
            _widgetsSurface.RefreshContent();
            SyncCornerRadii(_widgetsSurface);
            SyncDashboardCardsWithSurface();
            return;
        }

        if (_pluginSurfaceElement is not null &&
            !ReferenceEquals(_pluginSurfaceElement, _widgetsSurface) &&
            ReferenceEquals(PluginSurfaceHost.Content, _pluginSurfaceElement))
        {
            PluginSurfaceHost.Visibility = Visibility.Visible;
            provider.SurfaceProvider.RefreshWidgets();
            SyncDashboardCardsWithSurface();
            return;
        }

        try
        {
            var services = _pluginServices ??= new LauncherPluginServices(() => _text.Language, () => GreetingText.Text);
            services.AttachLoadSampler(SampleMachineLoad);
            services.Bridge = this;
            var context = new PluginSurfaceContext(
                key => (Brush)ResolvePaletteBrush(key),
                _text.Get,
                _text.Language,
                services.Snapshot(),
                _pluginHost.SettingsFor(provider.Manifest.Id),
                new PluginLogger(provider.Manifest.Id),
                LauncherPaths.DataDir,
                CanvasStageWidth,
                CanvasStageHeight,
                () => CollectWidgetContributions(builtIn: false),
                CollectMovables)
            {
                // The surface can lock the shell while it is being edited.
                ShellInteractive = SetShellControlsEnabled,
            };

            _pluginSurfaceElement = _pluginHost.Guard(provider,
                () => provider.SurfaceProvider!.CreateSurface(context));
            PluginSurfaceHost.Content = _pluginSurfaceElement;
            PluginSurfaceHost.Visibility = _pluginSurfaceElement is null
                ? Visibility.Collapsed
                : Visibility.Visible;
            LauncherLog.Write("plugins", $"已挂载插件界面：{provider.Manifest.Id}");

            // 插件自己不知道窗口是 Win10 还是 Win11 档位，宿主在这里补扫一次，
            // 否则切到直角档后插件界面还是圆角。
            SyncCornerRadii(_pluginSurfaceElement);
            SyncDashboardCardsWithSurface();
        }
        catch (Exception error)
        {
            // A surface that throws must not take the home screen with it.
            LauncherLog.Write("plugins", $"{provider.Manifest.Id} 界面构建失败：{error}");
            _pluginSurfaceElement = null;
            PluginSurfaceHost.Content = null;
            PluginSurfaceHost.Visibility = Visibility.Collapsed;
            SyncDashboardCardsWithSurface();
        }
    }

    /// <summary>Palette lookup that works both before and after the shell is loaded.</summary>
    private object ResolvePaletteBrush(string key)
    {
        if (_pluginHost?.BrushOverrideFor(key) is { } overridden)
            return new SolidColorBrush(overridden);
        if (Root.Resources.TryGetValue(key, out object? local) && local is Brush localBrush)
            return localBrush;
        if (Application.Current.Resources.TryGetValue(key, out object? app) && app is Brush appBrush)
            return appBrush;
        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    /// <summary>
    /// Enable or disable the shell around the surface.
    ///
    /// A surface that is being edited disables the launch controls: a drag that started on
    /// the launch button would otherwise deploy the game. Plugins announce the mode through
    /// <see cref="ISurfaceContext"/> movables; the host only needs to know whether to lock
    /// its own controls.
    /// </summary>
    private void ApplySurfaceShell()
    {
        bool hasSurface = _pluginSurfaceElement is not null;
        BottomDock.Visibility = Visibility.Visible;
        _ = hasSurface;
    }

    private MachineLoad SampleMachineLoad()
    {
        var load = _systemMonitor.Sample();
        return new MachineLoad(load.Cpu, load.Gpu, load.Memory);
    }

    /// <summary>
    /// Enable or disable every interactive control in the shell.
    ///
    /// Disabling (rather than swallowing pointer events) keeps a drag that starts on the
    /// launch button from firing it, while the elements themselves stay draggable.
    /// </summary>
    private void SetShellControlsEnabled(bool enabled)
    {
        SetControlsEnabled(ControlPanel, enabled);
        SetControlsEnabled(GreetingProfileRow, enabled);
        if (AiAssistantButton is not null)
            AiAssistantButton.IsEnabled = AiTitleButton.IsEnabled = enabled;
    }

    private static void SetControlsEnabled(DependencyObject root, bool enabled)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Control control && child is not Panel)
                control.IsEnabled = enabled;
            SetControlsEnabled(child, enabled);
        }
    }

    /// <summary>Widgets other plugins contribute, handed to the surface plugin.</summary>
    private IReadOnlyList<HostWidgetContribution> CollectWidgetContributions(bool builtIn)
    {
        var result = new List<HostWidgetContribution>();
        if (_pluginHost is null)
            return result;

        foreach (var (plugin, descriptor) in _pluginHost.AllWidgets())
        {
            if (!builtIn && descriptor.BuiltInSurfaceOnly)
                continue;
            string capturedPluginId = plugin.Manifest.Id;
            string localizedTitle = PluginSettingText.Pick(descriptor.Titles, descriptor.Title, _text.Language);
            result.Add(new HostWidgetContribution
            {
                PluginId = capturedPluginId,
                PluginDirectory = plugin.Folder,
                WidgetId = descriptor.Id,
                Title = localizedTitle.Length > 0 ? localizedTitle : descriptor.Id,
                Glyph = descriptor.Glyph,
                PreferredWidth = descriptor.PreferredWidth,
                PreferredHeight = descriptor.PreferredHeight,
                HideHeader = descriptor.HideHeader,
                Body = descriptor.Body,
                Render = descriptor.Render,
                CreateView = builtIn && descriptor.HideHeader ? descriptor.CreateView : null,
                ExecuteCommand = cmd => { if (plugin.Enabled) _pluginHost?.ExecuteCommand(capturedPluginId, cmd); },
                ExecuteCommandWithArgument = (cmd, arg) =>
                {
                    if (plugin.Enabled)
                        _pluginHost?.ExecuteCommand(capturedPluginId, cmd, arg);
                },
            });
        }
        return result;
    }

    private LauncherWidgetsSurface CreateBuiltInWidgetsSurface()
    {
        var services = _pluginServices ??= new LauncherPluginServices(() => _text.Language, () => GreetingText.Text);
        services.AttachLoadSampler(SampleMachineLoad);
        services.Bridge = this;

        var fpsSources = new IFpsEstimateSource[]
        {
            new PortWatchFpsSource(() => _portWatchClient?.Current ?? new PortWatchSnapshot()),
            new SiteStatsFpsSource(() => _portWatchClient?.Current ?? new PortWatchSnapshot()),
        };

        return new LauncherWidgetsSurface(
            getSnapshot: () => _portWatchClient?.Current ?? new PortWatchSnapshot(),
            getSelectedRepo: () => SelectedRepository ?? string.Empty,
            initialLanguage: _text.Language,
            brush: key => (Brush)ResolvePaletteBrush(key),
            getPluginWidgets: () => CollectWidgetContributions(builtIn: true),
            fpsSources: fpsSources,
            getPluginSettings: pluginId => _pluginHost!.SettingsFor(pluginId),
            getLauncherInfo: () => services.Snapshot(),
            getLauncherText: _text.Get,
            motionEnabled: () => !_reduceMotion && _appearance.MotionEffects == AppearanceMotionEffects.Full,
            playSound: id => PlayThemeSound(id),
            prepareFlyout: PreparePluginFlyout,
            isDark: () => _palette.IsDark,
            isHighContrast: () => _highContrast,
            createHttpClient: PluginHttpAccess.CreateImageClient,
            activePack: () => _activeThemePack?.Id ?? "",
            readFont: (id, file, ct) => WidgetThemeFont.ReadAsync(
                _installedThemePacks.FirstOrDefault(p => p.Id == id), file, ct));
    }

    private void PreparePluginFlyout(FlyoutBase flyout)
    {
        if (_closed)
            return;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        switch (flyout)
        {
            case Flyout contentFlyout:
                LauncherDialog.ApplyFlyoutPalette(contentFlyout, theme);
                if (contentFlyout.Content is DependencyObject contentRoot)
                    SyncCornerRadii(contentRoot);
                break;
            case MenuFlyout menuFlyout:
                LauncherDialog.ApplyFlyoutPalette(menuFlyout, theme);
                break;
        }
        SyncOpenPopupCornerRadii(theme.Rounded);
    }

    private void StartWorkshopRegistryWatcher()
    {
        try
        {
            string dataDir = LauncherPaths.DataDir;
            if (string.IsNullOrWhiteSpace(dataDir) || !Directory.Exists(dataDir))
                return;

            var watcher = new FileSystemWatcher(dataDir, "workshop-installed.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true,
            };
            watcher.Changed += (_, _) => QueueModBridgeChanged();
            watcher.Created += (_, _) => QueueModBridgeChanged();
            watcher.Deleted += (_, _) => QueueModBridgeChanged();
            watcher.Renamed += (_, _) => QueueModBridgeChanged();
            _workshopRegistryWatcher = watcher;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Direct settings/launch/repo events still notify subscribers.
        }
    }

    private void QueueModBridgeChanged()
    {
        if (_closed || _pluginHost is null)
            return;
        if (Interlocked.Exchange(ref _modBridgeNotifyQueued, 1) != 0)
            return;
        if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    await Task.Delay(80).ConfigureAwait(true);
                }
                catch { }
                Volatile.Write(ref _modBridgeNotifyQueued, 0);
                if (!_closed)
                    _pluginHost?.NotifyModBridgeChanged();
            }))
        {
            Volatile.Write(ref _modBridgeNotifyQueued, 0);
        }
    }

    private void DisposeHomeCanvas()
    {
        try
        {
            _workshopRegistryWatcher?.Dispose();
        }
        catch { }
        _workshopRegistryWatcher = null;
        _portWatchClient?.Dispose();
        _portWatchClient = null;
    }

    private void RefreshPluginSurfaceWidgets()
    {
        var provider = _pluginHost?.SurfacePlugins().FirstOrDefault();
        try
        {
            if (provider?.SurfaceProvider is not null)
                provider.SurfaceProvider.RefreshWidgets();
            else
                _widgetsSurface?.RefreshContent();
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"刷新画布小组件失败：{error.Message}");
        }
    }

    /// <summary>Shell elements the surface plugin may reposition.</summary>
    private IReadOnlyList<HostMovableElement> CollectMovables() =>
    [
        new HostMovableElement
        {
            Id = "greeting",
            Element = GreetingText,
            Move = (x, y) => GreetingText.RenderTransform = new TranslateTransform { X = x, Y = y },
        },
        new HostMovableElement
        {
            Id = "account",
            Element = GreetingProfileRow,
            Move = (x, y) => GreetingProfileRow.RenderTransform = new TranslateTransform { X = x, Y = y },
        },
        new HostMovableElement
        {
            Id = "dock",
            Element = ControlPanel,
            Move = (x, y) => ControlPanel.RenderTransform = new TranslateTransform { X = x, Y = y },
        },
    ];

    private void LogPluginSummary()
    {
        if (_pluginHost is null)
            return;
        int enabled = _pluginHost.Plugins.Count(plugin => plugin.Enabled);
        int surfaces = _pluginHost.SurfacePlugins().Count();
        int overlays = _pluginHost.OverlayPlugins().Count();
        LauncherLog.Write("plugins", $"插件就绪：{enabled} 个已启用，{surfaces} 个提供界面，{overlays} 个提供浮层");
        foreach (var plugin in _pluginHost.Plugins.Where(plugin => !plugin.Enabled && plugin.Error.Length > 0))
            LauncherLog.Write("plugins", $"{plugin.Manifest.Id} 未启用：{plugin.Error}");
    }
}
