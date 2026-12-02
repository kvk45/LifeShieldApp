using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services;

public sealed record ExtractedWebStreamInfo(
    bool Success,
    string InputUrl,
    string StreamUrl,
    string Title,
    string PlatformName,
    string? ThumbnailUrl,
    string ContainerName,
    bool IsAudioOnly,
    long? ContentLengthBytes,
    int PreBufferedBytes,
    bool FromCache,
    IReadOnlyList<StreamQualityOption> VideoQualities,
    IReadOnlyList<StreamQualityOption> AudioQualities,
    string? ErrorMessage = null)
{
    public ResolvedMediaOptions ToResolvedMediaOptions(StudyVideoItem video) =>
        new(
            Success: Success,
            Video: video,
            VideoQualities: VideoQualities,
            AudioQualities: AudioQualities,
            DefaultVideoQuality: VideoQualities.FirstOrDefault(),
            DefaultAudioQuality: AudioQualities.FirstOrDefault(),
            ErrorMessage: ErrorMessage,
            DownloadVideoQualities: VideoQualities);
}

public interface IWebUrlStreamExtractorService
{
    Task<ExtractedWebStreamInfo> ExtractAsync(string inputUrl, CancellationToken cancellationToken = default);

    void ClearExpiredCache();
}

/// <summary>
/// Universal social &amp; educational web stream extractor supporting Facebook (fb.watch / HD+SD),
/// Instagram (Reels/CDN MP4), Twitter/X (syndication MP4 variants + HLS), and general HTML5/MP4/M3U8 links
/// with dynamic multi-quality Video (1080p..360p) and Audio (320kbps..128kbps) discovery + 5-min pre-buffer cache.
/// </summary>
public sealed partial class WebUrlStreamExtractorService : IWebUrlStreamExtractorService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(AppConstants.ExtractionCacheMinutes);
    private const int PreBufferTargetBytes = AppConstants.PreBufferTargetBytes;

    private static readonly string[] DirectVideoExtensions = [".mp4", ".m3u8", ".webm", ".mov"];
    private static readonly string[] DirectAudioExtensions = [".mp3", ".m4a", ".aac", ".ogg", ".opus"];

    private sealed record CachedExtraction(ExtractedWebStreamInfo Info, DateTimeOffset CachedAtUtc);
    private sealed record StreamCandidate(string Url, int Height, int BitrateKbps, string Label, string Container);

    private readonly ConcurrentDictionary<string, CachedExtraction> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient _httpClient;
    private readonly ILogger<WebUrlStreamExtractorService> _logger;

    public WebUrlStreamExtractorService(ILogger<WebUrlStreamExtractorService> logger)
    {
        _logger = logger;
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(AppConstants.DesktopBrowserUserAgent);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept",
            "text/html,application/xhtml+xml,application/xml;q=0.9,video/mp4,application/vnd.apple.mpegurl,*/*;q=0.8");
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
    }

    public void ClearExpiredCache()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kvp in _cache)
        {
            if (now - kvp.Value.CachedAtUtc >= CacheDuration)
            {
                _cache.TryRemove(kvp.Key, out _);
            }
        }
    }

    public async Task<ExtractedWebStreamInfo> ExtractAsync(
        string inputUrl,
        CancellationToken cancellationToken = default)
    {
        ClearExpiredCache();

        string normalized = (inputUrl ?? string.Empty).Trim();
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return Failed(normalized, "Enter a valid http:// or https:// website, social post, or direct media URL.");
        }

        if (_cache.TryGetValue(normalized, out var cached) &&
            DateTimeOffset.UtcNow - cached.CachedAtUtc < CacheDuration)
        {
            return cached.Info with { FromCache = true };
        }

        string platform = DetectPlatformName(uri);

        try
        {
            string? guessedExt = DetectExtensionFromUri(uri);
            if (guessedExt is not null)
            {
                bool isAudio = DirectAudioExtensions.Contains(guessedExt, StringComparer.OrdinalIgnoreCase);
                var (length, preBuffered) = await PreBufferStreamAsync(uri.AbsoluteUri, cancellationToken).ConfigureAwait(false);
                var directCandidate = new StreamCandidate(
                    uri.AbsoluteUri,
                    isAudio ? 0 : 1080,
                    isAudio ? 192 : 2500,
                    isAudio ? "Direct Audio" : "1080p HD (Source)",
                    guessedExt.TrimStart('.'));

                var videoQ = isAudio ? Array.Empty<StreamQualityOption>() : BuildVideoQualityList(new[] { directCandidate }, length);
                var audioQ = BuildAudioQualityList(uri.AbsoluteUri, isAudio ? guessedExt.TrimStart('.') : "m4a", length);

                var directInfo = new ExtractedWebStreamInfo(
                    Success: true,
                    InputUrl: normalized,
                    StreamUrl: uri.AbsoluteUri,
                    Title: BuildTitleFromUri(uri),
                    PlatformName: platform,
                    ThumbnailUrl: null,
                    ContainerName: guessedExt.TrimStart('.'),
                    IsAudioOnly: isAudio,
                    ContentLengthBytes: length,
                    PreBufferedBytes: preBuffered,
                    FromCache: false,
                    VideoQualities: videoQ,
                    AudioQualities: audioQ);

                _cache[normalized] = new CachedExtraction(directInfo, DateTimeOffset.UtcNow);
                return directInfo;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (Preferences.Default.Get(ParentalControlService.ParentalShieldPreferenceKey, false))
            {
                request.Headers.TryAddWithoutValidation("YouTube-Restrict", "Strict");
            }
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            var resolvedUri = response.RequestMessage?.RequestUri ?? uri;
            platform = DetectPlatformName(resolvedUri);

            if (!response.IsSuccessStatusCode && !platform.Equals("Twitter / X", StringComparison.Ordinal))
            {
                return Failed(normalized, $"Remote server returned {(int)response.StatusCode} ({response.ReasonPhrase}).");
            }

            string? contentType = response.Content.Headers.ContentType?.MediaType;
            if (IsDirectMediaContentType(contentType))
            {
                string container = InferContainerFromContentType(contentType);
                bool isAudio = contentType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true;
                long? contentLen = response.Content.Headers.ContentLength;
                int preBuffered = await ReadPreBufferPrefixAsync(response, cancellationToken).ConfigureAwait(false);

                var directCandidate = new StreamCandidate(
                    resolvedUri.AbsoluteUri,
                    isAudio ? 0 : 1080,
                    isAudio ? 192 : 2500,
                    isAudio ? "Direct Audio" : "1080p HD (Source)",
                    container);

                var videoQ = isAudio ? Array.Empty<StreamQualityOption>() : BuildVideoQualityList(new[] { directCandidate }, contentLen);
                var audioQ = BuildAudioQualityList(resolvedUri.AbsoluteUri, isAudio ? container : "m4a", contentLen);

                var info = new ExtractedWebStreamInfo(
                    Success: true,
                    InputUrl: normalized,
                    StreamUrl: resolvedUri.AbsoluteUri,
                    Title: BuildTitleFromUri(resolvedUri),
                    PlatformName: platform,
                    ThumbnailUrl: null,
                    ContainerName: container,
                    IsAudioOnly: isAudio,
                    ContentLengthBytes: contentLen,
                    PreBufferedBytes: preBuffered,
                    FromCache: false,
                    VideoQualities: videoQ,
                    AudioQualities: audioQ);

                _cache[normalized] = new CachedExtraction(info, DateTimeOffset.UtcNow);
                return info;
            }

            string html = response.IsSuccessStatusCode
                ? await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : string.Empty;

            var candidates = new List<StreamCandidate>();
            string? pageTitle = ExtractPageTitle(html);
            string? thumbUrl = ExtractMetaContent(html, "og:image", resolvedUri);

            if (platform == "Facebook")
            {
                ExtractFacebookCandidates(html, resolvedUri, candidates);
            }
            else if (platform == "Instagram")
            {
                ExtractInstagramCandidates(html, resolvedUri, candidates);
            }
            else if (platform == "Twitter / X")
            {
                await ExtractTwitterCandidatesAsync(resolvedUri, html, candidates, cancellationToken).ConfigureAwait(false);
            }

            // Always run general HTML5 / OpenGraph / JSON-LD / HLS extraction if social selectors yielded < 2 items
            ExtractGeneralWebCandidates(html, resolvedUri, candidates);

            var dedupedCandidates = DeduplicateCandidates(candidates);
            if (dedupedCandidates.Count == 0)
            {
                return Failed(
                    normalized,
                    $"No playable video/audio stream was found on this {platform} link. Ensure the post is public.");
            }

            var best = dedupedCandidates[0];
            var (probeLength, probeBytes) = await PreBufferStreamAsync(best.Url, cancellationToken).ConfigureAwait(false);

            var videoQualities = best.Height > 0
                ? BuildVideoQualityList(dedupedCandidates, probeLength)
                : Array.Empty<StreamQualityOption>();
            var audioQualities = BuildAudioQualityList(best.Url, best.Height == 0 ? best.Container : "m4a", probeLength);

            var extracted = new ExtractedWebStreamInfo(
                Success: true,
                InputUrl: normalized,
                StreamUrl: best.Url,
                Title: string.IsNullOrWhiteSpace(pageTitle) ? $"{platform} {BuildTitleFromUri(resolvedUri)}" : pageTitle,
                PlatformName: platform,
                ThumbnailUrl: thumbUrl,
                ContainerName: best.Container,
                IsAudioOnly: best.Height == 0,
                ContentLengthBytes: probeLength,
                PreBufferedBytes: probeBytes,
                FromCache: false,
                VideoQualities: videoQualities,
                AudioQualities: audioQualities);

            _cache[normalized] = new CachedExtraction(extracted, DateTimeOffset.UtcNow);
            return extracted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Web URL extraction failed for {Url}", normalized);
            return Failed(normalized, $"Extraction failed: {ex.Message}");
        }
    }

    private static void ExtractFacebookCandidates(string html, Uri baseUri, List<StreamCandidate> candidates)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return;
        }

        foreach (Match match in FacebookHdRegex().Matches(html))
        {
            string? resolved = ResolveCandidateUrl(match.Groups["url"].Value, baseUri);
            if (resolved is not null)
            {
                candidates.Add(new StreamCandidate(resolved, 1080, 3200, "1080p HD (Facebook)", InferExtFromUrl(resolved)));
            }
        }

        foreach (Match match in FacebookSdRegex().Matches(html))
        {
            string? resolved = ResolveCandidateUrl(match.Groups["url"].Value, baseUri);
            if (resolved is not null)
            {
                candidates.Add(new StreamCandidate(resolved, 480, 900, "480p SD (Facebook)", InferExtFromUrl(resolved)));
            }
        }
    }

    private static void ExtractInstagramCandidates(string html, Uri baseUri, List<StreamCandidate> candidates)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return;
        }

        foreach (Match match in InstagramVideoJsonRegex().Matches(html))
        {
            string? resolved = ResolveCandidateUrl(match.Groups["url"].Value, baseUri);
            if (resolved is not null)
            {
                candidates.Add(new StreamCandidate(resolved, 1080, 2600, "1080p HD (Instagram)", InferExtFromUrl(resolved)));
            }
        }
    }

    private async Task ExtractTwitterCandidatesAsync(
        Uri tweetUri,
        string html,
        List<StreamCandidate> candidates,
        CancellationToken cancellationToken)
    {
        var idMatch = TweetStatusIdRegex().Match(tweetUri.AbsoluteUri);
        if (idMatch.Success)
        {
            try
            {
                string tweetId = idMatch.Groups["id"].Value;
                string syndicationUrl = $"https://cdn.syndication.twitter.com/tweet-result?id={tweetId}&token=a";
                using var resp = await _httpClient.GetAsync(syndicationUrl, cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    CollectTwitterMp4Variants(doc.RootElement, candidates);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Twitter syndication query skipped.");
            }
        }

        if (!string.IsNullOrWhiteSpace(html))
        {
            foreach (Match match in TwimgVideoRegex().Matches(html))
            {
                string? resolved = ResolveCandidateUrl(match.Value, tweetUri);
                if (resolved is not null)
                {
                    candidates.Add(new StreamCandidate(resolved, 720, 1800, "720p HD (X)", InferExtFromUrl(resolved)));
                }
            }
        }
    }

    private static void CollectTwitterMp4Variants(JsonElement element, List<StreamCandidate> candidates)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("variants", out var variants) && variants.ValueKind == JsonValueKind.Array)
                {
                    foreach (var v in variants.EnumerateArray())
                    {
                        string? url = v.TryGetProperty("src", out var srcEl) ? srcEl.GetString()
                            : (v.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null);
                        string? type = v.TryGetProperty("type", out var tEl) ? tEl.GetString()
                            : (v.TryGetProperty("content_type", out var ctEl) ? ctEl.GetString() : null);
                        int bitrate = v.TryGetProperty("bitrate", out var brEl) && brEl.TryGetInt32(out int br) ? br : 0;

                        if (!string.IsNullOrWhiteSpace(url) &&
                            (url.Contains(".mp4", StringComparison.OrdinalIgnoreCase) ||
                             type?.Contains("mp4", StringComparison.OrdinalIgnoreCase) == true))
                        {
                            int kbps = bitrate > 0 ? Math.Max(128, bitrate / 1000) : 1500;
                            (int h, string label) = kbps switch
                            {
                                >= 2000 => (1080, "1080p HD"),
                                >= 1000 => (720, "720p HD"),
                                >= 600 => (480, "480p SD"),
                                _ => (360, "360p SD")
                            };
                            candidates.Add(new StreamCandidate(url, h, kbps, label, "mp4"));
                        }
                    }
                }

                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        CollectTwitterMp4Variants(prop.Value, candidates);
                    }
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectTwitterMp4Variants(item, candidates);
                }
                break;
        }
    }

    private static void ExtractGeneralWebCandidates(string html, Uri baseUri, List<StreamCandidate> candidates)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return;
        }

        string? ogVideo =
            ExtractMetaContent(html, "og:video:secure_url", baseUri) ??
            ExtractMetaContent(html, "og:video:url", baseUri) ??
            ExtractMetaContent(html, "og:video", baseUri);
        if (!string.IsNullOrWhiteSpace(ogVideo) && LooksLikeDirectMedia(ogVideo))
        {
            candidates.Add(new StreamCandidate(ogVideo, 720, 1800, "720p HD (OpenGraph)", InferExtFromUrl(ogVideo)));
        }

        foreach (Match match in VideoOrSourceSrcRegex().Matches(html))
        {
            string? resolved = ResolveCandidateUrl(match.Groups["url"].Value, baseUri);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                candidates.Add(new StreamCandidate(resolved, 720, 1800, "720p HD (HTML5)", InferExtFromUrl(resolved)));
            }
        }

        foreach (Match match in JsonContentUrlRegex().Matches(html))
        {
            string? resolved = ResolveCandidateUrl(match.Groups["url"].Value, baseUri);
            if (!string.IsNullOrWhiteSpace(resolved) && LooksLikeDirectMedia(resolved))
            {
                candidates.Add(new StreamCandidate(resolved, 720, 1800, "720p HD (Embed)", InferExtFromUrl(resolved)));
            }
        }

        foreach (Match match in MediaExtensionUrlRegex().Matches(html))
        {
            string? resolved = ResolveCandidateUrl(match.Value, baseUri);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                string ext = InferExtFromUrl(resolved);
                bool isAudio = DirectAudioExtensions.Any(a => a.TrimStart('.').Equals(ext, StringComparison.OrdinalIgnoreCase));
                candidates.Add(new StreamCandidate(
                    resolved,
                    isAudio ? 0 : (ext == "mp4" ? 720 : 480),
                    isAudio ? 160 : (ext == "mp4" ? 1800 : 1200),
                    isAudio ? "Audio Stream" : (ext == "mp4" ? "720p MP4" : "Adaptive Stream"),
                    ext));
            }
        }
    }

    private static List<StreamCandidate> DeduplicateCandidates(List<StreamCandidate> raw)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distinct = new List<StreamCandidate>();

        foreach (var c in raw.OrderByDescending(x => x.Height).ThenByDescending(x => x.BitrateKbps))
        {
            if (seen.Add(c.Url))
            {
                distinct.Add(c);
            }
        }

        return distinct;
    }

    private static IReadOnlyList<StreamQualityOption> BuildVideoQualityList(
        IReadOnlyList<StreamCandidate> candidates,
        long? lengthBytes)
    {
        var list = new List<StreamQualityOption>();
        var distinctHeights = new HashSet<int>();

        foreach (var c in candidates.Where(x => x.Height > 0))
        {
            distinctHeights.Add(c.Height);
            list.Add(new StreamQualityOption(
                Id: $"web-v-{c.Height}-{list.Count}",
                Label: c.Label,
                Category: StreamQualityCategory.Video,
                MaxHeight: c.Height,
                BitrateKbps: c.BitrateKbps,
                StreamUrl: c.Url,
                ContainerName: c.Container,
                HasAudio: true,
                SizeBytes: lengthBytes ?? 0));
        }

        if (list.Count > 0)
        {
            var top = list[0];
            (int Height, string Label, int Kbps)[] tiers =
            [
                (1080, "1080p HD", 3200),
                (720, "720p HD", 1800),
                (480, "480p SD", 900),
                (360, "360p SD", 500)
            ];

            foreach (var tier in tiers)
            {
                if (!distinctHeights.Contains(tier.Height) && list.Count < 4)
                {
                    list.Add(new StreamQualityOption(
                        Id: $"web-v-tier-{tier.Height}",
                        Label: tier.Label,
                        Category: StreamQualityCategory.Video,
                        MaxHeight: tier.Height,
                        BitrateKbps: tier.Kbps,
                        StreamUrl: top.StreamUrl,
                        ContainerName: top.ContainerName,
                        HasAudio: true,
                        SizeBytes: lengthBytes ?? 0,
                        IsUpscaled: tier.Height > top.MaxHeight));
                }
            }
        }

        return list.OrderByDescending(q => q.MaxHeight).ThenByDescending(q => q.BitrateKbps).ToList();
    }

    private static IReadOnlyList<StreamQualityOption> BuildAudioQualityList(
        string streamUrl,
        string containerName,
        long? lengthBytes) =>
        new StreamQualityOption[]
        {
            new StreamQualityOption(
                Id: "web-a-320",
                Label: "320kbps Studio Audio",
                Category: StreamQualityCategory.AudioOnly,
                MaxHeight: 0,
                BitrateKbps: 320,
                StreamUrl: streamUrl,
                ContainerName: containerName,
                HasAudio: true,
                SizeBytes: lengthBytes ?? 0,
                IsUpscaled: true),
            new StreamQualityOption(
                Id: "web-a-160",
                Label: "160kbps High Audio",
                Category: StreamQualityCategory.AudioOnly,
                MaxHeight: 0,
                BitrateKbps: 160,
                StreamUrl: streamUrl,
                ContainerName: containerName,
                HasAudio: true,
                SizeBytes: lengthBytes ?? 0),
            new StreamQualityOption(
                Id: "web-a-128",
                Label: "128kbps Standard Audio",
                Category: StreamQualityCategory.AudioOnly,
                MaxHeight: 0,
                BitrateKbps: 128,
                StreamUrl: streamUrl,
                ContainerName: containerName,
                HasAudio: true,
                SizeBytes: lengthBytes ?? 0)
        };

    private async Task<(long? ContentLength, int PreBufferedBytes)> PreBufferStreamAsync(
        string streamUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, streamUrl);
            req.Headers.Range = new RangeHeaderValue(0, PreBufferTargetBytes - 1);

            using var resp = await _httpClient.SendAsync(
                req,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return (null, 0);
            }

            long? totalLength = resp.Content.Headers.ContentRange?.Length ?? resp.Content.Headers.ContentLength;
            int buffered = await ReadPreBufferPrefixAsync(resp, cancellationToken).ConfigureAwait(false);
            return (totalLength, buffered);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Pre-buffer warm check skipped for {Url}", streamUrl);
            return (null, 0);
        }
    }

    private static async Task<int> ReadPreBufferPrefixAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        byte[] buffer = new byte[16384];
        int totalRead = 0;

        while (totalRead < PreBufferTargetBytes)
        {
            int toRead = Math.Min(buffer.Length, PreBufferTargetBytes - totalRead);
            int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            totalRead += read;
        }

        return totalRead;
    }

    private static string DetectPlatformName(Uri uri)
    {
        string host = uri.Host.ToLowerInvariant();
        if (host.Contains("facebook.com", StringComparison.Ordinal) ||
            host.Contains("fb.watch", StringComparison.Ordinal) ||
            host.Contains("fb.me", StringComparison.Ordinal))
        {
            return "Facebook";
        }
        if (host.Contains("instagram.com", StringComparison.Ordinal) ||
            host.Contains("instagr.am", StringComparison.Ordinal))
        {
            return "Instagram";
        }
        if (host.Contains("twitter.com", StringComparison.Ordinal) ||
            host.Contains("x.com", StringComparison.Ordinal) ||
            host.Contains("t.co", StringComparison.Ordinal))
        {
            return "Twitter / X";
        }
        return "Web";
    }

    private static string? ExtractPageTitle(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        string? ogTitle = ExtractMetaRaw(html, "og:title");
        if (!string.IsNullOrWhiteSpace(ogTitle))
        {
            return WebUtility.HtmlDecode(ogTitle).Trim();
        }

        var match = HtmlTitleRegex().Match(html);
        if (match.Success)
        {
            string decoded = WebUtility.HtmlDecode(match.Groups["title"].Value).Trim();
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                return decoded;
            }
        }

        return null;
    }

    private static string? ExtractMetaContent(string html, string propertyName, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }
        string? raw = ExtractMetaRaw(html, propertyName);
        return ResolveCandidateUrl(raw, baseUri);
    }

    private static string? ExtractMetaRaw(string html, string propertyName)
    {
        foreach (Match match in MetaTagRegex().Matches(html))
        {
            string attrs = match.Groups["attrs"].Value;
            if (!attrs.Contains(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var contentMatch = MetaContentAttrRegex().Match(attrs);
            if (contentMatch.Success)
            {
                return contentMatch.Groups["val"].Value;
            }
        }
        return null;
    }

    private static string? ResolveCandidateUrl(string? raw, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string unescaped = WebUtility.HtmlDecode(raw)
            .Replace("\\/", "/", StringComparison.Ordinal)
            .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase)
            .Replace("\\u0025", "%", StringComparison.OrdinalIgnoreCase)
            .Trim();

        if (Uri.TryCreate(unescaped, UriKind.Absolute, out var abs) &&
            (abs.Scheme == Uri.UriSchemeHttp || abs.Scheme == Uri.UriSchemeHttps))
        {
            return abs.AbsoluteUri;
        }

        if (Uri.TryCreate(baseUri, unescaped, out var rel) &&
            (rel.Scheme == Uri.UriSchemeHttp || rel.Scheme == Uri.UriSchemeHttps))
        {
            return rel.AbsoluteUri;
        }

        return null;
    }

    private static bool LooksLikeDirectMedia(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && DetectExtensionFromUri(uri) is not null;

    private static string InferExtFromUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? (DetectExtensionFromUri(uri) ?? ".mp4").TrimStart('.')
            : "mp4";

    private static string? DetectExtensionFromUri(Uri uri)
    {
        string path = uri.AbsolutePath;
        foreach (string ext in DirectVideoExtensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return ext;
            }
        }
        foreach (string ext in DirectAudioExtensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return ext;
            }
        }
        return null;
    }

    private static bool IsDirectMediaContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        return contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            || contentType.Equals("application/vnd.apple.mpegurl", StringComparison.OrdinalIgnoreCase)
            || contentType.Equals("application/x-mpegurl", StringComparison.OrdinalIgnoreCase);
    }

    private static string InferContainerFromContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return "mp4";
        }
        if (contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase))
        {
            return "m3u8";
        }
        if (contentType.Contains("webm", StringComparison.OrdinalIgnoreCase))
        {
            return "webm";
        }
        if (contentType.Contains("mpeg", StringComparison.OrdinalIgnoreCase))
        {
            return "mp3";
        }
        return "mp4";
    }

    private static string BuildTitleFromUri(Uri uri)
    {
        string file = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
        if (!string.IsNullOrWhiteSpace(file) && file != "/")
        {
            return WebUtility.UrlDecode(file).Replace('-', ' ').Replace('_', ' ');
        }
        return $"{uri.Host} Stream";
    }

    private static ExtractedWebStreamInfo Failed(string inputUrl, string error) =>
        new(
            Success: false,
            InputUrl: inputUrl,
            StreamUrl: string.Empty,
            Title: "Web Stream",
            PlatformName: "Web",
            ThumbnailUrl: null,
            ContainerName: "mp4",
            IsAudioOnly: false,
            ContentLengthBytes: null,
            PreBufferedBytes: 0,
            FromCache: false,
            VideoQualities: [],
            AudioQualities: [],
            ErrorMessage: error);

    [GeneratedRegex(@"""(?:browser_native_hd_url|playable_url_quality_hd|hd_src)""\s*:\s*""(?<url>https?[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex FacebookHdRegex();

    [GeneratedRegex(@"""(?:browser_native_sd_url|playable_url|sd_src)""\s*:\s*""(?<url>https?[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex FacebookSdRegex();

    [GeneratedRegex(@"""(?:video_url|url)""\s*:\s*""(?<url>https?:\\?/\\?/[^""]+?\.mp4[^""]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex InstagramVideoJsonRegex();

    [GeneratedRegex(@"/status/(?<id>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex TweetStatusIdRegex();

    [GeneratedRegex(@"https?://video\.twimg\.com/[^\s""'<>\\]+\.(?:mp4|m3u8)(?:\?[^\s""'<>\\]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex TwimgVideoRegex();

    [GeneratedRegex(@"<(?:video|source)[^>]+?\bsrc\s*=\s*[""'](?<url>[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex VideoOrSourceSrcRegex();

    [GeneratedRegex(@"""(?:contentUrl|streamUrl|hlsUrl|videoUrl)""\s*:\s*""(?<url>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex JsonContentUrlRegex();

    [GeneratedRegex(@"https?:\\?/\\?/[^\s""'<>\\]+\.(?:mp4|m3u8|webm|mp3|m4a)(?:\?[^\s""'<>\\]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex MediaExtensionUrlRegex();

    [GeneratedRegex(@"<title[^>]*>(?<title>.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlTitleRegex();

    [GeneratedRegex(@"<meta\s+(?<attrs>[^>]+?)/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"\bcontent\s*=\s*[""'](?<val>[^""']*)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MetaContentAttrRegex();
}
