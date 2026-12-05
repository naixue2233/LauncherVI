using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed class ExitDiagnosis
{
    internal uint Code { get; init; }
    internal string Title { get; init; } = string.Empty;
    internal string Hint { get; init; } = string.Empty;
    internal bool IsCrash => Code >= 0xc0000000;
}

internal sealed class VictoryLogEvidence
{
    internal string File { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    internal int RefusedMb { get; init; }
    internal string Error { get; init; } = string.Empty;
    internal int TotalMb { get; init; }
    internal int AvailableMb { get; init; }
}

/// <summary>
/// Launch engine.
/// Builds argv + environment for one deployed port from the launcher settings and
/// the adapter's launch template, then starts it and mirrors its console.
/// Arguments are always a real argv array — never a shell string.
/// </summary>
internal static class LauncherLaunch
{
    private static readonly Regex Placeholder = new(@"\{([a-zA-Z0-9_]+)\}", RegexOptions.Compiled);
    private static readonly Regex GuardPattern =
        new(@"^([a-zA-Z0-9_]+)\s*(>=|<=|!=|==|>|<)?\s*(.*)$", RegexOptions.Compiled);
    private static readonly Regex EnvName = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private static readonly string[] PreferredGameExes =
    [
        "game_scarlett_master.exe", "GTA6.exe", "gtavi.exe", "Game.exe", "gta6.exe",
    ];

    /// <summary>Fill {name} in a template; unknown keys become an empty string.</summary>
    internal static string Fill(string template, IReadOnlyDictionary<string, string> context) =>
        Placeholder.Replace(template, match => context.TryGetValue(match.Groups[1].Value, out var value) ? value : string.Empty);

    internal static List<LaunchSetEntry> EnabledSets(IEnumerable<LaunchSetEntry>? sets) =>
        (sets ?? []).Where(entry => entry is not null && entry.Enabled && !string.IsNullOrWhiteSpace(entry.Name))
            .Select(entry => new LaunchSetEntry
            {
                Name = entry.Name.Trim(),
                Value = string.IsNullOrWhiteSpace(entry.Value) ? "1" : entry.Value,
                Enabled = true,
            }).ToList();

    /// <summary>展开契约用的路径与设置上下文（复用在主启动、extras 检查与预编译）。</summary>
    internal static VersionContractContext BuildContractContext(InstalledPort installed, LauncherSettings settings,
        RepositoryVersion? version = null)
    {
        var globalParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["res"] = settings.Params.Res,
            ["dlss"] = settings.Params.Dlss,
            ["fgType"] = settings.Params.FgType,
            ["framegen"] = settings.Params.Framegen.ToString(CultureInfo.InvariantCulture),
            ["fps"] = settings.Params.Fps.ToString(CultureInfo.InvariantCulture),
            ["raytracing"] = settings.Params.RayTracing,
            ["textureQuality"] = settings.Params.TextureQuality,
            ["vsync"] = settings.Params.VSync,
            ["seriesS"] = settings.Params.SeriesS ? "true" : "false",
        };
        string cacheDir = LauncherPrecompile.PortCacheDir(settings, installed.Repo);
        return new VersionContractContext
        {
            InstallDir = installed.PortDir,
            GameDir = settings.GameDir,
            GameExe = LauncherRuntime.GameExePath(),
            CacheDir = cacheDir,
            // 缓存根的选择决定了端口读不读得到索引；启动和预编译必须用同一个，
            // 否则预编译写一处、play 读另一处，等于又分了一次流。
            CacheNote = LauncherPrecompile.DescribeCacheChoice(settings, cacheDir, installed.Repo),
            DataDir = LauncherPaths.DataDir,
            UserCacheDir = LauncherPaths.CacheDir,
            RepoSlug = LauncherPaths.RepoSegment(installed.Repo),
            // 预编译并行数：契约里可以写 {jobs}，0 表示让端口自己决定（展开为空并摘掉 --jobs）。
            Jobs = settings.Precompile.Jobs,
            Mode = settings.Precompile.Mode,
            Overrides = LauncherVersionContract.BuildLaunchOverrides(
                version, settings.LaunchProfileFor(installed.Repo), globalParams),
        };
    }

