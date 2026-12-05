using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal static class LauncherLocalRepository
{
    // Not a catalog owner/repo ID; never send this to the downloader.
    internal const string Id = "@local";

    internal static bool IsExecutable(string path) => Path.IsPathFullyQualified(path)
        && string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)
        && File.Exists(path);

    // TextBox may use CR, LF, or CRLF. Keep every nonblank line literal, including spaces and quotes.
    internal static string[] ParseArguments(string text) =>
        NormalizeArguments(text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    internal static string[] NormalizeArguments(IEnumerable<string>? arguments) => (arguments ?? [])
        .Where(arg => !string.IsNullOrWhiteSpace(arg) && arg.IndexOfAny(['\0', '\r', '\n']) < 0)
        .ToArray();

    /// <summary>
    /// Reads launch.arguments from a repository's version.json (or a nearby launch manifest).
    /// Placeholders are kept intact and expanded when the process starts.
    /// </summary>
    internal static bool TryDetectArguments(string executable, out string[] arguments, out string source)
    {
        arguments = [];
        source = string.Empty;
        string directory = Path.GetDirectoryName(executable) ?? string.Empty;
        if (directory.Length == 0)
            return false;
        string? parent = Path.GetDirectoryName(directory);
        string[] candidates =
        [
            Path.Combine(directory, "version.json"),
            Path.Combine(directory, "launch.json"),
            Path.Combine(directory, "launcher.json"),
            Path.Combine(directory, "repository.json"),
            .. (parent is null ? Array.Empty<string>() : new[]
            {
                Path.Combine(parent, "version.json"),
                Path.Combine(parent, "launch.json"),
            }),
        ];
        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(candidate))
                continue;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(candidate),
                    new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var root = document.RootElement;
                JsonElement launch = root;
                if (root.TryGetProperty("launch", out var launchElement) && launchElement.ValueKind == JsonValueKind.Object)
                    launch = launchElement;
                if (!TryReadStringArray(launch, "arguments", out arguments) &&
                    !TryReadStringArray(launch, "args", out arguments))
                    continue;
                arguments = NormalizeArguments(arguments);
                if (arguments.Length == 0)
                    continue;
                source = candidate;
                return true;
            }
            catch (JsonException)
            {
                // A malformed manifest should not block manual argument entry.
            }
            catch (IOException)
            {
            }
        }
        return false;
    }

    private static bool TryReadStringArray(JsonElement element, string name, out string[] values)
    {
        values = [];
        if (!element.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
            return false;
        var items = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return false;
            items.Add(item.GetString() ?? string.Empty);
        }
        values = items.ToArray();
        return true;
    }

    /// <summary>Expands repository launch placeholders at process start.</summary>
    internal static string[] ExpandArguments(IEnumerable<string> arguments, string installDir, string gameDir, string gameExe)
    {
        string Resolve(string value) => value
            .Replace("{installDir}", installDir, StringComparison.OrdinalIgnoreCase)
            .Replace("{gameDir}", gameDir, StringComparison.OrdinalIgnoreCase)
            .Replace("{gameExe}", gameExe, StringComparison.OrdinalIgnoreCase)
            .Replace("{gamePath}", gameExe, StringComparison.OrdinalIgnoreCase);
        return NormalizeArguments(arguments).Select(Resolve).ToArray();
    }

    internal static Dictionary<string, string> NormalizeEnvironment(
        IEnumerable<KeyValuePair<string, string>>? environment)
    {
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in environment ?? [])
        {
            string name = pair.Key.Trim();
            if (name.Length == 0 || name.Contains('=') || name.Contains('\0'))
                continue;
            string value = pair.Value ?? string.Empty;
            if (value.Contains('\0'))
                continue;
            normalized[name] = value;
        }
        return normalized;
    }

    /// <summary>
    /// Reads a .cmd/.bat launcher: set "KEY=value" lines become per-launch environment
    /// variables, and the script's repository EXE command becomes the launch target.
    /// Placeholders %~dp0, %~1 and %%GAME%% are resolved from the script dir and global game path.
    /// </summary>
    internal static bool TryReadBatchScript(string scriptPath, string gameExe, out string executable,
        out string[] arguments, out Dictionary<string, string> environment, out string error)
    {
        executable = string.Empty;
        arguments = [];
        environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = string.Empty;
        string extension = Path.GetExtension(scriptPath);
        if (!extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            error = "请选择 .cmd 或 .bat 脚本。";
            return false;
        }
        if (!File.Exists(scriptPath))
        {
            error = "脚本不存在。";
            return false;
        }

        string scriptDirectory = Path.GetDirectoryName(Path.GetFullPath(scriptPath))!;
        string gameDirectory = Path.GetDirectoryName(gameExe) ?? string.Empty;
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (gameExe.Length > 0)
            variables["GAME"] = gameExe;
        if (gameDirectory.Length > 0)
            variables["DARNER_GAME_DIR"] = gameDirectory;

        string Expand(string value)
        {
            string expanded = value
                .Replace("%~dp0", scriptDirectory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                .Replace("%~1", gameExe, StringComparison.OrdinalIgnoreCase)
                .Replace("%%~dpI", gameDirectory, StringComparison.OrdinalIgnoreCase)
                .Replace("%%~dp1", gameDirectory, StringComparison.OrdinalIgnoreCase);
            return Regex.Replace(expanded, "%([A-Za-z_][A-Za-z0-9_]*)%", match =>
                variables.TryGetValue(match.Groups[1].Value, out string? replacement) ? replacement : match.Value);
        }

        bool found = false;
        foreach (string raw in File.ReadLines(scriptPath))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("::", StringComparison.Ordinal))
                continue;
            if (line.StartsWith("@", StringComparison.Ordinal))
                line = line[1..].TrimStart();
            if (line.StartsWith("rem ", StringComparison.OrdinalIgnoreCase) || line.Equals("rem", StringComparison.OrdinalIgnoreCase))
                continue;

            if (line.StartsWith("set ", StringComparison.OrdinalIgnoreCase))
            {
                string assignment = line[4..].Trim();
                if (assignment.StartsWith("/", StringComparison.Ordinal))
                    continue;
                if (assignment.Length >= 2 && assignment[0] == '"' && assignment[^1] == '"')
                    assignment = assignment[1..^1];
                int separator = assignment.IndexOf('=');
                if (separator <= 0)
                    continue;
                string name = assignment[..separator].Trim();
                string value = assignment[(separator + 1)..].Trim();
                if (name.Length == 0 || name.Contains('%') || name.Contains(' '))
                    continue;
                if (name.Equals("GAME", StringComparison.OrdinalIgnoreCase) && gameExe.Length > 0)
                    value = gameExe;
                else if (value.Contains("%%~dpI", StringComparison.OrdinalIgnoreCase) ||
                         value.Contains("%%~dp1", StringComparison.OrdinalIgnoreCase))
                    value = gameDirectory;
                else
                    value = Expand(value);
                if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                    value = value[1..^1];
                variables[name] = value;
                continue;
            }

            if (line.StartsWith("if ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("for ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("echo ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("echo.", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("mkdir ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("cd ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("pushd ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("popd", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("pause", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("exit", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("goto ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("setlocal", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("endlocal", StringComparison.OrdinalIgnoreCase))
                continue;

            int redirect = IndexOfUnquoted(line, '>');
            if (redirect >= 0)
                line = line[..redirect].Trim();
            if (line.Length == 0)
                continue;
            var tokens = ParseCommandLine(line).Select(Expand).Where(token => token.Length > 0).ToList();
            if (tokens.Count == 0)
                continue;
            if (tokens[0].Equals("start", StringComparison.OrdinalIgnoreCase) ||
                tokens[0].Equals("call", StringComparison.OrdinalIgnoreCase))
            {
                tokens.RemoveAt(0);
                if (tokens.Count > 0 && tokens[0].Length == 0)
                    tokens.RemoveAt(0);
            }
            if (tokens.Count == 0 || !tokens[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                continue;
            string candidate = tokens[0];
            if (!Path.IsPathFullyQualified(candidate))
                candidate = Path.Combine(scriptDirectory, candidate);
            candidate = Path.GetFullPath(candidate);
            if (!File.Exists(candidate))
            {
                error = $"脚本中的仓库 EXE 不存在：{candidate}";
                return false;
            }
            executable = candidate;
            arguments = NormalizeArguments(tokens.Skip(1));
            found = true;
            break;
        }

        if (!found)
        {
            error = "脚本中没有找到仓库 EXE 启动命令。";
            return false;
        }
        if (gameExe.Length > 0)
            variables["GAME"] = gameExe;
        if (gameDirectory.Length > 0)
            variables["DARNER_GAME_DIR"] = gameDirectory;
        environment = NormalizeEnvironment(variables);
        return true;
    }

    private static int IndexOfUnquoted(string text, char target)
    {
        bool quoted = false;
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] == '"')
                quoted = !quoted;
            else if (!quoted && text[index] == target)
                return index;
        }
        return -1;
    }

    private static List<string> ParseCommandLine(string command)
    {
        var tokens = new List<string>();
        var token = new StringBuilder();
        bool quoted = false;
        foreach (char character in command)
        {
            if (character == '"')
            {
                quoted = !quoted;
                continue;
            }
            if (!quoted && char.IsWhiteSpace(character))
            {
                if (token.Length > 0)
                {
                    tokens.Add(token.ToString());
                    token.Clear();
                }
                continue;
            }
            token.Append(character);
        }
        if (token.Length > 0)
            tokens.Add(token.ToString());
        return tokens;
    }

    internal static ProcessStartInfo StartInfo(string path, IEnumerable<string> arguments,
        string? gameDir = null, string? gameExe = null,
        IEnumerable<KeyValuePair<string, string>>? environment = null)
    {
        string installDir = Path.GetDirectoryName(path)!;
        var info = new ProcessStartInfo(path)
        {
            WorkingDirectory = installDir,
            UseShellExecute = false,
        };
        foreach (string argument in ExpandArguments(arguments, installDir, gameDir ?? string.Empty, gameExe ?? string.Empty))
            info.ArgumentList.Add(argument);
        foreach (var pair in NormalizeEnvironment(environment))
            info.Environment[pair.Key] = pair.Value;
        return info;
    }
}
