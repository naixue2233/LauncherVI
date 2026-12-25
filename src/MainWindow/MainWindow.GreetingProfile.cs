using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // One random ID per launcher run; neither the account nor the machine identifies this session.
    private readonly Guid _greetingTrafficPageId = Guid.NewGuid();
    private bool _greetingProfileHasIdentity;
    private bool _greetingPresenceInFlight;
    private Storyboard? _greetingProfileTransition;

    private void GreetingAvatarButton_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Height > 0 && args.NewSize.Height != args.PreviousSize.Height)
            UpdateGreetingAvatarShape(LauncherCornerStyle.Rounded);
    }

    private void UpdateGreetingAvatarShape(bool rounded)
    {
        // WinUI clamps the two radii independently. Keep the end cap circular
        // and the avatar concentric even when larger text raises the row height.
        var button = GreetingAvatarButton;
        double radius = Math.Max(button.MinHeight, button.ActualHeight) / 2;
        ApplyDesignCornerRadius(button, Control.CornerRadiusProperty, radius, rounded);
        double inset = Math.Max(0, radius - GreetingAvatar.Width / 2 - button.BorderThickness.Left);
        GreetingAvatarContent.Margin = _appearance.ModernHome
            ? new Thickness(inset, 4, 11, 4) : new Thickness(inset, 6, 14, 6);
        // The square template has no visible frame. Align the picture with the greeting.
        button.Margin = rounded ? default : new Thickness(-inset - button.BorderThickness.Left, 0, 0, 0);
    }

    private void AvatarSampling_Loaded(object sender, RoutedEventArgs args)
    {
        if (Root.XamlRoot is not { } xamlRoot)
            return;

        Root.Loaded -= AvatarSampling_Loaded;
        void RasterizationChanged(XamlRoot root, XamlRootChangedEventArgs change) => RequestAccountAvatarResample();
        xamlRoot.Changed += RasterizationChanged;
        ScaledContent.SizeChanged += (_, _) => RequestAccountAvatarResample();
        Closed += (_, _) => xamlRoot.Changed -= RasterizationChanged;
        RequestAccountAvatarResample();
    }

    private void UpdateGreetingProfile(string? nickname, long? uid)
    {
        bool hasIdentity = nickname is not null && uid is > 0;
        GreetingAvatar.ProfilePicture = hasIdentity ? _greetingAvatarSource : null;
        GreetingAvatar.DisplayName = hasIdentity ? nickname! : string.Empty;
        GreetingAvatar.Initials = hasIdentity ? StringInfo.GetNextTextElement(nickname!) : string.Empty;
        GreetingUidText.Text = hasIdentity
            ? string.Format(CultureInfo.CurrentCulture, _text.Get("greetingUid"), uid!.Value.ToString(CultureInfo.InvariantCulture))
            : _text.Get("greetingSignedOut");

        if (_greetingProfileHasIdentity == hasIdentity)
            return;

        _greetingProfileHasIdentity = hasIdentity;
        if (_reduceMotion || !GreetingProfileRow.IsLoaded)
            return;

        // Fade in the replacement content without retaining the old account details or moving the online count.
        _greetingProfileTransition?.Stop();
        GreetingAvatar.Opacity = 1;
        GreetingUidText.Opacity = 1;
        var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };
        foreach (var target in new FrameworkElement[] { GreetingAvatar, GreetingUidText })
        {
            var fade = new DoubleAnimation
            {
                From = 0.45, To = 1,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(fade, target);
            Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(fade);
        }
        storyboard.Completed += (_, _) =>
        {
            if (ReferenceEquals(_greetingProfileTransition, storyboard))
                _greetingProfileTransition = null;
            GreetingAvatar.Opacity = 1;
            GreetingUidText.Opacity = 1;
            storyboard.Stop();
        };
        _greetingProfileTransition = storyboard;
        storyboard.Begin();
    }

    private Uri? _preferredTrafficOrigin;

#if DEBUG
    private static void PublishStatusFixture(bool recovered)
    {
        bool limited = Environment.GetEnvironmentVariable("LAUNCHER_VI_STATUS_PROBE") == "limited";
        var results = LauncherSiteRoutes.All.ToDictionary(route => route.Source, route =>
            recovered || (limited && route.Source == LauncherSiteSource.IpDirect)
                ? new LauncherProbeResult(LauncherProbeState.Reachable, 25)
                : new LauncherProbeResult(LauncherProbeState.TimedOut));
        LauncherConnectionRuntime.PublishSiteProbeResults(LauncherConnectionRuntime.Settings, results);
        if (!limited && !recovered)
            LauncherConnectionRuntime.PublishSiteProbeResults(LauncherConnectionRuntime.Settings,
                new Dictionary<LauncherSiteSource, LauncherProbeResult>(results));
    }
