using LifeShieldApp.Models;
using SQLite;

namespace LifeShieldApp.Data;

/// <summary>
/// Offline-first SQLite repository for followed educational channels, bookmarks, and lecture watch history.
/// </summary>
public sealed class SqliteStudyChannelStore : IStudyChannelStore, IDisposable
{
    private const string DatabaseFileName = "lifeshield_study.db3";
    private const int MaxWatchHistoryRows = 200;

    private readonly SQLiteAsyncConnection _connection;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    private static readonly (string Identifier, string DisplayName, string ResolvedId)[] DefaultEducationalChannels =
    [
        ("@khanacademy", "Khan Academy", "UC4a-Gbdw7vOaccHmFo40b9g"),
        ("@3blue1brown", "3Blue1Brown", "UCYO_jab_esuFRV4b17AJtAw"),
        ("@mitocw", "MIT OpenCourseWare", "UCEBb1b_L6zDS3xTUrIALZOw"),
        ("@crashcourse", "CrashCourse", "UCX6b17PVsYBQ0ip5gyeme-Q"),
        ("@freecodecamp", "freeCodeCamp.org", "UC8butISFwT-Wl7EV0hUK0BQ")
    ];

    public SqliteStudyChannelStore()
        : this(Path.Combine(FileSystem.AppDataDirectory, DatabaseFileName))
    {
    }

