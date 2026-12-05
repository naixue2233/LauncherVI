using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void ConsoleButton_Click(object sender, RoutedEventArgs args) => OpenConsolePane();

    private void ParamsButton_Click(object sender, RoutedEventArgs args)
    {
        if (_launchLoadingScreenOpen)
            return;
        ParamsFlyout.Open(ParamsButton, _reduceMotion);
        // 画面参数浮层自己有一批写死的圆角，Win10 档展开时补一遍直角。
        SyncCornerRadiiAfterLayout(ParamsFlyout);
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
