using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Updates;
using Microsoft.Win32.SafeHandles;

if (args.Length != 6 || args[0] != "--request" || args[2] != "--parent-pid" || args[4] != "--parent-start-utc-ticks"
    || !int.TryParse(args[3], out int parentPid) || parentPid <= 0 || !long.TryParse(args[5], out long parentTicks) || parentTicks <= 0)
    return 64;

string requestFile;
string? transaction = null;
string? transactionRoot = null;
string? staging = null;
string? stagingRoot = null;
FileStream? transactionLock = null;
FileStream? stagingLock = null;
int exitCode;
try
{
    requestFile = Path.GetFullPath(args[1]);
    if (Path.GetFileName(requestFile) != "request.dpapi") return 64;
    transaction = Path.GetDirectoryName(requestFile);
    if (transaction is null || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(transaction), @"\Atx-[0-9a-f]{32}\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return 64;
    transactionRoot = Path.GetDirectoryName(transaction);
    if (transactionRoot is null || Path.GetFileName(transactionRoot) != "transactions") return 64;
    string? runtimeRootFromRequest = Path.GetDirectoryName(transactionRoot);
    if (runtimeRootFromRequest is null || Path.GetFileName(runtimeRootFromRequest) != ".launchervi-update-runtime") return 64;
    UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRootFromRequest);
    UpdateInstallTransaction.EnsureNoReparsePoints(transactionRoot);
    UpdateInstallTransaction.EnsureNoReparsePoints(transaction);
    UpdateInstallTransaction.EnsureNoReparsePoints(requestFile);
    transactionLock = UpdateHelperStaging.OpenActiveLock(transaction);
    UpdateHelperStaging.CleanupStale(Path.Combine(runtimeRootFromRequest, "staging"), "helper-", TimeSpan.FromMinutes(10));
    UpdateHelperStaging.CleanupStale(transactionRoot, "tx-", TimeSpan.FromMinutes(10));

    byte[] protectedBytes = await File.ReadAllBytesAsync(requestFile);
    UpdateHelperRequest handoff = UpdateHelperProtocol.Unprotect(protectedBytes);
    string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(handoff.InstallDirectory));
    string runtimeRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(UpdateHelperStaging.GetRuntimeRoot(install)));
    if (!StringComparer.OrdinalIgnoreCase.Equals(runtimeRoot, runtimeRootFromRequest)) return 64;
    string expectedTransactionRoot = Path.Combine(runtimeRoot, "transactions");
    if (!StringComparer.OrdinalIgnoreCase.Equals(expectedTransactionRoot, transactionRoot)) return 64;
    string stagingProcessPath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the update helper executable.");
    stagingProcessPath = Path.GetFullPath(stagingProcessPath);
    if (Path.GetFileName(stagingProcessPath) != UpdateHelperStaging.HelperExecutableFileName) return 64;
    staging = Path.GetDirectoryName(stagingProcessPath);
    if (staging is null || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(staging), @"\Ahelper-[0-9a-f]{32}\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return 64;
    stagingRoot = Path.GetDirectoryName(staging);
    if (stagingRoot is null || Path.GetFileName(stagingRoot) != "staging") return 64;
    if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(stagingRoot), runtimeRoot)) return 64;
    UpdateInstallTransaction.EnsureNoReparsePoints(stagingProcessPath);
    UpdateInstallTransaction.EnsureNoReparsePoints(staging);
    stagingLock = UpdateHelperStaging.OpenActiveLock(staging);

    string package = Path.GetFullPath(Path.Combine(transaction, handoff.PackageFile));
    string transactionPrefix = transaction + Path.DirectorySeparatorChar;
    if (!package.StartsWith(transactionPrefix, StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(package) != handoff.PackageFile) return 64;
    string parentExecutable = Path.Combine(install, "LauncherVI.exe");
    if (!Directory.Exists(install) || !File.Exists(parentExecutable)) return 64;
    UpdateInstallTransaction.EnsureNoReparsePoints(install);
    UpdateInstallTransaction.EnsureNoReparsePoints(parentExecutable);
    // 父进程可能已经退出了：启动器是「先 Process.Start(助手) 再 Close()」，助手这边
    // 光 dotnet 宿主启动就要一两百毫秒。以前这里直接 GetProcessById，父进程一没就抛
    // ArgumentException 回滚 —— 用户看到的就是「正在启动安装程序 → 程序消失 → 什么都没发生」。
    // 真正确认身份靠的是下面「磁盘上 exe 的 FileVersion == handoff.InstalledVersion」，
    // 所以父进程没了就跳过等待，继续往下走。
    Process? parent = null;
    try
    {
        parent = Process.GetProcessById(parentPid);
    }
    catch (ArgumentException)
    {
        Console.Error.WriteLine("Launcher VI update: the previous launcher process already exited; continuing with the on-disk version check.");
    }

    if (parent is not null)
    {
        using (parent)
        {
            using var exit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            if (!await UpdateParentProcess.WaitForExitAsync(parent, parentTicks, parentExecutable, exit.Token)) return 64;
        }
    }

    string? oldFileVersion = FileVersionInfo.GetVersionInfo(parentExecutable).FileVersion;
    if (oldFileVersion is null || !UpdateVersion.IsValid(oldFileVersion) || oldFileVersion != handoff.InstalledVersion) return 64;
    byte[] envelope = Convert.FromBase64String(handoff.ManifestBase64);
    Uri feed = new(handoff.FeedUri, UriKind.Absolute);
    using var updater = new UpdateFeedClient();
    UpdateRelease release = updater.VerifyConfiguredEnvelope(envelope, feed);
    // 清单里的 version 可能是发布标签（0.1.2-alpha.1）也可能是四段版本；Compare 只认四段，
    // 直接把标签喂进去会抛 ArgumentException，表现就是「更新下载失败：Versions must contain
    // exactly four Int32 components」。统一先归一。
    string releaseComparable = UpdateVersion.Comparable(release.Version);
    if (release.PackageFile != handoff.PackageFile
        || UpdateVersion.Compare(releaseComparable, handoff.InstalledVersion) <= 0) return 64;
    UpdateInstallTransaction.EnsureNoReparsePoints(package);

    var preservedFiles = new Dictionary<string, byte[]>();
    string appearance = Path.Combine(install, "appearance.json");
    if (File.Exists(appearance))
    {
        UpdateInstallTransaction.EnsureNoReparsePoints(appearance);
        var info = new FileInfo(appearance);
        if (info.Length > 1024 * 1024) return 65;
        preservedFiles.Add("appearance.json", await File.ReadAllBytesAsync(appearance));
    }

    // 新 exe 的 FileVersion 是四段的，所以这里也要拿归一后的版本去比（标签清单同样适用）。
    await UpdateInstallTransaction.ApplyZipAsync(release, package, install,
        (directory, token) => ConfirmNewVersionAsync(directory, release.ComparableVersion, token), CancellationToken.None, preservedFiles);
    exitCode = 0;
}
catch (OperationCanceledException) { exitCode = 70; }
catch (Exception error)
{
    // 只打类型名根本没法排查（现场遇到过：只留下一个 ArgumentException）。消息和栈一起打。
    Console.Error.WriteLine("Launcher VI update failed; the previous installation was restored when possible: "
        + error.GetType().Name + ": " + error.Message);
    Console.Error.WriteLine(error.ToString());
    exitCode = 1;
}
finally
{
    stagingLock?.Dispose();
    transactionLock?.Dispose();
    if (transactionRoot is not null && transaction is not null)
        UpdateHelperStaging.CleanupAfterUse(transactionRoot, transaction, "tx-");
    if (stagingRoot is not null && staging is not null)
        UpdateHelperStaging.CleanupAfterUse(stagingRoot, staging, "helper-");
}
return exitCode;

