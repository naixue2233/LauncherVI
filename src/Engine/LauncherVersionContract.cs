using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// 展开 version.json 契约时用到的路径与用户设置。
/// 所有占位符都从这里取值，缺项一律落到空字符串，绝不把 <c>{...}</c> 原样交给进程。
/// </summary>
internal sealed class VersionContractContext
{
    internal string InstallDir { get; init; } = string.Empty;
    internal string GameDir { get; init; } = string.Empty;
    internal string GameExe { get; init; } = string.Empty;
    internal string CacheDir { get; init; } = string.Empty;
    /// <summary>本次缓存选择的一行说明（索引在不在、旧目录要不要重译），预编译时写进日志。</summary>
    internal string CacheNote { get; init; } = string.Empty;
    internal string DataDir { get; init; } = string.Empty;
    internal string UserCacheDir { get; init; } = string.Empty;
    internal string RepoSlug { get; init; } = string.Empty;

    /// <summary>
    /// 预编译并行数（0 = 让端口自己决定）。契约里写 <c>{jobs}</c> 时用它。
    /// 以前这里没有这个占位符，`--jobs {jobs}` 会被"清掉未知占位符"那条兜底吃成空串，
    /// 命令行上只剩一个没有值的 <c>--jobs</c>，端口直接 exit 2。
    /// </summary>
    internal int Jobs { get; init; }

    /// <summary>预编译模式（auto/used/all）。契约里写 <c>{mode}</c> 时用它。</summary>
    internal string Mode { get; init; } = "auto";

