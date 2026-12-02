using LifeShieldApp.Services.Dns;
using Microsoft.Extensions.Logging;
using NetworkExtension;

namespace LifeShieldApp.Platforms.iOS;

/// <summary>
/// iOS NEPacketTunnelProvider / NETunnelProviderManager tunnel lifecycle coordinator
/// aligned with the LifeShield Apple Network Extension blueprint (Section 6.2).
/// </summary>
public sealed class ApplePacketTunnelManager : IVpnTunnelManager
{
    private readonly IFilterEngine _filterEngine;
    private readonly ILogger<ApplePacketTunnelManager> _logger;
    private TunnelState _currentState = TunnelState.Stopped;

    public ApplePacketTunnelManager(IFilterEngine filterEngine, ILogger<ApplePacketTunnelManager> logger)
    {
        _filterEngine = filterEngine;
        _logger = logger;
    }

    public TunnelState CurrentState => _currentState;

    public string PlatformStatusDetail { get; private set; } = "iOS NEPacketTunnelProvider ready";

    public event EventHandler<TunnelState>? StateChanged;

    public Task<bool> RequestPermissionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_currentState is TunnelState.Running or TunnelState.Starting)
        {
            return;
        }

        SetState(TunnelState.Starting, "Configuring iOS NETunnelProviderManager...");
        await _filterEngine.ReloadAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var managers = await NETunnelProviderManager.LoadAllFromPreferencesAsync().ConfigureAwait(false);
            var manager = managers?.OfType<NETunnelProviderManager>().FirstOrDefault() ?? new NETunnelProviderManager();
            manager.LocalizedDescription = "LifeShield DNS Shield";
            manager.ProtocolConfiguration = new NETunnelProviderProtocol
            {
                ProviderBundleIdentifier = "com.companyname.lifeshieldapp.packet-tunnel",
                ServerAddress = "10.111.222.2"
            };
            manager.Enabled = true;

            await manager.SaveToPreferencesAsync().ConfigureAwait(false);
            await manager.LoadFromPreferencesAsync().ConfigureAwait(false);
            if (!manager.Connection.StartVpnTunnel(out var startError))
            {
                throw new InvalidOperationException(startError?.LocalizedDescription ?? "Failed to start VPN tunnel.");
            }

            SetState(TunnelState.Running, "iOS Packet Tunnel active (DoH)");
        }
        catch (Exception ex)
        {
            // Simulator / un-entitled dev builds lack Network Extension provisioning profile.
            _logger.LogWarning(ex, "iOS NETunnelProviderManager unavailable without signed PacketTunnel extension.");
            SetState(TunnelState.Faulted, "Requires signed iOS PacketTunnel Network Extension entitlement.");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        SetState(TunnelState.Stopping, "Stopping iOS Packet Tunnel...");
        try
        {
            var managers = await NETunnelProviderManager.LoadAllFromPreferencesAsync().ConfigureAwait(false);
            foreach (var manager in (managers ?? []).OfType<NETunnelProviderManager>())
            {
                manager.Connection.StopVpnTunnel();
            }
        }
        catch
        {
            // Ignore when extension entitlement is absent.
        }

        SetState(TunnelState.Stopped, "iOS DNS Shield disconnected");
    }

    private void SetState(TunnelState state, string detail)
    {
        _currentState = state;
        PlatformStatusDetail = detail;
        StateChanged?.Invoke(this, state);
    }
}
