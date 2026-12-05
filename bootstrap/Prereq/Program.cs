using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace LauncherVI.Prereq;

/// <summary>
/// 运行环境补齐助手：安装器在装完文件之后调它一次。
/// 缺什么补什么，全了立刻退出（退出码 0），不打扰安装流程。
/// <para>
/// 曾经只按包名前缀判断 Windows App Runtime，于是「装了个旧 1.8」的机器会被判定为已就绪，
/// 启动器起来后由 WinAppSDK 自己弹「Required components ... are missing」。
/// 现在按版本比，并且把决定能不能起的三块都查：框架包、DDLM、Main 包。
/// </para>
/// </summary>
internal static class Program
{
    private const string DesktopRuntimeUrl =
        "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/8.0.11/windowsdesktop-runtime-8.0.11-win-x64.exe";

    private static readonly string[] AppRuntimeUrls =
    {
        "https://aka.ms/windowsappsdk/1.8/1.8.260710003/windowsappruntimeinstall-x64.exe",
        "https://aka.ms/windowsappsdk/1.8/latest/windowsappruntimeinstall-x64.exe",
    };

    private const string VcRedistUrl = "https://aka.ms/vs/17/release/vc_redist.x64.exe";
    private static readonly Version AppRuntimeMinimum = new(8000, 921, 1539, 0);
    private static readonly StringBuilder Log = new();

