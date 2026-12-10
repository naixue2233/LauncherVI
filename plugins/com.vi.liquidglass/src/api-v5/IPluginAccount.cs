using System.Net.Http;

namespace LauncherVI.Plugins;

/// <summary>
/// The player's website account, as much of it as a plugin is allowed to see.
///
/// Plugins are ordinary in-process code, so this is not a permission boundary in the
/// security sense — it is an API boundary. The point is that a plugin never has to handle
/// the session token itself: it asks for a client and the host attaches the identity on
/// the way out, only to the launcher's own site origins.
///
/// <para><b>What is deliberately absent:</b> there is no member that returns the access
/// token, its length, its prefix or any other representation of it. A plugin that wants
/// to act as the player sends its request through <see cref="CreateAuthorizedClient"/>.
/// If a future endpoint genuinely needs the raw token, that must be a separately named
/// member with its own risk note — not a quieter getter on this interface.</para>
///
/// <para>Everything here is safe to call from any thread. A plugin that renders account
/// state should read the properties when it draws and subscribe to <see cref="Changed"/>
/// for the moments the account actually switches.</para>
/// </summary>
public interface IPluginAccount
{
    /// <summary>True when the player is signed in and the host holds a usable session.</summary>
    bool SignedIn { get; }

    /// <summary>Nickname to show, or the site user name when there is no nickname. Empty when signed out.</summary>
    string DisplayName { get; }

    /// <summary>
    /// Avatar as the site supplied it, or empty when signed out. The site currently hands
    /// out a <c>data:image/png;base64,…</c> URI, so treat this as an image source string
    /// rather than something to fetch: it may not be an http(s) URL, and it can be a few
    /// tens of kilobytes.
    /// </summary>
    string AvatarUrl { get; }

    /// <summary>
    /// Identity / rank id the account holds on the site (for example <c>owner</c>,
    /// <c>admin</c>, <c>sponsor</c>), for drawing a badge next to the name. Empty when the
    /// account holds none or nobody is signed in — an empty string is not an error.
    /// </summary>
    string BadgeId { get; }

    /// <summary>
    /// An <see cref="HttpClient"/> that carries the player's identity, or <c>null</c> when
    /// signed out. The caller owns it and must dispose it.
    ///
    /// The host attaches the identity itself (an authorization header) and only for the
    /// launcher's own site origins; a request to any other host goes out anonymous even
    /// through this client, so a plugin cannot redirect the player's session somewhere
    /// else by accident. It honours the 连接 settings exactly like
    /// <see cref="IHttpAccess.CreateClient"/>, and its timeout is infinite for the same
    /// reason: bound long calls with a <see cref="System.Threading.CancellationToken"/>.
    ///
    /// A client obtained before a sign-out keeps working, but stops carrying the identity:
    /// the header is resolved per request, so the account switch also reaches a long-lived
    /// client. Prefer asking for a fresh one after <see cref="Changed"/>.
    /// </summary>
    HttpClient? CreateAuthorizedClient();

    /// <summary>
    /// Raised on the UI thread after the account switched: sign-in finished, sign-out, or a
    /// different account replaced the current one. The host calls every subscriber
    /// individually and swallows what it throws, so one faulty plugin does not stop the
    /// others from hearing about it.
    /// </summary>
    event EventHandler? Changed;
}
