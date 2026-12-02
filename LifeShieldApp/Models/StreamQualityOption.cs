using YoutubeExplode.Videos.Streams;

namespace LifeShieldApp.Models;

/// <summary>
/// Represents a selectable video resolution or audio-only bitrate tier extracted from YoutubeExplode or WebUrlStreamExtractor.
/// </summary>
public sealed record StreamQualityOption(
    string Id,
    string Label,
    StreamQualityCategory Category,
    int MaxHeight,
    int BitrateKbps,
    string StreamUrl,
    string ContainerName,
    bool HasAudio,
    long SizeBytes = 0,
    IStreamInfo? StreamInfo = null,
    bool IsUpscaled = false,
    string? RequiredUserAgent = null)
{
    public string SizeDisplay => SizeBytes switch
    {
        <= 0 => "Stream",
        < 1024 * 1024 => $"{SizeBytes / 1024.0:0.0} KB",
        < 1024L * 1024 * 1024 => $"{SizeBytes / (1024.0 * 1024.0):0.0} MB",
        _ => $"{SizeBytes / (1024.0 * 1024.0 * 1024.0):0.00} GB"
    };

    public string FormatAndSizeDisplay =>
        $"{ContainerName.ToUpperInvariant()} • {BitrateKbps} kbps • {SizeDisplay}";
}

/// <summary>
/// Dynamic set of resolved video resolutions (144p..4K) and audio-only tiers (~48kbps..160kbps+) for a video.
/// </summary>
public sealed record ResolvedMediaOptions(
    bool Success,
    StudyVideoItem Video,
    IReadOnlyList<StreamQualityOption> VideoQualities,
    IReadOnlyList<StreamQualityOption> AudioQualities,
    StreamQualityOption? DefaultVideoQuality,
    StreamQualityOption? DefaultAudioQuality,
    string? ErrorMessage,
    IReadOnlyList<StreamQualityOption>? DownloadVideoQualities = null)
{
    public IReadOnlyList<StreamQualityOption> AllDownloadVideoQualities =>
        DownloadVideoQualities ?? VideoQualities;

    public static ResolvedMediaOptions Failed(StudyVideoItem video, string errorMessage) =>
        new(
            Success: false,
            Video: video,
            VideoQualities: [],
            AudioQualities: [],
            DefaultVideoQuality: null,
            DefaultAudioQuality: null,
            ErrorMessage: errorMessage,
            DownloadVideoQualities: []);
}
