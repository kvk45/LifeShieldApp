using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services;

/// <summary>
/// Native Biometric Authentication Engine:
/// - Android: androidx.biometric.BiometricPrompt (Class 3 Strong Biometric / Fingerprint)
/// - Windows: Windows.Security.Credentials.UI.UserConsentVerifier (Windows Hello / PIN)
/// - Fallback: Encrypted SHA-256 Master PIN persisted in Microsoft.Maui.Storage.SecureStorage (only when hardware unavailable or biometric fails).
/// </summary>
public sealed class BiometricAuthService : IBiometricAuthService
{
    private const string SecurePinHashKey = "lifeshield_parent_master_pin_sha256";
    private readonly IVaultEncryptionService _vaultEncryption;
    private readonly ILogger<BiometricAuthService> _logger;

    public BiometricAuthService(
        IVaultEncryptionService vaultEncryption,
        ILogger<BiometricAuthService> logger)
    {
        _vaultEncryption = vaultEncryption;
        _logger = logger;
    }

    public async Task<bool> AuthenticateParentAsync(string reasonTitle)
    {
        string reason = string.IsNullOrWhiteSpace(reasonTitle)
            ? "Verify parent identity to modify Parental Shield"
            : reasonTitle;

        bool hardwareAvailable = await IsBiometricHardwareAvailableAsync().ConfigureAwait(false);
        if (hardwareAvailable)
        {
            var (verified, cancelledByUser) = await TryNativeBiometricAsync(reason).ConfigureAwait(false);
            if (verified)
            {
                return true;
            }

            if (cancelledByUser)
            {
                // Offer Master PIN fallback only after explicit prompt if configured
                return await PromptMasterPinFallbackAsync("Biometric verification did not complete. Enter Master PIN:").ConfigureAwait(false);
            }
        }

        // Only allow Master PIN entry when biometric hardware is unavailable or biometric verification failed.
        return await PromptMasterPinFallbackAsync(
            hardwareAvailable
                ? "Biometric verification failed. Enter Master PIN:"
                : "Biometric hardware unavailable. Enter Master PIN:").ConfigureAwait(false);
    }

    public async Task<bool> IsBiometricHardwareAvailableAsync()
    {
        try
        {
#if ANDROID
            var context = Android.App.Application.Context;
            var manager = AndroidX.Biometric.BiometricManager.From(context);
            int status = manager.CanAuthenticate(AndroidX.Biometric.BiometricManager.Authenticators.BiometricStrong);
            return status == AndroidX.Biometric.BiometricManager.BiometricSuccess;
#elif WINDOWS
            var availability = await global::Windows.Security.Credentials.UI.UserConsentVerifier
                .CheckAvailabilityAsync();
            return availability == global::Windows.Security.Credentials.UI.UserConsentVerifierAvailability.Available;
#elif IOS || MACCATALYST
            using var laContext = new LocalAuthentication.LAContext();
            return laContext.CanEvaluatePolicy(LocalAuthentication.LAPolicy.DeviceOwnerAuthenticationWithBiometrics, out _);
#else
            return false;
#endif
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Biometric hardware capability probe failed.");
            return false;
        }
    }

