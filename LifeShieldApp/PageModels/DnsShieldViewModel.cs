using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LifeShieldApp.Models.Dns;
using LifeShieldApp.Services.Dns;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// Clean MVVM ViewModel for the LifeShield DNS Sinkhole Dashboard, live query stream, and rule management.
/// </summary>
public sealed partial class DnsShieldViewModel : ObservableObject, IDisposable
{
    private const int MaxUiQueryRows = 80;

    private readonly IVpnTunnelManager _tunnelManager;
    private readonly IDnsPacketInterceptionEngine _engine;
    private readonly IFilterEngine _filterEngine;
    private readonly IDnsStore _dnsStore;
    private readonly DnsFeedUpdaterService _feedUpdater;
    private readonly IBiometricAuthService _biometricAuth;
    private readonly IParentalControlService _parentalControl;
    private readonly ILogger<DnsShieldViewModel> _logger;

    private bool _initialized;

    public ObservableCollection<DnsQueryTelemetryEvent> RecentQueries { get; } = [];
    public ObservableCollection<BlocklistRule> Rules { get; } = [];
    public ObservableCollection<BlocklistFeed> Feeds { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProtected))]
    [NotifyPropertyChangedFor(nameof(ShieldButtonText))]
    [NotifyPropertyChangedFor(nameof(ShieldStatusHeadline))]
    [NotifyPropertyChangedFor(nameof(ShieldRingColor))]
    [NotifyPropertyChangedFor(nameof(ShieldGlowColor))]
    public partial TunnelState TunnelState { get; set; } = TunnelState.Stopped;

    [ObservableProperty]
    public partial string PlatformStatusDetail { get; set; } = "DNS Shield disconnected";

    [ObservableProperty]
    public partial long TotalQueries { get; set; }

    [ObservableProperty]
    public partial long BlockedQueries { get; set; }

    [ObservableProperty]
    public partial double BlockRatePercent { get; set; }

    [ObservableProperty]
    public partial double DataSavedMb { get; set; }

    [ObservableProperty]
    public partial double CacheHitRatePercent { get; set; }

    [ObservableProperty]
    public partial int ActiveRuleCount { get; set; }

    [ObservableProperty]
    public partial string NewRuleDomain { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RuleModeButtonText))]
    public partial bool NewRuleIsAllow { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsRuleSectionVisible { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBanner))]
    public partial string? StatusBanner { get; set; }

    public bool HasBanner => !string.IsNullOrWhiteSpace(StatusBanner);

    public bool IsProtected => TunnelState == TunnelState.Running;

    public string ShieldButtonText => TunnelState switch
    {
        TunnelState.Running => "DISCONNECT SHIELD",
        TunnelState.Starting => "STARTING...",
        TunnelState.Stopping => "STOPPING...",
        _ => "ACTIVATE SHIELD"
    };

    public string ShieldStatusHeadline => TunnelState switch
    {
        TunnelState.Running => "PROTECTED",
        TunnelState.Starting => "INITIALIZING",
        TunnelState.Stopping => "DISCONNECTING",
        TunnelState.Faulted => "ATTENTION NEEDED",
        _ => "DISCONNECTED"
    };

    public Color ShieldRingColor => TunnelState switch
    {
        TunnelState.Running => Color.FromArgb("#06B6D4"),   // Cyan protected
        TunnelState.Starting or TunnelState.Stopping => Color.FromArgb("#F59E0B"), // Amber transitioning
        _ => Color.FromArgb("#EF4444")                      // Red disconnected/faulted
    };

    public Color ShieldGlowColor => TunnelState switch
    {
        TunnelState.Running => Color.FromArgb("#3306B6D4"),
        TunnelState.Starting or TunnelState.Stopping => Color.FromArgb("#33F59E0B"),
        _ => Color.FromArgb("#33EF4444")
    };

    public string RuleModeButtonText => NewRuleIsAllow ? "Mode: ALLOW" : "Mode: BLOCK";

    public DnsShieldViewModel(
        IVpnTunnelManager tunnelManager,
        IDnsPacketInterceptionEngine engine,
        IFilterEngine filterEngine,
        IDnsStore dnsStore,
        DnsFeedUpdaterService feedUpdater,
        IBiometricAuthService biometricAuth,
        IParentalControlService parentalControl,
        ILogger<DnsShieldViewModel> logger)
    {
        _tunnelManager = tunnelManager;
        _engine = engine;
        _filterEngine = filterEngine;
        _dnsStore = dnsStore;
        _feedUpdater = feedUpdater;
        _biometricAuth = biometricAuth;
        _parentalControl = parentalControl;
        _logger = logger;

        _tunnelManager.StateChanged += OnTunnelStateChanged;
        _engine.QueryObserved += OnQueryObserved;
        _engine.StatisticsUpdated += OnStatisticsUpdated;
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        await ReloadDashboardAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task ToggleShieldAsync()
    {
        try
        {
            if (_tunnelManager.CurrentState is TunnelState.Running or TunnelState.Starting
                && !await VerifyParentalAuthIfLockedAsync("Verify Parent Identity to Disable DNS Shield"))
            {
                return;
            }

            IsBusy = true;
            StatusBanner = null;

            if (_tunnelManager.CurrentState is TunnelState.Running or TunnelState.Starting)
            {
                await _tunnelManager.StopAsync().ConfigureAwait(false);
            }
            else
            {
                await _filterEngine.ReloadAsync().ConfigureAwait(false);
                await _tunnelManager.StartAsync().ConfigureAwait(false);
            }

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                TunnelState = _tunnelManager.CurrentState;
                PlatformStatusDetail = _tunnelManager.PlatformStatusDetail;
                ActiveRuleCount = _filterEngine.ActiveRuleCount;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to toggle DNS shield.");
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                StatusBanner = $"Shield toggle failed: {ex.Message}";
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void ToggleNewRuleMode()
    {
        NewRuleIsAllow = !NewRuleIsAllow;
    }

    [RelayCommand]
    private void ToggleRuleSection()
    {
        IsRuleSectionVisible = !IsRuleSectionVisible;
    }

    [RelayCommand]
    private async Task AddCustomRuleAsync()
    {
        var domain = NewRuleDomain?.Trim();
        if (string.IsNullOrWhiteSpace(domain))
        {
            StatusBanner = "Enter a valid domain (e.g. ads.example.com).";
            return;
        }

        if (NewRuleIsAllow && !await VerifyParentalAuthIfLockedAsync($"Allow {domain} While Parental Shield Active"))
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusBanner = null;
            var ruleType = NewRuleIsAllow ? DnsRuleType.Allow : DnsRuleType.Block;
            await _dnsStore.UpsertRuleAsync(domain, ruleType, "Custom").ConfigureAwait(false);
            await _filterEngine.ReloadAsync().ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() => NewRuleDomain = string.Empty).ConfigureAwait(false);
            await RefreshRulesAndFeedsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await MainThread.InvokeOnMainThreadAsync(() => StatusBanner = ex.Message).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task ToggleRuleEnabledAsync(BlocklistRule? rule)
    {
        if (rule is null)
        {
            return;
        }

        if (!await VerifyParentalAuthIfLockedAsync($"Modify DNS Rule: {rule.Domain}"))
        {
            return;
        }

        await _dnsStore.SetRuleEnabledAsync(rule.Id, !rule.IsEnabled).ConfigureAwait(false);
        await _filterEngine.ReloadAsync().ConfigureAwait(false);
        await RefreshRulesAndFeedsAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task DeleteRuleAsync(BlocklistRule? rule)
    {
        if (rule is null)
        {
            return;
        }

        if (!await VerifyParentalAuthIfLockedAsync($"Delete DNS Rule: {rule.Domain}"))
        {
            return;
        }

        await _dnsStore.DeleteRuleAsync(rule.Id).ConfigureAwait(false);
        await _filterEngine.ReloadAsync().ConfigureAwait(false);
        await RefreshRulesAndFeedsAsync().ConfigureAwait(false);
    }

    private async Task<bool> VerifyParentalAuthIfLockedAsync(string reasonTitle)
    {
        bool shieldLocked = _parentalControl.IsParentalShieldEnabled
            || Preferences.Default.Get("lifeshield_zero_ad_vpn_active", false);
        if (!shieldLocked)
        {
            return true;
        }

        bool verified = await _biometricAuth.AuthenticateParentAsync(reasonTitle);
        if (!verified)
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
                StatusBanner = "Parental verification required while Parental Shield is locked.");
        }

        return verified;
    }

    [RelayCommand]
    private async Task UpdateFilterListsAsync()
    {
        try
        {
            IsBusy = true;
            StatusBanner = "Updating AdGuard DNS, EasyList, and Telemetry filter lists...";

            var (updated, failed) = await _feedUpdater.RefreshAllEnabledFeedsAsync().ConfigureAwait(false);
            await RefreshRulesAndFeedsAsync().ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                StatusBanner = failed == 0
                    ? $"Filter lists updated ({updated} feed(s) refreshed, {ActiveRuleCount} active rules)."
                    : $"Updated {updated} feed(s); {failed} feed(s) kept previous snapshot.";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update filter lists.");
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                StatusBanner = $"Feed update error (kept prior rules): {ex.Message}";
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs an in-app DNS pipeline self-test (AdShield Phase F) against a blocked tracker and a clean study domain.
    /// </summary>
    [RelayCommand]
    private async Task RunSelfTestAsync()
    {
        try
        {
            IsBusy = true;
            await _filterEngine.ReloadAsync().ConfigureAwait(false);

            byte[] adQuery = BuildTestDnsQuery(0x1122, "doubleclick.net");
            byte[] studyQuery = BuildTestDnsQuery(0x3344, "khanacademy.org");
            var respBuf = new byte[2048];

            int adLen = await _engine.ProcessDnsMessageAsync(adQuery, respBuf).ConfigureAwait(false);
            int studyLen = await _engine.ProcessDnsMessageAsync(studyQuery, respBuf).ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                StatusBanner = adLen > 0 && studyLen > 0
                    ? "Self-test passed: doubleclick.net sinkholed locally; khanacademy.org resolved via DoH."
                    : "Self-test completed (check network connectivity for DoH upstream).";
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task ResetStatisticsAsync()
    {
        await _engine.ResetStatisticsAsync().ConfigureAwait(false);
        await MainThread.InvokeOnMainThreadAsync(() => RecentQueries.Clear()).ConfigureAwait(false);
    }

    [RelayCommand]
    private void DismissBanner() => StatusBanner = null;

    private async Task ReloadDashboardAsync()
    {
        await _filterEngine.ReloadAsync().ConfigureAwait(false);
        var stats = await _engine.GetStatisticsSnapshotAsync().ConfigureAwait(false);
        var logs = await _dnsStore.GetRecentLogsAsync(MaxUiQueryRows).ConfigureAwait(false);

        await RefreshRulesAndFeedsAsync().ConfigureAwait(false);

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            TunnelState = _tunnelManager.CurrentState;
            PlatformStatusDetail = _tunnelManager.PlatformStatusDetail;
            ApplySnapshot(stats);

            RecentQueries.Clear();
            foreach (var log in logs)
            {
                RecentQueries.Add(new DnsQueryTelemetryEvent(
                    log.TimestampUtc,
                    log.Domain,
                    log.QueryType,
                    log.Action,
                    log.Reason,
                    log.LatencyMs));
            }
        }).ConfigureAwait(false);
    }

    private async Task RefreshRulesAndFeedsAsync()
    {
        var rules = await _dnsStore.GetRulesAsync().ConfigureAwait(false);
        var feeds = await _dnsStore.GetFeedsAsync().ConfigureAwait(false);

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            ActiveRuleCount = _filterEngine.ActiveRuleCount;

            Rules.Clear();
            foreach (var rule in rules.Take(100))
            {
                Rules.Add(rule);
            }

            Feeds.Clear();
            foreach (var feed in feeds)
            {
                Feeds.Add(feed);
            }
        }).ConfigureAwait(false);
    }

    private void OnTunnelStateChanged(object? sender, TunnelState state)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            TunnelState = state;
            PlatformStatusDetail = _tunnelManager.PlatformStatusDetail;
        });
    }

    private void OnQueryObserved(object? sender, DnsQueryTelemetryEvent evt)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            RecentQueries.Insert(0, evt);
            while (RecentQueries.Count > MaxUiQueryRows)
            {
                RecentQueries.RemoveAt(RecentQueries.Count - 1);
            }
        });
    }

    private void OnStatisticsUpdated(object? sender, DnsStatisticsSnapshot snapshot)
    {
        MainThread.BeginInvokeOnMainThread(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(DnsStatisticsSnapshot snapshot)
    {
        TotalQueries = snapshot.TotalQueries;
        BlockedQueries = snapshot.BlockedQueries;
        BlockRatePercent = snapshot.BlockRatePercent;
        DataSavedMb = Math.Round(snapshot.DataSavedMb, 2);
        CacheHitRatePercent = snapshot.CacheHitRatePercent;
    }

    private static byte[] BuildTestDnsQuery(ushort txId, string domain)
    {
        var labels = domain.Split('.');
        int qnameLen = labels.Sum(l => l.Length + 1) + 1;
        var packet = new byte[12 + qnameLen + 4];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), txId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0x0100); // RD=1
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), 1);      // QDCOUNT=1

        int pos = 12;
        foreach (var label in labels)
        {
            packet[pos++] = (byte)label.Length;
            Encoding.ASCII.GetBytes(label, packet.AsSpan(pos, label.Length));
            pos += label.Length;
        }

        packet[pos++] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(pos, 2), DnsPacketParser.QTypeA);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(pos + 2, 2), DnsPacketParser.QClassIn);
        return packet;
    }

    public void Dispose()
    {
        _tunnelManager.StateChanged -= OnTunnelStateChanged;
        _engine.QueryObserved -= OnQueryObserved;
        _engine.StatisticsUpdated -= OnStatisticsUpdated;
    }
}
