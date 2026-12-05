using System.Globalization;
using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherV.Danmaku;

/// <summary>
/// 浮层外壳：一个「弹」按钮（展开后变成一小条控制条）+ 弹幕画布，按钮就是弹幕的锚点。
///
/// 为什么要有这一层而不是直接返回画布：浮层默认要**收起**，只留一个小按钮；点按展开、
/// 长按拖动、位置记在 settings 里。这些是「外壳」的活，跟画一条弹幕怎么飘无关，
/// 所以画布那边一行都不用改 —— 这里只通过它已有的 <see cref="DanmakuCanvas.Root"/>
/// 跟它打交道，靠 <see cref="TranslateTransform"/> + <see cref="UIElement.Clip"/>
/// 把「出弹原点」挪到按钮旁边。
///
/// 手势全部挂在根节点上（气泡事件照常冒泡上来），不去抢 Button 自己的指针捕获 ——
/// 抢了之后鼠标一移出按钮就收到 PointerCaptureLost，长按状态会被半路清掉。
/// </summary>
internal sealed class DanmakuOverlay : IDisposable
{
    /// <summary>长按判定：按住超过这个时间进入拖动，短于它就是「点按」。</summary>
    private const double LongPressMilliseconds = 500;

    /// <summary>按下后移动超过这个距离就不再算长按候选（是手滑，不是拖）。</summary>
    private const double DragSlop = 8;

    /// <summary>控制条与弹幕带之间的空隙。</summary>
    private const double BandGap = 8;

    /// <summary>弹幕带至少留这么高，否则轨道少到没法看（按钮贴边时向下/向上取）。</summary>
    private const double MinimumBand = 90;

    /// <summary>画布顶部内边距（<c>DanmakuCanvas.TopPadding</c>），平移时扣掉它，让第一条轨道贴带子顶边。</summary>
    private const double BoardTopPadding = 10;

    /// <summary>基准高度：字号与点按区按「浮层高度 / 这个值」缩放。</summary>
    private const double ReferenceHeight = 420;

    /// <summary>出弹点最多左移到画布宽度的这个比例；再往左弹幕就没有行进空间了。</summary>
    private const double MinimumSpawnFraction = 0.45;

    private const double MinimumHitArea = 32;

    private const string KeyX = "overlayX";
    private const string KeyY = "overlayY";

    private readonly IOverlayContext _context;
    private readonly IPluginSettings _store;
    private readonly DanmakuCanvas _board;
    private readonly DanmakuActions _actions;

    private readonly Canvas _root = new();

    /// <summary>裁剪窗口：不带背景，因此除了控制条之外整块浮层都不吃鼠标。</summary>
    private readonly Canvas _boardWindow = new() { IsHitTestVisible = false };

    /// <summary>控制条整块（拖动它就是在拖锚点）。</summary>
    private readonly Border _dock = new();

    private readonly StackPanel _dockRow = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly Button _toggleButton = new();
    private readonly Button _historyButton = new();
    private readonly Button _sendButton = new();
    private readonly Button _likeButton = new();
    private readonly TranslateTransform _boardShift = new();

