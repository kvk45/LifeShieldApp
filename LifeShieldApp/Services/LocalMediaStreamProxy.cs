using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services;

/// <summary>
/// Loopback-only HTTP 1.1 Range proxy (`http://127.0.0.1:{port}/stream/{id}`) designed for WinUI MediaPlayerElement
/// and ExoPlayer so YouTube adaptive/muxed URLs stream with exact User-Agent headers, paced 2 MB HTTP 206 chunks,
/// and transparent mid-stream byte-offset recovery (eliminating 2-3 second artificial EOF skips).
/// </summary>
public sealed class LocalMediaStreamProxy : ILocalMediaStreamProxy
{
    private const long UpstreamChunkBytes = 2 * 1024 * 1024;
    private const int CopyBufferBytes = 64 * 1024;
    private const int MaxRegisteredStreams = 64;

    private sealed record RegisteredStream(
        string Id,
        string RemoteUrl,
        string UserAgent,
        string ContentType,
        long KnownContentLength,
        DateTimeOffset RegisteredAt);

    private readonly ILogger<LocalMediaStreamProxy> _logger;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, RegisteredStream> _streamsById = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _idByUrlAndUa = new(StringComparer.Ordinal);
    private readonly Lock _listenerLock = new();

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _port;
    private bool _disposed;

