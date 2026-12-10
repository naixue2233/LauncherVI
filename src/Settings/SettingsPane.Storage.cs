using System.Globalization;
using System.IO;
using System.Text;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LauncherVI;

/// <summary>
/// 设置 → 通用 → 「数据目录」与「旧版缓存」两张卡片。
///
/// <para>
/// 数据目录（默认 <c>%LOCALAPPDATA%\LauncherVI</c>）里放的是启动器自己的东西：设置、日志、
/// 以及端口私有着色器缓存 <c>&lt;数据目录&gt;\ports\&lt;端口&gt;\home\cache</c>。
/// 换位置只写固定位置的指针文件 <c>data-root.txt</c>（<see cref="LauncherPaths.SetDataDir"/>），
/// **默认不复制历史数据**、**旧目录一律不删**，并且要重启才全生效 —— 这三句必须同时出现在界面上，
/// 否则用户会以为"复制了/删了/立刻生效了"。
/// </para>
/// <para>
/// 旧布局是按版本分的（<c>…\&lt;端口&gt;\&lt;版本&gt;\home\cache</c>）。扫描只出清单，
/// 用户点了「清理旧版缓存」并确认之后才真删，删的也只是 <c>home\cache</c> 这一棵。
/// </para>
/// </summary>
public sealed partial class SettingsPane
{
    /// <summary>后台统计的代次号：切页 / 重扫时自增，过期结果据此丢弃。</summary>
    private int _storageScanGeneration;
    private bool _storageBusy;
    private CacheCleanupPlan? _storagePlan;

    /// <summary>
    /// 文案兜底：词表里还没有这些键时（新键要等合并进 launcher-strings.json 再重压资源）
    /// 显示中文默认值，而不是裸键名。<see cref="LauncherText.Get"/> 缺键时原样返回 key。
    /// </summary>
    private string StorageText(string key, string fallback)
    {
        string text = _text(key);
        return string.Equals(text, key, StringComparison.Ordinal) ? fallback : text;
    }

    internal void InitStorageCard()
    {
        // 默认不搬历史数据：勾了才复制，复制失败/被占用也只是跳过单个文件。
        StorageCopyExistingCheck.IsChecked = false;
        ApplyStorageLocalization();
        ScheduleStorageScan();
    }

    internal void ApplyStorageLocalization()
    {
        StorageDataLabel.Text = StorageText("settingsDataDirLabel", "数据目录");
        StorageDataDescription.Text = StorageText("settingsDataDirHint",
            "启动器自己的设置、日志与端口缓存都在这里（默认 %LOCALAPPDATA%\\LauncherVI）。"
            + "改动只写一个指针文件，需要重启启动器才生效；旧目录不会被删除，确认没问题后可自行删除。");
        StorageChangeButton.Content = StorageText("settingsDataDirChange", "更改位置…");
        StorageResetButton.Content = StorageText("settingsDataDirReset", "恢复默认位置");
        StorageOpenButton.Content = StorageText("settingsDataDirOpen", "打开目录");
        StorageCopyExistingCheck.Content = StorageText("settingsDataDirCopy", "把现有数据复制过去（默认不复制）");

        StorageCacheLabel.Text = StorageText("settingsOldCacheLabel", "旧版缓存");
        StorageCacheDescription.Text = StorageText("settingsOldCacheHint",
            "旧布局里每个版本各有一份着色器缓存（…\\ports\\<端口>\\<版本>\\home\\cache），"
            + "现在同一端口的所有版本共用一份，旧的那几份只剩占地方。只删 home\\cache 这一棵，"
            + "端口本体、配置与存档不动；当前登记版本与最新版本始终保留。");
        StorageCacheScanButton.Content = StorageText("settingsOldCacheScan", "重新检查");
        StorageCacheCleanButton.Content = StorageText("settingsOldCacheClean", "清理旧版缓存");

        AutomationProperties.SetName(StorageDataValue, StorageDataLabel.Text);
        AutomationProperties.SetName(StorageChangeButton, StorageChangeButton.Content?.ToString() ?? string.Empty);
        AutomationProperties.SetName(StorageResetButton, StorageResetButton.Content?.ToString() ?? string.Empty);
        AutomationProperties.SetName(StorageOpenButton, StorageOpenButton.Content?.ToString() ?? string.Empty);
        AutomationProperties.SetName(StorageCopyExistingCheck, StorageCopyExistingCheck.Content?.ToString() ?? string.Empty);
        AutomationProperties.SetName(StorageCacheScanButton, StorageCacheScanButton.Content?.ToString() ?? string.Empty);
        AutomationProperties.SetName(StorageCacheCleanButton, StorageCacheCleanButton.Content?.ToString() ?? string.Empty);

        RefreshStorageCard();
    }

