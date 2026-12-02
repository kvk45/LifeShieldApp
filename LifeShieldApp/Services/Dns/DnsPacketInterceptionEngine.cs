using System.Diagnostics;
using System.Threading.Channels;
using LifeShieldApp.Models.Dns;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services.Dns;

/// <summary>
/// Orchestrates DNS message validation, rule evaluation, TTL-aware caching, DoH upstream forwarding,
/// atomic statistics counters, and bounded backpressure telemetry persistence.
/// </summary>
public sealed class DnsPacketInterceptionEngine : IDnsPacketInterceptionEngine, IDisposable
{
    public const string TotalBlockedCounterPrefKey = "lifeshield_total_ads_blocked_count";
    private const long EstimatedBlockedAdPayloadBytes = 48 * 1024; // Conservative ~48 KB per blocked ad/tracker asset request.

    private readonly IFilterEngine _filterEngine;
    private readonly IDnsUpstreamResolver _upstreamResolver;
    private readonly IDnsStore _dnsStore;
    private readonly DnsResponseCache _cache;
    private readonly ILogger<DnsPacketInterceptionEngine> _logger;

    private readonly Channel<DnsQueryTelemetryEvent> _telemetryChannel;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _telemetryPumpTask;

    private long _totalQueries;
    private long _blockedQueries;
    private long _forwardedQueries;
    private long _cacheHits;
    private long _failedQueries;
    private long _estimatedBytesSaved;
    private bool _statsHydrated;

    public DnsPacketInterceptionEngine(
        IFilterEngine filterEngine,
        IDnsUpstreamResolver upstreamResolver,
        IDnsStore dnsStore,
        DnsResponseCache cache,
        ILogger<DnsPacketInterceptionEngine> logger)
    {
        _filterEngine = filterEngine;
        _upstreamResolver = upstreamResolver;
        _dnsStore = dnsStore;
        _cache = cache;
        _logger = logger;

        _telemetryChannel = Channel.CreateBounded<DnsQueryTelemetryEvent>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _telemetryPumpTask = Task.Run(() => PumpTelemetryAsync(_shutdownCts.Token));
    }

    public BlockResponsePolicy BlockPolicy { get; set; } = BlockResponsePolicy.SinkholeZeroIp;

    public event EventHandler<DnsQueryTelemetryEvent>? QueryObserved;

    public event EventHandler<DnsStatisticsSnapshot>? StatisticsUpdated;

    public bool TryProcessSynchronous(
        ReadOnlySpan<byte> dnsMessage,
        Span<byte> responseBuffer,
        out int responseLength,
        out DnsParsedQuery parsedQuery,
        out FilterDecision decision,
        out bool cacheHit)
    {
        responseLength = 0;
        decision = default;
        cacheHit = false;

        if (!DnsPacketParser.TryParseDnsQuery(dnsMessage, out parsedQuery))
        {
            return false;
        }

        decision = _filterEngine.Evaluate(parsedQuery.NormalizedDomain);
        if (decision.Action == FilterAction.Block)
        {
            bool built = BlockPolicy == BlockResponsePolicy.NxDomain
                ? DnsPacketParser.TryBuildNxDomainResponse(dnsMessage, parsedQuery, responseBuffer, out responseLength)
                : DnsPacketParser.TryBuildSinkholeResponse(dnsMessage, parsedQuery, responseBuffer, out responseLength);

            return built;
        }

        if (_cache.TryGet(parsedQuery, responseBuffer, out responseLength))
        {
            cacheHit = true;
            return true;
        }

        return false;
    }

