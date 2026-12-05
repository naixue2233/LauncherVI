using System.Globalization;
using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using XamlCanvas = Microsoft.UI.Xaml.Controls.Canvas;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace LauncherV.Canvas;

/// <summary>
/// The home screen's free canvas. Widgets sit on a snapped grid; an edit mode turns the
/// same canvas into a layout editor (drag, resize, opacity, add, remove).
///
/// The canvas knows nothing about specific widgets: every body comes from a
/// <see cref="CanvasWidgetType"/> registered in <see cref="CanvasWidgetRegistry"/>, so a
/// plugin's widget behaves exactly like a built-in one.
/// </summary>
public sealed partial class LauncherCanvasView : UserControl
{
    private readonly XamlCanvas _surface = new();
    private readonly XamlCanvas _grid = new();
    private readonly StackPanel _addBar = new();
    private readonly Border _addBarHost = new();
    private readonly StackPanel _editBar = new();
    private readonly Border _editBarHost = new();
    private readonly TextBlock _hint = new();

    // Fixed inspector: opacity, size and remove for whatever widget is selected. A panel
    // is steadier than a per-widget popup and never covers the card being edited.
    private readonly Border _inspector = new();
    private readonly StackPanel _inspectorBody = new();
    private readonly TextBlock _inspectTitle = new();
    private readonly Slider _inspectOpacity = new();
    private readonly TextBlock _inspectSize = new();
    private readonly Button _inspectShrink = new();
    private readonly Button _inspectGrow = new();
    private readonly Button _inspectRemove = new();
    private readonly Dictionary<CanvasWidget, LauncherCanvasWidget> _frames = new();

    private readonly List<CanvasWidget> _widgets = [];
    private readonly Dictionary<string, (FrameworkElement Element, TranslateTransform Offset)> _externals = [];
    private readonly List<CanvasExternal> _externalState = [];
    private CanvasWidgetRegistry _registry = new();
    private Func<string, string>? _text;
    private LauncherCanvasWidget? _selected;
    private bool _editing;

    // Brushes handed over by MainWindow once the window has a XamlRoot; RootPalette()
    // cannot resolve them during construction.
    private Brush? _paletteLine;
    private Brush? _paletteText;
    private Brush? _paletteMuted;
    private Brush? _paletteAccent;
    private Brush? _paletteSoft;

    private const string RemoveGlyph = "\uE74D";

    /// <summary>Public because the surface factory constructs it.</summary>
    public LauncherCanvasView()
    {
        // Fill whatever space the host gives us instead of assuming a fixed 1280x720.
        // A hard 720 height overflows a window whose content area is shorter (title bar
        // takes 48), which pushed the add bar below the visible area entirely.
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        // No background: the canvas must not swallow clicks meant for the launch button,
        // the greeting or anything else sitting behind it. Only widgets take input.
        // Editing flips this on (see SetHitTestSurface) so drags over empty space work.
        Background = null;
        BuildSurface();
        var loaded = CanvasLayout.Load();
        _widgets.AddRange(loaded.Widgets);
        _externalState.AddRange(loaded.Externals);
        Loaded += (_, _) =>
        {
            UpdateSurfaceSize();
            SyncFrames();
        };
        SizeChanged += (_, _) => UpdateSurfaceSize();
    }

    /// <summary>Match the inner canvas to the space actually available.</summary>
    private void UpdateSurfaceSize()
    {
        double width = ActualWidth > 0 ? ActualWidth : CanvasLayout.StageWidth;
        double height = ActualHeight > 0 ? ActualHeight : CanvasLayout.StageHeight;
        if (Math.Abs(_surface.Width - width) < 0.5 && Math.Abs(_surface.Height - height) < 0.5)
            return;

        _surface.Width = width;
        _surface.Height = height;
        PaintGrid();
    }

    /// <summary>
    /// Wire the canvas to the host. Called by the plugin right after construction, before
    /// the element is placed in the visual tree.
    /// </summary>
    internal void Initialize(
        Func<string, string> text,
        Func<ILauncherInfo> info,
        string language,
        Func<string, Brush> brush,
        Func<IReadOnlyList<HostWidgetContribution>> widgets,
        Func<IReadOnlyList<HostMovableElement>> movables,
        Action<bool> shellInteractive,
        double stageWidth,
        double stageHeight)
    {
        _text = text;
        _language = language;
        _paletteResolver = brush;
        _extraWidgets = widgets;
        _movables = movables;
        _stageWidth = stageWidth > 0 ? stageWidth : CanvasLayout.StageWidth;
        _stageHeight = stageHeight > 0 ? stageHeight : CanvasLayout.StageHeight;

        _shellInteractive = shellInteractive;
        _builtIn = new BuiltInWidgets(this, text, info);
        ApplyLocalization(text);
        ApplyPalette(
            brush(ThemeBrushKeys.Line),
            brush(ThemeBrushKeys.Text),
            brush(ThemeBrushKeys.Muted),
            brush(ThemeBrushKeys.Greeting),
            brush(ThemeBrushKeys.Soft));
        RebuildRegistry();
        SyncFrames();

        // The canvas owns its own editing state: the host no longer wires these up, so
        // without this a long-press would raise the event into nothing and the editor
        // would never open.
        LongPressed += (_, _) => SetEditing(true);
        EditDoneRequested += (_, _) => SetEditing(false);
        ResetRequested += (_, _) => ResetLayout();
    }

