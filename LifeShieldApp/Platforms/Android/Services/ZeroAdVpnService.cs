using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using AndroidX.Core.App;
using Java.IO;
using LifeShieldApp.Services.Dns;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Platforms.Android.Services;

/// <summary>
/// Android System-Wide Local VPN Sinkhole Service ("Zero-Ad DNS Shield"):
/// - Configured with MTU 1500, IPv4 (10.0.0.2/32 -> DNS 10.0.0.1), IPv6 (fd00::2/128 -> DNS fd00::1)
/// - Routes exclusively Port 53 DNS packets into TUN (avoiding full-tunnel battery drain while passing normal TCP/UDP directly)
/// - Evaluates every QNAME against IFilterEngine.IsBlocked(qname) and forwards clean queries via DoH or protected 1.1.1.3 / 1.0.0.3 sockets.
/// </summary>
[Service(
    Name = "com.companyname.lifeshieldapp.ZeroAdVpnService",
    Permission = "android.permission.BIND_VPN_SERVICE",
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeSpecialUse)]
[IntentFilter(["android.net.VpnService"])]
public sealed class ZeroAdVpnService : VpnService
{
    public const string ActionStart = "com.companyname.lifeshieldapp.ACTION_START_ZEROAD_VPN";
    public const string ActionStop = "com.companyname.lifeshieldapp.ACTION_STOP_ZEROAD_VPN";
    public const string ZeroAdVpnActivePrefKey = "lifeshield_zero_ad_vpn_active";

    private const string NotificationChannelId = "lifeshield_zeroad_vpn_channel";
    private const int NotificationId = 4201;
    private const int MaxPacketBytes = 4096;

    private static readonly IPEndPoint[] FamilyUpstreamEndpoints =
    [
        new(IPAddress.Parse("1.1.1.3"), 53),
        new(IPAddress.Parse("1.0.0.3"), 53),
        new(IPAddress.Parse("185.228.168.168"), 53)
    ];

    private ParcelFileDescriptor? _tunInterface;
    private CancellationTokenSource? _loopCts;
    private Task? _packetLoopTask;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _stopped;

    private IDnsPacketInterceptionEngine? _engine;
    private IFilterEngine? _filterEngine;
    private AndroidVpnTunnelManager? _tunnelManager;
    private ILogger<ZeroAdVpnService>? _logger;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        ResolveServices();

        if (intent?.Action == ActionStop)
        {
            ShutdownTunnel(TunnelState.Stopped, "Zero-Ad VPN Shield stopped.");
            return StartCommandResult.NotSticky;
        }

