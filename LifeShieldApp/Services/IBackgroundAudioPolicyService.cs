using LifeShieldApp.Models;

namespace LifeShieldApp.Services;

/// <summary>
/// Platform-specific background audio &amp; lock-screen media policy coordinator.
/// </summary>
public interface IBackgroundAudioPolicyService
{
    /// <summary>
    /// Configures OS-level audio session categories, notification permissions, or transport controls.
    /// </summary>
    Task EnsurePolicyConfiguredAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates active playback state (e.g., partial wake locks on Android, SMTC metadata on Windows, AVAudioSession activation on Apple).
    /// </summary>
    void SetPlaybackActive(bool isPlaying, StudyVideoItem? currentVideo = null);
}
