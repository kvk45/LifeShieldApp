using LifeShieldApp.Data;
using LifeShieldApp.Models;
using SQLite;

namespace LifeShieldApp.Services;

/// <summary>
/// Offline-first SQLite repository for timestamped study bookmarks inside lifeshield_study.db3.
/// Supports multiple custom timestamps and labels per long-duration lecture.
/// </summary>
public sealed class StudyBookmarkService : IStudyBookmarkService, IDisposable
{
    private const string DatabaseFileName = "lifeshield_study.db3";

    private readonly SQLiteAsyncConnection _connection;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public StudyBookmarkService()
        : this(Path.Combine(FileSystem.AppDataDirectory, DatabaseFileName))
    {
    }

    public StudyBookmarkService(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        string? directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connection = new SQLiteAsyncConnection(
            databasePath,
            SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache);
    }

    public async Task<IReadOnlyList<StudyTimestampBookmark>> GetBookmarksAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _connection.Table<StudyTimestampBookmark>()
            .OrderByDescending(b => b.CreatedUtc)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<StudyTimestampBookmark> SaveBookmarkAsync(
        StudyVideoItem video,
        TimeSpan timestamp,
        string? label,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        double safeSeconds = Math.Max(0, Math.Round(timestamp.TotalSeconds));
        string cleanLabel = label?.Trim() ?? string.Empty;

        // Replace identical (VideoId, TimestampSeconds) bookmark cleanly instead of creating duplicates at exact same second.
        var existing = await _connection.Table<StudyTimestampBookmark>()
            .Where(b => b.VideoId == video.VideoId && Math.Abs(b.TimestampSeconds - safeSeconds) < 1.0)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);

        if (existing is not null)
        {
            existing.Title = video.Title;
            existing.ChannelName = video.ChannelName;
            existing.ThumbnailUrl = video.ThumbnailUrl;
            existing.Label = cleanLabel;
            existing.TimestampSeconds = safeSeconds;
            existing.CreatedUtc = DateTime.UtcNow;
            await _connection.UpdateAsync(existing).ConfigureAwait(false);
            return existing;
        }

        var row = new StudyTimestampBookmark
        {
            VideoId = video.VideoId,
            Title = video.Title,
            ChannelName = video.ChannelName,
            ChannelId = video.ChannelId,
            ThumbnailUrl = video.ThumbnailUrl,
            DurationTicks = video.Duration?.Ticks,
            VideoUrl = video.VideoUrl,
            TimestampSeconds = safeSeconds,
            Label = cleanLabel,
            CreatedUtc = DateTime.UtcNow
        };

        await _connection.InsertAsync(row).ConfigureAwait(false);
        return row;
    }

    public async Task DeleteBookmarkAsync(int bookmarkId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _connection.DeleteAsync<StudyTimestampBookmark>(bookmarkId).ConfigureAwait(false);
    }

    public async Task<bool> HasBookmarksForVideoAsync(string videoId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return false;
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        int count = await _connection.Table<StudyTimestampBookmark>()
            .Where(b => b.VideoId == videoId)
            .CountAsync()
            .ConfigureAwait(false);
        return count > 0;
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

            await _connection.CreateTableAsync<StudyTimestampBookmark>().ConfigureAwait(false);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public void Dispose() => _initLock.Dispose();
}
