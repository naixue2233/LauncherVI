using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private const string CustomRepositoryId = LauncherLocalRepository.Id;
    private bool _customRepositoryDialogOpen;

    private static bool IsCustomExecutable(string path) => LauncherLocalRepository.IsExecutable(path);

    private static string NormalizeOfficialRepository(string input)
    {
        input = input.Trim();
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
        {
            input = uri.AbsolutePath.Trim('/');
            if (input.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                input = input[..^4];
        }
        return GithubApi.IsValidRepo(input) ? input : string.Empty;
    }

    private async Task ConfigureCustomRepositoryAsync()
    {
        if (_closed || _customRepositoryDialogOpen || _launchInFlight || Root.XamlRoot is not { } root)
            return;

        var ui = LauncherRuntime.Settings.Ui;
        string path = ui.CustomRepositoryExecutable;
        string gameDir = LauncherRuntime.Settings.GameDir;
        var environment = ui.CustomRepositoryEnvironment is { } storedEnvironment
            ? new Dictionary<string, string>(storedEnvironment, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? verifiedRepo = null;
        bool busy = false;
        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.Rounded);
        var modes = new RadioButtons
        {
            ItemsSource = new[] { _text.Get("customRepositoryAddressMode"), _text.Get("customRepositoryLocalMode") },
            SelectedIndex = ui.SelectedRepo == CustomRepositoryId ? 1 : 0,
        };
        AutomationProperties.SetAutomationId(modes, "CustomRepositoryMode");
        var address = new TextBox
        {
            Header = _text.Get("customRepositoryAddressMode"),
            PlaceholderText = "https://github.com/owner/repo",
            Text = ui.SelectedRepo == CustomRepositoryId ? string.Empty : ui.SelectedRepo,
            MaxLength = 512,
        };
        AutomationProperties.SetAutomationId(address, "CustomRepositoryAddress");
        var gamePath = new TextBox
        {
            Header = _text.Get("customRepositoryGamePath"),
            Text = gameDir.Length > 0 ? gameDir : _text.Get("customRepositoryGamePathUnset"),
            IsReadOnly = true,
        };
        AutomationProperties.SetAutomationId(gamePath, "CustomRepositoryGamePath");
        var gameHint = LauncherDialog.Text(_text.Get("customRepositoryGamePathHint"), theme);
        var file = new TextBox { Header = _text.Get("customRepositoryExecutable"), Text = path, IsReadOnly = true };
        AutomationProperties.SetAutomationId(file, "CustomRepositoryExecutable");
        var browse = new Button { Content = _text.Get("customRepositoryChoose") };
        AutomationProperties.SetAutomationId(browse, "CustomRepositoryBrowse");
        var chooseDirectory = new Button { Content = _text.Get("customRepositoryChooseDirectory") };
        AutomationProperties.SetAutomationId(chooseDirectory, "CustomRepositoryChooseDirectory");
        var candidates = new ComboBox
        {
            Header = _text.Get("customRepositoryExecutable"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(candidates, "CustomRepositoryDirectoryExecutables");
        var pickers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { browse, chooseDirectory } };
        var argumentEditor = RepositoryOptionDialog.CreateLocalArgumentsEditor(_text, theme,
            ui.CustomRepositoryArguments, out var arguments,
            ui.CustomRepositoryPassLaunchParams, out var passLaunchParams);
        var environmentBox = new TextBox
        {
            Header = _text.Get("customRepositoryEnvironment"),
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 48,
            MaxHeight = 110,
        };
        AutomationProperties.SetAutomationId(environmentBox, "CustomRepositoryEnvironment");
        var status = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Warning };
        AutomationProperties.SetAutomationId(status, "CustomRepositoryStatus");
        var detect = new Button
        {
            Content = _text.Get("customRepositoryDetectArguments"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetAutomationId(detect, "CustomRepositoryDetectArguments");
        detect.Click += (_, _) =>
        {
            if (busy)
                return;
            if (!LauncherLocalRepository.TryDetectArguments(path, out var detected, out var source))
            {
                ShowStatus("customRepositoryDetectMissing");
                return;
            }
            arguments.Text = string.Join("\r\n", detected);
            status.Message = string.Format(_text.Get("customRepositoryDetectDoneFormat"), Path.GetFileName(source));
            status.Severity = InfoBarSeverity.Success;
            status.IsOpen = true;
        };
        var detectScript = new Button
        {
            Content = _text.Get("customRepositoryDetectScript"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetAutomationId(detectScript, "CustomRepositoryDetectScript");
        ToolTipService.SetToolTip(detectScript, _text.Get("customRepositoryDetectScriptHint"));
        var detectRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { detect, detectScript },
        };
        argumentEditor.Children.Insert(1, detectRow);
        var localControls = new StackPanel
        {
            Spacing = 8,
            Children = { gamePath, gameHint, file, pickers, candidates, argumentEditor, environmentBox },
        };
        var info = LauncherDialog.Text(string.Empty, theme);
        var content = new StackPanel { Spacing = 12, Children = { modes, info, address, localControls, status } };
        var dialog = LauncherDialog.Create(root, theme, _text.Get("customRepository"), LauncherDialog.Scroll(content),
            primaryButtonText: _text.Get("customRepositoryUse"),
            secondaryButtonText: path.Length > 0 ? _text.Get("customRepositoryRemove") : null,
            closeButtonText: _text.Get("cancel"), defaultButton: ContentDialogButton.None);

        bool IsLocal() => modes.SelectedIndex == 1;
        void Refresh()
        {
            bool local = IsLocal();
            address.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
            localControls.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            gamePath.Text = gameDir.Length > 0 ? gameDir : _text.Get("customRepositoryGamePathUnset");
            info.Text = _text.Get(local ? "customRepositoryHelp" : "customRepositoryAddressHelp");
            bool hasExecutable = local && IsCustomExecutable(path);
            arguments.IsEnabled = !busy && hasExecutable;
            passLaunchParams.IsEnabled = !busy && hasExecutable;
            detect.IsEnabled = !busy && hasExecutable;
            environmentBox.Text = string.Join("\r\n", environment
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key}={pair.Value}"));
            environmentBox.Visibility = environment.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = !busy && (local ? hasExecutable : address.Text.Trim().Length > 0);
        }
        void ShowStatus(string key) => SetStatus(_text.Get(key), InfoBarSeverity.Warning);
        void SetStatus(string message, InfoBarSeverity severity)
        {
            status.Message = message;
            status.Severity = severity;
            status.IsOpen = true;
        }
        void SetBusy(bool value)
        {
            busy = value;
            modes.IsEnabled = address.IsEnabled = browse.IsEnabled = chooseDirectory.IsEnabled = !value;
            candidates.IsEnabled = !value;
            detect.IsEnabled = !value && IsCustomExecutable(path);
            detectScript.IsEnabled = !value;
            dialog.IsSecondaryButtonEnabled = !value;
            Refresh();
        }
        modes.SelectionChanged += (_, _) =>
        {
            status.IsOpen = false;
            Refresh();
        };
        address.TextChanged += (_, _) =>
        {
            status.IsOpen = false;
            Refresh();
        };
        string[] executables = [];
        candidates.SelectionChanged += (_, _) =>
        {
            if (candidates.SelectedIndex < 0 || candidates.SelectedIndex >= executables.Length)
                return;
            path = file.Text = executables[candidates.SelectedIndex];
            status.IsOpen = false;
            Refresh();
        };

        detectScript.Click += async (_, _) =>
        {
            if (busy)
                return;
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".cmd");
            picker.FileTypeFilter.Add(".bat");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var script = await picker.PickSingleFileAsync();
            if (script is null)
                return;
            if (!LauncherLocalRepository.TryReadBatchScript(script.Path, LauncherRuntime.GameExePath(),
                    out var scriptExecutable, out var scriptArguments, out var scriptEnvironment, out var scriptError))
            {
                SetStatus(string.Format(_text.Get("customRepositoryDetectScriptFailed"), scriptError), InfoBarSeverity.Warning);
                return;
            }
            path = file.Text = scriptExecutable;
            arguments.Text = string.Join("\r\n", scriptArguments);
            environment = scriptEnvironment;
            SetStatus(string.Format(_text.Get("customRepositoryDetectScriptDoneFormat"),
                Path.GetFileName(script.Path), environment.Count), InfoBarSeverity.Success);
            Refresh();
        };

        async Task PickLocalAsync(bool directory)
        {
            if (busy)
                return;
            status.IsOpen = false;
            SetBusy(true);
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (directory)
                {
                    var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder, FileTypeFilter = { "*" } };
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                    if (await picker.PickSingleFolderAsync() is not { } folder)
                        return;
                    executables = await Task.Run(() => Directory.EnumerateFiles(folder.Path, "*.exe")
                        .Where(item => IsCustomExecutable(item) && !LauncherExe.IsXboxTitle(item))
                        .OrderBy(item => item, StringComparer.OrdinalIgnoreCase).ToArray());
                    candidates.ItemsSource = executables.Select(item => Path.GetFileName(item)).ToArray();
                    candidates.SelectedIndex = -1;
                    path = file.Text = string.Empty;
                    candidates.Visibility = executables.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                    if (executables.Length == 0)
                        ShowStatus("customRepositoryDirectoryEmpty");
                }
                else
                {
                    var picker = new FileOpenPicker { FileTypeFilter = { ".exe" } };
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                    if (await picker.PickSingleFileAsync() is not { } selected)
                        return;
                    if (LauncherExe.IsXboxTitle(selected.Path))
                    {
                        ShowStatus("launchXboxTitleAsPort");
                        return;
                    }
                    if (!IsCustomExecutable(selected.Path))
                    {
                        ShowStatus("customRepositoryMissing");
                        return;
                    }
                    candidates.Visibility = Visibility.Collapsed;
                    path = file.Text = selected.Path;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                                 or System.Runtime.InteropServices.COMException)
            {
                ShowStatus("customRepositoryMissing");
            }
            finally
            {
                SetBusy(false);
            }
        }
        browse.Click += async (_, _) => await PickLocalAsync(directory: false);
        chooseDirectory.Click += async (_, _) => await PickLocalAsync(directory: true);
        dialog.Closing += (_, args) => args.Cancel = busy;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (IsLocal())
            {
                if (!IsCustomExecutable(path))
                {
                    ShowStatus("customRepositoryMissing");
                    args.Cancel = true;
                }
                return;
            }
            string repo = NormalizeOfficialRepository(address.Text);
            if (repo.Length == 0)
            {
                args.Cancel = true;
                ShowStatus("customRepositoryAddressHelp");
                return;
            }
            var deferral = args.GetDeferral();
            SetBusy(true);
            try
            {
                var catalog = LauncherRuntime.RepositoryCatalog;
                if (catalog?.Find(repo) is null)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
                    catalog = await downloader.FetchCatalogAsync(timeout.Token);
                    LauncherRuntime.RepositoryCatalog = catalog;
                }
                verifiedRepo = catalog.Find(repo)?.Repo;
                args.Cancel = verifiedRepo is null;
                if (args.Cancel)
                    ShowStatus("customRepositoryNotFound");
                else
                    _repositoryCatalog = catalog;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                                 or OperationCanceledException or UnauthorizedAccessException)
            {
                args.Cancel = true;
                ShowStatus("customRepositoryCatalogUnavailable");
            }
            finally
            {
                SetBusy(false);
                deferral.Complete();
            }
        };
        Refresh();

        _customRepositoryDialogOpen = true;
        SetMainInteractive(false);
        try
        {
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary && IsLocal() && IsCustomExecutable(path))
            {
                ui.CustomRepositoryExecutable = path;
                ui.CustomRepositoryArguments = LauncherLocalRepository.ParseArguments(arguments.Text);
                ui.CustomRepositoryPassLaunchParams = passLaunchParams.IsChecked == true;
                ui.CustomRepositoryEnvironment = new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase);
                RepositoryPickerPanel.AdoptSelection(CustomRepositoryId, string.Empty);
            }
            else if (result == ContentDialogResult.Primary && verifiedRepo is not null)
            {
                string version = string.Equals(ui.SelectedRepo, verifiedRepo, StringComparison.OrdinalIgnoreCase)
                    ? ui.SelectedVersion : string.Empty;
                RepositoryPickerPanel.AdoptSelection(verifiedRepo, version);
            }
            else if (result == ContentDialogResult.Secondary)
            {
                ui.CustomRepositoryExecutable = string.Empty;
                ui.CustomRepositoryArguments = [];
                ui.CustomRepositoryPassLaunchParams = false;
                ui.CustomRepositoryEnvironment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (ui.SelectedRepo == CustomRepositoryId)
                    RepositoryPickerPanel.ClearSelection();
            }
            else
                return;

            RefreshSelectionAfterCatalog();
            LauncherRuntime.Save();
        }
        finally
        {
            _customRepositoryDialogOpen = false;
            if (!_closed)
            {
                SetMainInteractive(true);
                RepositoryPicker.FocusTargetButton.Focus(FocusState.Programmatic);
            }
        }
    }

    private async Task LaunchCustomRepositoryAsync()
    {
        var ui = LauncherRuntime.Settings.Ui;
        string path = ui.CustomRepositoryExecutable;
        if (!IsCustomExecutable(path))
        {
            await ConfigureCustomRepositoryAsync();
            return;
        }
        if (LauncherExe.IsXboxTitle(path))
        {
            await ShowErrorDialogAsync(_text.Get("launchFailedTitle"), _text.Get("launchXboxTitleAsPort"));
            return;
        }

        _launchInFlight = true;
        _launchFlowStartedAt = DateTime.UtcNow;
        try
        {
            var settings = LauncherRuntime.Settings;
            bool isLarp = LauncherLarpLaunch.IsPackage(path);
            if (isLarp)
                await ResolveNestedGameDirectoryAsync();
            string gameExe = LauncherRuntime.GameExePath();
            var passThrough = ui.CustomRepositoryPassLaunchParams && settings.Params.OverrideGameSettings
                ? LauncherLaunch.BuildLocalPassThrough(settings.Params)
                : null;
            var (effectiveArgs, effectiveEnv) = LauncherLocalRepository.BuildEffectiveLaunch(
                path, ui.CustomRepositoryArguments, settings.GameDir, gameExe,
                ui.CustomRepositoryEnvironment, passThrough);
            var localPlan = new LaunchPlan
            {
                Exe = path,
                Workdir = Path.GetDirectoryName(path)!,
                Args = [.. effectiveArgs],
                Env = effectiveEnv,
            };
            var gpu = isLarp ? LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect()) : null;
            localPlan = LauncherLarpLaunch.Prepare(localPlan, gpu, gameExe, LauncherPaths.DataDir);
            if (isLarp && localPlan.Args.Count == 0)
            {
                await ShowErrorDialogAsync(_text.Get("launchFailedTitle"), _text.Get("launchGameDirInvalidHint"));
                return;
            }
            if (passThrough is not null)
                LauncherLaunch.SyncRuntimeMenuSettings(localPlan, settings.Params, LauncherPaths.DataDir);
            var output = isLarp ? new LauncherLarpLaunch.Output() : null;
            Process? process;
            if (output is null)
            {
                process = Process.Start(LauncherLocalRepository.StartInfo(path, ui.CustomRepositoryArguments,
                    settings.GameDir, gameExe, ui.CustomRepositoryEnvironment, passThrough));
            }
            else
            {
                await PrepareLarpShaderHeapAsync(localPlan, gpu, _lifetime.Token);
                process = LauncherExe.StartTracked(localPlan.Exe, localPlan.Args, localPlan.Workdir, localPlan.Env,
                    line =>
                    {
                        output.Observe(line);
                        LauncherLog.Write("larp", line);
                    }, settings.Ui.LogMode);
            }
            if (process is null)
                throw new InvalidOperationException(_text.Get("launchFailedTitle"));
            _gameProcess = _watchedGameProcess = process;
            _forceStoppedByUser = false;
            UpdateForceStopButton();
            SetLaunchHint(_text.Get("customRepositoryRunning"));
            _ = WatchGameExitAsync(process, localPlan, CustomRepositoryId, output, gpu);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await ShowErrorDialogAsync(_text.Get("launchFailedTitle"), error.Message);
        }
        finally
        {
            _launchInFlight = false;
            _launchFlowStartedAt = null;
            UpdateForceStopButton();
        }
    }
}
