using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// Settings → Updates: port (deployed repository) update checking and silent updates.
///
/// This is the C# counterpart of the source launcher's "cloud control" panel: it
/// lists every deployed port that has a newer GitHub release, lets the user apply
/// them one at a time or all at once, and exposes the auto-check / silent-update
/// switches plus the recheck interval.
/// </summary>
public sealed partial class SettingsPane
{
    internal event EventHandler? PortUpdateCheckRequested;
    internal event EventHandler? PortUpdateApplyAllRequested;
    internal event Action<string>? PortUpdateApplyRequested;
    internal event Action<bool>? PortAutoCheckChanged;
    internal event Action<bool>? PortAutoApplyChanged;
    internal event Action<int>? PortIntervalChanged;

    private bool _portUpdateReady;
    private bool _portUpdatesWorking;
    private int _portUpdateTotal;
    private int _portUpdateDone;
    private Microsoft.UI.Xaml.Media.Brush? _portRowSurface;
    private Microsoft.UI.Xaml.Media.Brush? _portRowLine;
    private Microsoft.UI.Xaml.Media.Brush? _portRowText;
    private Microsoft.UI.Xaml.Media.Brush? _portRowMuted;
    private Microsoft.UI.Xaml.Media.Brush? _portRowAccent;
    private Microsoft.UI.Xaml.Media.Brush? _portRowAccentSoft;

    /// <summary>Row brushes for the port update list; rows are built in code so they need these.</summary>
    internal void ApplyPortUpdatePalette(Microsoft.UI.Xaml.Media.Brush surface, Microsoft.UI.Xaml.Media.Brush line,
        Microsoft.UI.Xaml.Media.Brush text, Microsoft.UI.Xaml.Media.Brush muted,
        Microsoft.UI.Xaml.Media.Brush accentSoft, Microsoft.UI.Xaml.Media.Brush onAccentSoft)
    {
        _portRowSurface = surface;
        _portRowLine = line;
        _portRowText = text;
        _portRowMuted = muted;
        _portRowAccent = onAccentSoft;
        _portRowAccentSoft = accentSoft;
    }

    private Microsoft.UI.Xaml.Media.Brush RowBrush(Microsoft.UI.Xaml.Media.Brush? value, string key, Windows.UI.Color fallback) =>
        value ?? (Application.Current.Resources.TryGetValue(key, out object? found) && found is Microsoft.UI.Xaml.Media.Brush brush
            ? brush
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(fallback));

    /// <summary>Fill the port update card from the persisted check result.</summary>
    internal void SetPortUpdateState(UpdateCheckResult? result, UpdateSettings settings, bool working,
        string? progressNote, double? progressPercent)
    {
        _portUpdatesWorking = working;

        _portUpdateReady = false;
        PortAutoCheckToggle.IsOn = settings.AutoCheck;
        PortAutoApplyToggle.IsOn = settings.AutoApply;
        SelectInterval(settings.IntervalMinutes);
        _portUpdateReady = true;

        PortUpdateRing.IsActive = working;
        PortUpdateRing.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
        PortCheckNowButton.IsEnabled = !working;
        PortUpdateProgressBar.Visibility = progressPercent is null ? Visibility.Collapsed : Visibility.Visible;
        if (progressPercent is { } percent)
            PortUpdateProgressBar.Value = Math.Clamp(percent, 0, 100);

        int count = result?.Updates.Count ?? 0;
        PortUpdateAllButton.Visibility = count > 0 && !working ? Visibility.Visible : Visibility.Collapsed;
        PortUpdateAllButton.IsEnabled = count > 0 && !working;

        string summary = progressNote ?? string.Empty;
        if (summary.Length == 0 && result is not null)
            summary = string.Format(_text("portUpdateSummaryFormat"), count, result.CheckedCount,
                DescribeCheckedAt(result.CheckedAt));
        PortUpdateSummaryText.Text = summary;

        PortUpdatesPanel.Children.Clear();
        PortUpdateEmptyText.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (count == 0)
        {
            PortUpdateEmptyText.Text = working
                ? _text("portUpdateChecking")
                : result is null
                    ? _text("portUpdateNeverChecked")
                    : _text("portUpdateNone");
            return;
        }

        foreach (var update in result!.Updates)
            PortUpdatesPanel.Children.Add(BuildPortUpdateRow(update, working));
    }

    /// <summary>Show live progress while a silent update pass is redeploying ports.</summary>
    internal void SetPortUpdateProgress(int total, int done, string note)
    {
        _portUpdateTotal = total;
        _portUpdateDone = done;
        PortUpdateRing.IsActive = true;
        PortUpdateRing.Visibility = Visibility.Visible;
        PortUpdateProgressBar.Visibility = Visibility.Visible;
        PortUpdateProgressBar.Value = total <= 0 ? 0 : Math.Clamp(done * 100.0 / total, 0, 100);
        PortUpdateSummaryText.Text = note;
        PortCheckNowButton.IsEnabled = false;
        PortUpdateAllButton.IsEnabled = false;
    }

