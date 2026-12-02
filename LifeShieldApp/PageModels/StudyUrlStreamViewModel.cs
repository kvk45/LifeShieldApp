using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Maui.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// ViewModel for Universal External Share &amp; Multi-Platform Web URL Extraction
/// (Facebook, Instagram, Twitter/X, HTML5/MP4/HLS) with multi-quality preview and
/// StudyDownloadQualityPage routing into WebStreamDownloadsPage.
/// </summary>
public sealed partial class StudyUrlStreamViewModel : ObservableObject, IQueryAttributable
{
    private readonly IWebUrlStreamExtractorService _extractorService;
    private readonly IStudyMediaDownloadService _downloadService;
    private readonly ILogger<StudyUrlStreamViewModel> _logger;

    private CancellationTokenSource? _activeOperationCts;
    private ExtractedWebStreamInfo? _lastExtracted;

    public ObservableCollection<string> FolderOptions { get; } = [];
    public ObservableCollection<StreamQualityOption> AvailableQualities { get; } = [];

    [ObservableProperty]
    public partial string UrlInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsExtracting { get; set; }

    [ObservableProperty]
    public partial bool HasExtractedStream { get; set; }

    [ObservableProperty]
    public partial string ExtractedTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PlatformBadge { get; set; } = "Web";

    [ObservableProperty]
    public partial string ExtractedStreamUrl { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ExtractedContainer { get; set; } = "MP4";

    [ObservableProperty]
    public partial string ExtractedMetadataText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial MediaSource? PreviewMediaSource { get; set; }

    [ObservableProperty]
    public partial string SelectedFolderName { get; set; } = "General";

    [ObservableProperty]
    public partial string StatusMessage { get; set; } =
        "Share or paste any Facebook, Instagram, X/Twitter, or direct .mp4/.m3u8 link to extract clean media.";

    public StudyUrlStreamViewModel(
        IWebUrlStreamExtractorService extractorService,
        IStudyMediaDownloadService downloadService,
        ILogger<StudyUrlStreamViewModel> logger)
    {
        _extractorService = extractorService;
        _downloadService = downloadService;
        _logger = logger;
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("ExternalUrl", out var urlObj) &&
            urlObj is string rawUrl &&
            !string.IsNullOrWhiteSpace(rawUrl))
        {
            string unescaped = Uri.UnescapeDataString(rawUrl);
            UrlInput = unescaped;
            _ = ExtractStreamAsync();
        }
    }

    public void CheckPendingExternalShare()
    {
        string? pending = PendingExternalShareCoordinator.ConsumePendingUrl();
        if (!string.IsNullOrWhiteSpace(pending) &&
            !string.Equals(UrlInput, pending, StringComparison.OrdinalIgnoreCase))
        {
            UrlInput = pending;
            _ = ExtractStreamAsync();
        }
    }

    [RelayCommand]
    private async Task LoadFoldersAsync()
    {
        try
        {
            var videoFolders = await _downloadService
                .GetFoldersAsync(DownloadMediaType.Video, origin: DownloadSourceOrigin.WebUrlStream)
                .ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                string previous = SelectedFolderName;
                FolderOptions.Clear();
                foreach (var folder in videoFolders)
                {
                    if (!FolderOptions.Contains(folder.Name))
                    {
                        FolderOptions.Add(folder.Name);
                    }
                }

                if (!FolderOptions.Contains(AppConstants.DefaultFolderName))
                {
                    FolderOptions.Insert(0, AppConstants.DefaultFolderName);
                }

                SelectedFolderName = FolderOptions.Contains(previous)
                    ? previous
                    : FolderOptions.FirstOrDefault() ?? AppConstants.DefaultFolderName;
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load WebUrlStream folders.");
        }
    }

    [RelayCommand]
    private async Task PasteFromClipboardAsync()
    {
        try
        {
            if (Clipboard.Default.HasText)
            {
                string? clip = await Clipboard.Default.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(clip))
                {
                    UrlInput = MediaFormatters.ExtractFirstHttpUrl(clip) ?? clip.Trim();
                    StatusMessage = "URL pasted from clipboard. Tap Extract Stream.";
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Clipboard read failed.");
        }
    }

    [RelayCommand]
    private async Task ExtractStreamAsync()
    {
        if (string.IsNullOrWhiteSpace(UrlInput))
        {
            StatusMessage = "Paste a Facebook, Instagram, Twitter/X, or direct media URL first.";
            return;
        }

        _activeOperationCts?.Cancel();
        _activeOperationCts?.Dispose();
        _activeOperationCts = new CancellationTokenSource();
        var ct = _activeOperationCts.Token;

        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsExtracting = true;
                HasExtractedStream = false;
                PreviewMediaSource = null;
                AvailableQualities.Clear();
                StatusMessage = "Resolving & pre-buffering social/web media stream...";
            }).ConfigureAwait(false);