    /// <summary>按版本契约生成完整的 <see cref="LaunchPlan"/>，同时把「设置 → 启动参数」合并进去。</summary>
    internal static LaunchPlan? BuildContractLaunchPlan(RepositoryVersion version, LauncherSettings settings,
        InstalledPort installed, LauncherAdapter? adapter, out string error)
    {
        var context = BuildContractContext(installed, settings, version);
        bool isLeonida = IsLeonidaContract(version, installed);
        var extras = new LauncherVersionContract.ContractLaunchExtras
        {
            Framegen = settings.Params.Framegen,
            SupportsSet = adapter?.Launch?.SupportsSet ?? !isLeonida,
            GuiOnly = adapter?.Launch?.GuiOnly ?? false,
            Sets = EnabledSets(settings.Params.ExtraSets)
                .Select(entry => new KeyValuePair<string, string>(entry.Name, entry.Value))
                .ToList(),
            Args = settings.Params.ExtraArgs,
            Env = isLeonida ? BuildLeonidaParamEnv(settings.Params) : null,
            Note = isLeonida
                ? "画面参数已通过 LEONIDA_* 环境变量传入（该运行时不使用 --res / --dlss / --set 命令行开关）"
                : null,
        };
        return LauncherVersionContract.BuildLaunchPlan(version, context, out error, extras);
    }

