using SQLite;

namespace LifeShieldApp.Data;

/// <summary>
/// Persists user-defined timestamp bookmarks (hours:minutes:seconds + optional topic label)
/// for long-duration lectures inside lifeshield_study.db3.
/// </summary>
[Table("StudyTimestampBookmarks")]
public sealed class StudyTimestampBookmark
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    [Indexed]
    [MaxLength(32)]
    public string VideoId { get; set; } = string.Empty;

    [MaxLength(300)]
    public string Title { get; set; } = string.Empty;

    [MaxLength(160)]
    public string ChannelName { get; set; } = string.Empty;

    [MaxLength(64)]
    public string ChannelId { get; set; } = string.Empty;

    [MaxLength(512)]
    public string ThumbnailUrl { get; set; } = string.Empty;

    public long? DurationTicks { get; set; }

    [MaxLength(256)]
    public string VideoUrl { get; set; } = string.Empty;

    public double TimestampSeconds { get; set; }

    [MaxLength(160)]
    public string Label { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    [Ignore]
    public string TimestampDisplay => FormatTimestamp(TimeSpan.FromSeconds(Math.Max(0, TimestampSeconds)));

    [Ignore]
    public bool HasLabel => !string.IsNullOrWhiteSpace(Label);

    [Ignore]
    public string DisplayLabel => string.IsNullOrWhiteSpace(Label)
        ? "Saved Timestamp"
        : Label.Trim();

    [Ignore]
    public string TimestampBadgeText => string.IsNullOrWhiteSpace(Label)
        ? $"⏱ {TimestampDisplay}"
        : $"⏱ {TimestampDisplay} • {Label.Trim()}";

    public StudyVideoItem ToStudyVideoItem() =>
        new(
            VideoId: VideoId,
            Title: Title,
            ChannelName: ChannelName,
            ChannelId: ChannelId,
            ThumbnailUrl: ThumbnailUrl,
            Duration: DurationTicks is > 0 ? TimeSpan.FromTicks(DurationTicks.Value) : null,
            UploadedAt: CreatedUtc,
            VideoUrl: string.IsNullOrWhiteSpace(VideoUrl)
                ? $"https://www.youtube.com/watch?v={VideoId}"
                : VideoUrl);

    public static string FormatTimestamp(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero)
        {
            ts = TimeSpan.Zero;
        }

        int totalHours = (int)ts.TotalHours;
        return $"{totalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}
