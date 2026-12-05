using LauncherVI.Plugins;
using Microsoft.UI.Xaml;

namespace LauncherV.Canvas;

/// <summary>
/// The free home canvas, delivered as a plugin.
///
/// The launcher core no longer knows what a widget is: it only asks plugins for a
/// surface and places it. Everything the canvas does — long-press editing, drag, resize,
/// opacity, add/remove, layout persistence, the six built-in widgets, the hardware
/// monitor — lives here.
/// </summary>
public sealed class CanvasPlugin : ILauncherPlugin, ISurfaceProvider
{
    private IPluginHost? _host;
    private LauncherCanvasView? _view;

    public void Initialize(IPluginHost host)
    {
        _host = host;
        host.Log.Info($"画布插件就绪（{host.Launcher.RepositoryCount} 个仓库）");
    }

    public void Shutdown()
    {
        _view = null;
        _host?.Log.Info("画布插件已卸载");
    }

    public FrameworkElement? CreateSurface(ISurfaceContext context)
    {
        if (_view is not null)
            return _view;

        CanvasLayout.DataDirectory = context.DataDirectory;

        _view = new LauncherCanvasView();
        _view.Initialize(
            text: CanvasStrings.For(context.Language, context.Text),
            info: () => context.Launcher,
            language: context.Language,
            brush: context.Brush,
            widgets: () => context.Widgets,
            movables: () => context.Movables,
            shellInteractive: context.SetShellInteractive,
            stageWidth: context.StageWidth,
            stageHeight: context.StageHeight);

        context.Log.Info("画布界面已创建");
        return _view;
    }
}
