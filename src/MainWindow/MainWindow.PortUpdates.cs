using System.IO;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// Port update lifecycle: the automatic check that runs shortly after startup,
/// the periodic recheck driven by the settings interval, the manual check, and
/// applying one or all pending updates.
///
/// Mirrors the source launcher's cloud-control behaviour: adopted (locally built
/// or hand-copied) ports are never part of cloud updates, and silent update only
/// redeploys in the background without stealing focus or interrupting the user.
/// </summary>
public sealed partial class MainWindow
{
    private const int PortUpdateStartupDelayMs = 4000;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _portUpdateTimer;
    private CancellationTokenSource? _portUpdateAction;
    private bool _portUpdateRunning;

    private void InitializePortUpdates()
    {
        PreferencesPane.PortUpdateCheckRequested += PortUpdateCheckRequested;
        PreferencesPane.PortUpdateApplyAllRequested += PortUpdateApplyAllRequested;
        PreferencesPane.PortUpdateApplyRequested += PortUpdateApplyOne;
        PreferencesPane.PortAutoCheckChanged += PortAutoCheckChanged;
        PreferencesPane.PortAutoApplyChanged += PortAutoApplyChanged;
        PreferencesPane.PortIntervalChanged += PortIntervalChanged;

        RefreshPortUpdatePanel();
        ArmPortUpdateTimer();

        // The first automatic check waits so startup never competes with network I/O.
        if (LauncherRuntime.Settings.Updates.AutoCheck && LauncherUpdates.ShouldCheck(LauncherRuntime.Settings))
        {
            _ = Task.Delay(PortUpdateStartupDelayMs, _lifetime.Token).ContinueWith(_ =>
            {
                if (_closed)
                    return;
                DispatcherQueue.TryEnqueue(() => _ = RunPortUpdateCheckAsync(automatic: true));
            }, TaskContinuationOptions.OnlyOnRanToCompletion);
        }
    }

    private void DisposePortUpdates()
    {
        if (_portUpdateTimer is not null)
        {
            _portUpdateTimer.Stop();
            _portUpdateTimer = null;
        }
        _portUpdateAction?.Cancel();
        _portUpdateAction?.Dispose();
        _portUpdateAction = null;
    }

