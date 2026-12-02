using Android.App;
using Android.Content;
using AndroidX.Core.App;
using LifeShieldApp.Models;
using LifeShieldApp.Services;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Platforms.Android;

/// <summary>
/// Dispatches high-priority Android local notifications (lifeshield_study_alerts)
/// with deep-link intent extras targeting StudyPlayerPage.
/// </summary>
public sealed class AndroidStudyNotifier : ILocalStudyNotifier
{
    public const string ChannelId = "lifeshield_study_alerts";
    public const string ExtraVideoId = "lifeshield_study_video_id";
    public const string ExtraVideoTitle = "lifeshield_study_video_title";
    public const string ExtraChannelName = "lifeshield_study_channel_name";
    public const string ExtraThumbnailUrl = "lifeshield_study_thumb_url";

    private readonly ILogger<AndroidStudyNotifier> _logger;
    private int _nextNotificationId = 5100;

    public AndroidStudyNotifier(ILogger<AndroidStudyNotifier> logger)
    {
        _logger = logger;
    }

    public Task EnsureRegisteredAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return Task.CompletedTask;
        }

        var context = global::Android.App.Application.Context;
        if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
        {
            return Task.CompletedTask;
        }

        if (manager.GetNotificationChannel(ChannelId) is null)
        {
            var channel = new NotificationChannel(
                ChannelId,
                "New Study Uploads",
                NotificationImportance.High)
            {
                Description = "Alerts when followed educational channels upload new lectures."
            };
            manager.CreateNotificationChannel(channel);
        }

        return Task.CompletedTask;
    }

    public async Task ShowNewUploadNotificationAsync(StudyVideoItem video, CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureRegisteredAsync(cancellationToken).ConfigureAwait(false);
            var context = global::Android.App.Application.Context;

            if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
            {
                return;
            }

            var tapIntent = new Intent(context, typeof(MainActivity));
            tapIntent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
            tapIntent.PutExtra(ExtraVideoId, video.VideoId);
            tapIntent.PutExtra(ExtraVideoTitle, video.Title);
            tapIntent.PutExtra(ExtraChannelName, video.ChannelName);
            tapIntent.PutExtra(ExtraThumbnailUrl, video.ThumbnailUrl);

            int notifId = Interlocked.Increment(ref _nextNotificationId);
            var pendingIntent = PendingIntent.GetActivity(
                context,
                notifId,
                tapIntent,
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

            var builder = new NotificationCompat.Builder(context, ChannelId);
            builder.SetContentTitle($"New lecture from {video.ChannelName}");
            builder.SetContentText(video.Title);
            builder.SetSmallIcon(global::Android.Resource.Drawable.IcMediaPlay);
            builder.SetPriority((int)NotificationPriority.High);
            builder.SetAutoCancel(true);

            if (pendingIntent is not null)
            {
                builder.SetContentIntent(pendingIntent);
            }

            var notification = builder.Build();
            if (notification is not null)
            {
                manager.Notify(notifId, notification);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to display Android upload alert for {VideoId}", video.VideoId);
        }
    }
}
