using SQLite;

namespace LifeShieldApp.Data;

/// <summary>
/// Represents a locally persisted educational YouTube channel subscription in SQLite.
/// </summary>
[Table("SubscribedChannels")]
public sealed class SubscribedChannel
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    /// <summary>
    /// User-supplied or seeded channel identifier (UC... channel ID, @handle, or YouTube channel URL).
    /// </summary>
    [Indexed(Unique = true)]
    [MaxLength(256)]
    public string Identifier { get; set; } = string.Empty;

    /// <summary>
    /// Cached canonical UC... channel identifier once resolved.
    /// </summary>
    [MaxLength(64)]
    public string? ResolvedChannelId { get; set; }

    [MaxLength(160)]
    public string DisplayName { get; set; } = string.Empty;

    [MaxLength(512)]
    public string? ThumbnailUrl { get; set; }

    /// <summary>
    /// Tracks the latest video ID seen by the background upload monitor to trigger alerts on new uploads.
    /// </summary>
    [MaxLength(32)]
    public string? LastSeenVideoId { get; set; }

    public bool IsEnabled { get; set; } = true;

    public NotificationPreference NotificationPreference { get; set; } = NotificationPreference.All;

    public int SortOrder { get; set; }

    public DateTime? LastSyncedUtc { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
