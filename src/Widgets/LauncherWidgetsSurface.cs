using System.Globalization;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace LauncherVI;

/// <summary>
/// Built-in responsive WinUI 3 widgets surface hosted in <c>PluginSurfaceHost</c>.
/// Renders:
/// 1) PortWatch Playability leaderboard (2-tier compact podium + live viewer count)
/// 2) Local GPU FPS estimate (linked to the currently selected repository)
/// 3) Plugin-contributed widgets rendered via <see cref="UiNodeRenderer"/>
///
/// Supports direct dragging (when layout is unlocked), normalized ratio persistence in
/// <c>widgets.json</c>, and responsive width/position scaling from default 839×472 up to
/// 1707×912+ maximized windows.
/// </summary>
internal sealed partial class LauncherWidgetsSurface : Grid
{
    internal const string PlayabilityCardKey = "builtin/playability";
    internal const string FpsCardKey = "builtin/fps";

    private const double OuterPaddingX = 24;
    private const double OuterPaddingTop = 16;
    private const double BottomReserved = 188;
    private const double CardGap = 12;

    private readonly Canvas _stage = new();
    private bool _modernHome;
    private double _dockHeight = BottomReserved;
    internal IEnumerable<FrameworkElement> Cards => _stage.Children.OfType<FrameworkElement>();
    private readonly Border _playabilityCard;
    private readonly Border _fpsCard;
    private readonly StackPanel _playabilityBody = new() { Spacing = 8 };
    private readonly StackPanel _fpsBody = new() { Spacing = 6 };
    private readonly Dictionary<string, PluginCardEntry> _pluginCards = new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<PortWatchSnapshot> _getSnapshot;
    private readonly Func<string> _getSelectedRepo;
    private readonly Func<string, Brush> _brush;
    private readonly Func<IReadOnlyList<HostWidgetContribution>> _getPluginWidgets;
    private readonly Func<string, IPluginSettings>? _getPluginSettings;
    private readonly Func<ILauncherInfo>? _getLauncherInfo;
    private readonly Func<string, string>? _getLauncherText;
    private readonly IReadOnlyList<IFpsEstimateSource> _fpsSources;

    private LauncherWidgetSettings _settings;
    private string _selectedRepo;
    private string _language;
    private string _playabilityStructureKey = string.Empty;
    private string _fpsStructureKey = string.Empty;
    private TextBlock? _playabilityLiveBlock;

    private readonly Func<bool> _motionEnabled;
    private readonly Action<string> _playSound;
    private readonly Action<FlyoutBase>? _prepareFlyout;
    private readonly Func<bool> _isDark;
    private readonly Func<bool> _isHighContrast;
    private readonly Func<System.Net.Http.HttpClient>? _createHttpClient;
    private readonly Func<string>? _activePack;
    private readonly Func<string, string, CancellationToken, Task<byte[]?>>? _readFont;
    private int _zCounter = 10;

    public LauncherWidgetsSurface(
        Func<PortWatchSnapshot> getSnapshot,
        Func<string> getSelectedRepo,
        string initialLanguage,
        Func<string, Brush> brush,
        Func<IReadOnlyList<HostWidgetContribution>> getPluginWidgets,
        IReadOnlyList<IFpsEstimateSource> fpsSources,
        Func<string, IPluginSettings>? getPluginSettings = null,
        Func<ILauncherInfo>? getLauncherInfo = null,
        Func<string, string>? getLauncherText = null, Func<bool>? motionEnabled = null,
        Action<string>? playSound = null,
        Action<FlyoutBase>? prepareFlyout = null,
        Func<bool>? isDark = null,
        Func<bool>? isHighContrast = null,
        Func<System.Net.Http.HttpClient>? createHttpClient = null,
        Func<string>? activePack = null,
        Func<string, string, CancellationToken, Task<byte[]?>>? readFont = null)
    {
        _playSound = playSound ?? (_ => { });
        _motionEnabled = motionEnabled ?? (() => true);
        _prepareFlyout = prepareFlyout;
        _isDark = isDark ?? (() => true);
        _isHighContrast = isHighContrast ?? (() => new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast);
        _createHttpClient = createHttpClient;
        _activePack = activePack;
        _readFont = readFont;
        Unloaded += (_, _) =>
        {
            foreach (var item in _pluginCards.Values)
                ReleaseView(item);
        };
        _getSnapshot = getSnapshot;
        _getSelectedRepo = getSelectedRepo;
        _selectedRepo = (getSelectedRepo() ?? string.Empty).Trim();
        _language = string.IsNullOrWhiteSpace(initialLanguage) ? "zh-CN" : initialLanguage;
        _brush = brush;
        _getPluginWidgets = getPluginWidgets;
        _fpsSources = fpsSources;
        _getPluginSettings = getPluginSettings;
        _getLauncherInfo = getLauncherInfo;
        _getLauncherText = getLauncherText;
        _settings = LauncherWidgetSettingsStore.Load();

        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Background = null; // Pass clicks through empty areas to launcher controls underneath.

        _playabilityCard = CreateCard(PlayabilityCardKey, _playabilityBody);
        _fpsCard = CreateCard(FpsCardKey, _fpsBody);

        _stage.Children.Add(_playabilityCard);
        _stage.Children.Add(_fpsCard);
        Children.Add(_stage);

        SizeChanged += (_, _) => ApplyResponsiveLayout();
        Loaded += (_, _) =>
        {
            RefreshContent();
            ApplyResponsiveLayout();
        };
    }

    public void RefreshContent() => RefreshContent(forceRebuild: false, refreshPlugins: true);

