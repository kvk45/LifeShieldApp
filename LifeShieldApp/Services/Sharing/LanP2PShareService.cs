using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using QRCoder;

namespace LifeShieldApp.Services.Sharing;

/// <summary>
/// High-speed local Wi-Fi P2P transfer engine using HttpListener (with automatic raw TcpListener fallback
/// when Windows non-admin URLACL blocks wildcard HttpListener prefixes), UDP port 45454 beacon discovery,
/// and QRCoder PNG generation.
/// </summary>
public sealed class LanP2PShareService : IP2PShareService
{
    public const int DiscoveryUdpPort = 45454;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ILogger<LanP2PShareService> _logger;
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromMinutes(30) };

    private CancellationTokenSource? _sessionCts;
    private HttpListener? _httpListener;
    private TcpListener? _fallbackTcpListener;
    private Task? _serverLoopTask;
    private Task? _broadcastLoopTask;
    private IReadOnlyList<string> _sharedFilePaths = [];

    public ShareSessionState? CurrentSession { get; private set; }

    private sealed record UdpBeaconPacket(
        string App,
        string SessionId,
        string DeviceName,
        string HostIp,
        int HttpPort,
        int FileCount,
        long TotalSizeBytes,
        string PayloadJson);

    public LanP2PShareService(ILogger<LanP2PShareService> logger)
    {
        _logger = logger;
    }

    public async Task<ShareSessionState> StartSharingAsync(
        IReadOnlyList<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        await StopSharingAsync().ConfigureAwait(false);

        var validPaths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (validPaths.Length == 0)
        {
            throw new InvalidOperationException("Select at least one existing media file to share.");
        }

        _sharedFilePaths = validPaths;
        _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = _sessionCts.Token;

        string localIp = ResolveLanIPv4Address();
        int port = ReserveFreeTcpPort();
        string sessionId = Guid.NewGuid().ToString("N")[..12];
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        string deviceName = DeviceInfo.Current.Name;
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            deviceName = Environment.MachineName;
        }

        var entries = validPaths.Select((path, index) =>
        {
            var info = new FileInfo(path);
            return new SharedFileEntry(
                Index: index,
                FileName: info.Name,
                SizeBytes: info.Length,
                RelativeEndpoint: $"/file/{index}");
        }).ToArray();

        var payload = new SharePayload(
            SessionId: sessionId,
            DeviceName: deviceName,
            HostIp: localIp,
            HttpPort: port,
            Token: token,
            Files: entries);

        string payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        byte[] qrBytes = GenerateQrPngBytes(payloadJson);

        bool startedHttpListener = TryStartHttpListener(port);
        if (startedHttpListener)
        {
            _serverLoopTask = Task.Run(() => RunHttpListenerLoopAsync(ct), ct);
        }
        else
        {
            StartFallbackTcpHttpServer(port);
            _serverLoopTask = Task.Run(() => RunFallbackTcpLoopAsync(ct), ct);
        }

        _broadcastLoopTask = Task.Run(() => RunUdpBeaconLoopAsync(payload, payloadJson, ct), ct);

        CurrentSession = new ShareSessionState(payload, payloadJson, qrBytes);
        return CurrentSession;
    }

    public async Task StopSharingAsync()
    {
        var cts = _sessionCts;
        _sessionCts = null;
        CurrentSession = null;
        _sharedFilePaths = [];

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation exceptions on shutdown
            }
            cts.Dispose();
        }

        try
        {
            _httpListener?.Stop();
            _httpListener?.Close();
        }
        catch
        {
            // Ignore shutdown errors
        }
        _httpListener = null;

        try
        {
            _fallbackTcpListener?.Stop();
        }
        catch
        {
            // Ignore shutdown errors
        }
        _fallbackTcpListener = null;

        if (_serverLoopTask is not null)
        {
            try { await _serverLoopTask.ConfigureAwait(false); } catch { }
            _serverLoopTask = null;
        }

        if (_broadcastLoopTask is not null)
        {
            try { await _broadcastLoopTask.ConfigureAwait(false); } catch { }
            _broadcastLoopTask = null;
        }
    }

    public async Task StartDiscoveryAsync(
        Action<PeerDiscoveryDevice> onPeerDiscovered,
        CancellationToken cancellationToken)
    {
        using var udp = new UdpClient();
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryUdpPort));
        udp.EnableBroadcast = true;

        using var reg = cancellationToken.Register(() =>
        {
            try { udp.Close(); } catch { }
        });

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                string raw = Encoding.UTF8.GetString(result.Buffer);
                var beacon = JsonSerializer.Deserialize<UdpBeaconPacket>(raw, JsonOptions);
                if (beacon is null || !string.Equals(beacon.App, "LifeShieldP2P", StringComparison.Ordinal))
                {
                    continue;
                }

                if (CurrentSession is not null &&
                    string.Equals(beacon.SessionId, CurrentSession.Payload.SessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                string effectiveIp = !string.IsNullOrWhiteSpace(beacon.HostIp) && beacon.HostIp != "127.0.0.1"
                    ? beacon.HostIp
                    : result.RemoteEndPoint.Address.ToString();

                var device = new PeerDiscoveryDevice(
                    SessionId: beacon.SessionId,
                    DeviceName: beacon.DeviceName,
                    HostIp: effectiveIp,
                    HttpPort: beacon.HttpPort,
                    FileCount: beacon.FileCount,
                    TotalSizeBytes: beacon.TotalSizeBytes,
                    PayloadJson: beacon.PayloadJson,
                    LastSeenUtc: DateTimeOffset.UtcNow);

                onPeerDiscovered(device);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Ignored malformed UDP beacon packet.");
            }
        }
    }

    public async Task<IReadOnlyList<string>> ReceiveFromPayloadAsync(
        string payloadJson,
        IProgress<P2PTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Deserialize<SharePayload>(payloadJson, JsonOptions)
            ?? throw new InvalidDataException("Invalid share payload QR/JSON format.");

        if (payload.Files is null || payload.Files.Count == 0)
        {
            throw new InvalidOperationException("The sender share session contains no files.");
        }

        string receiveDir = ResolveSharedDownloadsDirectory();
        Directory.CreateDirectory(receiveDir);

        var savedPaths = new List<string>(payload.Files.Count);
        int totalFiles = payload.Files.Count;

        for (int i = 0; i < totalFiles; i++)
        {
            var entry = payload.Files[i];
            string cleanName = SanitizeFileName(entry.FileName);
            string destPath = GetUniqueDestinationPath(receiveDir, cleanName);
            string tempPath = destPath + ".part";

            string url = $"http://{payload.HostIp}:{payload.HttpPort}{entry.RelativeEndpoint}?token={Uri.EscapeDataString(payload.Token)}";

            try
            {
                using var response = await _httpClient.GetAsync(
                    url,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);

                response.EnsureSuccessStatusCode();

                long totalBytes = response.Content.Headers.ContentLength ?? entry.SizeBytes;
                await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

                byte[] buffer = new byte[65536];
                long received = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    received += read;

                    double fileProgress = totalBytes > 0 ? Math.Clamp((double)received / totalBytes, 0, 1) : 0;
                    progress?.Report(new P2PTransferProgress(i + 1, totalFiles, fileProgress, cleanName));
                }
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }

            if (File.Exists(destPath))
            {
                File.Delete(destPath);
            }
            File.Move(tempPath, destPath);
            NotifyOsMediaScanner(destPath);
            savedPaths.Add(destPath);
        }

        return savedPaths;
    }

    private bool TryStartHttpListener(int port)
    {
        try
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://+:{port}/");
            listener.Start();
            _httpListener = listener;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(
                ex,
                "HttpListener wildcard prefix unavailable ({Message}); activating zero-config TcpListener HTTP responder on port {Port}.",
                ex.Message,
                port);
            return false;
        }
    }

    private void StartFallbackTcpHttpServer(int port)
    {
        var tcp = new TcpListener(IPAddress.Any, port);
        tcp.Start();
        _fallbackTcpListener = tcp;
    }

    private async Task RunHttpListenerLoopAsync(CancellationToken ct)
    {
        var listener = _httpListener;
        if (listener is null)
        {
            return;
        }

        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            try
            {
                var context = await listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleHttpListenerContextAsync(context, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "HttpListener accept error.");
            }
        }
    }

    private async Task HandleHttpListenerContextAsync(HttpListenerContext context, CancellationToken ct)
    {
        try
        {
            string? expectedToken = CurrentSession?.Payload.Token;
            string? providedToken = context.Request.QueryString["token"];
            if (string.IsNullOrEmpty(expectedToken) || !string.Equals(expectedToken, providedToken, StringComparison.Ordinal))
            {
                context.Response.StatusCode = 403;
                context.Response.Close();
                return;
            }

            string path = context.Request.Url?.AbsolutePath ?? string.Empty;
            if (!TryParseFileIndex(path, out int idx) || idx < 0 || idx >= _sharedFilePaths.Count)
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                return;
            }

            string filePath = _sharedFilePaths[idx];
            if (!File.Exists(filePath))
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                return;
            }

            var fileInfo = new FileInfo(filePath);
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength64 = fileInfo.Length;
            context.Response.AddHeader("Content-Disposition", $"attachment; filename=\"{fileInfo.Name}\"");

            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            await fs.CopyToAsync(context.Response.OutputStream, 65536, ct).ConfigureAwait(false);
            context.Response.Close();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "HttpListener file transfer ended.");
            try { context.Response.Abort(); } catch { }
        }
    }

    private async Task RunFallbackTcpLoopAsync(CancellationToken ct)
    {
        var tcp = _fallbackTcpListener;
        if (tcp is null)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await tcp.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleFallbackTcpClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Fallback TcpListener accept error.");
            }
        }
    }

    private async Task HandleFallbackTcpClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        await using (var netStream = client.GetStream())
        {
            try
            {
                using var reader = new StreamReader(netStream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                string? requestLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    return;
                }

                // Drain headers until blank line
                while (true)
                {
                    string? header = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(header))
                    {
                        break;
                    }
                }

                string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !parts[0].Equals("GET", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteStatusOnlyAsync(netStream, 405, "Method Not Allowed", ct).ConfigureAwait(false);
                    return;
                }

                string target = parts[1];
                int qIdx = target.IndexOf('?', StringComparison.Ordinal);
                string path = qIdx >= 0 ? target[..qIdx] : target;
                string query = qIdx >= 0 ? target[(qIdx + 1)..] : string.Empty;

                string? token = ExtractQueryParam(query, "token");
                string? expectedToken = CurrentSession?.Payload.Token;
                if (string.IsNullOrEmpty(expectedToken) || !string.Equals(expectedToken, token, StringComparison.Ordinal))
                {
                    await WriteStatusOnlyAsync(netStream, 403, "Forbidden", ct).ConfigureAwait(false);
                    return;
                }

                if (!TryParseFileIndex(path, out int idx) || idx < 0 || idx >= _sharedFilePaths.Count)
                {
                    await WriteStatusOnlyAsync(netStream, 404, "Not Found", ct).ConfigureAwait(false);
                    return;
                }

                string filePath = _sharedFilePaths[idx];
                if (!File.Exists(filePath))
                {
                    await WriteStatusOnlyAsync(netStream, 404, "Not Found", ct).ConfigureAwait(false);
                    return;
                }

                var fileInfo = new FileInfo(filePath);
                string headers =
                    $"HTTP/1.1 200 OK\r\n" +
                    $"Content-Type: application/octet-stream\r\n" +
                    $"Content-Length: {fileInfo.Length}\r\n" +
                    $"Content-Disposition: attachment; filename=\"{fileInfo.Name}\"\r\n" +
                    $"Connection: close\r\n\r\n";

                byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
                await netStream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

                await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                await fs.CopyToAsync(netStream, 65536, ct).ConfigureAwait(false);
                await netStream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Fallback HTTP stream ended.");
            }
        }
    }

    private async Task RunUdpBeaconLoopAsync(SharePayload payload, string payloadJson, CancellationToken ct)
    {
        using var udp = new UdpClient { EnableBroadcast = true };
        var beacon = new UdpBeaconPacket(
            App: "LifeShieldP2P",
            SessionId: payload.SessionId,
            DeviceName: payload.DeviceName,
            HostIp: payload.HostIp,
            HttpPort: payload.HttpPort,
            FileCount: payload.Files.Count,
            TotalSizeBytes: payload.TotalSizeBytes,
            PayloadJson: payloadJson);

        byte[] packetBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(beacon, JsonOptions));
        var broadcastEndpoint = new IPEndPoint(IPAddress.Broadcast, DiscoveryUdpPort);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await udp.SendAsync(packetBytes, packetBytes.Length, broadcastEndpoint).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "UDP beacon broadcast skipped.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1200), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static byte[] GenerateQrPngBytes(string payloadJson)
    {
        using var generator = new QRCodeGenerator();
        using var qrData = generator.CreateQrCode(payloadJson, QRCodeGenerator.ECCLevel.M);
        using var pngQr = new PngByteQRCode(qrData);
        return pngQr.GetGraphic(10);
    }

    private static int ReserveFreeTcpPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private static string ResolveLanIPv4Address()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var unicast in ni.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    string ip = unicast.Address.ToString();
                    if (!ip.StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        return ip;
                    }
                }
            }
        }
        catch
        {
            // Fall through
        }

        return "127.0.0.1";
    }

    private static string ResolveSharedDownloadsDirectory()
    {
#if ANDROID
#pragma warning disable CA1422
        string? publicDir = Android.OS.Environment
            .GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryDownloads)?
            .AbsolutePath;
