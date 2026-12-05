using System.Runtime.InteropServices;

namespace LauncherVI.Engine;

/// <summary>
/// 进程令牌的完整性级别（Windows 的 IL）。取值就是 SID 末尾那个 RID，和
/// <c>whoami /groups</c> 里 <c>Mandatory Label\…</c> 那一行的 S-1-16-xxxx 后缀一致。
/// </summary>
internal enum LauncherIntegrityLevel
{
    /// <summary>读不到（非 Windows、调用失败）。这个值不当成「正常」也不当成「受限」。</summary>
    Unknown = 0,
    Untrusted = 0x0000,
    Low = 0x1000,
    Medium = 0x2000,
    High = 0x3000,
    System = 0x4000,
}

/// <summary>
/// 启动器自己是低完整性进程吗？
/// <para>
/// 起因见 issue #43：启动器装在带 Low 完整性标签的目录里（<c>icacls &lt;dir&gt; /setintegritylevel (OI)(CI)L</c>），
/// Windows 让从这里起的进程以 Low 运行，于是写 Medium 的 <c>%LOCALAPPDATA%\LauncherVI</c> 全部被拒，
/// 报出来只是 <c>Access is denied</c>，用户完全看不出是「安装位置」的问题。
/// </para>
/// <para>
/// 只读一次并缓存：令牌的完整性级别在一个进程里不会变。读不到就返回
/// <see cref="LauncherIntegrityLevel.Unknown"/>，界面据此**不显示**任何额外提示（宁可不提示，也别误报）。
/// </para>
/// </summary>
internal static class LauncherIntegrity
{
    /// <summary><c>TOKEN_INFORMATION_CLASS.TokenIntegrityLevel</c>。</summary>
    private const int TokenIntegrityLevel = 25;

    /// <summary><c>TOKEN_QUERY</c>。</summary>
    private const uint TokenQuery = 0x0008;

    private static readonly object Gate = new();
    private static bool _probed;
    private static LauncherIntegrityLevel _level;

    /// <summary>当前进程的完整性级别（首次访问时探测并缓存）。</summary>
    internal static LauncherIntegrityLevel Current
    {
        get
        {
            lock (Gate)
            {
                if (!_probed)
                {
                    _level = Probe();
                    _probed = true;
                }
                return _level;
            }
        }
    }

    /// <summary>确认是 Low：只有读到确切值才算，Unknown 一律不认。</summary>
    internal static bool IsLow => Current == LauncherIntegrityLevel.Low;

    /// <summary>日志 / 诊断用的一行说明（含 SID 后缀，方便对着 <c>whoami</c> 核）。</summary>
    internal static string Describe()
    {
        LauncherIntegrityLevel level = Current;
        return level == LauncherIntegrityLevel.Unknown
            ? "完整性级别读取失败"
            : $"完整性级别 {level}（S-1-16-{((int)level).ToString("X", System.Globalization.CultureInfo.InvariantCulture)}）";
    }

    private static LauncherIntegrityLevel Probe()
    {
        IntPtr token = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token))
                return LauncherIntegrityLevel.Unknown;

            // 先问长度：TOKEN_MANDATORY_LABEL 里跟着一个变长 SID，长度不固定。
            _ = GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out uint needed);
            if (needed == 0)
                return LauncherIntegrityLevel.Unknown;

            buffer = Marshal.AllocHGlobal((int)needed);
            if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, needed, out _))
                return LauncherIntegrityLevel.Unknown;

            // TOKEN_MANDATORY_LABEL { SID_AND_ATTRIBUTES Label; } —— Label 是第一个字段，
            // 而 SID_AND_ATTRIBUTES 的第一个字段就是 SID 指针。
            IntPtr sid = Marshal.ReadIntPtr(buffer);
            if (sid == IntPtr.Zero)
                return LauncherIntegrityLevel.Unknown;

            IntPtr countPointer = GetSidSubAuthorityCount(sid);
            if (countPointer == IntPtr.Zero)
                return LauncherIntegrityLevel.Unknown;
            int count = Marshal.ReadByte(countPointer);
            if (count <= 0)
                return LauncherIntegrityLevel.Unknown;

            // 完整性级别就是最后一个子授权（RID）：0x1000 Low、0x2000 Medium、0x3000 High。
            IntPtr ridPointer = GetSidSubAuthority(sid, (uint)(count - 1));
            if (ridPointer == IntPtr.Zero)
                return LauncherIntegrityLevel.Unknown;

            return (LauncherIntegrityLevel)Marshal.ReadInt32(ridPointer);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
                                          or MarshalDirectiveException)
        {
            // 老系统或裁剪过的运行时：读不到就当 Unknown，别让诊断把启动拦下来。
            return LauncherIntegrityLevel.Unknown;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                Marshal.FreeHGlobal(buffer);
            if (token != IntPtr.Zero)
                CloseHandle(token);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, IntPtr information,
        uint length, out uint returned);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
}