    public LocalMediaStreamProxy(ILogger<LocalMediaStreamProxy> logger)
    {
        _logger = logger;
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(8),
            MaxConnectionsPerServer = 8,
            AutomaticDecompression = DecompressionMethods.None
        };

        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public string RegisterStream(
        string remoteUrl,
        string userAgent,
        string contentType = "video/mp4",
        long knownContentLength = 0)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl) ||
            !Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.IsLoopback)
        {
            return remoteUrl;
        }

        EnsureStarted();
        if (_port <= 0)
        {
            return remoteUrl;
        }

        string effectiveUa = string.IsNullOrWhiteSpace(userAgent)
            ? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36"
            : userAgent;
        string key = $"{effectiveUa}|{remoteUrl}";

        if (_idByUrlAndUa.TryGetValue(key, out string? existingId) &&
            _streamsById.ContainsKey(existingId))
        {
            return $"http://127.0.0.1:{_port}/stream/{existingId}";
        }

        TrimCacheIfNeeded();

        string id = Guid.NewGuid().ToString("N")[..16];
        var entry = new RegisteredStream(
            id,
            remoteUrl,
            effectiveUa,
            string.IsNullOrWhiteSpace(contentType) ? "video/mp4" : contentType,
            Math.Max(0, knownContentLength),
            DateTimeOffset.UtcNow);

        _streamsById[id] = entry;
        _idByUrlAndUa[key] = id;

        return $"http://127.0.0.1:{_port}/stream/{id}";
    }

    private void EnsureStarted()
    {
        if (_disposed || _port > 0)
        {
            return;
        }

        lock (_listenerLock)
        {
            if (_disposed || _port > 0)
            {
                return;
            }

            try
            {
                int port = AllocateLoopbackPort();
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                listener.Start();

                _port = port;
                _listener = listener;
                _cts = new CancellationTokenSource();
                _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LocalMediaStreamProxy could not bind loopback HTTP listener; falling back to direct URI.");
                _port = 0;
            }
        }
    }

    private static int AllocateLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext? context = null;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Proxy listener accept error.");
                continue;
            }

            if (context is not null)
            {
                _ = Task.Run(() => HandleRequestAsync(context, cancellationToken), cancellationToken);
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        try
        {
            string path = context.Request.Url?.AbsolutePath ?? string.Empty;
            const string prefix = "/stream/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                return;
            }

            string id = path[prefix.Length..].Trim('/');
            if (!_streamsById.TryGetValue(id, out var entry))
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                return;
            }

            if (string.Equals(context.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                await HandleHeadAsync(context, entry, cancellationToken).ConfigureAwait(false);
                return;
            }

            await StreamRangeLoopAsync(context, entry, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SafeCloseResponse(context);
        }
        catch (HttpListenerException)
        {
            // Expected when MediaPlayer aborts or seeks.
            SafeCloseResponse(context);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "LocalMediaStreamProxy request terminated.");
            SafeCloseResponse(context);
        }
    }

    private async Task HandleHeadAsync(
        HttpListenerContext context,
        RegisteredStream entry,
        CancellationToken cancellationToken)
    {
        long? totalLength = entry.KnownContentLength > 0 ? entry.KnownContentLength : null;
        if (totalLength is null)
        {
            using var probe = CreateUpstreamRequest(entry, 0, 1);
            using var resp = await _httpClient.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            totalLength = ExtractTotalLength(resp, null);
        }

        context.Response.StatusCode = 200;
        context.Response.ContentType = entry.ContentType;
        context.Response.AddHeader("Accept-Ranges", "bytes");
        if (totalLength is > 0)
        {
            context.Response.ContentLength64 = totalLength.Value;
        }
        context.Response.Close();
    }

    private async Task StreamRangeLoopAsync(
        HttpListenerContext context,
        RegisteredStream entry,
        CancellationToken cancellationToken)
    {
        string? rangeHeader = context.Request.Headers["Range"];
        bool hasRange = TryParseByteRange(rangeHeader, out long reqStart, out long? reqEnd);
        if (!hasRange)
        {
            reqStart = 0;
            reqEnd = null;
        }

        long knownTotal = entry.KnownContentLength > 0 ? entry.KnownContentLength : -1;
        long cursor = reqStart;
        bool headersWritten = false;
        long? expectedEnd = reqEnd;
        byte[] buffer = new byte[CopyBufferBytes];

        while (!cancellationToken.IsCancellationRequested)
        {
            if (knownTotal > 0 && cursor >= knownTotal)
            {
                break;
            }

            long chunkEnd = expectedEnd.HasValue
                ? Math.Min(cursor + UpstreamChunkBytes - 1, expectedEnd.Value)
                : cursor + UpstreamChunkBytes - 1;

            if (knownTotal > 0)
            {
                chunkEnd = Math.Min(chunkEnd, knownTotal - 1);
            }

            if (chunkEnd < cursor)
            {
                break;
            }

            bool chunkCompleted = false;
            for (int attempt = 0; attempt < 3 && !chunkCompleted; attempt++)
            {
                try
                {
                    bool minimalHeaders = attempt > 0;
                    using var upstreamReq = CreateUpstreamRequest(entry, cursor, chunkEnd, minimalHeaders);
                    using var upstreamResp = await _httpClient
                        .SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false);

                    if (upstreamResp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        chunkCompleted = true;
                        cursor = knownTotal > 0 ? knownTotal : cursor;
                        break;
                    }

                    if (upstreamResp.StatusCode == HttpStatusCode.Forbidden && attempt < 2)
                    {
                        await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (!upstreamResp.IsSuccessStatusCode)
                    {
                        if (attempt == 2 && !headersWritten)
                        {
                            context.Response.StatusCode = (int)upstreamResp.StatusCode;
                            context.Response.Close();
                            return;
                        }

                        await Task.Delay(80, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    long? parsedTotal = ExtractTotalLength(upstreamResp, knownTotal > 0 ? knownTotal : null);
                    if (parsedTotal is > 0)
                    {
                        knownTotal = parsedTotal.Value;
                        if (expectedEnd is null)
                        {
                            expectedEnd = knownTotal - 1;
                        }
                    }

                    if (!headersWritten)
                    {
                        headersWritten = true;
                        string respType = upstreamResp.Content.Headers.ContentType?.MediaType ?? entry.ContentType;
                        context.Response.ContentType = respType;
                        context.Response.AddHeader("Accept-Ranges", "bytes");

                        if (hasRange && knownTotal > 0)
                        {
                            long endByte = Math.Min(expectedEnd ?? (knownTotal - 1), knownTotal - 1);
                            context.Response.StatusCode = 206;
                            context.Response.AddHeader("Content-Range", $"bytes {reqStart}-{endByte}/{knownTotal}");
                            context.Response.ContentLength64 = Math.Max(0, endByte - reqStart + 1);
                        }
                        else if (knownTotal > 0)
                        {
                            context.Response.StatusCode = 200;
                            context.Response.ContentLength64 = knownTotal;
                        }
                        else
                        {
                            context.Response.StatusCode = 200;
                            context.Response.SendChunked = true;
                        }
                    }

                    await using var netStream = await upstreamResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    long bytesInSlice = 0;
                    while (true)
                    {
                        int read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        await context.Response.OutputStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        cursor += read;
                        bytesInSlice += read;
                    }

                    // If YouTube closed upstream stream early without delivering anything, retry after brief backoff.
                    if (bytesInSlice == 0 && (knownTotal <= 0 || cursor < knownTotal))
                    {
                        await Task.Delay(80, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    chunkCompleted = true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (HttpListenerException)
                {
                    // Downstream MediaPlayer disconnected (seek or video switch).
                    return;
                }
                catch (Exception) when (attempt < 2)
                {
                    await Task.Delay(90, cancellationToken).ConfigureAwait(false);
                }
            }

            if (expectedEnd.HasValue && cursor > expectedEnd.Value)
            {
                break;
            }

            if (knownTotal <= 0 && !chunkCompleted)
            {
                break;
            }
        }

        SafeCloseResponse(context);
    }

    private static HttpRequestMessage CreateUpstreamRequest(RegisteredStream entry, long start, long end, bool omitReferer = false)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, entry.RemoteUrl);
        if (!omitReferer)
        {
            req.Headers.TryAddWithoutValidation("User-Agent", entry.UserAgent);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.youtube.com/");
        }
        else
        {
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        }
        req.Headers.Range = new RangeHeaderValue(start, end);

        if (Preferences.Default.Get(ParentalControlService.ParentalShieldPreferenceKey, false))
        {
            req.Headers.TryAddWithoutValidation("YouTube-Restrict", "Strict");
        }

        return req;
    }

    private static long? ExtractTotalLength(HttpResponseMessage resp, long? fallback)
    {
        if (resp.Content.Headers.ContentRange?.Length is { } totalRangeLen and > 0)
        {
            return totalRangeLen;
        }

        if (resp.StatusCode == HttpStatusCode.OK && resp.Content.Headers.ContentLength is { } fullLen and > 0)
        {
            return fullLen;
        }

        return fallback;
    }

    private static bool TryParseByteRange(string? rangeHeader, out long start, out long? end)
    {
        start = 0;
        end = null;

        if (string.IsNullOrWhiteSpace(rangeHeader) ||
            !rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string spec = rangeHeader[6..].Split(',')[0].Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return false;
        }

        string startPart = spec[..dash].Trim();
        string endPart = spec[(dash + 1)..].Trim();

        if (!long.TryParse(startPart, out start) || start < 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(endPart) && long.TryParse(endPart, out long parsedEnd) && parsedEnd >= start)
        {
            end = parsedEnd;
        }

        return true;
    }

    private void TrimCacheIfNeeded()
    {
        if (_streamsById.Count < MaxRegisteredStreams)
        {
            return;
        }

        var oldest = _streamsById.Values
            .OrderBy(v => v.RegisteredAt)
            .Take(16)
            .ToList();

        foreach (var item in oldest)
        {
            _streamsById.TryRemove(item.Id, out _);
            _idByUrlAndUa.TryRemove($"{item.UserAgent}|{item.RemoteUrl}", out _);
        }
    }

    private static void SafeCloseResponse(HttpListenerContext context)
    {
        try
        {
            context.Response.OutputStream.Flush();
            context.Response.Close();
        }
        catch
        {
            // Ignore closed stream/context errors.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _cts?.Cancel();
            _listener?.Stop();
            _listener?.Close();
            _cts?.Dispose();
        }
        catch
        {
            // Best-effort shutdown.
        }

        _httpClient.Dispose();
    }
}
