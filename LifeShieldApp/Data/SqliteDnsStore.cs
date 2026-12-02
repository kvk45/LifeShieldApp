using LifeShieldApp.Models.Dns;
using SQLite;

namespace LifeShieldApp.Data;

/// <summary>
/// Offline-first SQLite store (lifeshield_dns.db3) for blocklist rules, feeds, bounded query logs, and statistics.
/// </summary>
public sealed class SqliteDnsStore : IDnsStore, IDisposable
{
    private const string DatabaseFileName = "lifeshield_dns.db3";
    private const int MaxPersistedLogs = 500;

    private readonly SQLiteAsyncConnection _connection;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    private static readonly (string Name, string Url, string[] SeedDomains)[] DefaultFeeds =
    [
        (
            "AdGuard DNS Filter",
            "https://adguardteam.github.io/AdGuardSDNSFilter/Filters/filter.txt",
            [
                "doubleclick.net",
                "googlesyndication.com",
                "googleadservices.com",
                "adservice.google.com",
                "pagead2.googlesyndication.com",
                "ads.youtube.com",
                "ad.doubleclick.net",
                "pubads.g.doubleclick.net",
                "securepubads.g.doubleclick.net",
                "adnxs.com",
                "criteo.com",
                "outbrain.com",
                "taboola.com"
            ]
        ),
        (
            "EasyList DNS Subset",
            "https://v.firebog.net/hosts/Easylist.txt",
            [
                "ads.yahoo.com",
                "advertising.com",
                "amazon-adsystem.com",
                "moatads.com",
                "rubiconproject.com",
                "pubmatic.com",
                "openx.net",
                "casalemedia.com",
                "media.net",
                "bidswitch.net"
            ]
        ),
        (
            "Telemetry & Trackers",
            "https://pgl.yoyo.org/adservers/serverlist.php?hostformat=hosts&showintro=0&mimetype=plaintext",
            [
                "app-measurement.com",
                "firebase-settings.crashlytics.com",
                "telemetry.sdk.inmobi.com",
                "analytics.tiktok.com",
                "pixel.facebook.com",
                "an.facebook.com",
                "ads-api.twitter.com",
                "metrics.icloud.com",
                "scorecardresearch.com",
                "quantserve.com",
                "hotjar.com",
                "mixpanel.com",
                "segment.io",
                "amplitude.com"
            ]
        )
    ];

    public SqliteDnsStore()
        : this(Path.Combine(FileSystem.AppDataDirectory, DatabaseFileName))
    {
    }

