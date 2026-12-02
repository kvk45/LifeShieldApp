using LifeShieldApp.Services;

namespace LifeShieldApp.Platforms.MacCatalyst;

public sealed class ApplePlatformService : IPlatformService
{
    public string PlatformName => "Mac Catalyst";

    public bool SupportsVpnFirewall => true;

    public bool SupportsAppLocker => false;

    public bool SupportsDeviceAdmin => false;

    public bool IsAppLockerEnabled => false;

    public bool IsDeviceAdminEnabled => false;

    public string GetAppLockerStatusSummary() =>
        "Mac Catalyst Desktop (NEPacketTunnelProvider DNS active; Android App Locker applies to mobile)";

    public string GetDeviceAdminStatusSummary() =>
        "Mac Catalyst Desktop (Keychain + TouchID active)";

    public Task<bool> OpenAppLockerSettingsAsync() => Task.FromResult(false);

    public Task<bool> RequestDeviceAdminAsync() => Task.FromResult(false);
}
