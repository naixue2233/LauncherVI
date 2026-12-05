using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// Saves management: import an archive, export the current set, restore a backup,
/// mark a slot as the default that gets loaded on launch, and delete a slot.
///
/// The engine (LauncherSaves) already implements every one of these; this partial
/// wires them to buttons so the panel matches the source launcher's saves page.
/// </summary>
public sealed partial class LauncherRepositoryPane
{
    private bool _savesBusy;
    private string _selectedSaveRoot = string.Empty;
    private string _selectedSaveId = string.Empty;
    private string _selectedSaveDir = string.Empty;
    private string _selectedSaveTitle = string.Empty;
    private Button? _selectedSaveCard;
    private readonly List<Control> _saveRowStops = [];

    private void InitSavesActions()
    {
        SavesImportButton.Click += (_, _) => _ = ImportSavesAsync();
        SavesExportButton.Click += (_, _) => _ = ExportSavesAsync();
        SavesRestoreButton.Click += (_, _) => _ = RestoreSavesAsync();
        SavesBackupButton.Click += SavesBackup_Click;
        SavesRefreshButton.Click += SavesRefresh_Click;
        SavesBrowseButton.Click += SavesBrowseButton_Click;
        SaveRevealActionButton.Click += SaveRevealActionButton_Click;
        SaveSetActiveActionButton.Click += SaveSetActiveActionButton_Click;
        SaveDeleteActionButton.Click += SaveDeleteActionButton_Click;
    }

    private void SaveRevealActionButton_Click(object sender, RoutedEventArgs args)
    {
        if (_selectedSaveDir.Length > 0)
            LauncherPaths.RevealInExplorer(_selectedSaveDir);
    }

    private void SaveSetActiveActionButton_Click(object sender, RoutedEventArgs args)
    {
        if (_selectedSaveId.Length == 0)
            return;
        MarkActiveSlot(_selectedSaveRoot, _selectedSaveId);
    }

    private async void SaveDeleteActionButton_Click(object sender, RoutedEventArgs args)
    {
        if (_selectedSaveId.Length == 0)
            return;
        string root = _selectedSaveRoot;
        string id = _selectedSaveId;
        await DeleteSlotAsync(root, id);
        ClearSaveSelection();
    }

    private void SelectSave(string root, string id, string dir, string title, Button card)
    {
        if (_selectedSaveCard is not null)
        {
            _selectedSaveCard.Background = _cardBrush;
            _selectedSaveCard.BorderBrush = _lineBrush;
        }
        _selectedSaveRoot = root;
        _selectedSaveId = id;
        _selectedSaveDir = dir;
        _selectedSaveTitle = title;
        _selectedSaveCard = card;
        card.Background = _accentSoftBrush;
        card.BorderBrush = _accentBrush;
        UpdateSaveSelectionActions();
    }

    private void ClearSaveSelection()
    {
        if (_selectedSaveCard is not null)
        {
            _selectedSaveCard.Background = _cardBrush;
            _selectedSaveCard.BorderBrush = _lineBrush;
        }
        _selectedSaveRoot = string.Empty;
        _selectedSaveId = string.Empty;
        _selectedSaveDir = string.Empty;
        _selectedSaveTitle = string.Empty;
        _selectedSaveCard = null;
        UpdateSaveSelectionActions();
    }

    private void UpdateSaveSelectionActions()
    {
        bool has = _selectedSaveId.Length > 0;
        bool active = has && string.Equals(ActiveSlotForCurrentRepo(), _selectedSaveId, StringComparison.OrdinalIgnoreCase);
        string action = Get(active ? "savesReapplyAction" : "savesSetActiveAction");
        SaveSetActiveActionButton.Content = action;
        AutomationProperties.SetName(SaveRevealActionButton, Get("savesRevealAction"));
        AutomationProperties.SetName(SaveSetActiveActionButton, action);
        AutomationProperties.SetName(SaveDeleteActionButton, Get("savesDeleteAction"));
    }

    private string SavesDirNow()
    {
        var settings = LauncherRuntime.Settings;
        return LauncherSaves.ResolveSavesDirFor(settings, settings.Ui.SelectedRepo);
    }

