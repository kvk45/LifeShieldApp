using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using LifeShieldApp.Platforms.Android;
using LifeShieldApp.Services;
using LifeShieldApp.Utilities;

namespace LifeShieldApp;

[Activity(
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
[IntentFilter(
    new[] { Intent.ActionSend },
    Categories = new[] { Intent.CategoryDefault },
    DataMimeType = "text/plain")]
public class MainActivity : MauiAppCompatActivity
{
    private static int _androidHandlersAttached;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        EnsureGlobalAndroidExceptionHandler();
        VolumeControlStream = global::Android.Media.Stream.Music;
        TryHandleStudyNotificationIntent(Intent);
        TryHandleExternalShareIntent(Intent);
    }

    private static void EnsureGlobalAndroidExceptionHandler()
    {
        if (Interlocked.Exchange(ref _androidHandlersAttached, 1) != 0)
        {
            return;
        }

        global::Android.Runtime.AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
        {
            System.Diagnostics.Debug.WriteLine($"[LifeShieldApp.Android] UnhandledExceptionRaiser: {e.Exception}");
            if (e.Exception is global::System.OperationCanceledException or global::Android.OS.OperationCanceledException or TimeoutException or ObjectDisposedException or System.IO.IOException)
            {
                e.Handled = true;
            }
        };
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        TryHandleStudyNotificationIntent(intent);
        TryHandleExternalShareIntent(intent);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == AndroidVpnTunnelManager.VpnConsentRequestCode)
        {
            AndroidVpnTunnelManager.OnVpnActivityResult(resultCode);
        }
    }

    private static void TryHandleExternalShareIntent(Intent? intent)
    {
        if (intent?.Action != Intent.ActionSend || !string.Equals(intent.Type, "text/plain", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Reject file:// or content:// ExtraStream IPC payloads cleanly.
        if (intent.HasExtra(Intent.ExtraStream))
        {
            return;
        }

        string? sharedText = intent.GetStringExtra(Intent.ExtraText);
        if (string.IsNullOrWhiteSpace(sharedText))
        {
            return;
        }

        string? sanitizedUrl = MediaFormatters.ExtractFirstHttpUrl(sharedText);
        if (string.IsNullOrWhiteSpace(sanitizedUrl))
        {
            return;
        }

        PendingExternalShareCoordinator.EnqueueAndNavigate(sanitizedUrl);
    }

    private static void TryHandleStudyNotificationIntent(Intent? intent)
    {
        string? videoId = intent?.GetStringExtra(AndroidStudyNotifier.ExtraVideoId);
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return;
        }

        string? title = intent?.GetStringExtra(AndroidStudyNotifier.ExtraVideoTitle);
        string? channel = intent?.GetStringExtra(AndroidStudyNotifier.ExtraChannelName);
        string? thumb = intent?.GetStringExtra(AndroidStudyNotifier.ExtraThumbnailUrl);

        var notificationService = IPlatformApplication.Current?.Services.GetService<IStudyNotificationService>();
        if (notificationService is not null)
        {
            _ = notificationService.HandleNotificationTapByIdAsync(videoId, title, channel, thumb);
        }
    }
}
