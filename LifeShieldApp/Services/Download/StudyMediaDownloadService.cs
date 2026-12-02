using LifeShieldApp.Models;
using Microsoft.Extensions.Logging;
using SQLite;
using YoutubeExplode;

namespace LifeShieldApp.Services.Download;

/// <summary>
/// Dual-Vault, dual-path download and privacy storage engine:
/// - Strictly segregates YouTubeLecture vs WebUrlStream folders and records in lifeshield_downloads.db3.
/// - Public Mode: OS Movies/Videos or Music directories indexed by Gallery &amp; File Explorer.
/// - Vault Mode (Default): App-internal sandbox with Android .nomedia protection hidden from OS galleries.
/// </summary>
public sealed class StudyMediaDownloadService : IStudyMediaDownloadService, IDisposable
{
    private const string DatabaseFileName = "lifeshield_downloads.db3";
    private const string VideoPublicPrefKey = "lifeshield_video_public_storage";
    private const string AudioPublicPrefKey = "lifeshield_audio_public_storage";
    private const string DefaultFolderName = "General";

    private readonly SQLiteAsyncConnection _connection;
    private readonly ILogger<StudyMediaDownloadService> _logger;
    private readonly HttpClient _httpClient;
    private readonly YoutubeClient _youtube;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _fileOpLock = new(1, 1);
    private volatile bool _initialized;

    public StudyMediaDownloadService(ILogger<StudyMediaDownloadService> logger)
        : this(Path.Combine(FileSystem.AppDataDirectory, DatabaseFileName), logger)
    {
    }

    public StudyMediaDownloadService(string databasePath, ILogger<StudyMediaDownloadService> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _logger = logger;

        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connection = new SQLiteAsyncConnection(
            databasePath,
            SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache);

        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        _youtube = new YoutubeClient(_httpClient);
    }

    public bool IsVideoPublicStorageEnabled => Preferences.Default.Get(VideoPublicPrefKey, false);

    public bool IsAudioPublicStorageEnabled => Preferences.Default.Get(AudioPublicPrefKey, false);

    public bool GetPublicStorageEnabled(DownloadMediaType mediaType) =>
        mediaType == DownloadMediaType.Video ? IsVideoPublicStorageEnabled : IsAudioPublicStorageEnabled;

    public string ResolveFolderDirectory(
        DownloadMediaType mediaType,
        string folderName,
        bool isPublicStorage,
        DownloadSourceOrigin origin = DownloadSourceOrigin.YouTubeLecture)
    {
        string safeFolder = SanitizePathSegment(folderName, DefaultFolderName);
        string mediaBucket = mediaType == DownloadMediaType.Video ? "Videos" : "Audio";
        string originBucket = origin == DownloadSourceOrigin.WebUrlStream ? "WebStreams" : "YouTube";

        if (!isPublicStorage)
        {
            string vaultRoot = Path.Combine(FileSystem.AppDataDirectory, "Vault");
            string folderDir = Path.Combine(vaultRoot, originBucket, mediaBucket, safeFolder);
            EnsureVaultDirectoryWithNoMedia(vaultRoot, folderDir);
            return folderDir;
        }

        string publicBase = ResolveOsPublicBaseDirectory(mediaType);
        string publicFolder = Path.Combine(publicBase, "LifeShield", originBucket, safeFolder);
        try
        {
            Directory.CreateDirectory(publicFolder);
            return publicFolder;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Public OS directory {PublicFolder} unavailable; falling back to app documents.", publicFolder);
            string fallback = Path.Combine(FileSystem.AppDataDirectory, "PublicMedia", originBucket, mediaBucket, safeFolder);
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    public async Task<IReadOnlyList<StudyFolder>> GetFoldersAsync(
        DownloadMediaType mediaType,
        CancellationToken cancellationToken = default,
        DownloadSourceOrigin origin = DownloadSourceOrigin.YouTubeLecture)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _connection.Table<StudyFolder>()
            .Where(f => f.MediaType == mediaType && f.Origin == origin)
            .OrderBy(f => f.Id)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<StudyFolder> CreateFolderAsync(
        DownloadMediaType mediaType,
        string folderName,
        CancellationToken cancellationToken = default,
        DownloadSourceOrigin origin = DownloadSourceOrigin.YouTubeLecture)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        string sanitized = SanitizePathSegment(folderName, DefaultFolderName);

        var existing = await _connection.Table<StudyFolder>()
            .Where(f => f.MediaType == mediaType && f.Origin == origin && f.Name == sanitized)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);

        if (existing is not null)
        {
            ResolveFolderDirectory(mediaType, sanitized, GetPublicStorageEnabled(mediaType), origin);
            return existing;
        }

        var folder = new StudyFolder
        {
            Name = sanitized,
            MediaType = mediaType,
            Origin = origin,
            CreatedUtc = DateTime.UtcNow
        };

        await _connection.InsertAsync(folder).ConfigureAwait(false);
        ResolveFolderDirectory(mediaType, sanitized, GetPublicStorageEnabled(mediaType), origin);
        return folder;
    }

