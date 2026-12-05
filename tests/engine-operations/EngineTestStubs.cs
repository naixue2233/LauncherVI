using System.Diagnostics;
using System.Text;

namespace LauncherVI.Engine;

internal static class LauncherHttpAccess
{
    internal static HttpClient Client { get; } = new(new HttpClientHandler { UseProxy = false });
}

internal static class LauncherLog
{
    internal static void Write(string category, string message) => Console.WriteLine($"[{category}] {message}");
}

internal sealed class LauncherSettings
{
    internal SaveSettings Saves { get; } = new();

    // LauncherSaves 现在也会扫游戏目录（PR #47），桩里得有这个字段。
    internal string GameDir { get; set; } = string.Empty;
}

internal sealed class SaveSettings
{
    internal string Dir { get; set; } = string.Empty;
    internal string BackupDir { get; set; } = string.Empty;
    internal bool AutoBackup { get; set; } = true;
    internal int KeepBackups { get; set; } = 10;
    internal string ActiveSlot { get; set; } = string.Empty;
    internal Dictionary<string, string> ActiveSlots { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> PendingSlotSources { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal readonly record struct ProcessResult(int ExitCode, string Output, string Error)
{
    internal bool Ok => ExitCode == 0;
    internal string Combined => string.IsNullOrEmpty(Error) ? Output : $"{Output}{Environment.NewLine}{Error}";
}

internal static class LauncherProcess
{
    internal static string? SystemTool(string name)
    {
        string candidate = Path.Combine(Environment.SystemDirectory, name);
        return File.Exists(candidate) ? candidate : null;
    }

    internal static ProcessStartInfo StartInfo(string fileName, IEnumerable<string> arguments, string? workdir = null,
        IReadOnlyDictionary<string, string>? environment = null, bool redirect = true)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirect,
            RedirectStandardError = redirect,
        };
        if (redirect)
        {
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
        }
        if (!string.IsNullOrWhiteSpace(workdir))
            info.WorkingDirectory = workdir;
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        if (environment is not null)
        {
            foreach (var (key, value) in environment)
                info.Environment[key] = value;
        }
        return info;
    }

    internal static string FirstLine(string text) =>
        text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? string.Empty;
}

internal static class LauncherJob
{
    internal static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
