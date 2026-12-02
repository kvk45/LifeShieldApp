using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LifeShieldApp.Services.Dns;

namespace LifeShieldApp.PageModels;

/// <summary>
/// ViewModel for LifeShield Settings and the Biometric-Secured Parental Shield.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly IBiometricAuthService _biometricAuth;
    private readonly IParentalControlService _parentalControl;
    private readonly IFilterEngine _filterEngine;
    private readonly IAppIntegritySecurityService _integrityService;
    private readonly IVaultEncryptionService _vaultEncryption;
    private readonly IVpnTunnelManager _vpnTunnel;
    private readonly IDnsPacketInterceptionEngine _dnsEngine;
    private readonly IDnsStore _dnsStore;
    private readonly IPlatformService _platformService;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZeroAdStatusText))]
    [NotifyPropertyChangedFor(nameof(ZeroAdBorderColor))]
    public partial bool IsZeroAdVpnActive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TotalBlockedCounterLabel))]
    public partial long TotalAdsBlockedCount { get; set; }

    [ObservableProperty]
    public partial int ActiveSinkholeRuleCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ParentalStatusTitle))]
    [NotifyPropertyChangedFor(nameof(ParentalStatusSubtitle))]
    [NotifyPropertyChangedFor(nameof(ParentalStatusColor))]
    public partial bool IsParentalShieldEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BiometricStatusText))]
    public partial bool IsBiometricAvailable { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinStatusText))]
    public partial bool HasMasterPin { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IntegrityStatusColor))]
    public partial bool IsIntegrityClean { get; set; }

    [ObservableProperty]
    public partial string IntegrityStatusText { get; set; } = "Checking runtime integrity...";

    [ObservableProperty]
    public partial string ApkSignatureText { get; set; } = "Pending signature check";

    [ObservableProperty]
    public partial string AppLockerStatusText { get; set; } = "Checking Guardian Accessibility Locker...";

    [ObservableProperty]
    public partial string DeviceAdminStatusText { get; set; } = "Checking Device Admin status...";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    public partial bool IsBusy { get; set; }

    public bool IsNotBusy => !IsBusy;

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    public string TotalBlockedCounterLabel => $"Total Ads & Distractions Blocked: {TotalAdsBlockedCount:N0}";

    public string ZeroAdStatusText => IsZeroAdVpnActive
        ? $"ACTIVE ({ActiveSinkholeRuleCount:N0} sinkhole rules -> 1.1.1.3)"
        : $"STANDBY ({ActiveSinkholeRuleCount:N0} rules loaded)";

    public Color ZeroAdBorderColor => IsZeroAdVpnActive
        ? Color.FromArgb("#22C55E")
        : Color.FromArgb("#272730");

    public Color IntegrityStatusColor => IsIntegrityClean
        ? Color.FromArgb("#22C55E")
        : Color.FromArgb("#F59E0B");

    public string ParentalStatusTitle => IsParentalShieldEnabled
        ? "PARENTAL SHIELD ACTIVE (LOCKED)"
        : "PARENTAL SHIELD OFF (UNLOCKED)";

    public string ParentalStatusSubtitle => IsParentalShieldEnabled
        ? "Family DNS (1.1.1.3), adult domain blocking, App Locker, and YouTube-Restrict: Strict are enforced. Biometric unlock is required to disable."
        : "Enable to enforce Family Safe DoH/VPN DNS, adult/gambling TLD blocking, App Locker, Strict YouTube filtering, and lock DNS rules.";

    public Color ParentalStatusColor => IsParentalShieldEnabled
        ? Color.FromArgb("#00E5FF")
        : Color.FromArgb("#94A3B8");

    public string BiometricStatusText => IsBiometricAvailable
        ? "Strong Biometric Hardware Ready (Fingerprint / Face / Windows Hello)"
        : "Biometric Sensor Unavailable (Master PIN Fallback Only)";

    public string PinStatusText => HasMasterPin
        ? "Configured (AES-256-GCM + SHA-256 salted secret in SecureStorage / KeyStore)"
        : "Not Configured — Set a 4-8 digit Master PIN fallback";

    public SettingsViewModel(
        IBiometricAuthService biometricAuth,
        IParentalControlService parentalControl,
        IFilterEngine filterEngine,
        IAppIntegritySecurityService integrityService,
        IVaultEncryptionService vaultEncryption,
        IVpnTunnelManager vpnTunnel,
        IDnsPacketInterceptionEngine dnsEngine,
        IDnsStore dnsStore,
        IPlatformService platformService)
    {
        _biometricAuth = biometricAuth;
        _parentalControl = parentalControl;
        _filterEngine = filterEngine;
        _integrityService = integrityService;
        _vaultEncryption = vaultEncryption;
        _vpnTunnel = vpnTunnel;
        _dnsEngine = dnsEngine;
        _dnsStore = dnsStore;
        _platformService = platformService;

        _vpnTunnel.StateChanged += OnVpnTunnelStateChanged;
        _dnsEngine.StatisticsUpdated += OnDnsStatisticsUpdated;
    }

    private void OnVpnTunnelStateChanged(object? sender, TunnelState state)
    {
        MainThread.BeginInvokeOnMainThread(() =>
            IsZeroAdVpnActive = state is TunnelState.Running or TunnelState.Starting);
    }

    private void OnDnsStatisticsUpdated(object? sender, DnsStatisticsSnapshot snapshot)
    {
        long persisted = Preferences.Default.Get(DnsPacketInterceptionEngine.TotalBlockedCounterPrefKey, 0L);
        long latest = Math.Max(snapshot.BlockedQueries, persisted);
        MainThread.BeginInvokeOnMainThread(() => TotalAdsBlockedCount = latest);
    }

    public async Task InitializeAsync()
    {
        await RefreshStateAsync();
    }

    [RelayCommand]
    private async Task RefreshStateAsync()
    {
        bool biometricAvailable = await _biometricAuth.IsBiometricHardwareAvailableAsync();
        bool hasPin = await _biometricAuth.HasMasterPinAsync();
        bool shieldEnabled = _parentalControl.IsParentalShieldEnabled;
        if (_filterEngine.ActiveRuleCount == 0)
        {
            await _filterEngine.ReloadAsync();
        }

        var dnsStats = await _dnsEngine.GetStatisticsSnapshotAsync();
        long prefBlocked = Preferences.Default.Get(DnsPacketInterceptionEngine.TotalBlockedCounterPrefKey, 0L);
        long totalBlocked = Math.Max(dnsStats.BlockedQueries, prefBlocked);
        bool vpnActive = _vpnTunnel.CurrentState is TunnelState.Running or TunnelState.Starting;
        int ruleCount = _filterEngine.ActiveRuleCount;
        IntegrityReport integrity = _integrityService.EvaluateIntegrity();
        string lockerStatus = _platformService.GetAppLockerStatusSummary();
        string adminStatus = _platformService.GetDeviceAdminStatusSummary();

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            IsZeroAdVpnActive = vpnActive;
            TotalAdsBlockedCount = totalBlocked;
            ActiveSinkholeRuleCount = ruleCount;
            IsBiometricAvailable = biometricAvailable;
            HasMasterPin = hasPin;
            IsParentalShieldEnabled = shieldEnabled;
            IsIntegrityClean = !integrity.IsCompromised;
            IntegrityStatusText = integrity.Summary;
            ApkSignatureText = string.IsNullOrWhiteSpace(integrity.ApkSignatureSha256)
                ? "Desktop runtime (no APK signing certificate)"
                : $"APK SHA-256: {integrity.ApkSignatureSha256[..Math.Min(16, integrity.ApkSignatureSha256.Length)]}...";
            AppLockerStatusText = lockerStatus;
            DeviceAdminStatusText = adminStatus;
        });
    }

    public async Task SetZeroAdVpnAsync(bool enable)
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusMessage = null;

            if (!enable)
            {
                bool verified = await _biometricAuth.AuthenticateParentAsync("Disable Zero-Ad & Distraction Shield");
                if (!verified)
                {
                    await RefreshStateAsync();
                    StatusMessage = "Biometric verification required to disable Zero-Ad & Distraction Shield.";
                    return;
                }

                await _vpnTunnel.StopAsync();
                Preferences.Default.Set("lifeshield_zero_ad_vpn_active", false);
                await RefreshStateAsync();
                StatusMessage = "Zero-Ad & Distraction Shield disabled after parent verification.";
                return;
            }

            await _filterEngine.ReloadAsync();
            Preferences.Default.Set("lifeshield_zero_ad_vpn_active", true);
            await _vpnTunnel.StartAsync();
            await RefreshStateAsync();
            StatusMessage = $"Zero-Ad Shield active: {_vpnTunnel.PlatformStatusDetail}";
        }
        catch (Exception ex)
        {
            await RefreshStateAsync();
            StatusMessage = $"Zero-Ad Shield toggle error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UpdateBlocklistsAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusMessage = "Syncing StevenBlack unified hosts into encrypted vault cache...";
            var (added, fromRemote) = await _filterEngine.UpdateBlocklistsAsync();
            await RefreshStateAsync();

            StatusMessage = fromRemote
                ? $"Synced {added:N0} domains from StevenBlack unified hosts ({ActiveSinkholeRuleCount:N0} total active rules)."
                : $"Offline fallback active using encrypted cached rules ({ActiveSinkholeRuleCount:N0} rules).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Blocklist sync failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddWhitelistedDomainAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusMessage = null;

            bool verified = await _biometricAuth.AuthenticateParentAsync("Whitelist Domain in Zero-Ad Shield");
            if (!verified)
            {
                StatusMessage = "Biometric or Master PIN verification is required before whitelisting a domain.";
                return;
            }

            string? domainInput = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                Page? hostPage = Application.Current?.Windows.FirstOrDefault()?.Page;
                return hostPage is null
                    ? null
                    : await hostPage.DisplayPromptAsync(
                        "Whitelist Domain",
                        "Enter a trusted domain to exclude from DNS sinkholing (e.g. khanacademy.org):",
                        accept: "Whitelist",
                        cancel: "Cancel",
                        placeholder: "example.com");
            });

            if (string.IsNullOrWhiteSpace(domainInput))
            {
                return;
            }

            if (!DnsFilterEngine.TryNormalizeDomain(domainInput, out string normalized, out _))
            {
                StatusMessage = "Invalid domain name entered.";
                return;
            }

            await _dnsStore.UpsertRuleAsync(normalized, LifeShieldApp.Models.Dns.DnsRuleType.Allow, "Parent Whitelist");
            await _filterEngine.ReloadAsync();
            await RefreshStateAsync();
            StatusMessage = $"Whitelisted '{normalized}' after biometric verification.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not whitelist domain: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task SetParentalShieldAsync(bool enable)
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusMessage = null;

            bool success = enable
                ? await _parentalControl.EnableParentalShieldAsync()
                : await _parentalControl.TryDisableParentalShieldAsync("Disable Biometric Parental Shield");

            await _filterEngine.ReloadAsync();
            await RefreshStateAsync();

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                if (enable)
                {
                    StatusMessage = success
                        ? "Parental Shield enabled: Family DNS (1.1.1.3), adult sinkhole rules, and YouTube-Restrict: Strict are active."
                        : "Parental Shield activation cancelled (a Master PIN fallback is recommended before locking).";
                }
                else
                {
                    StatusMessage = success
                        ? "Parent identity verified. Parental Shield unlocked."
                        : "Verification failed or cancelled. Parental Shield remains locked.";
                }
            });
        }
        catch (Exception ex)
        {
            await RefreshStateAsync();
            await MainThread.InvokeOnMainThreadAsync(() =>
                StatusMessage = $"Unable to update Parental Shield: {ex.Message}");
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task ConfigureMasterPinAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusMessage = null;

            if (await _biometricAuth.HasMasterPinAsync())
            {
                bool authorized = await _biometricAuth.AuthenticateParentAsync("Verify Identity to Change Master PIN");
                if (!authorized)
                {
                    StatusMessage = "Verification required before modifying the existing Master PIN.";
                    return;
                }
            }

            string? pin = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                Page? hostPage = Application.Current?.Windows.FirstOrDefault()?.Page;
                return hostPage is null
                    ? null
                    : await hostPage.DisplayPromptAsync(
                        "Set Master PIN",
                        "Enter a 4 to 8 digit fallback PIN (used only when biometric hardware is unavailable or fails):",
                        accept: "Next",
                        cancel: "Cancel",
                        placeholder: "e.g. 4829",
                        maxLength: 8,
                        keyboard: Keyboard.Numeric);
            });

            if (string.IsNullOrWhiteSpace(pin))
            {
                return;
            }

            string trimmedPin = pin.Trim();
            if (trimmedPin.Length < 4 || !trimmedPin.All(char.IsDigit))
            {
                StatusMessage = "Master PIN must contain 4 to 8 numeric digits.";
                return;
            }

            string? confirmPin = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                Page? hostPage = Application.Current?.Windows.FirstOrDefault()?.Page;
                return hostPage is null
                    ? null
                    : await hostPage.DisplayPromptAsync(
                        "Confirm Master PIN",
                        "Re-enter your Master PIN to confirm:",
                        accept: "Save PIN",
                        cancel: "Cancel",
                        placeholder: "Re-enter PIN",
                        maxLength: 8,
                        keyboard: Keyboard.Numeric);
            });

            if (!string.Equals(trimmedPin, confirmPin?.Trim(), StringComparison.Ordinal))
            {
                StatusMessage = "PIN confirmation did not match. Master PIN was not changed.";
                return;
            }

            await _biometricAuth.SetMasterPinAsync(trimmedPin);
            await RefreshStateAsync();

            StatusMessage = "Master PIN saved securely inside hardware-backed SecureStorage.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not configure Master PIN: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestBiometricUnlockAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusMessage = null;
            bool ok = await _biometricAuth.AuthenticateParentAsync("Test Biometric & Parental Lock");
            StatusMessage = ok
                ? "Biometric / Parent authentication succeeded."
                : "Authentication was cancelled or did not verify.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task OpenStudyAuthAsync()
    {
        await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync(nameof(StudyAuthPage));
            }
        });
    }

    [RelayCommand]
    private async Task ReviewPermissionsAsync()
    {
        await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync(nameof(PermissionOnboardingPage));
            }
        });
    }

    [RelayCommand]
    private async Task ReVerifyIntegrityAsync()
    {
        await RefreshStateAsync();
        StatusMessage = $"Integrity check completed: {IntegrityStatusText}";
    }

    [RelayCommand]
    private async Task OpenAppLockerSettingsAsync()
    {
        bool opened = await _platformService.OpenAppLockerSettingsAsync();
        if (!opened)
        {
            StatusMessage = $"Android Accessibility App Locker is unavailable on {_platformService.PlatformName}.";
        }
    }

    [RelayCommand]
    private async Task EnableDeviceAdminAsync()
    {
        bool requested = await _platformService.RequestDeviceAdminAsync();
        if (!requested)
        {
            StatusMessage = $"Device Administrator enforcement is unavailable on {_platformService.PlatformName}.";
        }
    }

    [RelayCommand]
    private async Task ToggleSystemDnsFirewallAsync()
    {
        try
        {
            if (_vpnTunnel.CurrentState is TunnelState.Running or TunnelState.Starting)
            {
                if (_parentalControl.IsParentalShieldEnabled
                    && !await _biometricAuth.AuthenticateParentAsync("Stop System DNS Firewall"))
                {
                    StatusMessage = "Parental verification required to stop the system DNS firewall.";
                    return;
                }

                await _vpnTunnel.StopAsync();
                StatusMessage = "System-wide DNS Firewall stopped.";
            }
            else
            {
                await _filterEngine.ReloadAsync();
                await _vpnTunnel.StartAsync();
                StatusMessage = "System-wide DNS Firewall started (Cloudflare Family 1.1.1.3 + Adult/Gambling Sinkhole).";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"System DNS Firewall error: {ex.Message}";
        }
    }

    public void Dispose()
    {
        _vpnTunnel.StateChanged -= OnVpnTunnelStateChanged;
        _dnsEngine.StatisticsUpdated -= OnDnsStatisticsUpdated;
    }
}