    public async Task<IReadOnlyList<DownloadedMediaItem>> GetDownloadsAsync(
        DownloadMediaType mediaType,
        string? folderName = null,
        CancellationToken cancellationToken = default,
        DownloadSourceOrigin origin = DownloadSourceOrigin.YouTubeLecture)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var query = _connection.Table<DownloadedMediaItem>()
            .Where(d => d.MediaType == mediaType && d.Origin == origin);

        if (!string.IsNullOrWhiteSpace(folderName) && !string.Equals(folderName, "All", StringComparison.OrdinalIgnoreCase))
        {
            string target = SanitizePathSegment(folderName, DefaultFolderName);
            query = query.Where(d => d.FolderName == target);
        }

        return await query
            .OrderByDescending(d => d.DownloadedUtc)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<int> SetPublicStoragePolicyAsync(
        DownloadMediaType mediaType,
        bool isPublic,
        CancellationToken cancellationToken = default,
        DownloadSourceOrigin? originScope = null)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        if (isPublic)
        {
            await EnsurePublicStoragePermissionAsync(cancellationToken).ConfigureAwait(false);
        }

        Preferences.Default.Set(
            mediaType == DownloadMediaType.Video ? VideoPublicPrefKey : AudioPublicPrefKey,
            isPublic);

        int migrated = 0;
        var items = originScope is { } scoped
            ? await _connection.Table<DownloadedMediaItem>()
                .Where(d => d.MediaType == mediaType && d.Origin == scoped && d.IsPublicStorage != isPublic)
                .ToListAsync()
                .ConfigureAwait(false)
            : await _connection.Table<DownloadedMediaItem>()
                .Where(d => d.MediaType == mediaType && d.IsPublicStorage != isPublic)
                .ToListAsync()
                .ConfigureAwait(false);

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await RelocateItemInternalAsync(item, item.FolderName, isPublic, cancellationToken).ConfigureAwait(false))
            {
                migrated++;
            }
        }

        var originList = originScope is { } single
            ? new[] { single }
            : new[] { DownloadSourceOrigin.YouTubeLecture, DownloadSourceOrigin.WebUrlStream };

        foreach (var origin in originList)
        {
            var folders = await GetFoldersAsync(mediaType, cancellationToken, origin).ConfigureAwait(false);
            foreach (var folder in folders)
            {
                ResolveFolderDirectory(mediaType, folder.Name, isPublic, origin);
            }
        }

        return migrated;
    }

    public async Task<DownloadedMediaItem> DownloadAsync(
        StudyVideoItem video,
        StreamQualityOption qualityOption,
        DownloadMediaType mediaType,
        string folderName,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        DownloadSourceOrigin origin = DownloadSourceOrigin.YouTubeLecture,
        string? sourceUrl = null)
    {
        ArgumentNullException.ThrowIfNull(video);
        ArgumentNullException.ThrowIfNull(qualityOption);

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        string safeFolder = SanitizePathSegment(folderName, DefaultFolderName);
        await CreateFolderAsync(mediaType, safeFolder, cancellationToken, origin).ConfigureAwait(false);

        bool isPublic = GetPublicStorageEnabled(mediaType);
        if (isPublic)
        {
            await EnsurePublicStoragePermissionAsync(cancellationToken).ConfigureAwait(false);
        }

        string destDir = ResolveFolderDirectory(mediaType, safeFolder, isPublic, origin);
        string ext = ResolveFileExtension(qualityOption.ContainerName, mediaType);
        string baseName = SanitizePathSegment($"{video.Title}_{video.VideoId}", video.VideoId);
        if (baseName.Length > 80)
        {
            baseName = baseName[..80];
        }

        string finalPath = GetUniqueFilePath(destDir, baseName, ext);
        string tempPartPath = finalPath + ".part";

        try
        {
            await using (var fileStream = new FileStream(tempPartPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                if (qualityOption.StreamInfo is not null)
                {
                    await _youtube.Videos.Streams
                        .CopyToAsync(qualityOption.StreamInfo, fileStream, progress, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    await DownloadViaHttpAsync(qualityOption.StreamUrl, fileStream, progress, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            if (File.Exists(finalPath))
            {
                File.Delete(finalPath);
            }

            File.Move(tempPartPath, finalPath);
        }
        catch
        {
            TryDeleteFile(tempPartPath);
            throw;
        }

        if (isPublic)
        {
            NotifyOsMediaScanner(finalPath);
        }
        else
        {
            EnsureVaultDirectoryWithNoMedia(Path.Combine(FileSystem.AppDataDirectory, "Vault"), destDir);
        }

        long finalSize = new FileInfo(finalPath).Length;
        var entity = new DownloadedMediaItem
        {
            VideoId = video.VideoId,
            Title = video.Title,
            ChannelName = video.ChannelName,
            ThumbnailUrl = video.ThumbnailUrl,
            SourceUrl = sourceUrl ?? video.VideoUrl,
            DurationTicks = video.Duration?.Ticks,
            MediaType = mediaType,
            Origin = origin,
            QualityLabel = qualityOption.Label,
            ContainerName = ext.TrimStart('.'),
            FileSizeBytes = finalSize,
            FolderName = safeFolder,
            FilePath = finalPath,
            IsPublicStorage = isPublic,
            DownloadedUtc = DateTime.UtcNow
        };

        await _connection.InsertAsync(entity).ConfigureAwait(false);
        progress?.Report(1.0);
        return entity;
    }

    public async Task<DownloadedMediaItem?> MoveItemToFolderAsync(
        int itemId,
        string targetFolderName,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var item = await _connection.FindAsync<DownloadedMediaItem>(itemId).ConfigureAwait(false);
        if (item is null)
        {
            return null;
        }

        string safeTarget = SanitizePathSegment(targetFolderName, DefaultFolderName);
        await CreateFolderAsync(item.MediaType, safeTarget, cancellationToken, item.Origin).ConfigureAwait(false);
        await RelocateItemInternalAsync(item, safeTarget, item.IsPublicStorage, cancellationToken).ConfigureAwait(false);
        return item;
    }

    public async Task<DownloadedMediaItem?> ToggleItemVisibilityAsync(
        int itemId,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var item = await _connection.FindAsync<DownloadedMediaItem>(itemId).ConfigureAwait(false);
        if (item is null)
        {
            return null;
        }

        bool targetPublic = !item.IsPublicStorage;
        if (targetPublic)
        {
            await EnsurePublicStoragePermissionAsync(cancellationToken).ConfigureAwait(false);
        }

        await RelocateItemInternalAsync(item, item.FolderName, targetPublic, cancellationToken).ConfigureAwait(false);
        return item;
    }

    public async Task DeleteItemAsync(int itemId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var item = await _connection.FindAsync<DownloadedMediaItem>(itemId).ConfigureAwait(false);
        if (item is null)
        {
            return;
        }

        await _fileOpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TryDeleteFile(item.FilePath);
            await _connection.DeleteAsync<DownloadedMediaItem>(itemId).ConfigureAwait(false);
        }
        finally
        {
            _fileOpLock.Release();
        }
    }

    private async Task<bool> RelocateItemInternalAsync(
        DownloadedMediaItem item,
        string targetFolderName,
        bool targetPublic,
        CancellationToken cancellationToken)
    {
        await _fileOpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string destDir = ResolveFolderDirectory(item.MediaType, targetFolderName, targetPublic, item.Origin);
            string fileName = Path.GetFileName(item.FilePath);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = $"{SanitizePathSegment(item.Title, item.VideoId)}.{item.ContainerName}";
            }

            string ext = Path.GetExtension(fileName);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string newPath = string.Equals(Path.GetDirectoryName(item.FilePath), destDir, StringComparison.OrdinalIgnoreCase)
                ? item.FilePath
                : GetUniqueFilePath(destDir, stem, ext);

            if (!string.Equals(item.FilePath, newPath, StringComparison.OrdinalIgnoreCase) && File.Exists(item.FilePath))
            {
                await CopyAndDeleteAsync(item.FilePath, newPath, cancellationToken).ConfigureAwait(false);
            }

            item.FolderName = targetFolderName;
            item.IsPublicStorage = targetPublic;
            item.FilePath = newPath;
            await _connection.UpdateAsync(item).ConfigureAwait(false);

            if (targetPublic && File.Exists(newPath))
            {
                NotifyOsMediaScanner(newPath);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to relocate downloaded item {ItemId} from {Path}", item.Id, item.FilePath);
            return false;
        }
        finally
        {
            _fileOpLock.Release();
        }
    }

    private async Task DownloadViaHttpAsync(
        string url,
        FileStream destination,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long totalBytes = response.Content.Headers.ContentLength ?? -1;
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        byte[] buffer = new byte[65536];
        long totalRead = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            totalRead += read;
            if (totalBytes > 0)
            {
                progress?.Report(Math.Clamp((double)totalRead / totalBytes, 0.0, 1.0));
            }
        }
    }

    private static async Task CopyAndDeleteAsync(string sourcePath, string destPath, CancellationToken cancellationToken)
    {
        try
        {
            File.Move(sourcePath, destPath);
            return;
        }
        catch (IOException)
        {
            // Cross-volume move: copy then delete.
        }

        await using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true))
        await using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
        {
            await src.CopyToAsync(dst, 65536, cancellationToken).ConfigureAwait(false);
        }

        TryDeleteFile(sourcePath);
    }

    private static string ResolveOsPublicBaseDirectory(DownloadMediaType mediaType)
    {
#if WINDOWS
        return Environment.GetFolderPath(
            mediaType == DownloadMediaType.Video
                ? Environment.SpecialFolder.MyVideos
                : Environment.SpecialFolder.MyMusic);
#elif ANDROID
        string? dirType = mediaType == DownloadMediaType.Video
            ? global::Android.OS.Environment.DirectoryMovies
            : global::Android.OS.Environment.DirectoryMusic;

#pragma warning disable CA1422
        var publicDir = global::Android.OS.Environment.GetExternalStoragePublicDirectory(dirType);
#pragma warning restore CA1422
        if (publicDir is not null && !string.IsNullOrWhiteSpace(publicDir.AbsolutePath))
        {
            return publicDir.AbsolutePath;
        }

        return FileSystem.AppDataDirectory;
#else
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
#endif
    }

    private static void EnsureVaultDirectoryWithNoMedia(string vaultRoot, string folderDir)
    {
        Directory.CreateDirectory(vaultRoot);
        Directory.CreateDirectory(folderDir);

#if ANDROID
        CreateNoMediaMarker(vaultRoot);
        CreateNoMediaMarker(folderDir);
#endif
    }

