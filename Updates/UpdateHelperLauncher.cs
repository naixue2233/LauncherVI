using System.Diagnostics;

namespace LauncherVI.Updates;

public static class UpdateHelperLauncher
{
    public static void CleanupPreviousRuns()
    {
        try
        {
            string executable = Environment.ProcessPath ?? string.Empty;
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(executable), "LauncherVI.exe")) return;
            executable = Path.GetFullPath(executable);
            string install = Path.GetDirectoryName(executable) ?? string.Empty;
            UpdateInstallTransaction.EnsureNoReparsePoints(executable);
            if (!File.Exists(executable) || install.Length == 0) return;
            string runtimeRoot = UpdateHelperStaging.GetRuntimeRoot(install);
            string stagingRoot = Path.Combine(runtimeRoot, "staging");
            string transactionRoot = Path.Combine(runtimeRoot, "transactions");
            if (!Directory.Exists(runtimeRoot)) return;
            UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRoot);
            UpdateHelperStaging.EnsureSameVolume(stagingRoot, transactionRoot);
            if (Directory.Exists(stagingRoot)) UpdateHelperStaging.CleanupStale(stagingRoot, "helper-", TimeSpan.FromMinutes(1));
            if (Directory.Exists(transactionRoot)) UpdateHelperStaging.CleanupStale(transactionRoot, "tx-", TimeSpan.FromMinutes(1));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or System.Security.SecurityException)
        {
            // Cleanup is best effort; the marker remains for the next startup/update attempt.
        }
    }
    public static async Task<Process> LaunchAsync(UpdateRelease release, string verifiedPackagePath, string installedVersion,
        CancellationToken cancellationToken = default)
    {
        if (!UpdateTrustConfiguration.Compiled.IsConfigured) throw new InvalidOperationException("The release has no approved embedded update trust profile.");
        // Compare 对非法输入会抛 ArgumentException（"v0.2.3"、"0.2.3" 都不合法），
        // 这里先自己判一次，好给用户一句能看懂的话，而不是冒泡成参数异常。
        if (!UpdateVersion.IsValid(release.Version))
            throw new InvalidOperationException($"发布版本号不是四段数字：{release.Version}");
        if (!UpdateVersion.IsValid(installedVersion) || UpdateVersion.Compare(release.Version, installedVersion) <= 0)
            throw new InvalidOperationException("The update must be newer than the installed four-part numeric version.");
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the running launcher executable.");
        string install = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(executable), "LauncherVI.exe"))
            throw new InvalidOperationException("Self-update may only target the dedicated LauncherVI.exe installation directory.");
        UpdateInstallTransaction.EnsureNoReparsePoints(executable);
        if (!File.Exists(Path.Combine(install, "LauncherVI.exe"))) throw new DirectoryNotFoundException("Dedicated Launcher VI installation was not found.");

        // 自更新 zip 不带运行时：本机运行时与清单要求的不一致时立刻停下，别把用户带到一个
        // 起不来的安装上。助手进程还会再查一次（它才是真正动手的那个）。
        string installedRuntime = UpdateRuntimeIdentity.Capture(install);
        if (!UpdateRuntimeIdentity.Matches(installedRuntime, release.Runtime))
            throw new UpdateRuntimeChangedException(installedRuntime, release.Runtime);

        string packageSource = Path.GetFullPath(verifiedPackagePath);
        UpdateInstallTransaction.EnsureNoReparsePoints(packageSource);
        FileInfo packageInfo = new(packageSource);
        if (!packageInfo.Exists || packageInfo.Length != release.SizeBytes)
            throw new InvalidDataException("The verified update package is missing or has an unexpected size.");
        string runtimeRoot = UpdateHelperStaging.GetRuntimeRoot(install);
        string stagingRoot = Path.Combine(runtimeRoot, "staging");
        string transactionRoot = Path.Combine(runtimeRoot, "transactions");
        Directory.CreateDirectory(runtimeRoot);
        Directory.CreateDirectory(stagingRoot);
        Directory.CreateDirectory(transactionRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(runtimeRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(stagingRoot);
        UpdateInstallTransaction.EnsureNoReparsePoints(transactionRoot);
        UpdateHelperStaging.EnsureSameVolume(stagingRoot, transactionRoot);
        UpdateHelperStaging.CleanupStale(stagingRoot, "helper-", TimeSpan.FromMinutes(10));
        UpdateHelperStaging.CleanupStale(transactionRoot, "tx-", TimeSpan.FromMinutes(10));
        UpdateHelperStaging.EnsureAvailableSpace(runtimeRoot,
            checked(packageInfo.Length + UpdateHelperStaging.FreeSpaceReserveBytes));

        UpdateHelperStaging? staged = null;
        string? transaction = null;
        try
        {
            staged = await UpdateHelperStaging.CreateAsync(install, stagingRoot, packageInfo.Length, cancellationToken);
            transaction = UpdateHelperStaging.CreateUniqueDirectory(transactionRoot, "tx-");
            ProcessStartInfo start;
            using (UpdateHelperStaging.CreateActiveLockFile(transaction))
            {
                string package = Path.Combine(transaction, release.PackageFile);
                if (!StringComparer.Ordinal.Equals(Path.GetFileName(package), release.PackageFile))
                    throw new InvalidDataException("The trusted package filename is unsafe.");
                await CopyFileAsync(packageSource, package, cancellationToken);

                using Process parent = Process.GetCurrentProcess();
                var request = new UpdateHelperRequest(1, install, installedVersion, release.FeedUri.AbsoluteUri,
                    Convert.ToBase64String(release.ExportSignedManifest()), release.PackageFile,
                    parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
                string requestPath = Path.Combine(transaction, "request.dpapi");
                byte[] protectedRequest = UpdateHelperProtocol.Protect(request);
                await using (var output = new FileStream(requestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    await output.WriteAsync(protectedRequest, cancellationToken);
                    await output.FlushAsync(cancellationToken);
                }

                start = new ProcessStartInfo(staged.HelperExecutablePath)
                {
                    UseShellExecute = false,
                    WorkingDirectory = staged.DirectoryPath,
                    CreateNoWindow = true,
                };
                start.ArgumentList.Add("--request"); start.ArgumentList.Add(requestPath);
                start.ArgumentList.Add("--parent-pid"); start.ArgumentList.Add(request.ParentPid);
                start.ArgumentList.Add("--parent-start-utc-ticks"); start.ArgumentList.Add(request.ParentStartUtcTicks);
            }
            // The helper opens the same transaction lock exclusively on startup.
            return Process.Start(start) ?? throw new InvalidOperationException("Update Helper did not start.");
        }
        catch
        {
            if (transaction is not null) UpdateHelperStaging.CleanupAfterUse(transactionRoot, transaction, "tx-");
            if (staged is not null) UpdateHelperStaging.CleanupAfterUse(stagingRoot, staged.DirectoryPath, "helper-");
            throw;
        }
    }

    private static async Task CopyFileAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        await using FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using FileStream destination = new(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.WriteThrough);
        byte[] buffer = new byte[131072];
        long copied = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) != 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            copied = checked(copied + read);
        }
        await destination.FlushAsync(cancellationToken);
        if (copied != source.Length) throw new IOException("The verified update package changed while it was being staged.");
    }
}
