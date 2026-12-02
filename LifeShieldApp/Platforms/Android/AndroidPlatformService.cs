using Android.App.Admin;
using Android.Content;
using LifeShieldApp.Platforms.Android.Receivers;
using LifeShieldApp.Platforms.Android.Services;
using LifeShieldApp.Services;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Platforms.Android;

public sealed class AndroidPlatformService : IPlatformService
{
    private readonly ILogger<AndroidPlatformService> _logger;

    public AndroidPlatformService(ILogger<AndroidPlatformService> logger)
    {
        _logger = logger;
    }

    public string PlatformName => "Android";

    public bool SupportsVpnFirewall => true;

    public bool SupportsAppLocker => true;

    public bool SupportsDeviceAdmin => true;

    public bool IsAppLockerEnabled =>
        AppShieldAccessibilityService.IsAccessibilityEnabled(global::Android.App.Application.Context);

    public bool IsDeviceAdminEnabled =>
        LifeShieldAdminReceiver.IsAdminActive(global::Android.App.Application.Context);

    public string GetAppLockerStatusSummary() => IsAppLockerEnabled
        ? "ACTIVE (Protecting Play Store, Social Media & Browsers)"
        : "INACTIVE — Enable 'LifeShield Parental App Locker' in Accessibility";

    public string GetDeviceAdminStatusSummary() => IsDeviceAdminEnabled
        ? "ACTIVE (Protected against unprivileged uninstall)"
        : "INACTIVE — Grant Device Admin for uninstall protection";

    public async Task<bool> OpenAppLockerSettingsAsync()
    {
        try
        {
            return await MainThread.InvokeOnMainThreadAsync(() =>
            {
                var activity = Platform.CurrentActivity;
                if (activity is null)
                {
                    return false;
                }

                var intent = new Intent(global::Android.Provider.Settings.ActionAccessibilitySettings);
                activity.StartActivity(intent);
                return true;
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to open Android Accessibility settings.");
            return false;
        }
    }

    public async Task<bool> RequestDeviceAdminAsync()
    {
        try
        {
            return await MainThread.InvokeOnMainThreadAsync(() =>
            {
                var activity = Platform.CurrentActivity;
                if (activity is null)
                {
                    return false;
                }

                var component = LifeShieldAdminReceiver.GetComponentName(activity);
                var intent = new Intent(DevicePolicyManager.ActionAddDeviceAdmin);
                intent.PutExtra(DevicePolicyManager.ExtraDeviceAdmin, component);
                intent.PutExtra(
                    DevicePolicyManager.ExtraAddExplanation,
                    "Protects LifeShield Parental Controls from unprivileged uninstalls or sideload tampering.");
                activity.StartActivity(intent);
                return true;
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to open Android Device Admin request.");
            return false;
        }
    }
}
