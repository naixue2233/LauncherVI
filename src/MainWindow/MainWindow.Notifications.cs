namespace LauncherVI;

using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

public sealed partial class MainWindow
{
    private readonly LauncherInfoWindowClient _infoWindowClient = new();
    private bool _errorDialogOpen;

    private void ShowLauncherNotice(string title, string detail)
    {
        string theme = _appearance.Theme.ToString();
        string material = _appearance.Material.ToString();
        string windowStyle = _appearance.WindowStyle.ToString();
        Color accent = _palette.AccentStrong;
        string accentHex = $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}";
        _infoWindowClient.Show(title, detail, theme, material, windowStyle, accentHex);
    }

    /// <summary>
    /// 部署 / 启动失败的应用内弹窗：只留「复制」和「关闭」两个按钮，
    /// 关掉之后按钮回到默认状态（调用方负责收尾）。
    /// </summary>
    private async Task ShowErrorDialogAsync(string title, string detail)
    {
        if (_closed || _errorDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = LauncherDialog.Create(xamlRoot, theme, title,
            LauncherDialog.Scroll(LauncherDialog.Text(detail, theme, monospace: true)),
            primaryButtonText: _text.Get("errorDialogCopy"),
            closeButtonText: _text.Get("errorDialogClose"),
            defaultButton: ContentDialogButton.Close);
        // Esc / 「关闭」= 取消这次提示，发返回音效；「复制」是操作，不接。
        AttachDialogBackSound(dialog);

        _errorDialogOpen = true;
        try
        {
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
                CopyToClipboard($"{title}\n{detail}");
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            // 已经有一个对话框在开（或剪贴板被占用）时不要让失败收尾再失败一次。
            LauncherLog.Write("ui", $"错误弹窗失败：{error.Message}");
        }
        finally
        {
            _errorDialogOpen = false;
            LaunchButton.Focus(FocusState.Keyboard);
        }
    }

    private static void CopyToClipboard(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write("ui", $"复制失败信息失败：{error.Message}");
        }
    }
}