    /// <summary>Re-arm the periodic timer whenever the interval or the switch changes.</summary>
    private void ArmPortUpdateTimer()
    {
        _portUpdateTimer?.Stop();
        _portUpdateTimer = null;

        var settings = LauncherRuntime.Settings.Updates;
        if (!settings.AutoCheck)
            return;

        int minutes = Math.Max(5, settings.IntervalMinutes > 0 ? settings.IntervalMinutes : 60);
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMinutes(minutes);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            if (_closed || _portUpdateRunning || !LauncherUpdates.ShouldCheck(LauncherRuntime.Settings))
                return;
            _ = RunPortUpdateCheckAsync(automatic: true);
        };
        timer.Start();
        _portUpdateTimer = timer;
    }

    private void RefreshPortUpdatePanel()
    {
        var settings = LauncherRuntime.Settings.Updates;
        PreferencesPane.SetPortUpdateState(settings.LastResult, settings, _portUpdateRunning, null, null);
        UpdatePortUpdateChip(settings.LastResult);
    }

    private void PortUpdateCheckRequested(object? sender, EventArgs args) => _ = RunPortUpdateCheckAsync(automatic: false);

    private async Task RunPortUpdateCheckAsync(bool automatic)
    {
        if (_closed || _portUpdateRunning)
            return;

        _portUpdateRunning = true;
        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _portUpdateAction = action;
        try
        {
            if (!automatic)
                PreferencesPane.SetPortUpdateState(LauncherRuntime.Settings.Updates.LastResult,
                    LauncherRuntime.Settings.Updates, true, _text.Get("portUpdateChecking"), null);

            bool includeSourceBuilds = !automatic || LauncherRuntime.Settings.Build.AutoUpdate;
            var result = await LauncherUpdates.CheckAsync(action.Token, LogPortUpdate, includeSourceBuilds)
                .ConfigureAwait(true);
            if (_closed || action.IsCancellationRequested)
                return;

            UpdatePortUpdateChip(result);
            string summary = LauncherUpdates.FormatSummary(result.Updates);
            if (result.Updates.Count > 0)
                ShowLauncherNotice(_text.Get("portUpdateList"), summary);

            // Silent update: redeploy immediately, in the background, without focus changes.
            if (LauncherRuntime.Settings.Updates.AutoApply && result.Updates.Count > 0)
                await ApplyPortUpdatesCoreAsync(result.Updates.Select(update => update.Repo).ToList(), silent: true,
                    cancellation: action.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or ArgumentException or JsonException or InvalidOperationException)
        {
            LogPortUpdate($"检查失败：{error.Message}");
            if (!automatic && !_closed)
                ShowLauncherNotice(_text.Get("portUpdateList"), string.Format(_text.Get("portUpdateFailed"), error.Message));
        }
        finally
        {
            if (ReferenceEquals(_portUpdateAction, action))
                _portUpdateAction = null;
            _portUpdateRunning = false;
            if (!_closed)
                RefreshPortUpdatePanel();
        }
    }

    private void PortUpdateApplyAllRequested(object? sender, EventArgs args)
    {
        var pending = LauncherRuntime.Settings.Updates.LastResult?.Updates.Select(update => update.Repo).ToList()
                      ?? [];
        if (pending.Count == 0)
            return;
        _ = ApplyPortUpdatesAsync(pending, silent: false);
    }

    private void PortUpdateApplyOne(string repo) => _ = ApplyPortUpdatesAsync([repo], silent: false);

    /// <summary>Redeploy the given ports from their newest release, one at a time.</summary>
    private async Task ApplyPortUpdatesAsync(IReadOnlyList<string> repos, bool silent)
    {
        if (_closed || _portUpdateRunning || repos.Count == 0)
            return;

        _portUpdateRunning = true;
        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _portUpdateAction = action;
        try
        {
            await ApplyPortUpdatesCoreAsync(repos, silent, action.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or ArgumentException or JsonException or InvalidOperationException)
        {
            LogPortUpdate($"更新失败：{error.Message}");
            if (!silent && !_closed)
                ShowLauncherNotice(_text.Get("portUpdateList"), string.Format(_text.Get("portUpdateFailed"), error.Message));
        }
        finally
        {
            if (ReferenceEquals(_portUpdateAction, action))
                _portUpdateAction = null;
            _portUpdateRunning = false;
            if (!_closed)
                RefreshPortUpdatePanel();
        }
    }

    private async Task ApplyPortUpdatesCoreAsync(IReadOnlyList<string> repos, bool silent, CancellationToken cancellation)
    {
        var registry = LauncherRuntime.Adapters;
        var catalog = LauncherRuntime.Catalog;
        int done = 0;
        foreach (string repo in repos)
        {
            cancellation.ThrowIfCancellationRequested();
            var adapter = registry.Get(repo);
            if (adapter is null)
                continue;

            string note = string.Format(_text.Get("portUpdateWorking"), done + 1, repos.Count, repo);
            PreferencesPane.SetPortUpdateProgress(repos.Count, done, note);

            var job = LauncherRuntime.Jobs.Start("update", repo, repo);
            var outcome = await LauncherUpdates.ApplyAsync(job, repo, registry, catalog, cancellation)
                .ConfigureAwait(true);
            if (!outcome.Ok)
                job.Log(string.Format(_text.Get("portUpdateFailed"), outcome.Error ?? string.Empty), "warn");
            else
                done += 1;
        }

        if (_closed || cancellation.IsCancellationRequested)
            return;

        // Re-check so the list reflects what actually changed.
        bool includeSourceBuilds = !silent || LauncherRuntime.Settings.Build.AutoUpdate;
        var result = await LauncherUpdates.CheckAsync(cancellation, LogPortUpdate, includeSourceBuilds)
            .ConfigureAwait(true);
        UpdatePortUpdateChip(result);
        if (!silent)
            ShowLauncherNotice(_text.Get("portUpdateDone"), LauncherUpdates.FormatSummary(result.Updates));
    }

    private void PortAutoCheckChanged(bool enabled)
    {
        LauncherRuntime.Settings.Updates.AutoCheck = enabled;
        LauncherRuntime.Save();
        ArmPortUpdateTimer();
    }

    private void PortAutoApplyChanged(bool enabled)
    {
        LauncherRuntime.Settings.Updates.AutoApply = enabled;
        LauncherRuntime.Save();
    }

    private void PortIntervalChanged(int minutes)
    {
        LauncherRuntime.Settings.Updates.IntervalMinutes = Math.Max(5, minutes);
        LauncherRuntime.Save();
        ArmPortUpdateTimer();
    }

    private void LogPortUpdate(string message) => Engine.LauncherLog.Write("updates", message);

    /// <summary>Keep the title-bar chip in sync with the pending update count.</summary>
    private void UpdatePortUpdateChip(UpdateCheckResult? result)
    {
        int count = result?.Updates.Count ?? 0;
        if (UpdateChip is null)
            return;

        if (count <= 0)
        {
            UpdateChip.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateChip.Visibility = Visibility.Visible;
        UpdateChipText.Text = string.Format(_text.Get("portUpdateChip"), count);
        AutomationProperties.SetName(UpdateChip, _text.Get("portUpdateChipTooltip"));
        ToolTipService.SetToolTip(UpdateChip, _text.Get("portUpdateChipTooltip"));
    }

    private void UpdateChip_Click(object sender, RoutedEventArgs args)
    {
        if (PreferencesPane.IsOpen || _launchLoadingScreenOpen)
            return;
        SetMainInteractive(false);
        try
        {
            PreferencesPane.Open(SettingsButton, _reduceMotion, _text.Get, "updates");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            // 面板没开成时必须把交互还回去，否则主界面永久置灰。
            LauncherLog.Write("ui", $"打开更新面板失败：{error.Message}");
            RefreshMainInteractive();
        }
    }
}
