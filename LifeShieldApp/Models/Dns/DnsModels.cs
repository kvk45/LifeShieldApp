using SQLite;

namespace LifeShieldApp.Models.Dns;

public enum DnsRuleType
{
    Block = 0,
    Allow = 1
}

/// <summary>
/// Persisted domain allow/block rule stored in lifeshield_dns.db3.
/// </summary>
[Table("BlocklistRules")]
public sealed class BlocklistRule
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    [Indexed]
    [MaxLength(255)]
    public string Domain { get; set; } = string.Empty;

    public DnsRuleType RuleType { get; set; } = DnsRuleType.Block;

    [MaxLength(100)]
    public string SourceName { get; set; } = "Custom";

    public bool IsEnabled { get; set; } = true;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Bounded DNS query audit row stored in lifeshield_dns.db3.
/// </summary>
[Table("DnsQueryLogs")]
public sealed class DnsQueryLog
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    [MaxLength(255)]
    public string Domain { get; set; } = string.Empty;

    [MaxLength(16)]
    public string QueryType { get; set; } = "A";

    [MaxLength(16)]
    public string Action { get; set; } = "Allowed";

    [MaxLength(128)]
    public string Reason { get; set; } = string.Empty;

    public double LatencyMs { get; set; }
}

/// <summary>
/// Single-row persistent aggregate counters for the DNS shield dashboard.
/// </summary>
[Table("ShieldStatistics")]
public sealed class ShieldStatistics
{
    [PrimaryKey]
    public int Id { get; set; } = 1;

    public long TotalQueries { get; set; }

    public long BlockedQueries { get; set; }

    public long ForwardedQueries { get; set; }

    public long CacheHits { get; set; }

    public long FailedQueries { get; set; }

    public long EstimatedBytesSaved { get; set; }

    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Persisted filter-list feed metadata (AdGuard DNS, EasyList DNS subset, Telemetry Trackers).
/// </summary>
[Table("BlocklistFeeds")]
public sealed class BlocklistFeed
{
    [PrimaryKey, AutoIncrement]
    public int Id { get; set; }

    [MaxLength(120)]
    public string Name { get; set; } = string.Empty;

    [Indexed(Unique = true)]
    [MaxLength(512)]
    public string Url { get; set; } = string.Empty;

    public bool IsEnabled { get; set; } = true;

    public int RuleCount { get; set; }

    public DateTime? LastUpdatedUtc { get; set; }

    [MaxLength(160)]
    public string LastStatus { get; set; } = "Seeded";
}
