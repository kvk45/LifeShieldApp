using System.Collections.Concurrent;
using Android.AccessibilityServices;
using Android.App;
using Android.Content;
using Android.Views.Accessibility;
using LifeShieldApp.Services;

namespace LifeShieldApp.Platforms.Android.Services;

/// <summary>
/// Android AccessibilityService monitoring foreground window changes when Parental Shield is active,
/// locking Play Store, package installers, social media, and web browsers behind Biometric / Master PIN verification.
/// </summary>
[Service(
    Name = "com.companyname.lifeshieldapp.AppShieldAccessibilityService",
    Permission = "android.permission.BIND_ACCESSIBILITY_SERVICE",
    Exported = false,
    Label = "LifeShield Parental App Locker")]
[IntentFilter(["android.accessibilityservice.AccessibilityService"])]
[MetaData("android.accessibilityservice", Resource = "@xml/accessibility_service_config")]
public sealed class AppShieldAccessibilityService : AccessibilityService
{
    public const string CustomRestrictedPackagesPrefKey = "lifeshield_restricted_packages_csv";

    private static readonly string[] DefaultRestrictedPackages =
    [
        "com.android.vending",                  // Google Play Store
        "com.android.packageinstaller",         // AOSP Package Installer (sideloading)
        "com.google.android.packageinstaller",  // Google Package Installer
        "com.samsung.android.packageinstaller", // Samsung Package Installer
        "com.miui.packageinstaller",            // MIUI Package Installer
        "com.instagram.android",                // Instagram
        "com.facebook.katana",                  // Facebook
        "com.facebook.orca",                    // Messenger
        "com.zhiliaoapp.musically",             // TikTok
        "com.ss.android.ugc.trill",             // TikTok (region variant)
        "com.snapchat.android",                 // Snapchat
        "com.twitter.android",                  // X / Twitter
        "com.reddit.frontpage",                 // Reddit
        "com.android.chrome",                   // Google Chrome
        "org.mozilla.firefox",                  // Firefox
        "com.microsoft.emmx",                   // Microsoft Edge
        "com.brave.browser",                    // Brave
        "com.opera.browser",                    // Opera
        "com.sec.android.app.sbrowser",         // Samsung Internet
        "com.UCMobile.intl"                     // UC Browser
    ];

    private static readonly ConcurrentDictionary<string, DateTimeOffset> TemporaryUnlocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static WeakReference<AppShieldAccessibilityService>? _instanceRef;
    private static DateTimeOffset _lastChallengeLaunchedUtc = DateTimeOffset.MinValue;

    public static AppShieldAccessibilityService? Instance =>
        _instanceRef is not null && _instanceRef.TryGetTarget(out var svc) ? svc : null;

    protected override void OnServiceConnected()
    {
        base.OnServiceConnected();
        _instanceRef = new WeakReference<AppShieldAccessibilityService>(this);
    }

    public override void OnAccessibilityEvent(AccessibilityEvent? e)
    {
        if (e is null || e.EventType != EventTypes.WindowStateChanged)
        {
            return;
        }

        if (!Preferences.Default.Get(ParentalControlService.ParentalShieldPreferenceKey, false))
        {
            return;
        }

        string? targetPackage = e.PackageName;
        if (string.IsNullOrWhiteSpace(targetPackage)
            || string.Equals(targetPackage, PackageName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(targetPackage, "com.android.systemui", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!IsPackageRestricted(targetPackage))
        {
            return;
        }

        if (HasTemporaryUnlock(targetPackage))
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (now - _lastChallengeLaunchedUtc < TimeSpan.FromMilliseconds(900))
        {
            return;
        }

        _lastChallengeLaunchedUtc = now;

        // Immediately push blocked window out of focus and present Guardian unlock challenge.
        PerformGlobalAction(GlobalAction.Home);

        var intent = new Intent(this, typeof(ParentalLockOverlayActivity));
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop | ActivityFlags.NoAnimation);
        intent.PutExtra(ParentalLockOverlayActivity.ExtraTargetPackage, targetPackage);
        StartActivity(intent);
    }

    public override void OnInterrupt()
    {
        // Required override for AccessibilityService.
    }

    public override void OnDestroy()
    {
        if (Instance == this)
        {
            _instanceRef = null;
        }

        base.OnDestroy();
    }

    public void TriggerHomeNavigation()
    {
        MainThread.BeginInvokeOnMainThread(() => PerformGlobalAction(GlobalAction.Home));
    }

    public static void GrantTemporaryUnlock(string packageName, TimeSpan duration)
    {
        if (!string.IsNullOrWhiteSpace(packageName))
        {
            TemporaryUnlocks[packageName] = DateTimeOffset.UtcNow + duration;
        }
    }

    public static bool IsPackageRestricted(string packageName)
    {
        foreach (string restricted in DefaultRestrictedPackages)
        {
            if (string.Equals(restricted, packageName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        string customCsv = Preferences.Default.Get(CustomRestrictedPackagesPrefKey, string.Empty);
        if (string.IsNullOrWhiteSpace(customCsv))
        {
            return false;
        }

        foreach (string item in customCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(item, packageName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsAccessibilityEnabled(Context context)
    {
        try
        {
            string? enabledServices = global::Android.Provider.Settings.Secure.GetString(
                context.ContentResolver,
                global::Android.Provider.Settings.Secure.EnabledAccessibilityServices);

            if (string.IsNullOrWhiteSpace(enabledServices) || string.IsNullOrWhiteSpace(context.PackageName))
            {
                return false;
            }

            return enabledServices.Contains(nameof(AppShieldAccessibilityService), StringComparison.OrdinalIgnoreCase)
                || enabledServices.Contains(context.PackageName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasTemporaryUnlock(string packageName)
    {
        if (TemporaryUnlocks.TryGetValue(packageName, out DateTimeOffset expiry))
        {
            if (expiry > DateTimeOffset.UtcNow)
            {
                return true;
            }

            TemporaryUnlocks.TryRemove(packageName, out _);
        }

        return false;
    }
}
