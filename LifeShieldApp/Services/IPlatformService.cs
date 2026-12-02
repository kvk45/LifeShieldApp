namespace LifeShieldApp.Services;

/// <summary>
/// Cross-platform abstraction over OS-specific guardian capabilities
/// (Android Accessibility App Locker &amp; Device Admin, Windows NRPT/Loopback, iOS/MacCatalyst Packet Tunnel).
/// Unsupported capabilities degrade gracefully without throwing runtime exceptions.
/// </summary>
public interface IPlatformService
{
    string PlatformName { get; }

    bool SupportsVpnFirewall { get; }

    bool SupportsAppLocker { get; }

    bool SupportsDeviceAdmin { get; }

    bool IsAppLockerEnabled { get; }

    bool IsDeviceAdminEnabled { get; }

    string GetAppLockerStatusSummary();

    string GetDeviceAdminStatusSummary();

    Task<bool> OpenAppLockerSettingsAsync();

    Task<bool> RequestDeviceAdminAsync();
}
