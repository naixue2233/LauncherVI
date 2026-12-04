using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// 仓库启动配置的编辑弹窗：首次启动前弹一次，之后从侧栏「启动参数」随时打开。
/// 两处共用同一份代码，保证选项、默认值和保存行为完全一致。
/// </summary>
internal static class RepositoryOptionDialog
{
    /// <summary>返回 true 表示用户确认并保存（没有可编辑项时直接返回 true）。</summary>
    internal static async Task<bool> ShowAsync(XamlRoot root, string repo, RepositoryVersion version,
        LauncherText text, LauncherDialogTheme? theme = null)
    {
        // 没有调用方主题时退到跟随系统的中性深/浅色，仍然接管背景与字色。
        LauncherDialogTheme chrome = theme ?? DefaultTheme();
        var editor = new RepositoryOptionEditor(version.Settings,
            LauncherRuntime.Settings.LaunchProfileFor(repo), text.Language);
        if (editor.IsEmpty)
            return true;

        var dialog = LauncherDialog.Create(root, chrome,
            string.Format(CultureInfo.CurrentCulture, text.Get("launchProfileTitle"), repo),
            LauncherDialog.Scroll(editor.Root, maxHeight: 420),
            primaryButtonText: text.Get("launchProfileStart"),
            closeButtonText: text.Get("launchProfileCancel"),
            defaultButton: ContentDialogButton.Primary);

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
            return false;

        LauncherRuntime.Settings.SaveLaunchProfile(repo, editor.Collect());
        LauncherRuntime.Settings.SyncLaunchProfileToParams(repo);
        LauncherRuntime.Save();
        return true;
    }

    internal static StackPanel CreateLocalArgumentsEditor(LauncherText text, LauncherDialogTheme theme,
        IEnumerable<string> values, out TextBox arguments)
    {
        arguments = new TextBox
        {
            Header = text.Get("customRepositoryArguments"),
            Text = string.Join("\r\n", values),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 80,
            MaxHeight = 135,
        };
        AutomationProperties.SetAutomationId(arguments, "CustomRepositoryArguments");
        AutomationProperties.SetName(arguments, text.Get("customRepositoryArguments"));
        return new StackPanel
        {
            Spacing = 4,
            Children = { arguments, LauncherDialog.Text(text.Get("customRepositoryArgumentsHelp"), theme) },
        };
    }

    /// <summary>没有调用方主题时的兜底：跟随应用当前主题的中性色，至少不会比系统默认更跳。</summary>
    private static LauncherDialogTheme DefaultTheme()
    {
        bool dark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        Windows.UI.Color surface = dark ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 249, 249, 249);
        Windows.UI.Color text = dark ? Windows.UI.Color.FromArgb(255, 255, 255, 255) : Windows.UI.Color.FromArgb(255, 26, 26, 26);
        Windows.UI.Color line = dark ? Windows.UI.Color.FromArgb(255, 60, 60, 60) : Windows.UI.Color.FromArgb(255, 214, 214, 214);
        return new LauncherDialogTheme(surface, line, text, text,
            dark ? Windows.UI.Color.FromArgb(255, 200, 200, 200) : Windows.UI.Color.FromArgb(255, 96, 96, 96),
            Windows.UI.Color.FromArgb(255, 0, 120, 212), Windows.UI.Color.FromArgb(255, 255, 255, 255),
            dark, LauncherDialogTheme.RoundedFromResources());
    }
}
