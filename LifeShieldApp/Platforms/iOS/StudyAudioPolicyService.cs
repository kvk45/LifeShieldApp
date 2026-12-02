using AVFoundation;
using LifeShieldApp.Models;
using LifeShieldApp.Services;
using Microsoft.Extensions.Logging;
using UIKit;

namespace LifeShieldApp.Platforms.iOS;

/// <summary>
/// Configures AVAudioSession with Playback category and remote control events for iOS lock-screen study audio.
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
            _logger.LogWarning(ex, "Failed to configure iOS AVAudioSession for background playback.");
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
            _logger.LogWarning(ex, "Failed to update iOS AVAudioSession active state.");
        }
    }
}
