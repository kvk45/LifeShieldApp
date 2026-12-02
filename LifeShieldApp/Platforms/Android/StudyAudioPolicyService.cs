using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using LifeShieldApp.Models;
using LifeShieldApp.Services;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Platforms.Android;

/// <summary>
/// Configures Android background audio policy: runtime notification permission for the
/// foreground media service and a bounded partial WakeLock to survive Doze while locked.
/// </summary>
public sealed class StudyAudioPolicyService : IBackgroundAudioPolicyService, IDisposable
{
    private const string WakeLockTag = "LifeShieldApp:StudyAudioWakeLock";
    private const string NotificationChannelId = "lifeshield_study_audio";
    private static readonly long MaxWakeLockTimeoutMs = (long)TimeSpan.FromHours(4).TotalMilliseconds;

    private readonly ILogger<StudyAudioPolicyService> _logger;
    private readonly object _lock = new();
    private PowerManager.WakeLock? _wakeLock;
    private AudioFocusRequestClass? _audioFocusRequest;
    private bool _policyConfigured;

    public StudyAudioPolicyService(ILogger<StudyAudioPolicyService> logger)
    {
        _logger = logger;
    }

    public async Task EnsurePolicyConfiguredAsync(CancellationToken cancellationToken = default)
    {
        if (_policyConfigured)
        {
            return;
        }

        try
        {
            EnsurePlaybackNotificationChannel();

            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                var context = global::Android.App.Application.Context;
                if (ContextCompat.CheckSelfPermission(context, Manifest.Permission.PostNotifications) != Permission.Granted)
                {
                    await MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        if (OperatingSystem.IsAndroidVersionAtLeast(33))
                        {
                            var activity = Platform.CurrentActivity;
                            if (activity is not null)
                            {
                                ActivityCompat.RequestPermissions(
                                    activity,
                                    [Manifest.Permission.PostNotifications],
                                    4101);
                            }
                        }
                    }).ConfigureAwait(false);
                }
            }

            _policyConfigured = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Android background audio policy setup encountered a non-fatal error.");
        }
    }

    public void SetPlaybackActive(bool isPlaying, StudyVideoItem? currentVideo = null)
    {
        lock (_lock)
        {
            try
            {
                if (isPlaying)
                {
                    if (_wakeLock is null)
                    {
                        var powerManager = global::Android.App.Application.Context.GetSystemService(Context.PowerService) as PowerManager;
                        if (powerManager is not null)
                        {
                            _wakeLock = powerManager.NewWakeLock(WakeLockFlags.Partial, WakeLockTag);
                            if (_wakeLock is not null)
                            {
                                _wakeLock.SetReferenceCounted(false);
                            }
                        }
                    }

                    if (_wakeLock is not null && !_wakeLock.IsHeld)
                    {
                        _wakeLock.Acquire(MaxWakeLockTimeoutMs);
                    }

                    RequestMediaAudioFocus();
                }
                else
                {
                    if (_wakeLock is not null && _wakeLock.IsHeld)
                    {
                        _wakeLock.Release();
                    }

                    AbandonMediaAudioFocus();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to toggle Android partial WakeLock.");
            }
        }
    }

    private static void EnsurePlaybackNotificationChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }

        var context = global::Android.App.Application.Context;
        if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
        {
            return;
        }

        if (manager.GetNotificationChannel(NotificationChannelId) is not null)
        {
            return;
        }

        var channel = new NotificationChannel(
            NotificationChannelId,
            "Study Audio Playback",
            NotificationImportance.Low)
        {
            Description = "Keeps ad-free study lectures playing when the screen is locked."
        };
        channel.SetSound(null, null);
        manager.CreateNotificationChannel(channel);
    }

    private void RequestMediaAudioFocus()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }

        if (global::Android.App.Application.Context.GetSystemService(Context.AudioService) is not AudioManager audioManager)
        {
            return;
        }

        if (_audioFocusRequest is null)
        {
            var attrs = new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.Media)!
                .SetContentType(AudioContentType.Movie)!
                .Build();

            _audioFocusRequest = new AudioFocusRequestClass.Builder(AudioFocus.Gain)
                .SetAudioAttributes(attrs!)!
                .SetAcceptsDelayedFocusGain(true)!
                .Build();
        }

        if (_audioFocusRequest is not null)
        {
            audioManager.RequestAudioFocus(_audioFocusRequest);
        }

        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(23))
            {
                audioManager.AdjustStreamVolume(global::Android.Media.Stream.Music, Adjust.Unmute, VolumeNotificationFlags.RemoveSoundAndVibrate);
            }
        }
        catch
        {
            // Ignore devices where stream unmute adjustment is restricted.
        }
    }

    private void AbandonMediaAudioFocus()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26) || _audioFocusRequest is null)
        {
            return;
        }

        if (global::Android.App.Application.Context.GetSystemService(Context.AudioService) is AudioManager audioManager)
        {
            audioManager.AbandonAudioFocusRequest(_audioFocusRequest);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            AbandonMediaAudioFocus();
            _audioFocusRequest?.Dispose();
            _audioFocusRequest = null;

            if (_wakeLock is not null)
            {
                try
                {
                    if (_wakeLock.IsHeld)
                    {
                        _wakeLock.Release();
                    }

                    _wakeLock.Dispose();
                }
                catch
                {
                    // Best-effort cleanup on shutdown.
                }
                finally
                {
                    _wakeLock = null;
                }
            }
        }
    }
}
