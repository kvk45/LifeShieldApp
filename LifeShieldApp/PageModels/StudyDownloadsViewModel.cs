using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LifeShieldApp.Models;
using LifeShieldApp.Services.Download;
using LifeShieldApp.Pages;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// ViewModel for the segregated Video &amp; Audio Libraries with subject folders,
/// Public vs Private Vault toggle + live migration, and offline playback.
/// </summary>
public sealed partial class StudyDownloadsViewModel : ObservableObject
{
    private readonly IStudyMediaDownloadService _downloadService;
    private readonly ILogger<StudyDownloadsViewModel> _logger;

    private bool _suppressPrivacySync;

    public ObservableCollection<string> FolderFilters { get; } = [];
    public ObservableCollection<DownloadedMediaItem> Downloads { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVideoTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsAudioTabSelected))]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    public partial DownloadMediaType SelectedMediaType { get; set; } = DownloadMediaType.Video;

    [ObservableProperty]
    public partial string SelectedFolderFilter { get; set; } = "All";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrivacyStatusText))]
    public partial bool IsPublicStorageEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Manage offline study lectures";

    public bool IsVideoTabSelected => SelectedMediaType == DownloadMediaType.Video;

    public bool IsAudioTabSelected => SelectedMediaType == DownloadMediaType.Audio;

    public string PrivacyStatusText => IsPublicStorageEnabled
        ? "Public Mode: Saved to OS Movies/Music & visible in Gallery/Explorer"
        : "Vault Mode: Hidden from OS galleries inside LifeShieldApp";

    public string EmptyMessage => SelectedMediaType == DownloadMediaType.Video
        ? "No downloaded videos in this folder yet."
        : "No downloaded audio lectures in this folder yet.";

    public StudyDownloadsViewModel(
        IStudyMediaDownloadService downloadService,
        ILogger<StudyDownloadsViewModel> logger)
    {
        _downloadService = downloadService;
        _logger = logger;
    }

    [RelayCommand]
    private async Task LoadLibraryAsync()
    {
        try
        {
            IsBusy = true;
            _suppressPrivacySync = true;

            bool currentPolicy = _downloadService.GetPublicStorageEnabled(SelectedMediaType);
            var folders = await _downloadService.GetFoldersAsync(SelectedMediaType).ConfigureAwait(false);
            var items = await _downloadService.GetDownloadsAsync(SelectedMediaType, SelectedFolderFilter).ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsPublicStorageEnabled = currentPolicy;

                FolderFilters.Clear();
                FolderFilters.Add("All");
                foreach (var folder in folders)
                {
                    if (!FolderFilters.Contains(folder.Name))
                    {
                        FolderFilters.Add(folder.Name);
                    }
                }

                if (!FolderFilters.Contains(SelectedFolderFilter))
                {
                    SelectedFolderFilter = "All";
                }

                Downloads.Clear();
                foreach (var item in items)
                {
                    Downloads.Add(item);
                }

                StatusMessage = $"{Downloads.Count} {SelectedMediaType.ToString().ToLowerInvariant()} file(s) in '{SelectedFolderFilter}'.";
            }).ConfigureAwait(false);
        }
        finally
        {
            _suppressPrivacySync = false;
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task SelectVideoLibraryAsync()
    {
        if (SelectedMediaType == DownloadMediaType.Video)
        {
            return;
        }

        SelectedMediaType = DownloadMediaType.Video;
        SelectedFolderFilter = "All";
        await LoadLibraryAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task SelectAudioLibraryAsync()
    {
        if (SelectedMediaType == DownloadMediaType.Audio)
        {
            return;
        }

        SelectedMediaType = DownloadMediaType.Audio;
        SelectedFolderFilter = "All";
        await LoadLibraryAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task SelectFolderFilterAsync(string? folderName)
    {
        SelectedFolderFilter = string.IsNullOrWhiteSpace(folderName) ? "All" : folderName;
        await LoadLibraryAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task CreateFolderAsync()
    {
        string? name = await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = Application.Current?.Windows.FirstOrDefault()?.Page;
            return page is null
                ? null
                : await page.DisplayPromptAsync(
                    "New Study Folder",
                    $"Create a {SelectedMediaType} folder (e.g. Polity, History, Physics):",
                    "Create",
                    "Cancel",
                    placeholder: "Polity").ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var created = await _downloadService.CreateFolderAsync(SelectedMediaType, name).ConfigureAwait(false);
        SelectedFolderFilter = created.Name;
        await LoadLibraryAsync().ConfigureAwait(false);
    }

    public async Task ApplyPublicStorageToggleAsync(bool isPublic)
    {
        if (_suppressPrivacySync)
        {
            return;
        }

        try
        {
            IsBusy = true;
            int migrated = await _downloadService
                .SetPublicStoragePolicyAsync(SelectedMediaType, isPublic)
                .ConfigureAwait(false);

            await LoadLibraryAsync().ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                StatusMessage = migrated > 0
                    ? $"Migrated {migrated} file(s) to {(isPublic ? "Public OS Storage" : "Private Vault")}."
                    : $"{SelectedMediaType} storage set to {(isPublic ? "Public OS Storage" : "Private Vault")}.";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to toggle public storage policy.");
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task PlayOfflineAsync(DownloadedMediaItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (!File.Exists(item.FilePath))
        {
            await ShowAlertAsync("File Missing", "This downloaded file could not be found on disk.").ConfigureAwait(false);
            return;
        }

        var selectedOffline = LocalMediaCinemaViewModel.FromDownloadedItem(item);
        var playlist = Downloads
            .Where(d => File.Exists(d.FilePath))
            .Select(LocalMediaCinemaViewModel.FromDownloadedItem)
            .ToList();

        var navParams = new Dictionary<string, object>
        {
            { "SelectedItem", selectedOffline },
            { "Playlist", playlist }
        };

        await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.GoToAsync(nameof(LocalMediaCinemaPage), navParams)).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task OpenItemActionsAsync(DownloadedMediaItem? item)
    {
        if (item is null)
        {
            return;
        }

        string toggleLabel = item.IsPublicStorage
            ? "Toggle Visibility (Move to Private Vault)"
            : "Toggle Visibility (Move to Public Storage)";

        string? action = await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = Application.Current?.Windows.FirstOrDefault()?.Page;
            return page is null
                ? null
                : await page.DisplayActionSheetAsync(
                    item.Title,
                    "Cancel",
                    "Delete",
                    "Play Offline",
                    "Move to Folder",
                    toggleLabel);
        });

        if (string.IsNullOrWhiteSpace(action) || action == "Cancel")
        {
            return;
        }

        if (action == "Play Offline")
        {
            await PlayOfflineAsync(item).ConfigureAwait(false);
            return;
        }

        if (action == "Delete")
        {
            await _downloadService.DeleteItemAsync(item.Id).ConfigureAwait(false);
            await LoadLibraryAsync().ConfigureAwait(false);
            return;
        }

        if (action == toggleLabel)
        {
            await _downloadService.ToggleItemVisibilityAsync(item.Id).ConfigureAwait(false);
            await LoadLibraryAsync().ConfigureAwait(false);
            return;
        }

        if (action == "Move to Folder")
        {
            var folders = await _downloadService.GetFoldersAsync(item.MediaType).ConfigureAwait(false);
            string[] folderOptions = folders
                .Select(f => f.Name)
                .Where(name => !string.Equals(name, item.FolderName, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (folderOptions.Length == 0)
            {
                await ShowAlertAsync("Move to Folder", "Create another folder first to move this file.").ConfigureAwait(false);
                return;
            }

            string? chosenFolder = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var page = Application.Current?.Windows.FirstOrDefault()?.Page;
                return page is null
                    ? null
                    : await page.DisplayActionSheetAsync(
                        "Select Destination Folder",
                        "Cancel",
                        null,
                        folderOptions);
            });

            if (!string.IsNullOrWhiteSpace(chosenFolder) && chosenFolder != "Cancel")
            {
                await _downloadService.MoveItemToFolderAsync(item.Id, chosenFolder).ConfigureAwait(false);
                await LoadLibraryAsync().ConfigureAwait(false);
            }
        }
    }

    private static Task ShowAlertAsync(string title, string message) =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = Application.Current?.Windows.FirstOrDefault()?.Page;
            if (page is not null)
            {
                await page.DisplayAlertAsync(title, message, "OK");
            }
        });
}
