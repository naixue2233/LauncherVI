using LauncherVI.Plugins;
using LauncherVI.Engine;

namespace LauncherVI;

/// <summary>
/// Live window state handed to plugins (<see cref="IHostWindowState"/>).
///
/// Fed from the same two places the launcher already trusts for its own pause logic:
/// <c>Activated</c> for foreground, and <c>OverlappedPresenter.State == Minimized</c> (with
/// an <c>IsIconic</c> fallback) for minimisation. Deliberately not derived from
/// <c>Visibility</c>: that also reports false while the window is first being shown, and a
/// plugin that paused on that would freeze on startup.
/// </summary>
internal sealed class HostWindowState : IHostWindowState
{
    private bool _active = true;
    private bool _minimized;

    public bool IsActive => _active;

    public bool IsMinimized => _minimized;

    public event EventHandler<bool>? ActiveChanged;

    public event EventHandler<bool>? MinimizedChanged;

    internal void SetActive(bool active)
    {
        if (_active == active)
            return;
        _active = active;
        Raise(ActiveChanged, active, nameof(ActiveChanged));
    }

    internal void SetMinimized(bool minimized)
    {
        if (_minimized == minimized)
            return;
        _minimized = minimized;
        Raise(MinimizedChanged, minimized, nameof(MinimizedChanged));
    }

    /// <summary>
    /// Invoke each subscriber on its own: one plugin that throws inside its handler must not
    /// keep the others from hearing about the window being minimised.
    /// </summary>
    private static void Raise(EventHandler<bool>? handler, bool value, string name)
    {
        if (handler is null)
            return;
        foreach (EventHandler<bool> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(null, value);
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"窗口状态回调 {name} 抛错：{error.Message}");
            }
        }
    }
}
