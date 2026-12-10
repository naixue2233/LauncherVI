namespace LauncherVI.Plugins;

/// <summary>
/// Capability names a manifest may list. Anything a plugin does not declare is denied, and
/// the three that change how the launcher behaves (theme overrides, mod loading, its own data
/// folder) are additionally switchable by the player in settings.
///
/// Kept in its own file with no other contract type in sight so the console checks can link
/// it without pulling WinUI in.
/// </summary>
public static class PluginCapabilities
{
    /// <summary>Read the palette and appearance settings. Always granted.</summary>
    public const string ThemeRead = "theme.read";

    /// <summary>Replace individual palette brushes. Needs the settings switch as well.</summary>
    public const string ThemeOverride = "theme.override";

    /// <summary>Add arguments, environment variables and files to a game launch.</summary>
    public const string ModsLaunch = "mods.launch";

    /// <summary>Read and write the plugin's own data folder.</summary>
    public const string StorageWrite = "storage.write";

    /// <summary>Show the launcher's notice window. Always granted.</summary>
    public const string WindowNotify = "window.notify";

    /// <summary>Prefix for an outbound host the plugin may reach, e.g. <c>net:https://example.com</c>.</summary>
    public const string NetworkPrefix = "net:";

    public static readonly string[] All =
    [
        ThemeRead, ThemeOverride, ModsLaunch, StorageWrite, WindowNotify,
    ];

    public static bool IsKnown(string capability) =>
        capability is ThemeRead or ThemeOverride or ModsLaunch or StorageWrite or WindowNotify
        || capability.StartsWith(NetworkPrefix, StringComparison.OrdinalIgnoreCase);
}
