using System.IO;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

public sealed partial class MainWindow
{
    /// <summary>
    /// 账号弹幕偏好（颜色 + 身份标签）多久以内不重复问服务器。
    ///
    /// 这份数据和弹幕插件改的是同一份（<c>/api/launcher/preferences</c> 的 <c>color</c> / <c>rankTags</c>），
    /// 所以两边都不能长期攥着自己那份：设置页开着时用短 TTL（玩家就在眼前，改完要立刻看见），
    /// 关着时用长 TTL（只为了让账号色块 / 昵称徽章跟上插件里的改动，省请求）。
    /// </summary>
    private const int AccountPreferencesOpenTtlSeconds = 10;
    private const int AccountPreferencesIdleTtlSeconds = 120;

    private DateTimeOffset _accountPreferencesFetchedAt = DateTimeOffset.MinValue;
    private bool _accountPreferencesRefreshing;

    private async void AccountPreferencesLoadRequested(object? sender, EventArgs args)
    {
        if (_account is null) return;
        long accountUid = _account.Uid;
        PreferencesPane.SetAccountPreferencesSaving(true, _text.Get("accountPreferenceLoading"));
        try
        {
            var result = await LauncherAccountClient.GetPreferencesAsync(CancellationToken.None);
            if (_closed || _account?.Uid != accountUid) return;
            _accountPreferencesFetchedAt = DateTimeOffset.UtcNow;
            ApplyAccountPreferences(result, pushToPane: true);
        }
        catch (Exception error)
        {
            // 原来只接网络/JSON 那几种类型：实际还会漏出 SocketException / 超时取消，
            // 而这是 async void，漏一个就把整个启动器带走（12-11 12:18 那次退出就是这么来的）。
            LauncherLog.Write("account", $"读取账号弹幕偏好失败：{error.GetType().Name} — {error.Message}");
            if (!_closed) PreferencesPane.SetAccountPreferences(null, _text.Get("accountPreferenceUnavailable"));
        }
    }

    private async void AccountPreferencesSaveRequested(object? sender, LauncherAccountPreferenceSelection selection)
    {
        if (_closed || _account is null) return;
        long accountUid = _account.Uid;
        PreferencesPane.SetAccountPreferencesSaving(true, _text.Get("accountPreferenceSaving"));
        try
        {
            var saved = await LauncherAccountClient.SavePreferencesAsync(selection.Color, selection.RankTags, CancellationToken.None);
            if (_closed || _account?.Uid != accountUid) return;
            _account = _account with
            {
                DanmakuStyle = saved.DanmakuStyle,
                RankTags = _account.RankTags,
            };
            _wornRankTags = saved.Preferences.RankTags;
            // 账号换了身份 / 颜色：插件订阅的 IPluginAccount.Changed 在这一次里通知出去，
            // 插件会作废它自己的偏好缓存并按新值重读（谁改都一样，只有一个真相源）。
            UpdateAccountDisplay();
            ApplyAppearance();
            PreferencesPane.SetAccountDanmakuStyle(saved.DanmakuStyle);

            var result = await LauncherAccountClient.GetPreferencesAsync(CancellationToken.None);
            if (!_closed && _account?.Uid == accountUid)
            {
                _accountPreferencesFetchedAt = DateTimeOffset.UtcNow;
                ApplyAccountPreferences(result, pushToPane: true, _text.Get("accountPreferenceSaved"));
            }
        }
        catch (Exception error)
        {
            LauncherLog.Write("account", $"保存账号弹幕偏好失败：{error.GetType().Name} — {error.Message}");
            if (!_closed) PreferencesPane.SetAccountPreferencesSaving(false, _text.Get("accountPreferenceSaveFailed"));
        }
    }

    private void AccountPreferencesSignedOut()
    {
        _ = LauncherAccountClient.RevokeAsync();
    }

    /// <summary>
    /// 重新读一份账号弹幕偏好：设置面板刚打开时强制读一次，其余按 TTL 到点才读。
    ///
    /// <para>失败<b>静默</b>：这是后台对齐，界面上留着上一次的值就够；玩家主动打开账号页那条路径
    /// （<see cref="AccountPreferencesLoadRequested"/>）才会把"读取失败"写进状态行。</para>
    /// </summary>
    private async void RefreshAccountPreferences(bool force)
    {
        if (_closed || _account is null || _accountPreferencesRefreshing || !LauncherAccountClient.CanEditPreferences)
            return;

        int ttlSeconds = PreferencesPane.IsOpen ? AccountPreferencesOpenTtlSeconds : AccountPreferencesIdleTtlSeconds;
        if (!force && DateTimeOffset.UtcNow - _accountPreferencesFetchedAt < TimeSpan.FromSeconds(ttlSeconds))
            return;

        _accountPreferencesRefreshing = true;
        try
        {
            var result = await LauncherAccountClient.GetPreferencesAsync(CancellationToken.None);
            if (_closed || _account is null) return;
            _accountPreferencesFetchedAt = DateTimeOffset.UtcNow;
            // 玩家手上还有没保存的选择时，控件归他，别被一次外部刷新悄悄改回去。
            ApplyAccountPreferences(result, pushToPane: !PreferencesPane.AccountPreferencesDirty);
        }
        catch (OperationCanceledException)
        {
            // 关窗口 / 取消：什么都不用做。
        }
        catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            // 后台偏好同步收到 401：走统一静默续期 / 过期退登对账，避免界面长期假装在线。
            _ = HandlePluginAuthRejectedAsync(LauncherAccountClient.CurrentAccessToken ?? string.Empty, _lifetime.Token);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                          or InvalidDataException or LauncherAuthorizationUnavailableException
                                          or InvalidOperationException)
        {
            // 后台对齐失败不发提示：下一次到点会再试。
        }
        catch (Exception error)
        {
            // 这是"顺手对齐"不是主流程：任何意外都不许把启动器带走，只记一行日志。
            LauncherLog.Write("account", $"后台刷新账号弹幕偏好失败：{error.GetType().Name} — {error.Message}");
        }
        finally
        {
            _accountPreferencesRefreshing = false;
        }
    }

    /// <summary>
    /// 把一份偏好落到界面：账号样式（色块 / 账号主题色）、昵称旁的徽章、设置页的控件。
    /// <paramref name="pushToPane"/> 为假时只更新主窗口，不动玩家正在编辑的那张卡。
    /// </summary>
    private void ApplyAccountPreferences(LauncherAccountPreferencesResponse result, bool pushToPane, string? status = null)
    {
        if (_account is null) return;

        // RankTags = 账号**拥有**的（用于设置页列可选）；装备的那几个单独记在 _wornRankTags。
        // null 表示站点自动档 —— 别拿它去覆盖装备列表，否则界面会把全部称号都挂上。
        LauncherDanmakuStyle? style = LauncherAccountClient.StyleFromPreferences(result);
        bool styleChanged = style is not null && !Equals(style, _account.DanmakuStyle);
        _account = _account with
        {
            RankTags = result.RankTags,
            DanmakuStyle = style ?? _account.DanmakuStyle,
        };
        _wornRankTags = result.Preferences.RankTags;
        RefreshNicknameRankBadges();
        PreferencesPane.SetAccountDanmakuStyle(_account.DanmakuStyle);
        if (styleChanged)
            ApplyAppearance();
        if (pushToPane)
            PreferencesPane.SetAccountPreferences(result, status);
    }
}
