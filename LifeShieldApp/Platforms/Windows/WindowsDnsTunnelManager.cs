using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using LifeShieldApp.Services.Dns;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Windows.Networking.Connectivity;

namespace LifeShieldApp.Platforms.Windows;

/// <summary>
/// Windows loopback UDP/53 DNS proxy engine + optional elevated Windows NRPT policy binding
/// (falling back cleanly to 127.0.0.1:53530 when un-elevated).
/// </summary>
public sealed class WindowsDnsTunnelManager : IVpnTunnelManager, IDisposable
{
    public const string ZeroAdVpnActivePrefKey = "lifeshield_zero_ad_vpn_active";
    private const string NrptRegistrySubKey = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig\LifeShieldZeroAd";
    private const int StandardDnsPort = 53;
    private const int NonAdminFallbackPort = 53530;

    private readonly IDnsPacketInterceptionEngine _engine;
    private readonly IFilterEngine _filterEngine;
    private readonly ILogger<WindowsDnsTunnelManager> _logger;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private UdpClient? _udpListener;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private TunnelState _currentState = TunnelState.Stopped;

    public WindowsDnsTunnelManager(
        IDnsPacketInterceptionEngine engine,
        IFilterEngine filterEngine,
        ILogger<WindowsDnsTunnelManager> logger)
    {
        _engine = engine;
        _filterEngine = filterEngine;
        _logger = logger;

        NetworkInformation.NetworkStatusChanged += OnWindowsNetworkStatusChanged;
    }

    public TunnelState CurrentState => _currentState;

    public string PlatformStatusDetail { get; private set; } = "Windows loopback DNS proxy ready";

    public event EventHandler<TunnelState>? StateChanged;

    public Task<bool> RequestPermissionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_currentState is TunnelState.Running or TunnelState.Starting)
            {
                return;
            }

            SetState(TunnelState.Starting, "Loading DNS rules and binding loopback UDP socket...");
            await _filterEngine.ReloadAsync(cancellationToken).ConfigureAwait(false);

            int boundPort = StandardDnsPort;
            try
            {
                _udpListener = new UdpClient(new IPEndPoint(IPAddress.Loopback, StandardDnsPort));
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AccessDenied)
            {
                boundPort = NonAdminFallbackPort;
                _udpListener = new UdpClient(new IPEndPoint(IPAddress.Loopback, NonAdminFallbackPort));
            }

            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;
            _loopTask = Task.Run(() => RunUdpLoopAsync(_udpListener, token), token);

            string detail;
            if (boundPort == StandardDnsPort)
            {
                bool nrptConfigured = TryConfigureWindowsNrptPolicy();
                detail = nrptConfigured
                    ? "Windows NRPT + Loopback DNS active (127.0.0.1:53 -> 1.1.1.3 DoH)"
                    : "Windows Loopback DNS active on 127.0.0.1:53 -> 1.1.1.3 DoH";
            }
            else
            {
                detail = $"Windows Loopback DNS active on 127.0.0.1:{boundPort} (Non-admin mode; run elevated for system NRPT/port 53)";
            }

            Preferences.Default.Set(ZeroAdVpnActivePrefKey, true);
            SetState(TunnelState.Running, detail);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start Windows loopback DNS proxy.");
            CleanupSocket();
            SetState(TunnelState.Faulted, $"Windows DNS proxy error: {ex.Message}");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_currentState == TunnelState.Stopped)
            {
                return;
            }

            SetState(TunnelState.Stopping, "Stopping Windows loopback DNS proxy...");
            TryRemoveWindowsNrptPolicy();
            CleanupSocket();
            Preferences.Default.Set(ZeroAdVpnActivePrefKey, false);
            SetState(TunnelState.Stopped, "Windows Zero-Ad DNS Shield disconnected");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task RunUdpLoopAsync(UdpClient listener, CancellationToken cancellationToken)
    {
        var responseBuffer = new byte[4096];

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var received = await listener.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                int respLen = await _engine
                    .ProcessDnsMessageAsync(received.Buffer, responseBuffer, cancellationToken)
                    .ConfigureAwait(false);

                if (respLen > 0)
                {
                    await listener
                        .SendAsync(responseBuffer.AsMemory(0, respLen), received.RemoteEndPoint, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on stop.
        }
        catch (ObjectDisposedException)
        {
            // Expected when socket closes during shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Windows UDP loopback loop terminated.");
            SetState(TunnelState.Faulted, $"Loopback socket error: {ex.Message}");
        }
    }

    private void OnWindowsNetworkStatusChanged(object? sender)
    {
        if (_currentState == TunnelState.Running)
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            string netName = profile?.ProfileName ?? "Network";
            _logger.LogInformation("Windows network transition detected ({Profile}); loopback DNS shield remains active.", netName);
        }
    }

    private void CleanupSocket()
    {
        try
        {
            _loopCts?.Cancel();
            _loopCts?.Dispose();
            _loopCts = null;

            _udpListener?.Close();
            _udpListener?.Dispose();
            _udpListener = null;
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private void SetState(TunnelState state, string detail)
    {
        _currentState = state;
        PlatformStatusDetail = detail;
        StateChanged?.Invoke(this, state);
    }

    private bool TryConfigureWindowsNrptPolicy()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.CreateSubKey(NrptRegistrySubKey, writable: true);
            if (key is null)
            {
                return false;
            }

            key.SetValue("Version", 2, RegistryValueKind.DWord);
            key.SetValue("Name", new[] { "." }, RegistryValueKind.MultiString);
            key.SetValue("GenericDNSServers", "127.0.0.1", RegistryValueKind.String);
            key.SetValue("ConfigOptions", 8, RegistryValueKind.DWord);
            FlushWindowsDnsCache();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Windows NRPT registry configuration skipped (requires elevation); loopback socket remains active.");
            return false;
        }
    }

    private void TryRemoveWindowsNrptPolicy()
    {
        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(NrptRegistrySubKey, throwOnMissingSubKey: false);
            FlushWindowsDnsCache();
        }
        catch
        {
            // Ignore when running un-elevated.
        }
    }

    private static void FlushWindowsDnsCache()
    {
        try
        {
            DnsFlushResolverCache();
        }
        catch
        {
            // Ignore P/Invoke failure.
        }
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DnsFlushResolverCache();

    public void Dispose()
    {
        NetworkInformation.NetworkStatusChanged -= OnWindowsNetworkStatusChanged;
        TryRemoveWindowsNrptPolicy();
        CleanupSocket();
        _lifecycleLock.Dispose();
    }
}