#if ANDROID
    private static void CreateNoMediaMarker(string directory)
    {
        string noMediaPath = Path.Combine(directory, ".nomedia");
        if (!File.Exists(noMediaPath))
        {
            using var _ = File.Create(noMediaPath);
        }
    }
#endif

    private static void NotifyOsMediaScanner(string filePath)
    {
#if ANDROID
        try
        {
            global::Android.Media.MediaScannerConnection.ScanFile(
                global::Android.App.Application.Context,
                [filePath],
                null,
                null);
        }
        catch
        {
            // Non-fatal if scanner call fails.
        }
#else
        _ = filePath;
#endif
    }

    private static async Task EnsurePublicStoragePermissionAsync(CancellationToken cancellationToken)
    {
#if ANDROID
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var status = await Permissions.CheckStatusAsync<Permissions.StorageWrite>().ConfigureAwait(false);
                if (status != PermissionStatus.Granted)
                {
                    await Permissions.RequestAsync<Permissions.StorageWrite>().ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
#else
        await Task.CompletedTask.ConfigureAwait(false);
        _ = cancellationToken;
#endif
    }

    private static string ResolveFileExtension(string containerName, DownloadMediaType mediaType)
    {
        if (mediaType == DownloadMediaType.Audio && string.Equals(containerName, "mp4", StringComparison.OrdinalIgnoreCase))
        {
            return ".m4a";
        }

        if (string.IsNullOrWhiteSpace(containerName))
        {
            return mediaType == DownloadMediaType.Audio ? ".m4a" : ".mp4";
        }

        return "." + containerName.Trim().TrimStart('.').ToLowerInvariant();
    }

    private static string SanitizePathSegment(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        cleaned = cleaned.Trim('.', ' ');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static string GetUniqueFilePath(string dir, string baseName, string ext)
    {
        string candidate = Path.Combine(dir, $"{baseName}{ext}");
        int suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{baseName}_{suffix++}{ext}");
        }

        return candidate;
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await _connection.CreateTableAsync<StudyFolder>().ConfigureAwait(false);
            await _connection.CreateTableAsync<DownloadedMediaItem>().ConfigureAwait(false);

            foreach (var origin in new[] { DownloadSourceOrigin.YouTubeLecture, DownloadSourceOrigin.WebUrlStream })
            {
                foreach (var mediaType in new[] { DownloadMediaType.Video, DownloadMediaType.Audio })
                {
                    var existing = await _connection.Table<StudyFolder>()
                        .Where(f => f.Origin == origin && f.MediaType == mediaType && f.Name == DefaultFolderName)
                        .FirstOrDefaultAsync()
                        .ConfigureAwait(false);

                    if (existing is null)
                    {
                        await _connection.InsertAsync(new StudyFolder
                        {
                            Name = DefaultFolderName,
                            MediaType = mediaType,
                            Origin = origin,
                            CreatedUtc = DateTime.UtcNow
                        }).ConfigureAwait(false);
                    }
                }
            }

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public void Dispose()
    {
        _initLock.Dispose();
        _fileOpLock.Dispose();
        _httpClient.Dispose();
    }
}
