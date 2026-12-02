using LifeShieldApp.Models.Dns;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services.Dns;

/// <summary>
/// Bounded transactional blocklist feed importer (Hosts, AdGuard DNS ||domain^, @@||domain^).
/// A failed or corrupt download never removes the last-known-good snapshot.
/// </summary>
public sealed class DnsFeedUpdaterService : IDisposable
{
    private const int MaxFeedBytes = 5 * 1024 * 1024;
    private const int MaxAcceptedRulesPerFeed = 50_000;

    private readonly IDnsStore _dnsStore;
    private readonly IFilterEngine _filterEngine;
    private readonly ILogger<DnsFeedUpdaterService> _logger;
    private readonly HttpClient _httpClient;

    public DnsFeedUpdaterService(
        IDnsStore dnsStore,
        IFilterEngine filterEngine,
        ILogger<DnsFeedUpdaterService> logger)
    {
        _dnsStore = dnsStore;
        _filterEngine = filterEngine;
        _logger = logger;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task<(int UpdatedFeeds, int FailedFeeds)> RefreshAllEnabledFeedsAsync(CancellationToken cancellationToken = default)
    {
        var feeds = await _dnsStore.GetFeedsAsync(cancellationToken).ConfigureAwait(false);
        int updated = 0;
        int failed = 0;

        foreach (var feed in feeds.Where(f => f.IsEnabled))
        {
            try
            {
                bool ok = await RefreshFeedAsync(feed, cancellationToken).ConfigureAwait(false);
                if (ok)
                {
                    updated++;
                }
                else
                {
                    failed++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                _logger.LogWarning(ex, "Feed update failed for {FeedName}", feed.Name);
            }
        }

        if (updated > 0)
        {
            await _filterEngine.ReloadAsync(cancellationToken).ConfigureAwait(false);
        }

        return (updated, failed);
    }

    private async Task<bool> RefreshFeedAsync(BlocklistFeed feed, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(feed.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        using var response = await _httpClient
            .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            return false;
        }

        if (response.Content.Headers.ContentLength is > MaxFeedBytes)
        {
            return false;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        var lines = new List<string>(2048);
        int bytesApprox = 0;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            bytesApprox += line.Length * 2;
            if (bytesApprox > MaxFeedBytes)
            {
                break;
            }

            if (line.Length <= 512)
            {
                lines.Add(line);
            }
        }

        var blocked = new HashSet<string>(StringComparer.Ordinal);
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        DnsFilterEngine.ParseFilterLines(lines, blocked, allowed, MaxAcceptedRulesPerFeed);

        if (blocked.Count == 0 && allowed.Count == 0)
        {
            return false;
        }

        await _dnsStore.ReplaceFeedRulesAsync(
            feed.Id,
            blocked.ToList(),
            allowed.ToList(),
            $"Updated ({blocked.Count + allowed.Count} rules)",
            cancellationToken).ConfigureAwait(false);

        return true;
    }

    public void Dispose() => _httpClient.Dispose();
}
