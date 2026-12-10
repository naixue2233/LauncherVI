using System.Text.Json;

namespace LauncherVI.Plugins;

/// <summary>
/// The plugin contract version this assembly implements.
///
/// A plugin declares the contract it was built against in its manifest. The host
/// refuses to load a plugin that asks for a newer contract than it implements, so an
/// old launcher never half-loads a plugin written against a future API.
/// </summary>
public static class PluginContract
{
    /// <summary>
    /// Bumped whenever an existing interface changes shape.
    ///
    /// v2 added <see cref="IOverlaySurfaceProvider"/> / <see cref="IOverlayContext"/> and two
    /// members on <see cref="IPluginHost"/> (<see cref="IPluginHost.Http"/>,
    /// <see cref="IPluginHost.Window"/>). The change is additive, so a v1 plugin still loads;
    /// the version is what lets a v2 plugin say "I need a newer launcher" instead of being
    /// loaded and failing on a missing type.
    ///
    /// v3 added <see cref="IPluginHost.Account"/>. Still additive for compilation, but the
    /// failure mode is worse than a missing type: an old host exposes the interface *without*
    /// that member, so a plugin compiled against v3 loads fine and then throws
    /// <c>MissingMethodException</c> the first time it reads the property. Declaring v3 is
    /// what turns that into a clean "this plugin needs a newer launcher".
    ///
    /// v4 added the theme, window notice, storage, system, events, mods and capability services
    /// on <see cref="IPluginHost"/> (<see cref="IThemeService"/>, <see cref="IPluginHost.Window"/>,
    /// <see cref="IStorageService"/>, <see cref="ISystemService"/>, <see cref="ILauncherEvents"/>,
    /// <see cref="IModProvider"/>, <see cref="ILaunchObserver"/>).
    ///
    /// v5 added <see cref="IPluginHost.Badges"/>: a plugin that shows rank badges asks the host for
    /// the real ones instead of drawing its own copy (the shell's badge carries the metallic foil
    /// animation and follows the window corner style and high contrast).
    /// </summary>
    public const int Version = 5;

    /// <summary>File name every plugin entry assembly uses, so discovery is unambiguous.</summary>
    public const string ManifestFileName = "plugin.json";

    /// <summary>Folder scanned next to the launcher executable.</summary>
    public const string PluginDirectoryName = "plugins";
}

/// <summary>
/// What a plugin tells the launcher about itself, read from <c>plugin.json</c> before
/// the entry assembly is loaded. Everything here must be safe to display as-is.
/// </summary>
public sealed class PluginManifest
{
    /// <summary>Stable identity, e.g. <c>com.example.clock</c>. Used for settings and layout keys.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Human readable name shown in the plugin list.</summary>
    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = "1.0.0";

    public string Author { get; set; } = string.Empty;

    /// <summary>One line describing what the plugin adds.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Entry assembly file name, relative to the plugin folder.</summary>
    public string EntryAssembly { get; set; } = string.Empty;

    /// <summary>Fully qualified type implementing <see cref="ILauncherPlugin"/>.</summary>
    public string EntryType { get; set; } = string.Empty;

    /// <summary>Contract version the plugin was compiled against.</summary>
    public int ContractVersion { get; set; } = PluginContract.Version;

    /// <summary>
    /// Whether a plugin that has never been switched on starts enabled.
    ///
    /// Default <c>true</c>: dropping a folder into <c>plugins/</c> is supposed to do
    /// something. A plugin that goes to the network by itself, or draws over the whole
    /// window, should ship <c>false</c> — it then stays off until the player turns it on in
    /// 设置 → 插件, and that decision is remembered across restarts.
    /// </summary>
    public bool DefaultEnabled { get; set; } = true;

    /// <summary>
    /// Declares that this plugin draws an overlay (<see cref="IOverlaySurfaceProvider"/>).
    ///
    /// The settings list has to be able to name what a plugin <em>is</em> even while it is
    /// switched off, and a disabled plugin is never instantiated — so the kind has to be in
    /// the manifest, not discovered from the object. The host cross-checks it against the
    /// real type at load time and logs a mismatch.
    /// </summary>
    public bool Overlay { get; set; }

    /// <summary>Capabilities the plugin wants. Anything not listed is denied.</summary>
    public List<string> Capabilities { get; set; } = [];

    /// <summary>
    /// Mods this plugin loads into the game, declared as data.
    ///
    /// The settings list has to be able to say what a plugin offers even while it is
    /// switched off (and therefore never instantiated), so the mods live in the manifest
    /// and the host cross-checks them against <see cref="IModProvider"/> at load time.
    /// </summary>
    public List<ModDefinition> Mods { get; set; } = [];

