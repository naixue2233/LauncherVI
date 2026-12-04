using System.Diagnostics;
using System.IO;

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

    internal static ProcessStartInfo StartInfo(string path, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(path)
        {
            WorkingDirectory = Path.GetDirectoryName(path)!,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        return info;
    }
}