    /// <summary>只做零 IO 的显示：当前路径、它是谁定的、以及"配置了但目录没了"那条 warning。</summary>
    internal void RefreshStorageCard()
    {
        string dir = LauncherPaths.DataDir;
        string source = LauncherPaths.Origin switch
        {
            LauncherPaths.DataDirOrigin.Environment =>
                StorageText("settingsDataDirSourceEnv", "由环境变量 LAUNCHER_VI_DATA 指定，优先级高于这里的选择"),
            LauncherPaths.DataDirOrigin.AnchorFile =>
                StorageText("settingsDataDirSourceCustom", "自定义位置（指针文件 data-root.txt）"),
            _ => StorageText("settingsDataDirSourceDefault", "默认位置"),
        };
        StorageDataValue.Text = $"{dir}   ·   {source}";

        // 环境变量压过指针文件：这时按钮点了也不会有下次启动效果，直接禁用并说明原因。
        bool lockedByEnvironment = LauncherPaths.Origin == LauncherPaths.DataDirOrigin.Environment;
        StorageChangeButton.IsEnabled = !lockedByEnvironment && !_storageBusy;
        StorageCopyExistingCheck.IsEnabled = !lockedByEnvironment && !_storageBusy;
        StorageResetButton.IsEnabled = !lockedByEnvironment && LauncherPaths.ConfiguredDataDir.Length > 0
                                       && !_storageBusy;
        StorageOpenButton.IsEnabled = Directory.Exists(dir);
        StorageCacheScanButton.IsEnabled = !_storageBusy;
        StorageCacheCleanButton.IsEnabled = !_storageBusy && _storagePlan?.HasWork == true;

        if (LauncherPaths.DataDirWarning is { Length: > 0 } warning && StorageStatusText.Text.Length == 0)
            StorageStatusText.Text = warning;
    }

    /// <summary>后台量一遍旧版缓存（真 IO），不挡切页。</summary>
    private void ScheduleStorageScan()
    {
        int generation = ++_storageScanGeneration;
        StorageCacheSummary.Text = StorageText("settingsOldCacheScanning", "正在统计旧版缓存…");
        StorageCacheList.Children.Clear();
        _ = ScanStorageCacheAsync(generation);
    }

    private async Task ScanStorageCacheAsync(int generation)
    {
        CacheCleanupPlan plan;
        try
        {
            var settings = LauncherRuntime.Settings;
            plan = await Task.Run(() => LauncherPrecompile.OldCacheCleanupPlan(settings)).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (generation == _storageScanGeneration)
                StorageCacheSummary.Text = error.Message;
            return;
        }

        if (generation != _storageScanGeneration)
            return;

        _storagePlan = plan;
        StorageCacheSummary.Text = LauncherDataCleanup.Describe(plan);
        StorageCacheCleanButton.IsEnabled = plan.HasWork && !_storageBusy;
        RenderStorageCacheRows(plan);
    }

    private void RenderStorageCacheRows(CacheCleanupPlan plan)
    {
        StorageCacheList.Children.Clear();
        if (!plan.HasWork)
            return;

        // 先列将删的（最多 8 条，剩下的报个数），再列保留的：用户得看见"会少哪些、留下哪些"。
        foreach (var item in plan.Removable.Take(8))
            StorageCacheList.Children.Add(StorageCacheRow($"{item.PortName} · {item.Version}", item.CacheDir,
                item.SizeText, deleting: true));
        if (plan.Count > 8)
            StorageCacheList.Children.Add(StorageCacheRow(string.Empty,
                string.Format(CultureInfo.CurrentCulture,
                    StorageText("settingsOldCacheMore", "……另外还有 {0} 份"), plan.Count - 8), string.Empty, false));
        foreach (var entry in plan.Kept.Take(4))
            StorageCacheList.Children.Add(StorageCacheRow($"{entry.PortName} · {entry.Version}", entry.CacheDir,
                entry.Reason, deleting: false));
    }