    private static bool IsLeonidaContract(RepositoryVersion version, InstalledPort installed)
    {
        string target = version.Launch.Executable.Length > 0
            ? version.Launch.Executable
            : version.Executable?.EntryPoint ?? installed.Exe;
        int slash = target.LastIndexOfAny(['/', '\\']);
        string fileName = slash >= 0 ? target[(slash + 1)..] : target;
        return string.Equals(fileName, "leonida.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 把设置里的通用画面参数映射到 <c>leonida.exe</c>（ProjectLeonida/mandy）实际读取的 <c>LEONIDA_*</c> 环境变量。
    /// 不覆盖 <c>version.json</c> 已声明的键（如 <c>LEONIDA_HOME</c>），用户自定义的额外参数仍可在之后覆盖。
    /// </summary>
    private static Dictionary<string, string> BuildLeonidaParamEnv(LaunchParamsSettings parameters)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        string res = (parameters.Res ?? string.Empty).Trim().ToLowerInvariant();
        string output = res switch
        {
            "720" => "1280x720",
            "1080" => "1920x1080",
            "1440" or "1080to1440" => "2560x1440",
            "4k" => "3840x2160",
            _ when res.Contains('x', StringComparison.Ordinal) => res,
            _ => string.Empty,
        };
        if (output.Length > 0)
            env["LEONIDA_OUTPUT"] = output;

        string dlss = (parameters.Dlss ?? string.Empty).Trim().ToLowerInvariant();
        switch (dlss)
        {
            case "dlaa":
                env["LEONIDA_UPSCALE"] = "dlss";
                env["LEONIDA_RENDER_SCALE"] = "1";
                break;
            case "quality":
                env["LEONIDA_UPSCALE"] = "dlss";
                env["LEONIDA_RENDER_SCALE"] = "0.6667";
                break;
            case "balanced":
                env["LEONIDA_UPSCALE"] = "dlss";
                env["LEONIDA_RENDER_SCALE"] = "0.6";
                break;
            case "performance":
                env["LEONIDA_UPSCALE"] = "dlss";
                env["LEONIDA_RENDER_SCALE"] = "0.5";
                break;
            case "ultraperformance":
                env["LEONIDA_UPSCALE"] = "dlss";
                env["LEONIDA_RENDER_SCALE"] = "0.3333";
                break;
            case "off" when res == "1080to1440":
                env["LEONIDA_RENDER_SCALE"] = "0.75";
                break;
        }

        if (parameters.Framegen > 0)
        {
            bool wantsFsr = parameters.FgType is "fsr" or "fsr4";
            if (wantsFsr)
                env["LEONIDA_FSR_FRAMEGEN"] = "1";
            else
                env["LEONIDA_FRAME_GEN"] = Math.Clamp(parameters.Framegen, 2, 6).ToString(CultureInfo.InvariantCulture);
        }

        env["LEONIDA_FPS_CAP"] = parameters.Fps is <= 0 or >= 1000
            ? "0"
            : parameters.Fps.ToString(CultureInfo.InvariantCulture);

        if (!string.Equals(parameters.RayTracing, "off", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(parameters.RayTracing))
        {
            env["LEONIDA_HW_RT"] = "1";
        }

        if (string.Equals(parameters.VSync, "off", StringComparison.OrdinalIgnoreCase))
            env["LEONIDA_TEARING"] = "1";
        else if (string.Equals(parameters.VSync, "on", StringComparison.OrdinalIgnoreCase))
            env["LEONIDA_TEARING"] = "0";

        return env;
    }

    /// <summary>
    /// 同步 <c>darner-settings.txt</c> / <c>victory-settings.txt</c> / <c>leonida-settings.txt</c> 中
    /// 与「设置 → 启动参数」对应的键（仅当文件存在且包含该键时覆写），避免游戏内 F1 旧配置覆盖本次启动参。
    /// </summary>
    internal static IReadOnlyList<string> SyncRuntimeMenuSettings(LaunchPlan plan, LaunchParamsSettings parameters,
        string defaultDataDir)
    {
        string exeName = Path.GetFileName(plan.Exe);
        string stem = exeName.ToLowerInvariant() switch
        {
            "darner.exe" => "darner",
            "victory.exe" => "victory",
            "leonida.exe" => "leonida",
            _ => string.Empty,
        };
        if (stem.Length == 0)
            return [];

        string prefix = stem.ToUpperInvariant();
        string menuFile = plan.Env.TryGetValue($"{prefix}_MENU_FILE", out string? customPath) && customPath.Length > 0
            ? customPath
            : Path.Combine(
                plan.Env.TryGetValue($"{prefix}_HOME", out string? homeDir) && homeDir.Length > 0 ? homeDir : defaultDataDir,
                $"{stem}-settings.txt");

        var updates = new Dictionary<string, string>(StringComparer.Ordinal);
        if (stem == "leonida")
        {
            foreach ((string key, string value) in plan.Env)
            {
                if (key.StartsWith("LEONIDA_", StringComparison.Ordinal)
                    && key is not ("LEONIDA_HOME" or "LEONIDA_CACHE_DIR" or "LEONIDA_GAME_DIR" or "LEONIDA_MENU_FILE"))
                {
                    updates[key] = value;
                }
            }
            updates["LEONIDA_MENU_CONSOLE"] = parameters.SeriesS ? "series-s" : "series-x";
        }
        else
        {
            updates[$"{prefix}_MENU_RES"] = parameters.Res;
            updates[$"{prefix}_MENU_DLSS"] = parameters.Dlss;
            updates[$"{prefix}_MENU_FG_TYPE"] = parameters.FgType;
            updates[$"{prefix}_MENU_FRAMEGEN"] = parameters.Framegen > 0
                ? parameters.Framegen.ToString(CultureInfo.InvariantCulture)
                : string.Empty;
            updates[$"{prefix}_MENU_FPS"] = parameters.Fps.ToString(CultureInfo.InvariantCulture);
            updates[$"{prefix}_MENU_CONSOLE"] = parameters.SeriesS ? "series-s" : "series-x";
            if (parameters.SeriesS)
            {
                // Darner 在 Series S 模式下会按 {PREFIX}_MENU_S_RES（720/626/540/360）反推覆盖 DLSS 档位，必须同步。
                updates[$"{prefix}_MENU_S_RES"] = parameters.Dlss.ToLowerInvariant() switch
                {
                    "ultraperformance" => "360",
                    "performance" => "540",
                    "balanced" => "626",
                    _ => "720",
                };
            }
            updates[$"{prefix}_MENU_RT"] = parameters.RayTracing.ToLowerInvariant() switch
            {
                "high" or "ultra" => "hardware",
                "low" or "medium" => "software",
                _ => "off",
            };
        }

        return LauncherVersionContract.SyncMenuSettingsFile(menuFile, updates);
    }

    /// <summary>Evaluate a conditional guard such as "framegen&gt;0" or "seriesS".</summary>
    internal static bool GuardHolds(string? expression, IReadOnlyDictionary<string, string> context)
    {
        string text = (expression ?? string.Empty).Trim();
        if (text.Length == 0)
            return true;

        var match = GuardPattern.Match(text);
        if (!match.Success)
            return false;

        string key = match.Groups[1].Value;
        string op = match.Groups[2].Value;
        string right = match.Groups[3].Value.Trim();
        context.TryGetValue(key, out var left);
        left ??= string.Empty;

        if (op.Length == 0)
            return left.Length > 0 && left != "0" && !string.Equals(left, "false", StringComparison.OrdinalIgnoreCase);

        static double? Number(string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : null;

        double? leftNumber = Number(left);
        double? rightNumber = Number(right);
        return op switch
        {
            ">" => leftNumber is not null && rightNumber is not null && leftNumber > rightNumber,
            "<" => leftNumber is not null && rightNumber is not null && leftNumber < rightNumber,
            ">=" => leftNumber is not null && rightNumber is not null && leftNumber >= rightNumber,
            "<=" => leftNumber is not null && rightNumber is not null && leftNumber <= rightNumber,
            "==" => string.Equals(left, right, StringComparison.Ordinal),
            "!=" => !string.Equals(left, right, StringComparison.Ordinal),
            _ => false,
        };
    }

    /// <summary>
    /// Flatten a template into argv strings.
    /// Items may be a literal, <c>{when, args}</c>, or <c>{arg, value}</c>.
    /// </summary>
    internal static List<string> ExpandTemplate(IEnumerable<LaunchTemplateItem>? template,
        IReadOnlyDictionary<string, string> context)
    {
        var output = new List<string>();
        void Push(LaunchTemplateItem item)
        {
            if (item.Literal is not null)
            {
                string filled = Fill(item.Literal, context);
                if (filled.Length > 0)
                    output.Add(filled);
                return;
            }
            if (item.When is not null && !GuardHolds(item.When, context))
                return;
            if (item.Args is not null)
            {
                foreach (var nested in item.Args)
                    Push(nested);
                return;
            }
            if (item.Arg is not null)
            {
                string flag = Fill(item.Arg, context);
                if (flag.Length == 0)
                    return;
                output.Add(flag);
                if (item.Value is not null)
                {
                    string value = Fill(item.Value, context);
                    if (value.Length > 0)
                        output.Add(value);
                }
            }
        }

        foreach (var item in template ?? [])
            Push(item);
        return output;
    }

    /// <summary>Parameter map for one port; adapter params sit on top of the global settings.</summary>
    internal static Dictionary<string, string> BuildContext(LauncherAdapter adapter, LauncherSettings settings,
        InstalledPort? installed, string gameExe, string cacheDir)
    {
        var parameters = settings.Params;
        var precompile = settings.Precompile;
        string dlss = parameters.Dlss;
        int framegen = parameters.Framegen;
        string fgType = parameters.FgType;
        int fps = parameters.Fps;

        // leonida has no ultra-performance tier, so fold the shared value onto its set.
        string dlssLeonida = dlss == "ultraperformance" ? "performance" : dlss;
        bool wantsFsr = fgType is "fsr" or "fsr4";
        // leonida reports one output size to the title; both presets land on the same swap-chain size.
        string resLeonida = parameters.Res == "4k" ? "3840x2160" : "2560x1440";

        string gameDir = settings.GameDir.Length > 0
            ? settings.GameDir
            : gameExe.Length > 0 ? Path.GetDirectoryName(gameExe) ?? string.Empty : string.Empty;

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["gameExe"] = gameExe,
            ["gameDir"] = gameDir,
            ["portDir"] = installed?.PortDir ?? string.Empty,
            ["portExe"] = installed is null ? string.Empty : Path.Combine(installed.PortDir, installed.Exe),
            ["cacheDir"] = cacheDir,
            ["dataDir"] = LauncherPaths.DataDir,
            ["repo"] = adapter.Repo,
            ["res"] = parameters.Res,
            ["resLeonida"] = resLeonida,
            ["dlss"] = dlss,
            ["dlssLeonida"] = dlssLeonida,
            ["framegen"] = framegen.ToString(CultureInfo.InvariantCulture),
            ["framegenOn"] = framegen > 0 && !wantsFsr ? "1" : "0",
            ["fsrFramegenOn"] = framegen > 0 && wantsFsr ? "1" : "0",
            ["fgType"] = fgType,
            ["fps"] = fps.ToString(CultureInfo.InvariantCulture),
            ["fpsIntervalUs"] = fps > 0 ? ((int)Math.Round(1_000_000.0 / fps)).ToString(CultureInfo.InvariantCulture) : "0",
            ["raytracing"] = parameters.RayTracing,
            ["raytracingOn"] = parameters.RayTracing == "off" ? "0" : "1",
            ["textureQuality"] = parameters.TextureQuality,
            ["vsync"] = parameters.VSync,
            ["vsyncOn"] = parameters.VSync == "off" ? "0" : "1",
            ["seriesS"] = parameters.SeriesS ? "1" : "0",
            ["jobs"] = precompile.Jobs.ToString(CultureInfo.InvariantCulture),
            ["mode"] = precompile.Mode,
        };
    }

    /// <summary>Build the final argv (without the program itself), environment and notes.</summary>
    /// <summary>
    /// Bring the stored launch parameters in line with what the selected port actually
    /// accepts. Settings are shared across every port, so a value that is valid for one
    /// adapter (for example res "1080" for a port with a plain 1080p preset) can be
    /// rejected outright by another (victory.exe only takes 1440, 1080to1440 or 4k and
    /// exits with code 2 on anything else, which looks like "the game will not start").
    /// Returns the values that had to be replaced, so the caller can say so.
    /// </summary>
    internal static List<string> ReconcileParams(LauncherAdapter adapter, LaunchParamsSettings parameters)
    {
        var replaced = new List<string>();
        foreach (var spec in adapter.Params)
        {
            if (spec.Key.Length == 0)
                continue;
            string current = ParamValue(parameters, spec.Key);
            if (current.Length == 0)
                continue;

            string? corrected = null;
            if (spec.Type == "select" && spec.Options.Count > 0)
            {
                if (!spec.Options.Contains(current, StringComparer.Ordinal))
                {
                    string fallback = ReadDefault(spec);
                    corrected = spec.Options.Contains(fallback, StringComparer.Ordinal) ? fallback : spec.Options[0];
                }
            }
            else if (spec.Type is "number" or "bool")
            {
                // Numeric range declarations live in min/max; clamp rather than reject
                // so the port always starts.
                if (double.TryParse(current, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                {
                    double clamped = number;
                    if (spec.Min is { } lo && clamped < lo) clamped = lo;
                    if (spec.Max is { } hi && clamped > hi) clamped = hi;
                    if (Math.Abs(clamped - number) > double.Epsilon)
                        corrected = clamped.ToString("0.###", CultureInfo.InvariantCulture);
                }
            }

            if (corrected is null || corrected == current)
                continue;
            if (SetParamValue(parameters, spec.Key, corrected))
            {
                string label = spec.Label.Length > 0 ? spec.Label : spec.Key;
                replaced.Add($"{label}: {current} → {corrected}");
            }
        }
        return replaced;
    }

    private static string ParamValue(LaunchParamsSettings p, string key) => key switch
    {
        "res" => p.Res,
        "dlss" => p.Dlss,
        "fgType" => p.FgType,
        "framegen" => p.Framegen.ToString(CultureInfo.InvariantCulture),
        "fps" => p.Fps.ToString(CultureInfo.InvariantCulture),
        "raytracing" => p.RayTracing,
        "textureQuality" => p.TextureQuality,
        "vsync" => p.VSync,
        "seriesS" => p.SeriesS ? "true" : "false",
        _ => string.Empty,
    };

    private static bool SetParamValue(LaunchParamsSettings p, string key, string value)
    {
        switch (key)
        {
            case "res": p.Res = value; return true;
            case "dlss": p.Dlss = value; return true;
            case "fgType": p.FgType = value; return true;
            case "framegen":
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fg)) return false;
                p.Framegen = fg; return true;
            case "fps":
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps)) return false;
                p.Fps = fps; return true;
            case "raytracing": p.RayTracing = value; return true;
            case "textureQuality": p.TextureQuality = value; return true;
            case "vsync": p.VSync = value; return true;
            case "seriesS":
                p.SeriesS = value == "true"; return true;
            default:
                return false;
        }
    }