static async Task<bool> ConfirmNewVersionAsync(string install, string version, CancellationToken cancellationToken)
{
    string exe = Path.Combine(install, "LauncherVI.exe");
    if (!StringComparer.Ordinal.Equals(FileVersionInfo.GetVersionInfo(exe).FileVersion, version)) return false;
    string pipeName = "LauncherVI-" + Guid.NewGuid().ToString("N");
    string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(40));
    using Process child = Process.Start(new ProcessStartInfo(exe)
    {
        UseShellExecute = false,
        WorkingDirectory = install,
        ArgumentList = { "--launchervi-health-v1", pipeName, nonce, version },
    }) ?? throw new InvalidOperationException("Updated Launcher VI did not start.");
    bool confirmed = false;
    try
    {
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        await pipe.WaitForConnectionAsync(timeout.Token);
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint clientPid) || clientPid != child.Id) return false;
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(child.MainModule?.FileName ?? string.Empty), exe)) return false;
        byte[] bytes = await ReadLineAsync(pipe, 2048, timeout.Token);
        using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
        JsonElement value = document.RootElement;
        if (value.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(["nonce", "processId", "protocol", "version"], StringComparer.Ordinal) is false) return false;
        if (value.GetProperty("protocol").GetInt32() != 1 || value.GetProperty("processId").GetInt32() != child.Id
            || value.GetProperty("version").GetString() != version || value.GetProperty("nonce").GetString() != nonce) return false;
        await pipe.WriteAsync("READY\n"u8.ToArray(), timeout.Token);
        await pipe.FlushAsync(timeout.Token);
        confirmed = true;
        return true;
    }
    catch (OperationCanceledException) { return false; }
    catch (IOException) { return false; }
    finally
    {
        if (!confirmed && !child.HasExited)
        {
            try { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(8)).Token); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException) { }
        }
    }
}

static async Task<byte[]> ReadLineAsync(Stream stream, int limit, CancellationToken cancellationToken)
{
    using var buffer = new MemoryStream();
    byte[] one = new byte[1];
    while (buffer.Length < limit)
    {
        int count = await stream.ReadAsync(one, cancellationToken);
        if (count == 0) throw new IOException("Health client closed before completing its message.");
        if (one[0] == (byte)'\n') return buffer.ToArray();
        if (one[0] is < 0x20 or > 0x7e) throw new IOException("Health handshake is not ASCII JSON.");
        buffer.WriteByte(one[0]);
    }
    throw new IOException("Health handshake exceeds its size limit.");
}

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