    private static async Task<string?> PickOpenFileAsync(string[] extensions, string startFolder = "")
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder,
        };
        foreach (string extension in extensions)
            picker.FileTypeFilter.Add(extension);
        if (startFolder.Length > 0 && Directory.Exists(startFolder))
        {
            try
            {
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
            }
        }
        if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    private static readonly string[] SaveArchiveExtensions =
    [
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".tbz",
        ".xz", ".txz", ".zst", ".tzst", ".lzma", ".tlz", ".cab", ".iso", ".lzh", ".lha", ".cpio",
    ];

    private async Task ImportSavesAsync()
    {
        if (_savesBusy)
            return;
        try
        {
            string? archive = await PickOpenFileAsync(SaveArchiveExtensions);
            if (archive is null)
                return;

            _savesBusy = true;
            ShowSavesNotice("savesImportWorking");
            var result = await LauncherSaves.ImportArchiveAsync(LauncherRuntime.Settings, archive, SavesDirNow(), null, CancellationToken.None).ConfigureAwait(true);
            if (result.Ok && result.Slots.Count > 0)
            {
                string active = ActiveSlotForCurrentRepo();
                var imported = result.Slots.FirstOrDefault(s => string.Equals(s.Id, active, StringComparison.OrdinalIgnoreCase))
                    ?? result.Slots[0];
                MarkActiveSlot(result.SavesDir, imported.Id, refreshUi: false);
            }
            ShowSavesNoticeText(result.Ok
                ? string.Format(Get("savesImportDone"), result.Imported)
                : result.Error ?? string.Empty);
            RefreshSaves();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException or InvalidDataException)
        {
            ShowSavesNoticeText(error.Message);
        }
        finally
        {
            _savesBusy = false;
        }
    }

    private async Task ExportSavesAsync()
    {
        if (_savesBusy)
            return;
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"vi-saves-{DateTime.Now:yyyyMMdd-HHmm}",
            };
            picker.FileTypeChoices.Add("ZIP", [".zip"]);
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            var file = await picker.PickSaveFileAsync();
            if (file is null)
                return;

            _savesBusy = true;
            var result = LauncherSaves.Export(LauncherRuntime.Settings, SavesDirNow(), file.Path);
            ShowSavesNoticeText(result.Ok
                ? string.Format(Get("savesExportDone"), result.Imported)
                : result.Error ?? string.Empty);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
        {
            ShowSavesNoticeText(error.Message);
        }
        finally
        {
            _savesBusy = false;
        }
    }

    private async Task RestoreSavesAsync()
    {
        if (_savesBusy)
            return;
        try
        {
            var settings = LauncherRuntime.Settings;
            string? archive = await PickOpenFileAsync([".zip"], LauncherSaves.BackupDirOf(settings));
            if (archive is null)
                return;

            _savesBusy = true;
            ShowSavesNotice("savesRestoreWorking");
            var result = await LauncherSaves.RestoreBackupAsync(settings, archive, SavesDirNow(), null, CancellationToken.None).ConfigureAwait(true);
            ShowSavesNoticeText(result.Ok
                ? string.Format(Get("savesRestoreDone"), result.Imported)
                : result.Error ?? string.Empty);
            RefreshSaves();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException or InvalidDataException)
        {
            ShowSavesNoticeText(error.Message);
        }
        finally
        {
            _savesBusy = false;
        }
    }

    /// <summary>Queue the selected source for the next launch, when the port's actual save root is known.</summary>
    internal void MarkActiveSlot(string sourceSavesDir, string slotId, bool refreshUi = true)
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        settings.Saves.ActiveSlot = slotId;
        if (repo.Length > 0)
            settings.Saves.ActiveSlots[repo] = slotId;

        settings.Saves.PendingSlotSources[repo] = sourceSavesDir;

        LauncherRuntime.Save();
        ShowSavesNoticeText(string.Format(Get("savesActiveDone"), slotId));
        if (refreshUi)
            RefreshSaves();
    }

    private async Task DeleteSlotAsync(string sourceSavesDir, string slotId)
    {
        var settings = LauncherRuntime.Settings;
        var theme = DialogTheme();
        var dialog = LauncherDialog.Create(XamlRoot, theme, Get("savesDeleteTitle"),
            LauncherDialog.Text(string.Format(Get("savesDeleteBody"), slotId), theme),
            primaryButtonText: Get("savesDeleteConfirm"),
            closeButtonText: Get("cancel"),
            defaultButton: ContentDialogButton.Close);
        var answer = await dialog.ShowAsync();
        if (answer != ContentDialogResult.Primary)
            return;

        try
        {
            string targetDir = string.IsNullOrEmpty(sourceSavesDir) ? SavesDirNow() : sourceSavesDir;
            var result = LauncherSaves.DeleteSlot(targetDir, slotId);
            if (!result.Ok)
            {
                ShowSavesNoticeText(result.Error ?? Get("savesDeleteFailed"));
                return;
            }
            if (string.Equals(settings.Saves.ActiveSlot, slotId, StringComparison.OrdinalIgnoreCase))
            {
                settings.Saves.ActiveSlot = string.Empty;
                foreach (string key in settings.Saves.ActiveSlots
                             .Where(pair => string.Equals(pair.Value, slotId, StringComparison.OrdinalIgnoreCase))
                             .Select(pair => pair.Key).ToList())
                {
                    settings.Saves.ActiveSlots.Remove(key);
                    settings.Saves.PendingSlotSources.Remove(key);
                }
                settings.Saves.PendingSlotSources.Remove(string.Empty);
                LauncherRuntime.Save();
            }
            ShowSavesNotice("savesDeleteDone");
            RefreshSaves();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowSavesNoticeText(error.Message);
        }
    }

    private string ActiveSlotForCurrentRepo()
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (repo.Length > 0 && settings.Saves.ActiveSlots.TryGetValue(repo, out string? perRepo) && perRepo.Length > 0)
            return perRepo;
        return settings.Saves.ActiveSlot;
    }
}
