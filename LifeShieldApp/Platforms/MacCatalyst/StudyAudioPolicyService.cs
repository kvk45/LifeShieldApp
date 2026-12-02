using AVFoundation;
using LifeShieldApp.Models;
using LifeShieldApp.Services;
using Microsoft.Extensions.Logging;
using UIKit;

namespace LifeShieldApp.Platforms.MacCatalyst;

/// <summary>
/// Configures AVAudioSession with Playback category for Mac Catalyst background study audio.
/// </summary>
public sealed class StudyAudioPolicyService : IBackgroundAudioPolicyService
{
    private readonly ILogger<StudyAudioPolicyService> _logger;
    private bool _configured;

    public StudyAudioPolicyService(ILogger<StudyAudioPolicyService> logger)
    {
        _logger = logger;
    }

    public Task EnsurePolicyConfiguredAsync(CancellationToken cancellationToken = default)
    {
        if (_configured)
        {
            return Task.CompletedTask;
        }

        try
        {
            var session = AVAudioSession.SharedInstance();
            session.SetCategory(AVAudioSessionCategory.Playback);
            session.SetActive(true);
            MainThread.BeginInvokeOnMainThread(() => UIApplication.SharedApplication.BeginReceivingRemoteControlEvents());
            _configured = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to configure Mac Catalyst AVAudioSession for background playback.");
        }

        return Task.CompletedTask;
    }

    public void SetPlaybackActive(bool isPlaying, StudyVideoItem? currentVideo = null)
    {
        try
        {
            var session = AVAudioSession.SharedInstance();
            if (isPlaying)
            {
                session.SetCategory(AVAudioSessionCategory.Playback);
                session.SetActive(true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update Mac Catalyst AVAudioSession active state.");
        }
    }
}
