using SQLite;

namespace LifeShieldApp.Data;

/// <summary>
/// Isolated subject folder (e.g. Polity, History, General) scoped strictly by Origin and MediaType.
/// </summary>
[Table("StudyFolders")]
public sealed class StudyFolder
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    [Indexed]
    [MaxLength(100)]
    public string Name { get; set; } = "General";

    [Indexed]
    public DownloadMediaType MediaType { get; set; }

    [Indexed]
    public DownloadSourceOrigin Origin { get; set; } = DownloadSourceOrigin.YouTubeLecture;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Persisted downloaded lecture or web stream record tracking origin, physical path, folder, and Public vs Vault visibility.
/// </summary>
[Table("DownloadedMediaItems")]
public sealed class DownloadedMediaItem
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    [Indexed]
    [MaxLength(64)]
    public string VideoId { get; set; } = string.Empty;

    [MaxLength(300)]
    public string Title { get; set; } = string.Empty;

    [MaxLength(160)]
    public string ChannelName { get; set; } = string.Empty;

    [MaxLength(512)]
    public string ThumbnailUrl { get; set; } = string.Empty;

    [MaxLength(1024)]
    public string SourceUrl { get; set; } = string.Empty;

    public long? DurationTicks { get; set; }

    [Indexed]
    public DownloadMediaType MediaType { get; set; }

    [Indexed]
    public DownloadSourceOrigin Origin { get; set; } = DownloadSourceOrigin.YouTubeLecture;

    [MaxLength(80)]
    public string QualityLabel { get; set; } = string.Empty;

    [MaxLength(20)]
    public string ContainerName { get; set; } = "mp4";

    public long FileSizeBytes { get; set; }

    [Indexed]
    [MaxLength(100)]
    public string FolderName { get; set; } = "General";

    [MaxLength(1024)]
    public string FilePath { get; set; } = string.Empty;

    public bool IsPublicStorage { get; set; }

    public DateTime DownloadedUtc { get; set; } = DateTime.UtcNow;

    [Ignore]
    public string SizeDisplay => FileSizeBytes switch
    {
        <= 0 => "Unknown size",
        < 1024 * 1024 => $"{FileSizeBytes / 1024.0:0.0} KB",
        < 1024L * 1024 * 1024 => $"{FileSizeBytes / (1024.0 * 1024.0):0.0} MB",
        _ => $"{FileSizeBytes / (1024.0 * 1024.0 * 1024.0):0.00} GB"
    };

    [Ignore]
    public string VisibilityBadge => IsPublicStorage ? "Public Gallery / Files" : "Private Vault";

    [Ignore]
    public string MetadataLine => $"{ChannelName} • {QualityLabel} • {SizeDisplay}";

    public StudyVideoItem ToStudyVideoItem() =>
        new(
            VideoId: VideoId,
            Title: Title,
            ChannelName: ChannelName,
            ChannelId: string.Empty,
            ThumbnailUrl: ThumbnailUrl,
            Duration: DurationTicks is > 0 ? TimeSpan.FromTicks(DurationTicks.Value) : null,
            UploadedAt: DownloadedUtc,
            VideoUrl: string.IsNullOrWhiteSpace(SourceUrl)
                ? $"https://www.youtube.com/watch?v={VideoId}"
                : SourceUrl);
}