    /// <summary>Declarative widgets. A plugin that only draws from host data can ship these and
    /// no code at all — the host renders them straight from JSON.</summary>
    public List<DeclarativeWidget> Widgets { get; set; } = [];

    /// <summary>True when the plugin asked for <paramref name="capability"/>, ignoring case.</summary>
    public bool HasCapability(string capability) =>
        Capabilities.Any(entry => string.Equals(entry, capability, StringComparison.OrdinalIgnoreCase));

    /// <summary>Declared capabilities this launcher does not know about; logged, never fatal.</summary>
    public IReadOnlyList<string> UnknownCapabilities() =>
        Capabilities.Where(entry => !PluginCapabilities.IsKnown(entry)).ToArray();

    /// <summary>
    /// The plugin's own configuration form, rendered by the launcher's 插件 list menu.
    ///
    /// This lives in the manifest rather than in an interface because the menu has to work
    /// for a plugin that is switched off (and therefore never instantiated) and for a
    /// JSON-only plugin with no code at all. Values are written to the same
    /// <c>settings.json</c> the plugin reads through <see cref="IPluginSettings"/>.
    /// A manifest without this section is legal: the menu then shows only the generic
    /// actions (open folder, enable/disable) instead of an empty form.
    /// </summary>
    public PluginSettingsSection? Settings { get; set; }

    /// <summary>
    /// Whether this manifest is worth trying to load, and if not, why.
    ///
    /// Kept here rather than in the host so the same rule can be exercised by tests
    /// without a UI: a manifest that fails this check must never take the launcher down
    /// with it, and that has to be provable.
    /// </summary>
    public bool IsLoadable(out string reason)
    {
        if (string.IsNullOrWhiteSpace(Id))
        {
            reason = "清单缺少 id";
            return false;
        }
        if (ContractVersion > PluginContract.Version)
        {
            reason = $"需要契约 v{ContractVersion}，当前启动器为 v{PluginContract.Version}";
            return false;
        }
        if (string.IsNullOrWhiteSpace(EntryAssembly))
        {
            reason = "清单缺少入口程序集";
            return false;
        }
        if (string.IsNullOrWhiteSpace(EntryType))
        {
            reason = "清单缺少入口类型";
            return false;
        }

        reason = string.Empty;
        return true;
    }
}

/// <summary>
/// A widget described entirely as data, so "drop the folder in and it works" holds
/// without compiling anything.
/// </summary>
public sealed class DeclarativeWidget
{
    /// <summary>Unique within the plugin.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Display name; may be a plain string or a localized map in <c>titles</c>.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Optional localized titles, keyed by language code (<c>zh-CN</c>, <c>en</c>, …).</summary>
    public Dictionary<string, string> Titles { get; set; } = [];

    public string Glyph { get; set; } = "\uE8A5";

    public double Width { get; set; } = 260;

    public double Height { get; set; } = 96;

    /// <summary>The body to render. Bindings inside use <c>{token}</c> placeholders.</summary>
    public UiNode Body { get; set; } = new();
}
/// <summary>
/// What a plugin lets the player change, declared as data in <c>plugin.json</c>.
///
/// The rules here are deliberately forgiving: an unknown type, a duplicate key or an enum
/// with no options costs that one field, not the whole form and not the plugin. A menu that
/// throws while building itself would take the settings page (and the player's trust) with it.
/// </summary>
public sealed class PluginSettingsSection
{
    /// <summary>Heading above the form. May be localized through <see cref="Titles"/>.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Localized headings, keyed by language code (<c>zh-CN</c>, <c>en</c>, <c>ja</c>, <c>zh-Hant</c>).</summary>
    public Dictionary<string, string> Titles { get; set; } = [];

    public List<PluginSettingDefinition> Fields { get; set; } = [];

    public string TitleFor(string language) => PluginSettingText.Pick(Titles, Title, language);

    /// <summary>
    /// The fields that can actually be rendered, in declaration order, with duplicate keys
    /// dropped (first wins — the one the plugin likely wrote first).
    /// </summary>
    public List<PluginSettingDefinition> UsableFields()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var declared = Fields ?? [];
        var fields = new List<PluginSettingDefinition>(declared.Count);
        foreach (var field in declared)
        {
            if (field is null || !field.IsUsable(out _))
                continue;
            if (!seen.Add(field.Key.Trim()))
                continue;
            fields.Add(field);
        }
        return fields;
    }
}

/// <summary>The four field kinds the host knows how to draw.</summary>
public static class PluginSettingTypes
{
    public const string Bool = "bool";
    public const string Enum = "enum";
    public const string Number = "number";
    public const string String = "string";
}

