using System.Net.Http;

namespace LauncherVI.Plugins;

/// <summary>
/// Network access for plugins, routed through the launcher's own connection settings.
///
/// Plugins are ordinary in-process code and <em>can</em> construct a bare <c>HttpClient</c>,
/// but that client would ignore the proxy / mirror the player configured in 设置 → 连接,
/// and would look like a different program to the network. Use this instead: the client it
/// returns is built from the same handler as the launcher's own site traffic, so the
/// player's proxy choice, protocol and host settings apply to plugin requests too.
///
/// What the host does for you:
/// <list type="bullet">
/// <item>proxy per the launcher's 连接 settings (system proxy, manual proxy, socks5, or direct);</item>
/// <item>no proxied ambient Windows credentials — a mirror never sees the domain account;</item>
/// <item>automatic gzip / deflate / brotli decompression;</item>
/// <item>a launcher user agent, so server-side logs can tell plugin traffic apart.</item>
/// </list>
///
/// What it deliberately does not do: filter URLs, hide credentials you put in headers, or
/// limit response size. Those are the plugin's own responsibility.
/// </summary>
public interface IHttpAccess
{
    /// <summary>
    /// A fresh <see cref="HttpClient"/> (the caller owns and must dispose it).
    ///
    /// <see cref="HttpClient.Timeout"/> is <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>
    /// on purpose: an event stream is supposed to stay open for hours, and a default 100 s
    /// timeout would silently kill it. Bound long calls with a <see cref="System.Threading.CancellationToken"/>
    /// instead, and remember the handler's connect timeout (5 s) already covers a dead proxy.
    /// </summary>
    HttpClient CreateClient();

    /// <summary>
    /// Human-readable description of the route in effect (e.g. <c>系统代理</c> / <c>直连</c>),
    /// safe to put in a log line. Contains no credentials.
    /// </summary>
    string DescribeRoute();
}
