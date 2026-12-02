using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Biometric;
using AndroidX.Core.Content;
using LifeShieldApp.Services;
using AButton = Android.Widget.Button;
using AColor = Android.Graphics.Color;
using AOrientation = Android.Widget.Orientation;

namespace LifeShieldApp.Platforms.Android.Services;

/// <summary>
/// Full-screen Biometric / Master PIN lock challenge launched by AppShieldAccessibilityService
/// whenever a restricted application is opened while Parental Shield is active.
/// </summary>
[Activity(
    Name = "com.companyname.lifeshieldapp.ParentalLockOverlayActivity",
    Exported = false,
    ExcludeFromRecents = true,
    NoHistory = true,
    LaunchMode = LaunchMode.SingleTask,
    Theme = "@style/Theme.AppCompat.NoActionBar")]
public sealed class ParentalLockOverlayActivity : AppCompatActivity
{
    public const string ExtraTargetPackage = "lifeshield_blocked_package";

    private string _targetPackage = string.Empty;
    private EditText? _pinInput;
    private TextView? _errorText;
    private bool _unlocked;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        _targetPackage = Intent?.GetStringExtra(ExtraTargetPackage) ?? "Restricted Application";
        BuildOverlayUi();

        // Trigger strong biometric authentication immediately on launch.
        LaunchBiometricPrompt();
    }

#pragma warning disable CA1422
    public override void OnBackPressed()
    {
        DenyAndReturnHome();
    }
