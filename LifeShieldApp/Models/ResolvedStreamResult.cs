namespace LifeShieldApp.Models;

/// <summary>
/// Result of resolving a direct native media stream without ads or webviews.
/// </summary>
public sealed record ResolvedStreamResult(
    bool Success,
    string VideoId,
    string Title,
    string ChannelName,
    string ThumbnailUrl,
    string? StreamUrl,
    string QualityLabel,
    bool IsAudioOnly,
    TimeSpan? Duration,
    string? ErrorMessage)
{
    public static ResolvedStreamResult Succeeded(
        StudyVideoItem video,
        string streamUrl,
        string qualityLabel,
        bool isAudioOnly) =>
        new(
            Success: true,
            VideoId: video.VideoId,
            Title: video.Title,
            ChannelName: video.ChannelName,
            ThumbnailUrl: video.ThumbnailUrl,
            StreamUrl: streamUrl,
            QualityLabel: qualityLabel,
            IsAudioOnly: isAudioOnly,
            Duration: video.Duration,
            ErrorMessage: null);

    public static ResolvedStreamResult Failed(StudyVideoItem video, string errorMessage) =>
        new(
            Success: false,
            VideoId: video.VideoId,
            Title: video.Title,
            ChannelName: video.ChannelName,
            ThumbnailUrl: video.ThumbnailUrl,
            StreamUrl: null,
            QualityLabel: string.Empty,
            IsAudioOnly: false,
            Duration: video.Duration,
            ErrorMessage: errorMessage);
}
