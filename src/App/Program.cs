using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.ApplicationModel.DynamicDependency;

namespace LauncherVI;

/// <summary>
/// 自定义入口（<c>DISABLE_XAML_GENERATED_MAIN</c>）。
/// <para>
/// 启动器改成框架依赖之后，机器上必须装有 Windows App Runtime 1.8；缺了的话 WinUI 会在
/// 启动阶段直接崩，用户看不到任何有用信息。这里在碰任何 WinUI 类型之前先查一次，
/// 缺了就弹一个小窗，问要不要现在打开下载页。
/// </para>
/// </summary>
public static class Program
{
    private const string RuntimeDownloadUrl =
        "https://aka.ms/windowsappsdk/1.8/1.8.260710003/windowsappruntimeinstall-x64.exe";

    [STAThread]
    private static int Main(string[] args)
    {
#if !LAUNCHER_SELF_CONTAINED
        try
        {
            if (!Bootstrap.TryInitialize(Microsoft.WindowsAppSDK.Release.MajorMinor,
                    Microsoft.WindowsAppSDK.Release.VersionTag,
                    new PackageVersion(Microsoft.WindowsAppSDK.Runtime.Version.UInt64),
                    Bootstrap.InitializeOptions.None, out int error))
                return ReportMissingRuntime($"0x{error:X8}");
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return ReportMissingRuntime(error.Message);
        }
#endif

        return RunApp();
    }

    // Keep WinUI type resolution out of Main until the framework is on the package graph.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int RunApp()
    {
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(p =>
            {
                // WinUI 自动生成的 Main 会做这一步，手写入口必须自己补上：
                // 没有它，所有 await 续体都落在工作线程上，之后碰 XAML 就是
                // RPC_E_WRONG_THREAD（0x8001010E），界面会整片黑掉。
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ShowMessage($"启动器启动失败：{error.Message}\n\n若反复出现，可先安装/修复 Windows App Runtime 1.8。", "Launcher VI", 0x10);
            return 1;
        }
    }

    /// <summary>缺运行时：问一句，愿意就打开下载页。</summary>
    private static int ReportMissingRuntime(string state)
    {
        const uint okCancel = 0x00000001 | 0x00000040;
        string logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherVI", "prereq.log");
        int answer = ShowMessage(
            $"无法加载 Windows App Runtime 1.8（x64）。\n\n" +
            $"Windows App SDK 诊断：{state}\n\n" +
            "请安装或修复微软提供的 Windows App Runtime，再重新启动。\n" +
            "官方下载地址：\n\n" +
            $"{RuntimeDownloadUrl}\n\n补装记录：{logPath}\n\n现在就打开下载页吗？",
            "Launcher VI · 缺少运行时", okCancel);
        if (answer != 1)
            return 2;

        try
        {
            Process.Start(new ProcessStartInfo(RuntimeDownloadUrl) { UseShellExecute = true });
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ShowMessage($"打不开浏览器，请手动下载：\n{RuntimeDownloadUrl}", "Launcher VI", 0x40);
        }

        return 2;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBox(IntPtr owner, string text, string caption, uint type);

    private static int ShowMessage(string text, string caption, uint type) =>
        MessageBox(IntPtr.Zero, text, caption, type);
}