    public SqliteStudyChannelStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connection = new SQLiteAsyncConnection(
            databasePath,
            SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache);
    }

    public async Task<IReadOnlyList<SubscribedChannel>> GetAllChannelsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _connection.Table<SubscribedChannel>()
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Id)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SubscribedChannel>> GetEnabledChannelsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _connection.Table<SubscribedChannel>()
            .Where(c => c.IsEnabled)
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Id)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<SubscribedChannel> UpsertChannelAsync(SubscribedChannel channel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(channel.Identifier);

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var normalizedIdentifier = channel.Identifier.Trim();
        var existing = await _connection.Table<SubscribedChannel>()
            .Where(c => c.Identifier == normalizedIdentifier)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);

        if (existing is not null)
        {
            existing.DisplayName = string.IsNullOrWhiteSpace(channel.DisplayName) ? existing.DisplayName : channel.DisplayName.Trim();
            existing.ResolvedChannelId = channel.ResolvedChannelId ?? existing.ResolvedChannelId;
            existing.ThumbnailUrl = channel.ThumbnailUrl ?? existing.ThumbnailUrl;
            existing.IsEnabled = channel.IsEnabled;
            existing.NotificationPreference = channel.NotificationPreference;
            await _connection.UpdateAsync(existing).ConfigureAwait(false);
            return existing;
        }

        var currentCount = await _connection.Table<SubscribedChannel>().CountAsync().ConfigureAwait(false);
        var entity = new SubscribedChannel
        {
            Identifier = normalizedIdentifier,
            ResolvedChannelId = channel.ResolvedChannelId,
            DisplayName = string.IsNullOrWhiteSpace(channel.DisplayName) ? normalizedIdentifier : channel.DisplayName.Trim(),
            ThumbnailUrl = channel.ThumbnailUrl,
            IsEnabled = channel.IsEnabled,
            NotificationPreference = channel.NotificationPreference,
            SortOrder = currentCount + 1,
            CreatedUtc = DateTime.UtcNow
        };

        await _connection.InsertAsync(entity).ConfigureAwait(false);
        return entity;
    }

    public async Task SetChannelEnabledAsync(int channelId, bool isEnabled, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var existing = await _connection.FindAsync<SubscribedChannel>(channelId).ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }

        existing.IsEnabled = isEnabled;
        await _connection.UpdateAsync(existing).ConfigureAwait(false);
    }

    public async Task UpdateResolvedMetadataAsync(
        int channelId,
        string resolvedChannelId,
        string displayName,
        string? thumbnailUrl,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var existing = await _connection.FindAsync<SubscribedChannel>(channelId).ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }

        existing.ResolvedChannelId = resolvedChannelId;
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            existing.DisplayName = displayName;
        }

        if (!string.IsNullOrWhiteSpace(thumbnailUrl))
        {
            existing.ThumbnailUrl = thumbnailUrl;
        }

        existing.LastSyncedUtc = DateTime.UtcNow;
        await _connection.UpdateAsync(existing).ConfigureAwait(false);
    }

    public async Task UpdateLastSeenVideoIdAsync(int channelId, string videoId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var existing = await _connection.FindAsync<SubscribedChannel>(channelId).ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }

        existing.LastSeenVideoId = videoId;
        existing.LastSyncedUtc = DateTime.UtcNow;
        await _connection.UpdateAsync(existing).ConfigureAwait(false);
    }

    public async Task<SubscribedChannel?> GetChannelByChannelIdAsync(
        string channelIdOrIdentifier,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(channelIdOrIdentifier))
        {
            return null;
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        string key = channelIdOrIdentifier.Trim();

        return await _connection.Table<SubscribedChannel>()
            .Where(c => c.ResolvedChannelId == key || c.Identifier == key)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);
    }

    public async Task<SubscribedChannel> SubscribeChannelAsync(
        string channelId,
        string displayName,
        string? handleOrIdentifier = null,
        string? thumbnailUrl = null,
        NotificationPreference notificationPreference = NotificationPreference.All,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        string cleanId = channelId.Trim();
        string cleanName = string.IsNullOrWhiteSpace(displayName) ? cleanId : displayName.Trim();
        string cleanIdentifier = string.IsNullOrWhiteSpace(handleOrIdentifier) ? cleanId : handleOrIdentifier.Trim();

        var existing = await GetChannelByChannelIdAsync(cleanId, cancellationToken).ConfigureAwait(false)
            ?? await GetChannelByChannelIdAsync(cleanIdentifier, cancellationToken).ConfigureAwait(false);

        if (existing is not null)
        {
            existing.ResolvedChannelId ??= cleanId;
            existing.DisplayName = cleanName;
            existing.ThumbnailUrl = thumbnailUrl ?? existing.ThumbnailUrl;
            existing.IsEnabled = true;
            existing.NotificationPreference = notificationPreference;
            await _connection.UpdateAsync(existing).ConfigureAwait(false);
            return existing;
        }

        var currentCount = await _connection.Table<SubscribedChannel>().CountAsync().ConfigureAwait(false);
        var entity = new SubscribedChannel
        {
            Identifier = cleanIdentifier,
            ResolvedChannelId = cleanId,
            DisplayName = cleanName,
            ThumbnailUrl = thumbnailUrl,
            IsEnabled = true,
            NotificationPreference = notificationPreference,
            SortOrder = currentCount + 1,
            CreatedUtc = DateTime.UtcNow
        };

        await _connection.InsertAsync(entity).ConfigureAwait(false);
        return entity;
    }

    public async Task UpdateNotificationPreferenceAsync(
        string channelIdOrIdentifier,
        NotificationPreference notificationPreference,
        CancellationToken cancellationToken = default)
    {
        var existing = await GetChannelByChannelIdAsync(channelIdOrIdentifier, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }

        existing.NotificationPreference = notificationPreference;
        await _connection.UpdateAsync(existing).ConfigureAwait(false);
    }

    public async Task UnsubscribeByChannelIdAsync(
        string channelIdOrIdentifier,
        CancellationToken cancellationToken = default)
    {
        var existing = await GetChannelByChannelIdAsync(channelIdOrIdentifier, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }

        await _connection.DeleteAsync<SubscribedChannel>(existing.Id).ConfigureAwait(false);
    }

    public async Task DeleteChannelAsync(int channelId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _connection.DeleteAsync<SubscribedChannel>(channelId).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SavedLecture>> GetBookmarksAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _connection.Table<SavedLecture>()
            .Where(l => l.IsBookmarked)
            .OrderByDescending(l => l.SavedUtc)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SavedLecture>> GetWatchHistoryAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _connection.Table<SavedLecture>()
            .Where(l => l.LastWatchedUtc != null)
            .OrderByDescending(l => l.LastWatchedUtc)
            .Take(Math.Clamp(limit, 1, MaxWatchHistoryRows))
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<bool> IsBookmarkedAsync(string videoId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return false;
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var row = await _connection.Table<SavedLecture>()
            .Where(l => l.VideoId == videoId)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);

        return row?.IsBookmarked == true;
    }

    public async Task<bool> ToggleBookmarkAsync(StudyVideoItem video, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var existing = await _connection.Table<SavedLecture>()
            .Where(l => l.VideoId == video.VideoId)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);

        if (existing is not null)
        {
            existing.IsBookmarked = !existing.IsBookmarked;
            if (existing.IsBookmarked)
            {
                existing.SavedUtc = DateTime.UtcNow;
            }

            await _connection.UpdateAsync(existing).ConfigureAwait(false);
            return existing.IsBookmarked;
        }

        var row = new SavedLecture
        {
            VideoId = video.VideoId,
            Title = video.Title,
            ChannelName = video.ChannelName,
            ChannelId = video.ChannelId,
            ThumbnailUrl = video.ThumbnailUrl,
            DurationTicks = video.Duration?.Ticks,
            VideoUrl = video.VideoUrl,
            IsBookmarked = true,
            SavedUtc = DateTime.UtcNow
        };

        await _connection.InsertAsync(row).ConfigureAwait(false);
        return true;
    }

    public async Task RecordWatchProgressAsync(StudyVideoItem video, double positionSeconds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var now = DateTime.UtcNow;
        var existing = await _connection.Table<SavedLecture>()
            .Where(l => l.VideoId == video.VideoId)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);

        if (existing is not null)
        {
            existing.Title = video.Title;
            existing.ChannelName = video.ChannelName;
            existing.ThumbnailUrl = video.ThumbnailUrl;
            existing.LastWatchedPositionSeconds = Math.Max(0, positionSeconds);
            existing.LastWatchedUtc = now;
            await _connection.UpdateAsync(existing).ConfigureAwait(false);
            return;
        }

        var row = new SavedLecture
        {
            VideoId = video.VideoId,
            Title = video.Title,
            ChannelName = video.ChannelName,
            ChannelId = video.ChannelId,
            ThumbnailUrl = video.ThumbnailUrl,
            DurationTicks = video.Duration?.Ticks,
            VideoUrl = video.VideoUrl,
            IsBookmarked = false,
            LastWatchedPositionSeconds = Math.Max(0, positionSeconds),
            LastWatchedUtc = now,
            SavedUtc = now
        };

        await _connection.InsertAsync(row).ConfigureAwait(false);
    }

    public async Task RemoveBookmarkAsync(string videoId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return;
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var existing = await _connection.Table<SavedLecture>()
            .Where(l => l.VideoId == videoId)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);

        if (existing is not null)
        {
            existing.IsBookmarked = false;
            await _connection.UpdateAsync(existing).ConfigureAwait(false);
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

            await _connection.CreateTableAsync<SubscribedChannel>().ConfigureAwait(false);
            await _connection.CreateTableAsync<SavedLecture>().ConfigureAwait(false);

            var count = await _connection.Table<SubscribedChannel>().CountAsync().ConfigureAwait(false);
            if (count == 0)
            {
                var seeded = DefaultEducationalChannels
                    .Select((item, idx) => new SubscribedChannel
                    {
                        Identifier = item.Identifier,
                        DisplayName = item.DisplayName,
                        ResolvedChannelId = item.ResolvedId,
                        IsEnabled = true,
                        SortOrder = idx + 1,
                        CreatedUtc = DateTime.UtcNow
                    })
                    .ToList();

                await _connection.RunInTransactionAsync(conn =>
                {
                    conn.InsertAll(seeded);
                }).ConfigureAwait(false);
            }

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public void Dispose() => _initLock.Dispose();
}