        StartTunnel();
        return StartCommandResult.Sticky;
    }

    public override void OnRevoke()
    {
        ShutdownTunnel(TunnelState.Stopped, "VPN permission revoked by Android.");
        base.OnRevoke();
    }

    public override void OnDestroy()
    {
        ShutdownTunnel(TunnelState.Stopped, "Zero-Ad VPN service destroyed.");
        _writeLock.Dispose();
        base.OnDestroy();
    }

    private void ResolveServices()
    {
        var services = IPlatformApplication.Current?.Services;
        if (services is null)
        {
            return;
        }

        _engine ??= services.GetService<IDnsPacketInterceptionEngine>();
        _filterEngine ??= services.GetService<IFilterEngine>();
        _tunnelManager ??= services.GetService<IVpnTunnelManager>() as AndroidVpnTunnelManager;
        _logger ??= services.GetService<ILogger<ZeroAdVpnService>>();
    }

    private void StartTunnel()
    {
        if (_tunInterface is not null)
        {
            Preferences.Default.Set(ZeroAdVpnActivePrefKey, true);
            _tunnelManager?.NotifyState(TunnelState.Running, "Zero-Ad DNS Shield active (10.0.0.1 -> 1.1.1.3)");
            return;
        }

        try
        {
            Interlocked.Exchange(ref _stopped, 0);
            _tunnelManager?.NotifyState(TunnelState.Starting, "Starting Zero-Ad VPN TUN sinkhole...");

            EnsureNotificationChannel();
            var notification = BuildNotification();
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
            {
                StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
            }
            else
            {
                StartForeground(NotificationId, notification);
            }

            var builder = new Builder(this);
            builder.SetSession("LifeShield Zero-Ad DNS Shield");
            builder.SetMtu(1500);

            // IPv4 & IPv6 DNS-only TUN routing: captures OS DNS packets (10.0.0.1, fd00::1, 1.1.1.3, 1.0.0.3)
            // without capturing general TCP/UDP app streams, preventing full-tunnel battery drain.
            builder.AddAddress("10.0.0.2", 32);
            builder.AddDnsServer("10.0.0.1");
            builder.AddRoute("10.0.0.1", 32);
            builder.AddRoute("1.1.1.3", 32);
            builder.AddRoute("1.0.0.3", 32);

            builder.AddAddress("fd00::2", 128);
            builder.AddDnsServer("fd00::1");
            builder.AddRoute("fd00::1", 128);

            if (!string.IsNullOrWhiteSpace(PackageName))
            {
                builder.AddDisallowedApplication(PackageName);
            }

            _tunInterface = builder.Establish();
            if (_tunInterface is null)
            {
                ShutdownTunnel(TunnelState.Faulted, "Failed to establish Android VPN TUN descriptor.");
                return;
            }

            Preferences.Default.Set(ZeroAdVpnActivePrefKey, true);
            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;

            _packetLoopTask = Task.Run(async () =>
            {
                if (_filterEngine is not null)
                {
                    await _filterEngine.ReloadAsync(token).ConfigureAwait(false);
                }

                await RunTunPacketLoopAsync(_tunInterface, token).ConfigureAwait(false);
            }, token);

            _tunnelManager?.NotifyState(TunnelState.Running, "Zero-Ad DNS Shield active (10.0.0.2 -> 1.1.1.3)");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to start ZeroAdVpnService.");
            ShutdownTunnel(TunnelState.Faulted, $"Android Zero-Ad VPN error: {ex.Message}");
        }
    }

    private async Task RunTunPacketLoopAsync(ParcelFileDescriptor tun, CancellationToken cancellationToken)
    {
        if (_engine is null)
        {
            return;
        }

        using var input = new FileInputStream(tun.FileDescriptor);
        using var output = new FileOutputStream(tun.FileDescriptor);
        var readBuffer = new byte[MaxPacketBytes];
        var inFlightGate = new SemaphoreSlim(16, 16);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int bytesRead = await Task.Run(() => input.Read(readBuffer), cancellationToken).ConfigureAwait(false);
                if (bytesRead <= 0)
                {
                    continue;
                }

                byte[] packetCopy = readBuffer.AsSpan(0, bytesRead).ToArray();

                if (DnsPacketParser.TryExtractUdpDnsFromIpPacket(
                        packetCopy,
                        out int ipVersion,
                        out int ipHeaderLen,
                        out ushort srcPort,
                        out ushort dstPort,
                        out int dnsOffset,
                        out int dnsLength))
                {
                    await inFlightGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    _ = ProcessUdpDnsAsync(
                        packetCopy,
                        ipVersion,
                        ipHeaderLen,
                        srcPort,
                        dstPort,
                        dnsOffset,
                        dnsLength,
                        output,
                        inFlightGate,
                        cancellationToken);
                    continue;
                }

                if (DnsPacketParser.TryExtractTcpDnsFromIpPacket(
                        packetCopy,
                        out int tcpIpVersion,
                        out int tcpIpHeaderLen,
                        out ushort tcpSrcPort,
                        out ushort tcpDstPort,
                        out uint seqNum,
                        out uint ackNum,
                        out byte tcpFlags,
                        out int payloadOffset,
                        out int payloadLength))
                {
                    await inFlightGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    _ = ProcessTcpDnsAsync(
                        packetCopy,
                        tcpIpVersion,
                        tcpIpHeaderLen,
                        tcpSrcPort,
                        tcpDstPort,
                        seqNum,
                        ackNum,
                        tcpFlags,
                        payloadOffset,
                        payloadLength,
                        output,
                        inFlightGate,
                        cancellationToken);
                }
            }
        }
        catch (System.OperationCanceledException)
        {
            // Expected on VPN shutdown.
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Zero-Ad TUN packet loop exited with error.");
            ShutdownTunnel(TunnelState.Faulted, $"TUN I/O error: {ex.Message}");
        }
        finally
        {
            inFlightGate.Dispose();
        }
    }

    private async Task ProcessUdpDnsAsync(
        byte[] requestIpPacket,
        int ipVersion,
        int ipHeaderLength,
        ushort srcPort,
        ushort dstPort,
        int dnsOffset,
        int dnsLength,
        FileOutputStream output,
        SemaphoreSlim inFlightGate,
        CancellationToken cancellationToken)
    {
        try
        {
            var dnsResponseBuffer = new byte[MaxPacketBytes];
            int dnsRespLen = await ResolveFilteredDnsAsync(
                requestIpPacket.AsMemory(dnsOffset, dnsLength),
                dnsResponseBuffer.AsMemory(),
                cancellationToken).ConfigureAwait(false);

            if (dnsRespLen <= 0)
            {
                return;
            }

            var outIpPacket = new byte[MaxPacketBytes];
            if (!DnsPacketParser.TryBuildUdpIpReplyPacket(
                    requestIpPacket,
                    ipVersion,
                    ipHeaderLength,
                    srcPort,
                    dstPort,
                    dnsResponseBuffer.AsSpan(0, dnsRespLen),
                    outIpPacket,
                    out int outIpLength))
            {
                return;
            }

            await WriteTunPacketAsync(output, outIpPacket, outIpLength, cancellationToken).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException)
        {
            // Expected on stop.
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to process UDP DNS packet.");
        }
        finally
        {
            inFlightGate.Release();
        }
    }

    private async Task ProcessTcpDnsAsync(
        byte[] requestIpPacket,
        int ipVersion,
        int ipHeaderLength,
        ushort srcPort,
        ushort dstPort,
        uint clientSeq,
        uint clientAck,
        byte tcpFlags,
        int payloadOffset,
        int payloadLength,
        FileOutputStream output,
        SemaphoreSlim inFlightGate,
        CancellationToken cancellationToken)
    {
        try
        {
            const byte FlagFin = 0x01;
            const byte FlagSyn = 0x02;
            const byte FlagRst = 0x04;
            const byte FlagPsh = 0x08;
            const byte FlagAck = 0x10;

            if ((tcpFlags & FlagRst) != 0)
            {
                return;
            }

            var outIpPacket = new byte[MaxPacketBytes];

            if ((tcpFlags & FlagSyn) != 0)
            {
                uint serverSeq = (uint)Random.Shared.Next(1000, 900000);
                if (DnsPacketParser.TryBuildTcpIpReplyPacket(
                        requestIpPacket,
                        ipVersion,
                        ipHeaderLength,
                        srcPort,
                        dstPort,
                        serverSeq,
                        clientSeq + 1,
                        FlagSyn | FlagAck,
                        ReadOnlySpan<byte>.Empty,
                        outIpPacket,
                        out int synAckLen))
                {
                    await WriteTunPacketAsync(output, outIpPacket, synAckLen, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if ((tcpFlags & FlagFin) != 0)
            {
                if (DnsPacketParser.TryBuildTcpIpReplyPacket(
                        requestIpPacket,
                        ipVersion,
                        ipHeaderLength,
                        srcPort,
                        dstPort,
                        clientAck,
                        clientSeq + 1,
                        FlagAck,
                        ReadOnlySpan<byte>.Empty,
                        outIpPacket,
                        out int finAckLen))
                {
                    await WriteTunPacketAsync(output, outIpPacket, finAckLen, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if (payloadLength <= 2)
            {
                return;
            }

            int dnsLen = BinaryPrimitives.ReadUInt16BigEndian(requestIpPacket.AsSpan(payloadOffset, 2));
            if (dnsLen <= DnsPacketParser.DnsHeaderLength || payloadOffset + 2 + dnsLen > requestIpPacket.Length)
            {
                return;
            }

            var dnsResponseBuffer = new byte[MaxPacketBytes];
            int dnsRespLen = await ResolveFilteredDnsAsync(
                requestIpPacket.AsMemory(payloadOffset + 2, dnsLen),
                dnsResponseBuffer.AsMemory(),
                cancellationToken).ConfigureAwait(false);

            if (dnsRespLen <= 0 || 2 + dnsRespLen > MaxPacketBytes - 64)
            {
                return;
            }

            byte[] tcpResponsePayload = new byte[2 + dnsRespLen];
            BinaryPrimitives.WriteUInt16BigEndian(tcpResponsePayload.AsSpan(0, 2), (ushort)dnsRespLen);
            dnsResponseBuffer.AsSpan(0, dnsRespLen).CopyTo(tcpResponsePayload.AsSpan(2));

            if (DnsPacketParser.TryBuildTcpIpReplyPacket(
                    requestIpPacket,
                    ipVersion,
                    ipHeaderLength,
                    srcPort,
                    dstPort,
                    clientAck,
                    clientSeq + (uint)payloadLength,
                    FlagPsh | FlagAck | FlagFin,
                    tcpResponsePayload,
                    outIpPacket,
                    out int tcpOutLen))
            {
                await WriteTunPacketAsync(output, outIpPacket, tcpOutLen, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (System.OperationCanceledException)
        {
            // Expected on stop.
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to process TCP/53 DNS packet.");
        }
        finally
        {
            inFlightGate.Release();
        }
    }

    private async ValueTask<int> ResolveFilteredDnsAsync(
        ReadOnlyMemory<byte> requestDns,
        Memory<byte> responseBuffer,
        CancellationToken cancellationToken)
    {
        if (_engine is null)
        {
            return 0;
        }

        // ProcessDnsMessageAsync parses QNAME, evaluates IFilterEngine (returning 0.0.0.0 / :: if blocked),
        // updates TotalAdsBlocked metrics, and forwards allowed queries upstream to 1.1.1.3 DoH.
        int len = await _engine.ProcessDnsMessageAsync(requestDns, responseBuffer, cancellationToken).ConfigureAwait(false);
        if (len > 0)
        {
            return len;
        }

        // Double-check explicit IsBlocked before raw UDP fallback so blocked queries never leak upstream.
        if (DnsPacketParser.TryParseDnsQuery(requestDns.Span, out var parsed)
            && _filterEngine is not null
            && _filterEngine.IsBlocked(parsed.NormalizedDomain)
            && DnsPacketParser.TryBuildSinkholeResponse(requestDns.Span, parsed, responseBuffer.Span, out int sinkLen))
        {
            return sinkLen;
        }

        return await ForwardProtectedFamilyUdpAsync(requestDns, responseBuffer, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ForwardProtectedFamilyUdpAsync(
        ReadOnlyMemory<byte> query,
        Memory<byte> responseBuffer,
        CancellationToken cancellationToken)
    {
        foreach (IPEndPoint endpoint in FamilyUpstreamEndpoints)
        {
            try
            {
                using var udpSocket = new global::System.Net.Sockets.Socket(
                    AddressFamily.InterNetwork,
                    global::System.Net.Sockets.SocketType.Dgram,
                    ProtocolType.Udp);

                if (udpSocket.SafeHandle is { } safeHandle && !Protect((int)safeHandle.DangerousGetHandle()))
                {
                    continue;
                }

                udpSocket.ReceiveTimeout = 2500;
                udpSocket.SendTimeout = 2500;

                await udpSocket.SendToAsync(query, SocketFlags.None, endpoint, cancellationToken).ConfigureAwait(false);
                var result = await udpSocket.ReceiveFromAsync(responseBuffer, SocketFlags.None, endpoint, cancellationToken).ConfigureAwait(false);
                if (result.ReceivedBytes >= DnsPacketParser.DnsHeaderLength)
                {
                    return result.ReceivedBytes;
                }
            }
            catch
            {
                // Try next Cloudflare Family / CleanBrowsing upstream.
            }
        }

        return 0;
    }

    private async Task WriteTunPacketAsync(
        FileOutputStream output,
        byte[] packet,
        int length,
        CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            output.Write(packet, 0, length);
            output.Flush();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void ShutdownTunnel(TunnelState finalState, string statusDetail)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        Preferences.Default.Set(ZeroAdVpnActivePrefKey, false);

        try
        {
            _loopCts?.Cancel();
            _loopCts?.Dispose();
            _loopCts = null;

            _tunInterface?.Close();
            _tunInterface?.Dispose();
            _tunInterface = null;
        }
        catch
        {
            // Best-effort TUN cleanup.
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(24))
        {
            StopForeground(StopForegroundFlags.Remove);
        }
        else
        {
#pragma warning disable CA1422
            StopForeground(true);
#pragma warning restore CA1422
        }

        _tunnelManager?.NotifyState(finalState, statusDetail);
        StopSelf();
    }

    private void EnsureNotificationChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }

        if (GetSystemService(NotificationService) is not NotificationManager manager)
        {
            return;
        }

        if (manager.GetNotificationChannel(NotificationChannelId) is not null)
        {
            return;
        }

        var channel = new NotificationChannel(
            NotificationChannelId,
            "LifeShield Zero-Ad DNS Shield",
            NotificationImportance.Low)
        {
            Description = "Device-wide local VPN DNS sinkhole blocking ads, Spotify/YouTube trackers, and 18+ hosts."
        };
        channel.SetSound(null, null);
        manager.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification()
    {
        var launchIntent = PackageManager?.GetLaunchIntentForPackage(PackageName ?? string.Empty);
        PendingIntent? pendingIntent = launchIntent is null
            ? null
            : PendingIntent.GetActivity(
                this,
                0,
                launchIntent,
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var builder = new NotificationCompat.Builder(this, NotificationChannelId);
        builder.SetContentTitle("Zero-Ad DNS Shield Active");
        builder.SetContentText("Filtering ads, trackers & 18+ domains (10.0.0.1 -> 1.1.1.3)");
        builder.SetSmallIcon(global::Android.Resource.Drawable.IcLockLock);
        builder.SetOngoing(true);
        builder.SetPriority((int)NotificationPriority.Low);

        if (pendingIntent is not null)
        {
            builder.SetContentIntent(pendingIntent);
        }

        return builder.Build() ?? throw new InvalidOperationException("Failed to build foreground Zero-Ad VPN notification.");
    }
}