    private TextBlock StorageCacheRow(string title, string detail, string tail, bool deleting)
    {
        var text = new StringBuilder();
        if (title.Length > 0)
            text.Append(title).Append("  ");
        text.Append(detail);
        if (tail.Length > 0)
            text.Append("  ·  ").Append(tail);
        return new TextBlock
        {
            Text = text.ToString(),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            // 将删的那几行淡一点、保留的那几行正常字色：不用颜色区分也能一眼看出哪半是清单、哪半是"留着"。
            Foreground = (Brush)Resources[deleting ? "MutedBrush" : "TextBrush"],
        };
    }

    private async void StorageChange_Click(object sender, RoutedEventArgs args)
    {
        if (_storageBusy || XamlRoot is null)
            return;

        string? picked = await PickStorageFolderAsync();
        if (string.IsNullOrWhiteSpace(picked))
            return;

        string previous = LauncherPaths.DataDir;
        bool copyExisting = StorageCopyExistingCheck.IsChecked == true;
        _storageBusy = true;
        RefreshStorageCard();
        StorageStatusText.Text = StorageText("settingsDataDirWorking", "正在切换数据目录…");

        try
        {
            var forbidden = StorageForbiddenRoots();
            int copied = await Task.Run(() => LauncherPaths.SetDataDir(picked, copyExisting, forbidden))
                .ConfigureAwait(true);

            var message = new StringBuilder(string.Format(CultureInfo.CurrentCulture,
                StorageText("settingsDataDirChanged",
                    "已指向 {0}。需要重启启动器才生效；旧目录仍在 {1}，确认没问题后可自行删除。"),
                LauncherPaths.DataDir, previous));
            if (copyExisting)
            {
                message.Append(' ').Append(string.Format(CultureInfo.CurrentCulture,
                    StorageText("settingsDataDirCopied", "已复制 {0} 个文件（被占用的会跳过）。"), copied));
            }
            StorageStatusText.Text = message.ToString();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException
                                          or UnauthorizedAccessException or NotSupportedException)
        {
            StorageStatusText.Text = string.Format(CultureInfo.CurrentCulture,
                StorageText("settingsDataDirFailed", "改不了：{0}"), error.Message);
        }
        finally
        {
            _storageBusy = false;
            StorageCopyExistingCheck.IsChecked = false;
            RefreshStorageCard();
            ScheduleStorageScan();
        }
    }

    private async void StorageReset_Click(object sender, RoutedEventArgs args)
    {
        if (_storageBusy || XamlRoot is null)
            return;

        var theme = StorageDialogTheme();
        var dialog = LauncherDialog.Create(XamlRoot, theme,
            StorageText("settingsDataDirResetTitle", "恢复默认数据目录"),
            LauncherDialog.Text(string.Format(CultureInfo.CurrentCulture,
                StorageText("settingsDataDirResetBody",
                    "将删掉指针文件，数据目录回到默认位置：{0}。当前目录 {1} 不会被删除，"
                    + "也不会复制一份过去；重启启动器后生效。"),
                LauncherPaths.DefaultDataDir, LauncherPaths.DataDir), theme),
            primaryButtonText: StorageText("settingsDataDirResetConfirm", "恢复默认"),
            closeButtonText: StorageText("cancel", "取消"),
            defaultButton: ContentDialogButton.Close);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        bool removed = LauncherPaths.RestoreDefaultDataDir();
        StorageStatusText.Text = string.Format(CultureInfo.CurrentCulture,
            StorageText(removed ? "settingsDataDirResetDone" : "settingsDataDirResetAlreadyDefault",
                removed ? "已恢复默认位置 {0}，重启启动器后生效。" : "本来就在默认位置：{0}"),
            LauncherPaths.DataDir);
        RefreshStorageCard();
        ScheduleStorageScan();
    }

    private void StorageOpen_Click(object sender, RoutedEventArgs args) =>
        LauncherPaths.RevealInExplorer(LauncherPaths.DataDir);

    private void StorageCacheScan_Click(object sender, RoutedEventArgs args)
    {
        StorageCacheStatus.Text = string.Empty;
        ScheduleStorageScan();
    }

