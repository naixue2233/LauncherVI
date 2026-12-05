using System.Globalization;
using LauncherVI.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>
/// 设置页的「更新」面板：版本 / 构建渠道 / 更新源、检查与安装状态、更新日志预览、
/// 两个动作按钮，以及「该版本已忽略」的可见提示。
/// 状态只有这一个出口（<see cref="SetState"/>），安装进度也回填到这里，
/// 不再出现「设置页里一个状态、弹窗里另一个状态」的分叉。
/// </summary>
public sealed partial class UpdatePane : UserControl
{
    // 折叠阈值：超过这个长度或行数的更新日志先截断，点「展开全文」再看。
    private const int NotesCollapseChars = 360;
    private const int NotesCollapseLines = 8;
    private const double NotesCollapsedHeight = 104;
    private const double NotesExpandedHeight = 226;

    private Storyboard? _entranceStoryboard;
    private Func<string, string> _loc = static key => key;
    private UpdateUiSnapshot? _snapshot;
    private string? _notesVersion;
    private bool _notesExpanded;

    internal event EventHandler? CheckRequested;
    internal event EventHandler? InstallRequested;

    public UpdatePane()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
    }

    private void UpdateResponsiveLayout()
    {
        if (TopRowLayout is null)
            return;

        bool stacked = ActualWidth > 0 && ActualWidth < 640;
        if (stacked)
        {
            TopCol0.Width = new GridLength(1, GridUnitType.Star);
            TopCol1.Width = new GridLength(0);
            Grid.SetRow(VersionCard, 0);
            Grid.SetColumn(VersionCard, 0);
            Grid.SetColumnSpan(VersionCard, 2);
            Grid.SetRow(StatusCard, 1);
            Grid.SetColumn(StatusCard, 0);
            Grid.SetColumnSpan(StatusCard, 2);
            return;
        }

        TopCol0.Width = new GridLength(1, GridUnitType.Star);
        TopCol1.Width = new GridLength(1.15, GridUnitType.Star);
        Grid.SetRow(VersionCard, 0);
        Grid.SetColumn(VersionCard, 0);
        Grid.SetColumnSpan(VersionCard, 1);
        Grid.SetRow(StatusCard, 0);
        Grid.SetColumn(StatusCard, 1);
        Grid.SetColumnSpan(StatusCard, 1);
    }

    /// <summary>四语文案。切语言时整页重设，再按最新状态重绘（日志与忽略提示都在 ApplyState 里）。</summary>
    internal void ApplyLocalization(LauncherText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _loc = text.Get;
        VersionTitle.Text = _loc("updateVersionHeading");
        CurrentVersionLabel.Text = _loc("updateCurrentVersion");
        ChannelLabel.Text = _loc("updateChannelLabel");
        SourceLabel.Text = _loc("updateSource");
        StatusTitle.Text = _loc("updateStatus");
        NotesTitle.Text = _loc("updateNotesHeading");
        CheckButton.Content = _loc("updateCheck");
        InstallButton.Content = _loc("updateDialogInstall");
        InstallAnywayButton.Content = _loc("updateIgnoredInstall");
        IgnoredHint.Text = _loc("updateIgnoredHint");
        SafetyNote.Text = _loc("updateSafetyNote");
        // 三个值块不给 AutomationProperties.Name：TextBlock 默认就用正文当 Name，
        // 覆盖成标签会让读屏把「当前版本」念两遍（值反而读不到）。
        AutomationProperties.SetName(NotesScroller, _loc("updateNotesHeading"));
        RefreshEnvironment();
        ApplyState();
    }

    /// <summary>调色板：卡片 / 线条 / 文字 / 弱化文字 / 强调色都来自外壳的当前主题。</summary>
    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        ((SolidColorBrush)Resources["PaneCardBrush"]).Color = ((SolidColorBrush)surface).Color;
        ((SolidColorBrush)Resources["PaneLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["PaneTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["PaneMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["PaneAccentBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["PaneAccentSoftBrush"]).Color = ((SolidColorBrush)accentSoft).Color;
        ApplyState();
    }

    /// <summary>窗口风格切到直角模式时，面板里的按钮跟着变方（与设置页其它按钮同步）。</summary>
    internal void ApplyCornerRadius(CornerRadius radius)
    {
        CheckButton.CornerRadius = radius;
        InstallButton.CornerRadius = radius;
        InstallAnywayButton.CornerRadius = radius;
        NotesToggleButton.CornerRadius = radius;
    }

    /// <summary>外壳每次拿到新快照就调这里；进度、日志、忽略状态都从同一个快照派生。</summary>
    internal void SetState(UpdateUiSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        ApplyState();
    }

    internal void Refresh()
    {
        RefreshEnvironment();
        ApplyState();
    }

    internal Control[] FocusStops()
    {
        Control[] stops = [CheckButton, InstallButton, InstallAnywayButton, NotesToggleButton];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    /// <summary>同一行里的水平相邻站位（检查更新 ↔ 立即安装）。</summary>
    internal Control? FindHorizontalStop(Control focused, int direction)
    {
        Control[] row = [CheckButton, InstallButton];
        int index = Array.IndexOf(row, focused) + direction;
        if (index < 0 || index >= row.Length)
            return null;
        Control next = row[index];
        return next.IsEnabled && next.Visibility == Visibility.Visible ? next : null;
    }

    /// <summary>版本号、构建渠道（版本号后缀）与更新源（跟随连接源，镜像前缀如实写出来）。</summary>
    private void RefreshEnvironment()
    {
        string version = LauncherBuildInfo.DisplayVersion;
        CurrentVersionValue.Text = "v" + version;
        ChannelValue.Text = ChannelText(version);
        SourceValue.Text = SourceText();
    }

    private string ChannelText(string version)
    {
        int dash = version.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0 || dash == version.Length - 1)
            return _loc("updateChannelStable");
        string suffix = version[(dash + 1)..];
        int dot = suffix.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0)
            suffix = suffix[..dot];
        return string.Format(CultureInfo.CurrentCulture, _loc("updateChannelPrereleaseFormat"), suffix);
    }

    private string SourceText()
    {
        var decision = LauncherConnectionRoutes.Resolve(LauncherConnectionRuntime.Settings,
            LauncherConnectionRuntime.LastProbeResults);
        string label = LauncherConnectionRoutes.All
            .FirstOrDefault(route => route.Source == decision.EffectiveSource)?.Label
            ?? decision.EffectiveSource.ToString();
        bool mirror = decision.EffectiveSource is LauncherConnectionSource.GhproxyNet
            or LauncherConnectionSource.GhProxyCom or LauncherConnectionSource.Ghfast;
        return string.Format(CultureInfo.CurrentCulture,
            _loc(mirror ? "updateSourceMirrorFormat" : "updateSourceDirectFormat"), label);
    }

    private void ApplyState()
    {
        if (StatusValue is null)
            return;

        UpdateUiSnapshot snapshot = _snapshot ?? new UpdateUiSnapshot(UpdateUiActivity.NotConfigured);
        string? version = string.IsNullOrWhiteSpace(snapshot.Version) ? null : snapshot.Version.Trim();
        double? progress = snapshot.ProgressPercent;
        bool working = snapshot.IsWorking;

        StatusValue.Text = _loc(snapshot.StatusKey);
        StatusValue.Foreground = StatusBrush(snapshot.Activity);

        StatusRing.IsActive = working;
        StatusRing.Visibility = working ? Visibility.Visible : Visibility.Collapsed;

        ProgressBar.Visibility = progress is null ? Visibility.Collapsed : Visibility.Visible;
        if (progress is { } percent)
            ProgressBar.Value = percent;

        (StatusDetail.Text, StatusDetail.Visibility) = Detail(snapshot, version, progress);

        // 动作：未配置签名源时不给一个点了没反应的按钮，改为在详情里说明原因。
        CheckButton.IsEnabled = snapshot.SourceConfigured && !working;
        InstallButton.Visibility = snapshot.CanInstall && version is not null ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.IsEnabled = snapshot.CanInstall && !working;

        bool ignored = version is not null && snapshot.CanInstall && !string.IsNullOrWhiteSpace(snapshot.SkippedTag)
            && string.Equals(snapshot.SkippedTag, version, StringComparison.OrdinalIgnoreCase);
        IgnoredNotice.Visibility = ignored ? Visibility.Visible : Visibility.Collapsed;
        if (ignored)
            IgnoredTitle.Text = string.Format(CultureInfo.CurrentCulture, _loc("updateIgnoredFormat"), "v" + version);
        InstallAnywayButton.IsEnabled = ignored && !working;

        ApplyNotes(snapshot, version);
    }

    private (string Text, Visibility Visibility) Detail(UpdateUiSnapshot snapshot, string? version, double? progress) =>
        snapshot.Activity switch
        {
            UpdateUiActivity.Available when version is not null =>
                (string.Format(CultureInfo.CurrentCulture, _loc("updateDialogVersionsFormat"),
                    LauncherBuildInfo.DisplayVersion, version), Visibility.Visible),
            UpdateUiActivity.Downloading when progress is { } percent =>
                (string.Format(CultureInfo.CurrentCulture, "{0}%", (int)Math.Clamp(percent, 0, 100)), Visibility.Visible),
            UpdateUiActivity.NotConfigured => (_loc("updateNotConfiguredHint"), Visibility.Visible),
            UpdateUiActivity.Failed => (_loc("updateRetryHint"), Visibility.Visible),
            _ => (string.Empty, Visibility.Collapsed),
        };

    /// <summary>
    /// 更新日志预览：只在真的拿到版本时出现；没有日志也要说明，而不是留一块空白。
    /// 正文用 <see cref="LauncherMarkdown.ToPlainText"/> 去掉 markdown 标记，超长时先折叠。
    /// </summary>
    private void ApplyNotes(UpdateUiSnapshot snapshot, string? version)
    {
        bool show = version is not null
                    && snapshot.Activity is UpdateUiActivity.Available or UpdateUiActivity.Downloading
                        or UpdateUiActivity.StartingHelper or UpdateUiActivity.Failed;
        if (!show)
        {
            NotesCard.Visibility = Visibility.Collapsed;
            return;
        }

        if (!string.Equals(_notesVersion, version, StringComparison.Ordinal))
        {
            _notesVersion = version;
            _notesExpanded = false;
        }

        string plain = LauncherMarkdown.ToPlainText(snapshot.Notes);
        bool hasNotes = plain.Length > 0;
        NotesText.Text = hasNotes ? plain : _loc("updateDialogNotesUnavailable");
        NotesVersion.Text = "v" + version;

        int lines = hasNotes ? plain.Count(character => character == '\n') + 1 : 0;
        bool collapsible = hasNotes && (plain.Length > NotesCollapseChars || lines > NotesCollapseLines);
        NotesToggleButton.Visibility = collapsible ? Visibility.Visible : Visibility.Collapsed;
        if (collapsible)
            NotesToggleButton.Content = _loc(_notesExpanded ? "updateNotesCollapse" : "updateNotesExpand");
        NotesScroller.MaxHeight = _notesExpanded || !collapsible ? NotesExpandedHeight : NotesCollapsedHeight;
        NotesCard.Visibility = Visibility.Visible;
    }

    private Brush StatusBrush(UpdateUiActivity activity) => activity switch
    {
        UpdateUiActivity.Available => (Brush)Resources["PaneAccentBrush"],
        UpdateUiActivity.UpToDate => SystemBrush("SystemFillColorSuccessBrush") ?? (Brush)Resources["PaneTextBrush"],
        UpdateUiActivity.Failed => SystemBrush("SystemFillColorCriticalBrush") ?? (Brush)Resources["PaneAccentBrush"],
        UpdateUiActivity.Checking or UpdateUiActivity.Downloading or UpdateUiActivity.StartingHelper =>
            (Brush)Resources["PaneTextBrush"],
        _ => (Brush)Resources["PaneMutedBrush"],
    };

    private static Brush? SystemBrush(string key) =>
        Application.Current?.Resources.TryGetValue(key, out object? value) == true && value is Brush brush
            ? brush
            : null;

    private void Check_Click(object sender, RoutedEventArgs args) => CheckRequested?.Invoke(this, EventArgs.Empty);

    private void Install_Click(object sender, RoutedEventArgs args) => InstallRequested?.Invoke(this, EventArgs.Empty);

    private void InstallAnyway_Click(object sender, RoutedEventArgs args) => InstallRequested?.Invoke(this, EventArgs.Empty);

    private void NotesToggle_Click(object sender, RoutedEventArgs args)
    {
        _notesExpanded = !_notesExpanded;
        ApplyState();
        if (_notesExpanded)
            NotesScroller.ChangeView(null, 0, null, true);
    }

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