    public async ValueTask<int> ProcessDnsMessageAsync(
        ReadOnlyMemory<byte> dnsMessage,
        Memory<byte> responseBuffer,
        CancellationToken cancellationToken = default)
    {
        await EnsureHydratedAsync(cancellationToken).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();

        if (!DnsPacketParser.TryParseDnsQuery(dnsMessage.Span, out var parsedQuery))
        {
            Interlocked.Increment(ref _totalQueries);
            Interlocked.Increment(ref _failedQueries);
            EmitTelemetry(new DnsQueryTelemetryEvent(
                DateTime.UtcNow,
                "<malformed>",
                "UNKNOWN",
                "Dropped",
                "Invalid DNS packet",
                sw.Elapsed.TotalMilliseconds));
            return 0;
        }

        var decision = _filterEngine.Evaluate(parsedQuery.NormalizedDomain);

        if (decision.Action == FilterAction.Block)
        {
            bool built = BlockPolicy == BlockResponsePolicy.NxDomain
                ? DnsPacketParser.TryBuildNxDomainResponse(dnsMessage.Span, parsedQuery, responseBuffer.Span, out int respLen)
                : DnsPacketParser.TryBuildSinkholeResponse(dnsMessage.Span, parsedQuery, responseBuffer.Span, out respLen);

            if (built)
            {
                Interlocked.Increment(ref _totalQueries);
                long newBlockedTotal = Interlocked.Increment(ref _blockedQueries);
                Preferences.Default.Set(TotalBlockedCounterPrefKey, newBlockedTotal);
                Interlocked.Add(ref _estimatedBytesSaved, EstimatedBlockedAdPayloadBytes);
                EmitTelemetry(new DnsQueryTelemetryEvent(
                    DateTime.UtcNow,
                    parsedQuery.NormalizedDomain,
                    parsedQuery.QueryTypeName,
                    "Blocked",
                    $"{decision.SourceName} ({decision.MatchedRule})",
                    sw.Elapsed.TotalMilliseconds));
                return respLen;
            }
        }

        if (_cache.TryGet(parsedQuery, responseBuffer.Span, out int cachedLen))
        {
            Interlocked.Increment(ref _totalQueries);
            Interlocked.Increment(ref _cacheHits);
            EmitTelemetry(new DnsQueryTelemetryEvent(
                DateTime.UtcNow,
                parsedQuery.NormalizedDomain,
                parsedQuery.QueryTypeName,
                "Cached",
                "Local TTL cache hit",
                sw.Elapsed.TotalMilliseconds));
            return cachedLen;
        }

        int upstreamLen = await _upstreamResolver
            .ResolveAsync(dnsMessage, responseBuffer, cancellationToken)
            .ConfigureAwait(false);

        if (upstreamLen > 0)
        {
            _cache.Put(parsedQuery, responseBuffer.Span[..upstreamLen]);
            Interlocked.Increment(ref _totalQueries);
            Interlocked.Increment(ref _forwardedQueries);
            EmitTelemetry(new DnsQueryTelemetryEvent(
                DateTime.UtcNow,
                parsedQuery.NormalizedDomain,
                parsedQuery.QueryTypeName,
                decision.Action == FilterAction.Allow ? "Whitelisted" : "Allowed",
                decision.Action == FilterAction.Allow ? $"{decision.SourceName} allow" : "DoH upstream",
                sw.Elapsed.TotalMilliseconds));
            return upstreamLen;
        }

        Interlocked.Increment(ref _totalQueries);
        Interlocked.Increment(ref _failedQueries);
        EmitTelemetry(new DnsQueryTelemetryEvent(
            DateTime.UtcNow,
            parsedQuery.NormalizedDomain,
            parsedQuery.QueryTypeName,
            "Failed",
            "Upstream DoH timeout",
            sw.Elapsed.TotalMilliseconds));
        return 0;
    }