    /// <summary>
    /// 展开时盖在弹幕区上的透明命中层。
    /// 画布本身是 IsHitTestVisible=false（不挡主页的前提），所以"点在哪条弹幕上"
    /// 这件事只能靠这一层收点击，再问画布要命中结果。
    /// </summary>
    private readonly Border _tapLayer = new()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        IsHitTestVisible = false,
    };

    private readonly CancellationTokenSource _lifetime = new();

    private DispatcherQueueTimer? _longPress;
    private DispatcherQueueTimer? _mentionDebounce;
    private readonly DispatcherQueue? _dispatcher;

    private double _width;
    private double _height;
    private double _dockWidth = 120;
    private double _dockHeight = 34;

    /// <summary>位置按「剩余空间的比例」存（0–1），窗口尺寸变了也不跑出去。</summary>
    private double _fractionX = 1;
    private double _fractionY = 1;

    private bool _expanded;
    private bool _pressed;
    private bool _dragging;
    /// <summary>
    /// 指针按下到抬起之间屏蔽按钮自己的 Click。
    ///
    /// Button 的 Click 是类处理器，在同一次 PointerReleased 里**先于**根节点上的冒泡处理器触发，
    /// 所以「等我在处理器里再置标记」已经晚了一步 —— 按住拖动结束时照样会切一次展开。
    /// 这里改成按下就屏蔽、自己处理完再放开：键盘 Enter 没有按下阶段，不受影响。
    /// </summary>
    private bool _pointerOwnsClick;
    private uint _pointerId;
    private bool _captured;
    private Point _pressPoint;
    private double _dragOffsetX;
    private double _dragOffsetY;
    private bool _disposed;

    private Flyout? _historyFlyout;
    private Flyout? _sendFlyout;
    private readonly List<int> _mentionUids = [];

    internal DanmakuOverlay(IOverlayContext context, DanmakuCanvas board, DanmakuActions actions)
    {
        _context = context;
        _store = context.Settings;
        _board = board;
        _actions = actions;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        _width = Math.Max(0, context.Width);
        _height = Math.Max(0, context.Height);

        _root.Width = _width;
        _root.Height = _height;
        // 根节点故意不设 Background：Canvas 没有背景就不参与命中测试，空白处的点击会
        // 落回下面的主界面。浮层容器是整窗大小的，这一条是「不挡主页」的关键。
        _root.Children.Add(_boardWindow);
        _root.Children.Add(_tapLayer);
        _boardWindow.Children.Add(_board.Root);
        _board.Root.RenderTransform = _boardShift;

        BuildDock();
        _root.Children.Add(_dock);

        // 位置：读 settings（比例）→ 落到像素 → 夹回可视区。
        _fractionX = Clamp01(_store.GetNumber(KeyX, 1));
        _fractionY = Clamp01(_store.GetNumber(KeyY, 1));

        context.GeometryChanged += (_, args) => OnGeometryChanged(args.Width, args.Height);
        LayoutEverything();

        SetExpanded(false);
        // 按钮要能点，就得让宿主把整块容器的命中测试打开；打开之后仍然只有控制条吃得到
        // 鼠标（画布层 IsHitTestVisible=false、根节点没有背景）。
        context.SetHitTestVisible(true);
        _context.Log.Info($"弹幕按钮就位：{_width:0}×{_height:0}，位置 {_fractionX:0.##}/{_fractionY:0.##}（0–1 表示左上到右下的比例）");
    }

    internal FrameworkElement Root => _root;

    /// <summary>展开 / 收起状态变了。插件据此决定要不要暂停画布（最小化与收起是同一个开关）。</summary>
    internal event EventHandler? StateChanged;

    /// <summary>当前是展开（看弹幕）还是收起（只剩按钮）。</summary>
    internal bool Expanded => _expanded;

    /// <summary>
    /// 展开 / 收起。收起时只把画布层藏起来，暂停由插件统一算（它还要叠加「最小化」这一条），
    /// 所以这里只管可见性与按钮样式 —— 两份 <c>SetPaused</c> 会互相打架。
    /// </summary>
    internal void SetExpanded(bool expanded)
    {
        if (_disposed)
            return;

        _expanded = expanded;
        _toggleButton.Content = expanded
            ? Text("pluginsDanmakuCollapse", "收起")
            : Text("pluginsDanmakuBubble", "弹");
        // UIA 的 Name 跟着状态走，否则展开后读屏/自动化还念「弹」。
        AutomationProperties.SetName(_toggleButton, (string)_toggleButton.Content);
        _historyButton.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _sendButton.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _likeButton.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;

        _boardWindow.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        // 只有展开时才收点击（用于点气泡点赞）；收起后必须放行，否则会把主页的点击吃掉。
        _tapLayer.IsHitTestVisible = expanded;
        RefreshSendAvailability();
        LayoutEverything();
        _context.Log.Info(expanded ? "弹幕展开" : "弹幕收起（按钮保留，流不断）");

        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error)
        {
            // 订阅方（插件）自己抛错不该影响按钮状态。
            _context.Log.Error("展开状态通知失败", error);
        }
    }

    internal void Toggle() => SetExpanded(!_expanded);

    /// <summary>设置变了（菜单里改了位置、开了 allowSend）：重读并重排。</summary>
    internal void ApplySettings()
    {
        if (_disposed)
            return;
        double x = Clamp01(_store.GetNumber(KeyX, _fractionX));
        double y = Clamp01(_store.GetNumber(KeyY, _fractionY));
        bool moved = Math.Abs(x - _fractionX) > 0.0005 || Math.Abs(y - _fractionY) > 0.0005;
        _fractionX = x;
        _fractionY = y;
        if (moved)
            _context.Log.Info($"按钮位置按设置更新：{_fractionX:0.##}/{_fractionY:0.##}");
        RefreshSendAvailability();
        LayoutEverything();
    }

    // —— 构建 ——

    private void BuildDock()
    {
        StyleDockButton(_toggleButton, Text("pluginsDanmakuBubble", "弹"));
        AutomationProperties.SetAutomationId(_toggleButton, "DanmakuBubbleButton");
        AutomationProperties.SetName(_toggleButton, Text("pluginsDanmakuBubble", "弹"));
        AutomationProperties.SetHelpText(_toggleButton,
            Text("pluginsDanmakuBubbleHint", "点按展开或收起弹幕，长按拖动位置"));
        _toggleButton.Click += (_, _) =>
        {
            // 指针手势由根节点全权处理（它先看到按下、也负责长按）；这里只接键盘 Enter/Space。
            if (_pointerOwnsClick)
                return;
            Toggle();
        };

        StyleDockButton(_historyButton, Text("pluginsDanmakuHistory", "历史"));
        AutomationProperties.SetAutomationId(_historyButton, "DanmakuHistoryButton");
        _historyButton.Click += (_, _) => ShowHistory();
        _historyButton.Visibility = Visibility.Collapsed;

        StyleDockButton(_sendButton, Text("pluginsDanmakuSend", "发送"));
        AutomationProperties.SetAutomationId(_sendButton, "DanmakuSendButton");
        _sendButton.Click += (_, _) => ShowSend();
        _sendButton.Visibility = Visibility.Collapsed;

        StyleDockButton(_likeButton, Text("pluginsDanmakuLike", "点赞"));
        AutomationProperties.SetAutomationId(_likeButton, "DanmakuLikeButton");
        // 点赞要「点哪条」，而气泡现在是 IsHitTestVisible=false 的画布层：命中信息得由
        // 画布给（见交付报告里的接口建议）。在那之前这里是灰的，点了不会有反应。
        _likeButton.IsEnabled = false;
        AutomationProperties.SetHelpText(_likeButton,
            Text("pluginsDanmakuLikeHint", "在弹幕气泡上点一下即可点赞（等视觉层接上气泡命中）"));
        _likeButton.Visibility = Visibility.Collapsed;

        _dockRow.Children.Add(_toggleButton);
        _dockRow.Children.Add(_historyButton);
        _dockRow.Children.Add(_sendButton);
        _dockRow.Children.Add(_likeButton);

        _dock.Child = _dockRow;
        _dock.Padding = new Thickness(3);
        _dock.BorderThickness = new Thickness(1);
        _dock.Background = _context.Brush("SurfaceBrush");
        _dock.BorderBrush = _context.Brush("LineBrush");
        AutomationProperties.SetAutomationId(_dock, "DanmakuDock");

        // 手势全在根节点收：Button 自己想怎么捕获都行，冒泡上来的事件照样能看见。
        _tapLayer.Tapped += OnTapLayerTapped;
        _root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        _root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        _root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
        _root.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnPointerCanceled), true);

        if (_dispatcher is not null)
        {
            _longPress = _dispatcher.CreateTimer();
            _longPress.Interval = TimeSpan.FromMilliseconds(LongPressMilliseconds);
            _longPress.IsRepeating = false;
            _longPress.Tick += OnLongPressElapsed;

            _mentionDebounce = _dispatcher.CreateTimer();
            _mentionDebounce.Interval = TimeSpan.FromMilliseconds(300);
            _mentionDebounce.IsRepeating = false;
        }
    }

    private void StyleDockButton(Button button, string label)
    {
        button.Content = label;
        button.Padding = new Thickness(8, 3, 8, 3);
        button.MinHeight = 28;
        button.BorderThickness = new Thickness(0);
        button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        button.Foreground = _context.Brush("TextBrush");
        button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        button.UseSystemFocusVisuals = true;
    }

    private void RefreshSendAvailability()
    {
        bool allowed = _actions.SendEnabled;
        _sendButton.IsEnabled = allowed;
        AutomationProperties.SetHelpText(_sendButton, allowed
            ? Text("pluginsDanmakuSend", "发送")
            : Text("pluginsDanmakuSendOff", "发送已关闭：在 设置 → 插件 → ⋯ → 允许发送 里打开"));
    }

    // —— 几何 ——

    private void OnGeometryChanged(double width, double height)
    {
        if (_disposed || width <= 0 || height <= 0)
            return;
        if (Math.Abs(width - _width) < 0.5 && Math.Abs(height - _height) < 0.5)
            return;
        _width = width;
        _height = height;
        LayoutEverything();
    }

    /// <summary>尺寸 / 字号 / 位置 / 锚点一次算完，任何变化都从这里过。</summary>
    private void LayoutEverything()
    {
        _root.Width = _width;
        _root.Height = _height;
        _boardWindow.Width = _width;
        _boardWindow.Height = _height;
        _tapLayer.Width = _width;
        _tapLayer.Height = _height;

        double scale = ScaleFactor();
        double fontSize = Math.Round(13 * scale, 1);
        foreach (var button in new[] { _toggleButton, _historyButton, _sendButton, _likeButton })
        {
            button.FontSize = fontSize;
            button.Padding = new Thickness(Math.Round(8 * scale, 1), Math.Round(3 * scale, 1),
                Math.Round(8 * scale, 1), Math.Round(3 * scale, 1));
            button.MinHeight = Math.Max(MinimumHitArea, Math.Round(30 * scale, 1));
        }

        // 量一遍才知道控制条多大；拖动 / 夹边都要这个尺寸。
        _dock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _dockWidth = Math.Max(MinimumHitArea, _dock.DesiredSize.Width);
        _dockHeight = Math.Max(MinimumHitArea, _dock.DesiredSize.Height);
        _dock.CornerRadius = CornerRadiusFor(_dockHeight);

        PlaceDock();
        ApplyAnchor();
        LogAnchor();
    }

    private double ScaleFactor() => Math.Clamp(_height / ReferenceHeight, 0.9, 1.4);

    /// <summary>
    /// 圆角跟窗口风格走：外壳在 Win10 档把 <c>ControlCornerRadius</c> 写成 0，这里就必须直角。
    /// 判据和宿主 LauncherCornerStyle / 画布里的 ChipCornerRadius 一致（插件拿不到那个 internal 类型）。
    /// </summary>
    private static CornerRadius CornerRadiusFor(double height)
    {
        if (Application.Current.Resources.TryGetValue("ControlCornerRadius", out object? value) &&
            value is CornerRadius radius && radius.TopLeft <= 0)
            return new CornerRadius(0);
        return new CornerRadius(Math.Round(height / 2, 1));
    }

    /// <summary>比例 → 像素，并夹在可视区内（窗口缩小后按钮会自己回到边上）。</summary>
    private void PlaceDock()
    {
        double freeX = Math.Max(0, _width - _dockWidth);
        double freeY = Math.Max(0, _height - _dockHeight);
        double x = Math.Clamp(_fractionX * freeX, 0, freeX);
        double y = Math.Clamp(_fractionY * freeY, 0, freeY);
        Canvas.SetLeft(_dock, x);
        Canvas.SetTop(_dock, y);
    }

    /// <summary>
    /// 把画布平移到控制条旁边，并裁出控制条那一侧的空带。
    ///
    /// 出弹点：画布自己的出弹列在 x = 画布宽度，平移 <c>tx</c> 之后落在
    /// <c>宽度 + tx</c>。取 tx = 控制条中心 − 宽度，弹幕就「从按钮里出来」；
    /// 控制条拖到左边时最多把出弹点留在 45% 处，否则弹幕一出生就飞出屏幕。
    /// 竖直方向完全跟着控制条：它在下半屏 → 弹幕带在上方，反之在下方。
    /// </summary>
    private void ApplyAnchor()
    {
        double left = Canvas.GetLeft(_dock);
        double top = Canvas.GetTop(_dock);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;

        double centerX = left + _dockWidth / 2;
        double spawnX = Math.Max(centerX, _width * MinimumSpawnFraction);
        double shiftX = spawnX - _width;

        bool above = top + _dockHeight / 2 > _height / 2;
        double bandTop = above ? 0 : top + _dockHeight + BandGap;
        double bandHeight = above ? top - BandGap : _height - bandTop;
        if (bandHeight < MinimumBand)
        {
            // 贴边到放不下一条带子：退回整块区域，宁可弹幕压过控制条一次，也不要一条轨道都没有。
            bandTop = 0;
            bandHeight = _height;
        }

        _boardShift.X = shiftX;
        _boardShift.Y = bandTop - BoardTopPadding;
        _boardWindow.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, bandTop, Math.Max(0, _width), Math.Max(0, bandHeight)),
        };

        // 控制条永远压在弹幕上面，拖到哪都不会被飞过去的气泡盖住。
        Canvas.SetZIndex(_dock, 10);
        Canvas.SetZIndex(_boardWindow, 0);
    }

    /// <summary>
    /// 只在布局完成 / 拖动结束时说一句锚点在哪。拖动过程中每帧都打会淹掉日志，
    /// 而这几行正好是「按钮 = 锚点」这条设计的证据。
    /// </summary>
    private void LogAnchor()
    {
        double left = Canvas.GetLeft(_dock);
        double top = Canvas.GetTop(_dock);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;

        double spawnX = Math.Max(left + _dockWidth / 2, _width * MinimumSpawnFraction);
        bool above = top + _dockHeight / 2 > _height / 2;
        double bandTop = above ? 0 : top + _dockHeight + BandGap;

        _context.Log.Info(string.Format(CultureInfo.InvariantCulture,
            "锚点：按钮 ({0:0},{1:0} {2:0}×{3:0}) · 出弹 x={4:0} · 弹幕带从 y={5:0} 起（画布 {6:0}×{7:0}）",
            left, top, _dockWidth, _dockHeight, spawnX, bandTop, _width, _height));
    }

    // —— 手势：点按 = 展开/收起，长按 = 拖动 ——

    private void OnPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_disposed)
            return;
        var point = args.GetCurrentPoint(_root);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        double left = Canvas.GetLeft(_dock);
        double top = Canvas.GetTop(_dock);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;

        // 只接控制条上的按下；画面别处的点击继续往下传（根节点没有背景，本来也不吃）。
        var position = point.Position;
        if (position.X < left || position.X > left + _dockWidth ||
            position.Y < top || position.Y > top + _dockHeight)
            return;

        _pressed = true;
        _dragging = false;
        _pointerOwnsClick = true;
        _pointerId = args.Pointer.PointerId;
        // 按下就由控制条抓指针。不抓的话指针一离开控制条，XAML 就不再给根节点派发
        // PointerMoved（空 Canvas 没有背景，本来就不参与命中测试），拖动只能走前几像素。
        _captured = false;
        if (!_captured)
        {
            try
            {
                _dock.CapturePointer(args.Pointer);
                _captured = true;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                _ = error;
            }
        }
        _pressPoint = position;
        _dragOffsetX = position.X - left;
        _dragOffsetY = position.Y - top;
        _longPress?.Start();
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_disposed || !_pressed || args.Pointer.PointerId != _pointerId)
            return;

        var position = args.GetCurrentPoint(_root).Position;

        if (!_dragging)
        {
            // 还没到长按时长就明显移动了：当成手滑，取消长按候选（不会误触拖动，也不会展开）。
            if (Distance(position, _pressPoint) > DragSlop)
                _longPress?.Stop();
            return;
        }

        if (!_captured)
        {
            // 由控制条抓指针：Button 在鼠标移出自己范围时会释放捕获，长按就会被半路取消。
            try
            {
                _dock.CapturePointer(args.Pointer);
                _captured = true;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                _ = error;
            }
        }
        MoveDock(position);
    }

    private void OnLongPressElapsed(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || !_pressed)
            return;
        _dragging = true;
        // 拖动态给一个看得见的反馈（按下没松开时也能判断「现在松开是放位置，不是展开」）。
        _dock.Opacity = 0.85;
        _context.Log.Info("长按：进入拖动（松开即保存位置，不会切换展开）");
    }

    private void MoveDock(Point position)
    {
        double freeX = Math.Max(0, _width - _dockWidth);
        double freeY = Math.Max(0, _height - _dockHeight);
        double x = Math.Clamp(position.X - _dragOffsetX, 0, freeX);
        double y = Math.Clamp(position.Y - _dragOffsetY, 0, freeY);
        Canvas.SetLeft(_dock, x);
        Canvas.SetTop(_dock, y);
        ApplyAnchor();
    }

    /// <summary>
    /// 展开时点弹幕区：问画布「这一点命中了哪条」，命中了就去点赞。
    /// 画布自己是 IsHitTestVisible=false（那是"不挡主页"的前提），
    /// 所以这里用一层透明 Border 收点击，再把坐标换算到画布坐标系。
    /// </summary>
    private async void OnTapLayerTapped(object sender, TappedRoutedEventArgs args)
    {
        if (_disposed || !_expanded || _actions is null)
            return;

        try
        {
            var inRoot = args.GetPosition(_root);
            // 画布被 _boardShift 平移过，得反算回画布自己的坐标。
            var inBoard = _root.TransformToVisual(_board.Root).TransformPoint(inRoot);
            var hit = _board.HitTest(inBoard);
            if (hit is null)
                return;

            _context.Log.Info($"点赞：命中弹幕 {hit.Id}");
            var result = await _actions.LikeAsync(hit.Id).ConfigureAwait(true);
            _context.Log.Info($"点赞结果：{result.Outcome}" +
                (result.Count > 0 ? $"（{result.Count}）" : string.Empty));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Info($"点赞失败：{error.GetType().Name} {error.Message}");
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_pressed || args.Pointer.PointerId != _pointerId)
        {
            _pointerOwnsClick = false;
            return;
        }

        _longPress?.Stop();
        bool wasDragging = _dragging;
        _pressed = false;
        _dragging = false;
        _captured = false;
        _dock.Opacity = 1;
        try
        {
            _dock.ReleasePointerCapture(args.Pointer);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
        if (wasDragging)
        {
            SavePosition();
            LogAnchor();
        }
        else
        {
            Toggle();
        }
        // 这一次手势到此为止：放开 Click，让键盘能继续用。
        _pointerOwnsClick = false;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs args)
    {
        _context.Log.Info($"指针被取消（dragging={_dragging}）");
        _longPress?.Stop();
        _captured = false;
        if (_dragging)
        {
            // 捕获丢了但手已经拖过：把位置存下来，别让人白拖一趟。
            SavePosition();
            LogAnchor();
        }
        _pressed = false;
        _dragging = false;
        _dock.Opacity = 1;
        _pointerOwnsClick = false;
    }

    /// <summary>拖动结束：把像素位置换算成比例存进 settings（下次启动、换窗口尺寸都对得上）。</summary>
    private void SavePosition()
    {
        double freeX = Math.Max(0, _width - _dockWidth);
        double freeY = Math.Max(0, _height - _dockHeight);
        double x = Canvas.GetLeft(_dock);
        double y = Canvas.GetTop(_dock);
        _fractionX = freeX > 0 ? Clamp01(x / freeX) : 0;
        _fractionY = freeY > 0 ? Clamp01(y / freeY) : 0;

        try
        {
            _store.SetNumber(KeyX, Math.Round(_fractionX, 4));
            _store.SetNumber(KeyY, Math.Round(_fractionY, 4));
            _store.Save();
            _context.Log.Info($"按钮位置已保存：{_fractionX:0.##}/{_fractionY:0.##}（左上到右下的比例）");
        }
        catch (Exception error) when (error is UnauthorizedAccessException or ArgumentException)
        {
            _context.Log.Error("按钮位置保存失败", error);
        }
    }

    // —— 展开菜单：历史 / 发送 / 点赞 ——

    private void ShowHistory()
    {
        try
        {
            if (_historyFlyout is null)
                _historyFlyout = BuildHistoryFlyout();
            _historyFlyout.ShowAt(_historyButton);
            LoadHistoryAsync();
        }
        catch (Exception error)
        {
            _context.Log.Error("打开历史面板失败", error);
        }
    }

    private Flyout BuildHistoryFlyout()
    {
        var list = new StackPanel { Spacing = 4, MinWidth = 260, MaxWidth = 360 };
        var status = new TextBlock { FontSize = 11, Foreground = _context.Brush("MutedBrush"), TextWrapping = TextWrapping.Wrap };
        var flyout = new Flyout { Placement = FlyoutPlacementMode.Top, Content = new StackPanel { Spacing = 6, Children = { list, status } } };

        _historyList = list;
        _historyStatus = status;
        status.Text = Text("pluginsDanmakuLoading", "读取中…");
        return flyout;
    }

    private StackPanel? _historyList;
    private TextBlock? _historyStatus;

    private async void LoadHistoryAsync()
    {
        var result = await _actions.GetHistoryAsync(12, _lifetime.Token).ConfigureAwait(true);
        if (_disposed || _historyList is null || _historyStatus is null)
            return;

        _historyList.Children.Clear();
        if (!result.Ok)
        {
            _historyStatus.Text = result.Detail;
            return;
        }
        _historyStatus.Text = result.Messages.Count == 0
            ? Text("pluginsDanmakuHistoryEmpty", "最近没有弹幕")
            : Text("pluginsDanmakuHistoryHint", "最近 50 条里取 12 条");
        foreach (var message in result.Messages.Take(12))
        {
            _historyList.Children.Add(new TextBlock
            {
                Text = message.Nickname.Length > 0 ? $"{message.Nickname}：{message.Text}" : message.Text,
                FontSize = 12,
                Foreground = _context.Brush("TextBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
    }

    private void ShowSend()
    {
        if (!_actions.SendEnabled)
        {
            _context.Log.Warn("发送未开启（allowSend=false），入口保持禁用");
            return;
        }
        try
        {
            if (_sendFlyout is null)
                _sendFlyout = BuildSendFlyout();
            _sendFlyout.ShowAt(_sendButton);
            _sendBox?.Focus(FocusState.Programmatic);
        }
        catch (Exception error)
        {
            _context.Log.Error("打开发送面板失败", error);
        }
    }

    private TextBox? _sendBox;
    private StackPanel? _mentionList;
    private TextBlock? _sendStatus;

    private Flyout BuildSendFlyout()
    {
        _sendBox = new TextBox
        {
            PlaceholderText = Text("pluginsDanmakuSendPlaceholder", "发一条弹幕（1–60 字）"),
            MinWidth = 260,
            AcceptsReturn = false,
        };
        AutomationProperties.SetAutomationId(_sendBox, "DanmakuSendInput");
        _sendBox.TextChanged += (_, _) => ScheduleMentionSearch();

        _mentionList = new StackPanel { Spacing = 2 };
        _sendStatus = new TextBlock
        {
            FontSize = 11,
            Foreground = _context.Brush("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        };

        var submit = new Button { Content = Text("pluginsDanmakuSend", "发送"), MinHeight = 30 };
        submit.Click += async (_, _) => await SendCurrentAsync().ConfigureAwait(true);

        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(_sendBox);
        body.Children.Add(_mentionList);
        body.Children.Add(submit);
        body.Children.Add(_sendStatus);
        return new Flyout { Placement = FlyoutPlacementMode.Top, Content = body };
    }

    private void ScheduleMentionSearch()
    {
        string text = _sendBox?.Text ?? string.Empty;
        int at = text.LastIndexOf('@');
        if (at < 0 || _dispatcher is null)
        {
            _mentionList?.Children.Clear();
            _mentionUids.Clear();
            return;
        }
        string query = text[(at + 1)..];
        if (query.Contains(' ') || query.Length > 24)
            return;

        _mentionDebounce ??= _dispatcher.CreateTimer();
        _mentionDebounce.Stop();
        _mentionDebounce.Interval = TimeSpan.FromMilliseconds(300);
        _mentionDebounce.IsRepeating = false;
        _mentionDebounce.Tick -= OnMentionDebounceElapsed;
        _mentionDebounce.Tick += OnMentionDebounceElapsed;
        _mentionDebounce.Start();
    }

    private async void OnMentionDebounceElapsed(DispatcherQueueTimer sender, object args)
    {
        string text = _sendBox?.Text ?? string.Empty;
        int at = text.LastIndexOf('@');
        if (at < 0 || _mentionList is null)
            return;
        string query = text[(at + 1)..].Trim();

        var result = await _actions.SearchMentionsAsync(query, _lifetime.Token).ConfigureAwait(true);
        if (_disposed || _mentionList is null || result.Outcome != DanmakuMentionsOutcome.Ok)
            return;

        _mentionList.Children.Clear();
        _mentionUids.Clear();
        foreach (var entry in result.Entries.Take(5))
        {
            var item = new Button
            {
                Content = entry.IsBot ? $"@哦鲸鲸" : $"@{entry.Nickname}",
                MinHeight = 26,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = entry.Available,
            };
            var captured = entry;
            item.Click += (_, _) => InsertMention(captured);
            _mentionList.Children.Add(item);
            _mentionUids.Add(entry.Uid);
        }
    }

    private void InsertMention(DanmakuMention mention)
    {
        if (_sendBox is null)
            return;
        string text = _sendBox.Text;
        int at = text.LastIndexOf('@');
        if (at < 0)
            return;
        _sendBox.Text = text[..at] + "@" + mention.Nickname + " ";
        _sendBox.SelectionStart = _sendBox.Text.Length;
        _pendingMentions.Add(mention.Uid);
        _mentionList?.Children.Clear();
    }

    private readonly List<int> _pendingMentions = [];

    private async Task SendCurrentAsync()
    {
        if (_sendBox is null || _sendStatus is null || !_actions.SendEnabled)
            return;

        string text = _sendBox.Text.Trim();
        if (text.Length == 0)
        {
            _sendStatus.Text = Text("pluginsDanmakuSendEmpty", "先写点什么");
            return;
        }

        _sendStatus.Text = Text("pluginsDanmakuSending", "发送中…");
        var result = await _actions.SendAsync(text, _pendingMentions.Count > 0 ? _pendingMentions.ToArray() : null,
            null, _lifetime.Token).ConfigureAwait(true);
        if (_disposed || _sendStatus is null)
            return;

        switch (result.Outcome)
        {
            case DanmakuSendOutcome.Sent:
                _sendBox.Text = string.Empty;
                _pendingMentions.Clear();
                _sendStatus.Text = string.IsNullOrWhiteSpace(result.BotReplyStatus)
                    ? Text("pluginsDanmakuSent", "发出去了")
                    : Text("pluginsDanmakuSentBot", "发出去了，哦鲸鲸正在准备回答");
                _context.Log.Info($"弹幕已发送：{result.Detail}");
                break;
            case DanmakuSendOutcome.PendingReview:
                _sendStatus.Text = Text("pluginsDanmakuSentReview", "含链接，等待站点复核（最长 2 分钟）");
                _context.Log.Info($"弹幕进入链接复核：token={result.ReviewToken}");
                break;
            default:
                _sendStatus.Text = result.Detail;
                _context.Log.Warn($"弹幕发送未成功：{result.Outcome} — {result.Detail}");
                break;
        }
    }

    private static double Distance(Point a, Point b) =>
        Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));

    private static double Clamp01(double value) =>
        double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);

    /// <summary>
    /// 宿主文案；拿不到（词表里没有这个键）就用中文兜底，别让按钮上出现一个键名。
    /// </summary>
    private string Text(string key, string fallback)
    {
        string value = _context.Text(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            _lifetime.Cancel();
        }
        catch (Exception error) when (error is ObjectDisposedException)
        {
            _ = error;
        }

        foreach (var timer in new[] { _longPress, _mentionDebounce })
        {
            if (timer is null)
                continue;
            try
            {
                timer.Stop();
                timer.Tick -= OnLongPressElapsed;
                timer.Tick -= OnMentionDebounceElapsed;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                // 调度器已经跟着窗口走了。
            }
        }
        _longPress = null;
        _mentionDebounce = null;

        _historyFlyout?.Hide();
        _sendFlyout?.Hide();

        // 交还命中测试：宿主停用插件后，这块整窗容器不能再吃鼠标。
        _context.SetHitTestVisible(false);
        _board.Root.RenderTransform = null;
        _boardWindow.Children.Clear();
        _root.Children.Clear();
        _lifetime.Dispose();
    }
}
