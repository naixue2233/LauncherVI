using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LauncherVI;

/// <summary>
/// One sample of machine load, in percent. <c>-1</c> means "not measurable here" so the
/// card can show a dash instead of a misleading zero.
/// </summary>
internal readonly record struct SystemLoad(double Cpu, double Gpu, double Memory)
{
    internal static SystemLoad Unknown => new(-1, -1, -1);
}

/// <summary>
/// Reads CPU, GPU and memory usage for the monitor widget.
///
/// Everything is Win32: CPU from <c>GetSystemTimes</c> deltas (no performance-counter
/// package needed), memory from <c>GlobalMemoryStatusEx</c>, and GPU from the
/// <c>GPU Engine</c> counters through PDH — the same source Task Manager uses. GPU is
/// the one that can be unavailable, so it degrades to <c>-1</c> rather than failing.
/// </summary>
internal sealed class SystemMonitor : IDisposable
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuBaseline;

    private readonly object _gate = new();
    private IntPtr _query;
    private IntPtr _gpuCounter;
    private bool _gpuUnavailable;

    /// <summary>Take a fresh sample. Safe to call off the UI thread.</summary>
    internal SystemLoad Sample()
    {
        return new SystemLoad(ReadCpu(), ReadGpu(), ReadMemory());
    }

    private double ReadCpu()
    {
        if (!NativeMethods.GetSystemTimes(out var idle, out var kernel, out var user))
            return -1;

        ulong idleTicks = ToTicks(idle);
        ulong kernelTicks = ToTicks(kernel);
        ulong userTicks = ToTicks(user);

        if (!_hasCpuBaseline)
        {
            _prevIdle = idleTicks;
            _prevKernel = kernelTicks;
            _prevUser = userTicks;
            _hasCpuBaseline = true;
            return -1;
        }

        // Kernel time includes idle time, so total = kernel + user.
        ulong idleDelta = idleTicks - _prevIdle;
        ulong totalDelta = (kernelTicks - _prevKernel) + (userTicks - _prevUser);
        _prevIdle = idleTicks;
        _prevKernel = kernelTicks;
        _prevUser = userTicks;

        if (totalDelta == 0)
            return 0;
        double busy = (double)(totalDelta - Math.Min(idleDelta, totalDelta)) / totalDelta * 100;
        return Math.Clamp(busy, 0, 100);
    }

    private static ulong ToTicks(NativeMethods.FileTime value) =>
        ((ulong)value.HighDateTime << 32) | value.LowDateTime;

    private static double ReadMemory()
    {
        var status = new NativeMethods.MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<NativeMethods.MemoryStatusEx>(),
        };
        if (!NativeMethods.GlobalMemoryStatusEx(ref status))
            return -1;
        // dwMemoryLoad is already a whole-number percentage.
        return Math.Clamp(status.MemoryLoad, 0, 100);
    }

    /// <summary>
    /// GPU utilisation from the <c>GPU Engine</c> counters.
    ///
    /// Each engine instance reports its own busiest percentage, so the highest one is
    /// what a person means by "GPU usage" — summing them would exceed 100%.
    /// </summary>
    private double ReadGpu()
    {
        lock (_gate)
        {
            if (_gpuUnavailable)
                return -1;

            try
            {
                if (_query == IntPtr.Zero)
                {
                    if (NativeMethods.PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0)
                    {
                        _gpuUnavailable = true;
                        return -1;
                    }
                    if (NativeMethods.PdhAddEnglishCounterW(_query,
                            @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _gpuCounter) != 0)
                    {
                        _gpuUnavailable = true;
                        Close();
                        return -1;
                    }
                    // First collect just primes the counters; deltas need two.
                    NativeMethods.PdhCollectQueryData(_query);
                    return -1;
                }

                if (NativeMethods.PdhCollectQueryData(_query) != 0)
                {
                    _gpuUnavailable = true;
                    Close();
                    return -1;
                }

                return ReadGpuFromCounter();
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                _gpuUnavailable = true;
                return -1;
            }
        }
    }

    private double ReadGpuFromCounter()
    {
        uint size = 0;
        uint count = 0;
        uint status = NativeMethods.PdhGetFormattedCounterArrayW(_gpuCounter,
            NativeMethods.PdhFormatDouble, ref size, out count, IntPtr.Zero);

        // PDH_MORE_DATA means "call again with a buffer this size".
        if (status != NativeMethods.PdhMoreData || size == 0)
            return 0;

        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            status = NativeMethods.PdhGetFormattedCounterArrayW(_gpuCounter,
                NativeMethods.PdhFormatDouble, ref size, out count, buffer);
            if (status != 0)
                return 0;

            double best = 0;
            int itemSize = Marshal.SizeOf<NativeMethods.CounterValueItem>();
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<NativeMethods.CounterValueItem>(
                    buffer + (i * itemSize));
                if (item.Value.Status != 0)
                    continue;
                double value = item.Value.DoubleValue;
                if (value > best)
                    best = value;
            }
            return Math.Clamp(best, 0, 100);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void Close()
    {
        if (_query != IntPtr.Zero)
        {
            NativeMethods.PdhCloseQuery(_query);
            _query = IntPtr.Zero;
            _gpuCounter = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_gate)
            Close();
    }

    private static class NativeMethods
    {
        internal const uint PdhMoreData = 0x800007D2;
        internal const uint PdhFormatDouble = 0x00000200;

        [StructLayout(LayoutKind.Sequential)]
        internal struct FileTime
        {
            public uint LowDateTime;
            public uint HighDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhysical;
            public ulong AvailablePhysical;
            public ulong TotalPageFile;
            public ulong AvailablePageFile;
            public ulong TotalVirtual;
            public ulong AvailableVirtual;
            public ulong AvailableExtendedVirtual;
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct CounterValue
        {
            [FieldOffset(0)] public uint Status;
            [FieldOffset(8)] public double DoubleValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CounterValueItem
        {
            public IntPtr Name;
            public CounterValue Value;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        internal static extern uint PdhOpenQueryW(string? source, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        internal static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData,
            out IntPtr counter);

        [DllImport("pdh.dll")]
        internal static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        internal static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size,
            out uint itemCount, IntPtr buffer);

        [DllImport("pdh.dll")]
        internal static extern uint PdhCloseQuery(IntPtr query);
    }
}