    private BuiltInWidgets? _builtIn;
    private Action<bool>? _shellInteractive;
    private string _language = "zh-CN";
    private Func<string, Brush>? _paletteResolver;
    private Func<IReadOnlyList<HostWidgetContribution>>? _extraWidgets;
    private Func<IReadOnlyList<HostMovableElement>>? _movables;
    private double _stageWidth = CanvasLayout.StageWidth;
    private double _stageHeight = CanvasLayout.StageHeight;

    /// <summary>Built-in widgets plus everything other plugins contribute.</summary>
    private void RebuildRegistry()
    {
        _registry.Clear();
        _builtIn?.Register(_registry);

        foreach (var contribution in _extraWidgets?.Invoke() ?? [])
        {
            var captured = contribution;
            _registry.Register(new CanvasWidgetType
            {
                PluginId = captured.PluginId,
                WidgetId = captured.WidgetId,
                Title = captured.Title,
                Glyph = captured.Glyph,
                PreferredWidth = captured.PreferredWidth > 0 ? captured.PreferredWidth : 260,
                PreferredHeight = captured.PreferredHeight > 0 ? captured.PreferredHeight : 96,
                Build = _ => BuildContributingWidget(captured),
            });
        }

        // The add bar lists registry entries, so it has to be rebuilt *after* the
        // catalogue is filled — otherwise it stays empty and the player sees no buttons.
        RebuildAddBar();
    }

    /// <summary>Render a widget another plugin contributed, through the contract renderer.</summary>
    private UIElement? BuildContributingWidget(HostWidgetContribution contribution)
    {
        UiNode? node;
        if (contribution.Render is not null)
        {
            try
            {
                node = contribution.Render(new ContributingWidgetContext(_language, _text!, contribution.PluginId));
            }
            catch (Exception)
            {
                node = null;
            }
        }
        else
        {
            node = contribution.Body;
        }

        if (node is null)
            return null;

        var renderer = new UiNodeRenderer(ContractTone, _ => { });
        return renderer.Render(node);
    }

    private Brush ContractTone(string tone) => tone switch
    {
        "muted" => _paletteResolver?.Invoke(ThemeBrushKeys.Muted) ?? (Brush)RootPalette("MutedBrush"),
        "accent" => _paletteResolver?.Invoke(ThemeBrushKeys.Greeting) ?? (Brush)RootPalette("GreetingAccentBrush"),
        "danger" => _paletteResolver?.Invoke(ThemeBrushKeys.Greeting) ?? (Brush)RootPalette("GreetingAccentBrush"),
        "soft" => _paletteResolver?.Invoke(ThemeBrushKeys.Soft) ?? (Brush)RootPalette("BadgeBrush"),
        "line" => _paletteResolver?.Invoke(ThemeBrushKeys.Line) ?? (Brush)RootPalette("LineBrush"),
        _ => _paletteResolver?.Invoke(ThemeBrushKeys.Text) ?? (Brush)RootPalette("TextBrush"),
    };

    internal bool Editing => _editing;

    /// <summary>Set by the window from the system "reduce motion" preference.</summary>
    internal bool ReduceMotion { get; set; }

    /// <summary>Raised when the canvas' own "done" button is pressed.</summary>
    internal event EventHandler? EditDoneRequested;

    /// <summary>Raised when the canvas' own reset button is pressed.</summary>
    internal event EventHandler? ResetRequested;

    /// <summary>Raised after the pointer is held still on the canvas for <see cref="LongPressMilliseconds"/>.</summary>
    internal event EventHandler? LongPressed;

    /// <summary>Hold this long on the home screen to open the layout editor.</summary>
    internal const int LongPressMilliseconds = 1500;

    private int _longPressToken;
    private bool _longPressArmed;

    /// <summary>Where the widget was pressed, in canvas coordinates; a drag past the radius cancels.</summary>
    private Windows.Foundation.Point _longPressOrigin;

    /// <summary>
    /// Arm the long-press. Uses Task.Delay rather than a DispatcherQueueTimer: the timer
    /// created during construction never fired, while an async wait resumes on the UI
    /// thread reliably.
    /// </summary>
    private async void ScheduleLongPress()
    {
        int token = ++_longPressToken;
        try
        {
            await Task.Delay(LongPressMilliseconds);
        }
        catch (Exception)
        {
            return;
        }
        if (token != _longPressToken || !_longPressArmed || _editing)
            return;
        _longPressArmed = false;
        // The shake served its purpose; the editor takes over from here.
        foreach (var frame in _frames.Values)
            frame.StopShake();
        LongPressed?.Invoke(this, EventArgs.Empty);
    }

