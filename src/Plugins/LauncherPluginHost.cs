using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// Loads plugins from the <c>plugins</c> folder next to the launcher.
///
/// Each plugin gets its own <see cref="AssemblyLoadContext"/> with the contract assembly
/// shared from the launcher, so two plugins can ship different copies of the same
/// dependency without fighting, and unloading one never disturbs another. A plugin that
/// throws — in the constructor, in Initialize, even in its own render callback — is
/// disabled and logged; it never takes the launcher down with it.
/// </summary>
internal sealed class LauncherPluginHost
{
    private readonly List<LoadedPlugin> _plugins = [];
    private readonly Dictionary<string, IPluginSettings> _settings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);
    // 禁用列表文件这次启动前是否存在：不存在 = 首次运行，默认把所有插件关掉。
    private bool _disabledListExisted;
    private readonly LauncherPluginServices _services;
    private readonly PluginAccountService _account;
    private bool _started;

    /// <summary>
    /// Palette brushes replaced by plugins, keyed by palette key. The first plugin to claim
    /// a key wins; a later claim is refused and logged rather than silently fighting.
    /// </summary>
    private readonly Dictionary<string, (string PluginId, Windows.UI.Color Color)> _brushOverrides =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised after <see cref="_brushOverrides"/> changed, so the window can repaint.</summary>
    internal Action? ThemeOverridesChanged;

    private bool _inThemeNotification;

    /// <summary>The shared language / repository bus for this window.</summary>
    internal PluginEventBus Events => _services.Events;

    internal LauncherPluginHost(LauncherPluginServices services)
    {
        _services = services;
        // One instance for the whole session: a plugin may keep the reference it got in
        // Initialize, so replacing the object later would silently stop its Changed event.
        _account = new PluginAccountService();
        LoadDisabledList();
        LoadPreferences();
    }

    /// <summary>
    /// Network access handed to every plugin, so plugin traffic obeys the player's 连接
    /// settings. Assigned by the window before <see cref="Start"/>; plugins loaded without
    /// it get a direct-connection fallback rather than a null.
    /// </summary>
    internal IHttpAccess Http { get; set; } = new PluginHttpAccess();

    /// <summary>Window foreground / minimisation state handed to every plugin.</summary>
    internal IHostWindowState Window { get; set; } = new HostWindowState();

    /// <summary>The account capability every plugin sees as <see cref="IPluginHost.Account"/>.</summary>
    internal IPluginAccount Account => _account;

    /// <summary>
    /// The window points the capability at "where the current account lives". Called once,
    /// before <see cref="Start"/>, so plugins can already read it from Initialize.
    /// </summary>
    internal void AttachAccount(Func<LauncherAccount?> current) => _account.SetSource(current);

    /// <summary>
    /// Tell the loaded plugins that the account switched (sign-in / sign-out / another
    /// account). Only subscribers of <see cref="IPluginAccount.Changed"/> hear it, each one
    /// isolated: a faulty handler must not stop the others, nor reach the account UI.
    /// </summary>
    internal void NotifyAccountChanged() => _account.Publish();

    internal IReadOnlyList<LoadedPlugin> Plugins => _plugins;

    // ---- user-facing management -------------------------------------------------

    private static string DisabledListPath()
    {
        string dataDir = LauncherPaths.DataDir;
        return Path.Combine(dataDir, "plugins-disabled.json");
    }

    private void LoadDisabledList()
    {
        try
        {
            string path = DisabledListPath();
            _disabledListExisted = File.Exists(path);
            if (!_disabledListExisted)
                return;
            using var stream = File.OpenRead(path);
            if (System.Text.Json.JsonSerializer.Deserialize<List<string>>(stream, PluginJson.Options) is { } ids)
            {
                foreach (string id in ids)
                    if (id.Length > 0)
                        _disabled.Add(id);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException)
        {
            LauncherLog.Write("plugins", $"禁用列表读取失败：{error.Message}");
        }
    }

    private void SaveDisabledList()
    {
        try
        {
            string path = DisabledListPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = File.Create(path);
            System.Text.Json.JsonSerializer.Serialize(stream, _disabled.ToList(), PluginJson.Options);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"禁用列表写入失败：{error.Message}");
        }
    }

    internal bool IsDisabled(string pluginId) => _disabled.Contains(pluginId);

    // ---- small on/off preferences shared by the plugin page ----------------------

    private readonly Dictionary<string, bool> _prefs = new(StringComparer.OrdinalIgnoreCase);

    private static string PreferencesPath() =>
        Path.Combine(LauncherPaths.DataDir, "plugins-prefs.json");

    private void LoadPreferences()
    {
        try
        {
            string path = PreferencesPath();
            if (!File.Exists(path))
                return;
            using var stream = File.OpenRead(path);
            if (System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, bool>>(stream,
                    PluginJson.Options) is { } stored)
            {
                foreach (var pair in stored)
                    _prefs[pair.Key] = pair.Value;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException)
        {
            LauncherLog.Write("plugins", $"插件偏好读取失败：{error.Message}");
        }
    }

    private void SavePreferences()
    {
        try
        {
            string path = PreferencesPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = File.Create(path);
            System.Text.Json.JsonSerializer.Serialize(stream, _prefs, PluginJson.Options);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"插件偏好写入失败：{error.Message}");
        }
    }

    internal bool GetPreference(string key, bool fallback) =>
        _prefs.TryGetValue(key, out bool value) ? value : fallback;

    internal void SetPreference(string key, bool value)
    {
        _prefs[key] = value;
        SavePreferences();
    }

    /// <summary>Preference key for "do not warn again before removing a plugin".</summary>
    internal const string SkipRemoveWarningKey = "skipRemoveWarning";

    /// <summary>
    /// Preference key recording that the player explicitly turned a plugin on or off.
    /// A <c>defaultEnabled: false</c> plugin stays off until this says otherwise.
    /// </summary>
    private static string EnabledPreferenceKey(string pluginId) => $"plugin:{pluginId}:enabled";

    /// <summary>Preference key for the built-in home canvas being switched on.</summary>
    internal const string CanvasEnabledKey = "canvasEnabled";

    /// <summary>Preference key: let plugins append arguments, environment and files to a launch.</summary>
    internal const string AllowModsKey = "allowMods";

    /// <summary>Preference key: let plugins replace palette brushes.</summary>
    internal const string AllowThemeOverridesKey = "allowThemeOverrides";

    /// <summary>Preference key: let plugins read and write their own data folder.</summary>
    internal const string AllowStorageKey = "allowStorage";

    internal bool AllowMods => GetPreference(AllowModsKey, true);

    internal bool AllowThemeOverrides => GetPreference(AllowThemeOverridesKey, true);

    internal bool AllowStorage => GetPreference(AllowStorageKey, true);

    internal void SetAllowMods(bool value) => SetPreference(AllowModsKey, value);

    internal void SetAllowThemeOverrides(bool value) => SetPreference(AllowThemeOverridesKey, value);

    internal void SetAllowStorage(bool value) => SetPreference(AllowStorageKey, value);

    /// <summary>
    /// Turn a plugin on or off. A disabled plugin contributes no widgets; the choice is
    /// remembered so it stays off on the next start. Turning one back on reloads it in
    /// place, so no restart is needed.
    /// </summary>
    internal bool SetEnabled(string pluginId, bool enabled)
    {
        var plugin = _plugins.FirstOrDefault(candidate =>
            string.Equals(candidate.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (plugin is null)
            return false;

        if (enabled)
        {
            SetPreference(EnabledPreferenceKey(pluginId), true);
            if (_disabled.Remove(pluginId))
                SaveDisabledList();
            if (plugin.Enabled) return true;
            string folder = plugin.Folder;
            bool isBuiltIn = plugin.IsBuiltIn;
            plugin.ReleaseReferences();
            _plugins.Remove(plugin);
            LoadOne(folder, isBuiltIn: isBuiltIn);
            return _plugins.Any(candidate => candidate.Enabled &&
                string.Equals(candidate.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        }

        _disabled.Add(pluginId);
        SetPreference(EnabledPreferenceKey(pluginId), false);
        SaveDisabledList();
        plugin.UserDisabled = true;
        plugin.Enabled = false;
        // Unload the assembly as well, so "disabled" also means "not resident".
        plugin.ReleaseReferences();
        return true;
    }

    /// <summary>Copy a plugin folder (or a folder containing one) into user <c>plugins/</c>.</summary>
    internal (bool Ok, string Message) Install(string sourceDirectory)
    {
        try
        {
            if (!Directory.Exists(sourceDirectory))
                return (false, "目录不存在");

            // Accept either the plugin folder itself or a parent that contains it.
            string root = File.Exists(Path.Combine(sourceDirectory, PluginContract.ManifestFileName))
                ? sourceDirectory
                : FindManifestParent(sourceDirectory);
            if (root.Length == 0)
                return (false, $"没有找到 {PluginContract.ManifestFileName}");

            try
            {
                using var stream = File.OpenRead(Path.Combine(root, PluginContract.ManifestFileName));
                var incoming = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options);
                if (incoming is not null && incoming.Id.Length > 0
                    && _plugins.Any(p => p.IsBuiltIn && string.Equals(p.Manifest.Id, incoming.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    return (false, $"与内置插件 {incoming.Id} 冲突，无法覆盖内置插件");
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                // Let LoadOne report invalid manifest after copy if unreadable, unless another copy failed.
            }

            string userRoot = UserPluginRoot();
            string name = Path.GetFileName(root);
            string target = Path.Combine(userRoot, name);
            if (Directory.Exists(target))
                return (false, $"已存在同名插件目录：{name}");

            Directory.CreateDirectory(userRoot);
            CopyTree(root, target);
            ScanForNew();
            return (true, $"已安装：{Path.GetFileName(target)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (false, error.Message);
        }
    }

    private static string FindManifestParent(string directory)
    {
        try
        {
            foreach (string child in Directory.GetDirectories(directory))
            {
                if (File.Exists(Path.Combine(child, PluginContract.ManifestFileName)))
                    return child;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
        return string.Empty;
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (string child in Directory.GetDirectories(source))
            CopyTree(child, Path.Combine(destination, Path.GetFileName(child)));
    }

    /// <summary>
    /// Remove a plugin from disk.
    ///
    /// A loaded assembly cannot be deleted on Windows, so the folder is renamed out of
    /// the scan path and deleted on the next start. The entry disappears immediately.
    /// </summary>
    internal (bool Ok, string Message) Remove(string pluginId)
    {
        var plugin = _plugins.FirstOrDefault(candidate =>
            string.Equals(candidate.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (plugin is null)
            return (false, "没有找到插件");
        if (plugin.IsBuiltIn)
            return (false, "内置插件随启动器分发，请使用开关停用");

        try
        {
            // Drop the live plugin first: unloading frees the assembly so the files can be
            // deleted right away instead of waiting for the next start.
            string folder = plugin.Folder;
            plugin.ReleaseReferences();
            plugin.Enabled = false;

            _plugins.Remove(plugin);
            _disabled.Remove(pluginId);
            SaveDisabledList();
            _settings.Remove(pluginId);

            // Let the GC finish the unload before touching the files on disk.
            GC.Collect();
            GC.WaitForPendingFinalizers();

            try
            {
                Directory.Delete(folder, recursive: true);
                return (true, "已移除");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Still locked (a plugin may hold a file handle). Park the folder outside
                // the scan path and say so plainly.
                string? parent = Path.GetDirectoryName(folder);
                if (parent is not null)
                {
                    string marker = Path.Combine(parent,
                        $".removed-{Path.GetFileName(folder)}-{DateTime.Now:yyyyMMddHHmmss}");
                    try
                    {
                        Directory.Move(folder, marker);
                        return (true, "已移除（文件将在下次启动时清理）");
                    }
                    catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
                    {
                        return (true, $"已停用；文件被占用，重启启动器后会再尝试删除（{moveError.Message}）");
                    }
                }
                return (true, $"已停用；文件删除失败（{error.Message}）");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (false, error.Message);
        }
    }

    /// <summary>Delete folders left behind by an earlier <see cref="Remove"/>.</summary>
    internal void CleanupRemoved()
    {
        foreach (var (root, _) in PluginScanRoots())
        {
            try
            {
                if (!Directory.Exists(root))
                    continue;
                foreach (string dir in Directory.GetDirectories(root, ".removed-*"))
                {
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        LauncherLog.Write("plugins", $"已清理残留插件目录：{Path.GetFileName(dir)}");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        // Still locked; try again next time.
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal static string PluginRootForManagement() => UserPluginRoot();

    internal static string BuiltInPluginRoot() =>
        Path.Combine(AppContext.BaseDirectory, PluginContract.PluginDirectoryName);

    internal static string UserPluginRoot() =>
        Path.Combine(LauncherPaths.DataDir, PluginContract.PluginDirectoryName);

    internal static string PluginRoot() => BuiltInPluginRoot();

    internal static IReadOnlyList<(string Root, bool IsBuiltIn)> PluginScanRoots()
    {
        string builtIn = BuiltInPluginRoot();
        string user = UserPluginRoot();
        string normBuiltIn = Path.GetFullPath(builtIn).TrimEnd('\\', '/');
        string normUser = Path.GetFullPath(user).TrimEnd('\\', '/');
        if (string.Equals(normBuiltIn, normUser, StringComparison.OrdinalIgnoreCase))
            return [(builtIn, true)];
        return [(builtIn, true), (user, false)];
    }

    /// <summary>Discover, validate and initialize every plugin. Never throws.</summary>
    internal void Start()
    {
        if (_started)
            return;
        _started = true;
        var discovered = ScanForNew(initiallyDisabled: !_disabledListExisted);
        if (!_disabledListExisted && discovered.Count > 0)
            SaveDisabledList();
    }

    /// <summary>
    /// Pick up plugin folders added while the launcher is running.
    ///
    /// This is what makes "drop the folder in and it works" true: the launcher re-scans
    /// whenever its window becomes active, so a plugin copied into <c>plugins/</c> shows
    /// up without restarting. Already loaded ids are skipped.
    /// </summary>
    internal List<LoadedPlugin> ScanForNew(bool initiallyDisabled = false)
    {
        var added = new List<LoadedPlugin>();
        foreach (var (root, isBuiltIn) in PluginScanRoots())
        {
            try
            {
                if (!Directory.Exists(root))
                    continue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                LauncherLog.Write("plugins", $"无法读取插件目录：{error.Message}");
                continue;
            }

            string[] folders;
            try
            {
                folders = Directory.GetDirectories(root);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LauncherLog.Write("plugins", $"枚举插件失败：{error.Message}");
                continue;
            }

            Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
            foreach (string folder in folders)
            {
                if (Path.GetFileName(folder).StartsWith(".removed-", StringComparison.OrdinalIgnoreCase))
                    continue;
                int before = _plugins.Count;
                if (IsAlreadyLoaded(folder))
                    continue;
                LoadOne(folder, initiallyDisabled, isBuiltIn);
                if (_plugins.Count > before)
                    added.Add(_plugins[^1]);
            }
        }

        if (added.Count > 0)
            LauncherLog.Write("plugins",
                $"新增插件 {added.Count} 个，当前可用 {_plugins.Count(p => p.Enabled)} 个");
        return added;
    }

    private bool IsAlreadyLoaded(string folder)
    {
        string name = Path.GetFileName(folder);
        if (_plugins.Any(plugin => string.Equals(plugin.Folder, folder, StringComparison.OrdinalIgnoreCase)))
            return true;

        // A folder that has no manifest yet is not a plugin; leave it alone silently.
        string manifestPath = Path.Combine(folder, PluginContract.ManifestFileName);
        if (!File.Exists(manifestPath))
            return true;

        try
        {
            using var stream = File.OpenRead(manifestPath);
            var manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options);
            if (manifest is not null && manifest.Id.Length > 0 &&
                _plugins.Any(plugin => string.Equals(plugin.Manifest.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException or InvalidDataException)
        {
            // Fall through: LoadOne reports the parse error with the folder name.
        }

        _ = name;
        return false;
    }

    private void LoadOne(string folder, bool initiallyDisabled = false, bool isBuiltIn = false)
    {
        string name = Path.GetFileName(folder);
        string manifestPath = Path.Combine(folder, PluginContract.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            LauncherLog.Write("plugins", $"{name}：缺少 {PluginContract.ManifestFileName}，已跳过");
            return;
        }

        PluginManifest manifest;
        try
        {
            using var stream = File.OpenRead(manifestPath);
            manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options)
                       ?? throw new InvalidDataException("清单为空");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Text.Json.JsonException or InvalidDataException)
        {
            LauncherLog.Write("plugins", $"{name}：清单解析失败 —— {error.Message}");
            return;
        }

        // 清单校验规则放在契约里（PluginManifest.IsLoadable），测试与宿主共用同一份判定。
        if (!manifest.IsLoadable(out string reason))
        {
            LauncherLog.Write("plugins", $"{name}：{reason}，已跳过");
            return;
        }
        if (_plugins.Any(p => string.Equals(p.Manifest.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
        {
            LauncherLog.Write("plugins", $"{name}：插件 id {manifest.Id} 重复，已跳过");
            return;
        }

        var loaded = new LoadedPlugin(manifest, folder, isBuiltIn);

        // A plugin the player switched off is remembered by id and never instantiated.
        if (initiallyDisabled) _disabled.Add(manifest.Id);
        // 清单声明 defaultEnabled:false 的插件（联网 / 覆盖全窗的那种）装进去先关着，
        // 由玩家在设置里自己打开；打开过的记录在 plugins-prefs.json，所以它不会
        // 下一次启动又悄悄自己亮起来。
        if (!manifest.DefaultEnabled && !GetPreference(EnabledPreferenceKey(manifest.Id), false))
            _disabled.Add(manifest.Id);
        if (_disabled.Contains(manifest.Id))
        {
            loaded.UserDisabled = true;
            loaded.Enabled = false;
            _plugins.Add(loaded);
            return;
        }

        // A manifest-only plugin declares its widgets as data. It has no code to load,
        // which is what makes "drop the folder in and it works" true.
        if (manifest.EntryAssembly.Length == 0)
        {
            loaded.DeclarativeWidgets.AddRange(manifest.Widgets);
            loaded.Enabled = true;
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：已加载声明式插件（{manifest.Widgets.Count} 个组件）");
            return;
        }

        string assemblyPath = Path.GetFullPath(Path.Combine(folder, manifest.EntryAssembly));
        // 清单里的 entryAssembly 是插件自己写的，不能让它把加载路径指到插件目录外面：
        // "..\..\..\Windows\System32\x.dll" 这种一样是合法相对路径。
        if (!LauncherPaths.TryResolveInside(Path.GetFullPath(folder), assemblyPath, out _))
        {
            loaded.Error = $"入口程序集越出插件目录：{manifest.EntryAssembly}";
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：{loaded.Error}");
            return;
        }
        if (!File.Exists(assemblyPath))
        {
            loaded.Error = $"入口程序集不存在：{manifest.EntryAssembly}";
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：{loaded.Error}");
            return;
        }

        try
        {
            var context = new PluginLoadContext(assemblyPath);
            var assembly = context.LoadFromAssemblyPath(assemblyPath);
            string typeName = manifest.EntryType.Length > 0
                ? manifest.EntryType
                : assembly.GetTypes().FirstOrDefault(t => typeof(ILauncherPlugin).IsAssignableFrom(t))?.FullName
                  ?? string.Empty;
            if (typeName.Length == 0)
                throw new InvalidOperationException("没有找到实现 ILauncherPlugin 的类型");

            if (assembly.GetType(typeName) is not { } type)
                throw new InvalidOperationException($"找不到类型 {typeName}");

            // The plugin compiled against its own copy of the contract; if the load
            // context handed it a different Assembly, the instance fails this cast and
            // the mismatch is worth naming exactly.
            if (Activator.CreateInstance(type) is not ILauncherPlugin instance)
            {
                string contract = typeof(ILauncherPlugin).Assembly.GetName().Version?.ToString() ?? "?";
                throw new InvalidOperationException(
                    $"{typeName} 未实现本启动器加载的插件契约（契约程序集 v{contract}）。" +
                    "插件应当只引用 LauncherVI.PluginApi，且不要自带它的副本。");
            }

            loaded.Context = context;
            loaded.Instance = instance;
            loaded.Enabled = true;

            var widgetProvider = instance as IWidgetProvider;
            if (widgetProvider is not null)
            {
                foreach (var descriptor in widgetProvider.GetWidgets())
                    loaded.CodeWidgets.Add(descriptor);
            }
            if (instance is ICommandProvider commandProvider)
                loaded.Commands.AddRange(commandProvider.GetCommands());
            if (instance is ISurfaceProvider surfaceProvider)
                loaded.SurfaceProvider = surfaceProvider;
            if (instance is IOverlaySurfaceProvider overlayProvider)
                loaded.OverlayProvider = overlayProvider;
            if (manifest.Overlay && loaded.OverlayProvider is null)
                LauncherLog.Write("plugins",
                    $"{manifest.Id}：清单写着 overlay=true，但入口类型没有实现 IOverlaySurfaceProvider");
            if (instance is IModProvider modProvider)
            {
                loaded.ModProvider = modProvider;
                CrossCheckMods(manifest, modProvider);
            }
            if (instance is ILaunchObserver launchObserver)
                loaded.LaunchObserver = launchObserver;

            var facade = new PluginHostFacade(manifest, _services, _settings, this);
            loaded.Theme = facade.ThemeService;

            instance.Initialize(facade);
            _plugins.Add(loaded);

            // A theme plugin's brushes must be back in place before the next paint, and the
            // values live in its settings, so restoring never needs the plugin to be asked.
            RestoreBrushOverrides(manifest, SettingsFor(manifest.Id));

            LauncherLog.Write("plugins",
                $"{name}：已加载（{loaded.CodeWidgets.Count} 个组件，{loaded.Commands.Count} 个命令）");
            foreach (string unknown in manifest.UnknownCapabilities())
                LauncherLog.Write("plugins", $"{name}：未知能力 {unknown}，已按拒绝处理");
        }
        catch (Exception error)
        {
            loaded.Enabled = false;
            loaded.Error = error.Message;
            _plugins.Add(loaded);
            LauncherLog.Write("plugins", $"{name}：加载失败 —— {error}");
        }
    }

    /// <summary>
    /// Compares what the manifest promises with what the plugin actually offers.
    ///
    /// The settings page reads the manifest while the plugin may be switched off, so the two
    /// lists can drift apart after an edit. Neither side is fatal: the plugin's own list is
    /// the truth for launching, and the difference is only worth a log line.
    /// </summary>
    private static void CrossCheckMods(PluginManifest manifest, IModProvider provider)
    {
        try
        {
            var offered = provider.GetMods()
                .Where(mod => mod.Id.Length > 0)
                .Select(mod => mod.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var declared = manifest.Mods
                .Where(mod => mod.Id.Length > 0)
                .Select(mod => mod.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string id in offered.Except(declared, StringComparer.OrdinalIgnoreCase))
                LauncherLog.Write("plugins", $"{manifest.Id}：Mod {id} 没有写进清单，设置页看不到");
            foreach (string id in declared.Except(offered, StringComparer.OrdinalIgnoreCase))
                LauncherLog.Write("plugins", $"{manifest.Id}：清单里的 Mod {id} 运行时不提供");
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"{manifest.Id}：Mod 清单校验失败 —— {error.Message}");
        }
    }

    internal IPluginSettings SettingsFor(string pluginId)
    {
        if (_settings.TryGetValue(pluginId, out var existing))
            return existing;
        var created = new PluginSettingsStore(pluginId);
        _settings[pluginId] = created;
        return created;
    }

    /// <summary>
    /// Tell one running plugin that its settings file changed.
    ///
    /// Only plugins that implement <see cref="IPluginSettingsObserver"/> hear about it; the
    /// rest just read the new values next time they are loaded. Nothing here is allowed to
    /// propagate: a plugin that throws while applying a setting must not take the settings
    /// page (or the launcher) with it.
    /// </summary>
    internal void NotifySettingsChanged(string pluginId)
    {
        var plugin = FindPlugin(pluginId);
        if (plugin is null || !plugin.Enabled || plugin.Instance is not IPluginSettingsObserver observer)
            return;

        try
        {
            observer.OnSettingsChanged();
            LauncherLog.Write("plugins", $"{pluginId}：设置已更新并在运行中生效");
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"{pluginId}：应用新设置失败 —— {error.Message}");
        }
    }

    /// <summary>
    /// Unload and load one plugin again in place. This is the fallback for a plugin that
    /// does not observe settings changes (and for a manifest edited by hand on disk): the
    /// player gets the new behaviour without restarting the launcher.
    /// </summary>
    internal bool Reload(string pluginId)
    {
        var plugin = FindPlugin(pluginId);
        if (plugin is null || !plugin.Enabled)
            return false;

        string folder = plugin.Folder;
        bool isBuiltIn = plugin.IsBuiltIn;
        plugin.ReleaseReferences();
        _plugins.Remove(plugin);
        LoadOne(folder, isBuiltIn: isBuiltIn);
        return _plugins.Any(candidate => candidate.Enabled &&
            string.Equals(candidate.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
    }

    private LoadedPlugin? FindPlugin(string pluginId) =>
        _plugins.FirstOrDefault(candidate =>
            string.Equals(candidate.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Enabled plugins that provide a live UI surface.</summary>
    internal IEnumerable<LoadedPlugin> SurfacePlugins() =>
        _plugins.Where(plugin => plugin.Enabled && plugin.SurfaceProvider is not null);

    /// <summary>
    /// Enabled plugins that draw an overlay above the home screen. Unlike surfaces these
    /// stack — every one of them is mounted.
    /// </summary>
    internal IEnumerable<LoadedPlugin> OverlayPlugins() =>
        _plugins.Where(plugin => plugin.Enabled && plugin.OverlayProvider is not null);

    /// <summary>Every widget contributed by a working plugin, already namespaced.</summary>
    internal IEnumerable<(LoadedPlugin Plugin, WidgetDescriptor Descriptor)> AllWidgets()
    {
        foreach (var plugin in _plugins)
        {
            if (!plugin.Enabled)
                continue;
            foreach (var descriptor in plugin.CodeWidgets)
                yield return (plugin, descriptor);
        }
    }

    // ---- capabilities -----------------------------------------------------------

    internal IPluginLog LogFor(string pluginId) => new PluginLogger(pluginId);

    internal string FolderFor(string pluginId) =>
        _plugins.FirstOrDefault(plugin =>
            string.Equals(plugin.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))?.Folder
        ?? PluginRoot();

    internal bool CanThemeOverride(PluginManifest manifest, out string reason)
    {
        if (!manifest.HasCapability(PluginCapabilities.ThemeOverride))
        {
            reason = $"清单没有声明 {PluginCapabilities.ThemeOverride}";
            return false;
        }
        if (!AllowThemeOverrides)
        {
            reason = "玩家在设置里关掉了「允许插件改主题」";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    internal bool CanLoadMods(PluginManifest manifest, out string reason)
    {
        if (!manifest.HasCapability(PluginCapabilities.ModsLaunch))
        {
            reason = $"清单没有声明 {PluginCapabilities.ModsLaunch}";
            return false;
        }
        if (!AllowMods)
        {
            reason = "玩家在设置里关掉了「允许插件挂载 Mod」";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    internal bool CanUseStorage(PluginManifest manifest, out string reason)
    {
        if (!manifest.HasCapability(PluginCapabilities.StorageWrite))
        {
            reason = $"清单没有声明 {PluginCapabilities.StorageWrite}";
            return false;
        }
        if (!AllowStorage)
        {
            reason = "玩家在设置里关掉了「允许插件写自己的数据目录」";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    // ---- theme overrides --------------------------------------------------------

    private static string OverrideSettingKey(string brushKey) => "theme.brush." + brushKey;

    private static string FormatColor(Windows.UI.Color color) =>
        $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";

    internal static bool TryParseColor(string text, out Windows.UI.Color color)
    {
        color = default;
        string value = text.Trim().TrimStart('#');
        if (value.Length == 6)
            value = "FF" + value;
        if (value.Length != 8 ||
            !uint.TryParse(value, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint packed))
            return false;
        color = Windows.UI.Color.FromArgb(
            (byte)(packed >> 24), (byte)(packed >> 16), (byte)(packed >> 8), (byte)packed);
        return true;
    }

    internal IReadOnlyDictionary<string, Windows.UI.Color> OverridesOf(string pluginId)
    {
        var result = new Dictionary<string, Windows.UI.Color>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, entry) in _brushOverrides)
        {
            if (string.Equals(entry.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                result[key] = entry.Color;
        }
        return result;
    }

    /// <summary>Every override, for the window to paint and for a theme plugin to read back.</summary>
    internal IReadOnlyDictionary<string, Windows.UI.Color> AllBrushOverrides()
    {
        var result = new Dictionary<string, Windows.UI.Color>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, entry) in _brushOverrides)
            result[key] = entry.Color;
        return result;
    }

    /// <summary>What the window should paint <paramref name="brushKey"/> with, if a plugin claimed it.</summary>
    internal Windows.UI.Color? BrushOverrideFor(string brushKey) =>
        _brushOverrides.TryGetValue(brushKey, out var entry) ? entry.Color : null;

    internal void SetBrushOverride(string pluginId, string brushKey, Windows.UI.Color color, IPluginSettings settings)
    {
        if (_brushOverrides.TryGetValue(brushKey, out var existing) &&
            !string.Equals(existing.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
        {
            LauncherLog.Write("plugins", $"{pluginId}：{brushKey} 已被 {existing.PluginId} 占用，先到先得");
            return;
        }

        _brushOverrides[brushKey] = (pluginId, color);
        settings.Set(OverrideSettingKey(brushKey), FormatColor(color));
        settings.Save();
        RequestRepaint();
    }

    internal bool ClearBrushOverride(string pluginId, string brushKey, IPluginSettings settings)
    {
        if (!_brushOverrides.TryGetValue(brushKey, out var existing) ||
            !string.Equals(existing.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
            return false;

        _brushOverrides.Remove(brushKey);
        settings.Set(OverrideSettingKey(brushKey), string.Empty);
        settings.Save();
        RequestRepaint();
        return true;
    }

    internal void ClearBrushOverrides(string pluginId, IPluginSettings settings)
    {
        var mine = _brushOverrides
            .Where(pair => string.Equals(pair.Value.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)
            .ToArray();
        if (mine.Length == 0)
            return;

        foreach (string key in mine)
        {
            _brushOverrides.Remove(key);
            settings.Set(OverrideSettingKey(key), string.Empty);
        }
        settings.Save();
        RequestRepaint();
    }

    /// <summary>
    /// Repaints the shell for a brush change, but never while a theme notification is in
    /// flight: a handler that restyles a brush would otherwise re-enter the same repaint.
    /// </summary>
    private void RequestRepaint()
    {
        if (_inThemeNotification)
            return;
        ThemeOverridesChanged?.Invoke();
    }

    /// <summary>Reads the overrides a theme plugin stored last time, without waking the plugin.</summary>
    internal void RestoreBrushOverrides(PluginManifest manifest, IPluginSettings settings)
    {
        if (!AllowThemeOverrides || !manifest.HasCapability(PluginCapabilities.ThemeOverride))
            return;
        if (settings is not PluginSettingsStore store)
            return;

        foreach (var (key, value) in store.Snapshot())
        {
            if (!key.StartsWith("theme.brush.", StringComparison.OrdinalIgnoreCase))
                continue;
            string brushKey = key["theme.brush.".Length..];
            if (!PluginPaletteKeys.IsOverridable(brushKey) || !TryParseColor(value, out var color))
                continue;
            if (_brushOverrides.TryGetValue(brushKey, out var existing) &&
                !string.Equals(existing.PluginId, manifest.Id, StringComparison.OrdinalIgnoreCase))
                continue;
            _brushOverrides[brushKey] = (manifest.Id, color);
        }
    }

    internal void RaiseThemeChanged()
    {
        if (_inThemeNotification)
            return;
        _inThemeNotification = true;
        try
        {
            foreach (var plugin in _plugins.Where(candidate => candidate.Enabled && candidate.Theme is not null))
                plugin.Theme!.RaiseChanged();
        }
        finally
        {
            _inThemeNotification = false;
        }
    }

    // ---- mods -------------------------------------------------------------------

    internal IReadOnlyList<ModDefinition> ModsFor(string pluginId)
    {
        var result = new List<ModDefinition>();
        foreach (var plugin in _plugins)
        {
            if (!string.Equals(plugin.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))
                continue;
            result.AddRange(plugin.Manifest.Mods);
            if (plugin.ModProvider is { } provider)
            {
                try
                {
                    result.AddRange(provider.GetMods());
                }
                catch (Exception error)
                {
                    LauncherLog.Write("plugins", $"{pluginId}：GetMods 失败 —— {error.Message}");
                }
            }
        }
        return result;
    }

    /// <summary>Everything the settings page needs to show a plugin's mods without loading it.</summary>
    internal IReadOnlyList<ModDefinition> AllDeclaredMods()
    {
        var result = new List<ModDefinition>();
        foreach (var plugin in _plugins)
        {
            result.AddRange(plugin.Manifest.Mods);
            if (plugin.ModProvider is { } provider)
            {
                try
                {
                    result.AddRange(provider.GetMods());
                }
                catch (Exception error)
                {
                    LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：GetMods 失败 —— {error.Message}");
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Lets every enabled mod plugin contribute to the launch that is about to happen.
    ///
    /// Returns the lines the caller should write into the launch job log. File actions are
    /// confined to the game directory; anything that resolves outside it is dropped and
    /// logged, so a plugin cannot use a mod as a way to write anywhere.
    /// </summary>
    internal List<string> ApplyMods(LauncherVI.Engine.LaunchPlan plan, string repositoryId,
        string repositoryName, string repositoryVersion)
    {
        var notes = new List<string>();
        if (!AllowMods)
            return notes;

        foreach (var plugin in _plugins)
        {
            if (!plugin.Enabled || plugin.ModProvider is null)
                continue;
            if (!CanLoadMods(plugin.Manifest, out string reason))
            {
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：不参与本次启动 —— {reason}");
                continue;
            }

            ModContribution? contribution;
            try
            {
                var context = new ModLaunchContext
                {
                    RepositoryId = repositoryId,
                    RepositoryName = repositoryName,
                    RepositoryVersion = repositoryVersion,
                    GameExecutable = plan.Exe,
                    GameDirectory = plan.Workdir,
                    Arguments = plan.Args.ToArray(),
                    Environment = new Dictionary<string, string>(plan.Env, StringComparer.Ordinal),
                    Settings = SettingsFor(plugin.Manifest.Id),
                    Log = LogFor(plugin.Manifest.Id),
                };
                contribution = plugin.ModProvider.Contribute(context);
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：Mod 贡献失败 —— {error}");
                notes.Add($"{plugin.Manifest.Id} 的 Mod 未能加载：{error.Message}");
                continue;
            }

            if (contribution is null || contribution.IsEmpty)
                continue;

            foreach (string argument in contribution.Arguments)
            {
                if (argument.Length == 0)
                    continue;
                if (!plan.Args.Contains(argument, StringComparer.Ordinal))
                    plan.Args.Add(argument);
            }

            foreach (var (name, value) in contribution.Environment)
            {
                if (name.Length > 0)
                    plan.Env[name] = value;
            }

            foreach (ModFileAction action in contribution.Files)
            {
                string failure = ApplyModFileAction(plan.Workdir, action);
                if (failure.Length > 0)
                {
                    LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：{failure}");
                    notes.Add($"{plugin.Manifest.Id}：{failure}");
                }
            }

            foreach (string note in contribution.Notes)
                notes.Add($"{plugin.Manifest.Id}：{note}");

            notes.Add($"{plugin.Manifest.Id}：Mod 已加载（{contribution.Arguments.Count} 个参数，"
                      + $"{contribution.Environment.Count} 个环境变量，{contribution.Files.Count} 个文件操作）");
            LauncherLog.Write("plugins",
                $"{plugin.Manifest.Id}：本次启动追加 {contribution.Arguments.Count} 个参数、"
                + $"{contribution.Environment.Count} 个环境变量、{contribution.Files.Count} 个文件操作");
        }

        return notes;
    }

    /// <summary>Applies one file step inside the game directory. Returns an error, or empty.</summary>
    internal static string ApplyModFileAction(string gameDirectory, ModFileAction action)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
            return "游戏目录未知，文件操作已跳过";

        string root;
        try
        {
            root = Path.GetFullPath(gameDirectory);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"游戏目录无效：{error.Message}";
        }

        string target;
        try
        {
            target = Path.GetFullPath(Path.Combine(root, action.RelativeTarget ?? string.Empty));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"目标路径无效：{action.RelativeTarget}";
        }

        if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return $"拒绝越界写入：{action.RelativeTarget}";

        try
        {
            switch (action.Kind)
            {
                case ModFileActionKind.Copy:
                    if (string.IsNullOrWhiteSpace(action.SourcePath) || !File.Exists(action.SourcePath))
                        return $"源文件不存在：{action.SourcePath}";
                    if (File.Exists(target) && !action.Overwrite)
                        return string.Empty;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(action.SourcePath, target, overwrite: action.Overwrite);
                    return string.Empty;

                case ModFileActionKind.EnsureDirectory:
                case ModFileActionKind.TouchDirectory:
                    Directory.CreateDirectory(target);
                    return string.Empty;

                case ModFileActionKind.Delete:
                    if (File.Exists(target))
                        File.Delete(target);
                    else if (Directory.Exists(target))
                        Directory.Delete(target, recursive: true);
                    return string.Empty;

                default:
                    return $"未知文件操作：{action.Kind}";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException)
        {
            return $"文件操作失败（{action.RelativeTarget}）：{error.Message}";
        }
    }

    // ---- launch observers -------------------------------------------------------

    internal void NotifyLaunching(LaunchSessionInfo session)
    {
        foreach (var plugin in _plugins.Where(candidate => candidate.Enabled && candidate.LaunchObserver is not null))
        {
            try
            {
                plugin.LaunchObserver!.OnGameLaunching(session);
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：OnGameLaunching 失败 —— {error.Message}");
            }
        }
    }

    internal void NotifyStarted(LaunchSessionInfo session)
    {
        foreach (var plugin in _plugins.Where(candidate => candidate.Enabled && candidate.LaunchObserver is not null))
        {
            try
            {
                plugin.LaunchObserver!.OnGameStarted(session);
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：OnGameStarted 失败 —— {error.Message}");
            }
        }
    }

    internal void NotifyExited(GameExitInfo exit)
    {
        foreach (var plugin in _plugins.Where(candidate => candidate.Enabled && candidate.LaunchObserver is not null))
        {
            try
            {
                plugin.LaunchObserver!.OnGameExited(exit);
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：OnGameExited 失败 —— {error.Message}");
            }
        }
    }

    /// <summary>Runs a plugin callback so a faulty plugin cannot break the caller.</summary>
    internal T? Guard<T>(LoadedPlugin plugin, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception error)
        {
            plugin.Failures++;
            if (plugin.Failures <= 3)
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：回调失败 —— {error}");
            if (plugin.Failures == 3)
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：连续失败，后续错误不再记录");
            return default;
        }
    }

    internal void Shutdown()
    {
        foreach (var plugin in _plugins)
        {
            if (plugin.Instance is null)
                continue;
            try
            {
                plugin.Instance.Shutdown();
            }
            catch (Exception error)
            {
                LauncherLog.Write("plugins", $"{plugin.Manifest.Id}：Shutdown 抛错 —— {error.Message}");
            }
        }
    }
}

/// <summary>One discovered plugin and its runtime state.</summary>
internal sealed class LoadedPlugin
{
    internal LoadedPlugin(PluginManifest manifest, string folder, bool isBuiltIn = false)
    {
        Manifest = manifest;
        Folder = folder;
        IsBuiltIn = isBuiltIn;
    }

    internal PluginManifest Manifest { get; }
    internal string Folder { get; }
    internal bool IsBuiltIn { get; }
    internal bool Enabled { get; set; }

    /// <summary>True when the player switched it off in settings (not a load failure).</summary>
    internal bool UserDisabled { get; set; }

    internal string Error { get; set; } = string.Empty;
    internal int Failures { get; set; }
    internal AssemblyLoadContext? Context { get; set; }
    internal ILauncherPlugin? Instance { get; set; }

    /// <summary>Set when the plugin is an <see cref="ISurfaceProvider"/>; built lazily.</summary>
    internal ISurfaceProvider? SurfaceProvider { get; set; }

    /// <summary>Set when the plugin is an <see cref="IOverlaySurfaceProvider"/>; may coexist with a surface.</summary>
    internal IOverlaySurfaceProvider? OverlayProvider { get; set; }

    /// <summary>Set when the plugin loads mods into the game.</summary>
    internal IModProvider? ModProvider { get; set; }

    /// <summary>Set when the plugin wants launch start / exit callbacks.</summary>
    internal ILaunchObserver? LaunchObserver { get; set; }

    /// <summary>This plugin's theme service, kept so a theme change can reach its handler.</summary>
    internal PluginThemeService? Theme { get; set; }

    /// <summary>
    /// Drop every reference into the plugin's load context so it can actually be
    /// unloaded: the instance, its contract objects and the delegates the canvas holds.
    /// </summary>
    internal void ReleaseReferences()
    {
        try
        {
            Instance?.Shutdown();
        }
        catch (Exception)
        {
            // A failing Shutdown must not block unloading.
        }

        Instance = null;
        SurfaceProvider = null;
        OverlayProvider = null;
        ModProvider = null;
        LaunchObserver = null;
        Theme = null;
        CodeWidgets.Clear();
        DeclarativeWidgets.Clear();
        Commands.Clear();

        if (Context is { IsCollectible: true } context)
        {
            context.Unload();
            Context = null;
        }
    }
    internal List<WidgetDescriptor> CodeWidgets { get; } = [];
    internal List<DeclarativeWidget> DeclarativeWidgets { get; } = [];
    internal List<PluginCommand> Commands { get; } = [];
}

/// <summary>
/// Isolates a plugin's dependencies. The contract assembly and the framework come from
/// the launcher so interface identity matches; everything else resolves from the
/// plugin's own folder first.
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    internal PluginLoadContext(string pluginAssemblyPath)
        : base($"plugin:{Path.GetFileNameWithoutExtension(pluginAssemblyPath)}", isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginAssemblyPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // Share the contract, and share every WinUI / Windows SDK assembly with the host.
        //
        // WinUI cannot be loaded twice into one process, and a plugin that brought its own
        // copy would produce a second set of FrameworkElement types — every cast across the
        // boundary would fail. Returning null defers to the default context, which already
        // has the host's copies loaded.
        if (MustShareWithHost(assemblyName.Name))
            return null;

        string? path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    private static readonly string[] SharedPrefixes =
    [
        "Microsoft.WinUI",
        "Microsoft.UI.",
        "Microsoft.WindowsAppSDK",
        "Microsoft.Windows.SDK.NET",
        "Microsoft.Windows.SDK.BuildTools",
        "Microsoft.Web.WebView2",
        "WinRT.Runtime",
        "Microsoft.InteractiveExperiences",
        "WinRT.Interop",
    ];

    private static bool MustShareWithHost(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        if (string.Equals(name, typeof(ILauncherPlugin).Assembly.GetName().Name,
                StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (string prefix in SharedPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        string? path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }
}