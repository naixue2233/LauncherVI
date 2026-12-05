namespace LauncherV.Canvas;

/// <summary>One machine-load sample, in percent. -1 means "not measurable".</summary>
internal readonly record struct SystemLoad(double Cpu, double Gpu, double Memory)
{
    internal static SystemLoad Unknown => new(-1, -1, -1);
}
