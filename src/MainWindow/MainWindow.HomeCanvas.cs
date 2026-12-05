using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    private FrameworkElement? _pluginSurfaceElement;

    // Stage geometry handed to the surface so it can lay itself out.
    private const double CanvasStageWidth = 1280;
    private const double CanvasStageHeight = 720;

    /// <summary>The plugin host, exposed so the settings 插件 page can manage it.</summary>
    internal LauncherPluginHost? PluginHostForSettings => _pluginHost;

    private void InitializeHomeCanvas()
    {
        var services = new LauncherPluginServices(() => _text.Language, () => GreetingText.Text);
        services.AttachLoadSampler(SampleMachineLoad);

        // 插件网络走连接设置里的代理，窗口状态走同一套最小化判定：两者都是「能力」，
        // 在 Start() 之前就要挂上，否则插件在 Initialize 里读到的是空壳。
        _pluginHost = new LauncherPluginHost(services)
        {
            Http = new PluginHttpAccess(),
            Window = _hostWindowState,
        };
        _pluginHost.CleanupRemoved();
        _pluginHost.Start();
        PreferencesPane.AttachPluginHost(_pluginHost);

        // A plugin can be enabled, disabled, installed or removed from settings; any of
        // those can change which surface is on screen.
        PreferencesPane.PluginsChanged += (_, _) =>
        {
            ApplyPluginSurface();
            ApplySurfaceShell();
            ApplyPluginOverlays();
        };

        InitializePluginOverlays();
        ApplyPluginSurface();
        ApplyPluginOverlays();
        ApplySurfaceShell();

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
            PluginSurfaceHost.Content = null;
            PluginSurfaceHost.Visibility = Visibility.Collapsed;
            _pluginSurfaceElement = null;
            return;
        }

        if (_pluginSurfaceElement is not null && ReferenceEquals(PluginSurfaceHost.Content, _pluginSurfaceElement))
        {
            PluginSurfaceHost.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            var services = new LauncherPluginServices(() => _text.Language, () => GreetingText.Text);
            services.AttachLoadSampler(SampleMachineLoad);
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
                CollectWidgetContributions,
                CollectMovables)
            {
                // The surface can lock the shell while it is being edited.
                ShellInteractive = SetShellControlsEnabled,
            };

            _pluginSurfaceElement = provider.SurfaceProvider.CreateSurface(context);            PluginSurfaceHost.Content = _pluginSurfaceElement;
            PluginSurfaceHost.Visibility = _pluginSurfaceElement is null
                ? Visibility.Collapsed
                : Visibility.Visible;
            LauncherLog.Write("plugins", $"已挂载插件界面：{provider.Manifest.Id}");

            // 插件自己不知道窗口是 Win10 还是 Win11 档位，宿主在这里补扫一次，
            // 否则切到直角档后插件界面还是圆角。
            SyncCornerRadii(_pluginSurfaceElement);
        }
        catch (Exception error)
        {
            // A surface that throws must not take the home screen with it.
            LauncherLog.Write("plugins", $"{provider.Manifest.Id} 界面构建失败：{error}");
            _pluginSurfaceElement = null;
            PluginSurfaceHost.Content = null;
            PluginSurfaceHost.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Palette lookup that works both before and after the shell is loaded.</summary>
    private object ResolvePaletteBrush(string key)
    {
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
    private IReadOnlyList<HostWidgetContribution> CollectWidgetContributions()
    {
        var result = new List<HostWidgetContribution>();
        if (_pluginHost is null)
            return result;

        foreach (var (plugin, descriptor) in _pluginHost.AllWidgets())
        {
            result.Add(new HostWidgetContribution
            {
                PluginId = plugin.Manifest.Id,
                WidgetId = descriptor.Id,
                Title = descriptor.Title.Length > 0 ? descriptor.Title : descriptor.Id,
                Glyph = descriptor.Glyph,
                PreferredWidth = descriptor.PreferredWidth,
                PreferredHeight = descriptor.PreferredHeight,
                Body = descriptor.Body,
                Render = descriptor.Render,
            });
        }
        return result;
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
