using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void ConsoleButton_Click(object sender, RoutedEventArgs args) => OpenConsolePane();

    private bool _showAiQuickButton;
    private Button AiEntry => _appearance.ShowSettingsRail ? AiAssistantButton : AiTitleButton;

    private void ApplyAiQuickButtonVisibility(bool visible)
    {
        _showAiQuickButton = visible;
        UpdateAiEntryLayout();
    }

    private void UpdateAiEntryLayout()
    {
        bool rail = _appearance.ShowSettingsRail;
        bool dock = rail && _showAiQuickButton;
        AiAssistantButton.Visibility = dock ? Visibility.Visible : Visibility.Collapsed;
        AiTitleButton.Visibility = !rail && _showAiQuickButton ? Visibility.Visible : Visibility.Collapsed;
        UpdateAiEntrySweep();
        bool gear = !rail || dock;
        SettingsButton.Visibility = gear ? Visibility.Visible : Visibility.Collapsed;
        ControlPanel.ColumnDefinitions[0].Width = new GridLength(dock ? (_appearance.ModernHome ? 90 : 100) : gear ? 60 : 0);
        ControlPanel.MaxWidth = _appearance.ModernHome ? (dock ? 336 : 264) : (dock ? 486 : 384);
        ControlPanel.Width = _compactLayout ? double.NaN : ControlPanel.MaxWidth;
        Grid.SetColumn(RepositoryPicker, gear ? 1 : 0);
        Grid.SetColumnSpan(RepositoryPicker, gear ? 2 : 3);
        Grid.SetColumn(LaunchActionHost, gear ? 1 : 0);
        Grid.SetColumnSpan(LaunchActionHost, gear ? 1 : 2);
        _spatialCentersValid = false;
    }

    private void AiAssistantButton_Click(object sender, RoutedEventArgs args)
    {
        if (_launchLoadingScreenOpen)
            return;
        if (ParamsFlyout.IsOpen)
            ParamsFlyout.Dismiss();
        AiChatDrawer.Toggle(AiEntry, _reduceMotion);
    }

    private void ParamsButton_Click(object sender, RoutedEventArgs args) => OpenQuickParams();

    private void OpenQuickParams(string? pageId = null)
    {
        if (ParamsFlyout.IsOpen || _launchLoadingScreenOpen)
            return;
        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        ParamsFlyout.Open(ParamsButton, _reduceMotion, pageId);
        // 画面参数浮层自己有一批写死的圆角，Win10 档展开时补一遍直角。
        SyncCornerRadiiAfterLayout(ParamsFlyout);
    }

    private void ParamsButton_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.GamepadA or Windows.System.VirtualKey.Space)
        {
            args.Handled = true;
            ParamsButton_Click(sender, new RoutedEventArgs());
        }
    }

    /// <summary>
    /// 打开运行日志的二级界面。日志不再是独立窗口：它和设置面板一样叠在主窗口里，
    /// 打开期间主界面降级为不可交互，关闭后焦点回到触发它的按钮。
    /// 运行中任务列表也并入这个页面（原先在「更多」浮层里），因为两件事看的都是同一批任务。
    /// </summary>
    private void OpenConsolePane()
    {
        if (ConsolePane.IsOpen || _launchLoadingScreenOpen)
            return;
        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        ConsolePane.Open(ConsoleButton, _reduceMotion);
        SyncCornerRadiiAfterLayout(ConsolePane);
    }

    /// <summary>Human-readable one-line description of a job.</summary>
    private static string DescribeJob(LauncherJobSnapshot job) => job.State switch
    {
        LauncherJobState.Running => string.Format(CultureInfo.CurrentCulture, "{0:0}%", job.Progress.Percent),
        LauncherJobState.Cancelled => "cancelled",
        LauncherJobState.Failed => "failed",
        _ => "done",
    };
}
