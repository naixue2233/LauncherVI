using LauncherVI;
using LauncherVI.Engine;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

var wide = new ModernWidgetLayout(840, 512, 122, 3);
var row = wide.Arrange([170, 170, 216], [null, null, null]);
Check(wide.Columns == 3 && wide.CardWidth == 256 && row[0] == (22, 22) && row[2] == (562, 22), "Three equal cards");
Check(wide.ContentHeight == wide.ViewportHeight && wide.ViewportHeight < 512 - 122, "Dock clearance");
var saved = wide.Save(32, 200, 170);
var restored = wide.Restore(saved, 170);
Check(Math.Abs(restored.X - 32) < .01 && Math.Abs(restored.Y - 200) < .01, "Drag round trip");
var edge = wide.Clamp(1000, 1000, 170);
Check(edge.X + wide.CardWidth <= 840 && edge.Y + 170 <= wide.ViewportHeight, "Drag containment");

var narrow = new ModernWidgetLayout(540, 450, 180, 3);
var wrapped = narrow.Arrange([170, 216, 170], [saved, null, null]);
Check(narrow.Columns == 2 && wrapped[2].Y == 14 + 216 + 14, "Measure taller plugins before wrapping");
Check(wrapped[0] == (14, 14) && narrow.ContentHeight > narrow.ViewportHeight, "Reflow colliding positions and scroll");
Check(wide.Arrange([170, 170, 216], [saved, null, null])[0] == restored, "Widening restores the original position");
var single = new ModernWidgetLayout(320, 340, 140, 3);
var column = single.Arrange([170, 170, 170], [null, null, null]);
Check(single.Columns == 1 && column[2].Y + 170 <= single.ContentHeight, "Last card reachable");

Directory.CreateDirectory(LauncherPaths.DataDir);
try
{
    File.WriteAllText(LauncherWidgetSettingsStore.FilePath, """{"positions":{"builtin/fps":{"custom":true,"xRatio":0.7}}}""");
    var settings = LauncherWidgetSettingsStore.Load();
    Check(settings.PositionsFor(true).Count == 0, "Legacy files start modern layout with defaults");
    settings.PositionsFor(true)["builtin/fps"] = saved;
    Check(LauncherWidgetSettingsStore.Save(settings), "Save positions");
    settings = LauncherWidgetSettingsStore.Load();
    Check(settings.PositionsFor(true)["builtin/fps"].XRatio == saved.XRatio, "Modern position persisted");
    settings.PositionsFor(true).Clear();
    Check(settings.PositionsFor(false)["builtin/fps"].XRatio == .7, "Reset is isolated");
}
finally
{
    File.Delete(LauncherWidgetSettingsStore.FilePath);
    Directory.Delete(LauncherPaths.DataDir);
}
Console.WriteLine("WidgetLayoutChecks: ALL PASSED");

namespace LauncherVI.Engine
{
    internal static class LauncherPaths
    {
        internal static string DataDir { get; } = Path.Combine(Path.GetTempPath(), "LauncherVI-widgets-" + Guid.NewGuid().ToString("N"));
    }
}
