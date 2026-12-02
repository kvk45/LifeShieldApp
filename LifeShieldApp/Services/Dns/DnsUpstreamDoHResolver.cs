using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services.Dns;

/// <summary>
/// Bounded-concurrency DNS-over-HTTPS (RFC 8484) upstream resolver with Cloudflare &amp; Quad9 endpoints.
/// Keeps TLS certificate validation strictly enabled per security baseline.
/// </summary>
public sealed class DnsUpstreamDoHResolver : IDnsUpstreamResolver, IDisposable
{
    private static readonly MediaTypeHeaderValue DnsMessageMediaType = new("application/dns-message");
    private static readonly Uri CloudflareDohUri = new("https://1.1.1.1/dns-query");
    private static readonly Uri Quad9DohUri = new("https://dns.quad9.net/dns-query");
    private static readonly Uri CloudflareFamilyDohUri = new("https://family.cloudflare-dns.com/dns-query");
    private static readonly Uri CleanBrowsingFamilyDohUri = new("https://doh.cleanbrowsing.org/doh/family-filter/dns-query");

    private readonly HttpClient _httpClient;
    private readonly ILogger<DnsUpstreamDoHResolver> _logger;
    private readonly SemaphoreSlim _concurrencyGate = new(16, 16);

    private static bool IsFamilyModeEnabled =>
        Preferences.Default.Get(ParentalControlService.ParentalShieldPreferenceKey, false)
        || Preferences.Default.Get("lifeshield_zero_ad_vpn_active", false);

    public DnsUpstreamDoHResolver(ILogger<DnsUpstreamDoHResolver> logger)
    {
        _logger = logger;
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 16
        };

        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
    }

    public string ActiveEndpointLabel => IsFamilyModeEnabled
        ? "Family DNS (Cloudflare 1.1.1.3 + CleanBrowsing)"
        : "Cloudflare DoH (1.1.1.1) + Quad9 Fallback";

    public async ValueTask<int> ResolveAsync(
        ReadOnlyMemory<byte> request,
        Memory<byte> response,
        CancellationToken cancellationToken = default)
    {
        if (request.Length < DnsPacketParser.DnsHeaderLength)
        {
            return 0;
        }

        Uri primary = IsFamilyModeEnabled ? CloudflareFamilyDohUri : CloudflareDohUri;
        Uri fallback = IsFamilyModeEnabled ? CleanBrowsingFamilyDohUri : Quad9DohUri;

        await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var payload = await TryQueryEndpointAsync(primary, request, cancellationToken)
                .ConfigureAwait(false);

            payload ??= await TryQueryEndpointAsync(fallback, request, cancellationToken)
                .ConfigureAwait(false);

            if (payload is null || payload.Length < DnsPacketParser.DnsHeaderLength || payload.Length > response.Length)
            {
                return 0;
            }

            payload.AsSpan().CopyTo(response.Span);
            return payload.Length;
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    private async Task<byte[]?> TryQueryEndpointAsync(
        Uri endpoint,
        ReadOnlyMemory<byte> request,
        CancellationToken cancellationToken)
    {
        try
        {
            using var content = new ByteArrayContent(request.ToArray());
            content.Headers.ContentType = DnsMessageMediaType;

            using var msg = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = content
            };
            msg.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));

            using var resp = await _httpClient
                .SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "DoH request to {Endpoint} failed.", endpoint);
            return null;
        }
    }

    public void Dispose()
    {
        _concurrencyGate.Dispose();
        _httpClient.Dispose();
    }
}
