using System.ComponentModel;
using System.Diagnostics;

namespace LauncherVI.Updates;

internal static class UpdateParentProcess
{
    internal static async Task<bool> WaitForExitAsync(Process parent, long startTicks, string executable, CancellationToken token)
    {
        try
        {
            if (parent.HasExited) return true;
            if (parent.StartTime.ToUniversalTime().Ticks != startTicks) return false;
            string? fileName = parent.MainModule?.FileName;
            if (fileName is null) return parent.HasExited;
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(fileName), executable)) return false;
            await parent.WaitForExitAsync(token);
            return true;
        }
        catch (Exception error) when ((error is InvalidOperationException or Win32Exception) && parent.HasExited)
        {
            // Process metadata can disappear after lookup but before the executable is read.
            return true;
        }
    }
}