    private FrameworkElement BuildPortUpdateRow(UpdateCandidate update, bool working)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        string title = update.Title.Length > 0 ? update.Title : update.Repo;
        text.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = RowBrush(_portRowText, "TextBrush", Windows.UI.Color.FromArgb(255, 0x30, 0x21, 0x2D)),
            TextWrapping = TextWrapping.Wrap,
        });
        string versions = update.LatestVersion.Length > 0
            ? string.Format(_text("portUpdateVersionFormat"), update.CurrentVersion, update.LatestVersion)
            : update.CurrentVersion;
        if (update.AssetSize > 0)
            versions += " · " + LauncherPaths.FormatBytes(update.AssetSize);
        text.Children.Add(new TextBlock
        {
            Text = versions,
            FontSize = 11,
            Foreground = RowBrush(_portRowMuted, "MutedBrush", Windows.UI.Color.FromArgb(255, 0x73, 0x58, 0x69)),
            TextWrapping = TextWrapping.Wrap,
        });
        text.Children.Add(new TextBlock
        {
            Text = update.Repo,
            FontSize = 10,
            Opacity = 0.75,
            Foreground = RowBrush(_portRowMuted, "MutedBrush", Windows.UI.Color.FromArgb(255, 0x73, 0x58, 0x69)),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(text, 0);
        grid.Children.Add(text);

        var apply = new Button
        {
            Content = _text("portUpdateApply"),
            MinHeight = 32,
            Padding = new Thickness(12, 4, 12, 4),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(0),
            Background = RowBrush(_portRowAccentSoft, "AccentSoftBrush", Windows.UI.Color.FromArgb(255, 0xF9, 0xE6, 0xEE)),
            Foreground = RowBrush(_portRowAccent, "OnAccentSoftBrush", Windows.UI.Color.FromArgb(255, 0x30, 0x21, 0x2D)),
            IsEnabled = !working,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(apply, $"{_text("portUpdateApply")} · {title}");
        string repo = update.Repo;
        apply.Click += (_, _) => PortUpdateApplyRequested?.Invoke(repo);
        Grid.SetColumn(apply, 1);
        grid.Children.Add(apply);

        var card = new Border
        {
            Padding = new Thickness(11, 8, 9, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = RowBrush(_portRowLine, "LineBrush", Windows.UI.Color.FromArgb(255, 0xE6, 0xCB, 0xD6)),
            Background = RowBrush(_portRowSurface, "SurfaceBrush", Microsoft.UI.Colors.White),
            Child = grid,
        };
        // 端口更新行是代码 new 的，卡片 6 / 按钮 5 的圆角跟着窗口风格走（Win10 档直角）。
        // 按钮还没进可视树，Sweep 可能走不到它，所以单独登记一次。
        LauncherCornerStyle.Apply(apply, Control.CornerRadiusProperty, new CornerRadius(5));
        LauncherCornerStyle.Sweep(card);
        return card;
    }

    private void SelectInterval(int minutes)
    {
        int best = 60;
        foreach (var item in PortIntervalComboBox.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out int value) &&
                (value == minutes || Math.Abs(value - minutes) < Math.Abs(best - minutes)))
                best = value;
        }
        foreach (var item in PortIntervalComboBox.Items)
        {
            if (item is ComboBoxItem { Tag: string tag } && int.TryParse(tag, out int value) && value == best)
            {
                PortIntervalComboBox.SelectedItem = item;
                return;
            }
        }
    }

    private static string DescribeCheckedAt(string value)
    {
        if (value.Length == 0)
            return string.Empty;
        return DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var at)
            ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.CurrentCulture)
            : value;
    }

    internal void ApplyPortUpdateLocalization()
    {
        PortUpdateOptionsLabel.Text = _text("portUpdateOptions");
        PortAutoCheckLabel.Text = _text("portAutoCheck");
        PortAutoApplyLabel.Text = _text("portAutoApply");
        PortIntervalLabel.Text = _text("portCheckInterval");
        PortUpdateListLabel.Text = _text("portUpdateList");
        PortCheckNowButton.Content = _text("portCheckNow");
        PortUpdateAllButton.Content = _text("portUpdateAll");
        for (int i = 0; i < PortIntervalComboBox.Items.Count; i++)
        {
            if (PortIntervalComboBox.Items[i] is not ComboBoxItem item)
                continue;
            string minutes = item.Tag as string ?? string.Empty;
            item.Content = string.Format(_text("portIntervalFormat"), minutes);
        }
        AutomationProperties.SetName(PortAutoCheckToggle, _text("portAutoCheck"));
        AutomationProperties.SetName(PortAutoApplyToggle, _text("portAutoApply"));
        AutomationProperties.SetName(PortIntervalComboBox, _text("portCheckInterval"));
        AutomationProperties.SetName(PortCheckNowButton, _text("portCheckNow"));
        AutomationProperties.SetName(PortUpdateAllButton, _text("portUpdateAll"));
    }

    private void PortAutoCheckToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!_portUpdateReady)
            return;
        PortAutoCheckChanged?.Invoke(PortAutoCheckToggle.IsOn);
    }

    private void PortAutoApplyToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!_portUpdateReady)
            return;
        PortAutoApplyChanged?.Invoke(PortAutoApplyToggle.IsOn);
    }

    private void PortIntervalComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_portUpdateReady || PortIntervalComboBox.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !int.TryParse(tag, out int minutes))
            return;
        PortIntervalChanged?.Invoke(minutes);
    }

    private void PortCheckNowButton_Click(object sender, RoutedEventArgs args) =>
        PortUpdateCheckRequested?.Invoke(this, EventArgs.Empty);

    private void PortUpdateAllButton_Click(object sender, RoutedEventArgs args) =>
        PortUpdateApplyAllRequested?.Invoke(this, EventArgs.Empty);
}
