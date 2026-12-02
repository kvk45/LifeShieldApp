using LifeShieldApp.Models;
using LifeShieldApp.Services;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Platforms.Windows;

/// <summary>
/// Coordinates Windows SystemMediaTransportControls (SMTC) lifecycle alongside MediaElement's
/// underlying Windows.Media.Playback.MediaPlayer SMTC metadata pipeline.
/// </summary>
public sealed class StudyAudioPolicyService : IBackgroundAudioPolicyService
{
    private readonly ILogger<StudyAudioPolicyService> _logger;

    public StudyAudioPolicyService(ILogger<StudyAudioPolicyService> logger)
    {
        _logger = logger;
    }

    public Task EnsurePolicyConfiguredAsync(CancellationToken cancellationToken = default)
    {
        // MediaElement on Windows (CommunityToolkit.Maui.MediaElement v12) binds directly to
        // Windows.Media.Playback.MediaPlayer.SystemMediaTransportControls when MetadataTitle/Artist/ArtworkUrl are set.
        _logger.LogDebug("Windows SMTC background media transport policy initialized.");
        return Task.CompletedTask;
    }

    public void SetPlaybackActive(bool isPlaying, StudyVideoItem? currentVideo = null)
    {
        // Metadata synchronization is handled through MediaElement's SMTC Metadata properties
        // on the active MediaPlayer instance (safe for unpackaged WinUI 3 desktop apps).
        if (isPlaying && currentVideo is not null)
        {
            _logger.LogDebug("Windows SMTC active for study video: {Title}", currentVideo.Title);
        }
    }
}
