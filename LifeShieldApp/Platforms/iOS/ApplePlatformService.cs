using LifeShieldApp.Services;

namespace LifeShieldApp.Platforms.iOS;

public sealed class ApplePlatformService : IPlatformService
{
    public string PlatformName => "iOS";

    public bool SupportsVpnFirewall => true;

    public bool SupportsAppLocker => false;

    public bool SupportsDeviceAdmin => false;

    public bool IsAppLockerEnabled => false;

    public bool IsDeviceAdminEnabled => false;

    public string GetAppLockerStatusSummary() =>
        "iOS Managed Environment (NEPacketTunnelProvider DNS active; App Locker requires Screen Time APIs)";

    public string GetDeviceAdminStatusSummary() =>
        "iOS Managed Environment (Keychain + FaceID/TouchID active)";

    public Task<bool> OpenAppLockerSettingsAsync() => Task.FromResult(false);

    public Task<bool> RequestDeviceAdminAsync() => Task.FromResult(false);
}