    /// <summary>用户覆盖的设置值（key → 值）；没有覆盖时用版本声明的默认值。</summary>
    internal IReadOnlyDictionary<string, string> Overrides { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// version.json 契约展开器：把 <c>{installDir}</c>、<c>{setting:resolution}</c> 这类占位符换成真实值，
/// 产出 argv 数组、环境变量与工作目录。这里只做字符串替换，不经 shell，每个参数都是独立 argv 项。
/// </summary>
internal static class LauncherVersionContract
{
    /// <summary>单条模板展开；未知占位符换成空串，避免把 <c>{gameDir}</c> 这种当参数传下去。</summary>
    internal static string Expand(string? template, VersionContractContext context,
        IReadOnlyDictionary<string, string>? settings = null)
    {
        if (string.IsNullOrEmpty(template))
            return string.Empty;

        string text = template;
        text = text.Replace("{installDir}", context.InstallDir, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{gameDir}", context.GameDir, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{gameExe}", context.GameExe, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{cacheDir}", context.CacheDir, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{dataDir}", context.DataDir, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{userCacheDir}", context.UserCacheDir, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{repoSlug}", context.RepoSlug, StringComparison.OrdinalIgnoreCase);
        // 0 表示"让端口自己决定"：展开成空串，由 ExpandAll 把它前面的 --jobs 一起摘掉。
        text = text.Replace("{jobs}", context.Jobs > 0 ? context.Jobs.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty, StringComparison.OrdinalIgnoreCase);
        text = text.Replace("{mode}", context.Mode, StringComparison.OrdinalIgnoreCase);

        if (settings is { Count: > 0 })
        {
            foreach ((string key, string value) in settings)
            {
                text = text.Replace("{setting:" + key + "}", value, StringComparison.OrdinalIgnoreCase);
            }
        }

        // 兜底：剩下的 {xxx} 一律清掉，别让占位符漏进命令行。
        if (text.Contains('{', StringComparison.Ordinal) && text.Contains('}', StringComparison.Ordinal))
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\{[A-Za-z:_\-\.]+\}", string.Empty);

        return text;
    }

    internal static IReadOnlyList<string> ExpandAll(IEnumerable<string>? items, VersionContractContext context,
        IReadOnlyDictionary<string, string>? settings = null)
    {
        if (items is null)
            return [];
        var result = new List<string>();
        foreach (string item in items)
        {
            string expanded = Expand(item, context, settings);
            if (expanded.Length > 0)
            {
                result.Add(expanded);
                continue;
            }
            if (item.Length == 0)
                continue;
            // 纯占位符展开成空串时，别把它前面的开关留在命令行上：
            // `shaders {gameDir} --jobs {jobs}` 在 jobs=0 时会只剩一个没有值的
            // `--jobs`，clap 直接 exit 2 —— 群友看到的就是「预编译进程退出(代码2)」。
            bool purePlaceholder = System.Text.RegularExpressions.Regex.IsMatch(item, @"\A\{[A-Za-z:_\-\.]+\}\z");
            if (purePlaceholder && result.Count > 0 && result[^1].StartsWith("--", StringComparison.Ordinal))
                result.RemoveAt(result.Count - 1);
        }
        return result;
    }

    /// <summary>版本声明的设置表 → key/当前值（默认值 + 用户覆盖），占位符已展开。</summary>
    internal static IReadOnlyDictionary<string, string> ResolveSettings(RepositoryVersion version,
        VersionContractContext context)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (RepositorySetting setting in version.Settings)
        {
            if (setting.Key.Length == 0)
                continue;
            string raw = context.Overrides.TryGetValue(setting.Key, out string? overridden) && overridden.Length > 0
                ? overridden
                : setting.DefaultValue;
            values[setting.Key] = Expand(raw, context, values);
        }
        return values;
    }

    private static readonly Regex EnvName = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>附加给版本契约启动命令的通用参数（帧生成倍率、--set 键值对、额外参数、运行时环境变量）。</summary>
    internal sealed class ContractLaunchExtras
    {
        internal int Framegen { get; init; }
        internal bool SupportsSet { get; init; } = true;
        internal bool GuiOnly { get; init; }
        internal IReadOnlyList<KeyValuePair<string, string>> Sets { get; init; } = [];
        internal IReadOnlyList<string> Args { get; init; } = [];
        internal IReadOnlyDictionary<string, string>? Env { get; init; }
        internal string? Note { get; init; }
    }

    /// <summary>
    /// 把全局「启动参数」键值合并进版本契约的覆盖表：
    /// 保留仓库特有的键（如 mandy 的 console/strict 与 extra.* 状态），
    /// 并把分辨率、DLSS、帧生成、FPS、Series S 等通用项按版本声明的合法取值范围写入覆盖。
    /// </summary>
    internal static Dictionary<string, string> BuildLaunchOverrides(RepositoryVersion? version,
        IReadOnlyDictionary<string, string> profile, IReadOnlyDictionary<string, string> globalParams)
    {
        var merged = new Dictionary<string, string>(profile, StringComparer.OrdinalIgnoreCase);
        if (version is null)
            return merged;

        foreach (RepositorySetting setting in version.Settings)
        {
            string? candidate = ResolveGlobalParam(globalParams, setting.Key);
            if (string.IsNullOrEmpty(candidate))
                continue;

            if (string.Equals(setting.Type, "select", StringComparison.OrdinalIgnoreCase) && setting.Options.Count > 0)
            {
                if (TryMatchSelectOption(setting.Options, candidate, out string matched))
                    merged[setting.Key] = matched;
                continue;
            }

            if (string.Equals(setting.Type, "integer", StringComparison.OrdinalIgnoreCase)
                || string.Equals(setting.Type, "number", StringComparison.OrdinalIgnoreCase))
            {
                if (!double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                    continue;
                double clamped = number;
                if (setting.Min is { } lo && clamped < lo) clamped = lo;
                if (setting.Max is { } hi && clamped > hi) clamped = hi;
                merged[setting.Key] = string.Equals(setting.Type, "integer", StringComparison.OrdinalIgnoreCase)
                    ? ((int)Math.Round(clamped)).ToString(CultureInfo.InvariantCulture)
                    : clamped.ToString("0.###", CultureInfo.InvariantCulture);
                continue;
            }

            merged[setting.Key] = candidate;
        }
        return merged;
    }

    private static bool TryMatchSelectOption(IReadOnlyList<string> options, string candidate, out string matched)
    {
        if (options.Contains(candidate, StringComparer.Ordinal))
        {
            matched = candidate;
            return true;
        }

        string? ci = options.FirstOrDefault(option => string.Equals(option, candidate, StringComparison.OrdinalIgnoreCase));
        if (ci is not null)
        {
            matched = ci;
            return true;
        }

        ReadOnlySpan<string> aliases = candidate.ToLowerInvariant() switch
        {
            "1080" => ["1080to1440", "1920x1080"],
            "1440" or "1080to1440" => ["2560x1440"],
            "4k" => ["3840x2160"],
            _ => [],
        };
        foreach (string alias in aliases)
        {
            if (options.Contains(alias, StringComparer.Ordinal))
            {
                matched = alias;
                return true;
            }
        }

        matched = string.Empty;
        return false;
    }

    private static string? ResolveGlobalParam(IReadOnlyDictionary<string, string> globalParams, string key)
    {
        if (globalParams.TryGetValue(key, out string? value) && value.Length > 0)
            return value;
        if (string.Equals(key, "resolution", StringComparison.OrdinalIgnoreCase)
            && globalParams.TryGetValue("res", out string? res) && res.Length > 0)
            return res;
        if (string.Equals(key, "console", StringComparison.OrdinalIgnoreCase)
            && globalParams.TryGetValue("seriesS", out string? seriesS) && seriesS.Length > 0)
            return IsTruthy(seriesS) ? "series-s" : "series-x";
        if (string.Equals(key, "fsrQuality", StringComparison.OrdinalIgnoreCase)
            && globalParams.TryGetValue("dlss", out string? dlss) && dlss.Length > 0)
            return dlss;
        if (string.Equals(key, "frameGeneration", StringComparison.OrdinalIgnoreCase)
            && globalParams.TryGetValue("framegen", out string? fg)
            && int.TryParse(fg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fgCount))
            return fgCount > 0 ? "1" : "0";
        return null;
    }

    /// <summary>展开 version.json 的 launch.environment，供主启动与 extras 子命令共用。</summary>
    internal static Dictionary<string, string> BuildLaunchEnvironment(RepositoryVersion version,
        VersionContractContext context, IReadOnlyDictionary<string, string>? resolvedSettings = null)
    {
        var settings = resolvedSettings ?? ResolveSettings(version, context);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in version.Launch.Environment)
        {
            string expanded = Expand(value, context, settings);
            if (key.Length > 0 && expanded.Length > 0)
                env[key] = expanded;
        }
        return env;
    }

    /// <summary>
    /// 这份契约到底需不需要外部游戏路径：参数 / 环境 / 工作目录里真的写了
    /// <c>{gameExe}</c> 或 <c>{gameDir}</c> 才算。
    /// <para>
    /// 为什么只认这两个占位符：启动前预检游戏目录会把"没配游戏目录"变成一次拦截，
    /// 而有些端口（自带上采样器、AGX 模拟、纯编辑器界面）压根不需要外部游戏，
    /// 拦住它们等于把一个能用的端口弄坏（issue #39 复现步骤第 4 条）。
    /// </para>
    /// </summary>
    internal static bool NeedsGamePath(RepositoryVersion version)
    {
        if (ReferencesGamePlaceholder(version.Launch.Arguments)
            || ReferencesGamePlaceholder(version.Launch.Environment.Values)
            || ReferencesGamePlaceholder(version.Launch.WorkingDirectory)
            || ReferencesGamePlaceholder(version.ShaderCache.DefaultPath))
            return true;

        if (PrecompileNeedsGamePath(version))
            return true;

        // 设置项的默认值也可能是 `{gameDir}\something`：那种端口同样需要游戏目录。
        foreach (RepositorySetting setting in version.Settings)
        {
            if (ReferencesGamePlaceholder(setting.DefaultValue))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 预编译契约自己需不需要游戏路径。预热那一段要用它：不需要外部游戏的端口，
    /// 不能因为用户没配游戏目录就把预热跳过（跳过了又会被当成「已完成」）。
    /// </summary>
    internal static bool PrecompileNeedsGamePath(RepositoryVersion version)
    {
        if (version.ShaderCache.Precompile is not { } precompile)
            return false;
        return ReferencesGamePlaceholder(precompile.Arguments)
               || ReferencesGamePlaceholder(precompile.Environment.Values)
               || ReferencesGamePlaceholder(precompile.WorkingDirectory);
    }

    /// <summary>只要有一处（一处多值也算）写了游戏路径占位符就成立。</summary>
    internal static bool ReferencesGamePlaceholder(IEnumerable<string>? templates)
    {
        if (templates is null)
            return false;
        foreach (string template in templates)
        {
            if (ReferencesGamePlaceholder(template))
                return true;
        }
        return false;
    }

    internal static bool ReferencesGamePlaceholder(string? template) =>
        !string.IsNullOrEmpty(template)
        && (template.Contains("{gameExe}", StringComparison.OrdinalIgnoreCase)
            || template.Contains("{gameDir}", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 版本的启动契约：exe 取安装目录里的 entryPoint，参数/环境/工作目录按占位符展开。
    /// 契约不可用（没有 launch 或没有可执行文件名）时返回 null 并给出原因。
    /// </summary>
    internal static LaunchPlan? BuildLaunchPlan(RepositoryVersion version, VersionContractContext context,
        out string error) =>
        BuildLaunchPlan(version, context, out error, extras: null);

    internal static LaunchPlan? BuildLaunchPlan(RepositoryVersion version, VersionContractContext context,
        out string error, ContractLaunchExtras? extras)
    {
        error = string.Empty;
        RepositoryLaunchSpec launch = version.Launch;
        if (launch.Executable.Length == 0)
        {
            error = "version.json 没有声明启动程序";
            return null;
        }

        var settings = ResolveSettings(version, context);
        string exe = Expand(launch.Executable, context, settings);
        if (exe.Length == 0)
        {
            error = "version.json 的启动程序占位符展开为空";
            return null;
        }
        if (!Path.IsPathFullyQualified(exe))
            exe = Path.Combine(context.InstallDir, exe);
        exe = Path.GetFullPath(exe);

        string workdir = Expand(launch.WorkingDirectory, context, settings);
        if (workdir.Length == 0)
            workdir = Path.GetDirectoryName(exe) ?? context.InstallDir;
        else if (!Path.IsPathFullyQualified(workdir))
            workdir = Path.Combine(context.InstallDir, workdir);

        var env = BuildLaunchEnvironment(version, context, settings);
        ApplySettings(version, context, settings, env, out List<string> settingArgs);

        // 顺序是「契约参数 → 设置派生开关」：子命令必须在前，子命令自己的选项在后
        // （darner.exe play <exe> --res 1440 合法；--res 1440 play 会被 clap 拒绝）。
        var args = new List<string>();
        foreach (string argument in ExpandAll(launch.Arguments, context, settings))
            args.Add(argument);
        args.AddRange(settingArgs);

        var notes = new List<string>();
        if (extras is not null && !extras.GuiOnly)
        {
            if (extras.Env is not null)
            {
                foreach ((string key, string value) in extras.Env)
                {
                    if (key.Length > 0 && value.Length > 0 && !env.ContainsKey(key))
                        env[key] = value;
                }
            }
            if (!string.IsNullOrWhiteSpace(extras.Note))
                notes.Add(extras.Note);

            if (extras.Framegen > 0
                && version.Settings.All(s => !string.Equals(s.Key, "framegen", StringComparison.OrdinalIgnoreCase))
                && version.Settings.Any(s => string.Equals(s.Key, "fgType", StringComparison.OrdinalIgnoreCase)
                                             || string.Equals(s.Key, "dlss", StringComparison.OrdinalIgnoreCase)))
            {
                args.Add("--framegen");
                args.Add(extras.Framegen.ToString(CultureInfo.InvariantCulture));
            }

            if (extras.SupportsSet && extras.Sets.Count > 0)
            {
                foreach (var entry in extras.Sets)
                {
                    args.Add("--set");
                    args.Add($"{entry.Key}={entry.Value}");
                }
            }
            else if (!extras.SupportsSet && extras.Sets.Count > 0)
            {
                var applied = new List<string>();
                foreach (var entry in extras.Sets)
                {
                    if (!EnvName.IsMatch(entry.Key))
                        continue;
                    env[entry.Key] = entry.Value;
                    applied.Add(entry.Key);
                }
                notes.Add(applied.Count > 0
                    ? $"该仓库不支持 --set 开关，已改为环境变量传入：{string.Join("、", applied)}"
                    : "该仓库不支持 --set 开关，额外的参数已忽略");
            }

            foreach (string extra in extras.Args)
            {
                string filled = Expand(extra, context, settings);
                if (filled.Length > 0)
                    args.Add(filled);
            }
        }

        // 着色器缓存目录：设置表里有就用手表的，否则用 shaderCache.defaultPath。
        string cacheDir = ResolveShaderCacheDir(version, context, settings);
        ApplyShaderCacheEnvironment(version, env, cacheDir, exe);

        return new LaunchPlan
        {
            Exe = exe,
            Args = args,
            Workdir = workdir,
            Env = env,
            Notes = notes,
        };
    }

    /// <summary>
    /// 版本的预编译契约：shaderCache.precompile 优先；exe 仍然是安装目录里的 entryPoint，
    /// 参数 / 工作目录 / 环境按占位符展开。
    /// </summary>
    internal static PrecompilePlan? BuildPrecompilePlan(RepositoryVersion version, VersionContractContext context,
        out string error)
    {
        error = string.Empty;
        RepositoryPrecompileSpec? precompile = version.ShaderCache.Precompile;
        if (precompile is null)
        {
            error = "version.json 没有声明预编译契约";
            return null;
        }
        if (version.Executable?.EntryPoint is not { Length: > 0 } entryPoint)
        {
            error = "version.json 没有声明 entryPoint，无法定位预编译程序";
            return null;
        }

        var settings = ResolveSettings(version, context);
        string exe = Path.Combine(context.InstallDir, entryPoint);
        string workdir = Expand(precompile.WorkingDirectory, context, settings);
        if (workdir.Length == 0)
            workdir = context.InstallDir;
        else if (!Path.IsPathFullyQualified(workdir))
            workdir = Path.Combine(context.InstallDir, workdir);

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in precompile.Environment)
        {
            string expanded = Expand(value, context, settings);
            if (key.Length > 0 && expanded.Length > 0)
                env[key] = expanded;
        }
        ApplySettings(version, context, settings, env, out _);

        string cacheDir = ResolveShaderCacheDir(version, context, settings);
        if (cacheDir.Length == 0)
            cacheDir = context.CacheDir;
        ApplyShaderCacheEnvironment(version, env, cacheDir, exe);

        var notes = new List<string> { $"契约：version.json shaderCache.precompile（{entryPoint}）" };
        if (context.CacheNote.Length > 0)
            notes.Add(context.CacheNote);

        return new PrecompilePlan
        {
            Exe = exe,
            Args = [.. ExpandAll(precompile.Arguments, context, settings)],
            Workdir = workdir,
            Env = env,
            CacheDir = cacheDir,
            Notes = string.Join("\n", notes),
        };
    }

    /// <summary>
    /// 端口 HOME 那个旋钮的名字（<c>DARNER_HOME</c> / <c>LEONIDA_HOME</c> …）。
    /// HOME 同时决定 cache、data（存档）和端口自己的设置文件放在哪；契约没写时就按 exe 名补一个，
    /// 免得端口回落到全局 <c>%LOCALAPPDATA%\&lt;端口名&gt;</c> —— 那是别的启动器的地盘。
    /// 注意它只用来钉死"端口的数据与设置文件归谁"，缓存根仍由缓存键单独指定：
    /// 把 HOME 挪到缓存根下会连存档一起搬走，那是另一件事，不该被一次缓存修复顺手做掉。
    /// </summary>
    internal static string HomeEnvKey(string portExe)
    {
        string name = Path.GetFileNameWithoutExtension(portExe.Length > 0 ? portExe : "port").ToUpperInvariant();
        var cleaned = new char[name.Length];
        int length = 0;
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
                cleaned[length++] = c;
        }
        return length == 0 ? "DARNER_HOME" : new string(cleaned, 0, length) + "_HOME";
    }

    /// <summary>
    /// 把缓存根交给端口。契约声明的那个变量优先（Darner 是 <c>DARNER_CACHE_DIR</c>），
    /// 并且必须压过契约里可能自带的取值：缓存根要跟着启动器的私有目录走，
    /// 否则端口会退到它自己的全局缓存去，索引和产物又分到两个目录。
    /// HOME 是另一套旋钮（它同时决定存档与端口设置文件的位置），契约没写时补一个，
    /// 免得端口回落到全局 <c>%LOCALAPPDATA%\&lt;端口名&gt;</c>。
    /// </summary>
    private static void ApplyShaderCacheEnvironment(RepositoryVersion version, Dictionary<string, string> env,
        string cacheDir, string portExe)
    {
        string variable = version.ShaderCache.EnvironmentVariable;
        if (variable.Length > 0 && cacheDir.Length > 0)
            env[variable] = cacheDir;

        string homeKey = HomeEnvKey(portExe);
        if (homeKey.Length > 0 && !env.ContainsKey(homeKey))
            env[homeKey] = LauncherPaths.DataDir;
    }

    /// <summary>着色器缓存目录：设置表里的 path 值优先，其次 shaderCache.defaultPath，最后回落到缓存目录。</summary>
    internal static string ResolveShaderCacheDir(RepositoryVersion version, VersionContractContext context,
        IReadOnlyDictionary<string, string> settings)
    {
        string key = version.ShaderCache.SettingKey;
        if (key.Length > 0 && settings.TryGetValue(key, out string? value) && value.Length > 0)
            return value;

        string fallback = Expand(version.ShaderCache.DefaultPath, context, settings);
        return fallback.Length > 0 ? fallback : context.CacheDir;
    }

    /// <summary>把设置表应用到环境变量与参数上；bool 用 1/0，其余按声明的 name/value 拼。</summary>
    private static void ApplySettings(RepositoryVersion version, VersionContractContext context,
        IReadOnlyDictionary<string, string> settings, Dictionary<string, string> environment,
        out List<string> arguments)
    {
        arguments = [];
        foreach (RepositorySetting setting in version.Settings)
        {
            if (setting.Key.Length == 0 || !settings.TryGetValue(setting.Key, out string? value) || value.Length == 0)
                continue;

            RepositorySettingApply apply = setting.Apply;
            if (apply.Kind.Length == 0)
                continue;

            if (string.Equals(apply.Kind, "environment", StringComparison.OrdinalIgnoreCase))
            {
                if (apply.Name.Length > 0)
                    environment[apply.Name] = value;
                continue;
            }

            if (!string.Equals(apply.Kind, "argument", StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.Equals(setting.Type, "boolean", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsTruthy(value))
                    continue;
                string flag = apply.Value.Length > 0 ? apply.Value : apply.Name;
                if (flag.Length > 0)
                    arguments.Add(flag);
                continue;
            }

            // select / integer / path：apply.name 是开关名，apply.value 可覆盖取值（例如固定写死的档位）。
            if (apply.Name.Length > 0)
            {
                arguments.Add(apply.Name);
                arguments.Add(apply.Value.Length > 0 ? Expand(apply.Value, context, settings) : value);
            }
            else if (apply.Value.Length > 0)
            {
                arguments.Add(Expand(apply.Value, context, settings));
            }
        }
    }

    private static bool IsTruthy(string value) =>
        value is "1" or "true" or "True" or "TRUE" or "yes" or "on";

    /// <summary>
    /// 若端口曾经在游戏内按 F1 存过 <c>darner-settings.txt</c> / <c>leonida-settings.txt</c>，
    /// 端口启动时会用该文件覆盖 CLI 参数；这里只刷新启动器管理且文件中已存在的键，
    /// 保留用户自定义注释和其它 F1 微调项，避免旧的 F1 保存把设置页调参顶回旧档位。
    /// </summary>
    internal static IReadOnlyList<string> SyncMenuSettingsFile(string filePath, IReadOnlyDictionary<string, string> updates)
    {
        if (string.IsNullOrWhiteSpace(filePath) || updates.Count == 0 || !File.Exists(filePath))
            return [];

        var changed = new List<string>();
        try
        {
            string[] lines = File.ReadAllLines(filePath, Encoding.UTF8);
            bool dirty = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.TrimStart();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = line[..eq].Trim();
                if (!updates.TryGetValue(key, out string? desired))
                    continue;
                string current = line[(eq + 1)..];
                if (string.Equals(current, desired, StringComparison.Ordinal))
                    continue;
                lines[i] = $"{key}={desired}";
                changed.Add($"{key}: {(current.Length == 0 ? "(空)" : current)} → {(desired.Length == 0 ? "(取消)" : desired)}");
                dirty = true;
            }
            if (dirty)
                File.WriteAllLines(filePath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        return changed;
    }

    /// <summary>数值/布尔默认值统一转成字符串，便于占位符替换与界面显示。</summary>
    internal static string NormalizeDefault(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is null)
            return string.Empty;
        if (node is System.Text.Json.Nodes.JsonValue value)
        {
            if (value.TryGetValue(out bool flag))
                return flag ? "true" : "false";
            if (value.TryGetValue(out int number))
                return number.ToString(CultureInfo.InvariantCulture);
            if (value.TryGetValue(out double real))
                return real.ToString("0.###", CultureInfo.InvariantCulture);
            if (value.TryGetValue(out string? text))
                return text ?? string.Empty;
        }
        return node.ToJsonString();
    }
}