    public SqliteDnsStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connection = new SQLiteAsyncConnection(
            databasePath,
            SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache);
    }

    public async Task<IReadOnlyList<BlocklistRule>> GetRulesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _connection.Table<BlocklistRule>()
            .OrderByDescending(r => r.RuleType)
            .ThenBy(r => r.Domain)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task<BlocklistRule> UpsertRuleAsync(
        string domain,
        DnsRuleType ruleType,
        string sourceName = "Custom",
        CancellationToken cancellationToken = default)
    {
        if (!DnsFilterEngine.TryNormalizeDomain(domain, out var normalized, out _))
        {
            throw new ArgumentException($"Invalid domain syntax: '{domain}'.", nameof(domain));
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var existing = await _connection.Table<BlocklistRule>()
            .Where(r => r.Domain == normalized && r.RuleType == ruleType)
            .FirstOrDefaultAsync()
            .ConfigureAwait(false);

        if (existing is not null)
        {
            existing.IsEnabled = true;
            existing.SourceName = sourceName;
            await _connection.UpdateAsync(existing).ConfigureAwait(false);
            return existing;
        }

        var rule = new BlocklistRule
        {
            Domain = normalized,
            RuleType = ruleType,
            SourceName = sourceName,
            IsEnabled = true,
            CreatedUtc = DateTime.UtcNow
        };

        await _connection.InsertAsync(rule).ConfigureAwait(false);
        return rule;
    }

    public async Task SetRuleEnabledAsync(int ruleId, bool isEnabled, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var rule = await _connection.FindAsync<BlocklistRule>(ruleId).ConfigureAwait(false);
        if (rule is null)
        {
            return;
        }

        rule.IsEnabled = isEnabled;
        await _connection.UpdateAsync(rule).ConfigureAwait(false);
    }

    public async Task DeleteRuleAsync(int ruleId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _connection.DeleteAsync<BlocklistRule>(ruleId).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<BlocklistFeed>> GetFeedsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _connection.Table<BlocklistFeed>()
            .OrderBy(f => f.Id)
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task ReplaceFeedRulesAsync(
        int feedId,
        IReadOnlyList<string> blockedDomains,
        IReadOnlyList<string> allowedDomains,
        string statusMessage,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var feed = await _connection.FindAsync<BlocklistFeed>(feedId).ConfigureAwait(false);
        if (feed is null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var newRules = new List<BlocklistRule>(blockedDomains.Count + allowedDomains.Count);

        foreach (var domain in blockedDomains)
        {
            newRules.Add(new BlocklistRule
            {
                Domain = domain,
                RuleType = DnsRuleType.Block,
                SourceName = feed.Name,
                IsEnabled = true,
                CreatedUtc = now
            });
        }

        foreach (var domain in allowedDomains)
        {
            newRules.Add(new BlocklistRule
            {
                Domain = domain,
                RuleType = DnsRuleType.Allow,
                SourceName = feed.Name,
                IsEnabled = true,
                CreatedUtc = now
            });
        }

        await _connection.RunInTransactionAsync(conn =>
        {
            conn.Execute("DELETE FROM BlocklistRules WHERE SourceName = ?", feed.Name);
            conn.InsertAll(newRules);

            feed.RuleCount = newRules.Count;
            feed.LastUpdatedUtc = now;
            feed.LastStatus = statusMessage;
            conn.Update(feed);
        }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DnsQueryLog>> GetRecentLogsAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        return await _connection.Table<DnsQueryLog>()
            .OrderByDescending(l => l.Id)
            .Take(Math.Clamp(limit, 1, MaxPersistedLogs))
            .ToListAsync()
            .ConfigureAwait(false);
    }

    public async Task AppendLogsAsync(IReadOnlyList<DnsQueryLog> logs, CancellationToken cancellationToken = default)
    {
        if (logs.Count == 0)
        {
            return;
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _connection.RunInTransactionAsync(conn =>
        {
            conn.InsertAll(logs);
            // Keep persisted query history strictly bounded.
            conn.Execute(
                "DELETE FROM DnsQueryLogs WHERE Id NOT IN (SELECT Id FROM DnsQueryLogs ORDER BY Id DESC LIMIT ?)",
                MaxPersistedLogs);
        }).ConfigureAwait(false);
    }

    public async Task ClearLogsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await _connection.DeleteAllAsync<DnsQueryLog>().ConfigureAwait(false);
    }

    public async Task<ShieldStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var stats = await _connection.FindAsync<ShieldStatistics>(1).ConfigureAwait(false);
        return stats ?? new ShieldStatistics { Id = 1 };
    }

    public async Task SaveStatisticsAsync(ShieldStatistics stats, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        stats.Id = 1;
        stats.LastUpdatedUtc = DateTime.UtcNow;
        await _connection.InsertOrReplaceAsync(stats).ConfigureAwait(false);
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await _connection.CreateTableAsync<BlocklistRule>().ConfigureAwait(false);
            await _connection.CreateTableAsync<DnsQueryLog>().ConfigureAwait(false);
            await _connection.CreateTableAsync<ShieldStatistics>().ConfigureAwait(false);
            await _connection.CreateTableAsync<BlocklistFeed>().ConfigureAwait(false);

            var stats = await _connection.FindAsync<ShieldStatistics>(1).ConfigureAwait(false);
            if (stats is null)
            {
                await _connection.InsertAsync(new ShieldStatistics { Id = 1, LastUpdatedUtc = DateTime.UtcNow })
                    .ConfigureAwait(false);
            }

            var feedCount = await _connection.Table<BlocklistFeed>().CountAsync().ConfigureAwait(false);
            if (feedCount == 0)
            {
                var now = DateTime.UtcNow;
                var feedsToInsert = new List<BlocklistFeed>(DefaultFeeds.Length);
                var rulesToInsert = new List<BlocklistRule>();

                foreach (var (name, url, domains) in DefaultFeeds)
                {
                    feedsToInsert.Add(new BlocklistFeed
                    {
                        Name = name,
                        Url = url,
                        IsEnabled = true,
                        RuleCount = domains.Length,
                        LastUpdatedUtc = now,
                        LastStatus = $"Seeded ({domains.Length} core rules)"
                    });

                    foreach (var domain in domains)
                    {
                        rulesToInsert.Add(new BlocklistRule
                        {
                            Domain = domain,
                            RuleType = DnsRuleType.Block,
                            SourceName = name,
                            IsEnabled = true,
                            CreatedUtc = now
                        });
                    }
                }

                await _connection.RunInTransactionAsync(conn =>
                {
                    conn.InsertAll(feedsToInsert);
                    conn.InsertAll(rulesToInsert);
                }).ConfigureAwait(false);
            }

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public void Dispose() => _initLock.Dispose();
}
