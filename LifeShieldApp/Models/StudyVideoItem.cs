namespace LifeShieldApp.Models;

/// <summary>
/// Immutable UI representation of an ad-free educational or subscribed YouTube video item.
/// </summary>
public sealed record StudyVideoItem(
    string VideoId,
    string Title,
    string ChannelName,
    string ChannelId,
    string ThumbnailUrl,
    TimeSpan? Duration,
    DateTimeOffset? UploadedAt,
    string VideoUrl,
    string? ChannelAvatarUrl = null,
    string? PublishedText = null)
{
    public string DurationDisplay => FormatDuration(Duration);

    public string SubtitleDisplay => !string.IsNullOrWhiteSpace(PublishedText)
        ? $"{ChannelName} • {PublishedText}"
        : $"{ChannelName} • {DurationDisplay}";

    public string MetadataDisplay => !string.IsNullOrWhiteSpace(PublishedText)
        ? (Duration is { TotalSeconds: > 0 } ? $"{PublishedText} • {DurationDisplay}" : PublishedText)
        : $"Duration • {DurationDisplay}";

    public string ChannelInitial => string.IsNullOrWhiteSpace(ChannelName)
        ? "L"
        : char.ToUpperInvariant(ChannelName.Trim()[0]).ToString();

    public bool HasChannelAvatar => !string.IsNullOrWhiteSpace(ChannelAvatarUrl);

    private static string FormatDuration(TimeSpan? duration)
    {
        if (duration is null || duration.Value <= TimeSpan.Zero)
        {
            return "Live";
        }

        var d = duration.Value;
        return d.TotalHours >= 1
            ? $"{(int)d.TotalHours}:{d.Minutes:D2}:{d.Seconds:D2}"
            : $"{d.Minutes}:{d.Seconds:D2}";
    }
}