    public async Task<DnsStatisticsSnapshot> GetStatisticsSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await EnsureHydratedAsync(cancellationToken).ConfigureAwait(false);
        return BuildSnapshot();
    }

    public async Task ResetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _totalQueries, 0);
        Interlocked.Exchange(ref _blockedQueries, 0);
        Interlocked.Exchange(ref _forwardedQueries, 0);
        Interlocked.Exchange(ref _cacheHits, 0);
        Interlocked.Exchange(ref _failedQueries, 0);
        Interlocked.Exchange(ref _estimatedBytesSaved, 0);
        Preferences.Default.Set(TotalBlockedCounterPrefKey, 0L);
        _cache.Clear();

        await _dnsStore.ClearLogsAsync(cancellationToken).ConfigureAwait(false);
        await _dnsStore.SaveStatisticsAsync(new ShieldStatistics { Id = 1 }, cancellationToken).ConfigureAwait(false);
        StatisticsUpdated?.Invoke(this, BuildSnapshot());
    }

    private void EmitTelemetry(DnsQueryTelemetryEvent evt)
    {
        _telemetryChannel.Writer.TryWrite(evt);
        QueryObserved?.Invoke(this, evt);
        StatisticsUpdated?.Invoke(this, BuildSnapshot());
    }

    private DnsStatisticsSnapshot BuildSnapshot() => new(
        TotalQueries: Interlocked.Read(ref _totalQueries),
        BlockedQueries: Interlocked.Read(ref _blockedQueries),
        ForwardedQueries: Interlocked.Read(ref _forwardedQueries),
        CacheHits: Interlocked.Read(ref _cacheHits),
        FailedQueries: Interlocked.Read(ref _failedQueries),
        EstimatedBytesSaved: Interlocked.Read(ref _estimatedBytesSaved));

    private async Task EnsureHydratedAsync(CancellationToken cancellationToken)
    {
        if (_statsHydrated)
        {
            return;
        }

        try
        {
            var persisted = await _dnsStore.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
            if (!_statsHydrated)
            {
                long prefBlocked = Preferences.Default.Get(TotalBlockedCounterPrefKey, 0L);
                long combinedBlocked = Math.Max(persisted.BlockedQueries, prefBlocked);
                Interlocked.Exchange(ref _totalQueries, persisted.TotalQueries);
                Interlocked.Exchange(ref _blockedQueries, combinedBlocked);
                Preferences.Default.Set(TotalBlockedCounterPrefKey, combinedBlocked);
                Interlocked.Exchange(ref _forwardedQueries, persisted.ForwardedQueries);
                Interlocked.Exchange(ref _cacheHits, persisted.CacheHits);
                Interlocked.Exchange(ref _failedQueries, persisted.FailedQueries);
                Interlocked.Exchange(ref _estimatedBytesSaved, persisted.EstimatedBytesSaved);
                _statsHydrated = true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not hydrate DNS statistics from SQLite.");
            _statsHydrated = true;
        }
    }

    private async Task PumpTelemetryAsync(CancellationToken cancellationToken)
    {
        var batch = new List<DnsQueryLog>(32);

        try
        {
            while (await _telemetryChannel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < 32 && _telemetryChannel.Reader.TryRead(out var item))
                {
                    batch.Add(new DnsQueryLog
                    {
                        TimestampUtc = item.TimestampUtc,
                        Domain = item.Domain,
                        QueryType = item.QueryType,
                        Action = item.Action,
                        Reason = item.Reason,
                        LatencyMs = item.LatencyMs
                    });
                }

                if (batch.Count > 0)
                {
                    await _dnsStore.AppendLogsAsync(batch, cancellationToken).ConfigureAwait(false);
                    var snap = BuildSnapshot();
                    await _dnsStore.SaveStatisticsAsync(new ShieldStatistics
                    {
                        Id = 1,
                        TotalQueries = snap.TotalQueries,
                        BlockedQueries = snap.BlockedQueries,
                        ForwardedQueries = snap.ForwardedQueries,
                        CacheHits = snap.CacheHits,
                        FailedQueries = snap.FailedQueries,
                        EstimatedBytesSaved = snap.EstimatedBytesSaved
                    }, cancellationToken).ConfigureAwait(false);
                }

                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DNS telemetry persistence pump stopped unexpectedly.");
        }
    }

    public void Dispose()
    {
        _shutdownCts.Cancel();
        _telemetryChannel.Writer.TryComplete();
        _shutdownCts.Dispose();
    }
}