#pragma warning restore CA1422

    private void BuildOverlayUi()
    {
        var root = new LinearLayout(this)
        {
            Orientation = AOrientation.Vertical
        };
        root.SetBackgroundColor(AColor.ParseColor("#0F0F12"));
        root.SetGravity(GravityFlags.Center);
        root.SetPadding(56, 64, 56, 64);

        var badge = new TextView(this)
        {
            Text = "LIFESHIELD PARENTAL GUARDIAN",
            TextSize = 12f
        };
        badge.SetTextColor(AColor.ParseColor("#00E5FF"));
        badge.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        badge.Gravity = GravityFlags.Center;
        root.AddView(badge);

        var title = new TextView(this)
        {
            Text = "Application Locked",
            TextSize = 24f
        };
        title.SetTextColor(AColor.White);
        title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        title.Gravity = GravityFlags.Center;
        title.SetPadding(0, 24, 0, 12);
        root.AddView(title);

        var subtitle = new TextView(this)
        {
            Text = $"Access to '{_targetPackage}' is locked while Parental Shield is active. Verify with Biometrics or Master PIN to continue for 2 minutes.",
            TextSize = 14f
        };
        subtitle.SetTextColor(AColor.ParseColor("#CBD5E1"));
        subtitle.Gravity = GravityFlags.Center;
        subtitle.SetPadding(0, 0, 0, 32);
        root.AddView(subtitle);

        _pinInput = new EditText(this)
        {
            Hint = "Enter Master PIN",
            InputType = InputTypes.ClassNumber | InputTypes.NumberVariationPassword
        };
        _pinInput.SetTextColor(AColor.White);
        _pinInput.SetHintTextColor(AColor.ParseColor("#64748B"));
        _pinInput.SetBackgroundColor(AColor.ParseColor("#1A1A24"));
        _pinInput.SetPadding(32, 24, 32, 24);
        root.AddView(_pinInput);

        _errorText = new TextView(this)
        {
            TextSize = 13f,
            Visibility = ViewStates.Gone
        };
        _errorText.SetTextColor(AColor.ParseColor("#EF4444"));
        _errorText.Gravity = GravityFlags.Center;
        _errorText.SetPadding(0, 16, 0, 0);
        root.AddView(_errorText);

        var verifyPinBtn = new AButton(this)
        {
            Text = "Unlock with Master PIN"
        };
        verifyPinBtn.SetBackgroundColor(AColor.ParseColor("#00E5FF"));
        verifyPinBtn.SetTextColor(AColor.ParseColor("#0B0F17"));
        verifyPinBtn.Click += async (_, _) => await VerifyPinAsync();
        root.AddView(verifyPinBtn, CreateButtonParams(28));

        var bioBtn = new AButton(this)
        {
            Text = "Verify with Fingerprint / Biometrics"
        };
        bioBtn.SetBackgroundColor(AColor.ParseColor("#1A1A24"));
        bioBtn.SetTextColor(AColor.White);
        bioBtn.Click += (_, _) => LaunchBiometricPrompt();
        root.AddView(bioBtn, CreateButtonParams(16));

        var cancelBtn = new AButton(this)
        {
            Text = "Return to Home"
        };
        cancelBtn.SetBackgroundColor(AColor.Transparent);
        cancelBtn.SetTextColor(AColor.ParseColor("#94A3B8"));
        cancelBtn.Click += (_, _) => DenyAndReturnHome();
        root.AddView(cancelBtn, CreateButtonParams(12));

        SetContentView(root);
    }

    private static LinearLayout.LayoutParams CreateButtonParams(int topMargin)
    {
        var lp = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.WrapContent);
        lp.TopMargin = topMargin;
        return lp;
    }

    private void LaunchBiometricPrompt()
    {
        try
        {
            var manager = BiometricManager.From(this);
            if (manager.CanAuthenticate(BiometricManager.Authenticators.BiometricStrong) != BiometricManager.BiometricSuccess)
            {
                return;
            }

            if (ContextCompat.GetMainExecutor(this) is not { } executor)
            {
                return;
            }

            var prompt = new BiometricPrompt(this, executor, new OverlayAuthCallback(this));
            var info = new BiometricPrompt.PromptInfo.Builder()
                .SetTitle("Parental Unlock Required")
                .SetSubtitle($"Authorize access to {_targetPackage}")
                .SetAllowedAuthenticators(BiometricManager.Authenticators.BiometricStrong)
                .SetNegativeButtonText("Use Master PIN / Cancel")
                .Build();

            prompt.Authenticate(info);
        }
        catch
        {
            // Keep Master PIN entry visible when biometric prompt is unavailable.
        }
    }

    private async Task VerifyPinAsync()
    {
        string pin = _pinInput?.Text?.Trim() ?? string.Empty;
        var biometricService = IPlatformApplication.Current?.Services.GetService<IBiometricAuthService>();
        if (biometricService is null)
        {
            ShowError("Security service initializing. Please try again.");
            return;
        }

        bool valid = await biometricService.VerifyMasterPinAsync(pin);
        if (valid)
        {
            CompleteUnlock();
        }
        else
        {
            ShowError("Invalid Master PIN.");
        }
    }

    private void ShowError(string message)
    {
        if (_errorText is null)
        {
            return;
        }

        _errorText.Text = message;
        _errorText.Visibility = ViewStates.Visible;
    }

    private void CompleteUnlock()
    {
        if (_unlocked)
        {
            return;
        }

        _unlocked = true;
        AppShieldAccessibilityService.GrantTemporaryUnlock(_targetPackage, TimeSpan.FromMinutes(2));

        try
        {
            var launchIntent = PackageManager?.GetLaunchIntentForPackage(_targetPackage);
            if (launchIntent is not null)
            {
                launchIntent.AddFlags(ActivityFlags.NewTask | ActivityFlags.ResetTaskIfNeeded);
                StartActivity(launchIntent);
            }
        }
        catch
        {
            // Best-effort relaunch after temporary unlock.
        }

        Finish();
    }

    private void DenyAndReturnHome()
    {
        if (!_unlocked)
        {
            AppShieldAccessibilityService.Instance?.TriggerHomeNavigation();
        }

        Finish();
    }

    private sealed class OverlayAuthCallback : BiometricPrompt.AuthenticationCallback
    {
        private readonly ParentalLockOverlayActivity _activity;

        public OverlayAuthCallback(ParentalLockOverlayActivity activity)
        {
            _activity = activity;
        }

        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult result)
        {
            base.OnAuthenticationSucceeded(result);
            _activity.RunOnUiThread(_activity.CompleteUnlock);
        }

        public override void OnAuthenticationError(int errorCode, Java.Lang.ICharSequence errString)
        {
            base.OnAuthenticationError(errorCode, errString);
            if (errorCode != BiometricPrompt.ErrorNegativeButton && errorCode != BiometricPrompt.ErrorUserCanceled)
            {
                _activity.RunOnUiThread(() => _activity.ShowError("Biometric verification failed. Enter Master PIN."));
            }
        }
    }
}
