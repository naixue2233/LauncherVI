using System.Globalization;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using LauncherVI.Engine;
using Windows.UI.ViewManagement;
using Color = Windows.UI.Color;

namespace LauncherVI;

internal enum AppearanceTheme { Light, Dark, System }
internal enum AppearanceWindowStyle { Windows10, Windows11 }
internal enum AppearanceMaterial { Solid, Mica, MicaAlt, AcrylicThin, AcrylicBase }
// 「动态效果」只有两档：完整保留 in-app 毛玻璃；极速把每一层毛玻璃换成等效的半透明实色。
// 默认 Full，旧配置文件没有这个字段时也按 Full 读，避免升级后界面突然变得更平。
internal enum AppearanceMotionEffects { Full, Speed }
internal enum AppearanceAspectRatio { Ratio16x9, Ratio16x10, Free }
internal enum AppearanceScaleMode { System, Adaptive, Custom }

internal sealed record LauncherAppearanceSettings(AppearanceTheme Theme, AppearanceWindowStyle WindowStyle,
    AppearanceMaterial Material, AppearanceMotionEffects MotionEffects, int? UiScale, AppearanceAspectRatio WindowRatio,
    AppearanceScaleMode ScaleMode, string? ActiveThemePackId, bool UseLauncherIntro, bool UseThemeColorOverride,
    bool UseGameLoadingScreen, string? SelectedKeySoundProfileId, int LoadingStatusBarScalePercent,
    bool EnableSettingsRail, string[] PinnedSettingsPages, string? LauncherAccentId, bool RememberWindowBounds = true)
{
    public string? SelectedKeySoundPackId { get; init; }
    public bool ModernHome { get; init; }
    // The modern home always shows the rail. Keep the classic preference intact.
    [JsonIgnore]
    public bool ShowSettingsRail => ModernHome || EnableSettingsRail;

    internal ThemeSoundSelection KeySound => new(SelectedKeySoundProfileId, SelectedKeySoundPackId);
    internal LauncherAppearanceSettings WithKeySound(ThemeSoundSelection sound) =>
        this with { SelectedKeySoundProfileId = sound.ProfileId, SelectedKeySoundPackId = sound.PackId };

    internal const int MinimumUiScale = 75;
    internal const int MaximumUiScale = 125;
    internal static readonly string[] DefaultPinnedSettingsPages = ["general", "account", "personalization", "widgets", "connection", "updates", "about"];

    /// <summary>
    /// Canonical order of the first-level settings pages: basics / game / deploy / look.
    /// The category menu, the rail list, the rail page check boxes and the keyboard order
    /// all read this one list so a reorder never drifts between them.
    /// 「repositorySection」已移除（仓库选择回到主页）；「updates」保留，排在「关于」上方。
    /// </summary>
    internal static readonly string[] SettingsRailPageOrder =
    [
        "general", "account", "personalization", "widgets", "connection",
        "gameDirectory", "launchParams", "savesSection", "precompile", "modsSection",
        "updates", "workshopSection", "about",
    ];
    internal static LauncherAppearanceSettings Defaults { get; } = new(AppearanceTheme.Dark,
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? AppearanceWindowStyle.Windows11 : AppearanceWindowStyle.Windows10,
        // 材质默认云母（Mica）：纯色底在 Win11 上显得"没做好"，而云母是系统原生的；
   // 极速动态效果会把生效材质强制成纯色，但**不改用户存的这个值**。
   AppearanceMaterial.Mica, AppearanceMotionEffects.Full, null, AppearanceAspectRatio.Ratio16x9,
        AppearanceScaleMode.System, null, false, false, false, LauncherThemeDefaults.SoundProfileId, 100, false, DefaultPinnedSettingsPages, null, true);

    /// <summary>
    /// 动态效果的非法值兜底。用字符串解析而不是让 JSON 转换器抛异常：一个写坏的字段
    /// 不应该把整份外观设置（主题、材质、缩放…）一起打回默认值。
    /// </summary>
    internal static AppearanceMotionEffects NormalizeMotionEffects(string? value) =>
        Enum.TryParse(value, ignoreCase: true, out AppearanceMotionEffects effects) &&
        Enum.IsDefined(effects) ? effects : AppearanceMotionEffects.Full;

    /// <summary>
    /// 极速档临时把材质降级成纯色。只影响「生效值」，<see cref="Material"/> 仍是用户真正选的那一项，
    /// 所以切回完整档时材质会原样恢复，绝不会把 Mica / 亚克力写成 Solid 存进配置。
    /// </summary>
    internal AppearanceMaterial EffectiveMaterial =>
        MotionEffects == AppearanceMotionEffects.Speed ? AppearanceMaterial.Solid : Material;

    internal static string[] NormalizePinnedSettingsPages(string[]? pages)
    {
        if (pages is null)
            return DefaultPinnedSettingsPages;

        string[] known = pages.Where(page => SettingsRailPageOrder.Contains(page, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal).Take(SettingsRailPageOrder.Length).ToArray();
        // A stored list can filter down to nothing: it may hold only ids this build no
        // longer ships (the removed cloudSources page), or every page was unchecked.
        // An empty rail removes the only settings entry point, so fall back to defaults.
        return known.Length == 0 ? DefaultPinnedSettingsPages : known;
    }

    internal int EffectiveScalePercent(double viewportWidth, double viewportHeight)
    {
        if (ScaleMode == AppearanceScaleMode.Custom && UiScale is int custom)
            return Math.Clamp(custom, MinimumUiScale, MaximumUiScale);
        if (ScaleMode != AppearanceScaleMode.Adaptive)
            return 100;

        // Keep the launcher legible at the minimum window size while allowing
        // larger work areas to use the extra space without oversized controls.
        double widthRatio = viewportWidth / 1280d;
        double heightRatio = viewportHeight / (WindowRatio == AppearanceAspectRatio.Ratio16x10 ? 800d : 720d);
        return Math.Clamp((int)Math.Round(Math.Min(widthRatio, heightRatio) * 100d,
            MidpointRounding.AwayFromZero), MinimumUiScale, MaximumUiScale);
    }
}

internal static class LauncherAppearanceFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    private sealed record StoredAppearance(AppearanceTheme? Theme, AppearanceWindowStyle? WindowStyle,
        AppearanceMaterial? Material, string? MotionEffects, int? UiScale, AppearanceAspectRatio? WindowRatio,
        AppearanceScaleMode? ScaleMode, string? ActiveThemePackId, bool? UseLauncherIntro, bool? UseThemeColorOverride,
        bool? UseGameLoadingScreen, int? LoadingStatusBarScalePercent,
        bool? EnableSettingsRail, string[]? PinnedSettingsPages, string? LauncherAccentId, bool? RememberWindowBounds = null)
    {
        // Absent uses the built-in set. An explicit null is how the Off option is persisted.
        public string? SelectedKeySoundProfileId { get; init; } = LauncherThemeDefaults.SoundProfileId;
        public string? SelectedKeySoundPackId { get; init; }
        public bool? ModernHome { get; init; }
    }

    internal static LauncherAppearanceSettings Load()
    {
        var defaults = LauncherAppearanceSettings.Defaults;
        try
        {
            var path = ReadPath();
            MigrateLegacyFileIfNeeded(path);
            using var file = File.OpenRead(path);
            if (file.Length > 4096 || JsonSerializer.Deserialize<StoredAppearance>(file, Json) is not { } stored)
                return defaults;

            var mode = stored.ScaleMode ?? (stored.UiScale.HasValue ? AppearanceScaleMode.Custom : defaults.ScaleMode);
            return new LauncherAppearanceSettings(stored.Theme ?? defaults.Theme, stored.WindowStyle ?? defaults.WindowStyle,
                stored.Material ?? defaults.Material, LauncherAppearanceSettings.NormalizeMotionEffects(stored.MotionEffects),
                stored.UiScale is >= LauncherAppearanceSettings.MinimumUiScale and <= LauncherAppearanceSettings.MaximumUiScale
                    ? stored.UiScale : defaults.UiScale,
                stored.WindowRatio ?? defaults.WindowRatio, mode,
                stored.ActiveThemePackId is { Length: <= 64 } themeId ? themeId : defaults.ActiveThemePackId,
                stored.UseLauncherIntro ?? defaults.UseLauncherIntro,
                stored.UseThemeColorOverride ?? defaults.UseThemeColorOverride,
                stored.UseGameLoadingScreen ?? defaults.UseGameLoadingScreen,
                stored.SelectedKeySoundProfileId is { Length: > 64 } ? defaults.SelectedKeySoundProfileId : stored.SelectedKeySoundProfileId,
                stored.LoadingStatusBarScalePercent is >= 75 and <= 140 ? stored.LoadingStatusBarScalePercent.Value : defaults.LoadingStatusBarScalePercent,
                stored.EnableSettingsRail ?? defaults.EnableSettingsRail,
                LauncherAppearanceSettings.NormalizePinnedSettingsPages(stored.PinnedSettingsPages),
                LauncherPalette.IsValidAccentPreset(stored.LauncherAccentId) ? stored.LauncherAccentId : defaults.LauncherAccentId,
                stored.RememberWindowBounds ?? defaults.RememberWindowBounds)
            {
                ModernHome = stored.ModernHome ?? defaults.ModernHome,
                SelectedKeySoundPackId = stored.SelectedKeySoundProfileId is { Length: > 0 and <= 64 } &&
                    stored.SelectedKeySoundPackId is { Length: > 0 and <= 64 } packId ? packId : null
            };
        }
        catch (Exception error) when (IsPathError(error) || error is JsonException)
        {
            return defaults;
        }
    }

    private static string ReadPath() => LauncherSettingsPaths.ForRead("appearance.json",
        Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR"), FilePath);

    internal static bool Save(LauncherAppearanceSettings settings)
    {
        string? temporaryPath = null;
        try
        {
            string path = LauncherSettingsPaths.ForWrite("appearance.json",
                Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR"), FilePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew))
                JsonSerializer.Serialize(file, settings, Json);
            File.Move(temporaryPath, path, overwrite: true);
            temporaryPath = null;
            return true;
        }
        catch (Exception error) when (IsPathError(error))
        {
            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception error) when (IsPathError(error)) { }
            }
        }
    }

    internal static string FilePath()
    {
        string? directory = Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR");
        string root;
        if (directory is not null && Path.IsPathFullyQualified(directory))
        {
            root = directory;
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData))
                throw new IOException("Local application data is unavailable.");
            root = Path.Combine(localAppData, "Ramirinko", "LauncherVI");
        }
        return Path.Combine(root, "appearance.json");
    }

    private static void MigrateLegacyFileIfNeeded(string destination)
    {
        // Environment overrides are commonly used by isolated runs; never migrate into them.
        if (Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR") is not null || File.Exists(destination))
            return;

        string legacy = Path.Combine(AppContext.BaseDirectory, "appearance.json");
        if (!File.Exists(legacy) || string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            return;

        string destinationDirectory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(destinationDirectory);
        string temporaryPath = Path.Combine(destinationDirectory, $"appearance-migration-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(legacy, temporaryPath, overwrite: false);
            try
            {
                // Non-overwriting rename is atomic and preserves a concurrently created destination.
                File.Move(temporaryPath, destination, overwrite: false);
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another launcher instance completed the one-time migration first.
            }
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (Exception error) when (IsPathError(error)) { }
        }
    }

    private static bool IsPathError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;
}

internal readonly record struct LauncherPalette(Color Background, Color Surface, Color Title, Color Text, Color Muted,
    Color Line, Color Accent, Color AccentText, Color AccentStrong, Color AccentSoft, Color OnAccentSoft, bool IsDark)
{
    private static readonly IReadOnlyDictionary<string, string> AccentPresets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["default"] = "#D8D0E7",
        ["mint"] = "#A9E7C1",
        ["sky"] = "#A8D5FF",
        ["rose"] = "#DFB6E4",
        ["lemon"] = "#D7E69B",
        ["star-scout"] = "#D65BFF",
        ["owner-red"] = "#E53935",
        ["tianyi-blue"] = "#66CCFF",
        ["admin-teal"] = "#6F98BD",
        ["moderator-teal"] = "#A28AB5",
        ["hatsune-green"] = "#39C5BB",
        ["gold"] = "#F4CB7D",
        ["orange"] = "#ED9E65",
        ["kotori-red"] = "#C83E5B",
        ["vice-city-pink"] = "#FF5C9D"
    };

    internal static IReadOnlyList<string> AccentPresetIds { get; } = AccentPresets.Keys.ToArray();

    internal static bool IsValidAccentPreset(string? id) => id is not null && AccentPresets.ContainsKey(id);

    internal static bool TryGetAccentPresetColor(string? id, out Color color) =>
        id is not null && AccentPresets.TryGetValue(id, out var hex) && TryParseColor(hex, out color)
            ? true
            : ReturnNoAccent(out color);

    private static bool ReturnNoAccent(out Color color)
    {
        color = default;
        return false;
    }

    internal static LauncherPalette Create(UISettings ui, bool dark, bool highContrast, LauncherDanmakuStyle? style = null,
        string? localAccentOverride = null, string? launcherAccentId = null)
    {
        if (highContrast)
        {
            var canvas = ui.GetColorValue(UIColorType.Background);
            var content = ui.GetColorValue(UIColorType.Foreground);
            var highlight = ui.UIElementColor(UIElementType.Highlight);
            var onHighlight = ui.UIElementColor(UIElementType.HighlightText);
            return new(canvas, canvas, canvas, content, content, content,
                highlight, onHighlight, content, highlight, onHighlight, Luminance(canvas) < 0.5);
        }

        bool hasThemeAccent = TryParseColor(localAccentOverride, out var themeAccent);
        Color accountAccent = default;
        bool hasAccountAccent = style is not null && TryParseColor(style.DisplayAccent, out accountAccent);

        // A local theme color controls emphasis only; keep the launcher surfaces neutral.
        var background = hasThemeAccent
            ? (dark ? Rgb(0x181A1E) : Rgb(0xF6F7F8))
            : (dark ? Rgb(0x16121A) : Rgb(0xF8F5F8));
        var surface = hasThemeAccent
            ? (dark ? Rgb(0x23262B) : Colors.White)
            : (dark ? Rgb(0x211B27) : Colors.White);
        var title = hasThemeAccent
            ? (dark ? Rgb(0x1D2025) : Rgb(0xFBFCFD))
            : (dark ? Rgb(0x1B1620) : Rgb(0xFCF9FC));
        var text = hasThemeAccent
            ? (dark ? Rgb(0xF1F3F5) : Rgb(0x24272B))
            : (dark ? Rgb(0xFBF2F7) : Rgb(0x241822));
        var muted = hasThemeAccent
            ? (dark ? Rgb(0xB4BBC3) : Rgb(0x606872))
            : (dark ? Rgb(0xBCA6B6) : Rgb(0x6C5566));
        var line = hasThemeAccent
            ? (dark ? Rgb(0x3F454D) : Rgb(0xDDE1E6))
            : (dark ? Rgb(0x3E3147) : Rgb(0xE8D6E1));
        bool hasLauncherAccent = TryGetAccentPresetColor(launcherAccentId, out var launcherAccent);
        // Default accent: GTA Vice City Pink (vibrant rose-magenta with crisp white text in Light >=4.5:1, neon pink in Dark).
        var defaultVicePink = dark ? Rgb(0xFF5C9D) : Rgb(0xD62B6C);
        if (hasLauncherAccent && string.Equals(launcherAccentId, "vice-city-pink", StringComparison.Ordinal))
            launcherAccent = defaultVicePink;
        var accent = hasLauncherAccent ? launcherAccent : hasThemeAccent ? themeAccent : hasAccountAccent ? accountAccent : defaultVicePink;
        if (hasAccountAccent && !hasThemeAccent && !hasLauncherAccent)
        {
            background = Mix(background, accent, dark ? 0.05 : 0.08);
            title = Mix(title, accent, 0.04);
            line = Mix(line, accent, dark ? 0.10 : 0.16);
        }
        var soft = Mix(surface, accent, dark ? 0.20 : 0.14);
        var strong = Contrast(accent, surface) >= 4.5 ? accent : ReadableAccent(accent, surface, text);
        var ink = Rgb(0x210F1B);
        var onAccent = Contrast(Colors.White, accent) >= 4.5 ? Colors.White
            : Contrast(ink, accent) >= 4.5 ? ink
            : Contrast(Colors.Black, accent) > Contrast(Colors.White, accent) ? Colors.Black : Colors.White;
        return new(background, surface, title, text, muted, line, accent, onAccent, strong, soft,
            ReadableAccent(strong, soft, text), dark);
    }

    /// <summary>
    /// 仓库行状态标签 / New 标记的淡色底不透明度（<c>0x22</c> ≈ 13%）。
    /// 标签底就是同一个语义色按这个不透明度铺在表面上，所以下面的对比度也按这个底算。
    /// 面板画标签底时必须用同一个值，否则算出来的对比度对不上。
    /// </summary>
    internal const byte StatusTintAlpha = 0x22;

    /// <summary>
    /// 仓库行状态标签「可部署」的颜色。以强调色的可读版本（<see cref="AccentStrong"/>）为起点，
    /// 再按标签自身那层淡底校一次 4.5:1 —— 换主题色 / 深浅主题都跟着走，面板不必自己挑色。
    /// </summary>
    internal Color DeployableStatus => Semantic(AccentStrong);

    /// <summary>
    /// 「已部署」的低饱和绿。深色主题用亮一点的起点，浅色主题用暗一点的起点，
    /// 再统一朝正文色混到与标签淡底 4.5:1 —— 只靠一个色值在两种主题里必然有一边糊掉。
    /// </summary>
    internal Color InstalledStatus => Semantic(IsDark ? Rgb(0x4F9E78) : Rgb(0x2F6B4F));

    /// <summary>
    /// 仓库列表「New」红标。同理分深浅两套起点，保证在白底与深色底上都是 ≥4.5:1 的红，
    /// 而不是那种亮到发粉、浅色模式看不清的警示红。
    /// </summary>
    internal Color NewBadge => Semantic(IsDark ? Rgb(0xF26B61) : Rgb(0xB3261E));

    /// <summary>把一个语义色朝正文色混到与"它自己那层淡底"≥4.5:1。起点不够亮就一步步往正文色靠。</summary>
    private Color Semantic(Color seed)
    {
        for (var step = 0; step < 10; step++)
        {
            var candidate = step == 0 ? seed : Mix(seed, Text, step / 10d);
            if (Contrast(candidate, TintedSurface(candidate)) >= 4.5)
                return candidate;
        }
        return Text;
    }

    /// <summary>语义色铺 13% 不透明度在表面上的合成色（与面板画标签底用的是同一个算式）。</summary>
    private Color TintedSurface(Color tint) => Mix(Surface, tint, StatusTintAlpha / 255d);

    internal static Color ReadableAccent(Color accent, Color surface, Color text)
    {
        for (var i = 0; i < 10; i++)
        {
            var candidate = Mix(accent, text, i / 10d);
            if (Contrast(candidate, surface) >= 4.5)
                return candidate;
        }
        return text;
    }

    internal static bool TryParseColor(string? hex, out Color color)
    {
        if (hex is { Length: 7 } && hex[0] == '#' &&
            uint.TryParse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb))
        {
            color = Rgb(rgb);
            return true;
        }
        color = default;
        return false;
    }

    internal static Color WithAlpha(Color color, byte alpha) => ColorHelper.FromArgb(alpha, color.R, color.G, color.B);

    /// <summary>
    /// 「极速」档把一层 AcrylicBrush 换成等效的压暗实色：颜色取它的 TintColor，
    /// 不透明度取 TintOpacity（Acrylic 的着色层强度）。刻意不参考 FallbackColor ——
    /// 那是系统不支持毛玻璃时的兜底，拿它当速度档的近似会把半透明遮罩变成一堵实心墙。
    /// </summary>
    internal static Color SpeedTint(AcrylicBrush acrylic) =>
        WithAlpha(acrylic.TintColor, (byte)Math.Round(Math.Clamp(acrylic.TintOpacity, 0d, 1d) * 255d));

    /// <summary>
    /// 设置面板用的不透明压暗：设置抽屉本身要"平"，不能透出后面的内容，
    /// 而它下面那层背景遮罩仍然保持半透明压暗。所以这里单独给一个全不透明的折算式。
    /// </summary>
    internal static Color OpaqueSpeedTint(AcrylicBrush acrylic) => WithAlpha(acrylic.TintColor, 255);

    internal static Color Mix(Color from, Color to, double amount)
    {
        byte Channel(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return ColorHelper.FromArgb(255, Channel(from.R, to.R), Channel(from.G, to.G), Channel(from.B, to.B));
    }

    private static Color Rgb(uint rgb) => ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static double Contrast(Color a, Color b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }
}