    private async void StorageCacheClean_Click(object sender, RoutedEventArgs args)
    {
        if (_storageBusy || XamlRoot is null)
            return;

        var settings = LauncherRuntime.Settings;
        var plan = _storagePlan;
        if (plan is null || !plan.HasWork)
        {
            StorageCacheStatus.Text = LauncherDataCleanup.Describe(plan);
            return;
        }

        var theme = StorageDialogTheme();
        var dialog = LauncherDialog.Create(XamlRoot, theme,
            StorageText("settingsOldCacheConfirmTitle", "清理旧版缓存"),
            LauncherDialog.Scroll(LauncherDialog.Text(DescribeCleanup(plan), theme), maxHeight: 320),
            primaryButtonText: StorageText("settingsOldCacheConfirmDelete", "删除这些缓存"),
            closeButtonText: StorageText("cancel", "取消"),
            defaultButton: ContentDialogButton.Close);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        _storageBusy = true;
        StorageCacheCleanButton.IsEnabled = false;
        StorageCacheStatus.Text = StorageText("settingsOldCacheWorking", "正在删除…");
        try
        {
            var outcome = await Task.Run(() => LauncherDataCleanup.Run(plan)).ConfigureAwait(true);
            var message = new StringBuilder(string.Format(CultureInfo.CurrentCulture,
                StorageText("settingsOldCacheDone", "已删除 {0} 份，释放 {1}。"),
                outcome.Deleted, outcome.FreedSizeText));
            if (outcome.Failed > 0)
            {
                message.Append(' ').Append(string.Format(CultureInfo.CurrentCulture,
                    StorageText("settingsOldCachePartial", "{0} 份没能删掉（详情见日志）。"), outcome.Failed));
            }
            StorageCacheStatus.Text = message.ToString();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or InvalidOperationException or ObjectDisposedException)
        {
            // async void：异常逃出事件处理器会立刻崩进程，必须在这里收口。
            LauncherLog.Write("settings", $"清理旧版缓存失败：{error.Message}");
            StorageCacheStatus.Text = StorageText("settingsOldCacheFailed", "清理失败，详情见日志。");
        }
        finally
        {
            _storageBusy = false;
            ScheduleStorageScan();
        }
    }

    /// <summary>确认框正文：把将删的路径、可省空间、保留哪些一次说清。</summary>
    private string DescribeCleanup(CacheCleanupPlan plan)
    {
        var body = new StringBuilder();
        body.AppendLine(string.Format(CultureInfo.CurrentCulture,
            StorageText("settingsOldCacheConfirmBody",
                "将删除 {0} 份旧版缓存，合计约 {1}。只删 home\\cache 这一棵，端口本体、配置与存档不动。"),
            plan.Count, plan.RemovableSizeText));
        body.AppendLine();
        foreach (var item in plan.Removable.Take(15))
            body.AppendLine($"{item.CacheDir}  ({item.SizeText})");
        if (plan.Count > 15)
            body.AppendLine(string.Format(CultureInfo.CurrentCulture,
                StorageText("settingsOldCacheMore", "……另外还有 {0} 份"), plan.Count - 15));
        if (plan.Kept.Count > 0)
        {
            body.AppendLine();
            body.AppendLine(StorageText("settingsOldCacheKeptHeading", "保留："));
            foreach (var entry in plan.Kept.Take(8))
                body.AppendLine($"{entry.CacheDir}  ({entry.Reason})");
        }
        return body.ToString().TrimEnd();
    }

    /// <summary>
    /// 数据目录不能落在这些目录里：安装位置（deployRoot）、游戏目录、以及从它推出来的
    /// 仓库/着色器位置。启动器会按这些目录读端口与存档，混在一起清缓存时容易伤到它们。
    /// </summary>
    private List<string> StorageForbiddenRoots()
    {
        var settings = LauncherRuntime.Settings;
        return new List<string>
        {
            settings.GameDir,
            settings.DeployRoot,
            settings.EffectivePortsDir,
            settings.EffectiveShaderDir,
        }.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<string?> PickStorageFolderAsync()
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, handle);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception error) when (error is InvalidOperationException
                                          or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException)
        {
            StorageStatusText.Text = error.Message;
            return null;
        }
    }

    private LauncherDialogTheme StorageDialogTheme() => LauncherDialogTheme.FromBrushes(
        (Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"], (Brush)Resources["TitleBrush"],
        (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"], (Brush)Resources["AccentBrush"],
        LauncherDialogTheme.RoundedFromResources());
}