    private static string ReadDefault(AdapterParam spec)
    {
        if (spec.Default is JsonValue value && value.TryGetValue(out string? text) && text is not null)
            return text;
        return string.Empty;
    }

    internal static LaunchPlan BuildLaunch(LauncherAdapter adapter, LauncherSettings settings, InstalledPort installed,
        string gameExe, string cacheDir)
    {
        var launch = adapter.Launch ?? throw new InvalidOperationException("该仓库没有启动配置");
        var context = BuildContext(adapter, settings, installed, gameExe, cacheDir);

        var args = new List<string>();
        args.AddRange(ExpandTemplate(launch.ArgsTemplate, context));
        args.AddRange(ExpandTemplate(launch.AlwaysArgs, context));

        var sets = EnabledSets(settings.Params.ExtraSets);
        if (!launch.GuiOnly)
        {
            if (launch.SupportsSet && sets.Count > 0)
            {
                foreach (var entry in sets)
                {
                    args.Add("--set");
                    args.Add($"{entry.Name}={entry.Value}");
                }
            }
            foreach (string extra in settings.Params.ExtraArgs)
            {
                string filled = Fill(extra, context);
                if (filled.Length > 0)
                    args.Add(filled);
            }
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in adapter.Env)
            env[key] = Fill(value, context);
        foreach (var (key, value) in launch.Env)
            env[key] = Fill(value, context);
        foreach (var (key, template) in launch.EnvParams)
        {
            string value = Fill(template, context);
            if (value.Length > 0)
                env[key] = value;
        }
        if (cacheDir.Length > 0)
        {
            foreach (string key in launch.CacheEnvKeys)
                env[key] = cacheDir;
        }

        var notes = new List<string>();
        if (!launch.SupportsSet && sets.Count > 0)
        {
            // A port without --set still reads plain environment variables; hand
            // the switches over there instead of dropping them silently.
            var applied = new List<string>();
            foreach (var entry in sets)
            {
                string name = entry.Name.Trim();
                if (!EnvName.IsMatch(name))
                    continue;
                env[name] = entry.Value;
                applied.Add(name);
            }
            notes.Add(applied.Count > 0
                ? $"该仓库不支持 --set 开关，已改为环境变量传入：{string.Join("、", applied)}"
                : "该仓库不支持 --set 开关，额外的参数已忽略");
        }

        string exe = ResolvePortExe(adapter, installed);
        return new LaunchPlan
        {
            Exe = exe,
            Args = args,
            Env = env,
            Context = context,
            Notes = notes,
            Workdir = exe.Length > 0 ? Path.GetDirectoryName(exe) ?? installed.PortDir : installed.PortDir,
        };
    }