/// <summary>One row of the declared form.</summary>
public sealed class PluginSettingDefinition
{
    /// <summary>Key in the plugin's settings store; the plugin reads the same string.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>One of <see cref="PluginSettingTypes"/>. Unknown values fall back to <c>string</c>.</summary>
    public string Type { get; set; } = PluginSettingTypes.String;

    /// <summary>
    /// Initial value, written as JSON (so <c>true</c>, <c>100</c> and <c>"100"</c> all work).
    /// Stored as text either way — the store is <c>string → string</c>.
    /// </summary>
    public JsonElement? Default { get; set; }

    /// <summary>Label shown next to the control; localized through <see cref="Labels"/>.</summary>
    public string Label { get; set; } = string.Empty;

    public Dictionary<string, string> Labels { get; set; } = [];

    /// <summary>Optional one-line explanation under the control.</summary>
    public string Hint { get; set; } = string.Empty;

    public Dictionary<string, string> Hints { get; set; } = [];

    /// <summary>Lower bound for <c>number</c>; null = unbounded.</summary>
    public double? Min { get; set; }

    /// <summary>Upper bound for <c>number</c>; null = unbounded.</summary>
    public double? Max { get; set; }

    /// <summary>Step for <c>number</c>; null = the host's default.</summary>
    public double? Step { get; set; }

    /// <summary>Choices for <c>enum</c>. Ignored for the other kinds.</summary>
    public List<PluginSettingOption> Options { get; set; } = [];

    /// <summary>The declared type, normalized to one of <see cref="PluginSettingTypes"/>.</summary>
    public string NormalizedType => Type?.Trim().ToLowerInvariant() switch
    {
        PluginSettingTypes.Bool => PluginSettingTypes.Bool,
        PluginSettingTypes.Enum => PluginSettingTypes.Enum,
        PluginSettingTypes.Number => PluginSettingTypes.Number,
        _ => PluginSettingTypes.String,
    };

    /// <summary>The default value in the string form the settings store uses.</summary>
    public string DefaultText()
    {
        if (Default is not { } value)
            return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            _ => string.Empty,
        };
    }

    /// <summary>Whether this row can be drawn, and if not, why. Never throws.</summary>
    public bool IsUsable(out string reason)
    {
        if (string.IsNullOrWhiteSpace(Key))
        {
            reason = "缺少 key";
            return false;
        }
        if (NormalizedType == PluginSettingTypes.Enum && (Options is null || Options.Count == 0))
        {
            reason = "enum 没有 options";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    public string LabelFor(string language)
    {
        string label = PluginSettingText.Pick(Labels, Label, language);
        return label.Length > 0 ? label : Key;
    }

    public string HintFor(string language) => PluginSettingText.Pick(Hints, Hint, language);
}

/// <summary>One choice of an <c>enum</c> field.</summary>
public sealed class PluginSettingOption
{
    /// <summary>The value written into settings.</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>Label shown in the drop-down; localized through <see cref="Labels"/>.</summary>
    public string Label { get; set; } = string.Empty;

    public Dictionary<string, string> Labels { get; set; } = [];

    public string LabelFor(string language)
    {
        string label = PluginSettingText.Pick(Labels, Label, language);
        return label.Length > 0 ? label : Value;
    }
}

/// <summary>
/// Language lookup shared by every label in a declared form.
///
/// Order: exact code, then the two-letter language, then the first non-empty entry of the
/// map, then the plain single-language property. That way a plugin that only ships
/// <c>zh-CN</c> still reads sensibly in English instead of showing a key name.
/// </summary>
public static class PluginSettingText
{
    public static string Pick(Dictionary<string, string>? map, string fallback, string language)
    {
        if (map is { Count: > 0 })
        {
            if (!string.IsNullOrWhiteSpace(language) && map.TryGetValue(language, out string? exact) &&
                !string.IsNullOrWhiteSpace(exact))
                return exact;

            string two = TwoLetter(language);
            if (two.Length > 0)
            {
                foreach (var pair in map)
                {
                    if (TwoLetter(pair.Key) == two && !string.IsNullOrWhiteSpace(pair.Value))
                        return pair.Value;
                }
            }

            foreach (var pair in map)
            {
                if (!string.IsNullOrWhiteSpace(pair.Value))
                    return pair.Value;
            }
        }
        return fallback ?? string.Empty;
    }

    private static string TwoLetter(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return string.Empty;
        string trimmed = language.Trim();
        int dash = trimmed.IndexOf('-');
        return (dash > 0 ? trimmed[..dash] : trimmed).ToLowerInvariant();
    }
}