#endif

    private async Task RefreshOnlineStatusAsync()
    {
        if (_closed || LauncherOnlineStatus.ManualOffline) return;
#if DEBUG
        if (LauncherSingleInstance.NotificationProbe &&
            Environment.GetEnvironmentVariable("LAUNCHER_VI_STATUS_PROBE") is "offline" or "limited")
        {
            PublishStatusFixture(recovered: true);
            return;
        }
#endif
        await LauncherConnectionRuntime.RecheckSiteRoutesAsync(_lifetime.Token, force: true);
        if (_closed || LauncherOnlineStatus.Current.Mode == OnlineMode.Offline) return;
        // Never replay a download, message or AI prompt just to test connectivity.
        RefreshAccountPreferences(force: true);
        await RefreshGreetingPresenceAsync(alreadyProbed: true);
    }

    private async Task RefreshGreetingPresenceAsync(bool alreadyProbed = false)
    {
        if (_closed || _greetingPresenceInFlight || LauncherOnlineStatus.Current.Mode == OnlineMode.Offline) return;
        _ = RefreshRankStylesAsync();
        var network = LauncherOnlineStatus.NetworkToken;
        _greetingPresenceInFlight = true;
        try
        {
            var probeAtStart = LauncherConnectionRuntime.LastSiteProbeResults;
            if (!alreadyProbed)
                LauncherConnectionRuntime.EnsureStartupSiteProbe();
            Uri primary = LauncherData.ServiceOrigin("LAUNCHER_TRAFFIC_ORIGIN", "https://vi.ramirinko.top");
            var candidates = LauncherSiteRoutes.OrderedSiteOrigins(primary).ToList();
            if (_preferredTrafficOrigin is { } preferred && !LauncherConnectionRuntime.HasSiteProbeResults)
            {
                int idx = candidates.FindIndex(u => string.Equals(u.Host, preferred.Host, StringComparison.OrdinalIgnoreCase));
                if (idx > 0)
                {
                    candidates.RemoveAt(idx);
                    candidates.Insert(0, preferred);
                }
            }

            foreach (Uri origin in candidates)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, network);
                    timeout.CancelAfter(TimeSpan.FromSeconds(6));
                    using var heartbeat = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/traffic"))
                    {
                        // Reuse the site's existing heartbeat-only contract. The server's
                        // page-ID retry window deduplicates this process without a cookie.
                        Content = JsonContent.Create(new { pageId = _greetingTrafficPageId, visit = false }, options: LauncherData.Json),
                    };
                    heartbeat.Headers.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
                    heartbeat.Headers.TryAddWithoutValidation("X-Launcher-Version", LauncherBuildInfo.DisplayVersion);
                    byte[] payload;
                    try
                    {
                        // The public proxy allowlist rejects all request bodies. Keep this anonymous
                        // heartbeat on the existing direct, cookie-free client instead.
                        payload = await LauncherData.RequestAsync(heartbeat, 2048, timeout.Token);
                    }
                    catch (HttpRequestException error) when (error.StatusCode is not null && !timeout.IsCancellationRequested)
                    {
                        // The public count can still be available if this network rejects POST.
                        payload = await LauncherData.GetPublicAsync(new Uri(origin, "/api/traffic?scope=combined"), 2048, timeout.Token);
                    }
                    var sample = JsonSerializer.Deserialize<LauncherTraffic>(payload, LauncherData.Json);
                    if (sample?.Online is >= 0)
                    {
                        if (network.IsCancellationRequested) return;
                        LauncherOnlineStatus.Success(OnlineFeature.Presence, network);
                        _preferredTrafficOrigin = origin;
                        if (!_closed) ShowGreetingPresence(sample.Online);
                        return;
                    }
                }
                catch (Exception) when (_lifetime.IsCancellationRequested || network.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or
                    InvalidOperationException or OperationCanceledException)
                {
                    // Try fallback mirror origin when primary is unreachable or times out.
                }
            }
            if (!_closed && !network.IsCancellationRequested)
            {
                LauncherOnlineStatus.Failure(OnlineFeature.Presence, network);
                ShowGreetingPresence(null);
                // A failed heartbeat alone cannot distinguish a site error from a lost route.
                // Recheck once after all candidates failed, unless a newer round already finished.
                if (!alreadyProbed && LauncherOnlineStatus.Current.Mode == OnlineMode.Normal &&
                    LauncherSiteRoutes.IsOfficialSiteHost(primary.Host) &&
                    ReferenceEquals(probeAtStart, LauncherConnectionRuntime.LastSiteProbeResults))
                    await LauncherConnectionRuntime.RecheckSiteRoutesAsync(_lifetime.Token, force: true);
            }
        }
        finally { _greetingPresenceInFlight = false; }
    }

    private void ShowGreetingPresence(int? online, bool loading = false)
    {
        string? formatted = online?.ToString("N0", CultureInfo.CurrentCulture);
        var label = formatted is null ? "—" : string.Format(CultureInfo.CurrentCulture, _text.Get("greetingOnlineCount"), formatted);
        var description = formatted is null ? _text.Get(loading ? "greetingOnlineLoading" : "greetingOnlineUnavailable")
            : string.Format(CultureInfo.CurrentCulture, _text.Get("greetingOnlineDescription"), formatted);
        var brush = (Brush)Root.Resources[online.HasValue ? "GreetingOnlineBrush" : "MutedBrush"];
        GreetingPresenceText.Text = label;
        GreetingPresenceDot.Fill = brush;
        AutomationProperties.SetName(GreetingPresenceText, description);
        ToolTipService.SetToolTip(GreetingPresenceRow, description);
    }

    private sealed record LauncherTraffic(int? Online);
}
