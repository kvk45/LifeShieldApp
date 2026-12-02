namespace LifeShieldApp.Models;

/// <summary>
/// Rich metadata for a channel header in <see cref="StudyChannelDetailPage"/>.
/// </summary>
public sealed record StudyChannelItem(
    string ChannelId,
    string Title,
    string Handle,
    string SubscriberCountDisplay,
    string? AvatarUrl,
    string? BannerUrl,
    string? Description = null)
{
    public string Initial => string.IsNullOrWhiteSpace(Title)
        ? "L"
        : char.ToUpperInvariant(Title.Trim()[0]).ToString();
}

/// <summary>
/// Represents a YouTube channel playlist card displayed in Tab 1 (Playlists) of the Channel Hub.
/// </summary>
public sealed record StudyPlaylistItem(
    string PlaylistId,
    string Title,
    string ChannelId,
    string ChannelTitle,
    string ThumbnailUrl,
    int VideoCount,
    IReadOnlyList<StudyVideoItem> Videos)
{
    public string VideoCountDisplay => VideoCount == 1 ? "1 lecture" : $"{VideoCount} lectures";
}
