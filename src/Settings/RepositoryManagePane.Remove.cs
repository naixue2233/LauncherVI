using System.Globalization;
using System.IO;
using System.Text;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// 本地仓库的破坏性动作：卸载、切换当前版本。
/// <para>
/// 卸载顺序是刻意的：先按 <see cref="LauncherRepositoryRemoval"/> 的计划删文件，
/// 确认删干净之后才清登记（launcher-builds.json + settings.json 里的
/// Installed / LaunchProfiles / Precompile.Compiled）。文件删不掉时一个字段都不动，
/// 列表里仍然"装着"，用户能重试，也不会出现列表与磁盘对不上的状态。
/// </para>
/// </summary>
public sealed partial class RepositoryManagePane
{
    private async void Uninstall_Click(object sender, RoutedEventArgs args)
    {
        if (_busy)
            return;
        var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, _focusRepo));
        if (repository is null || XamlRoot is null)
            return;

        var settings = LauncherRuntime.Settings;
        bool deleteShaders = _deleteShaders && repository.ShaderDirectories.Count > 0;
        var theme = DialogTheme();
        var dialog = LauncherDialog.Create(XamlRoot, theme, _loc("repoManageConfirmTitle"),
            LauncherDialog.Scroll(LauncherDialog.Text(DescribeRemoval(repository, deleteShaders), theme), maxHeight: 320),
            primaryButtonText: _loc("repoManageConfirmDeleteFiles"),
            secondaryButtonText: _loc("repoManageConfirmUnregister"),
            closeButtonText: _loc("cancel"),
            defaultButton: ContentDialogButton.Close);

        var answer = await dialog.ShowAsync();
        if (answer is not (ContentDialogResult.Primary or ContentDialogResult.Secondary))
            return;

        bool deleteFiles = answer == ContentDialogResult.Primary;
        _busy = true;
        SetRemovalBusyUi(true, repository.Title, deleteFiles);
        try
        {
            var plan = LauncherRepositoryRemoval.Plan(
                repository.Repo,
                repository.Versions.SelectMany(version => version.Directories).Append(repository.PrimaryDirectory),
                repository.ShaderDirectories,
                deleteFiles,
                // 着色器缓存只在"删除文件"这一支里跟开关走；"仅移出列表"不动磁盘。
                deleteFiles && deleteShaders,
                LauncherPaths.DataDir,
                settings.GameDir);

            void ReportProgress(RepositoryRemovalProgress progress)
            {
                DispatcherQueue?.TryEnqueue(() => UpdateRemovalProgressUi(repository.Title, progress));
            }

            var outcome = await Task.Run(() =>
            {
                var result = LauncherRepositoryRemoval.Execute(plan, ReportProgress);
                if (result.Ok && deleteFiles)
                {
                    DispatcherQueue?.TryEnqueue(() => SetRemovalCleanupUi(repository.Title));
                    // 版本目录删空之后把仓库目录也收掉，重装时不会留一串空壳。
                    foreach (string folder in plan.Folders)
                        LauncherRepositoryRemoval.PruneEmptyParents(folder, settings.EffectivePortsDir);
                }
                return result;
            }).ConfigureAwait(true);

            if (!outcome.Ok)
            {
                Notice(string.Format(CultureInfo.CurrentCulture, _loc("repoManageFailed"), outcome.Error));
                Reload();
                return;
            }

            ForgetRepository(repository);
            Notice(deleteFiles
                ? string.Format(CultureInfo.CurrentCulture,
                    _loc(deleteShaders ? "repoManageDoneFilesShaders" : "repoManageDoneFiles"), repository.Title)
                : string.Format(CultureInfo.CurrentCulture, _loc("repoManageDoneUnregister"), repository.Title));
            Reload();
            RepositoryStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or InvalidOperationException or ObjectDisposedException)
        {
            // async void：删除过程中任何异常都必须收口，否则直接崩进程。
            LauncherLog.Write("repo", $"卸载 {repository.Repo} 失败：{error.Message}");
            Notice(string.Format(CultureInfo.CurrentCulture, _loc("repoManageFailed"), error.Message));
            Reload();
        }
        finally
        {
            _busy = false;
            SetRemovalBusyUi(false, repository.Title, deleteFiles);
        }
    }

    private void SetRemovalBusyUi(bool busy, string title, bool deleteFiles)
    {
        RefreshButton.IsEnabled = !busy;
        SearchBox.IsEnabled = !busy;
        List.IsEnabled = !busy;
        BackButton.IsEnabled = !busy;
        RefreshDetail();

        if (!busy)
        {
            UninstallProgressPanel.Visibility = Visibility.Collapsed;
            UninstallProgressBar.IsIndeterminate = false;
            UninstallProgressBar.Value = 0;
            return;
        }

        NoticeText.Visibility = Visibility.Collapsed;
        UninstallProgressPanel.Visibility = Visibility.Visible;
        UninstallProgressBar.IsIndeterminate = true;
        UninstallProgressBar.Value = 0;
        UninstallProgressText.Text = string.Format(CultureInfo.CurrentCulture,
            _loc(deleteFiles ? "repoManageUninstalling" : "repoManageUnregistering"), title);
    }

    private void UpdateRemovalProgressUi(string title, RepositoryRemovalProgress progress)
    {
        if (!_busy)
            return;
        if (progress.Indeterminate || progress.TotalItems <= 0)
        {
            UninstallProgressBar.IsIndeterminate = true;
            UninstallProgressText.Text = string.Format(CultureInfo.CurrentCulture, _loc("repoManageUninstalling"), title);
            return;
        }

        int percent = (int)Math.Clamp(Math.Round(100.0 * progress.CompletedItems / progress.TotalItems), 0, 100);
        UninstallProgressBar.IsIndeterminate = false;
        UninstallProgressBar.Value = percent;
        UninstallProgressText.Text = string.Format(CultureInfo.CurrentCulture,
            _loc("repoManageUninstallingProgress"), title, percent, progress.CompletedItems, progress.TotalItems);
    }

    private void SetRemovalCleanupUi(string title)
    {
        if (!_busy)
            return;
        UninstallProgressBar.IsIndeterminate = false;
        UninstallProgressBar.Value = 100;
        UninstallProgressText.Text = string.Format(CultureInfo.CurrentCulture,
            _loc("repoManageUninstallingCleanup"), title);
    }

    /// <summary>把某个已装版本设为当前版本（不动文件，只改登记与首页选择）。</summary>
    private void SwitchToVersion(LocalRepository repository, LocalVersion version)
    {
        var settings = LauncherRuntime.Settings;
        var build = LauncherInstalledBuilds.Load().FirstOrDefault(entry =>
            Same(entry.Repo, repository.Repo) && Same(entry.Version, version.Version) &&
            LauncherInstalledBuilds.Find(entry.Repo, entry.Version, entry.BuildId) is not null);
        if (build is null)
        {
            Notice(_loc("repoManageSwitchMissing"));
            Reload();
            return;
        }

        var adapter = LauncherRuntime.AdapterFor(repository.Repo);
        settings.Installed[repository.Repo] = new InstalledPort
        {
            Repo = repository.Repo,
            PortDir = build.Directory,
            Exe = build.FileName,
            Version = build.Version,
            DeployedAt = build.InstalledAt,
            SizeBytes = build.SizeBytes,
            AdapterId = adapter?.Id ?? settings.FindInstalled(repository.Repo)?.AdapterId ?? string.Empty,
            Source = "repository",
            Launch = adapter?.Launch,
            Preload = adapter?.Preload,
        };

        // 旧版本的编译完成标记不能冒充新版本；首页的选择也要指向真正装上的这个版本，
        // 否则启动按钮会停在上一个版本上显示「切换版本」。
        settings.ForgetShaderCompiled(repository.Repo);
        settings.Ui.SelectedRepo = repository.Repo;
        settings.Ui.SelectedVersion = build.Version;
        LauncherSettingsStore.Save(settings);

        Notice(string.Format(CultureInfo.CurrentCulture, _loc("repoManageSwitchDone"),
            DescribeVersion(build.Version, BuiltAtOf(_catalog?.Find(repository.Repo), build.Version))));
        Reload();
        RepositoryStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 清登记：构建记录、端口登记、启动配置、编译完成标记，以及首页记着的版本名。
    /// 这些都在文件删除成功之后才跑，所以任何一步失败都不会留下"半卸载"的界面状态。
    /// </summary>
    private static void ForgetRepository(LocalRepository repository)
    {
        var settings = LauncherRuntime.Settings;
        foreach (var version in repository.Versions)
        {
            foreach (string buildId in version.Builds)
                LauncherInstalledBuilds.Forget(repository.Repo, version.Version, buildId);
        }

        // 端口登记 + SeenVersions
        settings.UnmarkInstalled(repository.Repo);
        // 该仓库的启动配置（version.json 里 settings[] 的用户选择）
        settings.ClearLaunchProfile(repository.Repo);
        // 着色器编译完成标记（仓库一整条）
        settings.ForgetShaderCompiled(repository.Repo);
        // 首页记着的版本已经不存在了，清掉它；仓库名留着，按钮回到「一键部署」而不是「切换版本」。
        if (Same(settings.Ui.SelectedRepo, repository.Repo))
            settings.Ui.SelectedVersion = string.Empty;
        LauncherSettingsStore.Save(settings);
    }

    /// <summary>确认框正文：列出这次会动哪些目录、着色器缓存删不删。</summary>
    private string DescribeRemoval(LocalRepository repository, bool deleteShaders)
    {
        var body = new StringBuilder();
        body.AppendLine(string.Format(CultureInfo.CurrentCulture, _loc("repoManageConfirmBody"), repository.Title));
        body.AppendLine();
        body.AppendLine(_loc("repoManageConfirmInstall"));
        // 装了两个版本时两行都列出来：用户得知道这次会一起删掉哪些目录。
        var directories = repository.Versions
            .SelectMany(version => version.Directories)
            .Append(repository.PrimaryDirectory)
            .Where(directory => directory.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (directories.Count == 0)
            body.AppendLine(_loc("repoManageFolderUnknown"));
        else
            foreach (string directory in directories)
                body.AppendLine(directory);
        if (repository.ShaderDirectories.Count > 0)
        {
            body.AppendLine();
            body.AppendLine(_loc("repoManageConfirmShaders"));
            foreach (string folder in repository.ShaderDirectories)
                body.AppendLine(folder);
            body.AppendLine(deleteShaders
                ? _loc("repoManageConfirmShadersDelete")
                : _loc("repoManageConfirmShadersKeep"));
        }
        body.AppendLine();
        body.Append(_loc("repoManageConfirmFooter"));
        return body.ToString();
    }

    private LauncherDialogTheme DialogTheme() =>
        LauncherDialogTheme.FromBrushes(_cardBrush, _lineBrush, _textBrush, _textBrush, _mutedBrush, _accentBrush,
            _rounded);
}
