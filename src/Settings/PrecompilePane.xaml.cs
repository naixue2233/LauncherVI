using System.Globalization;
using System.IO;
using System.Net.Http;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>
/// Precompile settings：运行端口自带的着色器 / 管线预热，并查看它启动的任务。
/// 缓存位置与清理策略已经合并到「目录」页，这里只显示缓存路径，避免两处各配一份。
/// </summary>
public sealed partial class PrecompilePane : UserControl
{
    private Storyboard? _entranceStoryboard;

    private static readonly (string Key, string Value)[] Modes = LauncherOptionSets.PrecompileModes;

    private Func<string, string> _loc = key => key;
    private string _locale = "zh-CN";
    private bool _loading = true;
    private LauncherJob? _job;
    private CancellationTokenSource? _cancellation;
    private RepositoryCatalog? _catalog;
    private bool _fetchingCatalog;

    public PrecompilePane()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _loc = text.Get;
        _locale = text.Language switch
        {
            "zh-Hant" => "zh-TW",
            "en" => "en",
            "ja" => "ja",
            _ => "zh-CN",
        };
        ModeTitle.Text = _loc("precompileModeTitle");
        ModeHint.Text = _loc("precompileModeHint");
        ModeLabel.Text = _loc("precompileModeLabel");
        JobsLabel.Text = _loc("precompileJobsLabel");
        RunTitle.Text = _loc("precompileRunTitle");
        RunHint.Text = _loc("precompileRunHint");
        RunButton.Content = _loc("precompileRun");
        ArgsTitle.Text = _loc("precompileArgsTitle");
        ArgsHint.Text = _loc("precompileArgsHint");
        FillSelectors();
        Refresh();
    }

    private void FillSelectors()
    {
        _loading = true;
        ModeSelector.Items.Clear();
        foreach (var (key, value) in Modes)
            ModeSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        _loading = false;
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        ((SolidColorBrush)Resources["PaneCardBrush"]).Color = ((SolidColorBrush)surface).Color;
        ((SolidColorBrush)Resources["PaneLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["PaneTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["PaneMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["PaneAccentBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["PaneAccentSoftBrush"]).Color = ((SolidColorBrush)accentSoft).Color;
    }

    internal Control[] FocusStops()
    {
        Control[] stops = [OnLaunchToggle, ModeSelector, JobsBox, RunButton, ArgsBox];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = LauncherRuntime.Settings;
        var precompile = settings.Precompile;
        _loading = true;
        OnLaunchToggle.IsOn = precompile.OnLaunch;
        SelectByValue(ModeSelector, precompile.Mode);
        JobsBox.Value = precompile.Jobs;
        ArgsBox.Text = string.Join(Environment.NewLine, precompile.ExtraArgs);
        _loading = false;
        string repo = settings.Ui.SelectedRepo;
        string cachePath = repo.Length > 0 && repo != LauncherLocalRepository.Id
            ? LauncherPrecompile.PortCacheDir(settings, repo)
            : LauncherPrecompile.ResolveCacheDir(settings);
        CacheLocationHint.Text = $"{_loc("gameDirShaderLabel")} · {cachePath}";
        UpdateSupport();
    }

    private static void SelectByValue(ComboBox selector, string value)
    {
        for (int index = 0; index < selector.Items.Count; index += 1)
        {
            if (selector.Items[index] is ComboBoxItem item && item.Tag is string tag
                && string.Equals(tag, value, StringComparison.OrdinalIgnoreCase))
            {
                selector.SelectedIndex = index;
                return;
            }
        }
        selector.SelectedIndex = 0;
    }

    private async Task EnsureCatalogAsync()
    {
        if (_fetchingCatalog || _catalog is not null)
            return;
        _catalog = LauncherRuntime.RepositoryCatalog;
        if (_catalog is not null)
        {
            UpdateSupport();
            return;
        }

        _fetchingCatalog = true;
        try
        {
            var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
            _catalog = await downloader.FetchCatalogAsync(CancellationToken.None).ConfigureAwait(true);
            LauncherRuntime.RepositoryCatalog = _catalog;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            LauncherLog.Write("precompile", $"读取仓库目录失败：{error.Message}");
        }
        finally
        {
            _fetchingCatalog = false;
        }
        UpdateSupport();
    }

    private static InstalledPort? ResolveInstalled(LauncherSettings settings, string repo, LauncherAdapter? adapter)
    {
        var installed = LauncherRuntime.InstalledFor(repo);
        if (installed is not null)
            return installed;

        // 兼容仅写入 launcher-builds.json 的下载记录。
        var builds = LauncherInstalledBuilds.Load()
            .Where(entry => string.Equals(entry.Repo, repo, StringComparison.OrdinalIgnoreCase)
                            && Directory.Exists(entry.Directory))
            .ToList();
        if (builds.Count == 0)
            return null;

        string wanted = settings.Ui.SelectedVersion;
        var picked = (wanted.Length > 0
                ? builds.FirstOrDefault(entry => string.Equals(entry.Version, wanted, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? builds[^1];

        return new InstalledPort
        {
            Repo = picked.Repo,
            PortDir = picked.Directory,
            Exe = picked.FileName,
            Version = picked.Version,
            DeployedAt = picked.InstalledAt,
            SizeBytes = picked.SizeBytes,
            AdapterId = adapter?.Id ?? string.Empty,
            Source = "repository",
            Launch = adapter?.Launch,
            Preload = adapter?.Preload,
        };
    }

    private RepositoryVersion? ResolveContractVersion(LauncherSettings settings, string repo, InstalledPort? installed,
        out RepositoryRecord? record)
    {
        _catalog = LauncherRuntime.RepositoryCatalog ?? _catalog;
        record = _catalog?.Find(repo);
        if (record is null)
            return null;

        string targetVersion = installed?.Version is { Length: > 0 } installedVer
            ? installedVer
            : settings.Ui.SelectedVersion;
        RepositoryVersion? match = targetVersion.Length > 0
            ? record.Versions.FirstOrDefault(item => string.Equals(item.Name, targetVersion, StringComparison.OrdinalIgnoreCase))
            : null;
        return match ?? record.Versions.FirstOrDefault();
    }

    private void UpdateSupport()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (string.IsNullOrWhiteSpace(repo))
        {
            SupportStatus.Text = _loc("precompileNoRepo");
            RunButton.IsEnabled = false;
            return;
        }

        if (repo == LauncherLocalRepository.Id)
        {
            SupportStatus.Text = _loc("precompileLocalUnsupported");
            RunButton.IsEnabled = false;
            return;
        }

        var adapter = LauncherRuntime.AdapterFor(repo);
        var installed = ResolveInstalled(settings, repo, adapter);
        var contractVersion = ResolveContractVersion(settings, repo, installed, out var record);
        string displayName = record?.Title(_locale) ?? adapter?.Title ?? repo;

        bool contractSupported = contractVersion is { ShaderCache: { Supported: true, Precompile: not null } };
        bool contractExplicitUnsupported = contractVersion is not null && !contractVersion.ShaderCache.Supported;
        var adapterSupport = adapter is not null
            ? LauncherPrecompile.Support(adapter)
            : (Supported: false, Reason: string.Empty);
        bool supported = contractSupported || adapterSupport.Supported;

        if (!supported)
        {
            if (_catalog is null && !contractExplicitUnsupported)
            {
                SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileChecking"), displayName);
                RunButton.IsEnabled = false;
                _ = EnsureCatalogAsync();
                return;
            }

            SupportStatus.Text = adapter is not null && adapterSupport.Reason.Length > 0
                ? adapterSupport.Reason
                : string.Format(CultureInfo.CurrentCulture, _loc("precompileUnsupported"), displayName);
            RunButton.IsEnabled = false;
            return;
        }

        if (installed is null)
        {
            SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileNotInstalled"), displayName);
            RunButton.IsEnabled = false;
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.GameDir))
        {
            SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileNeedGameDir"), displayName);
            RunButton.IsEnabled = false;
            return;
        }

        SupportStatus.Text = string.Format(CultureInfo.CurrentCulture, _loc("precompileSupported"), displayName);
        RunButton.IsEnabled = _job is null;
    }

    private void OnLaunch_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Precompile.OnLaunch = OnLaunchToggle.IsOn;
        LauncherRuntime.Save();
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (ModeSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            LauncherRuntime.Settings.Precompile.Mode = tag;
        LauncherRuntime.Save();
    }

    private void Jobs_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue))
            return;
        LauncherRuntime.Settings.Precompile.Jobs = (int)Math.Clamp(args.NewValue, 0, 128);
        LauncherRuntime.Save();
    }

    private void Args_LostFocus(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Precompile.ExtraArgs = (ArgsBox.Text ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        LauncherRuntime.Save();
    }

    private async void Run_Click(object sender, RoutedEventArgs args)
    {
        if (_job is not null)
            return;

        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (string.IsNullOrWhiteSpace(repo) || repo == LauncherLocalRepository.Id)
            return;

        var adapter = LauncherRuntime.AdapterFor(repo);
        var installed = ResolveInstalled(settings, repo, adapter);
        var contractVersion = ResolveContractVersion(settings, repo, installed, out _);
        if (installed is null)
            return;

        PrecompilePlan? contractPlan = null;
        string contractError = string.Empty;
        if (contractVersion is { ShaderCache: { Supported: true, Precompile: not null } })
        {
            var context = LauncherLaunch.BuildContractContext(installed, settings, contractVersion);
            contractPlan = LauncherVersionContract.BuildPrecompilePlan(contractVersion, context, out contractError);
            if (contractPlan is not null)
            {
                foreach (string extra in settings.Precompile.ExtraArgs)
                {
                    string filled = LauncherVersionContract.Expand(extra, context);
                    if (filled.Length > 0)
                        contractPlan.Args.Add(filled);
                }
            }
        }

        if (contractPlan is null && (adapter is null || !LauncherPrecompile.Support(adapter).Supported))
        {
            if (contractError.Length > 0)
                RunStatus.Text = contractError;
            return;
        }

        _cancellation = new CancellationTokenSource();
        _job = LauncherRuntime.Jobs.Start("precompile", repo);
        RunButton.IsEnabled = false;
        RunProgress.Visibility = Visibility.Visible;
        RunProgress.Value = 0;
        RunStatus.Text = _loc("precompileRunning");

        var job = _job;
        job.Changed += changed => DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_job, changed))
                return;
            var progress = changed.Snapshot().Progress;
            RunProgress.Value = Math.Clamp(progress.Percent, 0, 100);
            string detail = progress.Detail.Length > 0 ? progress.Detail : progress.Phase;
            RunStatus.Text = detail.Length > 0 ? $"{progress.Percent}% · {detail}" : _loc("precompileRunning");
        });

        bool completed = false;
        try
        {
            var (ok, error, cacheDir, exitCode) = contractPlan is not null
                ? await LauncherPrecompile.RunPlanAsync(job, contractPlan, _cancellation.Token,
                    progress: null, showConsole: settings.Ui.LogMode).ConfigureAwait(true)
                : await LauncherPrecompile.RunAsync(job, adapter!, settings, installed,
                    LauncherRuntime.GameExePath(), _cancellation.Token,
                    progress: null, showConsole: settings.Ui.LogMode).ConfigureAwait(true);
            // 面板上没有日志页，但失败排查全靠这一行：写进日志文件，别只留在界面上。
            LauncherLog.Write("precompile", $"预编译进程退出码 {exitCode.ToString(CultureInfo.InvariantCulture)}（缓存 {cacheDir}）");
            completed = ok;
            if (ReferenceEquals(_job, job))
            {
                RunStatus.Text = ok ? string.Format(_loc("precompileDone"), cacheDir) : error;
                RunProgress.Value = ok ? 100 : 0;
            }
            if (ok)
            {
                settings.MarkShaderCompiled(repo, installed.Version);
                settings.Stats.LastPrecompileAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                LauncherRuntime.Save();
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_job, job))
                RunStatus.Text = _loc("precompileCancelled");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (ReferenceEquals(_job, job))
                RunStatus.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_job, job))
            {
                // 取消路径下 Cancel() 已把状态置为 Cancelled，Finish() 会静默返回；
                // 这里按真实结果收尾，避免任务状态与界面提示不一致。
                job.Finish(completed ? LauncherJobState.Done : LauncherJobState.Failed);
                _job = null;
                _cancellation?.Dispose();
                _cancellation = null;
                RunProgress.Visibility = Visibility.Collapsed;
                UpdateSupport();
            }
        }
    }

    internal void CancelPendingRun() => _cancellation?.Cancel();

    internal void AnimateEntrance(bool reduceMotion)
    {
        _entranceStoryboard?.Stop();
        _entranceStoryboard = null;
        if (reduceMotion)
        {
            PaneBody.Opacity = 1;
            PaneMotion.Y = 0;
            return;
        }

        PaneBody.Opacity = 0;
        PaneMotion.Y = 8;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(230),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, PaneBody);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(290),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(move, PaneMotion);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        _entranceStoryboard = storyboard;
        storyboard.Begin();
    }
}
