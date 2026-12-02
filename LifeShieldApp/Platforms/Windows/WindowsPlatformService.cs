using LifeShieldApp.Services;

namespace LifeShieldApp.Platforms.Windows;

public sealed class WindowsPlatformService : IPlatformService
{
    public string PlatformName => "Windows Desktop";

    public bool SupportsVpnFirewall => true;

    public bool SupportsAppLocker => false;

    public bool SupportsDeviceAdmin => false;

    public bool IsAppLockerEnabled => false;

    public bool IsDeviceAdminEnabled => false;

    public string GetAppLockerStatusSummary() =>
        "Windows Desktop (DNS Sinkhole + NRPT active; Android App Locker applies to mobile)";

    public string GetDeviceAdminStatusSummary() =>
        "Windows Desktop (DPAPI Vault + UserConsentVerifier active; Android Device Admin applies to mobile)";

    public Task<bool> OpenAppLockerSettingsAsync() => Task.FromResult(false);

    public Task<bool> RequestDeviceAdminAsync() => Task.FromResult(false);
}