    // The host refreshes content after setting the layout and palette together.
    internal void SetModernHome(bool enabled)
    {
        if (_modernHome == enabled) return;
        _modernHome = enabled;
        SetModernViewport(enabled);
        _playabilityBody.Spacing = enabled ? 11 : 8;
        _fpsBody.Spacing = enabled ? 0 : 6;
        _playabilityCard.MinHeight = _fpsCard.MinHeight = enabled ? ModernWidgetLayout.CardHeight : 0;
        _playabilityCard.Padding = _fpsCard.Padding = enabled ? new Thickness(14) : new Thickness(14, 11, 14, 12);
        _playabilityStructureKey = _fpsStructureKey = string.Empty;
    }

    // The host supplies the actual bottom dock height including its bottom margin.
    internal void SetDockHeight(double height)
    {
        if (!double.IsFinite(height) || height <= 0 || Math.Abs(_dockHeight - height) < .5) return;
        _dockHeight = height;
        if (_modernHome) ApplyResponsiveLayout();
    }

    public void RefreshPortWatch() => RefreshContent(forceRebuild: false, refreshPlugins: false);

    public void RefreshContent(bool forceRebuild, bool refreshPlugins = true)
    {
        if (DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(() => RefreshContent(forceRebuild, refreshPlugins));
            return;
        }

        UpdateCardContextMenu(_playabilityCard);
        UpdateCardContextMenu(_fpsCard);
        ApplyCardBrushes(_playabilityCard);
        ApplyCardBrushes(_fpsCard);

        var prevPlayabilityVis = _playabilityCard.Visibility;
        var prevFpsVis = _fpsCard.Visibility;
        bool layoutDirty = forceRebuild;

        _playabilityCard.Visibility = _settings.EnablePlayability ? Visibility.Visible : Visibility.Collapsed;
        if (_playabilityCard.Visibility != prevPlayabilityVis)
            layoutDirty = true;

        if (_settings.EnablePlayability)
        {
            layoutDirty |= RenderPlayabilityCard(forceRebuild);
            if (layoutDirty) LauncherCornerStyle.Sweep(_playabilityCard);
        }

        bool fpsRebuilt = false;
        bool showFps = _settings.EnableFps && RenderFpsCard(forceRebuild, out fpsRebuilt);
        _fpsCard.Visibility = showFps ? Visibility.Visible : Visibility.Collapsed;
        if (_fpsCard.Visibility != prevFpsVis || fpsRebuilt)
            layoutDirty = true;

        if (refreshPlugins || forceRebuild)
            layoutDirty |= SyncPluginWidgetCards();

        if (layoutDirty)
            ApplyResponsiveLayout();
    }

    public void ReloadSettings()
    {
        if (DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(ReloadSettings);
            return;
        }

        _settings = LauncherWidgetSettingsStore.Load();
        RefreshContent(forceRebuild: true, refreshPlugins: true);
    }

    internal event Action? LayoutReset;
    internal event Action? CardBoundsChanged;

    // Both widget cards and the dock write to the same file. Keep this snapshot
    // in sync so a subsequent card drag does not discard the new dock position.
    internal void SyncWidgetSettings(LauncherWidgetSettings settings) => _settings = settings;

    public void ResetLayout()
    {
        if (DispatcherQueue is { } dq && !dq.HasThreadAccess)
        {
            dq.TryEnqueue(ResetLayout);
            return;
        }

        _settings.PositionsFor(_modernHome).Clear();
        LauncherWidgetSettingsStore.Save(_settings);
        LayoutReset?.Invoke();
        ApplyResponsiveLayout();
    }

    public void SetSelectedRepo(string repo)
    {
        string normalized = (repo ?? string.Empty).Trim();
        if (string.Equals(_selectedRepo, normalized, StringComparison.Ordinal))
            return;
        _selectedRepo = normalized;
        RefreshContent();
    }

    public void SetLanguage(string lang)
    {
        string normalized = string.IsNullOrWhiteSpace(lang) ? "zh-CN" : lang.Trim();
        if (string.Equals(_language, normalized, StringComparison.Ordinal))
            return;
        _language = normalized;
        RefreshContent();
    }

