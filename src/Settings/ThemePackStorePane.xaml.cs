using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 在线主题包（R2 目录）列表：下载 → 校验 → 交给 <see cref="LauncherThemePackStore"/> 安装。
/// </summary>
/// <remarks>
/// 这个控件只负责目录与下载，安装规则全部留在 store 里（归档体积、每文件必须被引用、
/// 不覆盖同 ID 目录……）。本地 `.vitheme` 导入入口仍由设置页上方的按钮负责。
/// 状态放在 <see cref="RowState"/> 里而不是控件里，重绘（主题换色、安装列表刷新）不会丢进度。
/// </remarks>
public sealed partial class ThemePackStorePane : UserControl
{
    private const string ThemePacksDirectoryName = "theme-packs";

    private static readonly Color FallbackText = Color.FromArgb(0xFF, 0xF3, 0xF5, 0xFB);
    private static readonly Color FallbackMuted = Color.FromArgb(0xFF, 0x96, 0xA1, 0xBE);
    private static readonly Color FallbackLine = Color.FromArgb(0xFF, 0x2A, 0x32, 0x4B);
    private static readonly Color FallbackAccent = Color.FromArgb(0xFF, 0xFF, 0x7A, 0xA3);
    private static readonly Color FallbackAccentSoft = Color.FromArgb(0xFF, 0x2F, 0x1D, 0x2C);

    private readonly Dictionary<string, RowState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PackRow> _rows = new(StringComparer.Ordinal);

    private LauncherThemePackStore? _store;
    private LauncherThemeCatalogClient? _client;
    private LauncherThemeInstallRecords? _records;
    private LauncherThemeCatalog? _catalog;
    private IReadOnlyList<LauncherThemePack> _installed = Array.Empty<LauncherThemePack>();
    private string? _activeId;
    private CancellationToken _lifetime;
    private CancellationTokenSource? _downloadCancellation;
    private string? _downloadThemeId;
    private LauncherText? _text;
    private Func<string, string> _loc = key => key;
    private bool _initialized;
    private bool _shown;
    private bool _catalogLoading;
    private string? _catalogError;

    private Brush _textBrush = new SolidColorBrush(FallbackText);
    private Brush _mutedBrush = new SolidColorBrush(FallbackMuted);
    private Brush _lineBrush = new SolidColorBrush(FallbackLine);
    private Brush _accentBrush = new SolidColorBrush(FallbackAccent);
    private Brush _accentSoftBrush = new SolidColorBrush(FallbackAccentSoft);

    public ThemePackStorePane()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>安装成功后触发（设置页转给主窗口，用来刷新已安装列表与当前主题）。</summary>
    internal event Action? PackInstalled;

    /// <summary>「设为当前」请求；设置页把它写进 ActiveThemePackId。</summary>
    internal event Action<string>? SetActiveRequested;

    private static string DownloadDirectory => Path.Combine(LauncherPaths.CacheDir, ThemePacksDirectoryName);

    internal static string RecordPath => Path.Combine(DownloadDirectory, "installed.json");

