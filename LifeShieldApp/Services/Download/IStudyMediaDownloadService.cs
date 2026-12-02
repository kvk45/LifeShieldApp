using LifeShieldApp.Models;

namespace LifeShieldApp.Services.Download;

/// <summary>
/// Manages strictly segregated Dual-Vault downloads (YouTube Lectures vs Web URL Streams),
/// subject folders, and Public OS vs Private Vault storage privacy.
/// </summary>
public interface IStudyMediaDownloadService
{
    bool IsVideoPublicStorageEnabled { get; }

    bool IsAudioPublicStorageEnabled { get; }

    bool GetPublicStorageEnabled(DownloadMediaType mediaType);

    string ResolveFolderDirectory(
        DownloadMediaType mediaType,
        string folderName,
        bool isPublicStorage,
        DownloadSourceOrigin origin = DownloadSourceOrigin.YouTubeLecture);

    Task<IReadOnlyList<StudyFolder>> GetFoldersAsync(
        DownloadMediaType mediaType,
        CancellationToken cancellationToken = default,
        DownloadSourceOrigin origin = DownloadSourceOrigin.YouTubeLecture);

    Task<StudyFolder> CreateFolderAsync(
        DownloadMediaType mediaType,
        string folderName,
        CancellationToken cancellationToken = default,
        DownloadSourceOrigin origin = DownloadSourceOrigin.YouTubeLecture);

    Task<IReadOnlyList<DownloadedMediaItem>> GetDownloadsAsync(
        DownloadMediaType mediaType,
        string? folderName = null,
        CancellationToken cancellationToken = default,
        DownloadSourceOrigin origin = DownloadSourceOrigin.YouTubeLecture);

    Task<int> SetPublicStoragePolicyAsync(
        DownloadMediaType mediaType,
        bool isPublic,
        CancellationToken cancellationToken = default,
        DownloadSourceOrigin? originScope = null);

    Task<DownloadedMediaItem> DownloadAsync(
        StudyVideoItem video,
        StreamQualityOption qualityOption,
        DownloadMediaType mediaType,
        string folderName,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        DownloadSourceOrigin origin = DownloadSourceOrigin.YouTubeLecture,
        string? sourceUrl = null);

    Task<DownloadedMediaItem?> MoveItemToFolderAsync(
        int itemId,
        string targetFolderName,
        CancellationToken cancellationToken = default);

    Task<DownloadedMediaItem?> ToggleItemVisibilityAsync(
        int itemId,
        CancellationToken cancellationToken = default);

    Task DeleteItemAsync(int itemId, CancellationToken cancellationToken = default);
}
