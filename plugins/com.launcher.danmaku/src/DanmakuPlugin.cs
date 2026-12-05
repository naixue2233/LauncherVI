using LauncherVI.Plugins;
using Microsoft.UI.Xaml;

namespace LauncherV.Danmaku;

/// <summary>
/// 原生弹幕：把站点 <c>/api/danmaku/events</c> 的 SSE 流画成盖在启动器上的浮层。
///
/// 浮层默认**收起**：只在窗口一角留一个「弹」按钮（<see cref="DanmakuOverlay"/> 负责外壳，
/// 点按展开 / 长按拖动 / 位置持久化），点开才画弹幕。仍然是只读的一期——不发送、不带登录态、
/// 不解析 @提及 / 引用 / AI 气泡。走的是 <see cref="IOverlaySurfaceProvider"/>
/// （不占主页舞台，和画布插件可以同时开着），联网走宿主的 <see cref="IHttpAccess"/>
/// （跟着设置里的代理走），最小化暂停用宿主的 <see cref="IHostWindowState"/>。
///
/// 整个插件对宿主只暴露两件事：一个 <see cref="ILauncherPlugin"/>（生命周期）和一个
/// 浮层。所有异常都在这里吃掉并记 <see cref="IPluginLog"/>，宿主看到的永远是"没弹幕"，
/// 不是"启动器崩了"。
/// </summary>
public sealed class DanmakuPlugin : ILauncherPlugin, IOverlaySurfaceProvider, IPluginSettingsObserver
{
    private IPluginHost? _host;
    private DanmakuSettings? _settings;
    private DanmakuCanvas? _canvas;
    private DanmakuOverlay? _overlay;
    private DanmakuActions? _actions;
    private DanmakuStream? _stream;
    private IHostWindowState? _window;
    private IPluginLog? _log;
    private EventHandler<bool>? _minimizedHandler;
    private EventHandler? _overlayStateHandler;

    public void Initialize(IPluginHost host) => _host = host;

    /// <summary>
    /// 宿主在 设置 → 插件 →「⋯」里改了一个值之后调这里：重读配置、重算轨道、清屏，
    /// 顺带把按钮位置也按新值落一遍（位置就存在同一份 settings 里）。
    /// 不重连流（地址可能没变，白断一次反而丢弹幕）；<c>streamUrl</c> 改了要到下次重连才生效，
    /// 这也是那句话「配置改了下次重连就读到新值」的实现。
    /// </summary>
    public void OnSettingsChanged()
    {
        try
        {
            _settings?.Reload();
            _overlay?.ApplySettings();
            _canvas?.ApplySettings();
            _log?.Info($"设置已更新：{_settings?.Describe() ?? "（未挂载）"}");
        }
        catch (Exception error)
        {
            _log?.Error("应用新设置失败", error);
        }
    }

    public FrameworkElement? CreateOverlay(IOverlayContext context)
    {
        try
        {
            if (_host is null)
            {
                context.Log.Warn("宿主还没就绪，跳过浮层");
                return null;
            }

            var settings = new DanmakuSettings(context.Settings);
            settings.EnsureDefaultsWritten();
            _settings = settings;
            _log = context.Log;
            context.Log.Info($"弹幕插件启动：{settings.Describe()}");

            _canvas = new DanmakuCanvas(context, settings);

            // 动作层：点赞 / 发送 / 历史 / @补全 全在它里面，allowSend 关着时一个请求都不发。
            _actions = new DanmakuActions(context.Log, _host.Http, context.Settings,
                () => _settings?.StreamUrl ?? DanmakuSettings.DefaultStreamUrl);

            // 外壳：收起时只留一个「弹」按钮，点按展开、长按拖动，按钮就是出弹锚点。
            _overlay = new DanmakuOverlay(context, _canvas, _actions);
            _overlayStateHandler = (_, _) => ApplyPause();
            _overlay.StateChanged += _overlayStateHandler;

            // 流只依赖"当前 URL 是什么"，配置改了下次重连就读到新值。
            _stream = new DanmakuStream(context.Log, _host.Http,
                () => _settings?.StreamUrl ?? DanmakuSettings.DefaultStreamUrl);
            _stream.Received += OnMessage;

            // 最小化：停解析、停绘制，连接留着（对应网页那边的 document.hidden）。
            _window = context.Window;
            _minimizedHandler = (_, _) => ApplyPause();
            _window.MinimizedChanged += _minimizedHandler;
            ApplyPause();

            _stream.Start();
            return _overlay.Root;
        }
        catch (Exception error)
        {
            // 浮层是"额外一层画面"，建不起来只是没有弹幕。
            context.Log.Error("弹幕浮层初始化失败", error);
            Shutdown();
            return null;
        }
    }

    private void OnMessage(DanmakuMessage message) => _canvas?.Submit(message);

    /// <summary>
    /// 唯一的暂停开关：窗口最小化、或者按钮收起，都算「不画」。两个来源各自触发，
    /// 但只在这里合成一次 —— 两处各自调 <c>SetPaused</c> 会互相覆盖
    /// （恢复窗口时把收起的画布又叫醒，弹幕就会在按钮后面偷偷飞）。
    /// 流本身不跟着停：收起期间照旧读，展开的瞬间从下一条接着画。
    /// </summary>
    private void ApplyPause()
    {
        bool minimized = _window?.IsMinimized ?? false;
        bool expanded = _overlay?.Expanded ?? false;
        _canvas?.SetPaused(minimized || !expanded);
        _stream?.SetPaused(minimized);
    }

    /// <summary>
    /// 幂等收尾：断流、停定时器、摘事件。宿主停用插件和卸载浮层都会各调一次，
    /// 所以这里不能假设自己只被调一次。
    /// </summary>
    public void Shutdown()
    {
        var stream = _stream;
        var canvas = _canvas;
        var overlay = _overlay;
        var actions = _actions;
        var window = _window;
        var handler = _minimizedHandler;
        var overlayHandler = _overlayStateHandler;

        _stream = null;
        _canvas = null;
        _overlay = null;
        _actions = null;
        _window = null;
        _minimizedHandler = null;
        _overlayStateHandler = null;

        if (window is not null && handler is not null)
        {
            try
            {
                window.MinimizedChanged -= handler;
            }
            catch (Exception error)
            {
                // 宿主窗口已经关掉了：事件源没了，不订阅也就不存在泄漏。
                _ = error;
            }
        }

        if (overlay is not null && overlayHandler is not null)
        {
            try
            {
                overlay.StateChanged -= overlayHandler;
            }
            catch (Exception error) when (error is InvalidOperationException)
            {
                _ = error;
            }
        }

        try
        {
            stream?.Dispose();
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
            // Already gone.
        }

        try
        {
            // 先拆外壳（它把命中测试交还宿主、摘掉画布的变换），再关画布。
            overlay?.Dispose();
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
            // Already gone.
        }

        try
        {
            actions?.Dispose();
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
            // Already gone.
        }

        try
        {
            canvas?.Dispose();
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
            // Already gone.
        }
    }
}
