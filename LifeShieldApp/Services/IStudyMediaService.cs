using LifeShieldApp.Models;

namespace LifeShieldApp.Services;

/// <summary>
/// Abstraction encapsulating all zero-key YouTube channel feed, search, and native stream extraction logic.
/// </summary>
public interface IStudyMediaService
{
    Task<StudyFeedResult> GetSubscribedFeedAsync(int videosPerChannel = 9, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StudyVideoItem>> SearchEducationalVideosAsync(
        string query,
        int maxResults = 25,
        CancellationToken cancellationToken = default);

    Task<SubscribedChannel> ResolveChannelAsync(string identifier, CancellationToken cancellationToken = default);

    Task<ResolvedStreamResult> ResolvePlaybackStreamAsync(
        StudyVideoItem video,
        bool audioOnly = false,
        CancellationToken cancellationToken = default);

    Task<Uri?> GetStreamUriAsync(
        string videoId,
        bool audioOnly = false,
        CancellationToken cancellationToken = default);

    IReadOnlyDictionary<string, string> GetPlaybackHttpHeaders();

    Task<ResolvedMediaOptions> ResolveStreamOptionsAsync(
        StudyVideoItem video,
        CancellationToken cancellationToken = default);

    Task<StudyVideoItem?> GetLatestChannelUploadAsync(
        SubscribedChannel channel,
        CancellationToken cancellationToken = default);

    Task<StudyVideoItem?> GetVideoDetailsAsync(
        string videoId,
        CancellationToken cancellationToken = default);

    Task<StudyChannelItem?> GetChannelDetailHeaderAsync(
        string channelIdOrIdentifier,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StudyVideoItem>> GetChannelUploadsPageAsync(
        string channelIdOrIdentifier,
        int skip,
        int take,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StudyPlaylistItem>> GetChannelPlaylistsAsync(
        string channelIdOrIdentifier,
        string? channelTitle = null,
        int maxPlaylists = 15,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StudyVideoItem>> GetPlaylistVideosAsync(
        string playlistId,
        int maxVideos = 50,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StudyVideoItem>> GetChannelShortsAsync(
        string channelIdOrIdentifier,
        int maxShorts = 20,
        CancellationToken cancellationToken = default);
}
