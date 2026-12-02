using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services;

public sealed class ParentalControlService : IParentalControlService
{
    public const string ParentalShieldPreferenceKey = "ParentalShieldEnabled";

    private readonly IBiometricAuthService _biometricAuth;
    private readonly IFilterEngine _filterEngine;
    private readonly ILogger<ParentalControlService> _logger;

    public bool IsParentalShieldEnabled =>
        Preferences.Default.Get(ParentalShieldPreferenceKey, false);

    public event EventHandler<bool>? ParentalShieldChanged;

    public ParentalControlService(
        IBiometricAuthService biometricAuth,
        IFilterEngine filterEngine,
        ILogger<ParentalControlService> logger)
    {
        _biometricAuth = biometricAuth;
        _filterEngine = filterEngine;
        _logger = logger;
    }

    public async Task<bool> EnableParentalShieldAsync()
    {
        // Prompt parent to set a backup Master PIN if neither biometrics nor a PIN exists yet, so they don't lock themselves out!
        bool hasBio = await _biometricAuth.IsBiometricHardwareAvailableAsync().ConfigureAwait(false);
        bool hasPin = await _biometricAuth.HasMasterPinAsync().ConfigureAwait(false);

        if (!hasPin)
        {
            string? initialPin = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var page = Application.Current?.Windows.FirstOrDefault()?.Page;
                return page is null
                    ? null
                    : await page.DisplayPromptAsync(
                        "Set Parent Master PIN",
                        hasBio
                            ? "Set a fallback Master PIN (min 4 digits) in case biometric unlock is unavailable:"
                            : "Biometric hardware unavailable. Set a Master PIN (min 4 digits) to protect Parental Shield:",
                        accept: "Save PIN",
                        cancel: "Cancel",
                        placeholder: "4+ digit PIN",
                        maxLength: 12,
                        keyboard: Keyboard.Numeric);
            });

            if (string.IsNullOrWhiteSpace(initialPin) || initialPin.Trim().Length < 4)
            {
                if (!hasBio)
                {
                    return false;
                }
            }
            else
            {
                await _biometricAuth.SetMasterPinAsync(initialPin.Trim()).ConfigureAwait(false);
            }
        }

        Preferences.Default.Set(ParentalShieldPreferenceKey, true);
        await _filterEngine.ReloadAsync().ConfigureAwait(false);
        _logger.LogInformation("Parental Shield ENABLED (Family DNS 1.1.1.3 + YouTube Strict + Adult Filter).");
        ParentalShieldChanged?.Invoke(this, true);
        return true;
    }

    public async Task<bool> TryDisableParentalShieldAsync(string reasonTitle = "Unlock Parental Shield")
    {
        if (!IsParentalShieldEnabled)
        {
            return true;
        }

        bool authorized = await _biometricAuth.AuthenticateParentAsync(reasonTitle).ConfigureAwait(false);
        if (!authorized)
        {
            return false;
        }

        Preferences.Default.Set(ParentalShieldPreferenceKey, false);
        await _filterEngine.ReloadAsync().ConfigureAwait(false);
        _logger.LogInformation("Parental Shield DISABLED after parent authorization.");
        ParentalShieldChanged?.Invoke(this, false);
        return true;
    }
}
