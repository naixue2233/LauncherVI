using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using XamlCanvas = Microsoft.UI.Xaml.Controls.Canvas;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherV.Canvas;

/// <summary>
/// One widget on the home canvas: its chrome, drag/resize gestures and selection state.
///
/// The frame owns position and size only. What the widget *shows* is supplied by the
/// canvas through <see cref="SetContent"/>, so adding a widget kind never means
/// touching the gesture code.
/// </summary>
public sealed partial class LauncherCanvasWidget : UserControl
{
    private const double HandleSize = 14;
    private const double MinVisible = 40;

    /// <summary>Size of the bottom-right corner that starts a resize gesture.</summary>
    private const double ResizeCorner = 20;

    private readonly Border _chrome = new();
    private readonly Grid _layout = new();
    private readonly ContentPresenter _body = new();
    private readonly Border _selectRing = new();
    private readonly Border _resizeHandle = new();

    private CanvasWidget _state = new();

    internal event EventHandler<CanvasWidget>? Resized;

    /// <summary>
    /// Raised on press. The canvas owns the drag that follows: pointer capture on a
    /// UserControl inside a Canvas is unreliable, so the canvas tracks the pointer
    /// itself and calls <see cref="MoveTo"/> / <see cref="ResizeTo"/>.
    /// </summary>
    /// <summary>Raised when the widget is pressed, in any mode. Drives the long-press timer.</summary>
    internal event EventHandler<CanvasWidget>? Pressed;

    /// <summary>Raised when a press ends without becoming a gesture.</summary>
    internal event EventHandler? PressReleased;

    /// <summary>Raised while the pointer moves over this widget with a gesture active.</summary>
    internal event EventHandler<(CanvasWidget State, Point CanvasPoint)>? DragMoved;

    /// <summary>Raised on press. The canvas owns the drag that follows.</summary>
    internal event EventHandler<CanvasWidget>? DragStarted;
    internal event EventHandler<CanvasWidget>? ResizeStarted;

    private bool _gestureActive;

    internal LauncherCanvasWidget()
    {
        // Shake feedback while a long-press is charging; the frame itself never moves.
        _shake = new TranslateTransform();
        RenderTransform = _shake;
        BuildChrome();
        Content = _layout;
    }

    private readonly TranslateTransform _shake;
    private CancellationTokenSource? _shakeCancellation;

    /// <summary>
    /// Start shaking to show the long-press is being recognised. Amplitude grows with
    /// how long the pointer is held, so the player can feel the timer filling up.
    /// </summary>
    internal void StartShake()
    {
        if (_shakeCancellation is not null)
            return;
        _shakeCancellation = new CancellationTokenSource();
        _ = ShakeLoopAsync(_shakeCancellation.Token);
    }

