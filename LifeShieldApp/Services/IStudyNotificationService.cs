using LifeShieldApp.Models;

namespace LifeShieldApp.Services;

/// <summary>
/// Platform-specific local notification dispatcher for new educational channel uploads.
/// </summary>
public interface ILocalStudyNotifier
{
    Task EnsureRegisteredAsync(CancellationToken cancellationToken = default);

    Task ShowNewUploadNotificationAsync(StudyVideoItem video, CancellationToken cancellationToken = default);
}

/// <summary>
/// Periodic background upload monitor that detects new lessons on subscribed channels
/// and deep-links notification taps directly into StudyPlayerPage.
/// </summary>
public interface IStudyNotificationService
{
    bool IsMonitoring { get; }

    Task StartMonitoringAsync(CancellationToken cancellationToken = default);

    void StopMonitoring();

    Task<int> CheckForNewUploadsOnceAsync(CancellationToken cancellationToken = default);

    Task HandleNotificationTapAsync(StudyVideoItem video);

    Task HandleNotificationTapByIdAsync(
        string videoId,
        string? title = null,
        string? channelName = null,
        string? thumbnailUrl = null);
}