    private static async Task<int> Main(string[] args)
    {
        bool quiet = args.Any(argument => argument.Equals("--quiet", StringComparison.OrdinalIgnoreCase));
        // 只体检不安装：安装器在补完之后用它复核，补不上就明确告诉用户，
        // 而不是让他装完启动、再被 WinAppSDK 的弹窗拦一次。
        bool checkOnly = args.Any(argument => argument.Equals("--check", StringComparison.OrdinalIgnoreCase));
        var missing = new List<string>();

        if (!HasDesktopRuntime())
            missing.Add("desktop");
        if (!HasAppRuntime(out string appRuntimeState))
            missing.Add("appruntime");
        Log.AppendLine($"Windows App Runtime：{appRuntimeState}");
        if (!HasVcRuntime())
            missing.Add("vc");

        Write($"缺失组件：{(missing.Count == 0 ? "无" : string.Join(", ", missing))}");
        if (checkOnly || missing.Count == 0)
        {
            Flush(quiet);
            return missing.Count == 0 ? 0 : 1;
        }

        string work = Path.Combine(Path.GetTempPath(), "launcher-vi-prereq-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        int failures = 0;
        try
        {
            if (missing.Contains("desktop"))
                failures += await EnsureAsync(DesktopRuntimeUrl, Path.Combine(work, "windowsdesktop-runtime-8-win-x64.exe"),
                    "/install /quiet /norestart", ".NET 8 桌面运行时", quiet).ConfigureAwait(false);

            if (missing.Contains("appruntime"))
            {
                bool installed = false;
                foreach (string url in AppRuntimeUrls)
                {
                    int code = await EnsureAsync(url, Path.Combine(work, "WindowsAppRuntimeInstall-x64.exe"),
                        "--quiet", "Windows App Runtime 1.8", quiet).ConfigureAwait(false);
                    installed = HasAppRuntime(out string after);
                    Write($"安装退出码 {code}，复验：{after}");
                    if (installed)
                        break;
                }
                if (!installed)
                    failures++;
            }

            if (missing.Contains("vc"))
                failures += await EnsureAsync(VcRedistUrl, Path.Combine(work, "vc_redist.x64.exe"),
                    "/install /quiet /norestart", "VC++ 2015-2022 运行库", quiet).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            Log.AppendLine("异常：" + error);
            if (!quiet)
                Console.Error.WriteLine(error.Message);
            failures++;
        }
        finally
        {
            try
            {
                if (Directory.Exists(work))
                    Directory.Delete(work, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录清不掉不影响结果。
            }
        }

        Write(failures == 0 ? "运行库补齐完成" : $"有 {failures} 项没装上");
        Flush(quiet);
        return failures == 0 ? 0 : 1;
    }

    private static async Task<int> EnsureAsync(string url, string path, string arguments, string name, bool quiet)
    {
        if (!quiet)
            Console.WriteLine($"正在下载 {name}…");
        Write("下载 " + url);

        try
        {
            await DownloadAsync(url, path).ConfigureAwait(false);
            (int exitCode, string output) = await InstallAsync(path, arguments).ConfigureAwait(false);
            Write($"安装 {name}：退出码 {exitCode}");
            // Microsoft redistributables may ask for a restart after successful installation.
            if (exitCode is 0 or 3010)
                return 0;
            Write($"{name} 安装失败：{output}");
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException
                                      or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Write($"{name} 自动补装失败：{error.Message}。手动下载：{url}");
        }
        return 1;
    }

    private static bool HasDesktopRuntime()
    {
        foreach (string root in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet"),
                 })
        {
            string shared = Path.Combine(root, "shared", "Microsoft.WindowsDesktop.App");
            if (!Directory.Exists(shared))
                continue;

            foreach (string version in Directory.EnumerateDirectories(shared))
            {
                if (Path.GetFileName(version).StartsWith("8.", StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 能不能用，取决于三块同时在且版本够：
    /// <list type="bullet">
    /// <item><c>Microsoft.WindowsAppRuntime.1.8</c> 框架包</item>
    /// <item><c>Microsoft.WinAppRuntime.DDLM.&lt;版本&gt;-x64</c>（非打包进程靠它拿生命周期管理器）</item>
    /// <item><c>MicrosoftCorporationII.WinAppRuntime.Main.1.8</c></item>
    /// </list>
    /// 只查框架包名字前缀是不够的 —— 旧版本同样叫这个名字。
    /// </summary>
    private static bool HasAppRuntime(out string state)
    {
        bool framework = false, ddlm = false, main = false;
        var versions = new List<string>();
        try
        {
            var manager = new PackageManager();
            foreach (Package package in manager.FindPackagesForUser(string.Empty))
            {
                if (package.Id.Architecture != Windows.System.ProcessorArchitecture.X64)
                    continue;

                // 注意：Main 包的名字是 MicrosoftCorporationII.WinAppRuntime.Main.1.8，
                // 并不是以 "Microsoft." 开头，别在这里做统一前缀过滤，否则会误判成缺失。
                string name = package.Id.Name;
                Version version = ToVersion(package.Id.Version);
                if (name.StartsWith("Microsoft.WindowsAppRuntime.1.8", StringComparison.OrdinalIgnoreCase))
                {
                    versions.Add($"framework={version}");
                    framework |= version >= AppRuntimeMinimum;
                }
                else if (name.StartsWith("Microsoft.WinAppRuntime.DDLM.", StringComparison.OrdinalIgnoreCase))
                {
                    ddlm |= version >= AppRuntimeMinimum;
                }
                else if (name.StartsWith("MicrosoftCorporationII.WinAppRuntime.Main.1.8", StringComparison.OrdinalIgnoreCase))
                {
                    versions.Add($"main={version}");
                    main |= version >= AppRuntimeMinimum;
                }
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException
                                          or FileNotFoundException or System.Runtime.InteropServices.COMException)
        {
            // 查不出来就不要拦安装流程：让启动器自己的检查去提示。
            state = "查询失败，按已存在处理：" + error.Message;
            return true;
        }

        state = $"framework={framework} ddlm={ddlm} main={main} 需要的下限={AppRuntimeMinimum} 实际[{string.Join(", ", versions)}]";
        // Main 只用于部署/修复，bootstrapper 运行时不需要它；算进门禁会让「装了别的
        // 1.8 版本 Main」的机器被判成缺失、白白再下载一遍 100 MB。
        return framework && ddlm;
    }

    private static Version ToVersion(PackageVersion version) =>
        new(version.Major, version.Minor, version.Build, version.Revision);

    private static bool HasVcRuntime()
    {
        const string key = @"SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x64";
        try
        {
            using var opened = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(key);
            return opened?.GetValue("Installed") is int installed && installed == 1;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException
                                          or IOException)
        {
            return true;
        }
    }

    private static void Write(string line)
    {
        Log.AppendLine($"{DateTime.Now:HH:mm:ss} {line}");
    }

    /// <summary>把结果写到 %LOCALAPPDATA%\LauncherVI\prereq.log —— 装机失败时才有据可查。</summary>
    private static void Flush(bool quiet)
    {
        if (!quiet)
            Console.WriteLine(Log.ToString());
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LauncherVI");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "prereq.log"), Log.ToString() + Environment.NewLine);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 写不出日志不影响安装。
        }
    }

    private static async Task DownloadAsync(string url, string targetPath)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("LauncherVI.Prereq/0.1");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var target = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await source.CopyToAsync(target, timeout.Token).ConfigureAwait(false);
    }

    private static async Task<(int ExitCode, string Output)> InstallAsync(string installerPath, string arguments)
    {
        var start = new ProcessStartInfo(installerPath, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动安装程序。");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        string text = (await output.ConfigureAwait(false)) + (await error.ConfigureAwait(false));
        return (process.ExitCode, text.Length > 2000 ? text[^2000..] : text);
    }
}
