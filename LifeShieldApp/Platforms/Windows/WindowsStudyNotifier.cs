using LifeShieldApp.Models;
using LifeShieldApp.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace LifeShieldApp.Platforms.Windows;

/// <summary>
/// Dispatches Windows AppNotifications toasts for newly uploaded lectures
/// and handles toast activation deep-links into StudyPlayerPage.
/// </summary>
public sealed class WindowsStudyNotifier : ILocalStudyNotifier, IDisposable
{
    private readonly ILogger<WindowsStudyNotifier> _logger;
    private bool _registered;

    public WindowsStudyNotifier(ILogger<WindowsStudyNotifier> logger)
    {
        _logger = logger;
    }

    public Task EnsureRegisteredAsync(CancellationToken cancellationToken = default)
    {
        if (_registered)
        {
            return Task.CompletedTask;
        }

        try
        {
            if (AppNotificationManager.IsSupported())
            {
                var manager = AppNotificationManager.Default;
                manager.NotificationInvoked += OnNotificationInvoked;
                manager.Register();
                _registered = true;
            }
        }
        catch (Exception ex)
        {
            // Unpackaged desktop environments without Windows App Notification registration fail gracefully.
            _logger.LogDebug(ex, "Windows AppNotificationManager registration skipped.");
        }

        return Task.CompletedTask;
    }

    public async Task ShowNewUploadNotificationAsync(StudyVideoItem video, CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureRegisteredAsync(cancellationToken).ConfigureAwait(false);
            if (!_registered)
            {
                return;
            }

            var notification = new AppNotificationBuilder()
                .AddText($"New lecture from {video.ChannelName}")
                .AddText(video.Title)
                .AddArgument("videoId", video.VideoId)
                .AddArgument("title", video.Title)
                .AddArgument("channel", video.ChannelName)
                .AddArgument("thumb", video.ThumbnailUrl)
                .BuildNotification();

            AppNotificationManager.Default.Show(notification);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Windows upload toast skipped for {VideoId}", video.VideoId);
        }
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        if (!args.Arguments.TryGetValue("videoId", out var videoId) || string.IsNullOrWhiteSpace(videoId))
        {
            return;
        }

        args.Arguments.TryGetValue("title", out var title);
        args.Arguments.TryGetValue("channel", out var channel);
        args.Arguments.TryGetValue("thumb", out var thumb);

        var notificationService = IPlatformApplication.Current?.Services.GetService<IStudyNotificationService>();
        if (notificationService is not null)
        {
            _ = notificationService.HandleNotificationTapByIdAsync(videoId, title, channel, thumb);
        }
    }

    public void Dispose()
    {
        if (_registered)
        {
            try
            {
                AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
                AppNotificationManager.Default.Unregister();
            }
            catch
            {
                // Ignore cleanup exceptions on shutdown.
            }
        }
    }
}
