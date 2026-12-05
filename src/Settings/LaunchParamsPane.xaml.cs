using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

/// <summary>
/// Launch parameters: the picture-quality switches the launcher appends to the
/// game argv, plus free-form <c>--set</c> pairs and extra arguments.
/// </summary>
public sealed partial class LaunchParamsPane : UserControl
{
    private Storyboard? _entranceStoryboard;

    // 选项集统一来自 LauncherOptionSets：与 Normalize 白名单、adapters.json 契约同源，
    // 不再由各 Pane 各写一份。
    private static readonly (string Key, string Value)[] Resolutions = LauncherOptionSets.Resolutions;
    private static readonly (string Key, string Value)[] DlssModes = LauncherOptionSets.DlssModes;
    private static readonly (string Key, string Value)[] FramegenModes = LauncherOptionSets.FgTypes;

    private Func<string, string> _loc = key => key;
    private bool _loading = true;
    private LauncherText? _text;
    private RepositoryCatalog? _optionCatalog;

    public LaunchParamsPane()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        _loc = text.Get;
        RepositoryOptionsTitle.Text = _loc("repositoryOptionsTitle");
        RepositoryOptionsHint.Text = _loc("repositoryOptionsHint");
        RepositoryOptionsButton.Content = _loc("repositoryOptionsEdit");
        UpdateRepositoryOptionsState();
        PictureTitle.Text = _loc("launchParamsPictureTitle");
        PictureHint.Text = _loc("launchParamsPictureHint");
        ResLabel.Text = _loc("launchParamsResolution");
        DlssLabel.Text = _loc("launchParamsDlss");
        FramegenLabel.Text = _loc("launchParamsFramegen");
        FpsLabel.Text = _loc("launchParamsFpsLimit");
        SeriesSTitle.Text = _loc("launchParamsSeriesSTitle");
        SeriesSHint.Text = _loc("launchParamsSeriesSHint");
        ExtraSetsTitle.Text = _loc("launchParamsSetsTitle");
        ExtraSetsHint.Text = _loc("launchParamsSetsHint");
        ExtraArgsTitle.Text = _loc("launchParamsArgsTitle");
        ExtraArgsHint.Text = _loc("launchParamsArgsHint");
        PreviewTitle.Text = _loc("launchParamsPreviewTitle");
        AddSetButton.Content = _loc("launchParamsAddSet");
        ApplySeriesSRetryLocalization();
        FillSelectors();
        Refresh();
    }

    private void FillSelectors()
    {
        _loading = true;
        ResSelector.Items.Clear();
        foreach (var (key, value) in Resolutions)
            ResSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        DlssSelector.Items.Clear();
        foreach (var (key, value) in DlssModes)
            DlssSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        FramegenSelector.Items.Clear();
        foreach (var (key, value) in FramegenModes)
            FramegenSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        _loading = false;
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        ((SolidColorBrush)Resources["PaneCardBrush"]).Color = ((SolidColorBrush)surface).Color;
        ((SolidColorBrush)Resources["PaneLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["PaneTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["PaneMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["PaneAccentBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["PaneAccentSoftBrush"]).Color = ((SolidColorBrush)accentSoft).Color;
    }

    internal Control[] FocusStops()
    {
        Control[] stops = [RepositoryOptionsButton, ResSelector, DlssSelector, FramegenSelector, FpsBox,
            SeriesSToggle, SeriesSRetryToggle,
            NewSetName, NewSetValue, AddSetButton, ExtraArgsBox];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        UpdateRepositoryOptionsState();
        var settings = LauncherRuntime.Settings;
        var parameters = settings.Params;
        _loading = true;
        SelectByValue(ResSelector, parameters.Res);
        SelectByValue(DlssSelector, parameters.Dlss);
        SelectByValue(FramegenSelector, parameters.FgType);
        FpsBox.Value = parameters.Fps;
        SeriesSToggle.IsOn = parameters.SeriesS;
        ExtraArgsBox.Text = string.Join(Environment.NewLine, parameters.ExtraArgs);
        _loading = false;
        RebuildSets();
        SyncSeriesSRetry();
        UpdatePreview();
    }

    private static void SelectByValue(ComboBox selector, string value)
    {
        for (int index = 0; index < selector.Items.Count; index += 1)
        {
            if (selector.Items[index] is ComboBoxItem item && item.Tag is string tag
                && string.Equals(tag, value, StringComparison.OrdinalIgnoreCase))
            {
                selector.SelectedIndex = index;
                return;
            }
        }
        selector.SelectedIndex = 0;
    }

    private void RebuildSets()
    {
        SetsList.Children.Clear();
        var sets = LauncherRuntime.Settings.Params.ExtraSets;
        if (sets.Count == 0)
        {
            SetsList.Children.Add(new TextBlock
            {
                Text = _loc("launchParamsSetsEmpty"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Resources["PaneMutedBrush"],
            });
            return;
        }

        foreach (var entry in sets.ToList())
        {
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var toggle = new CheckBox { IsChecked = entry.Enabled, MinWidth = 0 };
            var name = new TextBox { Text = entry.Name, IsReadOnly = true };
            var value = new TextBox { Text = entry.Value };
            var remove = new Button { Content = "\uE711", FontFamily = new FontFamily("Segoe MDL2 Assets"), MinHeight = 30, Padding = new Thickness(8, 2, 8, 2) };
            toggle.Click += (_, _) =>
            {
                entry.Enabled = toggle.IsChecked == true;
                LauncherRuntime.Save();
                UpdatePreview();
            };
            value.TextChanged += (_, _) =>
            {
                if (_loading)
                    return;
                entry.Value = value.Text;
                LauncherRuntime.Save();
                UpdatePreview();
            };
            value.LostFocus += (_, _) =>
            {
                entry.Value = value.Text;
                LauncherRuntime.Save();
                UpdatePreview();
            };
            remove.Click += (_, _) =>
            {
                LauncherRuntime.Settings.Params.ExtraSets.Remove(entry);
                LauncherRuntime.Save();
                RebuildSets();
                UpdatePreview();
            };
            AutomationProperties.SetName(toggle, entry.Name);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(value, 2);
            Grid.SetColumn(remove, 3);
            row.Children.Add(toggle);
            row.Children.Add(name);
            row.Children.Add(value);
            row.Children.Add(remove);
            SetsList.Children.Add(row);
        }
    }

    private void Res_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        // 每个选项的 Tag 都是契约内的合法值，空值不再出现在列表里，所以无条件写入。
        if (ResSelector.SelectedItem is ComboBoxItem { Tag: string tag } && tag.Length > 0)
            LauncherRuntime.Settings.Params.Res = tag;
        SaveParams();
    }

    private void Dlss_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (DlssSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            LauncherRuntime.Settings.Params.Dlss = tag;
        SaveParams();
    }

    private void Framegen_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (FramegenSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            LauncherRuntime.Settings.Params.FgType = tag;
        SaveParams();
    }

    private void Fps_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading || double.IsNaN(args.NewValue))
            return;
        LauncherRuntime.Settings.Params.Fps = (int)Math.Clamp(args.NewValue, 0, 100000);
        SaveParams();
    }

    private void SeriesS_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Params.SeriesS = SeriesSToggle.IsOn;
        SaveParams();
    }

    private void ExtraArgs_Changed(object sender, TextChangedEventArgs args)
    {
        if (_loading)
            return;
        CommitExtraArgs();
    }

    private void ExtraArgs_LostFocus(object sender, RoutedEventArgs args) =>
        CommitExtraArgs();

    private void CommitExtraArgs()
    {
        var lines = (ExtraArgsBox.Text ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        LauncherRuntime.Settings.Params.ExtraArgs = lines;
        SaveParams();
    }

    private void SaveParams()
    {
        LauncherRuntime.Settings.SyncParamsToLaunchProfile();
        LauncherRuntime.Save();
        UpdatePreview();
    }

    private void AddSet_Click(object sender, RoutedEventArgs args)
    {
        string name = (NewSetName.Text ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            PreviewStatus.Text = _loc("launchParamsSetNameRequired");
            return;
        }
        string value = (NewSetValue.Text ?? string.Empty).Trim();
        LauncherRuntime.Settings.Params.ExtraSets.Add(new LaunchSetEntry
        {
            Name = name,
            Value = value.Length > 0 ? value : "1",
            Enabled = true,
        });
        LauncherRuntime.Save();
        NewSetName.Text = string.Empty;
        NewSetValue.Text = string.Empty;
        PreviewStatus.Text = string.Empty;
        RebuildSets();
        UpdatePreview();
    }

    private bool _fetchingPreviewCatalog;

    private async Task EnsurePreviewCatalogAsync()
    {
        _optionCatalog = LauncherRuntime.RepositoryCatalog ?? _optionCatalog;
        if (_fetchingPreviewCatalog || _optionCatalog is not null)
            return;
        _fetchingPreviewCatalog = true;
        try
        {
            _optionCatalog ??= await new RepositoryDownloader(LauncherHttpAccess.Client)
                .FetchCatalogAsync(CancellationToken.None).ConfigureAwait(true);
            LauncherRuntime.RepositoryCatalog = _optionCatalog;
            UpdatePreview();
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            // Offline preview stays quiet; fallback adapter preview still works if available.
        }
        finally
        {
            _fetchingPreviewCatalog = false;
        }
    }

    private void UpdatePreview()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (repo == LauncherLocalRepository.Id)
        {
            string path = settings.Ui.CustomRepositoryExecutable;
            string gameDir = LauncherRuntime.Settings.GameDir;
            string gameExe = LauncherRuntime.GameExePath();
            string gamePath = gameDir.Length > 0 ? gameDir : _loc("customRepositoryGamePathUnset");
            string[] launchArguments = LauncherLocalRepository.ExpandArguments(
                settings.Ui.CustomRepositoryArguments, Path.GetDirectoryName(path) ?? string.Empty, gameDir, gameExe);
            PreviewValue.Text = LauncherLocalRepository.IsExecutable(path)
                ? string.Join(Environment.NewLine,
                    new[] { $"{_loc("customRepositoryGamePath")}: {gamePath}", path }.Concat(launchArguments))
                : _loc("customRepositoryMissing");
            PreviewStatus.Text = string.Empty;
            return;
        }

        var adapter = LauncherRuntime.AdapterFor(repo);
        var installed = LauncherRuntime.InstalledFor(repo);
        _optionCatalog = LauncherRuntime.RepositoryCatalog ?? _optionCatalog;
        var record = _optionCatalog?.Find(repo);
        var contractVersion = installed is null ? null : record?.Versions.FirstOrDefault(item =>
            string.Equals(item.Name, installed.Version, StringComparison.OrdinalIgnoreCase));
        if (repo.Length > 0 && _optionCatalog is null)
            _ = EnsurePreviewCatalogAsync();

        if (repo.Length == 0 || (adapter is null && record is null))
        {
            PreviewValue.Text = _loc("launchParamsPreviewNoRepo");
            PreviewStatus.Text = string.Empty;
            return;
        }
        if (installed is null)
        {
            PreviewValue.Text = _loc("launchParamsPreviewNotInstalled");
            PreviewStatus.Text = string.Empty;
            return;
        }

        try
        {
            string cacheDir = LauncherPrecompile.PortCacheDir(settings, repo);
            LaunchPlan? plan = null;
            if (contractVersion is not null)
                plan = LauncherLaunch.BuildContractLaunchPlan(contractVersion, settings, installed, adapter, out _);
            plan ??= adapter is not null
                ? LauncherLaunch.BuildLaunch(adapter, settings, installed, LauncherRuntime.GameExePath(), cacheDir)
                : null;
            if (plan is null)
            {
                PreviewValue.Text = _loc("launchParamsPreviewNoRepo");
                PreviewStatus.Text = string.Empty;
                return;
            }
            PreviewValue.Text = string.Join(Environment.NewLine,
                new[] { $"\"{plan.Exe}\" {string.Join(' ', plan.Args.Select(Quote))}" }
                    .Concat(plan.Env.Select(pair => $"{pair.Key}={pair.Value}")));
            PreviewStatus.Text = plan.Notes.Count > 0 ? string.Join(" · ", plan.Notes) : string.Empty;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            PreviewValue.Text = error.Message;
            PreviewStatus.Text = string.Empty;
        }
    }

    private static string Quote(string value) =>
        value.Length > 0 && !value.Any(char.IsWhiteSpace) ? value : $"\"{value}\"";

    internal void AnimateEntrance(bool reduceMotion)
    {
        _entranceStoryboard?.Stop();
        _entranceStoryboard = null;
        if (reduceMotion)
        {
            PaneBody.Opacity = 1;
            PaneMotion.Y = 0;
            return;
        }

        PaneBody.Opacity = 0;
        PaneMotion.Y = 8;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(230),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, PaneBody);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(290),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(move, PaneMotion);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        _entranceStoryboard = storyboard;
        storyboard.Begin();
    }
    // ---------------------------------------------------------------- 本仓库配置

    /// <summary>没选仓库时整块禁用；选了就显示仓库与版本，编辑入口打开同一个配置弹窗。</summary>
    internal void UpdateRepositoryOptionsState()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        bool hasRepo = repo.Length > 0;
        bool local = repo == LauncherLocalRepository.Id;
        bool hasLocalExecutable = local && LauncherLocalRepository.IsExecutable(settings.Ui.CustomRepositoryExecutable);
        RepositoryOptionsButton.IsEnabled = local ? hasLocalExecutable : hasRepo;
        string version = settings.Ui.SelectedVersion;
        RepositoryOptionsStatus.Text = local
            ? (hasLocalExecutable ? _loc("customRepositoryLocalMode") : _loc("customRepositoryMissing"))
            : hasRepo ? (version.Length > 0 ? $"{repo} · {version}" : repo) : _loc("repositoryOptionsNoRepo");
    }

    private async void RepositoryOptions_Click(object sender, RoutedEventArgs args)
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (repo.Length == 0 || _text is null || XamlRoot is not { } root)
            return;

        var optionsTheme = LauncherDialogTheme.FromBrushes(
            (Microsoft.UI.Xaml.Media.Brush)Resources["PaneCardBrush"],
            (Microsoft.UI.Xaml.Media.Brush)Resources["PaneLineBrush"],
            (Microsoft.UI.Xaml.Media.Brush)Resources["PaneTextBrush"],
            (Microsoft.UI.Xaml.Media.Brush)Resources["PaneTextBrush"],
            (Microsoft.UI.Xaml.Media.Brush)Resources["PaneMutedBrush"],
            (Microsoft.UI.Xaml.Media.Brush)Resources["PaneAccentBrush"],
            LauncherDialogTheme.RoundedFromResources());
        if (repo == LauncherLocalRepository.Id)
        {
            var editor = RepositoryOptionDialog.CreateLocalArgumentsEditor(_text, optionsTheme,
                settings.Ui.CustomRepositoryArguments, out var arguments);
            var dialog = LauncherDialog.Create(root, optionsTheme, _loc("customRepositoryLocalMode"), editor,
                primaryButtonText: _loc("customRepositoryUse"), closeButtonText: _loc("cancel"));
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                settings.Ui.CustomRepositoryArguments = LauncherLocalRepository.ParseArguments(arguments.Text);
                LauncherRuntime.Save();
                Refresh();
            }
            return;
        }

        try
        {
            _optionCatalog = LauncherRuntime.RepositoryCatalog ?? _optionCatalog;
            _optionCatalog ??= await new RepositoryDownloader(LauncherHttpAccess.Client)
                .FetchCatalogAsync(CancellationToken.None).ConfigureAwait(true);
            LauncherRuntime.RepositoryCatalog = _optionCatalog;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            RepositoryOptionsStatus.Text = _loc("repositoryOptionsUnavailable");
            return;
        }

        var record = _optionCatalog.Find(repo);
        string versionName = settings.Ui.SelectedVersion;
        if (versionName.Length == 0)
            versionName = LauncherRuntime.InstalledFor(repo)?.Version ?? string.Empty;
        var version = versionName.Length > 0
            ? record?.Versions.FirstOrDefault(item => string.Equals(item.Name, versionName, StringComparison.OrdinalIgnoreCase))
            : record?.Versions.FirstOrDefault();
        if (version is null)
        {
            RepositoryOptionsStatus.Text = _loc("repositoryOptionsUnavailable");
            return;
        }

        if (await RepositoryOptionDialog.ShowAsync(root, repo, version, _text, optionsTheme).ConfigureAwait(true))
            Refresh();
    }
}