    private async Task ShakeLoopAsync(CancellationToken token)
    {
        var started = DateTime.UtcNow;
        try
        {
            while (!token.IsCancellationRequested)
            {
                double seconds = (DateTime.UtcNow - started).TotalSeconds;
                double amplitude = Math.Min(3.4, 0.7 + (seconds * 0.9));
                _shake.X = Math.Sin(seconds * 44) * amplitude;
                _shake.Y = Math.Cos(seconds * 37) * amplitude;
                await Task.Delay(28, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the press ends.
        }
        finally
        {
            _shake.X = 0;
            _shake.Y = 0;
        }
    }

    /// <summary>Fade in when the card first appears, so a change is not a hard snap.</summary>
    internal void PlayEntrance()
    {
        if (ReduceMotion)
        {
            Opacity = 1;
            return;
        }
        Opacity = 0;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, this);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        storyboard.Begin();
    }

    /// <summary>Honour the system "reduce motion" preference.</summary>
    internal bool ReduceMotion { get; set; }

    internal void StopShake()
    {
        if (_shakeCancellation is not null)
        {
            _shakeCancellation.Cancel();
            _shakeCancellation.Dispose();
            _shakeCancellation = null;
        }
        _shake.X = 0;
        _shake.Y = 0;
    }

    internal CanvasWidget State => _state;

    /// <summary>Where inside the widget the current press started (widget-local).</summary>
    internal Point PressPoint { get; private set; }

    /// <summary>True while the canvas is in layout-editing mode.</summary>
    internal bool Editing { get; private set; }

    private void BuildChrome()
    {
        _layout.Children.Add(_chrome);
        _chrome.Child = _body;
        _chrome.HorizontalAlignment = HorizontalAlignment.Stretch;
        _chrome.VerticalAlignment = VerticalAlignment.Stretch;
        _chrome.CornerRadius = new CornerRadius(7);
        _chrome.BorderThickness = new Thickness(0);

        _selectRing.BorderThickness = new Thickness(1.5);
        _selectRing.CornerRadius = new CornerRadius(9);
        _selectRing.Visibility = Visibility.Collapsed;
        _selectRing.IsHitTestVisible = false;
        _layout.Children.Add(_selectRing);

        _resizeHandle.Width = HandleSize;
        _resizeHandle.Height = HandleSize;
        _resizeHandle.CornerRadius = new CornerRadius(4);
        _resizeHandle.HorizontalAlignment = HorizontalAlignment.Right;
        _resizeHandle.VerticalAlignment = VerticalAlignment.Bottom;
        _resizeHandle.Margin = new Thickness(0, 0, 2, 2);
        _resizeHandle.Visibility = Visibility.Collapsed;
        _resizeHandle.IsHitTestVisible = false;
        _resizeHandle.PointerMoved += Widget_PointerMoved;
        _layout.Children.Add(_resizeHandle);

        PointerPressed += Widget_PointerPressed;
        PointerMoved += Widget_PointerMoved;
        PointerReleased += Widget_PointerReleased;
    }

    /// <summary>Apply brushes from the shell palette.</summary>
    internal void ApplyPalette(Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        _selectRing.BorderBrush = accent;
        _resizeHandle.Background = accent;
        _ = line; _ = text; _ = muted; _ = accentSoft;
    }

    /// <summary>Place the widget on the canvas without raising change events.</summary>
    internal void Apply(CanvasWidget state)
    {
        _state = state;
        XamlCanvas.SetLeft(this, state.X);
        XamlCanvas.SetTop(this, state.Y);
        Width = state.Width;
        Height = state.Height;
        _body.Opacity = state.ClampedOpacity;
        // Exposes the placement to automation so it can be found and measured.
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(this, "widget-" + state.InstanceId);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(
            this, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
    }

    internal void SetContent(UIElement? content)
    {
        _body.Content = content;
        _body.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _body.VerticalContentAlignment = VerticalAlignment.Stretch;
    }

    /// <summary>Switch between plain (drag disabled) and layout-editing chrome.</summary>
    internal void SetEditing(bool editing, bool selected)
    {
        Editing = editing;
        _selectRing.Visibility = editing && selected ? Visibility.Visible : Visibility.Collapsed;
        _resizeHandle.Visibility = editing && selected ? Visibility.Visible : Visibility.Collapsed;

        // Inside a card, buttons must not react while laying out — a drag across a button
        // would otherwise fire it. The canvas inspector panel edits the widget instead.
        _body.IsHitTestVisible = !editing;

        // With the body out of hit testing nothing inside the card would receive a press,
        // so the card has to take input itself for dragging. The chrome border is a real
        // element (Control.Background relies on the template and is not reliable here).
        _chrome.Background = editing
            ? new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            : null;

        ProtectedCursor = editing
            ? InputSystemCursor.Create(InputSystemCursorShape.SizeAll)
            : InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    }

    /// <summary>Grow or shrink by one step, keeping the widget inside the canvas.</summary>
    internal void StepSize(double delta)
    {
        double width = CanvasLayout.Snap(Math.Clamp(_state.Width + delta, CanvasLayout.MinimumWidth,
            CanvasLayout.StageWidth - _state.X));
        double height = CanvasLayout.Snap(Math.Clamp(_state.Height + delta, CanvasLayout.MinimumHeight,
            CanvasLayout.StageHeight - _state.Y));
        if (width == _state.Width && height == _state.Height)
            return;
        ResizeTo(width, height);
        Resized?.Invoke(this, _state);
    }

    /// <summary>Move the frame to a snapped position; the canvas owns the gesture loop.</summary>
    internal void MoveTo(double x, double y)
    {
        _state.X = x;
        _state.Y = y;
        XamlCanvas.SetLeft(this, x);
        XamlCanvas.SetTop(this, y);
    }

    /// <summary>Resize the frame; the canvas owns the gesture loop.</summary>
    internal void ResizeTo(double width, double height)
    {
        _state.Width = width;
        _state.Height = height;
        Width = width;
        Height = height;
    }

    private void Widget_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed && !point.IsInContact)
            return;

        PressPoint = point.Position;
        Pressed?.Invoke(this, _state);

        if (!Editing)
            return;

        _gestureActive = true;

        // Hit-test the corner ourselves: a resize handle hanging off the edge of the
        // control does not receive pointer input reliably.
        bool onCorner = point.Position.X >= Width - ResizeCorner && point.Position.Y >= Height - ResizeCorner;
        if (onCorner)
            ResizeStarted?.Invoke(this, _state);
        else
            DragStarted?.Invoke(this, _state);
        args.Handled = true;
    }

    private void Widget_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!Editing || !_gestureActive)
            return;
        var canvas = Parent as UIElement;
        if (canvas is null)
            return;
        var point = args.GetCurrentPoint(canvas);
        DragMoved?.Invoke(this, (_state, point.Position));
        args.Handled = true;
    }

    private void Widget_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        _gestureActive = false;
        PressReleased?.Invoke(this, EventArgs.Empty);
    }

    private static double ClampX(double x) =>
        Math.Clamp(x, 0, CanvasLayout.StageWidth - MinVisible);

    private static double ClampY(double y) =>
        Math.Clamp(y, 0, CanvasLayout.StageHeight - MinVisible);
}