    /// <summary>注入 store 与生命周期令牌；目录地址留空时用 <see cref="LauncherThemeCatalog.ResolveUrl"/>。</summary>
    internal void Initialize(LauncherThemePackStore? store, CancellationToken lifetime, string? catalogUrl = null)
    {
        _store = store;
        _lifetime = lifetime;
        try
        {
            _client = new LauncherThemeCatalogClient(LauncherHttpAccess.Client, catalogUrl);
            _records = new LauncherThemeInstallRecords(RecordPath);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                          or NotSupportedException)
        {
            _client = null;
            _catalogError = error.Message;
        }

        _initialized = true;
        UpdateHeader();
        Render();
        if (_shown)
            _ = RefreshAsync();
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        _loc = text.Get;
        StoreRefreshButton.Content = _loc("themeStoreRefresh");
        StoreRetryButton.Content = _loc("themeStoreRetry");
        StoreHeading.Text = _loc("themeStoreHeading");
        StoreDescription.Text = _loc("themeStoreDescription");
        StoreLoadingText.Text = _loc("themeStoreLoading");
        StoreEmptyText.Text = _loc("themeStoreEmpty");
        AutomationProperties.SetName(StoreRefreshButton, StoreRefreshButton.Content?.ToString() ?? string.Empty);
        AutomationProperties.SetName(StoreRetryButton, StoreRetryButton.Content?.ToString() ?? string.Empty);
        UpdateHeader();
        Render();
    }

    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        _textBrush = text;
        _mutedBrush = muted;
        _lineBrush = line;
        _accentBrush = accent;
        _accentSoftBrush = accentSoft;
        SetBrush("StoreTextBrush", text);
        SetBrush("StoreMutedBrush", muted);
        SetBrush("StoreLineBrush", line);
        SetBrush("StoreAccentBrush", accent);
        SetBrush("StoreAccentSoftBrush", accentSoft);
        UpdateHeader();
        Render();
    }

    /// <summary>当前已安装主题与激活项（由设置页在每次外观/安装列表变化时推过来）。</summary>
    internal void SetInstalled(IReadOnlyList<LauncherThemePack> packs, string? activeId)
    {
        _installed = packs ?? Array.Empty<LauncherThemePack>();
        _activeId = activeId;
        if (_records is not null)
        {
            try
            {
                _records.Prune(_installed.Select(pack => pack.Id));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A stale record only costs an "update available" badge.
            }
        }

        Render();
    }

    private void SetBrush(string key, Brush brush)
    {
        if (Resources[key] is SolidColorBrush target && brush is SolidColorBrush source)
            target.Color = source.Color;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        _shown = true;
        if (_initialized && _catalog is null && _catalogError is null && !_catalogLoading)
            _ = RefreshAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args) => _shown = false;

    private void Refresh_Click(object sender, RoutedEventArgs args) => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        if (!_initialized || _catalogLoading || _client is null)
            return;

        _catalogLoading = true;
        _catalogError = null;
        UpdateHeader();
        Render();
        try
        {
            _catalog = await _client.FetchAsync(_lifetime);
            _catalogError = null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (LauncherThemeCatalogException error)
        {
            _catalog = null;
            _catalogError = error.Message;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException)
        {
            _catalog = null;
            _catalogError = error.Message;
        }
        finally
        {
            _catalogLoading = false;
            UpdateHeader();
            Render();
        }
    }

    private void UpdateHeader()
    {
        bool loading = _catalogLoading;
        StoreLoadingRing.IsActive = loading;
        StoreLoadingPanel.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        StoreRefreshButton.IsEnabled = _initialized && _client is not null && !loading;

        bool failed = !loading && _catalogError is not null;
        StoreErrorPanel.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        if (failed)
        {
            // 后端消息自带句点，模板末尾也有标点，先削掉再拼，免得出现「404.。」
            string storeError = (_catalogError ?? string.Empty).TrimEnd('.', '。', ' ');
            StoreErrorText.Text = string.Format(CultureInfo.CurrentCulture, _loc("themeStoreFailedFormat"), storeError);
        }

        bool empty = !loading && !failed && _catalog is not null && _catalog.Packs.Count == 0;
        StoreEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
    }

    private RowState StateOf(string id)
    {
        if (!_states.TryGetValue(id, out var state))
        {
            state = new RowState();
            _states[id] = state;
        }

        return state;
    }

    private void Render()
    {
        // 安装记录只读一次：每行都去读文件会让每次重绘变成 N 次 JSON 解析。
        _recordSnapshot = _records?.ReadAll() ?? EmptyRecords;
        StorePacksPanel.Children.Clear();
        _rows.Clear();
        if (_catalog is null)
            return;

        foreach (var entry in _catalog.Packs)
            StorePacksPanel.Children.Add(BuildRow(entry));
    }

    private static readonly IReadOnlyDictionary<string, RecordedInstall> EmptyRecords =
        new Dictionary<string, RecordedInstall>(StringComparer.Ordinal);

    private IReadOnlyDictionary<string, RecordedInstall> _recordSnapshot = EmptyRecords;

    private Border BuildRow(LauncherThemeCatalogEntry entry)
    {
        var state = StateOf(entry.Id);
        bool installed = _installed.Any(pack => pack.Id == entry.Id);
        bool downloading = state.Phase is RowPhase.Downloading or RowPhase.Installing;

        var card = new Border
        {
            Background = _accentSoftBrush,
            BorderBrush = _lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
        };

        var content = new StackPanel { Spacing = 4 };
        card.Child = content;

        content.Children.Add(new TextBlock
        {
            Text = entry.DisplayName,
            FontSize = 12.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        string variant = entry.GameVariant.ToUpperInvariant();
        content.Children.Add(new TextBlock
        {
            Text = $"{variant} · {LauncherPaths.FormatBytes(entry.SizeBytes)} · {entry.Version}",
            FontSize = 12,
            Foreground = _mutedBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        string? description = entry.Label(_text?.Language ?? "zh-CN");
        if (!string.IsNullOrWhiteSpace(description))
        {
            content.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 12,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var status = new TextBlock
        {
            Text = StatusText(entry, state),
            FontSize = 12,
            Foreground = state.MessageIsError ? _accentBrush : _mutedBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        content.Children.Add(status);

        var progressPanel = new StackPanel { Spacing = 2, Visibility = Visibility.Collapsed };
        var progress = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 4,
            Foreground = _accentBrush,
        };
        var progressText = new TextBlock { FontSize = 12, Foreground = _mutedBrush, TextWrapping = TextWrapping.Wrap };
        progressPanel.Children.Add(progress);
        progressPanel.Children.Add(progressText);
        content.Children.Add(progressPanel);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 2, 0, 0) };
        var action = new Button { MinHeight = 30, Content = _loc("themeStoreDownload") };
        var cancel = new Button { MinHeight = 30, Content = _loc("themeStoreCancel"), Visibility = Visibility.Collapsed };
        var active = new Button
        {
            MinHeight = 30,
            Content = _loc("themeStoreSetActive"),
            Visibility = installed ? Visibility.Visible : Visibility.Collapsed,
            IsEnabled = installed && !string.Equals(_activeId, entry.Id, StringComparison.Ordinal),
        };
        AutomationProperties.SetName(action, $"{entry.DisplayName} · {_loc("themeStoreDownload")}");
        AutomationProperties.SetName(cancel, $"{entry.DisplayName} · {_loc("themeStoreCancel")}");
        AutomationProperties.SetName(active, $"{entry.DisplayName} · {_loc("themeStoreSetActive")}");
        action.Click += (_, _) => _ = InstallAsync(entry);
        cancel.Click += (_, _) => CancelDownload(entry.Id);
        active.Click += (_, _) => SetActiveRequested?.Invoke(entry.Id);
        action.IsEnabled = !downloading && _store is not null;
        actions.Children.Add(action);
        actions.Children.Add(cancel);
        actions.Children.Add(active);
        content.Children.Add(actions);

        var row = new PackRow(entry)
        {
            ProgressPanel = progressPanel,
            Progress = progress,
            ProgressText = progressText,
        };
        _rows[entry.Id] = row;

        if (downloading)
            UpdateProgressUi(row, state);
        if (state.Phase == RowPhase.Downloading)
        {
            cancel.Visibility = Visibility.Visible;
            action.Visibility = Visibility.Collapsed;
            active.Visibility = Visibility.Collapsed;
        }
        else if (state.Phase == RowPhase.Installing)
        {
            action.Visibility = Visibility.Collapsed;
            cancel.Visibility = Visibility.Visible;
            active.Visibility = Visibility.Collapsed;
        }

        // 这一行是代码 new 出来的，静态遍历主树时它还不存在：建完就地补一次圆角，
        // 直角档（Win10）下卡片与按钮才不会还是圆的。
        LauncherCornerStyle.Sweep(card);

        return card;
    }

    private string StatusText(LauncherThemeCatalogEntry entry, RowState state)
    {
        if (state.Message is { Length: > 0 })
            return state.Message;

        bool installed = _installed.Any(pack => pack.Id == entry.Id);
        string? recorded = _recordSnapshot.TryGetValue(entry.Id, out var record) ? record.Version : null;
        return state.Phase switch
        {
            RowPhase.Downloading or RowPhase.Installing => string.Empty,
            _ when !installed => _loc("themeStoreNotInstalled"),
            _ when string.Equals(_activeId, entry.Id, StringComparison.Ordinal) => _loc("themeStoreActive"),
            _ when recorded is not null && !string.Equals(recorded, entry.Version, StringComparison.Ordinal) =>
                string.Format(CultureInfo.CurrentCulture, _loc("themeStoreUpdateFormat"), entry.Version),
            _ => _loc("themeStoreInstalled"),
        };
    }

    private void UpdateProgressUi(PackRow row, RowState state)
    {
        row.ProgressPanel.Visibility = Visibility.Visible;
        long total = state.Total > 0 ? state.Total : row.Entry.SizeBytes;
        long received = Math.Clamp(state.Received, 0, total);
        row.Progress.Value = total > 0 ? Math.Clamp(received * 100d / total, 0, 100) : 0;
        row.ProgressText.Text = state.Phase == RowPhase.Installing
            ? _loc("themeStoreInstalling")
            : string.Format(CultureInfo.CurrentCulture, _loc("themeStoreProgressFormat"),
                row.Progress.Value, LauncherPaths.FormatBytes(received), LauncherPaths.FormatBytes(total));
    }

    private void OnProgress(string id, LauncherThemeDownloadProgress value)
    {
        var state = StateOf(id);
        if (state.Phase != RowPhase.Downloading)
            return;
        state.Received = value.Received;
        state.Total = value.Total;
        if (_rows.TryGetValue(id, out var row))
            UpdateProgressUi(row, state);
    }

    private void CancelDownload(string id)
    {
        if (string.Equals(_downloadThemeId, id, StringComparison.Ordinal))
            _downloadCancellation?.Cancel();
    }

    private async Task InstallAsync(LauncherThemeCatalogEntry entry)
    {
        if (_client is null)
        {
            SetMessage(entry.Id, _loc("themeStoreUnavailable"), error: true);
            return;
        }

        if (_store is not { } store)
        {
            SetMessage(entry.Id, _loc("themeStoreUnavailable"), error: true);
            return;
        }

        if (_downloadCancellation is not null)
            return;

        var state = StateOf(entry.Id);
        state.Phase = RowPhase.Downloading;
        state.Received = 0;
        state.Total = entry.SizeBytes;
        state.Message = null;
        state.MessageIsError = false;
        _downloadThemeId = entry.Id;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _downloadCancellation = cancellation;
        Render();

        string? downloaded = null;
        bool installed = false;
        try
        {
            var progress = new Progress<LauncherThemeDownloadProgress>(value => OnProgress(entry.Id, value));
            downloaded = await _client.DownloadAsync(entry, DownloadDirectory, progress, cancellation.Token);

            state.Phase = RowPhase.Installing;
            Render();

            // The store never overwrites an installed ID, so an update replaces deliberately:
            // the new archive is already verified on disk before the old directory goes away,
            // and a failed install leaves the downloaded file in place for a manual import.
            if (_installed.Any(pack => pack.Id == entry.Id))
                store.Uninstall(entry.Id);

            var pack = await store.InstallArchiveAsync(downloaded, cancellation.Token);
            installed = true;
            _records?.Record(pack.Id, entry.Version, DateTimeOffset.UtcNow);
            state.Phase = RowPhase.Idle;
            state.Message = string.Format(CultureInfo.CurrentCulture, _loc("themeStoreInstalledFormat"), pack.DisplayName);
            state.MessageIsError = false;
            TryDeleteFile(downloaded);
            downloaded = null;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetMessage(entry.Id, _loc("themeStoreCancelled"), error: false);
        }
        catch (LauncherThemeDownloadException error)
        {
            SetMessage(entry.Id, error.Failure switch
            {
                LauncherThemeDownloadFailure.SizeMismatch or LauncherThemeDownloadFailure.HashMismatch =>
                    _loc("themeStoreVerifyFailed"),
                LauncherThemeDownloadFailure.Network => _loc("themeStoreNetworkFailed"),
                _ => string.Format(CultureInfo.CurrentCulture, _loc("themeStoreInstallFailedFormat"), error.Message),
            }, error: true);
        }
        catch (LauncherThemePackSpaceException)
        {
            SetMessage(entry.Id, _loc("themePackNoSpace"), error: true);
        }
        catch (LauncherThemePackAlreadyInstalledException)
        {
            SetMessage(entry.Id, _loc("themePackInstallConflict"), error: true);
        }
        catch (Exception error) when (IsStoreError(error))
        {
            SetMessage(entry.Id, downloaded is null
                ? string.Format(CultureInfo.CurrentCulture, _loc("themeStoreInstallFailedFormat"), Describe(error))
                : string.Format(CultureInfo.CurrentCulture, _loc("themeStoreKeptFileFormat"), downloaded), error: true);
        }
        finally
        {
            if (cancellation.IsCancellationRequested && downloaded is not null && !installed)
                TryDeleteFile(downloaded);
            _downloadCancellation = null;
            _downloadThemeId = null;
            cancellation.Dispose();
            if (state.Phase is RowPhase.Downloading or RowPhase.Installing)
                state.Phase = RowPhase.Idle;
            Render();
        }

        if (installed)
            PackInstalled?.Invoke();
    }

    private void SetMessage(string id, string message, bool error)
    {
        var state = StateOf(id);
        state.Phase = RowPhase.Idle;
        state.Message = message;
        state.MessageIsError = error;
    }

    private static bool IsStoreError(Exception error) => error is LauncherThemePackStoreException or IOException
        or UnauthorizedAccessException or ArgumentException or NotSupportedException
        or System.Security.SecurityException;

    private string Describe(Exception error) => error switch
    {
        LauncherThemePackSpaceException => _loc("themePackNoSpace"),
        LauncherThemePackValidationException { InnerException: NotSupportedException } => _loc("themePackInstallUnsupported"),
        LauncherThemePackValidationException or InvalidDataException => _loc("themePackInstallInvalid"),
        LauncherThemePackAlreadyInstalledException => _loc("themePackInstallConflict"),
        UnauthorizedAccessException or System.Security.SecurityException => _loc("themePackInstallAccessDenied"),
        _ => error.Message,
    };

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A leftover verified package in the cache directory is harmless.
        }
    }

    private enum RowPhase
    {
        Idle,
        Downloading,
        Installing,
    }

    private sealed class RowState
    {
        internal RowPhase Phase { get; set; }
        internal long Received { get; set; }
        internal long Total { get; set; }
        internal string? Message { get; set; }
        internal bool MessageIsError { get; set; }
    }

    private sealed class PackRow
    {
        internal PackRow(LauncherThemeCatalogEntry entry) => Entry = entry;

        internal LauncherThemeCatalogEntry Entry { get; }
        internal StackPanel ProgressPanel { get; init; } = new();
        internal ProgressBar Progress { get; init; } = new();
        internal TextBlock ProgressText { get; init; } = new();
    }
}