            var info = await _extractorService.ExtractAsync(UrlInput, ct).ConfigureAwait(false);
            if (!info.Success || string.IsNullOrWhiteSpace(info.StreamUrl))
            {
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    _lastExtracted = null;
                    HasExtractedStream = false;
                    StatusMessage = info.ErrorMessage ?? "Could not extract a playable stream from that URL.";
                });
                return;
            }

            string sizeText = info.ContentLengthBytes is > 0
                ? MediaFormatters.FormatBytes(info.ContentLengthBytes.Value)
                : "Chunked Stream";
            string warmText = info.PreBufferedBytes > 0
                ? $"Pre-buffered {info.PreBufferedBytes / 1024} KB"
                : "Stream ready";
            string cacheBadge = info.FromCache ? " • 5m Cache Hit" : string.Empty;

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                _lastExtracted = info;
                PlatformBadge = info.PlatformName;
                ExtractedTitle = info.Title;
                ExtractedStreamUrl = info.StreamUrl;
                ExtractedContainer = info.ContainerName.ToUpperInvariant();
                ExtractedMetadataText = $"{info.PlatformName} • {ExtractedContainer} • {sizeText} • {warmText}{cacheBadge}";

                AvailableQualities.Clear();
                foreach (var q in info.VideoQualities)
                {
                    AvailableQualities.Add(q);
                }

                PreviewMediaSource = MediaSource.FromUri(info.StreamUrl);
                HasExtractedStream = true;
                StatusMessage = $"Extracted from {info.PlatformName} ({info.VideoQualities.Count} video / {info.AudioQualities.Count} audio options). Auto-playing!";
            });
        }
        catch (OperationCanceledException)
        {
            await MainThread.InvokeOnMainThreadAsync(() => StatusMessage = "Extraction cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ExtractStreamAsync failed");
            await MainThread.InvokeOnMainThreadAsync(() => StatusMessage = $"Extraction error: {ex.Message}");
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsExtracting = false);
        }
    }

    [RelayCommand]
    private void SelectStreamQuality(StreamQualityOption? option)
    {
        if (option is null || string.IsNullOrWhiteSpace(option.StreamUrl))
        {
            return;
        }

        ExtractedStreamUrl = option.StreamUrl;
        ExtractedContainer = option.ContainerName.ToUpperInvariant();
        PreviewMediaSource = MediaSource.FromUri(option.StreamUrl);
        StatusMessage = $"Switched preview to {option.Label} ({option.BitrateKbps} kbps).";
    }

    [RelayCommand]
    private async Task PlayInCinemaAsync()
    {
        if (_lastExtracted is null || string.IsNullOrWhiteSpace(ExtractedStreamUrl))
        {
            return;
        }

        var videoItem = BuildStudyVideoItem(_lastExtracted);
        PreviewMediaSource = null;

        await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.GoToAsync(
                nameof(StudyPlayerPage),
                new Dictionary<string, object>
                {
                    ["Video"] = videoItem,
                    ["DirectStreamUrl"] = ExtractedStreamUrl
                }));
    }

    [RelayCommand]
    private Task DownloadVideoAsync() => NavigateToQualityDownloadAsync(DownloadMediaType.Video);

    [RelayCommand]
    private Task DownloadAudioAsync() => NavigateToQualityDownloadAsync(DownloadMediaType.Audio);

    private async Task NavigateToQualityDownloadAsync(DownloadMediaType mediaType)
    {
        if (_lastExtracted is null || string.IsNullOrWhiteSpace(_lastExtracted.StreamUrl))
        {
            StatusMessage = "Extract a stream first before downloading.";
            return;
        }

        var videoItem = BuildStudyVideoItem(_lastExtracted);
        var resolvedOptions = _lastExtracted.ToResolvedMediaOptions(videoItem);

        await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.GoToAsync(
                nameof(StudyDownloadQualityPage),
                new Dictionary<string, object>
                {
                    ["Video"] = videoItem,
                    ["MediaType"] = mediaType,
                    ["SourceOrigin"] = DownloadSourceOrigin.WebUrlStream,
                    ["PreResolvedOptions"] = resolvedOptions
                }));
    }

    [RelayCommand]
    private Task OpenWebVaultAsync() =>
        MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync($"//{nameof(WebStreamDownloadsPage)}"));

    private static StudyVideoItem BuildStudyVideoItem(ExtractedWebStreamInfo info)
    {
        string channelLabel = info.PlatformName != "Web"
            ? info.PlatformName
            : (Uri.TryCreate(info.InputUrl, UriKind.Absolute, out var uri) ? uri.Host : "Web Stream");

        string stableId = $"web_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(info.StreamUrl))).ToLowerInvariant()[..16]}";

        return new StudyVideoItem(
            VideoId: stableId,
            Title: info.Title,
            ChannelName: channelLabel,
            ChannelId: channelLabel,
            ThumbnailUrl: info.ThumbnailUrl ?? string.Empty,
            Duration: null,
            UploadedAt: DateTimeOffset.UtcNow,
            VideoUrl: info.InputUrl);
    }
}
