using Android.App;
using Android.App.Admin;
using Android.Content;
using Android.OS;

namespace LifeShieldApp.Platforms.Android.Receivers;

/// <summary>
/// Device Administrator receiver guarding LifeShield against unprivileged uninstalls and sideload tampering.
/// </summary>
[BroadcastReceiver(
    Name = "com.companyname.lifeshieldapp.LifeShieldAdminReceiver",
    Permission = "android.permission.BIND_DEVICE_ADMIN",
    Exported = true)]
[IntentFilter(
[
    "android.app.action.DEVICE_ADMIN_ENABLED",
    "android.app.action.DEVICE_ADMIN_DISABLE_REQUESTED",
    "android.app.action.DEVICE_ADMIN_DISABLED"
])]
[MetaData("android.app.device_admin", Resource = "@xml/device_admin_policies")]
public sealed class LifeShieldAdminReceiver : DeviceAdminReceiver
{
    public static ComponentName GetComponentName(Context context) =>
        new(context, Java.Lang.Class.FromType(typeof(LifeShieldAdminReceiver)));

    public static bool IsAdminActive(Context context)
    {
        if (context.GetSystemService(Context.DevicePolicyService) is not DevicePolicyManager dpm)
        {
            return false;
        }

        return dpm.IsAdminActive(GetComponentName(context));
    }

    public override void OnEnabled(Context context, Intent intent)
    {
        base.OnEnabled(context, intent);
        ApplyDeviceOwnerHardeningIfPermitted(context);
    }

    public override void OnReceive(Context context, Intent intent)
    {
        base.OnReceive(context, intent);

        if (string.Equals(intent?.Action, ActionDeviceAdminDisableRequested, StringComparison.Ordinal))
        {
            bool shieldActive = Preferences.Default.Get(LifeShieldApp.Services.ParentalControlService.ParentalShieldPreferenceKey, false);
            if (shieldActive && GetResultExtras(true) is { } extras)
            {
                extras.PutCharSequence(
                    ExtraDisableWarning,
                    "LifeShield Parental Shield is currently LOCKED. Disabling Device Admin weakens uninstall and APK sideloading protections.");
            }
        }
    }

    public override void OnDisabled(Context context, Intent intent)
    {
        base.OnDisabled(context, intent);
    }

    private static void ApplyDeviceOwnerHardeningIfPermitted(Context context)
    {
        try
        {
            if (context.GetSystemService(Context.DevicePolicyService) is not DevicePolicyManager dpm)
            {
                return;
            }

            var pkg = context.PackageName;
            if (!string.IsNullOrWhiteSpace(pkg) && dpm.IsDeviceOwnerApp(pkg))
            {
                var admin = GetComponentName(context);
                dpm.AddUserRestriction(admin, UserManager.DisallowInstallUnknownSources);
                dpm.SetUninstallBlocked(admin, pkg, true);
            }
        }
        catch
        {
            // Device Owner restrictions apply only when provisioned as Device Owner; standard Device Admin still protects deactivation/uninstall.
        }
    }
}
