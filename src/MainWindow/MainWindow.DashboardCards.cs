using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly Dictionary<DashboardCardKind, LauncherDashboardCard> _dashboardCards = new();
    private readonly Dictionary<LauncherDashboardCard, int> _dashboardCardExits = new();
    private LauncherDashboardCardOptions _dashboardCardOptions = LauncherDashboardCardOptions.Defaults;
    private CancellationTokenSource? _dashboardCardsRequest;
    private Brush? _dashboardSurfaceBrush;
    private Brush? _dashboardLineBrush;
    private Brush? _dashboardTextBrush;
    private Brush? _dashboardMutedBrush;
    private Brush? _dashboardAccentBrush;
    private Brush? _dashboardAccentSoftBrush;
    private long _dashboardCardsRequestGeneration;
    private int _dashboardTimelinePageIndex;
    private int _dashboardArchiveProjectIndex;
    private LauncherDashboardCardsSnapshot? _dashboardSnapshot;
    private int _dashboardCardExitGeneration;
    private bool _dashboardCardsInitialized;

    private enum DashboardCardKind
    {
        Progress,
        Timeline,
        Archive
    }

    /// <summary>Keep the repository picker sheet on the same palette as the shell.</summary>
    private void ApplyRepositoryPickerPalette(LauncherPalette palette, bool highContrast)
    {
        var accent = highContrast ? palette.Text : palette.AccentStrong;
        var accentSoft = highContrast ? palette.Surface : palette.AccentSoft;
        var surface = new SolidColorBrush(palette.Surface);
        var line = new SolidColorBrush(palette.Line);
        var text = new SolidColorBrush(palette.Text);
        var muted = new SolidColorBrush(palette.Muted);
        var accentBrush = new SolidColorBrush(accent);
        var accentSoftBrush = new SolidColorBrush(accentSoft);
        RepositoryPicker.ApplyPalette(surface, line, text, muted, accentBrush, accentSoftBrush);
        RepositoryPickerPanel.ApplyPalette(surface, line, text, muted, accentBrush, accentSoftBrush);
    }

    internal void ApplyDashboardCardsPalette(Brush surface, Brush line, Brush text, Brush muted,        Brush accent, Brush accentSoft)
    {
        _dashboardSurfaceBrush = surface;
        _dashboardLineBrush = line;
        _dashboardTextBrush = text;
        _dashboardMutedBrush = muted;
        _dashboardAccentBrush = accent;
        _dashboardAccentSoftBrush = accentSoft;

        foreach (var card in _dashboardCards.Values)
            ApplyDashboardCardPalette(card);
    }

    private void ApplyDashboardCardsPalette(LauncherPalette palette, bool highContrast)
    {
        var accent = highContrast ? palette.Text : palette.AccentStrong;
        var accentSoft = highContrast ? palette.Surface : palette.AccentSoft;
        ApplyDashboardCardsPalette(new SolidColorBrush(palette.Surface), new SolidColorBrush(palette.Line),
            new SolidColorBrush(palette.Text), new SolidColorBrush(palette.Muted), new SolidColorBrush(accent),
            new SolidColorBrush(accentSoft));
    }

    private void DashboardCards_Loaded(object sender, RoutedEventArgs args)
    {
        InitializeDashboardCards();
    }

    private Task RefreshDashboardCardsAsync()
    {
        InitializeDashboardCards();
        return Task.CompletedTask;
    }

    private void InitializeDashboardCards()
    {
        if (_dashboardCardsInitialized)
            return;

        _dashboardCardsInitialized = true;
        ScaledContent.Loaded -= DashboardCards_Loaded;
        PreferencesPane.AppearanceChanged += DashboardCardsAppearanceChanged;
        // The settings page saves the card switches itself; without this hook a toggle
        // only showed up after a restart.
        PreferencesPane.DashboardCardsChanged += DashboardCardsChanged;
        Closed += DashboardCardsWindow_Closed;
        ApplyDashboardCardsPaletteFromRoot();
        UpdateDashboardCards(LauncherDashboardCardsPreferences.Load());
    }

    private void DashboardCardsAppearanceChanged(object? sender, LauncherAppearanceSettings settings) =>
        ApplyDashboardCardsPaletteFromRoot();

    private void DashboardCardsChanged(object? sender, LauncherDashboardCardsChangedEventArgs args) =>
        UpdateDashboardCards(args.Options);

    private void DashboardCardsWindow_Closed(object sender, WindowEventArgs args)
    {
        PreferencesPane.DashboardCardsChanged -= DashboardCardsChanged;
        PreferencesPane.AppearanceChanged -= DashboardCardsAppearanceChanged;
        CancelDashboardCardsRequest();
    }

    private void DashboardCardsViewport_SizeChanged(object sender, SizeChangedEventArgs args) =>
        LayoutDashboardCards();

    private void ApplyDashboardCardsPaletteFromRoot() => ApplyDashboardCardsPalette(
        (Brush)Root.Resources["SurfaceBrush"],
        (Brush)Root.Resources["LineBrush"],
        (Brush)Root.Resources["TextBrush"],
        (Brush)Root.Resources["MutedBrush"],
        (Brush)Root.Resources["GreetingAccentBrush"],
        (Brush)Root.Resources["BadgeBrush"]);

    private void ApplyDashboardCardPalette(LauncherDashboardCard card)
    {
        if (_dashboardSurfaceBrush is null || _dashboardLineBrush is null || _dashboardTextBrush is null ||
            _dashboardMutedBrush is null || _dashboardAccentBrush is null || _dashboardAccentSoftBrush is null)
            return;

        card.ApplyPalette(_dashboardSurfaceBrush, _dashboardLineBrush, _dashboardTextBrush, _dashboardMutedBrush,
            _dashboardAccentBrush, _dashboardAccentSoftBrush);
    }

    private void UpdateDashboardCards(LauncherDashboardCardOptions options)
    {
        _dashboardCardOptions = options;
        // 有插件提供主页界面时固定卡片让位——两份渲染会叠在一起。
        if (options.AnyEnabled && _pluginSurfaceElement is null)
        {
            DashboardCardsHost.Visibility = Visibility.Visible;
            DashboardCardsHost.IsHitTestVisible = true;
        }

        SyncDashboardCard(DashboardCardKind.Progress, options.ShowProjectProgress, 0);
        SyncDashboardCard(DashboardCardKind.Timeline, options.ShowNewsTimeline, 65);
        SyncDashboardCard(DashboardCardKind.Archive, options.ShowEngineeringArchive, 130);
        LayoutDashboardCards();

        long generation = CancelDashboardCardsRequest();
        if (!options.AnyEnabled)
        {
            // The cards are still animating out. Drop hit-testing right away so the
            // leftover card bodies cannot swallow clicks while they fade.
            DashboardCardsHost.IsHitTestVisible = false;
            if (DashboardCardsPanel.Children.Count == 0)
                DashboardCardsHost.Visibility = Visibility.Collapsed;
            return;
        }

        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _dashboardCardsRequest = request;
        _ = RefreshDashboardCardsAsync(options, generation, request);
    }

    private void SyncDashboardCard(DashboardCardKind kind, bool enabled, int delayMilliseconds)
    {
        if (enabled)
        {
            if (!_dashboardCards.TryGetValue(kind, out var card))
            {
                card = CreateDashboardCard(kind);
                _dashboardCards.Add(kind, card);
                DashboardCardsPanel.Children.Add(card);
                ApplyDashboardCardPalette(card);
                card.AnimateIn(_reduceMotion, delayMilliseconds);
            }
            else if (_dashboardCardExits.Remove(card))
            {
                card.AnimateIn(_reduceMotion, 0);
            }
            return;
        }

        if (!_dashboardCards.TryGetValue(kind, out var existing) || _dashboardCardExits.ContainsKey(existing))
            return;

        int exitGeneration = ++_dashboardCardExitGeneration;
        _dashboardCardExits[existing] = exitGeneration;
        existing.AnimateOut(_reduceMotion, () => CompleteDashboardCardExit(kind, existing, exitGeneration));
    }

    private LauncherDashboardCard CreateDashboardCard(DashboardCardKind kind)
    {
        var card = new LauncherDashboardCard
        {
            Width = DashboardCardsPanel.ActualWidth > 0 ? DashboardCardsPanel.ActualWidth : 296,
            Height = 96,
            IsTabStop = false,
            IsHitTestVisible = true
        };
        card.PreviousRequested += DashboardTimelinePreviousRequested;
        card.NextRequested += DashboardTimelineNextRequested;
        card.ArchiveWheelRequested += DashboardArchiveWheelRequested;
        card.OpenRequested += (sender, _) => OpenDashboardCardTarget(sender as LauncherDashboardCard);
        SetDashboardCardContent(card, kind, null, animateChange: false);
        return card;
    }

    private void CompleteDashboardCardExit(DashboardCardKind kind, LauncherDashboardCard card, int generation)
    {
        if (!_dashboardCardExits.TryGetValue(card, out int currentGeneration) || currentGeneration != generation ||
            IsDashboardCardEnabled(kind))
            return;

        _dashboardCardExits.Remove(card);
        DashboardCardsPanel.Children.Remove(card);
        _dashboardCards.Remove(kind);
        if (_dashboardCardOptions.AnyEnabled)
            LayoutDashboardCards();
        else if (DashboardCardsPanel.Children.Count == 0)
        {
            DashboardCardsHost.IsHitTestVisible = false;
            DashboardCardsHost.Visibility = Visibility.Collapsed;
        }
    }

    private bool IsDashboardCardEnabled(DashboardCardKind kind) => kind switch
    {
        DashboardCardKind.Progress => _dashboardCardOptions.ShowProjectProgress,
        DashboardCardKind.Timeline => _dashboardCardOptions.ShowNewsTimeline,
        DashboardCardKind.Archive => _dashboardCardOptions.ShowEngineeringArchive,
        _ => false
    };

    private void LayoutDashboardCards()
    {
        double width = DashboardCardsPanel.ActualWidth;
        if (width <= 0)
            return;

        foreach (var card in _dashboardCards.Values)
            card.Width = width;
    }

    private long CancelDashboardCardsRequest()
    {
        long generation = ++_dashboardCardsRequestGeneration;
        var request = _dashboardCardsRequest;
        _dashboardCardsRequest = null;
        if (request is not null)
        {
            request.Cancel();
            request.Dispose();
        }
        return generation;
    }

    private async Task RefreshDashboardCardsAsync(LauncherDashboardCardOptions options, long generation,
        CancellationTokenSource request)
    {
        var requestToken = request.Token;
        try
        {
            var snapshot = await LauncherDashboardCardsClient.FetchAsync(_text.Language, requestToken);
            if (IsCurrentDashboardRequest(options, generation, request))
                ApplyDashboardSnapshot(snapshot);
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentDashboardRequest(options, generation, request))
                ApplyDashboardSnapshot(OfflineDashboardSnapshot(IsDashboardDataStale()));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
                                      JsonException or InvalidOperationException or NotSupportedException or UriFormatException)
        {
            if (IsCurrentDashboardRequest(options, generation, request))
                ApplyDashboardSnapshot(OfflineDashboardSnapshot(IsDashboardDataStale()));
        }
        finally
        {
            if (ReferenceEquals(_dashboardCardsRequest, request))
            {
                _dashboardCardsRequest = null;
                request.Dispose();
            }
        }
    }

    private bool IsCurrentDashboardRequest(LauncherDashboardCardOptions options, long generation,
        CancellationTokenSource request) =>
        !_closed && DashboardCardsHost.IsLoaded && generation == _dashboardCardsRequestGeneration &&
        ReferenceEquals(_dashboardCardsRequest, request) && _dashboardCardOptions == options;

    private void ApplyDashboardSnapshot(LauncherDashboardCardsSnapshot? snapshot)
    {
        _dashboardSnapshot = snapshot;
        int timelineCount = snapshot?.Timeline.Count ?? 0;
        _dashboardTimelinePageIndex = timelineCount == 0 ? 0 : Math.Clamp(_dashboardTimelinePageIndex, 0, timelineCount - 1);
        int projectCount = snapshot?.Projects.Count ?? 0;
        _dashboardArchiveProjectIndex = projectCount == 0 ? 0 : ((_dashboardArchiveProjectIndex % projectCount) + projectCount) % projectCount;
        foreach (var (kind, card) in _dashboardCards)
        {
            if (!IsDashboardCardEnabled(kind))
                continue;

            bool changed = SetDashboardCardContent(card, kind, snapshot, animateChange: true);
            if (changed && !_dashboardCardExits.ContainsKey(card))
                card.AnimateChange(_reduceMotion);
        }
    }

    private bool SetDashboardCardContent(LauncherDashboardCard card, DashboardCardKind kind,
        LauncherDashboardCardsSnapshot? snapshot, bool animateChange)
    {
        string stale = snapshot?.IsStale == true ? _text.Get("dashboardStale") : string.Empty;
        string title;
        string primary;
        string detail;
        string glyph;
        bool compactPrimary;
        decimal? progress = null;
        string? pageIndicator = null;
        string? previousName = null;
        string? nextName = null;
        int archiveItemCount = 0;

        switch (kind)
        {
            case DashboardCardKind.Progress:
                title = _text.Get("dashboardCardProgress");
                primary = snapshot?.ProgressScore is decimal score
                    ? $"{score.ToString("0.#", DashboardCulture)}%"
                    : _text.Get("dashboardProgressUnavailable");
                detail = snapshot?.FurthestMilestone ??
                    (snapshot?.RankedCount is int ranked ? FormatDashboard("dashboardRankedCount", ranked) : string.Empty);
                progress = snapshot?.ProgressScore;
                glyph = "\uE9D9";
                compactPrimary = false;
                break;
            case DashboardCardKind.Timeline:
                title = _text.Get("dashboardCardTimeline");
                var timeline = snapshot?.Timeline ?? Array.Empty<LauncherDashboardEvent>();
                var timelineIndex = timeline.Count == 0 ? 0 : Math.Clamp(_dashboardTimelinePageIndex, 0, timeline.Count - 1);
                var timelineEvent = timeline.Count == 0 ? null : timeline[timelineIndex];
                primary = timelineEvent?.Title ?? _text.Get("dashboardTimelineUnavailable");
                detail = FormatDashboardDate(timelineEvent?.Date);
                if (timeline.Count > 1)
                {
                    pageIndicator = $"{timelineIndex + 1} / {timeline.Count}";
                    previousName = timelineIndex > 0 ? LocalizedDashboardNavigationName(previous: true, item: "event") : null;
                    nextName = timelineIndex < timeline.Count - 1
                        ? LocalizedDashboardNavigationName(previous: false, item: "event") : null;
                }
                glyph = "\uE787";
                compactPrimary = true;
                break;
            default:
                title = _text.Get("dashboardCardArchive");
                var projects = snapshot?.Projects ?? Array.Empty<LauncherDashboardProject>();
                if (projects.Count > 0)
                {
                    archiveItemCount = projects.Count;
                    var projectIndex = _dashboardArchiveProjectIndex % projects.Count;
                    var project = projects[projectIndex];
                    primary = project.Repository;
                    detail = !string.IsNullOrWhiteSpace(project.Progress)
                        ? project.Progress
                        : project.Title + (string.IsNullOrWhiteSpace(project.Status) ? string.Empty : $" · {project.Status}");
                }
                else
                {
                    primary = snapshot?.ProjectCount is int projectCount
                        ? projectCount.ToString("N0", DashboardCulture)
                        : _text.Get("dashboardArchiveUnavailable");
                    detail = snapshot?.ActiveThisWeek is int active
                        ? FormatDashboard("dashboardActiveWeek", active)
                        : snapshot is null || snapshot.ProjectCount is null
                            ? string.Empty
                            : _text.Get("dashboardArchiveUnavailable");
                }
                glyph = "\uE8B7";
                compactPrimary = archiveItemCount > 0;
                break;
        }

        string? openUrl = kind switch
        {
            DashboardCardKind.Timeline => _dashboardSnapshot?.Timeline is { Count: > 0 } events
                ? events[Math.Clamp(_dashboardTimelinePageIndex, 0, events.Count - 1)].Url
                : null,
            _ => null,
        };
        bool changed = card.SetContent(title, primary, detail, glyph, stale, compactPrimary, progress,
            pageIndicator, previousName, nextName, archiveItemCount, openUrl);
        return animateChange && changed;
    }

    /// <summary>A card that carries a URL opens it in the default browser.</summary>
    private void OpenDashboardCardTarget(LauncherDashboardCard? card)
    {
        if (card?.Tag is not string url || url.Length == 0)
            return;
        LauncherPaths.OpenExternal(url);
    }

    private void DashboardTimelinePreviousRequested(object? sender, EventArgs args) => MoveDashboardTimeline(-1);

    private void DashboardTimelineNextRequested(object? sender, EventArgs args) => MoveDashboardTimeline(1);

    private void MoveDashboardTimeline(int offset)
    {
        int count = _dashboardSnapshot?.Timeline.Count ?? 0;
        if (count < 2)
            return;
        int nextIndex = Math.Clamp(_dashboardTimelinePageIndex + offset, 0, count - 1);
        if (nextIndex == _dashboardTimelinePageIndex)
            return;
        _dashboardTimelinePageIndex = nextIndex;
        UpdateDashboardCardAfterUserNavigation(DashboardCardKind.Timeline);
    }

    private void DashboardArchiveWheelRequested(int direction)
    {
        int count = _dashboardSnapshot?.Projects.Count ?? 0;
        if (count < 2)
            return;
        _dashboardArchiveProjectIndex = (_dashboardArchiveProjectIndex + (direction > 0 ? -1 : 1) + count) % count;
        UpdateDashboardCardAfterUserNavigation(DashboardCardKind.Archive);
    }

    private void UpdateDashboardCardAfterUserNavigation(DashboardCardKind kind)
    {
        if (!_dashboardCards.TryGetValue(kind, out var card) || !IsDashboardCardEnabled(kind))
            return;
        if (SetDashboardCardContent(card, kind, _dashboardSnapshot, animateChange: true))
            card.AnimateChange(_reduceMotion);
    }

    private string LocalizedDashboardNavigationName(bool previous, string item) => _text.Language switch
    {
        "en" => $"{(previous ? "Previous" : "Next")} {item}",
        "ja" => previous ? "前のイベント" : "次のイベント",
        "zh-Hant" => previous ? "上一則事件" : "下一則事件",
        _ => previous ? "上一条事件" : "下一条事件"
    };

    private string FormatDashboard(string key, int value) =>
        string.Format(DashboardCulture, _text.Get(key), value.ToString("N0", DashboardCulture));

    private string FormatDashboardDate(string? rawDate)
    {
        if (string.IsNullOrWhiteSpace(rawDate))
            return string.Empty;

        string trimmed = rawDate.Trim();
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            var local = parsed.ToLocalTime();
            return trimmed.Contains('T', StringComparison.OrdinalIgnoreCase)
                ? local.ToString("yyyy-MM-dd HH:mm", DashboardCulture)
                : local.ToString("yyyy-MM-dd", DashboardCulture);
        }
        return trimmed;
    }

    private CultureInfo DashboardCulture => CultureInfo.GetCultureInfo(_text.Language switch
    {
        "zh-Hant" => "zh-TW",
        "en" => "en-US",
        "ja" => "ja-JP",
        _ => "zh-CN"
    });
}
