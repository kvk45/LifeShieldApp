namespace LifeShieldApp.Services;

/// <summary>
/// Cross-platform biometric parent verification service with encrypted Master PIN fallback
/// stored via <see cref="Microsoft.Maui.Storage.SecureStorage"/>.
/// </summary>
public interface IBiometricAuthService
{
    Task<bool> AuthenticateParentAsync(string reasonTitle);

    Task<bool> IsBiometricHardwareAvailableAsync();

    Task<bool> HasMasterPinAsync();

    Task SetMasterPinAsync(string pin);

    Task<bool> VerifyMasterPinAsync(string pin);
}
