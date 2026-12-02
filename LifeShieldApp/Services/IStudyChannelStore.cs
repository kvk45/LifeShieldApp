using LifeShieldApp.Models;

namespace LifeShieldApp.Services;

/// <summary>
/// Persistence abstraction for followed educational channels, bookmarks, and study history in SQLite.
/// </summary>
public interface IStudyChannelStore
{
    Task<IReadOnlyList<SubscribedChannel>> GetAllChannelsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscribedChannel>> GetEnabledChannelsAsync(CancellationToken cancellationToken = default);

    Task<SubscribedChannel> UpsertChannelAsync(SubscribedChannel channel, CancellationToken cancellationToken = default);

    Task SetChannelEnabledAsync(int channelId, bool isEnabled, CancellationToken cancellationToken = default);

    Task UpdateResolvedMetadataAsync(
        int channelId,
        string resolvedChannelId,
        string displayName,
        string? thumbnailUrl,
        CancellationToken cancellationToken = default);

    Task UpdateLastSeenVideoIdAsync(int channelId, string videoId, CancellationToken cancellationToken = default);

    Task<SubscribedChannel?> GetChannelByChannelIdAsync(string channelIdOrIdentifier, CancellationToken cancellationToken = default);

    Task<SubscribedChannel> SubscribeChannelAsync(
        string channelId,
        string displayName,
        string? handleOrIdentifier = null,
        string? thumbnailUrl = null,
        NotificationPreference notificationPreference = NotificationPreference.All,
        CancellationToken cancellationToken = default);

    Task UpdateNotificationPreferenceAsync(
        string channelIdOrIdentifier,
        NotificationPreference notificationPreference,
        CancellationToken cancellationToken = default);

    Task UnsubscribeByChannelIdAsync(string channelIdOrIdentifier, CancellationToken cancellationToken = default);

    Task DeleteChannelAsync(int channelId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SavedLecture>> GetBookmarksAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SavedLecture>> GetWatchHistoryAsync(int limit = 50, CancellationToken cancellationToken = default);

    Task<bool> IsBookmarkedAsync(string videoId, CancellationToken cancellationToken = default);

    Task<bool> ToggleBookmarkAsync(StudyVideoItem video, CancellationToken cancellationToken = default);

    Task RecordWatchProgressAsync(StudyVideoItem video, double positionSeconds, CancellationToken cancellationToken = default);

    Task RemoveBookmarkAsync(string videoId, CancellationToken cancellationToken = default);
}
