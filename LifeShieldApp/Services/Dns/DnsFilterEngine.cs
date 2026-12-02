using System.Globalization;
using System.Text;
using LifeShieldApp.Models.Dns;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services.Dns;

/// <summary>
/// High-performance domain sinkhole combining an O(1) HashSet&lt;string&gt;(StringComparer.OrdinalIgnoreCase)
/// with a reverse-label suffix Trie and atomic immutable snapshot replacement.
/// Explicit allow rules always take precedence over block rules.
/// </summary>
public sealed class DnsFilterEngine : IFilterEngine
{
    public const string StevenBlackUnifiedHostsUrl = "https://raw.githubusercontent.com/StevenBlack/hosts/master/hosts";
    private const int MaxRemoteHostsBytes = 6 * 1024 * 1024;
    private const int MaxCachedUnifiedDomains = 65_000;

    private readonly IDnsStore _dnsStore;
    private readonly IVaultEncryptionService _vaultEncryption;
    private readonly ILogger<DnsFilterEngine> _logger;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private FilterSnapshot _snapshot = FilterSnapshot.Empty;
    private static readonly HttpClient BlocklistHttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    private static readonly string[] ZeroAdSeedDomains =
    [
        // Spotify Ad & Tracking Endpoints
        "spclient.wg.spotify.com",
        "adeventtracker.spotify.com",
        "ads-fa.spotify.com",
        "audio-ak-spotify-com.akamaized.net",
        "audio-sp-spotify-com.akamaized.net",
        "heads-ak-spotify-com.akamaized.net",
        "guc-spclient.spotify.com",
        "crashdump.spotify.com",
        "log.spotify.com",
        "analytics.spotify.com",

        // Google AdMob, DoubleClick & YouTube Ad Servers
        "pagead2.googlesyndication.com",
        "googleads.g.doubleclick.net",
        "pubads.g.doubleclick.net",
        "securepubads.g.doubleclick.net",
        "static.doubleclick.net",
        "ad.doubleclick.net",
        "doubleclick.net",
        "googlesyndication.com",
        "googleadservices.com",
        "adservice.google.com",
        "tpc.googlesyndication.com",
        "ads.youtube.com",
        "s.youtube.com",
        "app-measurement.com",

        // Mobile Ad Networks (Unity Ads, AppLovin, IronSource, InMobi, Vungle, Meta Audience Network)
        "unityads.unity3d.com",
        "ads.unity3d.com",
        "config.uca.cloud.unity3d.com",
        "cdp.cloud.unity3d.com",
        "d.applovin.com",
        "rt.applovin.com",
        "ms.applovin.com",
        "prod-a.applovin.com",
        "outcome-ssp.supersonicads.com",
        "init.supersonicads.com",
        "logs.ironsrc.mobi",
        "events.ironsrc.com",
        "api.w.inmobi.com",
        "sdkm.w.inmobi.com",
        "config.inmobi.com",
        "telemetry.sdk.inmobi.com",
        "api.vungle.com",
        "ads.api.vungle.com",
        "events.api.vungle.com",
        "ingest.api.vungle.com",
        "an.facebook.com",
        "audience-network.facebook.com",
        "pixel.facebook.com",

        // Aggressive Telemetry & Attribution Trackers
        "app-analytics-services.com",
        "firebaselogging-pa.googleapis.com",
        "firebase-settings.crashlytics.com",
        "adjust.com",
        "appsflyer.com",
        "branch.io",
        "flurry.com",
        "mixpanel.com",
        "scorecardresearch.com",
        "adnxs.com",
        "criteo.com",
        "taboola.com",
        "outbrain.com",
        "moatads.com"
    ];

    private static readonly string[] ParentalAdultSafetyDomains =
    [
        "pornhub.com",
        "xvideos.com",
        "xnxx.com",
        "xhamster.com",
        "redtube.com",
        "youporn.com",
        "onlyfans.com",
        "chaturbate.com",
        "brazzers.com",
        "spankbang.com",
        "tube8.com",
        "livejasmin.com",
        "cam4.com",
        "stripchat.com",
        "bongacams.com",
        "eporner.com",
        "rule34.xxx",
        "omegle.com",
        "bet365.com",
        "draftkings.com",
        "fanduel.com",
        "pokerstars.com",
        "888casino.com",
        "betway.com",
        "1xbet.com",
        "stake.com"
    ];

    private static readonly string[] AdultRestrictedLabels =
    [
        ".xxx",
        ".adult",
        ".porn",
        ".sex",
        ".bet",
        ".casino",
        ".poker",
        ".cam"
    ];