#pragma warning restore CA1422
        string root = !string.IsNullOrWhiteSpace(publicDir) ? publicDir : FileSystem.AppDataDirectory;
        return Path.Combine(root, "LifeShield_Shared");
#elif WINDOWS
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        string root = !string.IsNullOrWhiteSpace(videos) ? videos : FileSystem.AppDataDirectory;
        return Path.Combine(root, "LifeShield_Shared");
#else
        return Path.Combine(FileSystem.AppDataDirectory, "LifeShield_Shared");
#endif
    }

    private static void NotifyOsMediaScanner(string filePath)
    {
#if ANDROID
        try
        {
            Android.Media.MediaScannerConnection.ScanFile(
                Android.App.Application.Context,
                new[] { filePath },
                null,
                null);
        }
        catch
        {
            // Ignore scanner failures
        }
#else
        _ = filePath;
#endif
    }

    private static bool TryParseFileIndex(string path, out int index)
    {
        index = -1;
        if (!path.StartsWith("/file/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return int.TryParse(path.AsSpan("/file/".Length), out index);
    }

    private static string? ExtractQueryParam(string query, string key)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            if (pair[..eq].Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return null;
    }

    private static async Task WriteStatusOnlyAsync(Stream stream, int code, string reason, CancellationToken ct)
    {
        byte[] bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name)
        {
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        }
        return sb.Length == 0 ? "shared_media.mp4" : sb.ToString();
    }

    private static string GetUniqueDestinationPath(string dir, string fileName)
    {
        string candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        int n = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            n++;
        }
        return candidate;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopSharingAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }
}
