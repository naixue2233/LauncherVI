using System.Runtime.CompilerServices;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherThemePackStore? _themePackStore;
    private IReadOnlyList<LauncherThemePack> _installedThemePacks = Array.Empty<LauncherThemePack>();
    private LauncherThemePack? _activeThemePack;
    private readonly LauncherThemeSoundPlayer _themeSoundPlayer = new();
    private CancellationTokenSource? _themePreviewCancellation;
    private bool _launchLoadingScreenOpen;
    private bool _returningFromLaunchLoading;
    private Task? _returningFromLaunchLoadingTask;
    private bool _inlineLaunchLoading;
    private bool _hasProtocolActivation;
    private bool _themeStoreUnavailable;
    private bool _themeImportPending;
    private bool _suppressNextRepositoryPickerOpenSound;
    private readonly HashSet<Control> _themePointerTargets = new();
    private readonly ConditionalWeakTable<UIElement, object> _themeSoundKeyScopes = new();
    private PointerEventHandler? _themeSliderReleaseHandler;
    private object? _pendingThemeKeySound;

    // 主题包是运行期才会装上/选中的，而 launcher 模式的渲染器只在启动时按当时的包起过一次。
    // 这里记下「launcher 渲染器现在代表哪个包」，包一变就沿同一条启动路径重建。
    private string? _launcherRendererPackSignature;
    private bool _launcherRendererSyncRunning;
    private bool _launcherRendererSyncPending;
    private bool _launcherRendererDeferred;

    private void InitializeThemeSystem()
    {
        try
        {
            var store = new LauncherThemePackStore();
            _themePackStore = store;
            try
            {
                _installedThemePacks = store.LoadInstalled();
            }
            catch (Exception error) when (IsThemeStoreError(error))
            {
                _themeStoreUnavailable = true;
                _installedThemePacks = Array.Empty<LauncherThemePack>();
            }
        }
        catch (Exception error) when (IsThemeStoreError(error))
        {
            _themeStoreUnavailable = true;
            _themePackStore = null;
            _installedThemePacks = Array.Empty<LauncherThemePack>();
        }

        _activeThemePack = _installedThemePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId);
        // 启动那次 launcher 场景就是按这个包起的，先记下来：否则开机后任何一次外观变更
        // （换配色、动缩放）都会被当成「包变了」而把开场重播一遍。
        _launcherRendererPackSignature = LauncherRendererSignature(_activeThemePack);
        Engine.LauncherLog.Write("theme",
            $"主题包已装={_installedThemePacks.Count}[{string.Join(", ", _installedThemePacks.Select(pack => pack.Id))}] " +
            $"activeId={_appearance.ActiveThemePackId ?? "(空)"} 生效={_activeThemePack?.Id ?? "(无)"} " +
            $"storeUnavailable={_themeStoreUnavailable}");
        PreferencesPane.SetThemePacks(_installedThemePacks);
        if (_themeStoreUnavailable)
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInvalidInstalled"), error: true);
        PreferencesPane.ThemePackInstallRequested += ThemePackInstallRequested;
        PreferencesPane.ThemePreviewRequested += ThemePreviewRequested;
        PreferencesPane.ThemePackUninstallRequested += ThemePackUninstallRequested;
        PreferencesPane.ThemePackStoreInstalled += ThemePackStoreInstalled;
        PreferencesPane.InitializeThemeStore(_themePackStore, _lifetime.Token);
        // 换包（下拉框「设为当前」/在线列表）最终都落成 AppearanceChanged。
        // 它在 InitializeAppearance 里先订阅过一次 ApplyAppearance，所以到这里 _activeThemePack 已经是新的。
        PreferencesPane.AppearanceChanged += (_, _) => RequestLauncherThemeRendererSync("外观变更");
        PreferencesPane.Dismissed += (_, _) =>
        {
            if (!_launcherRendererDeferred)
                return;
            // 排到面板自己的收尾之后再补建：构造函数里那个 Dismissed 会恢复主界面交互，
            // 抢在它前面起开场，交互状态会当场被顶回去。
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => RequestLauncherThemeRendererSync("设置页收起"));
        };
        ThemePlayback.ReturnRequested += (_, _) =>
        {
            PlayThemeSound("back");
            _ = ReturnFromLaunchLoadingAsync();
        };
        Root.PreviewKeyDown += InlineLaunch_PreviewKeyDown;
        InitializeThemeSounds();
        ThemePlayback.SetPalette(_palette, _highContrast,
            _appearance.UseThemeColorOverride ? _activeThemePack?.DanmakuAccent : null);
        ThemePlayback.SetLoadingScale(_appearance.LoadingStatusBarScalePercent);
        ApplyAppearance();
        // 第一次按方向键之前就把当前档位的播放器建好，别让那次按键替我们付开文件的钱。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, PreloadThemeSoundPlayers);
    }

    private static bool IsThemeStoreError(Exception error) => error is LauncherThemePackStoreException or IOException or
        UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
    private async void ThemePackInstallRequested(object? sender, EventArgs args)
    {
        if (_closed || _themeImportPending)
            return;
        if (_themePackStore is not { } store)
        {
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInvalidInstalled"), error: true);
            return;
        }

        _themeImportPending = true;
        bool picking = true;
        try
        {
            var selectedPath = LauncherThemeFilePicker.Pick(
                Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id), _text.Get("themePackInstall"));
            if (selectedPath is null || _closed)
                return;

            picking = false;
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInstalling"));
            LauncherThemePack installed = await store.InstallArchiveAsync(selectedPath, _lifetime.Token);
            if (_closed)
                return;

            RefreshInstalledThemePacks();
            if (!_themeStoreUnavailable)
                PreferencesPane.SetThemePackStatus(string.Format(_text.Get("themePackInstalledFormat"), installed.DisplayName));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsThemeStoreError(error) || error is InvalidDataException or InvalidOperationException or
            System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            if (_closed)
                return;
            string key = picking ? "themePackPickerFailed" : error switch
            {
                LauncherThemePackAlreadyInstalledException => "themePackInstallConflict",
                LauncherThemePackValidationException { InnerException: NotSupportedException } => "themePackInstallUnsupported",
                LauncherThemePackValidationException or InvalidDataException => "themePackInstallInvalid",
                LauncherThemePackSpaceException => "themePackNoSpace",
                UnauthorizedAccessException or System.Security.SecurityException => "themePackInstallAccessDenied",
                IOException { HResult: unchecked((int)0x80070005) } => "themePackInstallAccessDenied",
                IOException => "themePackInstallStorageError",
                NotSupportedException => "themePackInstallUnsupported",
                _ => "themePackInstallFailed"
            };
            string message = _text.Get(key);
            if (picking || key is "themePackInstallFailed" or "themePackInstallAccessDenied" or "themePackInstallStorageError")
                message += $" (0x{error.HResult:X8})";
            PreferencesPane.SetThemePackStatus(message, error: true);
        }
        finally
        {
            _themeImportPending = false;
        }
    }
    private async void ThemePreviewRequested(LauncherThemePreviewKind kind)
    {
        if (_closed || _launchLoadingScreenOpen || _inlineLaunchLoading || _activeThemePack is null)
            return;

        if (PreferencesPane.IsOpen)
            await PreferencesPane.DismissForThemePreviewAsync();
        if (_closed || _launchLoadingScreenOpen || _inlineLaunchLoading || _activeThemePack is null)
            return;

        if (kind == LauncherThemePreviewKind.LauncherIntro)
        {
            if (_activeThemePack.LauncherIntroFrames.Count == 0 && _activeThemePack.LauncherIntroVideo is null && !_activeThemePack.SupportsLayeredScenePlayback)
                return;
            SetMainInteractive(false);
            try
            {
                await ThemePlayback.PlayLauncherIntroAsync(_activeThemePack, _text.Get, _reduceMotion);
            }
            finally
            {
                // 不能只看"加载页有没有开"：预览期间被协议激活抢开加载页时，
                // 这个 finally 曾经直接跳过恢复，主界面就永久点不动了。
                RefreshMainInteractive();
                if (!_closed)
                    LaunchButton.Focus(FocusState.Programmatic);
            }
            return;
        }

        await ShowGameLoadingPreviewAsync();
    }

    internal void SetGameLaunchLoadingStatus(string? information, double? percentage = null)
    {
        var layout = _activeThemePack?.LoadingTextLayout ?? LauncherThemeLoadingTextLayout.Vi;
        if (_launchLoadingScreenOpen)
        {
            ThemePlayback.SetLoadingStatus(information, percentage);
            return;
        }
        if (_inlineLaunchLoading)
        {
            string caption = LauncherThemePlayback.FormatLoadingStatus(layout, information, percentage, _text.Get);
            SetLaunchHint(string.IsNullOrWhiteSpace(information) ? null : caption);
            LaunchProgressBar.IsIndeterminate = percentage is null;
            if (percentage is { } value)
                LaunchProgressBar.Value = Math.Clamp(value, 0, 100);
            LaunchProgressBar.Visibility = Visibility.Visible;
        }
    }

    private async Task BeginGameLaunchLoadingAsync()
    {
        if (_launchLoadingScreenOpen || _inlineLaunchLoading || _closed)
            return;

        if (_activeThemePack is not { } theme || !_appearance.UseGameLoadingScreen)
        {
            _inlineLaunchLoading = true;
            SetLaunchButtonState(starting: true);
            return;
        }

        _launchLoadingScreenOpen = true;
        ApplySettingsRail();
        SetLaunchButtonState(starting: true);
        if (!await ThemePlayback.ShowGameLaunchAsync(theme, _text.Get, _reduceMotion,
                _appearance.LoadingStatusBarScalePercent))
        {
            // No playback layer could be attached. Keep the inline launch state cancellable.
            _launchLoadingScreenOpen = false;
            _inlineLaunchLoading = true;
        }
    }

    private void SetLaunchButtonState(bool starting)
    {
        if (starting && LaunchButton.FocusState != FocusState.Unfocused)
            RepositoryPicker.FocusTargetButton.Focus(FocusState.Programmatic);
        LaunchButton.IsEnabled = !starting;
        LaunchLabel.Text = _text.Get(starting ? "themeLoadingInlineLabel" : "launch");
        AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
        LaunchProgressBar.IsIndeterminate = false;
        LaunchProgressBar.Value = 0;
        LaunchProgressBar.Visibility = Visibility.Collapsed;
        if (starting)
        {
            SetLaunchHint(null);
        }
        else
        {
            UpdateLaunchHint();
            // 取消 / 失败 / 正常结束都按真实状态重算文案，避免停在「启动游戏」。
            UpdateLaunchAvailability();
        }
        UpdateForceStopButton();
    }

    private async Task ShowGameLoadingPreviewAsync()
    {
        if (_closed || _launchLoadingScreenOpen || _inlineLaunchLoading || _activeThemePack is not { } theme)
            return;

        _launchLoadingScreenOpen = true;
        ApplySettingsRail();
        LaunchButton.IsEnabled = false;
        _themePreviewCancellation?.Cancel();
        _themePreviewCancellation?.Dispose();
        _themePreviewCancellation = new CancellationTokenSource();
        CancellationToken cancellation = _themePreviewCancellation.Token;
        bool attached = await ThemePlayback.ShowGameLaunchAsync(theme, _text.Get, _reduceMotion,
            _appearance.LoadingStatusBarScalePercent);
        if (_closed || cancellation.IsCancellationRequested)
            return;
        if (!attached)
        {
            await ReturnFromLaunchLoadingAsync();
            return;
        }
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(12), cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        if (!cancellation.IsCancellationRequested && !_closed)
            await ReturnFromLaunchLoadingAsync();
    }

    private async void ThemePackUninstallRequested(string id) => await UninstallThemePackAsync(id);

    /// <summary>在线主题包已下载并通过校验安装：重新读目录，让已安装列表与当前主题立刻生效。</summary>
    private void ThemePackStoreInstalled(object? sender, EventArgs args)
    {
        if (_closed)
            return;
        RefreshInstalledThemePacks();
        ApplyAppearance();
        // 在线列表装完会直接设为当前；这条路径走的是 ApplyAppearance，不发 AppearanceChanged。
        RequestLauncherThemeRendererSync("在线主题包安装完成");
    }

    private async Task UninstallThemePackAsync(string id)
    {
        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = LauncherDialog.Create(Root.XamlRoot, theme, _text.Get("themePackConfirmRemoveTitle"),
            LauncherDialog.Text(_text.Get("themePackConfirmRemoveBody"), theme),
            primaryButtonText: _text.Get("themePackRemove"),
            closeButtonText: _text.Get("close"),
            defaultButton: ContentDialogButton.Close);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed)
            return;

        var store = _themePackStore;
        if (store is null)
            return;
        try
        {
            bool wasActive = _appearance.ActiveThemePackId == id;
            if (!store.Uninstall(id))
                return;

            if (wasActive)
            {
                _appearance = _appearance with
                {
                    ActiveThemePackId = null,
                    UseLauncherIntro = false,
                    UseThemeColorOverride = false,
                    UseGameLoadingScreen = false
                };
                _ = LauncherAppearanceFile.Save(_appearance);
            }
            RefreshInstalledThemePacks();
            ApplyAppearance();
            // 卸掉的正是当前包时这里已经变成「无主题」：那条 launcher 渲染器得跟着收掉。
            RequestLauncherThemeRendererSync("卸载主题包");
            PreferencesPane.SetThemePackStatus(_text.Get("themePackRemoved"));
        }
        catch (Exception error) when (IsThemeStoreError(error) || error is InvalidDataException)
        {
            if (!_closed)
                PreferencesPane.SetThemePackStatus(_text.Get("themePackInstallFailed"), error: true);
        }
    }

    private void RefreshInstalledThemePacks()
    {
        var store = _themePackStore;
        if (store is null)
        {
            _installedThemePacks = Array.Empty<LauncherThemePack>();
            _activeThemePack = null;
            PreferencesPane.SetThemePacks(_installedThemePacks);
            ThemePlayback.SetPalette(_palette, _highContrast,
                _appearance.UseThemeColorOverride ? _activeThemePack?.DanmakuAccent : null);
            return;
        }

        try
        {
            _installedThemePacks = store.LoadInstalled();
            _themeStoreUnavailable = false;
        }
        catch (Exception error) when (IsThemeStoreError(error))
        {
            _installedThemePacks = Array.Empty<LauncherThemePack>();
            _themeStoreUnavailable = true;
            PreferencesPane.SetThemePackStatus(_text.Get("themePackInvalidInstalled"), error: true);
        }
        _activeThemePack = _installedThemePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId);
        PreferencesPane.SetThemePacks(_installedThemePacks);
        ThemePlayback.SetPalette(_palette, _highContrast,
            _appearance.UseThemeColorOverride ? _activeThemePack?.DanmakuAccent : null);
        PreloadThemeSoundPlayers();
    }

    /// <summary>
    /// 把当前音效档位的播放器提前建好（不发声）。「建 MediaPlayer + 开音频文件」是一次性重活，
    /// 留在第一次按键上会变成一次 ~130ms 的卡顿尖峰；放后台线程做掉，键盘路径就只剩 Seek+Play。
    /// </summary>
    private void PreloadThemeSoundPlayers()
    {
        LauncherThemePack? pack = _activeThemePack;
        string? profileId = _appearance.SelectedKeySoundProfileId;
        if (pack is null || string.IsNullOrEmpty(profileId))
            return;
        _ = Task.Run(() => _themeSoundPlayer.Preload(pack, profileId));
    }
    private void InlineLaunch_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        // 装了主题时走的是主题加载页（_launchLoadingScreenOpen），Esc 也要能取消。
        if ((!_inlineLaunchLoading && !_launchLoadingScreenOpen) || args.Handled
            || args.Key is not (VirtualKey.Escape or VirtualKey.Back))
            return;
        args.Handled = true;
        if (!args.KeyStatus.WasKeyDown)
        {
            PlayThemeSound("back");
            CancelPendingLaunch();
            _ = ReturnFromLaunchLoadingAsync();
        }
    }

    private void InitializeThemeSounds()
    {
        PreferencesPane.BackNavigationRequested += (_, _) => PlayThemeSound("back");
        // 一级进二级是「按下」（selected）；select 只留给同层移动选中项。
        PreferencesPane.EnterLevelSoundRequested += (_, _) => PlayThemeSound("selected");
        PreferencesPane.SliderProgressSoundRequested += (_, _) => PlayThemeSound("progress");
        PreferencesPane.PluginsSoundRequested += (_, id) => PlayThemeSound(id);
        AttachThemeSoundKeyScope(Root);
        Root.Loaded += (_, _) => AttachThemeSoundHandlers();
    }

    private void AttachThemeSoundKeyScope(UIElement scope)
    {
        if (_themeSoundKeyScopes.TryGetValue(scope, out _))
            return;
        _themeSoundKeyScopes.Add(scope, new object());
        // 注意主界面：空间导航（SpatialControl_PreviewKeyDown）也挂在 Root 上，且注册得比这里早，
        // 隧道阶段它会先把方向键吃掉（Handled=true）并把焦点挪走。所以这里不可能也不该处理主界面
        // 的方向键——「选择」音由真正移动焦点的那个人发（见 SpatialControl_PreviewKeyDown），
        // 保持一来一回各一声。改成 handledEventsToo 反而会让焦点快照取到「已经挪过去」的那个，
        // 判定必然 moved=False，照样没声音（0.2.1-alpha.5 之后的排查记录）。
        scope.PreviewKeyDown += ThemeNavigation_PreviewKeyDown;
        scope.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) => _pendingThemeKeySound = null), handledEventsToo: true);
    }

    private void ThemeNavigation_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || _closed || Root.XamlRoot is not { } xamlRoot)
            return;

        ThemeKeySoundDiag($"进入判定 key={args.Key} focus={DescribeFocusedElement()}");

        _pendingThemeKeySound = null;
        var previousFocus = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
        var source = args.OriginalSource as DependencyObject ?? previousFocus;
        var selector = FindThemeSoundSelector(source) ?? FindThemeSoundSelector(previousFocus);
        var combo = selector as ComboBox;
        var key = args.Key;
        bool isAlt = args.KeyStatus.IsMenuKeyDown;

        // Let Alt+Down open the combo before the settings pane handles Down as focus navigation.
        if (key == VirtualKey.Down && isAlt && combo is { IsEnabled: true, IsDropDownOpen: false })
        {
            args.Handled = true;
            combo.IsDropDownOpen = true;
            return;
        }

        if (combo is { IsDropDownOpen: true })
        {
            if (key == VirtualKey.Escape)
            {
                // Keep native Escape cancellation (including restoring any tentative selection).
                QueueThemeKeySound("back", () => !combo.IsDropDownOpen);
                return;
            }
            if (key == VirtualKey.Back && !combo.IsEditable)
            {
                args.Handled = true;
                combo.IsDropDownOpen = false;
                PlayThemeSound("back");
                return;
            }
        }

        if (isAlt || key is not (VirtualKey.Tab or VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down) ||
            (key is VirtualKey.Left or VirtualKey.Right && FindVisualAncestor<Slider>(source) is not null))
            return;

        int? previousIndex = selector?.SelectedIndex;
        bool dropdownWasOpen = combo?.IsDropDownOpen == true;
        QueueThemeKeySound("select", () =>
        {
            var currentFocus = FocusManager.GetFocusedElement(xamlRoot) as DependencyObject;
            if (combo is not null && combo.IsDropDownOpen != dropdownWasOpen)
            {
                // Opening has its own sound; closing with Tab counts only if focus leaves the combo.
                return dropdownWasOpen && key == VirtualKey.Tab && currentFocus is not null &&
                    !Equals(combo, FindThemeSoundSelector(currentFocus));
            }
            bool moved = currentFocus is not null && !Equals(previousFocus, currentFocus);
            bool selectorMoved = selector?.SelectedIndex != previousIndex;
            ThemeKeySoundDiag(
                $"判定结果 key={key} moved={moved} selectorMoved={selectorMoved} " +
                $"prev={DescribeElement(previousFocus)} cur={DescribeElement(currentFocus)}");
            return moved || selectorMoved;
        });
    }

    /// <summary>
    /// 逐键音效诊断。默认不写：常开会把 launcher.log 刷满。
    /// 排查「按键该响没响」时设 <c>LAUNCHER_VI_KEY_SOUND_DIAG=1</c> 再启动。
    /// </summary>
    private static void ThemeKeySoundDiag(string message)
    {
        if (Environment.GetEnvironmentVariable("LAUNCHER_VI_KEY_SOUND_DIAG") == "1")
            LauncherLog.Write("sound", $"诊断 {message}");
    }

    private static string DescribeElement(DependencyObject? element)
    {
        if (element is null)
            return "null";
        if (element is not FrameworkElement framework)
            return element.GetType().Name;
        string id = AutomationProperties.GetAutomationId(framework);
        string name = AutomationProperties.GetName(framework);
        return $"{framework.GetType().Name}[id={(string.IsNullOrWhiteSpace(id) ? "-" : id)}, " +
               $"name={(string.IsNullOrWhiteSpace(name) ? "-" : name)}]";
    }

    private static Selector? FindThemeSoundSelector(DependencyObject? element) =>
        (FindVisualAncestor<SelectorItem>(element) is { } item
            ? ItemsControl.ItemsControlFromItemContainer(item) as Selector
            : null) ?? FindVisualAncestor<Selector>(element);

    private LauncherThemePack? FindThemeSoundPack(string profileId) => _installedThemePacks.FirstOrDefault(theme =>
        ReferenceEquals(theme, _activeThemePack) && theme.ButtonSounds.Any(sound => sound.ProfileId == profileId)) ??
        _installedThemePacks.FirstOrDefault(theme => theme.ButtonSounds.Any(sound => sound.ProfileId == profileId));

    private void QueueThemeKeySound(string actionId, Func<bool> didNavigate)
    {
        if (_appearance.SelectedKeySoundProfileId is not { } profileId || FindThemeSoundPack(profileId) is not { } soundTheme)
        {
            ThemeKeySoundDiag($"跳过 {actionId}：档位={_appearance.SelectedKeySoundProfileId ?? "无"}");
            return;
        }

        // Navigation may complete after PreviewKeyDown. Only the newest still-current input may speak.
        var request = new object();
        _pendingThemeKeySound = request;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || !ReferenceEquals(_pendingThemeKeySound, request))
                return;
            _pendingThemeKeySound = null;
            if (_appearance.SelectedKeySoundProfileId == profileId && didNavigate())
                _themeSoundPlayer.Play(FindThemeSoundPack(profileId) ?? soundTheme, profileId, actionId);
        }))
            _pendingThemeKeySound = null;
    }

    private void ThemeCombo_DropDownOpened(object? sender, object args)
    {
        bool suppressOpenSound = ReferenceEquals(sender, RepositoryPicker) && _suppressNextRepositoryPickerOpenSound;
        if (suppressOpenSound)
            _suppressNextRepositoryPickerOpenSound = false;
        else
            PlayThemeSound("selected");

        // Native drop-downs route keys through the popup tree, not always through Root.
        if (sender is ComboBox { XamlRoot: { } xamlRoot })
        {
            // 下拉候选是独立的可视树，主树遍历到不了；窗口风格是 Win10 档时这里补一次直角。
            SyncCornerRadiiForDropDown();
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
                if (popup.Child is { } child)
                    AttachThemeSoundKeyScope(child);
        }
    }

    private void ThemeSound_Click(object sender, RoutedEventArgs args)
    {
        PlayThemeSound("selected");
    }

    private void SuppressNextRepositoryPickerOpenSound() =>
        _suppressNextRepositoryPickerOpenSound = true;

    private void ThemeSlider_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (sender is not Slider { IsEnabled: true } slider)
            return;
        var point = args.GetCurrentPoint(slider);
        if (point.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
            point.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.LeftButtonReleased)
            PlayThemeSound("progress");
    }

    private void ThemeSound_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Control control)
            _themePointerTargets.Add(control);
    }

    private void ThemeSound_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is Control control)
            _themePointerTargets.Remove(control);
    }

    private void TrackThemeSoundPointer(Control control)
    {
        control.PointerEntered -= ThemeSound_PointerEntered;
        control.PointerEntered += ThemeSound_PointerEntered;
        control.PointerExited -= ThemeSound_PointerExited;
        control.PointerExited += ThemeSound_PointerExited;
    }

    private void AttachThemeSoundHandlers()
    {
        foreach (var control in FindThemeSoundTargets(Root))
        {
            switch (control)
            {
                case ButtonBase button:
                    string automationId = AutomationProperties.GetAutomationId(button);
                    button.Click -= ThemeSound_Click;
                    if (!ReferenceEquals(button, LaunchButton) &&
                        !ReferenceEquals(button, ForceStopButton) &&
                        automationId != "SettingsBackButton" && automationId != "ParamsCloseButton" &&
                        button.Name != "BackButton")
                    {
                        button.Click += ThemeSound_Click;
                    }
                    break;
                case ComboBox combo:
                    combo.DropDownOpened -= ThemeCombo_DropDownOpened;
                    combo.DropDownOpened += ThemeCombo_DropDownOpened;
                    break;
                case Slider slider:
                    // The thumb/track can mark release handled before the slider sees it.
                    var release = _themeSliderReleaseHandler ??= ThemeSlider_PointerReleased;
                    slider.RemoveHandler(UIElement.PointerReleasedEvent, release);
                    slider.AddHandler(UIElement.PointerReleasedEvent, release, handledEventsToo: true);
                    break;
                case ToggleSwitch toggle:
                    toggle.Toggled -= ThemeToggle_Toggled;
                    toggle.Toggled += ThemeToggle_Toggled;
                    TrackThemeSoundPointer(toggle);
                    break;
            }
        }
    }

    private static IEnumerable<Control> FindThemeSoundTargets(DependencyObject root)
    {
        var visited = new HashSet<DependencyObject>();
        return Visit(root);

        IEnumerable<Control> Visit(DependencyObject element)
        {
            if (!visited.Add(element))
                yield break;
            if (element is Control control)
                yield return control;

            var content = element is UserControl pane ? pane.Content : (element as ContentControl)?.Content;
            if (content is UIElement child)
                foreach (var target in Visit(child))
                    yield return target;
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
                foreach (var target in Visit(VisualTreeHelper.GetChild(element, index)))
                    yield return target;
        }
    }

    private void ThemeToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (sender is ToggleSwitch { IsEnabled: true } toggle &&
            (toggle.FocusState != FocusState.Unfocused || _themePointerTargets.Contains(toggle)))
            PlayThemeSound("toggle");
    }

    private void PlayThemeSound(string actionId)
    {
        _pendingThemeKeySound = null;
        if (_closed || _appearance.SelectedKeySoundProfileId is not { } profileId)
            return;

        bool played = _themeSoundPlayer.Play(FindThemeSoundPack(profileId), profileId, actionId);
        // 「这个手势怎么没声音」先看这一行：请求到底发出来没有、包与音档找没找到。
        // 音效档位为「无」时上面已经返回，所以这里没有档位特判。
        // 进度音是滑块方向的 50ms 自动重复，打进来会把日志刷满，只跳过它自己。
        if (actionId != "progress")
            Engine.LauncherLog.Write("sound", $"音效请求 action={actionId} profile={profileId} played={played}");
    }

    private static T? FindVisualAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        for (var current = start; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is T match)
                return match;
        return null;
    }

    /// <summary>
    /// 模态弹窗的 Esc / 关闭按钮也是「返回」手势，和面板用同一个声音。
    /// <para>
    /// Esc 由 ContentDialog 自己的 KeyDown 消化（结果 = None），所以必须
    /// <c>handledEventsToo</c> 才收得到；播放仍然走 <see cref="PlayThemeSound"/>，
    /// 不另开一条播放路径。
    /// </para>
    /// </summary>
    private void AttachDialogBackSound(ContentDialog dialog)
    {
        bool sent = false;
        void Play()
        {
            // 弹窗收起动画期间再来的第二个 Esc 不该再叠一声。
            if (sent)
                return;
            sent = true;
            PlayThemeSound("back");
        }

        dialog.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, args) =>
        {
            // WasKeyDown 过滤按住不放的自动重复，一次按键只响一次。
            if (args.Key == VirtualKey.Escape && !args.KeyStatus.WasKeyDown)
                Play();
        }), handledEventsToo: true);
        dialog.CloseButtonClick += (_, _) => Play();
    }

    private async Task ReturnFromLaunchLoadingAsync()
    {
        if (_inlineLaunchLoading)
        {
            _inlineLaunchLoading = false;
            SetLaunchButtonState(starting: false);
            if (!PreferencesPane.IsOpen)
                LaunchButton.Focus(FocusState.Programmatic);
            ResumeDeferredLauncherThemeRenderer();
            return;
        }
        if (!_launchLoadingScreenOpen)
            return;
        if (_returningFromLaunchLoading)
        {
            // 已有一次收起在跑：把那个任务交给调用方 await，而不是直接返回让调用方
            // 以为"已经收好了"就去改按钮状态、和正在跑的隐藏动画抢控件。
            if (_returningFromLaunchLoadingTask is { } running)
                await running.ConfigureAwait(true);
            return;
        }

        _returningFromLaunchLoading = true;
        TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _returningFromLaunchLoadingTask = completion.Task;
        _themePreviewCancellation?.Cancel();
        _themePreviewCancellation?.Dispose();
        _themePreviewCancellation = null;
        try
        {
            await ThemePlayback.HideAsync();
        }
        finally
        {
            // 隐藏动画失败也必须把状态清掉：留在 true 会让按钮永久禁用、后续启动直接返回。
            _launchLoadingScreenOpen = false;
            _returningFromLaunchLoading = false;
            _returningFromLaunchLoadingTask = null;
            completion.TrySetResult(true);
        }
        ApplySettingsRail();
        if (_closed)
            return;
        SetLaunchButtonState(starting: false);
        if (!PreferencesPane.IsOpen)
        {
            SetMainInteractive(true);
            LaunchButton.Focus(FocusState.Programmatic);
        }
        ResumeDeferredLauncherThemeRenderer();
    }

    /// <summary>
    /// 加载页/设置页只是「临时占着屏幕」：收起之后要把记着的重建补上，
    /// 否则换包那一刻被挡下来的 launcher 渲染器就永远没机会再建。
    /// </summary>
    private void ResumeDeferredLauncherThemeRenderer()
    {
        if (_launcherRendererDeferred)
            RequestLauncherThemeRendererSync("加载页收起");
    }

    /// <summary>
    /// 包的身份：id 之外还带上安装目录 —— 同 id 但换了来源/重装过的包也算变了。
    /// 只是把同一个包重新选中一次时签名不变，正在播的 launcher 场景就不该被掐掉重播。
    /// </summary>
    private static string? LauncherRendererSignature(LauncherThemePack? pack) =>
        pack is null ? null : $"{pack.Id}@{pack.RootPath}";

    /// <summary>
    /// 「生效的主题包」可能变（装完新包并设为当前、切到另一个已装包、卸载掉当前包），
    /// 而 launcher 模式的渲染器只在启动时按当时的包建过一次 —— 不补这一步，主界面会一直是素底。
    /// </summary>
    private void RequestLauncherThemeRendererSync(string reason)
    {
        if (_closed)
            return;
        if (_launcherRendererSyncRunning)
        {
            // 重建期间又变了：记一笔，等这一轮结束再用最新的「生效的包」重算。
            _launcherRendererSyncPending = true;
            return;
        }
        _ = SyncLauncherThemeRendererAsync(reason);
    }

    private async Task SyncLauncherThemeRendererAsync(string reason)
    {
        _launcherRendererSyncRunning = true;
        try
        {
            do
            {
                _launcherRendererSyncPending = false;
                await ApplyLauncherThemeRendererAsync(reason);
            }
            while (_launcherRendererSyncPending && !_closed);
        }
        finally
        {
            _launcherRendererSyncRunning = false;
        }
    }

    private async Task ApplyLauncherThemeRendererAsync(string reason)
    {
        string? desired = LauncherRendererSignature(_activeThemePack);
        if (string.Equals(desired, _launcherRendererPackSignature, StringComparison.Ordinal))
            return;

        string previous = _launcherRendererPackSignature ?? "(无)";
        string next = _activeThemePack?.Id ?? "(无)";

        if (_closed)
            return;

        // launcher 场景要盖满整屏，这几种状态下启动路径本身就会拒播（PlayStartupThemeIntroAsync 里那句判断）。
        // 与其在这里另造一条被压在面板下面的半隐播放，不如先记着，等它们收起再补建 —— 那时用户正好在看主界面。
        if (desired is not null &&
            (PreferencesPane.IsOpen || _launchLoadingScreenOpen || _inlineLaunchLoading))
        {
            _launcherRendererDeferred = true;
            Engine.LauncherLog.Write("theme", $"主题包切换：{previous} → {next}，界面还在占用，等它收起后再建 launcher 渲染器");
            return;
        }

        _launcherRendererDeferred = false;

        if (ThemePlayback.HasLauncherRun)
        {
            // 换包必须先收掉旧的：PlayLauncherIntroAsync 遇到在跑的开场只会等它结束，不会重来；
            // 而且旧渲染器留在 SceneHost 里就是两份画面叠着。
            Engine.LauncherLog.Write("theme", $"主题包切换：{previous} → {next}，先停掉旧的 launcher 渲染器");
            await ThemePlayback.HideAsync();
        }

        _launcherRendererPackSignature = desired;
        if (desired is null)
        {
            Engine.LauncherLog.Write("theme", "主题包切换：已没有生效的主题包，launcher 渲染器不再重建");
            return;
        }

        Engine.LauncherLog.Write("theme", $"主题包切换：{previous} → {next}，换掉 launcher 渲染器但不重播开场");
        // 这里以前是复用启动那条路径（PlayStartupThemeIntroAsync）重建，结果每换一次主题包
        // 就把整段开场动画又放一遍 —— 用户看到的就是「退出设置时突然开始播启动动画」。
        // 换包只需要换背景：静态底（主题色/底图）由 ApplyAppearance 立刻换好，
        // 动画那一层等下次启动自然播。所以这里只保留「收掉旧渲染器」这一步。
        _launcherRendererDeferred = false;
    }

    private async Task PlayLauncherRendererAsync()
    {
        try
        {
            await PlayStartupThemeIntroAsync();
        }
        catch (Exception error)
        {
            // 开场播不出来只影响观感，不该把窗口带崩：落到日志里就够。
            Engine.LauncherLog.Write("theme", $"launcher 渲染器重建失败：{error.GetType().Name}: {error.Message}");
        }
    }

    private async Task PlayStartupThemeIntroAsync()
    {
        if (_closed || _hasProtocolActivation || PreferencesPane.IsOpen || !_appearance.UseLauncherIntro ||
            _activeThemePack is not { } theme ||
            (theme.LauncherIntroFrames.Count == 0 && theme.LauncherIntroVideo is null && !theme.SupportsLayeredScenePlayback))
        {
            Engine.LauncherLog.Write("theme",
                $"跳过开场动画：closed={_closed} protocol={_hasProtocolActivation} paneOpen={PreferencesPane.IsOpen} " +
                $"useIntro={_appearance.UseLauncherIntro} pack={_activeThemePack?.Id ?? "(无)"} " +
                $"frames={_activeThemePack?.LauncherIntroFrames.Count} video={(_activeThemePack?.LauncherIntroVideo is not null)} " +
                $"layered={_activeThemePack?.SupportsLayeredScenePlayback}");
            return;
        }

        SetMainInteractive(false);
        try
        {
            await ThemePlayback.PlayLauncherIntroAsync(theme, _text.Get, _reduceMotion);
        }
        finally
        {
            if (!_closed && !_hasProtocolActivation && !PreferencesPane.IsOpen && !_launchLoadingScreenOpen)
            {
                SetMainInteractive(true);
                LaunchButton.Focus(FocusState.Programmatic);
            }
        }
    }
}