    public DnsFilterEngine(
        IDnsStore dnsStore,
        IVaultEncryptionService vaultEncryption,
        ILogger<DnsFilterEngine> logger)
    {
        _dnsStore = dnsStore;
        _vaultEncryption = vaultEncryption;
        _logger = logger;
    }

    public int ActiveRuleCount => Volatile.Read(ref _snapshot).RuleCount;

    public bool IsBlocked(string qname) => Evaluate(qname).Action == FilterAction.Block;

    public FilterDecision Evaluate(ReadOnlySpan<char> normalizedDomain)
    {
        if (normalizedDomain.IsEmpty || normalizedDomain is ".")
        {
            return new FilterDecision(FilterAction.DefaultAllow, null, "Default");
        }

        var trimmed = normalizedDomain.TrimEnd('.');
        if (trimmed.IsEmpty)
        {
            return new FilterDecision(FilterAction.DefaultAllow, null, "Default");
        }

        var snapshot = Volatile.Read(ref _snapshot);
        string domain = trimmed.ToString().ToLowerInvariant();

        // 1. Whitelist / exception precedence (HashSet + wildcard suffix Trie).
        if (snapshot.AllowSet.Contains(domain) && snapshot.AllowSources.TryGetValue(domain, out var allowSource))
        {
            return new FilterDecision(FilterAction.Allow, domain, allowSource);
        }

        if (snapshot.AllowSuffixTrie.TryMatchSuffix(domain, out var allowMatch, out var allowTrieSource))
        {
            return new FilterDecision(FilterAction.Allow, allowMatch, allowTrieSource);
        }

        // 2. Block exact HashSet + wildcard suffix Trie (label-boundary aware).
        if (snapshot.BlockSet.Contains(domain))
        {
            string source = snapshot.BlockSources.TryGetValue(domain, out var src) ? src : "Zero-Ad Shield";
            return new FilterDecision(FilterAction.Block, domain, source);
        }

        if (snapshot.BlockSuffixTrie.TryMatchSuffix(domain, out var blockMatch, out var blockTrieSource))
        {
            return new FilterDecision(FilterAction.Block, blockMatch, blockTrieSource);
        }

        foreach (string tld in AdultRestrictedLabels)
        {
            if (domain.EndsWith(tld, StringComparison.Ordinal))
            {
                return new FilterDecision(FilterAction.Block, domain, "Zero-Ad Safety TLD");
            }
        }

        return new FilterDecision(FilterAction.DefaultAllow, null, "Default");
    }

    public async ValueTask ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rules = await _dnsStore.GetRulesAsync(cancellationToken).ConfigureAwait(false);
            var builder = new FilterSnapshotBuilder();

            foreach (var rule in rules)
            {
                if (!rule.IsEnabled)
                {
                    continue;
                }

                if (!TryNormalizeDomain(rule.Domain, out var normalized, out var isWildcardOnly))
                {
                    continue;
                }

                builder.AddRule(normalized, rule.RuleType, rule.SourceName, isWildcardOnly);
            }

            foreach (string seed in ZeroAdSeedDomains)
            {
                builder.AddRule(seed, DnsRuleType.Block, "Zero-Ad Seed", false);
            }

            foreach (string adultDomain in ParentalAdultSafetyDomains)
            {
                builder.AddRule(adultDomain, DnsRuleType.Block, "Zero-Ad Adult Filter", false);
            }

            await MergeCachedEncryptedUnifiedHostsAsync(builder, cancellationToken).ConfigureAwait(false);

            var next = builder.Build();
            Interlocked.Exchange(ref _snapshot, next);
            _logger.LogInformation("Loaded immutable DNS FilterSnapshot with {RuleCount} active rules.", next.RuleCount);
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    public async Task<(int AddedRules, bool FromRemote)> UpdateBlocklistsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await BlocklistHttpClient
                .GetAsync(StevenBlackUnifiedHostsUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > MaxRemoteHostsBytes)
            {
                await ReloadAsync(cancellationToken).ConfigureAwait(false);
                return (0, false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream);

            var lines = new List<string>(4096);
            int totalChars = 0;
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                totalChars += line.Length * 2;
                if (totalChars > MaxRemoteHostsBytes)
                {
                    break;
                }

                if (line.Length <= 512)
                {
                    lines.Add(line);
                }
            }

            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ParseFilterLines(lines, blocked, allowed, MaxCachedUnifiedDomains);

            if (blocked.Count > 0)
            {
                string joined = string.Join('\n', blocked);
                byte[] encrypted = await _vaultEncryption
                    .EncryptBytesAsync(Encoding.UTF8.GetBytes(joined), Encoding.UTF8.GetBytes("stevenblack-hosts-v1"), cancellationToken)
                    .ConfigureAwait(false);

                string cachePath = GetEncryptedBlocklistCachePath();
                string? dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                await File.WriteAllBytesAsync(cachePath, encrypted, cancellationToken).ConfigureAwait(false);
            }