    /// <summary>
    /// Which program to run for an installed port.
    /// The adapter is the authority; the install record is the fallback so a
    /// manifest pointing at a file this release no longer ships still starts.
    /// </summary>
    internal static string ResolvePortExe(LauncherAdapter adapter, InstalledPort? installed)
    {
        string declaredRelative = adapter.Launch?.Exe ?? string.Empty;
        if (installed is null || installed.PortDir.Length == 0)
            return string.Empty;

        if (declaredRelative.Length > 0 &&
            LauncherPaths.TryResolveFileInside(installed.PortDir, declaredRelative, out string declared))
            return declared;

        return LauncherPaths.TryResolveFileInside(installed.PortDir, installed.Exe, out string recorded)
            ? recorded
            : string.Empty;
    }

    /// <summary>Locate the game's main executable.</summary>
    internal static string FindGameExe(string gameDir, string explicitPath = "")
    {
        if (explicitPath.Length > 0 && File.Exists(explicitPath))
            return explicitPath;
        if (gameDir.Length == 0 || !Directory.Exists(gameDir))
            return string.Empty;

        foreach (string name in PreferredGameExes)
        {
            string full = Path.Combine(gameDir, name);
            if (File.Exists(full))
                return full;
        }

        double Score(string name)
        {
            double score = 0;
            if (Regex.IsMatch(name, "scarlett|gta|americas|leonida", RegexOptions.IgnoreCase)) score += 30;
            if (Regex.IsMatch(name, "launcher|setup|crash|unins|vc_?redist|dxsetup|helper|service|test|bench",
                    RegexOptions.IgnoreCase)) score -= 40;
            return score;
        }

        var found = new List<(string Name, double Score)>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(gameDir, "*.exe"))
            {
                long size = 0;
                try { size = new FileInfo(file).Length; }
                catch (IOException) { }
                found.Add((file, Score(Path.GetFileName(file)) + Math.Log10(Math.Max(1, size)) * 2));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }

        return found.Count == 0 ? string.Empty : found.OrderByDescending(item => item.Score).First().Name;
    }

    // ─────────────────────────────────────────────── exit diagnosis ──
    private static readonly Dictionary<uint, (string Title, string Hint)> ExitText = new()
    {
        [0x80000003] = ("EXCEPTION_BREAKPOINT（0x80000003）", "运行时或游戏主动触发断点，常见于内存申请失败后自行中断"),
        [0xC0000005] = ("EXCEPTION_ACCESS_VIOLATION（0xC0000005）", "访问冲突，多为驱动或运行时读写非法地址"),
        [0xC00000FD] = ("STACK_OVERFLOW（0xC00000FD）", "栈溢出"),
        [0xC0000409] = ("FAST_FAIL（0xC0000409）", "安全 Cookie 被改写或快速失败"),
        [0xC0000094] = ("EXCEPTION_INT_DIVIDE_BY_ZERO（0xC0000094）", "整数除零"),
        [0xC0000135] = ("STATUS_DLL_NOT_FOUND（0xC0000135）", "缺少依赖 DLL：游戏镜像引用的某个 DLL 端口没有提供 shim（常见于尚不支持的商业游戏）"),
        [0xC0000139] = ("STATUS_ENTRYPOINT_NOT_FOUND（0xC0000139）", "DLL 入口点不匹配"),
        [0xC0000142] = ("STATUS_DLL_INIT_FAILED（0xC0000142）", "DLL 初始化失败"),
    };

    internal static ExitDiagnosis DescribeExitCode(int exitCode)
    {
        uint code = unchecked((uint)exitCode);
        if (ExitText.TryGetValue(code, out var known))
            return new ExitDiagnosis { Code = code, Title = known.Title, Hint = known.Hint };
        if (code >= 0xc0000000)
            return new ExitDiagnosis { Code = code, Title = $"0x{code:X}", Hint = "系统异常退出码" };
        return new ExitDiagnosis { Code = code, Title = $"代码 {code}", Hint = string.Empty };
    }

    /// <summary>
    /// Look for the newest victory-family log and pull the failed allocation out
    /// of it, which turns "代码 2147483651" into an explanation.
    /// </summary>
    internal static VictoryLogEvidence? ScanVictoryLog(DateTime since, string? baseDir = null)
    {
        string root = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "victory", "logs");
        if (!Directory.Exists(root))
            return null;

        List<(string Full, string Name, DateTime Modified)> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*.log")
                .Select(file =>
                {
                    try { return (file, Path.GetFileName(file), File.GetLastWriteTimeUtc(file)); }
                    catch (IOException) { return (file, Path.GetFileName(file), DateTime.MinValue); }
                })
                .Where(item => item.Item3 >= since.AddSeconds(-5))
                .OrderByDescending(item => item.Item3)
                .Take(3)
                .ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        foreach (var file in files)
        {
            string text;
            try
            {
                using var stream = new FileStream(file.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long start = Math.Max(0, stream.Length - 512 * 1024);
                stream.Seek(start, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                text = reader.ReadToEnd();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var refused = Regex.Match(text, @"XMemVirtualAlloc refused size=(\d+)[^\n]*?error=([^\n(]+)");
            var available = Regex.Match(text, @"total_mb=(\d+) available_mb=(\d+)");
            if (!refused.Success && !available.Success)
                continue;

            return new VictoryLogEvidence
            {
                File = file.Full,
                Name = file.Name,
                RefusedMb = refused.Success && long.TryParse(refused.Groups[1].Value, out long size)
                    ? (int)Math.Round(size / (1024.0 * 1024.0))
                    : 0,
                Error = refused.Success ? refused.Groups[2].Value.Trim() : string.Empty,
                TotalMb = available.Success && int.TryParse(available.Groups[1].Value, out int total) ? total : 0,
                AvailableMb = available.Success && int.TryParse(available.Groups[2].Value, out int free) ? free : 0,
            };
        }
        return null;
    }

    /// <summary>Does this adapter understand the Series S switch?</summary>
    internal static bool SupportsSeriesS(LauncherAdapter adapter)
    {
        var launch = adapter.Launch;
        if (launch is null)
            return false;
        if (launch.SeriesArgs.Count > 0)
            return true;
        return TemplateMentions(launch.ArgsTemplate, "seriesS") || TemplateMentions(launch.AlwaysArgs, "seriesS");
    }

    private static bool TemplateMentions(IEnumerable<LaunchTemplateItem> items, string key)
    {
        foreach (var item in items)
        {
            if (item.Literal is not null && item.Literal.Contains("{" + key + "}", StringComparison.Ordinal))
                return true;
            if (item.When is not null && item.When.Contains(key, StringComparison.Ordinal))
                return true;
            if (item.Arg is not null && item.Arg.Contains("{" + key + "}", StringComparison.Ordinal))
                return true;
            if (item.Value is not null && item.Value.Contains("{" + key + "}", StringComparison.Ordinal))
                return true;
            if (item.Args is not null && TemplateMentions(item.Args, key))
                return true;
        }
        return false;
    }

    internal static List<string> SeriesArgs(LauncherAdapter adapter)
    {
        var explicitArgs = adapter.Launch?.SeriesArgs ?? [];
        return explicitArgs.Count > 0 ? explicitArgs.Select(arg => arg).ToList() : ["--series-s"];
    }

    /// <summary>Already on the Series S profile? Handles both --series-s and --console series-s.</summary>
    internal static bool HasSeriesS(IReadOnlyList<string> args, LauncherAdapter adapter)
    {
        if (args.Any(arg => arg is "--series-s" or "-s"))
            return true;
        for (int index = 0; index < args.Count - 1; index += 1)
        {
            if (args[index] == "--console" &&
                Regex.IsMatch(args[index + 1], "^series-?s$", RegexOptions.IgnoreCase))
                return true;
        }
        var seriesArgs = SeriesArgs(adapter);
        return adapter.Launch?.SeriesArgs.Count > 0 && args.Count > 0 && seriesArgs.All(args.Contains);
    }

    /// <summary>Add the Series S profile flags, before "--" when the argv has one.</summary>
    internal static List<string> WithSeriesS(IReadOnlyList<string> args, LauncherAdapter adapter)
    {
        var output = new List<string>(args);
        if (HasSeriesS(output, adapter))
            return output;

        var extra = SeriesArgs(adapter);
        int separator = output.IndexOf("--");
        if (separator >= 0)
            output.InsertRange(separator, extra);
        else
            output.AddRange(extra);
        return output;
    }

    internal static string DescribeArgv(IEnumerable<string> args)
    {
        var list = args.ToList();
        return list.Count == 0 ? "（无）" : string.Join(' ', list.Select(Quote));
    }

    private static string Quote(string value) =>
        value.Length > 0 && value.Any(char.IsWhiteSpace) ? $"\"{value}\"" : value;
}
