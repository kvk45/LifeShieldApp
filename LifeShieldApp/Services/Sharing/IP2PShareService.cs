namespace LifeShieldApp.Services.Sharing;

public sealed record SharedFileEntry(
    int Index,
    string FileName,
    long SizeBytes,
    string RelativeEndpoint)
{
    public string SizeDisplay => FormatBytes(SizeBytes);

    internal static string FormatBytes(long bytes) => bytes switch
    {
        <= 0 => "0 B",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.0} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB"
    };
}

public sealed record SharePayload(
    string SessionId,
    string DeviceName,
    string HostIp,
    int HttpPort,
    string Token,
    IReadOnlyList<SharedFileEntry> Files)
{
    public long TotalSizeBytes => Files.Sum(f => f.SizeBytes);

    public string SummaryDisplay =>
        $"{Files.Count} file(s) • {SharedFileEntry.FormatBytes(TotalSizeBytes)} • http://{HostIp}:{HttpPort}";
}

public sealed record PeerDiscoveryDevice(
    string SessionId,
    string DeviceName,
    string HostIp,
    int HttpPort,
    int FileCount,
    long TotalSizeBytes,
    string PayloadJson,
    DateTimeOffset LastSeenUtc)
{
    public string SubtitleDisplay =>
        $"{HostIp}:{HttpPort} • {FileCount} file(s) ({SharedFileEntry.FormatBytes(TotalSizeBytes)})";
}

public sealed record ShareSessionState(
    SharePayload Payload,
    string PayloadJson,
    byte[] QrPngBytes);

public sealed record P2PTransferProgress(
    int CurrentFileIndex,
    int TotalFiles,
    double FileProgress,
    string FileName);

/// <summary>
/// Dual-mode Wi-Fi LAN &amp; QR P2P media transfer service:
/// Mode A encodes an HTTP endpoint + token via QRCoder; Mode B broadcasts and discovers peers on UDP port 45454.
/// </summary>
public interface IP2PShareService : IAsyncDisposable
{
    ShareSessionState? CurrentSession { get; }

    Task<ShareSessionState> StartSharingAsync(
        IReadOnlyList<string> filePaths,
        CancellationToken cancellationToken = default);

    Task StopSharingAsync();

    Task StartDiscoveryAsync(
        Action<PeerDiscoveryDevice> onPeerDiscovered,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ReceiveFromPayloadAsync(
        string payloadJson,
        IProgress<P2PTransferProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
