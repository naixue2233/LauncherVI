using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// <see cref="IHttpAccess"/> built on the launcher's own request stack.
///
/// The point is that a plugin never has to decide how to reach the network: this mirrors
/// what <see cref="LauncherConnectionHttp"/> does for the launcher's own site calls (proxy
/// from 设置 → 连接, no ambient Windows credentials), with three differences that only
/// matter for plugins:
/// <list type="bullet">
/// <item>cookies are kept — some site endpoints hand out a device cookie on first use;</item>
/// <item>automatic decompression is on — a proxy or mirror may add gzip and then the raw
/// bytes would not be the JSON / event stream the plugin expects;</item>
/// <item>the client timeout is infinite — an event stream lives longer than the 100 s
/// default and would be torn down mid-body otherwise. Callers bound their own calls with
/// cancellation tokens.</item>
/// </list>
/// </summary>
internal sealed class PluginHttpAccess : IHttpAccess
{
    public HttpClient CreateClient()
    {
        // A new handler per client: proxy settings are read at creation, so a player who
        // changes 连接 settings gets the new route on the plugin's next reconnect instead
        // of never. Redirects stay off — a plugin that wants to follow one says so.
        var handler = LauncherConnectionHttp.CreateHandler(
            LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);

        handler.UseCookies = true;
        handler.CookieContainer = new CookieContainer();
        handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate |
            DecompressionMethods.Brotli;

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(Engine.LauncherNet.UserAgent);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return client;
    }

    public string DescribeRoute()
    {
        var (mode, address) = LauncherConnectionRuntime.Settings
            .ProxyFor(LauncherNetworkScope.PublicWebsite);
        return mode switch
        {
            // The System case keeps Address null on purpose: Windows resolves it.
            LauncherProxyMode.System => "系统代理",
            LauncherProxyMode.Custom => $"手动代理 {address?.Authority ?? "?"}",
            _ => "直连（连接设置里未为站点流量开代理）",
        };
    }
}
