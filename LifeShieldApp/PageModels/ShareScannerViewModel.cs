using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// Dedicated ViewModel for full-screen P2P QR code scanning &amp; UDP 45454 nearby device discovery.
/// </summary>
public sealed partial class ShareScannerViewModel : ObservableObject
{
    private readonly IP2PShareService _shareService;
    private readonly ILogger<ShareScannerViewModel> _logger;
    private readonly ConcurrentDictionary<string, PeerDiscoveryDevice> _peerMap = new(StringComparer.Ordinal);

    private CancellationTokenSource? _discoveryCts;
    private CancellationTokenSource? _transferCts;
    private bool _handlingQr;

    public ObservableCollection<PeerDiscoveryDevice> DiscoveredPeers { get; } = [];

    [ObservableProperty]
    public partial bool IsCameraActive { get; set; }

    [ObservableProperty]
    public partial bool IsTransferring { get; set; }

    [ObservableProperty]
    public partial double TransferProgress { get; set; }

    [ObservableProperty]
    public partial string TransferStatusText { get; set; } = "Ready to scan QR code or tap a discovered nearby device.";

    [ObservableProperty]
    public partial string ManualPayloadInput { get; set; } = string.Empty;

    public ShareScannerViewModel(
        IP2PShareService shareService,
        ILogger<ShareScannerViewModel> logger)
    {
        _shareService = shareService;
        _logger = logger;
    }

    public async Task StartListeningAsync()
    {
        StartUdpDiscovery();

        var cam = await Permissions.CheckStatusAsync<Permissions.Camera>();
        if (cam == PermissionStatus.Granted)
        {
            IsCameraActive = true;
        }
    }

    public void StopListening()
    {
        IsCameraActive = false;
        var cts = _discoveryCts;
        _discoveryCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    [RelayCommand]
    private async Task GoBackAsync()
    {
        StopListening();
        await MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync(".."));
    }

    [RelayCommand]
    private async Task EnableCameraAsync()
    {
        var status = await Permissions.RequestAsync<Permissions.Camera>();
        if (status != PermissionStatus.Granted)
        {
            TransferStatusText = "Camera access denied. Tap any nearby LAN device card or paste the Share token below.";
            return;
        }
        IsCameraActive = true;
        TransferStatusText = "Point camera at the sender's LifeShield QR code.";
    }

    [RelayCommand]
    private Task ConnectToPeerAsync(PeerDiscoveryDevice? peer) =>
        peer is null ? Task.CompletedTask : ReceiveAsync(peer.PayloadJson, peer.DeviceName);

    [RelayCommand]
    private Task ConnectManualPayloadAsync()
    {
        if (string.IsNullOrWhiteSpace(ManualPayloadInput))
        {
            TransferStatusText = "Paste a Share JSON payload first.";
            return Task.CompletedTask;
        }

        return ReceiveAsync(ManualPayloadInput.Trim(), "Direct Payload");
    }

    public async Task HandleScannedQrAsync(string payloadJson)
    {
        if (_handlingQr || string.IsNullOrWhiteSpace(payloadJson))
        {
            return;
        }

        _handlingQr = true;
        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsCameraActive = false;
                TransferStatusText = "QR detected! Starting transfer...";
            }).ConfigureAwait(false);

            await ReceiveAsync(payloadJson.Trim(), "QR Sender").ConfigureAwait(false);
        }
        finally
        {
            _handlingQr = false;
        }
    }

    private async Task ReceiveAsync(string payloadJson, string peerLabel)
    {
        _transferCts?.Cancel();
        _transferCts?.Dispose();
        _transferCts = new CancellationTokenSource();
        var ct = _transferCts.Token;

        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsTransferring = true;
                TransferProgress = 0;
                TransferStatusText = $"Connecting to {peerLabel}...";
            }).ConfigureAwait(false);

            var progress = new Progress<P2PTransferProgress>(p =>
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    TransferProgress = p.FileProgress;
                    TransferStatusText = $"[{p.CurrentFileIndex}/{p.TotalFiles}] {p.FileName} ({p.FileProgress * 100:0}%)";
                });
            });

            var saved = await _shareService.ReceiveFromPayloadAsync(payloadJson, progress, ct).ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsTransferring = false;
                TransferProgress = 1.0;
                TransferStatusText = $"Received {saved.Count} file(s) cleanly into LifeShield_Shared!";
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsTransferring = false;
                TransferStatusText = "Transfer cancelled.";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ShareScanner transfer failed.");
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsTransferring = false;
                TransferStatusText = $"Transfer error: {ex.Message}";
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void CancelTransfer() => _transferCts?.Cancel();

    private void StartUdpDiscovery()
    {
        StopListening();
        _peerMap.Clear();
        DiscoveredPeers.Clear();

        _discoveryCts = new CancellationTokenSource();
        var ct = _discoveryCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await _shareService.StartDiscoveryAsync(device =>
                {
                    _peerMap[device.SessionId] = device;
                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        var active = _peerMap.Values
                            .Where(p => DateTimeOffset.UtcNow - p.LastSeenUtc < TimeSpan.FromSeconds(12))
                            .OrderByDescending(p => p.LastSeenUtc)
                            .ToList();
                        DiscoveredPeers.Clear();
                        foreach (var p in active)
                        {
                            DiscoveredPeers.Add(p);
                        }
                    });
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on teardown
            }
        }, ct);
    }
}
