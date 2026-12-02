using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LifeShieldApp.Models;
using LifeShieldApp.Services.Download;
using LifeShieldApp.Pages;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// Strictly segregated Vault ViewModel for media downloaded from external Web URLs
/// (<see cref="DownloadSourceOrigin.WebUrlStream"/>), separate from YouTube lectures.
/// </summary>
public sealed partial class WebStreamDownloadsViewModel : ObservableObject
{
    private readonly IStudyMediaDownloadService _downloadService;
    private readonly ILogger<WebStreamDownloadsViewModel> _logger;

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
    public partial string StatusMessage { get; set; } = "Web Stream Vault (Isolated from YouTube Library)";

    public bool IsVideoTabSelected => SelectedMediaType == DownloadMediaType.Video;

    public bool IsAudioTabSelected => SelectedMediaType == DownloadMediaType.Audio;

    public string PrivacyStatusText => IsPublicStorageEnabled
        ? "Public Mode: Saved to OS Movies/Music & visible in Gallery/Explorer"
        : "Vault Mode: Hidden inside LifeShieldApp WebStreams Vault";

    public string EmptyMessage => SelectedMediaType == DownloadMediaType.Video
        ? "No downloaded web videos in this folder yet. Use Web Stream Extractor to save one."
        : "No downloaded web audios in this folder yet. Use Web Stream Extractor to save one.";

    public WebStreamDownloadsViewModel(
        IStudyMediaDownloadService downloadService,
        ILogger<WebStreamDownloadsViewModel> logger)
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
            var folders = await _downloadService
                .GetFoldersAsync(SelectedMediaType, origin: DownloadSourceOrigin.WebUrlStream)
                .ConfigureAwait(false);
            var items = await _downloadService
                .GetDownloadsAsync(SelectedMediaType, SelectedFolderFilter, origin: DownloadSourceOrigin.WebUrlStream)
                .ConfigureAwait(false);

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

                StatusMessage = $"{Downloads.Count} web {SelectedMediaType.ToString().ToLowerInvariant()} file(s) in {SelectedFolderFilter}";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load Web Stream Vault.");
            await MainThread.InvokeOnMainThreadAsync(() => StatusMessage = $"Error loading Web Vault: {ex.Message}").ConfigureAwait(false);
        }
        finally
        {
            _suppressPrivacySync = false;
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private Task SelectVideoLibraryAsync()
    {
        if (SelectedMediaType == DownloadMediaType.Video)
        {
            return Task.CompletedTask;
        }

        SelectedMediaType = DownloadMediaType.Video;
        SelectedFolderFilter = "All";
        return LoadLibraryAsync();
    }

    [RelayCommand]
    private Task SelectAudioLibraryAsync()
    {
        if (SelectedMediaType == DownloadMediaType.Audio)
        {
            return Task.CompletedTask;
        }

        SelectedMediaType = DownloadMediaType.Audio;
        SelectedFolderFilter = "All";
        return LoadLibraryAsync();
    }

    [RelayCommand]
    private Task SelectFolderFilterAsync(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName) ||
            folderName.Equals(SelectedFolderFilter, StringComparison.OrdinalIgnoreCase))
        {
            return Task.CompletedTask;
        }

        SelectedFolderFilter = folderName;
        return LoadLibraryAsync();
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
                    "New Web Vault Folder",
                    $"Create folder inside Web {SelectedMediaType} Vault:",
                    accept: "Create",
                    cancel: "Cancel",
                    placeholder: "e.g., MIT OCW, NPTEL, Workshops").ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        await _downloadService
            .CreateFolderAsync(SelectedMediaType, name, origin: DownloadSourceOrigin.WebUrlStream)
            .ConfigureAwait(false);
        SelectedFolderFilter = name.Trim();
        await LoadLibraryAsync().ConfigureAwait(false);
    }

    public async Task TogglePrivacyPolicyAsync(bool isPublic)
    {
        if (_suppressPrivacySync)
        {
            return;
        }

        try
        {
            IsBusy = true;
            IsPublicStorageEnabled = isPublic;

            int migrated = await _downloadService
                .SetPublicStoragePolicyAsync(
                    SelectedMediaType,
                    isPublic,
                    originScope: DownloadSourceOrigin.WebUrlStream)
                .ConfigureAwait(false);

            await LoadLibraryAsync().ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                StatusMessage = migrated > 0
                    ? $"Migrated {migrated} web file(s) to {(isPublic ? "Public OS Storage" : "Private Vault")}."
                    : $"Web {SelectedMediaType} storage set to {(isPublic ? "Public OS Storage" : "Private Vault")}.";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to toggle Web Vault storage policy.");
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
            await ShowAlertAsync("File Missing", "This downloaded web file could not be found on disk.").ConfigureAwait(false);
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
            var folders = await _downloadService
                .GetFoldersAsync(item.MediaType, origin: DownloadSourceOrigin.WebUrlStream)
                .ConfigureAwait(false);
            string[] names = folders.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            string? chosen = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var page = Application.Current?.Windows.FirstOrDefault()?.Page;
                return page is null
                    ? null
                    : await page.DisplayActionSheetAsync(
                        "Move to Web Vault Folder",
                        "Cancel",
                        null,
                        names);
            });

            if (!string.IsNullOrWhiteSpace(chosen) && chosen != "Cancel")
            {
                await _downloadService.MoveItemToFolderAsync(item.Id, chosen).ConfigureAwait(false);
                await LoadLibraryAsync().ConfigureAwait(false);
            }
        }
    }

    [RelayCommand]
    private async Task OpenExtractorAsync()
    {
        await Shell.Current.GoToAsync($"//{nameof(StudyUrlStreamPage)}");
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