    private Border CreateCard(string cardKey, StackPanel body)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 11, 14, 12),
            Child = body,
        };
        AutomationProperties.SetAutomationId(card, "HomeWidget/" + cardKey);
        ApplyCardBrushes(card);
        UpdateCardContextMenu(card);

        card.SizeChanged += (_, _) =>
        {
            if (_modernHome) QueueModernLayout();
            CardBoundsChanged?.Invoke();
        };
        Point start = default;
        _ = new WidgetHoldGesture(card, card, _stage,
            source => !_settings.LockLayout && !IsInsideInteractiveControl(source, card),
            _motionEnabled, _playSound,
            begin: () =>
            {
                start = new Point(Canvas.GetLeft(card), Canvas.GetTop(card));
                Canvas.SetZIndex(card, ++_zCounter);
            },
            move: delta =>
            {
                var pos = ClampPosition(card, start.X + delta.X, start.Y + delta.Y);
                Canvas.SetLeft(card, pos.X);
                Canvas.SetTop(card, pos.Y);
            },
            end: save =>
            {
                if (save && !_settings.LockLayout)
                    SaveCardPosition(card, cardKey);
                else
                {
                    Canvas.SetLeft(card, start.X);
                    Canvas.SetTop(card, start.Y);
                }
            });

        return card;
    }

    private void UpdateCardContextMenu(Border card)
    {
        if (card.ContextFlyout is MenuFlyout existing &&
            existing.Items.Count > 0 &&
            existing.Items[0] is MenuFlyoutItem item)
        {
            item.Text = PortWatchStrings.Pick(_language, "resetLayout");
            return;
        }

        var menu = new MenuFlyout();
        var resetItem = new MenuFlyoutItem { Text = PortWatchStrings.Pick(_language, "resetLayout") };
        resetItem.Click += (_, _) => ResetLayout();
        menu.Items.Add(resetItem);
        menu.Opening += (_, _) => _prepareFlyout?.Invoke(menu);
        card.ContextFlyout = menu;
    }

    private static bool IsInsideInteractiveControl(DependencyObject? source, DependencyObject stopAt)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, stopAt))
        {
            if (current is ButtonBase or TextBox or ToggleSwitch or Slider or ComboBox)
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void SaveCardPosition(Border card, string cardKey)
    {
        if (_modernHome)
        {
            double left = Canvas.GetLeft(card), top = Canvas.GetTop(card);
            _settings.ModernPositions.TryGetValue(cardKey, out var previous);
            _settings.ModernPositions[cardKey] = _modernLayout.Save(left, top, card.ActualHeight);
            ApplyResponsiveLayout();
            if (Math.Abs(Canvas.GetLeft(card) - left) > 1 || Math.Abs(Canvas.GetTop(card) - top) > 1)
            {
                // A drop onto an occupied card must not erase the last valid position.
                if (previous is null) _settings.ModernPositions.Remove(cardKey);
                else _settings.ModernPositions[cardKey] = previous;
                ApplyResponsiveLayout();
                return;
            }
            LauncherWidgetSettingsStore.Save(_settings);
            return;
        }

        double stageW = ActualWidth > 0 ? ActualWidth : 839;
        double stageH = ActualHeight > 0 ? ActualHeight : 472;
        double cardW = card.Width > 0 ? card.Width : 280;
        double cardH = card.ActualHeight > 0 ? card.ActualHeight : 120;
        double maxX = Math.Max(1, stageW - cardW - OuterPaddingX);
        double maxY = Math.Max(1, stageH - cardH - OuterPaddingTop);
        double x = Canvas.GetLeft(card);
        double y = Canvas.GetTop(card);
        if (double.IsNaN(x)) x = OuterPaddingX;
        if (double.IsNaN(y)) y = OuterPaddingTop;

        _settings.Positions[cardKey] = new WidgetCardPosition
        {
            Custom = true,
            XRatio = Math.Clamp((x - OuterPaddingX) / maxX, 0, 1),
            YRatio = Math.Clamp((y - OuterPaddingTop) / maxY, 0, 1),
        };
        LauncherWidgetSettingsStore.Save(_settings);
        CardBoundsChanged?.Invoke();
    }

    private bool RenderPlayabilityCard(bool forceRebuild)
    {
        var snap = _getSnapshot();
        bool hasLive = snap.LiveViewers is int live && live > 0;
        string structureKey = BuildPlayabilityStructureKey(snap, hasLive);

        if (!forceRebuild &&
            string.Equals(structureKey, _playabilityStructureKey, StringComparison.Ordinal) &&
            _playabilityBody.Children.Count > 0)
        {
            if (hasLive && _playabilityLiveBlock is not null)
            {
                string formatted = string.Format(
                    CultureInfo.CurrentCulture,
                    PortWatchStrings.Pick(_language, "watchingFormat"),
                    snap.LiveViewers!.Value.ToString("N0", CultureInfo.CurrentCulture));
                if (!string.Equals(_playabilityLiveBlock.Text, formatted, StringComparison.Ordinal))
                    _playabilityLiveBlock.Text = formatted;
            }
            return false;
        }

        _playabilityStructureKey = structureKey;
        _playabilityLiveBlock = null;
        _playabilityBody.Children.Clear();

        // Header row: icon + title + inline muted "· 4,980 人在看" right beside the title.
        var header = MakeHeader("\uE9D2", PortWatchStrings.Pick(_language, "playabilityTitle"));

        if (hasLive)
        {
            string formatted = string.Format(
                CultureInfo.CurrentCulture,
                PortWatchStrings.Pick(_language, "watchingFormat"),
                snap.LiveViewers!.Value.ToString("N0", CultureInfo.CurrentCulture));
            _playabilityLiveBlock = MakeText(formatted, 11.5, "muted");
        }

        if (_modernHome)
        {
            if (_playabilityLiveBlock is not null)
                ToolTipService.SetToolTip(header, _playabilityLiveBlock);
            _playabilityBody.Children.Add(header);
            RenderModernPlayability(snap);
            return true;
        }

        var headerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        headerRow.Children.Add(header);
        if (_playabilityLiveBlock is not null) headerRow.Children.Add(_playabilityLiveBlock);
        _playabilityBody.Children.Add(headerRow);

        if (snap.TopBuilds.Count == 0)
        {
            string msg = snap.LastError.Length > 0
                ? PortWatchStrings.Pick(_language, "offline")
                : PortWatchStrings.Pick(_language, "loading");
            _playabilityBody.Children.Add(MakeText(msg, 12, "muted"));
            return true;
        }

        // Tier 1: #1 Leader (full-width top row with WinUI Path crown icon + bold name + 6px bar).
        var leader = snap.TopBuilds[0];
        var leaderStack = new StackPanel { Spacing = 4 };

        var leaderTopRow = new Grid();
        leaderTopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        leaderTopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leaderNameRow = new Grid { ColumnSpacing = 6 };
        leaderNameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leaderNameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var crown = CreateCrownIcon();
        Grid.SetColumn(crown, 0);
        leaderNameRow.Children.Add(crown);

        var leaderName = MakeText(leader.Name, 13, "text", FontWeights.Bold);
        Grid.SetColumn(leaderName, 1);
        leaderNameRow.Children.Add(leaderName);

        Grid.SetColumn(leaderNameRow, 0);
        leaderTopRow.Children.Add(leaderNameRow);

        string leaderMetric = leader.Fps.HasValue
            ? $"{leader.Score:0.#}% · {leader.Fps.Value:0.#} FPS"
            : $"{leader.Score:0.#}%";
        var leaderScore = MakeText(leaderMetric, 11.5, "accent", FontWeights.SemiBold);
        leaderScore.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(leaderScore, 1);
        leaderTopRow.Children.Add(leaderScore);

        leaderStack.Children.Add(leaderTopRow);
        leaderStack.Children.Add(MakeWideProgressBar(leader.Score, height: 6));
        _playabilityBody.Children.Add(leaderStack);

        // Tier 2: #2 and #3 side-by-side in a 2-column Grid (ColumnSpacing = 12).
        if (snap.TopBuilds.Count > 1)
        {
            var runnersGrid = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 2, 0, 0) };
            runnersGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            runnersGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var second = CreateRunnerUpColumn(2, snap.TopBuilds[1]);
            Grid.SetColumn(second, 0);
            runnersGrid.Children.Add(second);

            if (snap.TopBuilds.Count > 2)
            {
                var third = CreateRunnerUpColumn(3, snap.TopBuilds[2]);
                Grid.SetColumn(third, 1);
                runnersGrid.Children.Add(third);
            }

            _playabilityBody.Children.Add(runnersGrid);
        }

        return true;
    }

    private string BuildPlayabilityStructureKey(PortWatchSnapshot snap, bool hasLive)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(_language).Append('|')
          .Append(hasLive ? '1' : '0').Append('|')
          .Append(snap.UpdatedAt.HasValue ? '1' : '0').Append('|')
          .Append(snap.LastError.Length > 0 ? 'E' : 'O').Append('|')
          .Append(snap.TopBuilds.Count);
        foreach (var b in snap.TopBuilds)
        {
            sb.Append('|').Append(b.Name)
              .Append(':').Append(b.Score.ToString("0.#", CultureInfo.InvariantCulture))
              .Append(':').Append(b.Fps?.ToString("0.#", CultureInfo.InvariantCulture) ?? "-");
        }
        return sb.ToString();
    }

    private FrameworkElement CreateRunnerUpColumn(int rank, PlayabilityBuildEntry build)
    {
        var column = new StackPanel { Spacing = 4 };

        var titleRow = new Grid { ColumnSpacing = 5 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var badge = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(4),
            Background = ResolveBrush("soft"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = rank.ToString(CultureInfo.InvariantCulture),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = ResolveBrush(rank == 2 ? "accent" : "muted"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(badge, 0);
        titleRow.Children.Add(badge);

        var nameBlock = MakeText(build.Name, 11.5, "text", FontWeights.SemiBold);
        Grid.SetColumn(nameBlock, 1);
        titleRow.Children.Add(nameBlock);

        column.Children.Add(titleRow);

        string metricText = build.Fps.HasValue
            ? $"{build.Score:0.#}% · {build.Fps.Value:0} FPS"
            : $"{build.Score:0.#}%";
        column.Children.Add(MakeText(metricText, 10.5, "muted"));
        column.Children.Add(MakeWideProgressBar(build.Score, height: 5));
        return column;
    }

    private XamlPath CreateCrownIcon()
    {
        var figure = new PathFigure
        {
            StartPoint = new Point(1.2, 10.5),
            IsClosed = true,
            IsFilled = true,
        };
        figure.Segments.Add(new LineSegment { Point = new Point(0.4, 3.2) });
        figure.Segments.Add(new LineSegment { Point = new Point(4.2, 6.2) });
        figure.Segments.Add(new LineSegment { Point = new Point(7.0, 1.2) });
        figure.Segments.Add(new LineSegment { Point = new Point(9.8, 6.2) });
        figure.Segments.Add(new LineSegment { Point = new Point(13.6, 3.2) });
        figure.Segments.Add(new LineSegment { Point = new Point(12.8, 10.5) });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);

        return new XamlPath
        {
            Width = 14,
            Height = 12,
            Stretch = Stretch.Uniform,
            Data = geometry,
            Fill = ResolveBrush("accent"),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private bool RenderFpsCard(bool forceRebuild, out bool rebuilt)
    {
        rebuilt = false;
        string selectedRepo = _selectedRepo.Length > 0 ? _selectedRepo : (_getSelectedRepo() ?? string.Empty).Trim();
        string gpuOverride = _settings.GpuOverride;
        var snap = _getSnapshot();

        RepoFpsEstimate? estimate = null;
        if (snap.LabSamples is not null || snap.AllBuilds.Count > 0 || snap.SiteStats is not null)
        {
            foreach (var source in _fpsSources)
            {
                estimate = source.TryEstimate(selectedRepo, gpuOverride);
                if (estimate is { HasData: true })
                    break;
            }
        }

        if (estimate is not { HasData: true })
        {
            if (_modernHome)
            {
                string state = selectedRepo.Length == 0 ? "noRepoSelected" : EmptyState(snap);
                string key = $"empty|{_language}|{state}";
                if (forceRebuild || _fpsStructureKey != key)
                {
                    _fpsStructureKey = key;
                    _fpsBody.Children.Clear();
                    _fpsBody.Children.Add(MakeHeader("\uE950", PortWatchStrings.Pick(_language, "fpsTitle")));
                    _fpsBody.Children.Add(ModernEmptyMessage(state));
                    rebuilt = true;
                }
                return true;
            }
            if (_fpsBody.Children.Count > 0 || _fpsStructureKey.Length > 0)
            {
                _fpsBody.Children.Clear();
                _fpsStructureKey = string.Empty;
                rebuilt = true;
            }
            return false;
        }

        string gpuLine = estimate.MatchedGpu.Length > 0 ? estimate.MatchedGpu : estimate.DetectedGpu;
        string fpsKey = string.Format(
            CultureInfo.InvariantCulture,
            "{0}|{1}|{2:0.#}|{3}|{4}|{5}|{6}|{7}",
            _language,
            selectedRepo,
            estimate.MedianFps!.Value,
            estimate.MedianLow1?.ToString("0.#", CultureInfo.InvariantCulture) ?? "-",
            gpuLine,
            estimate.TestersCount,
            estimate.SampleCount,
            gpuOverride);

        if (!forceRebuild && string.Equals(fpsKey, _fpsStructureKey, StringComparison.Ordinal) && _fpsBody.Children.Count > 0)
            return true;

        _fpsStructureKey = fpsKey;
        _fpsBody.Children.Clear();
        rebuilt = true;

        _fpsBody.Children.Add(MakeHeader("\uE950", PortWatchStrings.Pick(_language, "fpsTitle")));

        string repoLabel = selectedRepo.Length > 0
            ? selectedRepo
            : PortWatchStrings.Pick(_language, "noRepoSelected");
        var metaParts = new List<string>();
        if (estimate.TestersCount > 0)
            metaParts.Add($"{estimate.TestersCount:N0} {PortWatchStrings.Pick(_language, "testers")}");
        if (estimate.SampleCount > 0)
            metaParts.Add($"{estimate.SampleCount:N0} {PortWatchStrings.Pick(_language, "samples")}");
        if (_modernHome)
        {
            RenderModernFps(estimate, gpuLine, repoLabel, metaParts);
            return true;
        }
        _fpsBody.Children.Add(MakeText(repoLabel, 11.5, "muted", FontWeights.SemiBold));

        var metricRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        metricRow.Children.Add(MakeText($"~{estimate.MedianFps!.Value:0.#} FPS", 20, "accent", FontWeights.Bold));
        if (estimate.MedianLow1.HasValue)
        {
            var lowText = MakeText($"1% Low {estimate.MedianLow1.Value:0.#}", 11.5, "muted", FontWeights.SemiBold);
            lowText.VerticalAlignment = VerticalAlignment.Bottom;
            lowText.Margin = new Thickness(0, 0, 0, 3);
            metricRow.Children.Add(lowText);
        }
        _fpsBody.Children.Add(metricRow);

        if (gpuLine.Length > 0)
            _fpsBody.Children.Add(MakeText(gpuLine, 11.5, "text"));

        if (metaParts.Count > 0)
            _fpsBody.Children.Add(MakeText(string.Join(" · ", metaParts), 11, "muted"));

        return true;
    }

    private bool SyncPluginWidgetCards()
    {
        bool changed = false;
        IReadOnlyList<HostWidgetContribution> contributions;
        try
        {
            contributions = _getPluginWidgets();
        }
        catch
        {
            contributions = [];
        }

        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var contribution in contributions)
        {
            string key = $"{contribution.PluginId}/{contribution.WidgetId}";
            if (!_settings.IsPluginWidgetEnabled(key))
                continue;

            activeKeys.Add(key);
            if (!_pluginCards.TryGetValue(key, out var entry))
            {
                var body = new StackPanel { Spacing = 6 };
                var card = CreateCard(key, body);
                entry = new PluginCardEntry(key, card, body, contribution);
                _pluginCards[key] = entry;
                _stage.Children.Add(card);
                changed = true;
            }
            else
            {
                if (entry.Contribution.CreateView != contribution.CreateView)
                {
                    ReleaseView(entry);
                    entry.Failed = false;
                }
                entry.Contribution = contribution;
                ApplyCardBrushes(entry.Card);
                UpdateCardContextMenu(entry.Card);
            }

            RenderPluginWidgetCard(entry);
            changed = true;
        }

        // Remove cards for widgets that were disabled or unloaded.
        var staleKeys = _pluginCards.Keys.Where(k => !activeKeys.Contains(k)).ToList();
        foreach (string stale in staleKeys)
        {
            if (_pluginCards.Remove(stale, out var entry))
            {
                ReleaseView(entry);
                _stage.Children.Remove(entry.Card);
                changed = true;
            }
        }

        return changed;
    }

    private static void ReleaseView(PluginCardEntry entry)
    {
        if (entry.View is not { } old)
            return;
        entry.View = null;
        entry.MenuClip?.Dispose();
        entry.MenuClip = null;
        entry.Body.Children.Clear();
        entry.Card.BorderThickness = new Thickness(1);
        LauncherCornerStyle.Apply(entry.Card, Border.CornerRadiusProperty, new CornerRadius(10));
        try { old.Dispose(); }
        catch (Exception ex) { LauncherLog.Write("widgets", $"View cleanup ({entry.Key}): {ex.GetType().Name}"); }
    }

    private bool TryShowView(PluginCardEntry entry, IWidgetContext widget, UiNode node)
    {
        var c = entry.Contribution;
        if (!IsLoaded || entry.Failed || !c.HideHeader || c.CreateView is null || _isHighContrast())
            return false;
        try
        {
            var view = entry.View ??= c.CreateView();
            bool Matches() => ReferenceEquals(view, entry.View) && IsLoaded;
            var context = new WidgetViewContext(_createHttpClient)
            {
                Widget = widget,
                ThemePackId = _activePack?.Invoke() ?? "",
                ReadThemeFontAsync = _readFont,
                MotionEnabled = _motionEnabled(),
                BringToFront = () => { if (Matches()) Canvas.SetZIndex(entry.Card, ++_zCounter); },
                Command = (cmd, arg) => { if (Matches()) c.ExecuteCommandWithArgument?.Invoke(cmd, arg); },
                ShowFallback = () => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!Matches()) return;
                    entry.Failed = true;
                    RenderPluginWidgetCard(entry);
                    ApplyResponsiveLayout();
                })
            };
            if (!view.Update(node, context))
                return false;
            var root = view.Root;
            if (entry.Body.Children.Count != 1 || !ReferenceEquals(entry.Body.Children[0], root))
            {
                entry.MenuClip?.Dispose();
                entry.MenuClip = c.PluginId == "com.betterradio.quick" ? BetterRadioMenuClip.Attach(view, root) : null;
                entry.Body.Children.Clear();
                entry.Body.Children.Add(root);
            }
            // A rounded Border clips the child hit-test region even if the web surface paints below it.
            LauncherCornerStyle.Apply(entry.Card, Border.CornerRadiusProperty, default);
            entry.Card.Padding = entry.Card.BorderThickness = default;
            entry.Card.Background = entry.Card.BorderBrush = null;
            return true;
        }
        catch (Exception ex)
        {
            entry.Failed = true;
            LauncherLog.Write("widgets", $"View fallback ({entry.Key}): {ex.GetType().Name}");
            return false;
        }
    }

    private void RenderPluginWidgetCard(PluginCardEntry entry)
    {
        var c = entry.Contribution;
        IWidgetContext? widget = null;
        UiNode? node = null;
        if (c.Render is not null)
        {
            try
            {
                var ctx = new BuiltInWidgetContext(
                    _language,
                    _getLauncherText ?? (k => k),
                    _getPluginSettings?.Invoke(c.PluginId) ?? EmptyPluginSettings.Instance,
                    _getLauncherInfo?.Invoke() ?? EmptyLauncherInfo.Instance,
                    new WidgetPlacement
                    {
                        InstanceId = entry.Key,
                        PluginId = c.PluginId,
                        WidgetId = c.WidgetId,
                        Width = c.PreferredWidth,
                        Height = c.PreferredHeight,
                    });
                node = c.Render(ctx);
                widget = ctx;
            }
            catch (Exception ex)
            {
                LauncherLog.Write("widgets", $"插件小组件渲染失败 ({entry.Key})：{ex.Message}");
                node = c.Body;
            }
        }
        else
        {
            node = c.Body;
        }

        // Standard cards share the same baseline. Cover art and custom views own their sizing.
        entry.Card.MinHeight = _modernHome && !c.HideHeader && c.CreateView is null ? ModernWidgetLayout.CardHeight : 0;
        if (widget != null && node != null && TryShowView(entry, widget, node))
            return;
        ReleaseView(entry);
        ApplyCardBrushes(entry.Card);
        entry.Body.Children.Clear();
        if (!c.HideHeader)
        {
            entry.Body.Children.Add(MakeHeader(
                string.IsNullOrWhiteSpace(c.Glyph) ? "\uE8A5" : c.Glyph,
                string.IsNullOrWhiteSpace(c.Title) ? c.WidgetId : c.Title));
        }

        bool cover = c.HideHeader && node is { Kind: UiNodeKindName.Stack, Variant: UiHeroVariants.Cover };
        entry.Card.Padding = cover ? default : new Thickness(14, 11, 14, 12);

        if (node is not null)
        {
            var options = new UiNodeRenderOptions
            {
                PluginDirectory = c.PluginDirectory,
                AttachFade = _motionEnabled() ? LauncherButtonMotion.AttachFade : null,
                Command = c.ExecuteCommandWithArgument is { } parameterized
                    ? parameterized
                    : (c.ExecuteCommand is { } legacy ? (cmd, _) => legacy(cmd) : null),
                Rounded = LauncherCornerStyle.Rounded,
                HighContrast = _isHighContrast(),
                IsDark = _isDark(),
                PlaySound = _playSound,
                PrepareFlyout = _prepareFlyout,
                SweepCorners = el => LauncherCornerStyle.Sweep(el),
                CreateHttpClient = _createHttpClient,
                Language = _language,
            };
            var renderer = new UiNodeRenderer(ResolveUiToneBrush, options);
            try
            {
                if (renderer.Render(node) is { } rendered)
                    entry.Body.Children.Add(rendered);
            }
            catch (Exception ex)
            {
                LauncherLog.Write("widgets", $"声明式节点渲染失败 ({entry.Key})：{ex.Message}");
            }
        }

        LauncherCornerStyle.Sweep(entry.Card);
    }

    private void ApplyResponsiveLayout()
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0)
            return;

        if (_modernHome)
        {
            ApplyModernLayout(w, h);
            return;
        }

        if (double.IsNaN(_stage.Width) || Math.Abs(_stage.Width - w) > 0.01)
            _stage.Width = w;
        if (double.IsNaN(_stage.Height) || Math.Abs(_stage.Height - h) > 0.01)
            _stage.Height = h;

        double usableW = Math.Max(240, w - OuterPaddingX * 2);
        bool sideBySide = usableW >= 540;

        double playabilityW = sideBySide
            ? Math.Clamp(usableW * 0.44, 260, 420)
            : Math.Clamp(usableW, 240, 380);
        double fpsW = sideBySide
            ? Math.Clamp(usableW * 0.36, 220, 340)
            : Math.Clamp(usableW, 240, 380);

        bool playabilityVisible = _playabilityCard.Visibility == Visibility.Visible;
        bool fpsVisible = _fpsCard.Visibility == Visibility.Visible;

        if (playabilityVisible && fpsVisible && sideBySide && playabilityW + fpsW + CardGap > usableW)
        {
            double scale = (usableW - CardGap) / (playabilityW + fpsW);
            playabilityW = Math.Floor(playabilityW * scale);
            fpsW = Math.Floor(fpsW * scale);
        }

        var visibleCards = new List<(string Key, Border Card, double Width, double FallbackHeight)>();
        if (playabilityVisible)
        {
            if (double.IsNaN(_playabilityCard.Width) || Math.Abs(_playabilityCard.Width - playabilityW) > 0.01)
                _playabilityCard.Width = playabilityW;
            visibleCards.Add((PlayabilityCardKey, _playabilityCard, playabilityW, 148));
        }
        if (fpsVisible)
        {
            if (double.IsNaN(_fpsCard.Width) || Math.Abs(_fpsCard.Width - fpsW) > 0.01)
                _fpsCard.Width = fpsW;
            visibleCards.Add((FpsCardKey, _fpsCard, fpsW, 136));
        }
        foreach (var entry in _pluginCards.Values)
        {
            double prefW = entry.Contribution.PreferredWidth > 0 ? entry.Contribution.PreferredWidth : 260;
            double pluginW = Math.Clamp(prefW, 220, Math.Min(380, usableW));
            double prefH = entry.Contribution.PreferredHeight > 0 ? entry.Contribution.PreferredHeight : 110;
            if (double.IsNaN(entry.Card.Width) || Math.Abs(entry.Card.Width - pluginW) > 0.01)
                entry.Card.Width = pluginW;
            visibleCards.Add((entry.Key, entry.Card, pluginW, prefH));
        }

        double cursorX = OuterPaddingX;
        double cursorY = OuterPaddingTop;
        double rowHeight = 0;

        foreach (var (key, card, cardW, fallbackH) in visibleCards)
        {
            double estH = card.ActualHeight > 0 ? card.ActualHeight : MeasureCardHeight(card, cardW, fallbackH);

            if (cursorX > OuterPaddingX && cursorX + cardW > OuterPaddingX + usableW + 0.5)
            {
                cursorX = OuterPaddingX;
                cursorY += rowHeight + CardGap;
                rowHeight = 0;
            }

            double defaultX = cursorX;
            double defaultY = Math.Min(cursorY, Math.Max(OuterPaddingTop, h - BottomReserved - estH));

            _settings.Positions.TryGetValue(key, out var savedPos);
            PositionCard(card, savedPos, defaultX, defaultY, cardW, estH);

            cursorX += cardW + CardGap;
            rowHeight = Math.Max(rowHeight, estH);
        }
        CardBoundsChanged?.Invoke();
    }

    private static double MeasureCardHeight(Border card, double width, double fallback)
    {
        try
        {
            card.Measure(new Size(width, double.PositiveInfinity));
            if (card.DesiredSize.Height > 20)
                return card.DesiredSize.Height;
        }
        catch { }
        return fallback;
    }

    private void PositionCard(Border card, WidgetCardPosition? ratio, double defaultX, double defaultY, double cardW, double cardH)
    {
        double targetX = defaultX;
        double targetY = defaultY;
        if (ratio is { Custom: true })
        {
            double stageW = ActualWidth > 0 ? ActualWidth : 839;
            double stageH = ActualHeight > 0 ? ActualHeight : 472;
            double maxX = Math.Max(1, stageW - cardW - OuterPaddingX);
            double maxY = Math.Max(1, stageH - cardH - OuterPaddingTop);
            targetX = OuterPaddingX + Math.Clamp(ratio.XRatio, 0, 1) * maxX;
            targetY = OuterPaddingTop + Math.Clamp(ratio.YRatio, 0, 1) * maxY;
        }

        var clamped = ClampPosition(card, targetX, targetY);
        double curLeft = Canvas.GetLeft(card);
        double curTop = Canvas.GetTop(card);
        if (double.IsNaN(curLeft) || Math.Abs(curLeft - clamped.X) > 0.01)
            Canvas.SetLeft(card, clamped.X);
        if (double.IsNaN(curTop) || Math.Abs(curTop - clamped.Y) > 0.01)
            Canvas.SetTop(card, clamped.Y);
    }

    private Point ClampPosition(Border card, double x, double y)
    {
        if (_modernHome)
        {
            var (left, top) = _modernLayout.Clamp(x, y, card.ActualHeight);
            return new Point(left, top);
        }
        double stageW = ActualWidth > 0 ? ActualWidth : 839;
        double stageH = ActualHeight > 0 ? ActualHeight : 472;
        double cardW = card.Width > 0 ? card.Width : 280;
        double cardH = card.ActualHeight > 0 ? card.ActualHeight : 140;

        double minX = 12;
        double maxX = Math.Max(minX, stageW - cardW - 12);
        double minY = 10;
        double maxY = Math.Max(minY, stageH - cardH - 12);
        return new Point(Math.Clamp(x, minX, maxX), Math.Clamp(y, minY, maxY));
    }

    private FrameworkElement MakeHeader(string glyph, string title)
    {
        var row = new Grid { ColumnSpacing = 7, VerticalAlignment = VerticalAlignment.Center };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = ResolveBrush(_modernHome ? "muted" : "accent"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var heading = MakeText(title, 13, "text", FontWeights.SemiBold);
        Grid.SetColumn(heading, 1);
        row.Children.Add(heading);
        if (_modernHome) ToolTipService.SetToolTip(row, title);
        return row;
    }

    private UIElement MakeWideProgressBar(double scorePercent, double height)
    {
        double clamped = Math.Clamp(scorePercent, 0, 100);
        double radius = height / 2.0;
        var grid = new Grid
        {
            Height = height,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(radius),
            Background = ResolveBrush("soft"),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.5, clamped), GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, 100 - clamped), GridUnitType.Star) });

        var fill = new Border
        {
            CornerRadius = new CornerRadius(radius),
            Background = _modernHome ? ModernProgressBrush() : ResolveBrush("accent"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        Grid.SetColumn(fill, 0);
        grid.Children.Add(fill);
        return grid;
    }

    private TextBlock MakeText(string text, double fontSize, string tone, Windows.UI.Text.FontWeight? weight = null) => new()
    {
        Text = text,
        FontSize = fontSize,
        FontWeight = weight ?? FontWeights.Normal,
        Foreground = ResolveBrush(tone),
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private void ApplyCardBrushes(Border card)
    {
        var surface = _brush(ThemeBrushKeys.Surface);
        var line = _brush(ThemeBrushKeys.Line);
        LauncherCornerStyle.Apply(card, Border.CornerRadiusProperty, new CornerRadius(_modernHome ? 14 : 10));
        if (_modernHome && !_isHighContrast() && surface is SolidColorBrush material)
            surface = ModernCardBrush(material.Color);
        if (!ReferenceEquals(card.Background, surface))
            card.Background = surface;
        if (!ReferenceEquals(card.BorderBrush, line))
            card.BorderBrush = line;
    }

    private Brush ResolveBrush(string tone) => tone switch
    {
        "muted" => _brush(ThemeBrushKeys.Muted),
        "accent" => _brush(ThemeBrushKeys.Greeting),
        "soft" => _brush(ThemeBrushKeys.Soft),
        "line" => _brush(ThemeBrushKeys.Line),
        _ => _brush(ThemeBrushKeys.Text),
    };

    /// <summary>
    /// Receives a <see cref="ThemeBrushKeys"/> name — the contract already turned the node's tone
    /// into one — and resolves it to a brush. Only genuinely host-specific keys are remapped here.
    /// </summary>
    private Brush ResolveUiToneBrush(string paletteKey) => paletteKey switch
    {
        // 危险色复用了外壳的角标红色：主题包里没有单独定义这个拾取色。
        ThemeBrushKeys.Danger => _brush("RepositoryNewBadgeBrush"),
        _ => _brush(paletteKey),
    };

    private sealed class PluginCardEntry
    {
        public string Key { get; }
        public Border Card { get; }
        public StackPanel Body { get; }
        public HostWidgetContribution Contribution { get; set; }
        public IWidgetView? View { get; set; }
        public BetterRadioMenuClip? MenuClip { get; set; }
        public bool Failed { get; set; }

        public PluginCardEntry(string key, Border card, StackPanel body, HostWidgetContribution contribution)
        {
            Key = key;
            Card = card;
            Body = body;
            Contribution = contribution;
        }
    }

    private sealed class BuiltInWidgetContext : IWidgetContext
    {
        private readonly Func<string, string> _text;

        public BuiltInWidgetContext(
            string language,
            Func<string, string> text,
            IPluginSettings settings,
            ILauncherInfo launcher,
            WidgetPlacement placement)
        {
            Language = language;
            _text = text;
            Settings = settings;
            Launcher = launcher;
            Placement = placement;
        }

        public string Language { get; }
        public string Text(string key) => _text(key);
        public IPluginSettings Settings { get; }
        public ILauncherInfo Launcher { get; }
        public WidgetPlacement Placement { get; }
    }

    private sealed class EmptyPluginSettings : IPluginSettings
    {
        public static EmptyPluginSettings Instance { get; } = new();
        public string Get(string key, string defaultValue = "") => defaultValue;
        public double GetNumber(string key, double defaultValue = 0) => defaultValue;
        public bool GetFlag(string key, bool defaultValue = false) => defaultValue;
        public void Set(string key, string value) { }
        public void SetNumber(string key, double value) { }
        public void SetFlag(string key, bool value) { }
        public void Save() { }
    }

    private sealed class EmptyLauncherInfo : ILauncherInfo
    {
        public static EmptyLauncherInfo Instance { get; } = new();
        public string Version => string.Empty;
        public string Language => "zh-CN";
        public int RepositoryCount => 0;
        public int DeployedCount => 0;
        public string SelectedRepository => string.Empty;
        public double? ProjectProgress => null;
        public string ProgressMilestone => string.Empty;
        public string LatestEventTitle => string.Empty;
        public string LatestEventDate => string.Empty;
        public int ProjectCount => 0;
        public int ActiveThisWeek => 0;
        public bool ArchiveIsStale => true;
        public IReadOnlyList<SaveSlotInfo> SaveSlots => [];
        public IReadOnlyList<JobInfo> ActiveJobs => [];
        public string Greeting => string.Empty;
        public MachineLoad ReadMachineLoad() => new(-1, -1, -1);
    }
}
