using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace LauncherVI;

internal sealed class LauncherThemeSoundPlayer : IDisposable
{
    // winmm 的 PlaySound 标志位。SND_ASYNC：立刻返回，声音在后台由系统播，
    // 不会像 SoundPlayer.PlaySync 那样把调用方卡到放完为止。
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndFilename = 0x00020000;

    private readonly object _gate = new();
    private readonly HashSet<PlaybackInstance> _activeInstances = new();
    private bool _disposed;

    internal bool Play(LauncherThemePack? theme, string? profileId, string actionId)
    {
        if (theme is null || string.IsNullOrWhiteSpace(profileId))
            return false;

        var sound = FindSound(theme, profileId, actionId);
        if (sound is null)
            return false;

        string root = Path.GetFullPath(theme.RootPath);
        string path = Path.GetFullPath(Path.Combine(root, sound.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        string rootPrefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            return false;

        // 有 wav 就走 winmm：同一台机器上 MediaPlayer 这条路时不时不出声，
        // 而同一个文件走 winmm（PlaySound / SoundPlayer 都是它）反复实测都有声音。
        // winmm 起不来时才回落 MediaPlayer，那套解码能力原样留着。
        if (IsWaveFile(path))
        {
            StartWavePlayback(path);
            return true;
        }

        Engine.LauncherLog.Write("sound", $"播放 {Path.GetFileName(path)}（回落 MediaPlayer）");
        return PlayWithMediaPlayer(path);
    }

    /// <summary>
    /// 在线程池上起播 wav。PlaySound 用 SND_ASYNC 本身立刻返回，但「打开文件」那一步
    /// 是同步 I/O，放后台免得设置面板被一次磁盘抖动卡住。
    /// </summary>
    private void StartWavePlayback(string path)
    {
        _ = Task.Run(() =>
        {
            string name = Path.GetFileName(path);
            try
            {
                if (PlaySound(path, IntPtr.Zero, SndAsync | SndFilename | SndNoDefault))
                {
                    Engine.LauncherLog.Write("sound", $"播放 {name}（wav/winmm）");
                    return;
                }

                Engine.LauncherLog.Write("sound",
                    $"播放失败 {name}：winmm PlaySound 返回 0（Win32={Marshal.GetLastWin32Error()}），回落 MediaPlayer");
            }
            catch (Exception error) when (IsPlaybackError(error))
            {
                Engine.LauncherLog.Write("sound", $"播放失败 {name}：{error.Message}（回落 MediaPlayer）");
            }

            PlayWithMediaPlayer(path);
        });
    }

    private bool PlayWithMediaPlayer(string path)
    {
        MediaPlayer? player = null;
        MediaSource? source = null;
        PlaybackInstance? instance = null;
        try
        {
            source = MediaSource.CreateFromUri(new Uri(path, UriKind.Absolute));
            player = new MediaPlayer
            {
                AutoPlay = false,
                AudioCategory = MediaPlayerAudioCategory.GameMedia,
                Volume = 1
            };
            instance = new PlaybackInstance(player, source);

            lock (_gate)
            {
                if (_disposed)
                {
                    instance.DisposeResources();
                    return false;
                }

                _activeInstances.Add(instance);
                player.MediaEnded += (_, _) => Release(instance);
                player.MediaFailed += (_, args) =>
                {
                    // 以前只写 Debug 输出，进程一关就没了 —— 用户报"没声音"时无从判断是
                    // 文件坏了、解码失败还是没接线。写进启动器日志，能直接看到 MediaFailed。
                    Engine.LauncherLog.Write("sound", $"播放失败 {Path.GetFileName(path)}：{args.ErrorMessage}");
                    Debug.WriteLine($"Theme UI sound could not play: {args.ErrorMessage}");
                    Release(instance);
                };
                // 「起播了但没声音」时，光看 played=true 分辨不出来：要知道 MediaOpened
                // 有没有到、PlaybackState 是不是 Playing、时长是多少、音量是不是 1。
                player.MediaOpened += (_, _) => Engine.LauncherLog.Write("sound",
                    $"已打开 {Path.GetFileName(path)} 时长={player.PlaybackSession.NaturalDuration.TotalSeconds:0.00}s 音量={player.Volume}");
                player.Source = source;
                player.Play();
                Engine.LauncherLog.Write("sound",
                    $"已起播 {Path.GetFileName(path)} 状态={player.PlaybackSession.PlaybackState} 音量={player.Volume}");
                // 起播那一瞬间永远是 Opening，看不出后面到底跑没跑起来：400ms 后再看一眼。
                // 状态停在 Paused/None = 根本没出声（设备/会话问题）；Playing 却听不到 = 系统静音。
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(400).ConfigureAwait(false);
                        Engine.LauncherLog.Write("sound",
                            $"400ms 后 {Path.GetFileName(path)} 状态={player.PlaybackSession.PlaybackState} 位置={player.PlaybackSession.Position.TotalMilliseconds:0}ms");
                    }
                    catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException
                                                      or System.Runtime.InteropServices.COMException)
                    {
                        // 实例可能已经回收，忽略。
                    }
                });
            }

            return true;
        }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme UI sound could not start: {error.Message}");
            if (instance is not null)
                Release(instance);
            else
                DisposePlayback(player, source);
            return false;
        }
    }

    /// <summary>扩展名是 .wav 才走 winmm；主题包导入时已经校验过文件头是 WAVE/RF64。</summary>
    private static bool IsWaveFile(string path) =>
        path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(string sound, IntPtr module, uint flags);

    private static LauncherThemeSound? FindSound(LauncherThemePack theme, string profileId, string actionId)
    {
        LauncherThemeSound? FindAction(string? id) => id is null ? null : theme.ButtonSounds.FirstOrDefault(sound =>
            string.Equals(sound.ProfileId, profileId, StringComparison.Ordinal) && sound.Id == id);

        // Never substitute a different action or a different profile when an asset is missing.
        (string? legacyId, string? extractedId) = actionId switch
        {
            "selected" => ("click", "vi-02-click"),
            "select" => ("move-setting", "vi-01-select"),
            "progress" => ("seek-drag", "vi-03-seek-drag"),
            "back" => (null, "vi-04-back"),
            "toggle" => (null, "vi-05-toggle"),
            _ => (null, null)
        };
        return FindAction(actionId) ?? FindAction(legacyId) ?? FindAction(extractedId);
    }

    public void Dispose()
    {
        PlaybackInstance[] active;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            active = _activeInstances.ToArray();
            _activeInstances.Clear();
        }

        foreach (var instance in active)
            Release(instance);
    }

    private void Release(PlaybackInstance instance)
    {
        if (!instance.TryBeginDispose())
            return;

        lock (_gate)
            _activeInstances.Remove(instance);

        instance.DisposeResources();
    }

    private static void DisposePlayback(MediaPlayer? player, MediaSource? source)
    {
        try { player?.Dispose(); }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme UI sound player could not close: {error.Message}");
        }

        try { source?.Dispose(); }
        catch (Exception error) when (IsPlaybackError(error))
        {
            Debug.WriteLine($"Theme UI sound source could not close: {error.Message}");
        }
    }

    private static bool IsPlaybackError(Exception error) => error is InvalidOperationException or IOException or
        UnauthorizedAccessException or COMException or ArgumentException or TimeoutException or NotSupportedException;

    private sealed class PlaybackInstance(MediaPlayer player, MediaSource source)
    {
        private int _disposeStarted;

        internal bool TryBeginDispose() => Interlocked.Exchange(ref _disposeStarted, 1) == 0;

        internal void DisposeResources() => DisposePlayback(player, source);
    }
}