            await ReloadAsync(cancellationToken).ConfigureAwait(false);
            return (blocked.Count, true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Remote unified hosts update failed; preserving encrypted local cache.");
            await ReloadAsync(cancellationToken).ConfigureAwait(false);
            return (0, false);
        }
    }

    private async Task MergeCachedEncryptedUnifiedHostsAsync(FilterSnapshotBuilder builder, CancellationToken cancellationToken)
    {
        try
        {
            string cachePath = GetEncryptedBlocklistCachePath();
            if (!File.Exists(cachePath))
            {
                return;
            }

            byte[] encrypted = await File.ReadAllBytesAsync(cachePath, cancellationToken).ConfigureAwait(false);
            byte[] plain = await _vaultEncryption
                .DecryptBytesAsync(encrypted, Encoding.UTF8.GetBytes("stevenblack-hosts-v1"), cancellationToken)
                .ConfigureAwait(false);

            string text = Encoding.UTF8.GetString(plain);
            foreach (string domain in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                builder.AddRule(domain, DnsRuleType.Block, "StevenBlack Unified", false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Skipping unreadable cached blocklist snapshot.");
        }
    }

    private static string GetEncryptedBlocklistCachePath() =>
        Path.Combine(FileSystem.AppDataDirectory, "Vault", "stevenblack_hosts.enc");

    public static bool TryNormalizeDomain(string? rawInput, out string normalizedDomain, out bool isExactOnly)
    {
        normalizedDomain = string.Empty;
        isExactOnly = false;

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return false;
        }

        string candidate = rawInput.Trim();
        if (candidate.StartsWith("*.", StringComparison.Ordinal))
        {
            candidate = candidate[2..];
        }

        candidate = candidate.TrimEnd('.');
        if (candidate.Length == 0 || candidate.Length > DnsPacketParser.MaxDomainNameLength)
        {
            return false;
        }

        try
        {
            var idn = new IdnMapping();
            candidate = idn.GetAscii(candidate).ToLowerInvariant();
        }
        catch
        {
            return false;
        }

        // Reject single-label TLDs to avoid accidentally sinkholing entire top-level domains.
        if (!candidate.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char c in candidate)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '.' or '_'))
            {
                return false;
            }
        }

        normalizedDomain = candidate;
        return true;
    }

    /// <summary>
    /// Parses Hosts (0.0.0.0/127.0.0.1), AdGuard DNS (||domain^ / @@||domain^),
    /// and wildcard (*.domain) lines while ignoring cosmetic rules safely.
    /// </summary>
    public static void ParseFilterLines(
        IEnumerable<string> lines,
        ICollection<string> blockedDomains,
        ICollection<string> allowedDomains,
        int maxAcceptedRules = 100_000)
    {
        int accepted = 0;

        foreach (var rawLine in lines)
        {
            if (accepted >= maxAcceptedRules)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(rawLine))
            {
                continue;
            }

            string line = rawLine.Trim();
            if (line.StartsWith('#') || line.StartsWith('!') || line.StartsWith('['))
            {
                continue;
            }

            // Skip cosmetic/browser element rules (unsupported at DNS layer per blueprint).
            if (line.Contains("##", StringComparison.Ordinal) ||
                line.Contains("#@#", StringComparison.Ordinal) ||
                line.Contains("#?#", StringComparison.Ordinal))
            {
                continue;
            }

            // AdGuard/ABP exception rule: @@||domain^
            if (line.StartsWith("@@||", StringComparison.Ordinal))
            {
                string domainPart = ExtractAdGuardDomain(line[4..]);
                if (TryNormalizeDomain(domainPart, out var allowed, out _))
                {
                    allowedDomains.Add(allowed);
                    accepted++;
                }

                continue;
            }

            // AdGuard/ABP block rule: ||domain^
            if (line.StartsWith("||", StringComparison.Ordinal))
            {
                string domainPart = ExtractAdGuardDomain(line[2..]);
                if (TryNormalizeDomain(domainPart, out var blocked, out _))
                {
                    blockedDomains.Add(blocked);
                    accepted++;
                }

                continue;
            }

            // Hosts format: 0.0.0.0 domain or 127.0.0.1 domain
            int inlineComment = line.IndexOf('#');
            if (inlineComment >= 0)
            {
                line = line[..inlineComment].Trim();
            }

            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length >= 2 && (tokens[0] == "0.0.0.0" || tokens[0] == "127.0.0.1"))
            {
                if (tokens[1] is not ("localhost" or "localhost.localdomain" or "broadcasthost") &&
                    TryNormalizeDomain(tokens[1], out var hostDomain, out _))
                {
                    blockedDomains.Add(hostDomain);
                    accepted++;
                }

                continue;
            }

            if (tokens.Length == 1 && TryNormalizeDomain(tokens[0], out var bareDomain, out _))
            {
                blockedDomains.Add(bareDomain);
                accepted++;
            }
        }
    }

    private static string ExtractAdGuardDomain(string remainder)
    {
        int end = remainder.IndexOfAny(['^', '/', '$', '*']);
        return end >= 0 ? remainder[..end] : remainder;
    }

    private sealed class FilterSnapshot
    {
        public static readonly FilterSnapshot Empty = new(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new ReverseLabelTrie(),
            new ReverseLabelTrie(),
            0);

        public FilterSnapshot(
            HashSet<string> blockSet,
            Dictionary<string, string> blockSources,
            HashSet<string> allowSet,
            Dictionary<string, string> allowSources,
            ReverseLabelTrie blockSuffixTrie,
            ReverseLabelTrie allowSuffixTrie,
            int ruleCount)
        {
            BlockSet = blockSet;
            BlockSources = blockSources;
            AllowSet = allowSet;
            AllowSources = allowSources;
            BlockSuffixTrie = blockSuffixTrie;
            AllowSuffixTrie = allowSuffixTrie;
            RuleCount = ruleCount;
        }

        public HashSet<string> BlockSet { get; }
        public Dictionary<string, string> BlockSources { get; }
        public HashSet<string> AllowSet { get; }
        public Dictionary<string, string> AllowSources { get; }
        public ReverseLabelTrie BlockSuffixTrie { get; }
        public ReverseLabelTrie AllowSuffixTrie { get; }
        public int RuleCount { get; }
    }

    private sealed class FilterSnapshotBuilder
    {
        private readonly HashSet<string> _blockSet = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _blockSources = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _allowSet = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _allowSources = new(StringComparer.OrdinalIgnoreCase);
        private readonly ReverseLabelTrie _blockTrie = new();
        private readonly ReverseLabelTrie _allowTrie = new();
        private int _count;

        public void AddRule(string normalizedDomain, DnsRuleType ruleType, string sourceName, bool exactOnly)
        {
            _count++;
            if (ruleType == DnsRuleType.Allow)
            {
                _allowSet.Add(normalizedDomain);
                _allowSources.TryAdd(normalizedDomain, sourceName);
                if (!exactOnly)
                {
                    _allowTrie.Insert(normalizedDomain, sourceName);
                }
            }
            else
            {
                _blockSet.Add(normalizedDomain);
                _blockSources.TryAdd(normalizedDomain, sourceName);
                if (!exactOnly)
                {
                    _blockTrie.Insert(normalizedDomain, sourceName);
                }
            }
        }

        public FilterSnapshot Build() => new(_blockSet, _blockSources, _allowSet, _allowSources, _blockTrie, _allowTrie, _count);
    }

    /// <summary>
    /// Label-boundary-aware reverse-domain Trie (e.g. "com" -> "doubleclick" -> "ad").
    /// Prevents false positives like "notads.com" matching "ads.com".
    /// </summary>
    private sealed class ReverseLabelTrie
    {
        private sealed class Node
        {
            public Dictionary<string, Node>? Children;
            public string? TerminalRule;
            public string? SourceName;
        }

        private readonly Node _root = new();

        public void Insert(string normalizedDomain, string sourceName)
        {
            var labels = normalizedDomain.Split('.');
            var node = _root;
            for (int i = labels.Length - 1; i >= 0; i--)
            {
                node.Children ??= new Dictionary<string, Node>(StringComparer.Ordinal);
                if (!node.Children.TryGetValue(labels[i], out var child))
                {
                    child = new Node();
                    node.Children[labels[i]] = child;
                }

                node = child;
            }

            node.TerminalRule = normalizedDomain;
            node.SourceName = sourceName;
        }

        public bool TryMatchSuffix(string normalizedDomain, out string matchedRule, out string sourceName)
        {
            matchedRule = string.Empty;
            sourceName = string.Empty;

            var node = _root;
            int end = normalizedDomain.Length;

            while (end > 0)
            {
                int dot = normalizedDomain.LastIndexOf('.', end - 1);
                int start = dot + 1;
                string label = normalizedDomain.Substring(start, end - start);

                if (node.Children is null || !node.Children.TryGetValue(label, out var next))
                {
                    return false;
                }

                node = next;
                if (node.TerminalRule is not null)
                {
                    matchedRule = node.TerminalRule;
                    sourceName = node.SourceName ?? "Filter";
                    return true;
                }

                end = dot;
            }

            return false;
        }
    }
}
