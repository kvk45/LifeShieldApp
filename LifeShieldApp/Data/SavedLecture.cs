using SQLite;

namespace LifeShieldApp.Data;

/// <summary>
/// Persists offline-saved study bookmarks and lecture watch history in lifeshield_study.db3.
/// </summary>
[Table("SavedLectures")]
public sealed class SavedLecture
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    [Indexed(Unique = true)]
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

    public bool IsBookmarked { get; set; }

    public double LastWatchedPositionSeconds { get; set; }

    public DateTime? LastWatchedUtc { get; set; }

    public DateTime SavedUtc { get; set; } = DateTime.UtcNow;

    public StudyVideoItem ToStudyVideoItem() =>
        new(
            VideoId: VideoId,
            Title: Title,
            ChannelName: ChannelName,
            ChannelId: ChannelId,
            ThumbnailUrl: ThumbnailUrl,
            Duration: DurationTicks is > 0 ? TimeSpan.FromTicks(DurationTicks.Value) : null,
            UploadedAt: LastWatchedUtc ?? SavedUtc,
            VideoUrl: string.IsNullOrWhiteSpace(VideoUrl)
                ? $"https://www.youtube.com/watch?v={VideoId}"
                : VideoUrl);
}
