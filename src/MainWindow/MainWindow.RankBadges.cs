using System.Net.Http;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherRankBadgeData[] _nicknameRankBadges = [];
    private DateTimeOffset _nextRankStyleRefresh;

    private async Task RefreshRankStylesAsync()
    {
        if (_closed || LauncherOnlineStatus.ManualOffline || DateTimeOffset.UtcNow < _nextRankStyleRefresh) return;
        _nextRankStyleRefresh = DateTimeOffset.UtcNow.AddMinutes(10);
        try
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, LauncherOnlineStatus.NetworkToken);
            var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            using var client = new HttpClient(OnlineOperation.Guard(handler))
            {
                Timeout = TimeSpan.FromSeconds(6),
                MaxResponseContentBufferSize = LauncherRankStyles.MaxBytes,
            };
            using var response = await client.GetAsync("https://vi.ramirinko.top/api/launcher/rank-styles", cancel.Token);
            if (!response.IsSuccessStatusCode || _closed || cancel.IsCancellationRequested) return;
            var data = await response.Content.ReadAsByteArrayAsync(cancel.Token);
            if (!LauncherRankStyles.TryApply(data)) return;
            _nextRankStyleRefresh = DateTimeOffset.UtcNow.AddHours(3);
            RefreshNicknameRankBadges();
            PreferencesPane.RefreshRankStyles();
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or InvalidOperationException)
        {
            // The built-in palette and the last complete validated style set remain available.
        }
    }

    /// <summary>
    /// 账号**当前装备**的称号（站点 preferences.rankTags）。
    /// null = 站点自动档，显示管理身份、创作者与共创。
    /// 而不是把账号拥有的全部称号一股脑摆出来。
    /// </summary>
    private string[]? _wornRankTags;

    /// <summary>
    /// 该显示哪几个称号：装备了就显示装备的那几个（可能是空 = 一个都不挂），
    /// 自动档则只显示默认身份。
    /// </summary>
    private string[] WornRankTagsOfAccount()
    {
        string[] granted = _account?.RankTags ?? [];
        if (_wornRankTags is { } worn)
            return worn.Intersect(granted, StringComparer.Ordinal).ToArray();
        var auto = new List<string>(3);
        // 站点 parseItem 只认一个 staff 角色，优先级 owner > admin > moderator。
        foreach (string staff in new[] { "owner", "admin", "moderator" })
        {
            if (granted.Contains(staff, StringComparer.Ordinal))
            {
                auto.Add(staff);
                break;
            }
        }
        // Owner may select all public badges. That choice does not make the account a creator.
        if (!granted.Contains("owner", StringComparer.Ordinal) && granted.Contains("creator", StringComparer.Ordinal))
            auto.Add("creator");
        if (granted.Contains("sponsor", StringComparer.Ordinal))
            auto.Add("sponsor");
        return [.. auto];
    }
    private bool RefreshNicknameRankBadges()
    {
        bool follow = _account is { Uid: > 0 } account &&
            SponsorBadgePreference.Read(_pluginHost?.SettingsFor(PluginStartupPolicy.DanmakuId), account.Uid);
        var badges = LauncherRankBadgeData.Create(WornRankTagsOfAccount(), _text.Get,
            SponsorBadgePreference.Color(follow, _account?.DanmakuStyle?.Id),
            _highContrast, _reduceMotion, _text.Language);
        if (_nicknameRankBadges.SequenceEqual(badges)) return false;

        _nicknameRankBadges = badges;
        NicknameBadgesPanel.ItemsSource = badges;
        NicknameBadgesPanel.Visibility = badges.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        PreferencesPane.SetWornRankBadges(badges);
        FitNicknameColumn(GreetingPanel.ActualWidth);
        return true;
    }

    private void GreetingPanel_SizeChanged(object sender, SizeChangedEventArgs args) => FitNicknameColumn(args.NewSize.Width);

    private void FitNicknameColumn(double availableWidth)
    {
        if (availableWidth <= 0) return;

        bool compact = availableWidth < 330;
        bool hasBadges = _nicknameRankBadges.Length > 0;
        // Keep long runs of badges from raising the whole greeting into the hero area.
        double unit = _text.Language == "en" ? 90 : 42;
        double badgeRoom = Math.Min(3, _nicknameRankBadges.Length) * unit;
        bool stack = hasBadges && availableWidth < 166 + badgeRoom;
        GreetingText.FontSize = _appearance.ModernHome ? 15 : compact ? 31 : 36;
        NicknameText.FontSize = _appearance.ModernHome ? 21 : compact ? 37 : 44;

        // Leave room for at least a full badge next to the name. At very
        // narrow widths, wrap the whole group to the next line instead.
        Grid.SetColumnSpan(NicknameText, !hasBadges || stack ? 2 : 1);
        Grid.SetRow(NicknameBadgesPanel, stack ? 1 : 0);
        Grid.SetColumn(NicknameBadgesPanel, stack ? 0 : 1);
        Grid.SetColumnSpan(NicknameBadgesPanel, stack ? 2 : 1);
        var max = hasBadges && !stack
            ? availableWidth - badgeRoom - GreetingIdentity.ColumnSpacing
            : double.PositiveInfinity;
        if (NicknameColumn.MaxWidth != max) NicknameColumn.MaxWidth = max;
    }
}
