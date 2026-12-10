using System.Net.Http;

namespace LauncherVI.Engine;

/// <summary>
/// Shared HTTP client for every engine (cloud archive, GitHub, release downloads).
/// The 连接 page owns the proxy configuration, so engines must not build their own
/// handlers — they reuse <see cref="LauncherConnectionHttp"/> and the Download scope,
/// which keeps the "no ambient credentials to a mirror" rule in one place.
/// </summary>
internal static class LauncherHttpAccess
{
    private static readonly object Gate = new();
    private static HttpClient? _client;
    private static string _signature = string.Empty;

    /// <summary>
    /// 代理是在 连接 页改的，但 HttpClient/Handler 建一次就吃定了当时的代理。
    /// 这里按"当前代理设置"留签名，设置变了就换一个新 client（旧的不 Dispose，
    /// 可能还有请求挂在上面；每次改设置漏一个 client 可接受）。
    /// </summary>
    internal static HttpClient Client
    {
        get
        {
            string signature = Signature();
            lock (Gate)
            {
                if (_client is null || !string.Equals(_signature, signature, StringComparison.Ordinal))
                {
                    _client = Build();
                    _signature = signature;
                }
                return _client;
            }
        }
    }

    private static string Signature()
    {
        try
        {
            var (downloadMode, downloadAddress) = LauncherConnectionRuntime.Settings.ProxyFor(LauncherNetworkScope.Download);
            return $"{downloadMode}|{downloadAddress}";
        }
        catch (Exception error) when (error is InvalidOperationException or NullReferenceException)
        {
            return "unavailable";
        }
    }

    private static HttpClient Build()
    {
        var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.Download);
        handler.AllowAutoRedirect = true;
        handler.MaxAutomaticRedirections = 6;
        handler.AutomaticDecompression = System.Net.DecompressionMethods.GZip
            | System.Net.DecompressionMethods.Deflate
            | System.Net.DecompressionMethods.Brotli;
        handler.ConnectTimeout = TimeSpan.FromSeconds(15);
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);

        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(LauncherNet.UserAgent);
        return client;
    }
}