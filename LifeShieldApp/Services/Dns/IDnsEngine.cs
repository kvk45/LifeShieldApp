using LifeShieldApp.Models.Dns;

namespace LifeShieldApp.Services.Dns;

public enum TunnelState
{
    Stopped = 0,
    Starting = 1,
    Running = 2,
    Stopping = 3,
    Faulted = 4
}

public enum FilterAction
{
    DefaultAllow = 0,
    Block = 1,
    Allow = 2
}

public enum BlockResponsePolicy
{
    SinkholeZeroIp = 0,
    NxDomain = 1
}

public readonly record struct FilterDecision(
    FilterAction Action,
    string? MatchedRule,
    string SourceName);

public readonly record struct DnsParsedQuery(
    ushort TransactionId,
    string NormalizedDomain,
    ushort QueryType,
    ushort QueryClass,
    int QuestionEndOffset,
    bool IsEdnsPresent,
    ushort ClientUdpPayloadSize)
{
    public string QueryTypeName => QueryType switch
    {
        1 => "A",
        2 => "NS",
        5 => "CNAME",
        6 => "SOA",
        12 => "PTR",
        15 => "MX",
        16 => "TXT",
        28 => "AAAA",
        33 => "SRV",
        64 => "SVCB",
        65 => "HTTPS",
        255 => "ANY",
        _ => $"TYPE{QueryType}"
    };
}

public sealed record DnsQueryTelemetryEvent(
    DateTime TimestampUtc,
    string Domain,
    string QueryType,
    string Action,
    string Reason,
    double LatencyMs)
{
    public string TimeDisplay => TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
}

public sealed record DnsStatisticsSnapshot(
    long TotalQueries,
    long BlockedQueries,
    long ForwardedQueries,
    long CacheHits,
    long FailedQueries,
    long EstimatedBytesSaved)
{
    public double DataSavedMb => EstimatedBytesSaved / (1024.0 * 1024.0);

    public double BlockRatePercent => TotalQueries <= 0
        ? 0.0
        : Math.Round((double)BlockedQueries / TotalQueries * 100.0, 1);

    public double CacheHitRatePercent => TotalQueries <= 0
        ? 0.0
        : Math.Round((double)CacheHits / TotalQueries * 100.0, 1);
}

public interface IFilterEngine
{
    int ActiveRuleCount { get; }

    bool IsBlocked(string qname);

    FilterDecision Evaluate(ReadOnlySpan<char> normalizedDomain);

    ValueTask ReloadAsync(CancellationToken cancellationToken = default);

    Task<(int AddedRules, bool FromRemote)> UpdateBlocklistsAsync(CancellationToken cancellationToken = default);
}

public interface IDnsUpstreamResolver
{
    string ActiveEndpointLabel { get; }

    ValueTask<int> ResolveAsync(
        ReadOnlyMemory<byte> request,
        Memory<byte> response,
        CancellationToken cancellationToken = default);
}

public interface IDnsPacketInterceptionEngine
{
    BlockResponsePolicy BlockPolicy { get; set; }

    event EventHandler<DnsQueryTelemetryEvent>? QueryObserved;

    event EventHandler<DnsStatisticsSnapshot>? StatisticsUpdated;

    bool TryProcessSynchronous(
        ReadOnlySpan<byte> dnsMessage,
        Span<byte> responseBuffer,
        out int responseLength,
        out DnsParsedQuery parsedQuery,
        out FilterDecision decision,
        out bool cacheHit);

    ValueTask<int> ProcessDnsMessageAsync(
        ReadOnlyMemory<byte> dnsMessage,
        Memory<byte> responseBuffer,
        CancellationToken cancellationToken = default);

    Task<DnsStatisticsSnapshot> GetStatisticsSnapshotAsync(CancellationToken cancellationToken = default);

    Task ResetStatisticsAsync(CancellationToken cancellationToken = default);
}

public interface IVpnTunnelManager
{
    TunnelState CurrentState { get; }

    string PlatformStatusDetail { get; }

    event EventHandler<TunnelState>? StateChanged;

    Task<bool> RequestPermissionAsync(CancellationToken cancellationToken = default);

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);
}

public interface IDnsStore
{
    Task<IReadOnlyList<BlocklistRule>> GetRulesAsync(CancellationToken cancellationToken = default);

    Task<BlocklistRule> UpsertRuleAsync(
        string domain,
        DnsRuleType ruleType,
        string sourceName = "Custom",
        CancellationToken cancellationToken = default);

    Task SetRuleEnabledAsync(int ruleId, bool isEnabled, CancellationToken cancellationToken = default);

    Task DeleteRuleAsync(int ruleId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BlocklistFeed>> GetFeedsAsync(CancellationToken cancellationToken = default);

    Task ReplaceFeedRulesAsync(
        int feedId,
        IReadOnlyList<string> blockedDomains,
        IReadOnlyList<string> allowedDomains,
        string statusMessage,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DnsQueryLog>> GetRecentLogsAsync(int limit = 100, CancellationToken cancellationToken = default);

    Task AppendLogsAsync(IReadOnlyList<DnsQueryLog> logs, CancellationToken cancellationToken = default);

    Task ClearLogsAsync(CancellationToken cancellationToken = default);

    Task<ShieldStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default);

    Task SaveStatisticsAsync(ShieldStatistics stats, CancellationToken cancellationToken = default);
}
