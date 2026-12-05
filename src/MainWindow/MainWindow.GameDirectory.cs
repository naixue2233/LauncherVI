using System;
using System.IO;
using System.Threading.Tasks;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace LauncherVI;

public sealed partial class MainWindow
{
    /// <summary>
    /// 还没选游戏目录时，主界面那个按钮就是「选择游戏目录」：挑一个目录、落盘，
    /// 并把「仓库位置 / 着色器位置」里还没设过的两项定位到游戏目录下的默认位置
    /// （全部收在 <see cref="LauncherRuntime.SelectGameDirectory"/> 里），然后按新状态重算按钮。
    /// 取消选择什么都不做 —— 按钮仍然停在「选择游戏目录」。
    /// </summary>
    private async Task ChooseGameDirectoryAsync()
    {
        LauncherLog.Write("settings", "主界面：打开游戏目录选择器");
        string? picked = await PickGameDirectoryAsync();
        if (picked is null)
        {
            LauncherLog.Write("settings", "主界面：没有选择游戏目录（取消或选择器不可用）");
            return;
        }

        LauncherRuntime.SelectGameDirectory(picked);
        UpdateLaunchHint();
        UpdateLaunchAvailability();
    }

    /// <summary>
    /// 目录选择器：HWND 取不到时 InitializeWithWindow 会失败，所以先判一次空句柄，
    /// 拿不到句柄宁可不开（记一行日志），也不让异常从 async void 里逃出去。
    /// </summary>
    private async Task<string?> PickGameDirectoryAsync()
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, handle);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception error) when (error is InvalidOperationException
                                          or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException
                                          or IOException)
        {
            // 选择器起不来（没有前台、HWND 无效、被策略拦下）时只记日志：按钮停原样，别把异常抛进 async void。
            LauncherLog.Write("settings",
                $"主界面：打开游戏目录选择器失败：{error.GetType().Name} 0x{error.HResult:X8} {error.Message}");
            return null;
        }
    }
}
