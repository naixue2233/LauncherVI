using System.Globalization;
using Microsoft.UI.Xaml.Media;
using LauncherVI.Engine;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private UpdateFeedClient? _updateFeed;
    private UpdateRelease? _availableUpdate;
    private string? _verifiedUpdatePackage;
    // 上一次检查拿到的 release 日志（markdown 原文）：弹窗和设置页共用，不重复抓取。
    private string? _availableUpdateNotes;
    private CancellationTokenSource? _updateAction;
    private bool _updateDialogOpen;

    private void InitializeUpdateSupport()
    {
        _ = ReclaimPreviousUpdateFilesAsync(_lifetime.Token);
#if DEBUG
        // 只有 Debug 构建才有这个演示入口（见 MainWindow.UpdateDemo.cs）。
        _ = RunUpdateDialogDemoIfRequestedAsync();
#endif
        try
        {
            if (!UpdateTrustConfiguration.Compiled.IsConfigured)
            {
                LauncherLog.Write("update", "内置更新信任材料为空（IsConfigured=false），更新页按「未配置」处理");
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.NotConfigured));
                return;
            }

            UpdateTrustConfiguration trust = UpdateTrustConfiguration.Compiled;
            LauncherLog.Write("update", $"更新信任材料已载入：channel={trust.Channel} feeds={trust.FeedUris.Count} [{string.Join(", ", trust.FeedUris.Select(uri => uri.Host))}]");
            _updateFeed = new UpdateFeedClient();
            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Idle, SourceConfigured: true));
            if (LauncherRuntime.Settings.Updates.AutoCheck)
                _ = ScheduleStartupUpdateCheckAsync();
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or CryptographicException)
        {
            LauncherLog.Write("update", $"更新信任材料载入失败：{error.Message}");
            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Failed));
        }
    }

    /// <summary>
    /// 启动后延迟几秒静默检查一次：失败不打扰用户，只有在真的发现新版本（且没被「稍后」忽略）时才弹窗。
    /// </summary>
    private async Task ScheduleStartupUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8), _lifetime.Token).ConfigureAwait(true);
            if (_closed || _updateAction is not null)
                return;
            await CheckForUpdatesAsync(interactive: false).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private static async Task ReclaimPreviousUpdateFilesAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Do not contend with the health handshake or make startup wait on disk I/O.
            await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
            UpdateHelperLauncher.CleanupPreviousRuns();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void DisposeUpdateSupport()
    {
        _updateAction?.Cancel();
        _updateAction?.Dispose();
        _updateAction = null;
        _updateFeed?.Dispose();
        _updateFeed = null;
    }

    private async void UpdateCheckRequested(object? sender, EventArgs args) =>
        await CheckForUpdatesAsync(interactive: true).ConfigureAwait(true);

    /// <summary>
    /// 检查更新。手动（设置页按钮）会把失败原因说清楚；静默检查只在发现新版本时弹窗。
    /// 被「稍后」忽略的版本不会在静默检查里弹，但手动检查仍然弹。
    /// </summary>
    private async Task CheckForUpdatesAsync(bool interactive)
    {
        if (_closed || _updateAction is not null)
            return;

        if (_updateFeed is null || !UpdateTrustConfiguration.Compiled.IsConfigured)
        {
            if (interactive)
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.NotConfigured));
            return;
        }

        string? previousSkip = LauncherRuntime.Settings.Updates.SkippedTag;
        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _updateAction = action;
        _availableUpdate = null;
        _availableUpdateNotes = null;
        _verifiedUpdatePackage = null;
        UpdateUiActivity resultActivity = UpdateUiActivity.UpToDate;
        PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Checking, IsWorking: true, SourceConfigured: true));
        try
        {
            using var feed = CreateUpdateOperationClient();
            UpdateRelease? release = await feed.CheckAsync(LauncherBuildInfo.Version, action.Token);
            if (_closed || action.IsCancellationRequested)
                return;

            _availableUpdate = release;
            if (release is null)
            {
                resultActivity = UpdateUiActivity.UpToDate;
                LauncherLog.Write("update", $"检查更新：签名清单验签通过，本机 {LauncherBuildInfo.Version} 已是最新");
                return;
            }

            resultActivity = UpdateUiActivity.Available;
            LauncherLog.Write("update", $"检查更新：发现新版本 {release.Version}（feed={release.FeedUri.Host}）");
            // 日志只抓一次：设置页的预览和弹窗的富文本都用这一份。
            _availableUpdateNotes = await FetchUpdateNotesAsync(release.Version, action.Token).ConfigureAwait(true);
            if (_closed || action.IsCancellationRequested)
                return;

            bool skipped = !interactive
                           && string.Equals(previousSkip, release.Version, StringComparison.OrdinalIgnoreCase);
            if (!skipped)
                await ShowUpdateDialogAsync(release.Version, action, _availableUpdateNotes).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or InvalidDataException or System.Security.Cryptography.CryptographicException or JsonException or ArgumentException)
        {
            LauncherLog.Write("update", $"检查更新失败：{error.Message}");
            if (!_closed && interactive)
            {
                resultActivity = UpdateUiActivity.Failed;
                ShowLauncherNotice(_text.Get("updates"), _text.Get("updateFailed"));
            }
        }
        finally
        {
            if (ReferenceEquals(_updateAction, action))
            {
                _updateAction = null;
                if (!_closed)
                    PublishUpdateState(new UpdateUiSnapshot(resultActivity,
                        _availableUpdate?.Version, CanInstall: _availableUpdate is not null,
                        SourceConfigured: UpdateTrustConfiguration.Compiled.IsConfigured));
            }
        }
    }

    /// <summary>
    /// 发现新版本时的弹窗：标题带版本号，正文是可滚动的更新日志，
    /// 「立即安装」走现有下载 + 校验 + helper 流程，「稍后」把这个版本记进 SkippedTag。
    /// </summary>
    /// <summary>
    /// 发现新版本时的弹窗：大标题「更新」，第二行「当前版本 → 新版本」，
    /// 第三行只读富文本（Markdown 渲染，可滚动翻页），下面是
    /// 「立即安装 / 稍后 / 该版本不再提醒」。只有「该版本不再提醒」会写 SkippedTag。
    /// </summary>
    /// <summary>
    /// 发现新版本时的弹窗：大标题「更新」，第二行「当前版本 → 新版本」，
    /// 第三行只读富文本（Markdown 渲染，可滚动翻页），下面是
    /// 「立即安装 / 稍后 / 该版本不再提醒」。
    /// 点「立即安装」后弹窗不关闭：正文盖一层进度遮罩，主按钮变成「(33%) 正在下载」，
    /// 右侧只剩一个小的「取消」；取消后停止下载并恢复三个按钮。
    /// </summary>
    private async Task ShowUpdateDialogAsync(string version, CancellationTokenSource action, string? notesOverride = null)
    {
        if (_closed || _updateDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return;

        string notes = notesOverride ?? await FetchUpdateNotesAsync(version, action.Token).ConfigureAwait(true) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(notes))
            notes = _text.Get("updateDialogNotesUnavailable");
        if (_closed || action.IsCancellationRequested)
            return;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.Rounded);

        var versionLine = new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture, _text.Get("updateDialogVersionsFormat"),
                LauncherBuildInfo.DisplayVersion, version),
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = new SolidColorBrush(theme.Muted),
            TextWrapping = TextWrapping.Wrap,
        };

        ScrollViewer body = LauncherDialog.Scroll(
            LauncherDialog.Text(LauncherMarkdown.ToPlainText(notes), theme), maxHeight: 320);

        var progressText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(theme.Text),
        };
        var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, IsIndeterminate = true, Width = 220 };
        var progressStack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        progressStack.Children.Add(progressText);
        progressStack.Children.Add(progressBar);

        // 遮罩盖在日志正文上：半透明同色底 + 居中的进度，下载期间正文不再可读。
        var overlay = new Grid
        {
            Background = new SolidColorBrush(theme.Surface) { Opacity = 0.92 },
            Visibility = Visibility.Collapsed,
        };
        overlay.Children.Add(progressStack);

        var host = new Grid();
        host.Children.Add(body);
        host.Children.Add(overlay);

        var content = new StackPanel { Spacing = 4 };
        content.Children.Add(versionLine);
        content.Children.Add(host);

        var dialog = LauncherDialog.Create(xamlRoot, theme, _text.Get("updateDialogHeading"), content,
            primaryButtonText: _text.Get("updateDialogInstall"),
            secondaryButtonText: _text.Get("updateDialogLater"),
            closeButtonText: _text.Get("updateDialogIgnore"),
            defaultButton: ContentDialogButton.Primary);
        // Esc / 「稍后」「忽略」「取消」都只是把这次更新提示推掉，算返回手势；
        // 「立即安装」是提交，不接音效。
        AttachDialogBackSound(dialog);

        CancellationTokenSource? download = null;
        bool installing = false;

        void ShowIdleState()
        {
            installing = false;
            overlay.Visibility = Visibility.Collapsed;
            progressBar.IsIndeterminate = true;
            progressText.Text = string.Empty;
            dialog.PrimaryButtonText = _text.Get("updateDialogInstall");
            dialog.SecondaryButtonText = _text.Get("updateDialogLater");
            dialog.CloseButtonText = _text.Get("updateDialogIgnore");
            dialog.IsPrimaryButtonEnabled = true;
            dialog.IsSecondaryButtonEnabled = true;
        }

        async Task StartDownloadAsync()
        {
            if (installing || _availableUpdate is not { } release)
                return;

            installing = true;
            download = CancellationTokenSource.CreateLinkedTokenSource(action.Token);
            overlay.Visibility = Visibility.Visible;
            progressBar.IsIndeterminate = true;
            progressText.Text = string.Format(CultureInfo.CurrentCulture,
                _text.Get("updateDialogDownloadingFormat"), 0);
            dialog.PrimaryButtonText = string.Format(CultureInfo.CurrentCulture,
                _text.Get("updateDialogDownloadingFormat"), 0);
            dialog.SecondaryButtonText = string.Empty;
            dialog.CloseButtonText = _text.Get("updateDialogCancel");
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = false;

            void Report(double percent)
            {
                int whole = (int)Math.Clamp(percent, 0, 100);
                string caption = string.Format(CultureInfo.CurrentCulture,
                    _text.Get("updateDialogDownloadingFormat"), whole);
                progressBar.IsIndeterminate = false;
                progressBar.Value = whole;
                progressText.Text = caption;
                dialog.PrimaryButtonText = caption;
            }

            try
            {
                EnsureUpdateRuntimeMatches(release);
                using var feed = CreateUpdateOperationClient();
                _verifiedUpdatePackage = await feed.DownloadVerifiedAsync(release, UpdateStagingDirectory(),
                    download.Token, (received, total) =>
                    {
                        if (total > 0)
                            Report(received * 100d / total);
                    }).ConfigureAwait(true);
                if (_closed)
                    return;

                progressText.Text = _text.Get("updateDialogStartingHelper");
                EnsureUpdateDataOutsideInstallation();
                await UpdateHelperLauncher.LaunchAsync(release, _verifiedUpdatePackage,
                    LauncherBuildInfo.Version, download.Token).ConfigureAwait(true);
                download.Dispose();
                download = null;
                _updateAction = null;
                dialog.Hide();
                Close();
                return;
            }
            catch (UpdateRuntimeChangedException error)
            {
                // 自更新 zip 不带运行时：这次发版的运行时和本机装的不一样，只能走安装包。
                LauncherLog.Write("update", $"更新需要重新安装（本机 {error.Installed} / 清单 {error.Required}）");
                ShowLauncherNotice(_text.Get("updates"), _text.Get("updateRequiresReinstall"));
            }
            catch (OperationCanceledException)
            {
                // 用户点了取消：回到三个按钮，弹窗不关。
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                or InvalidDataException or System.Security.Cryptography.CryptographicException or JsonException
                or ArgumentException or UnauthorizedAccessException or SecurityException or Win32Exception)
            {
                LauncherLog.Write("update", $"更新下载失败：{error.Message}");
                ShowLauncherNotice(_text.Get("updates"), _text.Get("updateFailed") + "\n" + error.Message);
            }
            finally
            {
                download?.Dispose();
                download = null;
                ShowIdleState();
            }
        }

        dialog.PrimaryButtonClick += async (sender, args) =>
        {
            if (!installing)
            {
                args.Cancel = true;
                await StartDownloadAsync();
            }
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            if (installing)
                args.Cancel = true;
        };
        dialog.CloseButtonClick += (_, args) =>
        {
            if (installing)
            {
                args.Cancel = true;
                download?.Cancel();
                return;
            }
            LauncherRuntime.Settings.Updates.SkippedTag = version;
            LauncherRuntime.Save();
        };

        _updateDialogOpen = true;
        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write("update", $"更新弹窗失败：{error.Message}");
            return;
        }
        finally
        {
            _updateDialogOpen = false;
            download?.Dispose();
            download = null;
            LaunchButton.Focus(FocusState.Keyboard);
        }

        if (result == ContentDialogResult.Primary)
            LauncherRuntime.Settings.Updates.SkippedTag = string.Empty;
    }



    /// <summary>
    /// 自更新 zip 不带运行时：下载之前先确认这台的运行时就是清单假设的那份。
    /// 对不上的话下面会抛 <see cref="UpdateRuntimeChangedException"/>，UI 提示走安装包。
    /// </summary>
    private static void EnsureUpdateRuntimeMatches(UpdateRelease release)
    {
        string installed = UpdateRuntimeIdentity.Capture(AppContext.BaseDirectory);
        if (!UpdateRuntimeIdentity.Matches(installed, release.Runtime))
            throw new UpdateRuntimeChangedException(installed, release.Runtime);
    }

    /// <summary>取某个版本的 release notes 原文；取不到返回 null（没有日志不该挡住更新）。</summary>
    private async Task<string?> FetchUpdateNotesAsync(string version, CancellationToken cancellation)
    {
        string repo = LauncherRuntime.Settings.Updates.NotesRepo;
        return await UpdateNotesClient.FetchAsync(version, repo, cancellation).ConfigureAwait(true);
    }

    private async void UpdateInstallRequested(object? sender, EventArgs args)
    {
        if (_closed || _updateAction is not null || _updateFeed is null || _availableUpdate is null)
            return;
        await InstallReleaseAsync(_availableUpdate).ConfigureAwait(true);
    }

    private async Task InstallReleaseAsync(UpdateRelease release)
    {
        if (_closed || _updateAction is not null || _updateFeed is null)
            return;

        // 用户主动安装（含面板里的「仍然安装」）：把「该版本不再提醒」一并清掉。
        if (string.Equals(LauncherRuntime.Settings.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase))
        {
            LauncherRuntime.Settings.Updates.SkippedTag = string.Empty;
            LauncherRuntime.Save();
        }

        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _updateAction = action;
        bool installFailed = false;
        PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Downloading, release.Version,
            IsWorking: true, SourceConfigured: true));
        try
        {
            EnsureUpdateRuntimeMatches(release);
            using var feed = CreateUpdateOperationClient();
            _verifiedUpdatePackage = await feed.DownloadVerifiedAsync(release, UpdateStagingDirectory(), action.Token,
                (received, total) =>
                {
                    if (_closed || action.IsCancellationRequested || total <= 0)
                        return;
                    double percent = Math.Clamp(received * 100d / total, 0, 100);
                    PreferencesPane.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!_closed && !action.IsCancellationRequested && ReferenceEquals(_updateAction, action))
                            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Downloading, release.Version,
                                percent, IsWorking: true, SourceConfigured: true));
                    });
                });
            if (_closed || action.IsCancellationRequested)
                return;

            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.StartingHelper, release.Version,
                IsWorking: true, SourceConfigured: true));
            EnsureUpdateDataOutsideInstallation();
            await UpdateHelperLauncher.LaunchAsync(release, _verifiedUpdatePackage, LauncherBuildInfo.Version, action.Token);
            _updateAction = null;
            Close();
        }
        catch (UpdateRuntimeChangedException error)
        {
            if (!_closed)
            {
                installFailed = true;
                // 自更新 zip 不带运行时：这次发版的运行时和本机装的不一样，只能走安装包。
                LauncherLog.Write("update", $"更新需要重新安装（本机 {error.Installed} / 清单 {error.Required}）");
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Failed, release.Version,
                    CanInstall: true, SourceConfigured: true));
                await ShowErrorDialogAsync(_text.Get("updates"), _text.Get("updateRequiresReinstall"))
                    .ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or InvalidDataException or System.Security.Cryptography.CryptographicException or JsonException
            or ArgumentException or UnauthorizedAccessException or SecurityException or Win32Exception)
        {
            if (!_closed)
            {
                installFailed = true;
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Failed, release.Version,
                    CanInstall: true, SourceConfigured: true));
                await ShowErrorDialogAsync(_text.Get("updates"), _text.Get("updateFailed") + "\n" + error.Message)
                    .ConfigureAwait(true);
            }
        }
        finally
        {
            if (ReferenceEquals(_updateAction, action))
                _updateAction = null;
            if (!_closed && _updateAction is null && _availableUpdate is not null)
                PublishUpdateState(new UpdateUiSnapshot(installFailed ? UpdateUiActivity.Failed : UpdateUiActivity.Available,
                    _availableUpdate.Version, CanInstall: true, SourceConfigured: true));
        }
    }

    /// <summary>
    /// 快照发出去之前补两样只读上下文：release 日志与「该版本不再提醒」的版本号。
    /// 设置页的更新面板靠它们显示日志预览与「已忽略 + 仍然安装」。
    /// </summary>
    private void PublishUpdateState(UpdateUiSnapshot snapshot)
    {
        string? notes = _availableUpdateNotes;
        string? skipped = LauncherRuntime.Settings.Updates.SkippedTag;
#if DEBUG
        notes = _demoUpdateNotes ?? notes;
        skipped = _demoSkippedTag ?? skipped;
#endif
        PreferencesPane.SetUpdateSnapshot(snapshot with { Notes = notes, SkippedTag = skipped },
            key => _text.Get(key));
    }

    private static UpdateFeedClient CreateUpdateOperationClient() =>
        new(LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.Download));

    private static void EnsureUpdateDataOutsideInstallation()
    {
        LauncherPaths.EnsureDataOutsideInstallation(LauncherPaths.DataDir);
        var settings = LauncherRuntime.Settings;
        foreach (string path in new[] { settings.GameDir, settings.DeployRoot, settings.ShaderRoot, settings.Saves.Dir, settings.Saves.BackupDir }
                     .Concat(settings.Installed.Values.Select(port => port.PortDir)))
        {
            if (Path.IsPathFullyQualified(path))
                LauncherPaths.EnsureDataOutsideInstallation(path);
        }
    }

    private static string UpdateStagingDirectory()
    {
        EnsureUpdateDataOutsideInstallation();
        string? configured = Environment.GetEnvironmentVariable("LAUNCHER_UPDATE_DATA_DIR");
        string root = configured is not null && Path.IsPathFullyQualified(configured)
            ? Path.GetFullPath(configured)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ramirinko", "LauncherVI", "Updates");
        string staging = Path.Combine(root, "staging");
        EnsureUpdatePath(staging);
        Directory.CreateDirectory(staging);
        EnsureUpdatePath(staging);
        return staging;
    }

    private static void EnsureUpdatePath(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (!Directory.Exists(current) && !File.Exists(current))
                continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Update staging cannot use a reparse point.");
        }
    }

    private async Task ReportUpdateHealthIfRequestedAsync()
    {
        try
        {
            string[] arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
            await UpdateHealthReporter.ReportIfRequestedAsync(arguments, _lifetime.Token);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException or ArgumentException)
        {
            Trace.TraceError("Update health handshake failed: {0}", error.GetType().Name);
        }
    }
}
