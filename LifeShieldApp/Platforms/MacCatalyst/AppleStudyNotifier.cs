using Foundation;
using LifeShieldApp.Models;
using LifeShieldApp.Services;
using Microsoft.Extensions.Logging;
using UserNotifications;

namespace LifeShieldApp.Platforms.MacCatalyst;

/// <summary>
/// Dispatches Mac Catalyst UNUserNotificationCenter local alerts for new educational uploads.
/// </summary>
public sealed class AppleStudyNotifier : ILocalStudyNotifier
{
    private readonly ILogger<AppleStudyNotifier> _logger;
    private bool _authorized;

    public AppleStudyNotifier(ILogger<AppleStudyNotifier> logger)
    {
        _logger = logger;
    }

    public async Task EnsureRegisteredAsync(CancellationToken cancellationToken = default)
    {
        if (_authorized)
        {
            return;
        }

        try
        {
            var (granted, _) = await UNUserNotificationCenter.Current
                .RequestAuthorizationAsync(UNAuthorizationOptions.Alert | UNAuthorizationOptions.Sound)
                .ConfigureAwait(false);
            _authorized = granted;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Mac Catalyst notification authorization skipped.");
        }
    }

    public async Task ShowNewUploadNotificationAsync(StudyVideoItem video, CancellationToken cancellationToken = default)
    {
        await EnsureRegisteredAsync(cancellationToken).ConfigureAwait(false);
        if (!_authorized)
        {
            return;
        }

        var content = new UNMutableNotificationContent
        {
            Title = $"New lecture from {video.ChannelName}",
            Body = video.Title,
            Sound = UNNotificationSound.Default,
            UserInfo = NSDictionary.FromObjectAndKey(new NSString(video.VideoId), new NSString("videoId"))
        };

        var trigger = UNTimeIntervalNotificationTrigger.CreateTrigger(1, false);
        var request = UNNotificationRequest.FromIdentifier($"study-{video.VideoId}", content, trigger);
        await UNUserNotificationCenter.Current.AddNotificationRequestAsync(request).ConfigureAwait(false);
    }
}
