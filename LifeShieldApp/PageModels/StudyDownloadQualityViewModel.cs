using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// ViewModel for selecting video (144p..4K) or audio-only (~48kbps..320kbps) download quality,
/// destination subject folder, and monitoring chunked download progress for both YouTube lectures
/// and External Social/Web URL streams into their respective isolated vaults.
/// </summary>
public sealed partial class StudyDownloadQualityViewModel : ObservableObject, IQueryAttributable, IDisposable
{
    private readonly IStudyMediaService _mediaService;
    private readonly IStudyMediaDownloadService _downloadService;
    private readonly ILogger<StudyDownloadQualityViewModel> _logger;

    private CancellationTokenSource? _downloadCts;
    private ResolvedMediaOptions? _preResolvedOptions;

    public ObservableCollection<StreamQualityOption> QualityOptions { get; } = [];
    public ObservableCollection<string> FolderNames { get; } = [];

    [ObservableProperty]
    public partial StudyVideoItem? Video { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderTitle))]
    [NotifyPropertyChangedFor(nameof(PrivacyModeLabel))]
    public partial DownloadMediaType MediaType { get; set; } = DownloadMediaType.Video;

    [ObservableProperty]
    public partial DownloadSourceOrigin SourceOrigin { get; set; } = DownloadSourceOrigin.YouTubeLecture;

    [ObservableProperty]
    public partial string SelectedFolderName { get; set; } = AppConstants.DefaultFolderName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PrivacyModeLabel))]
    public partial bool IsPublicStorageEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingOptions { get; set; }

    [ObservableProperty]
    public partial bool IsDownloading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercentText))]
    public partial double DownloadProgress { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Fetching available qualities...";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorBanner { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorBanner);

    public string HeaderTitle => MediaType == DownloadMediaType.Video ? "Download Video" : "Download Audio";

    public string ProgressPercentText => $"{Math.Round(DownloadProgress * 100):0}%";

    public string PrivacyModeLabel => IsPublicStorageEnabled
        ? "Public Storage: Visible in Device Gallery / Files"
        : "Private Vault: Hidden inside LifeShieldApp";

    public StudyDownloadQualityViewModel(
        IStudyMediaService mediaService,
        IStudyMediaDownloadService downloadService,
        ILogger<StudyDownloadQualityViewModel> logger)
    {
        _mediaService = mediaService;
        _downloadService = downloadService;
        _logger = logger;
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        SourceOrigin = query.TryGetValue("SourceOrigin", out var originObj) && originObj is DownloadSourceOrigin origin
            ? origin
            : DownloadSourceOrigin.YouTubeLecture;

        _preResolvedOptions = query.TryGetValue("PreResolvedOptions", out var preObj) && preObj is ResolvedMediaOptions pre
            ? pre
            : null;

        if (query.TryGetValue("MediaType", out var mtObj) && mtObj is DownloadMediaType mt)
        {
            MediaType = mt;
        }

        if (query.TryGetValue("Video", out var vidObj) && vidObj is StudyVideoItem video)
        {
            Video = video;
            _ = LoadMetadataAndQualitiesAsync(video);
        }
    }

    [RelayCommand]
    private async Task GoBackAsync()
    {
        await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync("..");
            }
        });
    }

    [RelayCommand]
    private async Task OpenDownloadsAsync()
    {
        string targetRoute = SourceOrigin == DownloadSourceOrigin.WebUrlStream
            ? $"//{nameof(WebStreamDownloadsPage)}"
            : $"//{nameof(StudyDownloadsPage)}";

        await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync(targetRoute);
            }
        });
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
                    "Create Study Folder",
                    $"Folder name for {MediaType} downloads:",
                    "Create",
                    "Cancel",
                    placeholder: "Polity");
        }).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var folder = await _downloadService
            .CreateFolderAsync(MediaType, name, origin: SourceOrigin)
            .ConfigureAwait(false);
        await ReloadFoldersAsync(folder.Name).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task DownloadQualityAsync(StreamQualityOption? option)
    {
        if (option is null || Video is null || IsDownloading)
        {
            return;
        }

        CancelActiveDownload();
        var cts = new CancellationTokenSource();
        _downloadCts = cts;

        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsDownloading = true;
                DownloadProgress = 0;
                ErrorBanner = null;
                StatusMessage = $"Downloading {option.Label} to '{SelectedFolderName}'...";
            }).ConfigureAwait(false);

            var progress = new Progress<double>(value =>
            {
                MainThread.BeginInvokeOnMainThread(() => DownloadProgress = Math.Clamp(value, 0.0, 1.0));
            });

            var saved = await _downloadService.DownloadAsync(
                Video,
                option,
                MediaType,
                SelectedFolderName,
                progress,
                cts.Token,
                origin: SourceOrigin,
                sourceUrl: Video.VideoUrl).ConfigureAwait(false);

            string targetVaultRoute = SourceOrigin == DownloadSourceOrigin.WebUrlStream
                ? $"//{nameof(WebStreamDownloadsPage)}"
                : $"//{nameof(StudyDownloadsPage)}";

            string vaultLabel = SourceOrigin == DownloadSourceOrigin.WebUrlStream
                ? "Open Web Vault"
                : "Open Library";

            bool openLibraryRequested = false;
            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                IsDownloading = false;
                StatusMessage = $"Saved to '{saved.FolderName}' ({saved.SizeDisplay}) • {saved.VisibilityBadge}";
                var page = Application.Current?.Windows.FirstOrDefault()?.Page;
                if (page is not null)
                {
                    openLibraryRequested = await page.DisplayAlertAsync(
                        "Download Complete",
                        $"Saved \"{saved.Title}\" ({saved.QualityLabel}) in {saved.FolderName} ({saved.VisibilityBadge}).",
                        vaultLabel,
                        "Stay Here");
                }
            });

            if (openLibraryRequested)
            {
                await MainThread.InvokeOnMainThreadAsync(async () =>
                {
                    // Allow WinUI ContentDialog teardown to complete before Shell switches tabs.
                    await Task.Yield();
                    if (Shell.Current is not null)
                    {
                        await Shell.Current.GoToAsync(targetVaultRoute);
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            await MainThread.InvokeOnMainThreadAsync(() => StatusMessage = "Download cancelled.").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Download failed for video {VideoId}", Video.VideoId);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                ErrorBanner = $"Download failed: {ex.Message}";
                StatusMessage = "Download failed.";
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsDownloading = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void CancelDownload()
    {
        CancelActiveDownload();
    }

    [RelayCommand]
    private void DismissError() => ErrorBanner = null;

    private async Task LoadMetadataAndQualitiesAsync(StudyVideoItem video)
    {
        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsLoadingOptions = true;
                ErrorBanner = null;
                QualityOptions.Clear();
                IsPublicStorageEnabled = _downloadService.GetPublicStorageEnabled(MediaType);
                StatusMessage = $"Loading available {MediaType} streams...";
            }).ConfigureAwait(false);

            await ReloadFoldersAsync(SelectedFolderName).ConfigureAwait(false);

            var options = _preResolvedOptions
                ?? await _mediaService.ResolveStreamOptionsAsync(video).ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                if (!options.Success)
                {
                    ErrorBanner = options.ErrorMessage ?? "Could not extract stream qualities.";
                    StatusMessage = "No streams available.";
                    return;
                }

                var list = MediaType == DownloadMediaType.Video
                    ? options.AllDownloadVideoQualities
                    : options.AudioQualities;

                foreach (var item in list)
                {
                    QualityOptions.Add(item);
                }

                StatusMessage = list.Count > 0
                    ? $"Tap any {MediaType} quality below to save offline."
                    : $"No {MediaType} streams found for this video.";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve download options for {VideoId}", video.VideoId);
            await MainThread.InvokeOnMainThreadAsync(() => ErrorBanner = ex.Message).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsLoadingOptions = false).ConfigureAwait(false);
        }
    }

    private async Task ReloadFoldersAsync(string? preferSelection = null)
    {
        var folders = await _downloadService
            .GetFoldersAsync(MediaType, origin: SourceOrigin)
            .ConfigureAwait(false);

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            FolderNames.Clear();
            foreach (var f in folders)
            {
                FolderNames.Add(f.Name);
            }

            if (!string.IsNullOrWhiteSpace(preferSelection) && FolderNames.Contains(preferSelection))
            {
                SelectedFolderName = preferSelection;
            }
            else if (FolderNames.Count > 0 && !FolderNames.Contains(SelectedFolderName))
            {
                SelectedFolderName = FolderNames[0];
            }
        }).ConfigureAwait(false);
    }

    private void CancelActiveDownload()
    {
        var existing = Interlocked.Exchange(ref _downloadCts, null);
        existing?.Cancel();
        existing?.Dispose();
    }

    public void Dispose() => CancelActiveDownload();
}
