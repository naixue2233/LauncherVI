using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LauncherVI;

internal enum LauncherConnectionSource { GitHub, GhproxyNet, GhProxyCom, Ghfast, JsDelivr }
internal enum LauncherProxyMode { Disabled, System, Custom }
internal enum LauncherProxyProtocol { Http, Https, Socks5 }
internal enum LauncherNetworkScope { Download, PublicWebsite }

internal sealed record LauncherConnectionSettings(
    // The saved manual preference only. Automatic routing resolves its own effective route at runtime
    // and never rewrites this value, so turning automatic mode off restores the user's last manual pick.
    LauncherConnectionSource ManualSource = LauncherConnectionSource.GitHub,
    // 默认自动选择最佳路线：新手不必理解"源"，能连通的那个就是对的；
    // 关掉自动后又回到 ManualSource 这个用户手动值。
    bool AutomaticSource = true,
    // 默认系统代理：Windows 里配好的代理自动生效，不会出现"我明明配了代理却还是直连"。
    LauncherProxyMode ProxyMode = LauncherProxyMode.System,
    LauncherProxyProtocol ProxyProtocol = LauncherProxyProtocol.Http,
    string ProxyHost = "127.0.0.1",
    int ProxyPort = 7890,
    bool ProxyDownloads = true,
    bool ProxyWebsite = false)
{
    internal static readonly LauncherConnectionSettings Defaults = new();

    internal LauncherConnectionSettings Normalize() => this with
    {
        ManualSource = Enum.IsDefined(ManualSource) ? ManualSource : Defaults.ManualSource,
        ProxyMode = Enum.IsDefined(ProxyMode) ? ProxyMode : Defaults.ProxyMode,
        ProxyProtocol = Enum.IsDefined(ProxyProtocol) ? ProxyProtocol : Defaults.ProxyProtocol,
        ProxyHost = TryNormalizeHost(ProxyHost, out string host) ? host : Defaults.ProxyHost,
        ProxyPort = ProxyPort is > 0 and <= 65535 ? ProxyPort : Defaults.ProxyPort,
    };

    internal (LauncherProxyMode Mode, Uri? Address) ProxyFor(LauncherNetworkScope scope)
    {
        if (!(scope == LauncherNetworkScope.Download ? ProxyDownloads : ProxyWebsite) || ProxyMode == LauncherProxyMode.Disabled)
            return (LauncherProxyMode.Disabled, null);
        if (ProxyMode == LauncherProxyMode.System)
            return (LauncherProxyMode.System, null);
        if (ProxyMode != LauncherProxyMode.Custom || ProxyPort is < 1 or > 65535 || !TryNormalizeHost(ProxyHost, out string host))
            return (LauncherProxyMode.Disabled, null);

        string scheme = ProxyProtocol switch
        {
            LauncherProxyProtocol.Https => "https",
            LauncherProxyProtocol.Socks5 => "socks5",
            _ => "http",
        };
        string authority = host.Contains(':') ? $"[{host}]" : host;
        return (LauncherProxyMode.Custom, new Uri($"{scheme}://{authority}:{ProxyPort.ToString(CultureInfo.InvariantCulture)}"));
    }

    internal static bool TryNormalizeHost(string? value, out string host)
    {
        host = string.Empty;
        string raw = value?.Trim() ?? string.Empty;
        if (raw.Length is 0 or > 253)
            return false;
        bool bracketed = raw.StartsWith('[') && raw.EndsWith(']');
        if (raw.StartsWith('[') && !bracketed)
            return false;
        string candidate = bracketed ? raw[1..^1] : raw;
        if (candidate.Contains(':'))
        {
            if (candidate.Contains('%') || !IPAddress.TryParse(candidate, out var ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
                return false;
            host = ip.ToString();
            return true;
        }
        if (bracketed || candidate.Length > 253 || candidate.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.')) ||
            Uri.CheckHostName(candidate) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            return false;
        host = candidate.ToLowerInvariant();
        return true;
    }

    internal static bool TryParsePort(string? value, out int port) =>
        int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;
}

internal static class LauncherConnectionRuntime
{
    private static LauncherConnectionSettings _settings = LauncherConnectionFile.Load();
    internal static LauncherConnectionSettings Settings => Volatile.Read(ref _settings);

    private static IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult> _lastProbeResults =
        new Dictionary<LauncherConnectionSource, LauncherProbeResult>();
    private static bool _hasProbeResults;

    internal static IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult> LastProbeResults => Volatile.Read(ref _lastProbeResults);
    internal static bool HasProbeResults => Volatile.Read(ref _hasProbeResults);

    // Resolved for this run only: the saved manual preference when automatic routing is off, otherwise the
    // fastest validated route (falling back to the manual preference). This is never persisted.
    internal static LauncherRouteDecision RouteDecision => LauncherConnectionRoutes.Resolve(Settings, LastProbeResults);

    internal static bool Apply(LauncherConnectionSettings settings)
    {
        settings = settings.Normalize();
        // In-flight operations keep their old handler and only new requests pick up the change.
        Volatile.Write(ref _settings, settings);
        Volatile.Write(ref _lastProbeResults, new Dictionary<LauncherConnectionSource, LauncherProbeResult>());
        Volatile.Write(ref _hasProbeResults, false);
        return LauncherConnectionFile.Save(settings);
    }

    internal static void PublishProbeResults(LauncherConnectionSettings measuredSettings,
        IReadOnlyDictionary<LauncherConnectionSource, LauncherProbeResult> results)
    {
        if (Settings != measuredSettings)
            return; // Discard a measurement completed against a stale proxy configuration.
        Volatile.Write(ref _lastProbeResults, new Dictionary<LauncherConnectionSource, LauncherProbeResult>(results));
        Volatile.Write(ref _hasProbeResults, true);
    }
}

internal static class LauncherConnectionFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    internal static LauncherConnectionSettings Load()
    {
        try
        {
            using var file = File.OpenRead(FilePath());
            if (file.Length > 4096)
                return LauncherConnectionSettings.Defaults;
            return JsonSerializer.Deserialize<LauncherConnectionSettings>(file, Json)?.Normalize() ?? LauncherConnectionSettings.Defaults;
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            return LauncherConnectionSettings.Defaults;
        }
    }

    internal static bool Save(LauncherConnectionSettings settings)
    {
        string? temporary = null;
        try
        {
            string path = FilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = new FileStream($"{path}.{Guid.NewGuid():N}.tmp", FileMode.CreateNew))
            {
                temporary = file.Name;
                JsonSerializer.Serialize(file, settings, Json);
            }
            File.Move(temporary!, path, overwrite: true);
            temporary = null;
            return true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            return false;
        }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); }
                catch (Exception error) when (IsFileError(error)) { }
        }
    }

    private static string FilePath()
    {
        string? directory = Environment.GetEnvironmentVariable("LAUNCHER_CONNECTION_DIR");
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root;
        if (directory is not null && Path.IsPathFullyQualified(directory))
        {
            root = directory;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData))
                throw new IOException("Local application data is unavailable.");
            root = Path.Combine(localAppData, "Ramirinko", "LauncherVI");
        }
        return Path.Combine(root, "connection.json");
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Security.SecurityException;
}