    public async Task<bool> HasMasterPinAsync()
    {
        try
        {
            string? stored = await _vaultEncryption.GetProtectedSecretAsync(SecurePinHashKey).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(stored))
            {
                return true;
            }

            string? legacy = await SecureStorage.Default.GetAsync(SecurePinHashKey).ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(legacy);
        }
        catch
        {
            return false;
        }
    }

    public async Task SetMasterPinAsync(string pin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);
        string clean = pin.Trim();
        if (clean.Length < 4)
        {
            throw new ArgumentException("Master PIN must be at least 4 characters.");
        }

        string hash = HashPin(clean);
        await _vaultEncryption.SetProtectedSecretAsync(SecurePinHashKey, hash).ConfigureAwait(false);
    }

    public async Task<bool> VerifyMasterPinAsync(string pin)
    {
        if (string.IsNullOrWhiteSpace(pin))
        {
            return false;
        }

        try
        {
            string? expectedHash = await _vaultEncryption.GetProtectedSecretAsync(SecurePinHashKey).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(expectedHash))
            {
                expectedHash = await SecureStorage.Default.GetAsync(SecurePinHashKey).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(expectedHash))
            {
                return false;
            }

            string candidateHash = HashPin(pin.Trim());
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedHash),
                Encoding.UTF8.GetBytes(candidateHash));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SecureStorage Master PIN read failed.");
            return false;
        }
    }

    private async Task<bool> PromptMasterPinFallbackAsync(string message)
    {
        bool hasPin = await HasMasterPinAsync().ConfigureAwait(false);
        if (!hasPin)
        {
            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var page = Application.Current?.Windows.FirstOrDefault()?.Page;
                if (page is not null)
                {
                    await page.DisplayAlertAsync(
                        "Parental Authorization Required",
                        "No biometric verification succeeded and no Master PIN has been configured yet. Set a Master PIN in Settings first.",
                        "OK");
                }
            });
            return false;
        }

        string? enteredPin = await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = Application.Current?.Windows.FirstOrDefault()?.Page;
            return page is null
                ? null
                : await page.DisplayPromptAsync(
                    "Parent PIN Verification",
                    message,
                    accept: "Unlock",
                    cancel: "Cancel",
                    placeholder: "Enter Master PIN",
                    maxLength: 12,
                    keyboard: Keyboard.Numeric);
        });

        if (string.IsNullOrWhiteSpace(enteredPin))
        {
            return false;
        }

        bool valid = await VerifyMasterPinAsync(enteredPin).ConfigureAwait(false);
        if (!valid)
        {
            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var page = Application.Current?.Windows.FirstOrDefault()?.Page;
                if (page is not null)
                {
                    await page.DisplayAlertAsync("Incorrect PIN", "Master PIN did not match.", "OK");
                }
            });
        }

        return valid;
    }

    private async Task<(bool Verified, bool Cancelled)> TryNativeBiometricAsync(string reasonTitle)
    {
        try
        {
#if ANDROID
            return await AuthenticateAndroidBiometricAsync(reasonTitle).ConfigureAwait(false);
#elif WINDOWS
            var result = await MainThread.InvokeOnMainThreadAsync(async () =>
                await global::Windows.Security.Credentials.UI.UserConsentVerifier.RequestVerificationAsync(reasonTitle));

            return result switch
            {
                global::Windows.Security.Credentials.UI.UserConsentVerificationResult.Verified => (true, false),
                global::Windows.Security.Credentials.UI.UserConsentVerificationResult.Canceled => (false, true),
                _ => (false, false)
            };
#elif IOS || MACCATALYST
            using var context = new LocalAuthentication.LAContext();
            var (success, error) = await context.EvaluatePolicyAsync(
                LocalAuthentication.LAPolicy.DeviceOwnerAuthenticationWithBiometrics,
                reasonTitle).ConfigureAwait(false);
            return (success, error is not null);
#else
            return (false, false);
#endif
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Native biometric prompt error.");
            return (false, false);
        }
    }

#if ANDROID
    private static Task<(bool Verified, bool Cancelled)> AuthenticateAndroidBiometricAsync(string reasonTitle)
    {
        var tcs = new TaskCompletionSource<(bool Verified, bool Cancelled)>(TaskCreationOptions.RunContinuationsAsynchronously);

        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                if (Platform.CurrentActivity is not AndroidX.Fragment.App.FragmentActivity activity)
                {
                    tcs.TrySetResult((false, false));
                    return;
                }

                if (AndroidX.Core.Content.ContextCompat.GetMainExecutor(activity) is not { } executor)
                {
                    tcs.TrySetResult((false, false));
                    return;
                }

                var callback = new PromptCallback(tcs);
                var prompt = new AndroidX.Biometric.BiometricPrompt(activity, executor, callback);

                var promptInfo = new AndroidX.Biometric.BiometricPrompt.PromptInfo.Builder()
                    .SetTitle(reasonTitle)
                    .SetSubtitle("Confirm fingerprint or strong biometric")
                    .SetAllowedAuthenticators(AndroidX.Biometric.BiometricManager.Authenticators.BiometricStrong)
                    .SetNegativeButtonText("Use PIN / Cancel")
                    .Build();

                prompt.Authenticate(promptInfo);
            }
            catch
            {
                tcs.TrySetResult((false, false));
            }
        });

        return tcs.Task;
    }

    private sealed class PromptCallback : AndroidX.Biometric.BiometricPrompt.AuthenticationCallback
    {
        private readonly TaskCompletionSource<(bool Verified, bool Cancelled)> _tcs;

        public PromptCallback(TaskCompletionSource<(bool Verified, bool Cancelled)> tcs)
        {
            _tcs = tcs;
        }

        public override void OnAuthenticationSucceeded(AndroidX.Biometric.BiometricPrompt.AuthenticationResult result)
        {
            base.OnAuthenticationSucceeded(result);
            _tcs.TrySetResult((true, false));
        }

        public override void OnAuthenticationError(int errorCode, Java.Lang.ICharSequence errString)
        {
            base.OnAuthenticationError(errorCode, errString);
            bool cancelled = errorCode == AndroidX.Biometric.BiometricPrompt.ErrorUserCanceled
                || errorCode == AndroidX.Biometric.BiometricPrompt.ErrorNegativeButton;
            _tcs.TrySetResult((false, cancelled));
        }

        public override void OnAuthenticationFailed()
        {
            base.OnAuthenticationFailed();
            // Prompt stays open for retry until user cancels or succeeds
        }
    }
#endif

    private static string HashPin(string pin)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"lifeshield_v1:{pin}"));
        return Convert.ToHexString(bytes);
    }
}