    private void BuildSurface()
    {
        _surface.Width = CanvasLayout.StageWidth;
        _surface.Height = CanvasLayout.StageHeight;        // Same reasoning as the control itself: an opaque-to-hit-test inner canvas over
        // the whole stage would block the shell behind it.
        _surface.Background = null;

        _surface.Children.Add(_grid);
        _surface.Children.Add(_hint);

        // Long-press and drag are handled on the control itself: presses on a widget bubble up
        // to here, and presses on empty canvas area land here directly because the control
        // has its own background.
        AddHandler(PointerPressedEvent, new PointerEventHandler(Surface_PointerPressed), true);
        AddHandler(PointerMovedEvent, new PointerEventHandler(Surface_PointerMoved), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(Surface_PointerReleased), true);
        AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => { CancelLongPress(); EndDrag(); }), true);
        AddHandler(PointerCanceledEvent, new PointerEventHandler((_, _) => CancelLongPress()), true);

        _hint.FontSize = 12;
        _hint.IsHitTestVisible = false;
        _hint.Visibility = Visibility.Collapsed;
        XamlCanvas.SetLeft(_hint, 36);
        XamlCanvas.SetTop(_hint, 36);

        _addBarHost.Child = _addBar;
        _addBarHost.Visibility = Visibility.Collapsed;
        _addBarHost.HorizontalAlignment = HorizontalAlignment.Center;
        _addBarHost.VerticalAlignment = VerticalAlignment.Bottom;
        _addBarHost.Margin = new Thickness(0, 0, 0, 16);
        _addBar.Orientation = Orientation.Horizontal;
        _addBar.Spacing = 6;

        var root = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        root.Children.Add(_surface);
        root.Children.Add(_addBarHost);
        root.Children.Add(_editBarHost);
        Content = root;

        // The edit bar lives on the canvas itself: the dock that normally hosts the
        // "edit layout" menu is hidden while editing, so without this there would be no
        // way back out.
        _editBarHost.Child = _editBar;
        _editBarHost.Visibility = Visibility.Collapsed;
        _editBarHost.HorizontalAlignment = HorizontalAlignment.Right;
        _editBarHost.VerticalAlignment = VerticalAlignment.Top;
        _editBarHost.Margin = new Thickness(0, 16, 22, 0);
        _editBar.Orientation = Orientation.Horizontal;
        _editBar.Spacing = 6;

        BuildInspector();
        root.Children.Add(_inspector);
    }

    /// <summary>Hand the canvas the widget catalogue. Must be called before <see cref="ApplyLocalization"/>.</summary>
    internal void AttachRegistry(CanvasWidgetRegistry registry)
    {
        _registry = registry;
        RebuildAddBar();
        SyncFrames();
    }

    internal void ApplyLocalization(Func<string, string> text)
    {
        _text = text;
        RebuildAddBar();
        SyncFrames();
    }

    internal void ApplyPalette(Brush line, Brush text, Brush muted, Brush accent, Brush soft)
    {
        _paletteLine = line;
        _paletteText = text;
        _paletteMuted = muted;
        _paletteAccent = accent;
        _paletteSoft = soft;
        _grid.Children.Clear();
        _hint.Foreground = muted;
        PaintGrid();
        foreach (var frame in _frames.Values)
            frame.ApplyPalette(line, text, muted, accent, soft);
        // Buttons were built before the window had a XamlRoot, so their brushes were the
        // grey fallback; rebuild them now that real palette brushes exist.
        RebuildAddBar();
    }

    /// <summary>Paint the snap grid, visible only while editing.</summary>
    private void PaintGrid()
    {
        _grid.Children.Clear();
        if (!_editing)
        {
            _grid.Visibility = Visibility.Collapsed;
            return;
        }
        _grid.Visibility = Visibility.Visible;

        var stroke = new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue) { Opacity = 0.10 };
        for (double x = 0; x <= CanvasLayout.StageWidth; x += CanvasLayout.GridSize * 4)
            _grid.Children.Add(new Line
            {
                X1 = x, Y1 = 0, X2 = x, Y2 = CanvasLayout.StageHeight,
                Stroke = stroke, StrokeThickness = 1, IsHitTestVisible = false,
            });
        for (double y = 0; y <= CanvasLayout.StageHeight; y += CanvasLayout.GridSize * 4)
            _grid.Children.Add(new Line
            {
                X1 = 0, Y1 = y, X2 = CanvasLayout.StageWidth, Y2 = y,
                Stroke = stroke, StrokeThickness = 1, IsHitTestVisible = false,
            });
    }

    /// <summary>Rebuild frames from the placement list, then refresh their bodies.</summary>
    internal void SyncFrames()
    {
        // Remember the selection by placement id: rebuilding replaces every frame, so a
        // held reference would point at a detached element and the inspector would keep
        // describing a widget that is no longer on screen.
        string? selectedId = _selected?.State.InstanceId;

        foreach (var frame in _frames.Values)
            _surface.Children.Remove(frame);
        _frames.Clear();
        _selected = null;

        foreach (var state in _widgets)
        {
            var frame = new LauncherCanvasWidget();
            frame.Apply(state);
            frame.ReduceMotion = ReduceMotion;
            frame.SetEditing(_editing, false);
            frame.PlayEntrance();
            frame.Resized += (_, widget) => Commit();
            frame.Pressed += Widget_Pressed;
            frame.PressReleased += (_, _) => CancelLongPress();
            frame.DragStarted += (_, widget) => BeginDrag(frame, widget, resize: false);
            frame.ResizeStarted += (_, widget) => BeginDrag(frame, widget, resize: true);
            frame.DragMoved += (_, args) => ApplyDrag(frame, args.CanvasPoint);
            _surface.Children.Add(frame);
            _frames[state] = frame;

            if (selectedId is not null && string.Equals(state.InstanceId, selectedId, StringComparison.OrdinalIgnoreCase))
                _selected = frame;
        }

        if (_selected is not null)
            _selected.SetEditing(_editing, true);

        _hint.Visibility = _editing && _widgets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _hint.Text = _text?.Invoke("canvasEmptyHint") ?? "画布是空的，用下面的按钮添加组件。";
        RefreshBodies();
        RefreshInspector();
        EnsureLiveRefresh();
    }

    /// <summary>Rebuild every widget body from its registered builder.</summary>
    internal void RefreshBodies()
    {
        foreach (var (state, frame) in _frames)
            RefreshFrame(state, frame);
    }

    private void RefreshFrame(CanvasWidget state, LauncherCanvasWidget frame)
    {
            var type = _registry.Find(state.PluginId, state.WidgetId);
            UIElement? body;
            if (type is null)
            {
                body = new TextBlock
                {
                    Text = string.Format(CultureInfo.CurrentCulture,
                        _text?.Invoke("canvasMissingWidget") ?? "组件不可用：{0}", state.Key),
                    FontSize = 11,
                    Foreground = (Brush)RootPalette("MutedBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(11, 8, 11, 8),
                };
            }
            else
            {
                try
                {
                    body = type.Build(state);
                }
                catch (Exception)
                {
                    body = new TextBlock
                    {
                        Text = _text?.Invoke("canvasWidgetFailed") ?? "组件渲染失败",
                        FontSize = 11,
                        Foreground = (Brush)RootPalette("MutedBrush"),
                        Margin = new Thickness(11, 8, 11, 8),
                    };
                }
            }

            frame.SetContent(body);
    }

    /// <summary>
    /// Keep live widgets (the hardware monitor) ticking.
    ///
    /// Only those frames are rebuilt: redrawing everything would recreate the note
    /// widgets' TextBox and steal focus mid-typing.
    /// </summary>
    private void EnsureLiveRefresh()
    {
        if (_liveRefreshRunning)
            return;
        if (!_widgets.Any(widget => IsLive(widget)))
            return;
        _liveRefreshRunning = true;
        _ = LiveRefreshLoopAsync();
    }

    private static bool IsLive(CanvasWidget widget) =>
        string.Equals(widget.WidgetId, "monitor", StringComparison.OrdinalIgnoreCase);

    private async Task LiveRefreshLoopAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(2000);
                if (_widgets.Count == 0 || !_widgets.Any(IsLive))
                    return;
                foreach (var (state, frame) in _frames.ToList())
                {
                    if (IsLive(state))
                        RefreshFrame(state, frame);
                }
            }
        }
        catch (Exception)
        {
            // A refresh failure must not wedge the loop; the next rebuild restarts it.
        }
        finally
        {
            _liveRefreshRunning = false;
        }
    }

    private bool _liveRefreshRunning;

    /// <summary>Brushes come from the shell palette; fall back to a neutral grey.</summary>
    internal object RootPalette(string key) => key switch
    {
        "LineBrush" when _paletteLine is not null => _paletteLine,
        "TextBrush" when _paletteText is not null => _paletteText,
        "MutedBrush" when _paletteMuted is not null => _paletteMuted,
        "GreetingAccentBrush" when _paletteAccent is not null => _paletteAccent,
        "BadgeBrush" when _paletteSoft is not null => _paletteSoft,
        _ => ResolveRootBrush(key),
    };

    private object ResolveRootBrush(string key)
    {
        if (Application.Current.Resources.TryGetValue(key, out object? app) && app is Brush appBrush)
            return appBrush;
        if (XamlRoot?.Content is FrameworkElement root &&
            root.Resources.TryGetValue(key, out object? local) && local is Brush localBrush)
            return localBrush;
        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    private LauncherCanvasWidget? _dragFrame;
    private CanvasWidget? _dragState;
    private bool _dragResize;
    private Windows.Foundation.Point? _resizeBaseline;
    private double _resizeStartWidth;
    private double _resizeStartHeight;

    /// <summary>Start a move or resize gesture; the canvas drives it with its own pointer events.</summary>
    private void BeginDrag(LauncherCanvasWidget frame, CanvasWidget state, bool resize)
    {
        if (!_editing)
            return;
        Select(frame);
        _dragFrame = frame;
        _dragState = state;
        _dragResize = resize;
        _resizeBaseline = null;
        _resizeStartWidth = state.Width;
        _resizeStartHeight = state.Height;
    }

    /// <summary>
    /// Track the pointer while a widget is being moved or resized.
    ///
    /// Capture on the widget itself proved unreliable inside a Canvas, so the canvas
    /// subscribes instead and converts its own pointer position into a widget offset.
    /// </summary>
    /// <summary>
    /// Enable or disable the canvas' own hit surface.
    ///
    /// While browsing, the canvas must stay transparent to input so the launch button,
    /// greeting and everything else behind it still work — only widgets take clicks. In
    /// edit mode the whole stage becomes draggable, so the surface takes input then.
    /// </summary>
    private void SetHitTestSurface(bool capture)
    {
        var brush = capture ? new SolidColorBrush(Microsoft.UI.Colors.Transparent) : null;
        Background = brush;
        _surface.Background = brush;
    }

    /// <summary>
    /// Register a shell element the player may reposition (greeting block, action dock).
    ///
    /// These are laid out by the window, so only a translation delta is stored and
    /// applied — the element keeps its normal layout, the player just nudges it.
    /// </summary>
    internal void RegisterExternal(string id, FrameworkElement element)
    {
        if (id.Length == 0 || _externals.ContainsKey(id))
            return;

        var offset = new TranslateTransform();
        _externals[id] = (element, offset);

        var saved = _externalState.FirstOrDefault(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (saved is not null)
        {
            offset.X = saved.X;
            offset.Y = saved.Y;
        }

        // Startup entrance animations replace RenderTransform outright, which would
        // throw away a restored offset. Re-apply once the element has finished loading.
        void Attach()
        {
            element.RenderTransform = offset;
            element.Loaded -= OnLoaded;
        }
        void OnLoaded(object? s, RoutedEventArgs e) => Attach();

        element.Loaded += OnLoaded;
        if (element.IsLoaded)
            Attach();

        element.AddHandler(PointerPressedEvent,
            new PointerEventHandler((s, e) => External_Pressed(id, e)), true);
        // The element lives outside the canvas subtree, so it needs its own move and
        // release handlers; nothing will bubble up to the canvas.
        element.AddHandler(PointerMovedEvent,
            new PointerEventHandler((s, e) =>
            {
                if (_externalDrag is null)
                    return;
                ApplyExternalDrag(e.GetCurrentPoint(this).Position);
                e.Handled = true;
            }), true);
        element.AddHandler(PointerReleasedEvent,
            new PointerEventHandler((s, e) =>
            {
                if (_externalDrag is null)
                    return;
                EndExternalDrag();
                e.Handled = true;
            }), true);
        element.AddHandler(PointerCaptureLostEvent,
            new PointerEventHandler((s, e) => EndExternalDrag()), true);
    }

    /// <summary>
    /// Re-apply stored shell-element offsets.
    ///
    /// Startup entrance animations assign a fresh RenderTransform as they finish, so the
    /// offset restored at registration gets thrown away. The window calls this once the
    /// entrance animations are done.
    /// </summary>
    internal void ApplyExternalOffsets()
    {
        foreach (var entry in _externals.Values)
        {
            entry.Element.RenderTransform = entry.Offset;
            entry.Offset.X = CanvasLayout.Snap(entry.Offset.X);
            entry.Offset.Y = CanvasLayout.Snap(entry.Offset.Y);
        }
    }

    private void External_Pressed(string id, PointerRoutedEventArgs args)
    {
        if (!_editing || !_externals.TryGetValue(id, out var entry))
            return;

        // The entrance animation may still own RenderTransform; take it back on first
        // interaction so the drag moves the element instead of fighting the storyboard.
        if (!ReferenceEquals(entry.Element.RenderTransform, entry.Offset))
            entry.Element.RenderTransform = entry.Offset;

        _externalDrag = id;
        // Pressing a dock while laying out must not also press the button inside it.
        args.Handled = true;
        _dragOrigin = args.GetCurrentPoint(this).Position;
        _dragStartX = entry.Offset.X;
        _dragStartY = entry.Offset.Y;
    }

    private string? _externalDrag;
    private Windows.Foundation.Point _dragOrigin;
    private double _dragStartX;
    private double _dragStartY;

    private void ApplyExternalDrag(Windows.Foundation.Point pointer)
    {
        if (_externalDrag is null || !_externals.TryGetValue(_externalDrag, out var entry))
            return;
        entry.Offset.X = CanvasLayout.Snap(_dragStartX + (pointer.X - _dragOrigin.X));
        entry.Offset.Y = CanvasLayout.Snap(_dragStartY + (pointer.Y - _dragOrigin.Y));
    }

    private void EndExternalDrag()
    {
        if (_externalDrag is null)
            return;
        var id = _externalDrag;
        _externalDrag = null;
        if (_externals.TryGetValue(id, out var entry))
        {
            _externalState.RemoveAll(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
            _externalState.Add(new CanvasExternal { Id = id, X = entry.Offset.X, Y = entry.Offset.Y });
        }
        Commit();
    }

    /// <summary>Restore every registered shell element to its designed position.</summary>
    internal void ResetExternals()
    {
        foreach (var entry in _externals.Values)
        {
            entry.Offset.X = 0;
            entry.Offset.Y = 0;
            entry.Element.RenderTransform = entry.Offset;
        }
        _externalState.Clear();
    }

    private void Surface_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        // A long-press only counts if the pointer stays put; any real drag cancels it.
        if (_longPressArmed && !_editing)
        {
            var p = args.GetCurrentPoint(this).Position;
            double dx = p.X - _longPressOrigin.X;
            double dy = p.Y - _longPressOrigin.Y;
            if (((dx * dx) + (dy * dy)) > (LongPressCancelRadius * LongPressCancelRadius))
                CancelLongPress();
        }

        if (_dragFrame is null || _dragState is null)
        {
            ApplyExternalDrag(args.GetCurrentPoint(this).Position);
            return;
        }
        ApplyDrag(_dragFrame, args.GetCurrentPoint(this).Position);
        args.Handled = true;
    }

    private const double LongPressCancelRadius = 12;

    private void Surface_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        // Deliberately does nothing: a widget's own press bubbles up here right after it
        // started the long-press timer, so cancelling on press would kill every attempt.
        // Only release and cancel clear the timer.
    }

    /// <summary>Called by a widget when it is pressed; starts the three-second timer.</summary>
    private void Widget_Pressed(object? sender, CanvasWidget state)
    {
        // Selection is driven from the press itself: in edit mode the press is marked
        // handled, which suppresses Tapped, so a click on another card never switched
        // the inspector.
        if (_editing && sender is LauncherCanvasWidget hit)
            Select(hit);

        if (_editing)
            return;

        // Origin must be in canvas coordinates, matching the pointer positions compared
        // against it later. Using the widget's placement alone would look like an
        // instant drag and cancel the press.
        if (sender is LauncherCanvasWidget frame)
            _longPressOrigin = new Windows.Foundation.Point(state.X + frame.PressPoint.X,
                state.Y + frame.PressPoint.Y);
        else
            _longPressOrigin = new Windows.Foundation.Point(state.X, state.Y);

        // Shake the card being held so the press is visibly recognised.
        if (sender is LauncherCanvasWidget pressed)
            pressed.StartShake();
        _longPressArmed = true;
        ScheduleLongPress();
    }

    private void CancelLongPress()
    {
        _longPressArmed = false;
        _longPressToken++;
        foreach (var frame in _frames.Values)
            frame.StopShake();
    }

    /// <summary>
    /// Convert a pointer position (canvas coordinates) into the dragged widget's
    /// position. Shared by the two input paths: the widget reports moves that happen
    /// over itself, the canvas reports moves that happen anywhere else.
    /// </summary>
    private void ApplyDrag(LauncherCanvasWidget frame, Windows.Foundation.Point pointer)
    {
        if (!_editing || _dragState is null || !ReferenceEquals(frame, _dragFrame))
            return;

        if (_dragResize)
        {
            _resizeBaseline ??= pointer;
            double width = CanvasLayout.Snap(_resizeStartWidth + (pointer.X - _resizeBaseline.Value.X));
            double height = CanvasLayout.Snap(_resizeStartHeight + (pointer.Y - _resizeBaseline.Value.Y));
            frame.ResizeTo(
                Math.Clamp(width, CanvasLayout.MinimumWidth, CanvasLayout.StageWidth - _dragState.X),
                Math.Clamp(height, CanvasLayout.MinimumHeight, CanvasLayout.StageHeight - _dragState.Y));
            return;
        }

        // PressPoint is widget-local, so this is correct from the very first move.
        double x = CanvasLayout.Snap(pointer.X - frame.PressPoint.X);
        double y = CanvasLayout.Snap(pointer.Y - frame.PressPoint.Y);
        frame.MoveTo(
            Math.Clamp(x, 0, CanvasLayout.StageWidth - CanvasLayout.MinimumWidth),
            Math.Clamp(y, 0, CanvasLayout.StageHeight - CanvasLayout.MinimumHeight));
    }

    private void Surface_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        CancelLongPress();
        EndExternalDrag();
        if (_dragFrame is null)
            return;
        EndDrag();
        args.Handled = true;
    }

    private void EndDrag()
    {
        _dragFrame = null;
        _dragState = null;
        _resizeBaseline = null;
        Commit();
    }

    private void Select(LauncherCanvasWidget frame)
    {
        if (!_editing)
            return;
        _selected = frame;
        foreach (var candidate in _frames.Values)
            candidate.SetEditing(true, ReferenceEquals(candidate, frame));
        RefreshInspector();
    }

    internal void SetEditing(bool editing)
    {
        _editing = editing;
        _addBarHost.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        _editBarHost.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        _inspector.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        _hint.Visibility = editing && _widgets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SetHitTestSurface(editing);
        // Lock the launcher's own buttons while laying out.
        _shellInteractive?.Invoke(!editing);
        PaintGrid();
        _selected = null;
        foreach (var frame in _frames.Values)
            frame.SetEditing(editing, false);

        // Pre-select the first widget so the inspector has something to act on right away.
        if (editing && _frames.Count > 0)
        {
            var first = _frames.Values.First();
            _selected = first;
            foreach (var candidate in _frames.Values)
                candidate.SetEditing(true, ReferenceEquals(candidate, first));
        }
        RebuildEditBar();
        RefreshInspector();
    }


    /// <summary>
    /// Build the fixed inspector panel: title, opacity slider, size steps and remove.
    /// It always describes the currently selected widget.
    /// </summary>
    private void BuildInspector()
    {
        _inspectorBody.Spacing = 8;
        _inspectorBody.MinWidth = 208;
        _inspector.Child = _inspectorBody;
        _inspector.Padding = new Thickness(12, 10, 12, 11);
        _inspector.CornerRadius = new CornerRadius(10);
        _inspector.BorderThickness = new Thickness(1);
        _inspector.HorizontalAlignment = HorizontalAlignment.Right;
        _inspector.VerticalAlignment = VerticalAlignment.Top;
        _inspector.Margin = new Thickness(0, 58, 22, 0);
        _inspector.Visibility = Visibility.Collapsed;

        _inspectTitle.FontSize = 12;
        _inspectTitle.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        _inspectTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        _inspectTitle.MaxLines = 1;
        _inspectorBody.Children.Add(_inspectTitle);

        var opacityRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        opacityRow.Children.Add(new TextBlock
        {
            Text = "透明度",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 44,
        });
        _inspectOpacity.Width = 120;
        _inspectOpacity.Minimum = CanvasLayout.MinimumOpacity * 100;
        _inspectOpacity.Maximum = 100;
        _inspectOpacity.StepFrequency = 5;
        _inspectOpacity.VerticalAlignment = VerticalAlignment.Center;
        _inspectOpacity.ValueChanged += (_, args) =>
        {
            if (_selected is null)
                return;
            double opacity = Math.Clamp(args.NewValue / 100, CanvasLayout.MinimumOpacity, 1);
            if (Math.Abs(_selected.State.ClampedOpacity - opacity) < 0.005)
                return;
            _selected.State.Opacity = opacity;
            _selected.Apply(_selected.State);
            Commit();
        };
        opacityRow.Children.Add(_inspectOpacity);
        _inspectorBody.Children.Add(opacityRow);

        var sizeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        sizeRow.Children.Add(new TextBlock
        {
            Text = "大小",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 44,
        });
        ConfigureSmallButton(_inspectShrink, "-", "缩小");
        _inspectShrink.Click += (_, _) => StepSelected(-32);
        sizeRow.Children.Add(_inspectShrink);
        _inspectSize.FontSize = 11;
        _inspectSize.VerticalAlignment = VerticalAlignment.Center;
        _inspectSize.MinWidth = 66;
        _inspectSize.TextAlignment = TextAlignment.Center;
        sizeRow.Children.Add(_inspectSize);
        ConfigureSmallButton(_inspectGrow, "+", "放大");
        _inspectGrow.Click += (_, _) => StepSelected(32);
        sizeRow.Children.Add(_inspectGrow);
        _inspectorBody.Children.Add(sizeRow);

        ConfigureSmallButton(_inspectRemove, "移除组件", "移除组件");
        _inspectRemove.HorizontalAlignment = HorizontalAlignment.Stretch;
        _inspectRemove.Padding = new Thickness(10, 4, 10, 4);
        _inspectRemove.FontSize = 11;
        _inspectRemove.Click += (_, _) =>
        {
            if (_selected is { } frame)
                Remove(frame.State);
        };
        _inspectorBody.Children.Add(_inspectRemove);
    }

    private static void ConfigureSmallButton(Button button, string content, string name)
    {
        button.Content = content;
        button.MinWidth = 0;
        button.MinHeight = 26;
        button.Height = 26;
        button.Padding = new Thickness(10, 0, 10, 0);
        button.FontSize = 12;
        button.CornerRadius = new CornerRadius(6);
        button.BorderThickness = new Thickness(0);
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
    }

    private void StepSelected(double delta)
    {
        if (_selected is null)
            return;
        _selected.StepSize(delta);
        _selected.Apply(_selected.State);
        Commit();
        RefreshInspector();
    }

    /// <summary>Point the inspector at the current selection, or at "nothing selected".</summary>
    private void RefreshInspector()
    {
        if (_text is null)
            return;

        _inspector.Background = (Brush)RootPalette("SurfaceBrush");
        _inspector.BorderBrush = (Brush)RootPalette("LineBrush");
        _inspectTitle.Foreground = (Brush)RootPalette("TextBrush");
        _inspectSize.Foreground = (Brush)RootPalette("MutedBrush");
        var soft = (Brush)RootPalette("BadgeBrush");
        var accent = (Brush)RootPalette("GreetingAccentBrush");
        foreach (var button in new[] { _inspectShrink, _inspectGrow, _inspectRemove })
        {
            button.Background = soft;
            button.Foreground = accent;
        }
        foreach (var child in _inspectorBody.Children)
        {
            if (child is StackPanel row)
            {
                foreach (var inner in row.Children)
                {
                    if (inner is TextBlock label && !ReferenceEquals(label, _inspectSize))
                        label.Foreground = (Brush)RootPalette("MutedBrush");
                }
            }
        }

        bool hasSelection = _selected is not null;
        _inspectOpacity.IsEnabled = hasSelection;
        _inspectShrink.IsEnabled = hasSelection;
        _inspectGrow.IsEnabled = hasSelection;
        _inspectRemove.IsEnabled = hasSelection;

        if (!hasSelection)
        {
            _inspectTitle.Text = _text.Invoke("canvasInspectorNone");
            _inspectSize.Text = "—";
            return;
        }

        var state = _selected!.State;
        string title = _registry.TitleFor(state.PluginId, state.WidgetId);
        _inspectTitle.Text = title.Length > 0 ? title : state.InstanceId;
        _inspectSize.Text = $"{state.Width:0} × {state.Height:0}";
        double percent = Math.Round(state.ClampedOpacity * 100);
        if (Math.Abs(_inspectOpacity.Value - percent) > 0.5)
            _inspectOpacity.Value = percent;
    }

    /// <summary>The floating "done / reset" pair shown while editing.</summary>
    private void RebuildEditBar()    {
        _editBar.Children.Clear();
        if (_text is null)
            return;

        var soft = (Brush)RootPalette("BadgeBrush");
        var accent = (Brush)RootPalette("GreetingAccentBrush");
        var text = (Brush)RootPalette("TextBrush");
        var muted = (Brush)RootPalette("MutedBrush");

        var done = new Button
        {
            MinHeight = 30,
            Padding = new Thickness(12, 3, 12, 3),
            FontSize = 11,
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(0),
            Background = soft,
            Foreground = accent,
            Content = _text.Invoke("canvasEditDone"),
        };
        ToolTipService.SetToolTip(done, _text.Invoke("canvasEditHint"));
        AutomationProperties.SetName(done, _text.Invoke("canvasEditDone"));
        done.Click += (_, _) => EditDoneRequested?.Invoke(this, EventArgs.Empty);
        _editBar.Children.Add(done);

        var reset = new Button
        {
            MinHeight = 30,
            Padding = new Thickness(12, 3, 12, 3),
            FontSize = 11,
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(0),
            Background = soft,
            Foreground = muted,
            Content = _text.Invoke("canvasReset"),
        };
        AutomationProperties.SetName(reset, _text.Invoke("canvasReset"));
        reset.Click += (_, _) => ResetRequested?.Invoke(this, EventArgs.Empty);
        _editBar.Children.Add(reset);
        _ = text;
    }

    private void RebuildAddBar()
    {
        _addBar.Children.Clear();
        if (_text is null)
            return;

        var soft = (Brush)RootPalette("BadgeBrush");
        var accent = (Brush)RootPalette("GreetingAccentBrush");
        foreach (var type in _registry.Types)
        {
            var button = new Button
            {
                MinHeight = 28,
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 11,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(0),
                Background = soft,
                Foreground = accent,
                Content = type.Title,
            };
            AutomationProperties.SetName(button,
                $"{_text.Invoke("canvasAddWidget")} · {type.Title}");
            var captured = type;
            button.Click += (_, _) => Add(captured);
            _addBar.Children.Add(button);
        }
    }

    /// <summary>Place a new instance of a registered widget in the first free slot.</summary>
    internal void Add(CanvasWidgetType type)
    {
        var taken = _widgets.Select(widget => widget.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        double width = type.PreferredWidth > 0 ? type.PreferredWidth : 260;
        double height = type.PreferredHeight > 0 ? type.PreferredHeight : 96;
        var (x, y) = FindFreeSlot(width, height);
        var state = new CanvasWidget
        {
            InstanceId = CanvasLayout.UniqueId(taken, type.WidgetId),
            PluginId = type.PluginId,
            WidgetId = type.WidgetId,
            X = x,
            Y = y,
            Width = width,
            Height = height,
            Opacity = 1,
        };
        _widgets.Add(state);
        SyncFrames();
        Commit();
    }

    /// <summary>
    /// Scan the canvas on the snap grid for a spot that does not overlap an existing
    /// widget, so a new card never lands on top of one the player already placed.
    /// Falls back to a cascade when the canvas is full.
    /// </summary>
    private (double X, double Y) FindFreeSlot(double width, double height)
    {
        const double startX = 31;
        const double startY = 22;
        double step = CanvasLayout.GridSize * 2;
        double maxX = CanvasLayout.StageWidth - width - 8;
        double maxY = CanvasLayout.StageHeight - height - 96;

        for (double y = startY; y <= maxY; y += step)
        {
            for (double x = startX; x <= maxX; x += step)
            {
                if (!Overlaps(x, y, width, height))
                    return (CanvasLayout.Snap(x), CanvasLayout.Snap(y));
            }
        }
        return (CanvasLayout.Snap(startX + (16 * _widgets.Count) % 400),
                CanvasLayout.Snap(startY + (16 * _widgets.Count) % 280));
    }

    private bool Overlaps(double x, double y, double width, double height)
    {
        const double gap = 6;
        foreach (var widget in _widgets)
        {
            bool separate = x + width + gap <= widget.X || widget.X + widget.Width + gap <= x ||
                            y + height + gap <= widget.Y || widget.Y + widget.Height + gap <= y;
            if (!separate)
                return true;
        }
        return false;
    }

    private void Remove(CanvasWidget state)
    {
        if (!_widgets.Remove(state))
            return;
        SyncFrames();
        Commit();
    }

    private void Commit() => CanvasLayout.Save(_widgets, _externalState);

    /// <summary>Keyboard nudge for the selected widget while editing.</summary>
    internal void NudgeSelected(int dx, int dy)
    {
        if (!_editing || _selected is null)
            return;
        var state = _selected.State;
        state.X = Math.Clamp(CanvasLayout.Snap(state.X + (dx * CanvasLayout.GridSize)), 0,
            CanvasLayout.StageWidth - CanvasLayout.MinimumWidth);
        state.Y = Math.Clamp(CanvasLayout.Snap(state.Y + (dy * CanvasLayout.GridSize)), 0,
            CanvasLayout.StageHeight - CanvasLayout.MinimumHeight);
        _selected.Apply(state);
        Commit();
    }

internal void ResetLayout()
    {
        _widgets.Clear();
        _widgets.AddRange(CanvasLayout.Defaults());
        // Shell elements go back to their designed positions too, so one "reset" really
        // returns the home screen to how it shipped.
        ResetExternals();
        SyncFrames();
        Commit();
    }

    /// <summary>Cycle the note-style widgets' text; exposed for the keyboard path.</summary>
    internal IEnumerable<string> PlacedKeys() => _widgets.Select(widget => widget.Key);
}