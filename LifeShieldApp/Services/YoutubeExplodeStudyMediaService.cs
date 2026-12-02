using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LifeShieldApp.Models;
using Microsoft.Extensions.Logging;
using YoutubeExplode;
using YoutubeExplode.Channels;
using YoutubeExplode.Common;
using YoutubeExplode.Exceptions;
using YoutubeExplode.Playlists;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace LifeShieldApp.Services;

/// <summary>
/// Zero-auth, ad-free educational stream extractor powered by YoutubeExplode.
/// Exposes dynamic multi-resolution video tiers (144p..4K) and multi-bitrate audio-only tiers.
/// </summary>
public sealed partial class YoutubeExplodeStudyMediaService : IStudyMediaService, IDisposable
{
    private const int MaxConcurrentChannelFetches = 4;
    private const int MaxCachedManifests = 32;
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private static readonly TimeSpan PerChannelTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ManifestCacheTtl = TimeSpan.FromMinutes(10);

    private static readonly (int TargetHeight, string Label)[] VideoResolutionTiers =
    [
        (144, "144p"),
        (360, "360p"),
        (480, "480p"),
        (720, "720p"),
        (1080, "1080p"),
        (1440, "1440p"),
        (2160, "4K")
    ];

    private readonly IStudyChannelStore _channelStore;
    private readonly ILogger<YoutubeExplodeStudyMediaService> _logger;
    private readonly HttpClient _httpClient;
    private readonly YoutubeClient _youtube;
    private readonly SemaphoreSlim _channelGate = new(MaxConcurrentChannelFetches, MaxConcurrentChannelFetches);
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, ResolvedMediaOptions Options)> _manifestCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ChannelUploadCursor> _channelUploadCursors = new(StringComparer.Ordinal);

    private sealed class ChannelUploadCursor(string channelTitle, IAsyncEnumerator<PlaylistVideo> enumerator) : IDisposable
    {
        public string ChannelTitle { get; } = channelTitle;
        public IAsyncEnumerator<PlaylistVideo> Enumerator { get; } = enumerator;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public List<StudyVideoItem> CachedItems { get; } = [];
        public HashSet<string> SeenIds { get; } = new(StringComparer.Ordinal);
        public bool IsExhausted { get; set; }

        public void Dispose()
        {
            Gate.Dispose();
        }
    }

    private sealed class ParentalStrictHeaderHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Preferences.Default.Get(ParentalControlService.ParentalShieldPreferenceKey, false) &&
                !request.Headers.Contains("YouTube-Restrict"))
            {
                request.Headers.TryAddWithoutValidation("YouTube-Restrict", "Strict");
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    public YoutubeExplodeStudyMediaService(
        IStudyChannelStore channelStore,
        ILogger<YoutubeExplodeStudyMediaService> logger)
    {
        _channelStore = channelStore;
        _logger = logger;

        var socketsHandler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(6),
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = System.Net.DecompressionMethods.All
        };

        var handler = new ParentalStrictHeaderHandler(socketsHandler);
        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.youtube.com/");

        _youtube = new YoutubeClient(_httpClient);
    }

    public IReadOnlyDictionary<string, string> GetPlaybackHttpHeaders()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = BrowserUserAgent,
            ["Referer"] = "https://www.youtube.com/"
        };

        if (Preferences.Default.Get(ParentalControlService.ParentalShieldPreferenceKey, false))
        {
            headers["YouTube-Restrict"] = "Strict";
        }

        return headers;
    }

    public async Task<StudyFeedResult> GetSubscribedFeedAsync(
        int videosPerChannel = 9,
        CancellationToken cancellationToken = default)
    {
        var clampedPerChannel = Math.Clamp(videosPerChannel, 1, 15);
        var channels = await _channelStore.GetEnabledChannelsAsync(cancellationToken).ConfigureAwait(false);

        if (channels.Count == 0)
        {
            return new StudyFeedResult([], 0, 0, 0, []);
        }

        var perChannelLists = new ConcurrentDictionary<int, IReadOnlyList<StudyVideoItem>>();
        var warnings = new ConcurrentBag<string>();
        var succeeded = 0;
        var failed = 0;

        var tasks = channels.Select(async channel =>
        {
            await _channelGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(PerChannelTimeout);

                var uploads = await FetchChannelUploadsSafeAsync(channel, clampedPerChannel, timeoutCts.Token)
                    .ConfigureAwait(false);

                perChannelLists[channel.Id] = uploads;
                Interlocked.Increment(ref succeeded);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failed);
                var label = string.IsNullOrWhiteSpace(channel.DisplayName) ? channel.Identifier : channel.DisplayName;
                warnings.Add($"{label}: {ex.Message}");
                _logger.LogWarning(ex, "Failed to load uploads for channel {ChannelIdentifier}", channel.Identifier);
            }
            finally
            {
                _channelGate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var orderedBatches = channels
            .Select(c => perChannelLists.TryGetValue(c.Id, out var list) ? list : [])
            .Where(list => list.Count > 0)
            .ToList();

        var combined = new List<StudyVideoItem>(orderedBatches.Sum(b => b.Count));
        var seenVideoIds = new HashSet<string>(StringComparer.Ordinal);
        var maxDepth = orderedBatches.Count == 0 ? 0 : orderedBatches.Max(b => b.Count);

        for (var depth = 0; depth < maxDepth; depth++)
        {
            foreach (var batch in orderedBatches)
            {
                if (depth >= batch.Count)
                {
                    continue;
                }

                var item = batch[depth];
                if (seenVideoIds.Add(item.VideoId))
                {
                    combined.Add(item);
                }
            }
        }

        return new StudyFeedResult(
            Videos: combined,
            TotalChannels: channels.Count,
            SucceededChannels: succeeded,
            FailedChannels: failed,
            Warnings: warnings.ToArray());
    }

    public async Task<IReadOnlyList<StudyVideoItem>> SearchEducationalVideosAsync(
        string query,
        int maxResults = 25,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var trimmed = query.Trim();
        var limit = Math.Clamp(maxResults, 1, 40);
        var results = new List<StudyVideoItem>(limit);

        await foreach (var video in _youtube.Search.GetVideosAsync(trimmed, cancellationToken).ConfigureAwait(false))
        {
            results.Add(MapToStudyVideo(video));
            if (results.Count >= limit)
            {
                break;
            }
        }

        return results;
    }

    public async Task<SubscribedChannel> ResolveChannelAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);

        var channel = await ResolveYoutubeChannelAsync(identifier.Trim(), cancellationToken).ConfigureAwait(false);
        var thumbnail = channel.Thumbnails.TryGetWithHighestResolution()?.Url;

        return new SubscribedChannel
        {
            Identifier = identifier.Trim(),
            ResolvedChannelId = channel.Id.Value,
            DisplayName = channel.Title,
            ThumbnailUrl = thumbnail,
            IsEnabled = true,
            LastSyncedUtc = DateTime.UtcNow,
            CreatedUtc = DateTime.UtcNow
        };
    }

    public async Task<ResolvedStreamResult> ResolvePlaybackStreamAsync(
        StudyVideoItem video,
        bool audioOnly = false,
        CancellationToken cancellationToken = default)
    {
        var options = await ResolveStreamOptionsAsync(video, cancellationToken).ConfigureAwait(false);
        if (!options.Success)
        {
            return ResolvedStreamResult.Failed(video, options.ErrorMessage ?? "Stream unavailable.");
        }

        var selected = audioOnly
            ? options.DefaultAudioQuality ?? options.DefaultVideoQuality
            : options.DefaultVideoQuality ?? options.DefaultAudioQuality;

        return selected is null
            ? ResolvedStreamResult.Failed(video, "No compatible native media stream found.")
            : ResolvedStreamResult.Succeeded(
                video,
                selected.StreamUrl,
                $"{selected.Label} • {selected.ContainerName}",
                selected.Category == StreamQualityCategory.AudioOnly);
    }

    public async Task<Uri?> GetStreamUriAsync(
        string videoId,
        bool audioOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return null;
        }

        string cleanId = videoId.Trim();
        var dummyVideo = new StudyVideoItem(cleanId, "Lecture", "Channel", string.Empty, string.Empty, null, null, $"https://www.youtube.com/watch?v={cleanId}");
        var options = await ResolveStreamOptionsAsync(dummyVideo, cancellationToken).ConfigureAwait(false);
        if (!options.Success)
        {
            return null;
        }

        var chosen = audioOnly
            ? options.DefaultAudioQuality ?? options.DefaultVideoQuality
            : options.DefaultVideoQuality ?? options.DefaultAudioQuality;

        return chosen is not null && Uri.TryCreate(chosen.StreamUrl, UriKind.Absolute, out var uri)
            ? uri
            : null;
    }

    public async Task<ResolvedMediaOptions> ResolveStreamOptionsAsync(
        StudyVideoItem video,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(video);

        if (_manifestCache.TryGetValue(video.VideoId, out var cached) &&
            DateTimeOffset.UtcNow < cached.ExpiresAt)
        {
            return cached.Options;
        }

        ResolvedMediaOptions? result = null;
        string? lastError = null;

        // Path A: Try YoutubeExplode manifest first
        try
        {
            var videoId = VideoId.Parse(video.VideoId);
            var manifest = await _youtube.Videos.Streams.GetManifestAsync(videoId, cancellationToken).ConfigureAwait(false);

            var muxed = manifest.GetMuxedStreams()
                .Where(s => !s.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var videoOnly = manifest.GetVideoOnlyStreams()
                .Where(s => !s.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var audioOnly = manifest.GetAudioOnlyStreams()
                .Where(s => !s.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (muxed.Count > 0)
            {
                var playbackVideoOptions = BuildMuxedPlaybackOptions(muxed, videoOnly);
                var downloadVideoOptions = BuildVideoQualityOptions(muxed, videoOnly);
                var audioOptions = BuildAudioQualityOptions(audioOnly);

                result = BuildFinalResolvedOptions(video, playbackVideoOptions, downloadVideoOptions, audioOptions);
            }
            else
            {
                // Even if manifest returned no muxed MP4, try cipher-free InnerTube mobile/TV clients first
                var innerTubeResult = await ResolveViaInnerTubePlayersAsync(video, cancellationToken).ConfigureAwait(false);
                if (innerTubeResult is { Success: true })
                {
                    result = innerTubeResult;
                }
                else
                {
                    var playbackVideoOptions = BuildMuxedPlaybackOptions(muxed, videoOnly);
                    var downloadVideoOptions = BuildVideoQualityOptions(muxed, videoOnly);
                    var audioOptions = BuildAudioQualityOptions(audioOnly);
                    if (playbackVideoOptions.Count > 0 || audioOptions.Count > 0)
                    {
                        result = BuildFinalResolvedOptions(video, playbackVideoOptions, downloadVideoOptions, audioOptions);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Bypasses "Failed to extract the cipher manifest" automatically via cipher-free InnerTube clients
            lastError = ex.Message;
            _logger.LogInformation(ex, "YoutubeExplode cipher/manifest extraction failed for {VideoId}; switching to cipher-free InnerTube clients.", video.VideoId);
        }

        // Path B: Automatic fallback to ANDROID_TESTSUITE / IOS / ANDROID_VR / TVHTML5 InnerTube endpoints
        if (result is null || !result.Success)
        {
            try
            {
                result = await ResolveViaInnerTubePlayersAsync(video, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError ??= ex.Message;
                _logger.LogWarning(ex, "InnerTube fallback failed for {VideoId}", video.VideoId);
            }
        }

        if (result is not null && result.Success)
        {
            if (_manifestCache.Count >= MaxCachedManifests)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var kvp in _manifestCache)
                {
                    if (now >= kvp.Value.ExpiresAt)
                    {
                        _manifestCache.TryRemove(kvp.Key, out _);
                    }
                }
                if (_manifestCache.Count >= MaxCachedManifests)
                {
                    var oldestKey = _manifestCache.OrderBy(k => k.Value.ExpiresAt).FirstOrDefault().Key;
                    if (oldestKey is not null)
                    {
                        _manifestCache.TryRemove(oldestKey, out _);
                    }
                }
            }

            _manifestCache[video.VideoId] = (DateTimeOffset.UtcNow.Add(ManifestCacheTtl), result);
            return result;
        }

        return ResolvedMediaOptions.Failed(video, $"Could not extract playable stream: {lastError ?? "No progressive formats returned"}");
    }

    private static ResolvedMediaOptions BuildFinalResolvedOptions(
        StudyVideoItem video,
        List<StreamQualityOption> playbackVideoOptions,
        List<StreamQualityOption> downloadVideoOptions,
        List<StreamQualityOption> audioOptions)
    {
        // Strictly target 720p as default playback quality (preferring muxed 720p MP4 first, then 720p adaptive MP4 paired with companion audio).
        var defaultVideo =
            playbackVideoOptions.FirstOrDefault(v => !v.IsUpscaled && v.MaxHeight == 720 && v.HasAudio && v.ContainerName.Equals("mp4", StringComparison.OrdinalIgnoreCase))
            ?? playbackVideoOptions.FirstOrDefault(v => !v.IsUpscaled && v.MaxHeight == 720 && v.HasAudio)
            ?? playbackVideoOptions.FirstOrDefault(v => !v.IsUpscaled && v.MaxHeight == 720 && v.ContainerName.Equals("mp4", StringComparison.OrdinalIgnoreCase))
            ?? playbackVideoOptions.FirstOrDefault(v => !v.IsUpscaled && v.MaxHeight == 720)
            ?? playbackVideoOptions
                .Where(v => !v.IsUpscaled)
                .OrderBy(v => Math.Abs(v.MaxHeight - 720))
                .ThenByDescending(v => v.HasAudio)
                .ThenByDescending(v => v.ContainerName.Equals("mp4", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault()
            ?? audioOptions.LastOrDefault();

        var defaultAudio = audioOptions
            .OrderByDescending(a => a.ContainerName.Equals("m4a", StringComparison.OrdinalIgnoreCase) || a.ContainerName.Equals("mp4", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(a => Math.Abs(a.BitrateKbps - 128) <= 40)
            .ThenByDescending(a => a.BitrateKbps)
            .FirstOrDefault();

        return new ResolvedMediaOptions(
            Success: true,
            Video: video,
            VideoQualities: playbackVideoOptions,
            AudioQualities: audioOptions,
            DefaultVideoQuality: defaultVideo,
            DefaultAudioQuality: defaultAudio,
            ErrorMessage: null,
            DownloadVideoQualities: downloadVideoOptions.Count > 0 ? downloadVideoOptions : playbackVideoOptions);
    }

    private sealed record InnerTubeClientSpec(
        string ClientName,
        string ClientVersion,
        string HeaderClientId,
        string UserAgent,
        int? AndroidSdkVersion = null,
        string? DeviceMake = null,
        string? DeviceModel = null,
        string? OsName = null,
        string? OsVersion = null,
        string? EmbedUrl = null);

    private static readonly InnerTubeClientSpec[] InnerTubeFallbackClients =
    [
        new(
            ClientName: "IOS",
            ClientVersion: "19.29.1",
            HeaderClientId: "5",
            UserAgent: "com.google.ios.youtube/19.29.1 (iPhone16,2; U; CPU iOS 17_5_1 like Mac OS X)",
            DeviceMake: "Apple",
            DeviceModel: "iPhone16,2",
            OsName: "iPhone",
            OsVersion: "17.5.1.21F90"),
        new(
            ClientName: "ANDROID_VR",
            ClientVersion: "1.56.21",
            HeaderClientId: "28",
            UserAgent: "com.google.android.apps.youtube.vr.oculus/1.56.21 (Linux; U; Android 12L; eureka-user Build/SQ3A.220605.009.A1) gzip",
            AndroidSdkVersion: 32),
        new(
            ClientName: "ANDROID_TESTSUITE",
            ClientVersion: "1.9",
            HeaderClientId: "30",
            UserAgent: "com.google.android.youtube/1.9 (Linux; U; Android 11; US) gzip",
            AndroidSdkVersion: 30),
        new(
            ClientName: "TVHTML5_SIMPLY_EMBEDDED_PLAYER",
            ClientVersion: "2.0",
            HeaderClientId: "85",
            UserAgent: "Mozilla/5.0 (SMART-TV; LINUX; Tizen 6.5) AppleWebKit/537.36 (KHTML, like Gecko) 85.0.4183.93/6.5 TV Safari/537.36",
            EmbedUrl: "https://www.youtube.com/")
    ];

    private async Task<ResolvedMediaOptions?> ResolveViaInnerTubePlayersAsync(
        StudyVideoItem video,
        CancellationToken cancellationToken)
    {
        if (VideoId.TryParse(video.VideoId) is not { } parsedId)
        {
            return null;
        }

        string vid = parsedId.Value;

        foreach (var client in InnerTubeFallbackClients)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var clientObj = new Dictionary<string, object>
                {
                    ["clientName"] = client.ClientName,
                    ["clientVersion"] = client.ClientVersion,
                    ["hl"] = "en",
                    ["gl"] = "US"
                };

                if (client.AndroidSdkVersion.HasValue)
                {
                    clientObj["androidSdkVersion"] = client.AndroidSdkVersion.Value;
                }
                if (client.DeviceMake is not null)
                {
                    clientObj["deviceMake"] = client.DeviceMake;
                    clientObj["deviceModel"] = client.DeviceModel!;
                    clientObj["osName"] = client.OsName!;
                    clientObj["osVersion"] = client.OsVersion!;
                }

                var contextObj = new Dictionary<string, object>
                {
                    ["client"] = clientObj
                };

                if (client.EmbedUrl is not null)
                {
                    contextObj["thirdParty"] = new Dictionary<string, object>
                    {
                        ["embedUrl"] = client.EmbedUrl
                    };
                }

                var payload = new Dictionary<string, object>
                {
                    ["videoId"] = vid,
                    ["context"] = contextObj,
                    ["contentCheckOk"] = true,
                    ["racyCheckOk"] = true
                };

                using var req = new HttpRequestMessage(
                    HttpMethod.Post,
                    "https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                req.Headers.TryAddWithoutValidation("User-Agent", client.UserAgent);
                req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", client.HeaderClientId);
                req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", client.ClientVersion);
                req.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");

                using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);

                if (!doc.RootElement.TryGetProperty("streamingData", out var streamingData))
                {
                    continue;
                }

                var videoByHeight = new Dictionary<int, (StreamQualityOption Option, int CodecScore)>();
                var audioList = new List<(StreamQualityOption Option, int CodecScore)>();
                var seenAudioKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // 1. Parse muxed progressive formats (have BOTH audio and video directly)
                if (streamingData.TryGetProperty("formats", out var formats) &&
                    formats.ValueKind == JsonValueKind.Array)
                {
                    foreach (var fmt in formats.EnumerateArray())
                    {
                        if (!TryParseInnerTubeFormat(fmt, isMuxed: true, client.UserAgent, out var option, out int codecScore))
                        {
                            continue;
                        }

                        if (option.Category == StreamQualityCategory.Video)
                        {
                            int totalScore = 100 + codecScore;
                            if (!videoByHeight.TryGetValue(option.MaxHeight, out var existing) || totalScore > existing.CodecScore)
                            {
                                videoByHeight[option.MaxHeight] = (option, totalScore);
                            }
                        }
                    }
                }

                // 2. Parse adaptiveFormats (strictly prefer H.264 avc1 MP4 video & mp4a AAC audio for Windows MediaFoundation)
                if (streamingData.TryGetProperty("adaptiveFormats", out var adaptiveFormats) &&
                    adaptiveFormats.ValueKind == JsonValueKind.Array)
                {
                    foreach (var fmt in adaptiveFormats.EnumerateArray())
                    {
                        if (!TryParseInnerTubeFormat(fmt, isMuxed: false, client.UserAgent, out var option, out int codecScore))
                        {
                            continue;
                        }

                        if (option.Category == StreamQualityCategory.Video)
                        {
                            if (option.ContainerName.Equals("mp4", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!videoByHeight.TryGetValue(option.MaxHeight, out var existing) || codecScore > existing.CodecScore)
                                {
                                    videoByHeight[option.MaxHeight] = (option, codecScore);
                                }
                            }
                        }
                        else if (seenAudioKeys.Add($"{option.ContainerName}-{option.BitrateKbps}"))
                        {
                            audioList.Add((option, codecScore));
                        }
                    }
                }

                var orderedVideos = videoByHeight.Values
                    .OrderByDescending(v => v.Option.MaxHeight)
                    .ThenByDescending(v => v.Option.HasAudio)
                    .ThenByDescending(v => v.CodecScore)
                    .ThenByDescending(v => v.Option.BitrateKbps)
                    .Select(v => v.Option)
                    .ToList();

                var orderedAudios = audioList
                    .OrderByDescending(a => a.CodecScore)
                    .ThenBy(a => a.Option.BitrateKbps)
                    .Select(a => a.Option)
                    .ToList();

                if (orderedVideos.Count > 0 || orderedAudios.Count > 0)
                {
                    return BuildFinalResolvedOptions(video, orderedVideos, orderedVideos, orderedAudios);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "InnerTube client {Client} failed for {VideoId}", client.ClientName, vid);
            }
        }

        return null;
    }

    private static bool TryParseInnerTubeFormat(
        JsonElement fmt,
        bool isMuxed,
        string clientUserAgent,
        out StreamQualityOption option,
        out int codecScore)
    {
        option = null!;
        codecScore = 0;

        if (!fmt.TryGetProperty("url", out var urlEl))
        {
            return false; // Skip encrypted signatureCipher entries safely
        }

        string? url = urlEl.GetString();
        if (string.IsNullOrWhiteSpace(url) ||
            url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string mimeType = fmt.TryGetProperty("mimeType", out var mimeEl) ? mimeEl.GetString() ?? string.Empty : string.Empty;
        bool isAudio = mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

        if (isAudio)
        {
            codecScore = mimeType.Contains("mp4a", StringComparison.OrdinalIgnoreCase) ? 30
                : mimeType.Contains("opus", StringComparison.OrdinalIgnoreCase) ? 10 : 5;
        }
        else
        {
            // Strictly prioritize H.264 (avc1) over HEVC / VP9 / AV1 (av01 often stalls video frames on Windows MediaFoundation).
            codecScore = mimeType.Contains("avc1", StringComparison.OrdinalIgnoreCase) ? 40
                : mimeType.Contains("vp9", StringComparison.OrdinalIgnoreCase) || mimeType.Contains("vp09", StringComparison.OrdinalIgnoreCase) ? 15
                : mimeType.Contains("av01", StringComparison.OrdinalIgnoreCase) ? 1
                : 20;
        }

        string container = mimeType.Contains("mp4", StringComparison.OrdinalIgnoreCase) ? "mp4"
            : mimeType.Contains("webm", StringComparison.OrdinalIgnoreCase) ? "webm"
            : (isAudio ? "m4a" : "mp4");

        int bitrateBps = fmt.TryGetProperty("bitrate", out var brEl) && brEl.TryGetInt32(out int br) ? br : 0;
        int kbps = Math.Max(48, bitrateBps / 1000);

        long contentLength = 0;
        if (fmt.TryGetProperty("contentLength", out var lenEl))
        {
            if (lenEl.ValueKind == JsonValueKind.String && long.TryParse(lenEl.GetString(), out long parsedLen))
            {
                contentLength = parsedLen;
            }
            else if (lenEl.ValueKind == JsonValueKind.Number)
            {
                lenEl.TryGetInt64(out contentLength);
            }
        }

        if (isAudio)
        {
            option = new StreamQualityOption(
                Id: $"it-audio-{kbps}",
                Label: $"{kbps}kbps ({container.ToUpperInvariant()})",
                Category: StreamQualityCategory.AudioOnly,
                MaxHeight: 0,
                BitrateKbps: kbps,
                StreamUrl: url,
                ContainerName: container,
                HasAudio: true,
                SizeBytes: contentLength,
                StreamInfo: null,
                IsUpscaled: false,
                RequiredUserAgent: clientUserAgent);
            return true;
        }

        int height = fmt.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out int h) ? h : 360;
        string? rawQualityLabel = fmt.TryGetProperty("qualityLabel", out var qlEl) ? qlEl.GetString() : null;
        string cleanHeightLabel = !string.IsNullOrWhiteSpace(rawQualityLabel)
            ? rawQualityLabel
            : (height >= 2160 ? "4K" : $"{height}p");

        string label = isMuxed
            ? $"{cleanHeightLabel} ({container.ToUpperInvariant()})"
            : $"{cleanHeightLabel} (Adaptive {container.ToUpperInvariant()})";

        option = new StreamQualityOption(
            Id: $"it-{(isMuxed ? "mux" : "adp")}-{height}-{container}",
            Label: label,
            Category: StreamQualityCategory.Video,
            MaxHeight: height,
            BitrateKbps: kbps,
            StreamUrl: url,
            ContainerName: container,
            HasAudio: isMuxed,
            SizeBytes: contentLength,
            StreamInfo: null,
            IsUpscaled: false,
            RequiredUserAgent: clientUserAgent);
        return true;
    }

    private static List<StreamQualityOption> BuildMuxedPlaybackOptions(
        List<MuxedStreamInfo> muxedStreams,
        List<VideoOnlyStreamInfo> videoOnlyStreams)
    {
        var options = new List<StreamQualityOption>();
        var byTier = new HashSet<int>();

        // Strictly prioritize progressive HTTP MP4 streams first (no .m3u8)
        var progressiveMuxed = muxedStreams
            .Where(s => s.Container == Container.Mp4 && !s.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.VideoQuality.MaxHeight)
            .ThenByDescending(s => s.Bitrate)
            .ToList();

        var orderedMuxed = progressiveMuxed.Count > 0
            ? progressiveMuxed
            : muxedStreams
                .Where(s => !s.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.VideoQuality.MaxHeight)
                .ThenByDescending(s => s.Bitrate)
                .ToList();

        foreach (var stream in orderedMuxed.OrderBy(s => s.VideoQuality.MaxHeight))
        {
            int height = stream.VideoQuality.MaxHeight;
            if (!byTier.Add(height))
            {
                continue;
            }

            string extTag = stream.Container.Name.ToUpperInvariant();
            string label = height >= 2160 ? $"4K ({extTag})" : $"{height}p ({extTag})";
            options.Add(new StreamQualityOption(
                Id: $"muxed-{height}",
                Label: label,
                Category: StreamQualityCategory.Video,
                MaxHeight: height,
                BitrateKbps: (int)Math.Round(stream.Bitrate.KiloBitsPerSecond),
                StreamUrl: stream.Url,
                ContainerName: stream.Container.Name,
                HasAudio: true,
                SizeBytes: stream.Size.Bytes,
                StreamInfo: stream,
                IsUpscaled: false));
        }

        // Strictly prioritize H.264 (avc1) progressive MP4 video streams first so WinUI MediaPlayerElement decodes every frame reliably.
        var mp4Adaptive = videoOnlyStreams
            .Where(s => s.Container == Container.Mp4 && !s.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.VideoQuality.MaxHeight)
            .ThenByDescending(s => s.VideoCodec.Contains("avc", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => !s.VideoCodec.Contains("av01", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => s.Bitrate)
            .ToList();

        var orderedAdaptive = mp4Adaptive.Count > 0
            ? mp4Adaptive
            : videoOnlyStreams
                .Where(s => !s.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.VideoQuality.MaxHeight)
                .ThenByDescending(s => s.VideoCodec.Contains("avc", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(s => s.Bitrate)
                .ToList();

        foreach (var stream in orderedAdaptive)
        {
            int height = stream.VideoQuality.MaxHeight;
            if (!byTier.Add(height))
            {
                continue;
            }

            string extTag = stream.Container.Name.ToUpperInvariant();
            string label = height >= 2160 ? $"4K ({extTag})" : $"{height}p ({extTag})";
            options.Add(new StreamQualityOption(
                Id: $"adaptive-{height}",
                Label: label,
                Category: StreamQualityCategory.Video,
                MaxHeight: height,
                BitrateKbps: (int)Math.Round(stream.Bitrate.KiloBitsPerSecond),
                StreamUrl: stream.Url,
                ContainerName: stream.Container.Name,
                HasAudio: false,
                SizeBytes: stream.Size.Bytes,
                StreamInfo: stream,
                IsUpscaled: false));
        }

        return options.OrderByDescending(o => o.MaxHeight).ThenByDescending(o => o.HasAudio).ToList();
    }

    public async Task<StudyVideoItem?> GetLatestChannelUploadAsync(
        SubscribedChannel channel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var items = await FetchChannelUploadsSafeAsync(channel, 1, cancellationToken).ConfigureAwait(false);
        return items.Count > 0 ? items[0] : null;
    }

    public async Task<StudyVideoItem?> GetVideoDetailsAsync(
        string videoId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return null;
        }

        try
        {
            var parsed = VideoId.Parse(videoId.Trim());
            var video = await _youtube.Videos.GetAsync(parsed, cancellationToken).ConfigureAwait(false);
            return MapToStudyVideo(video) with { UploadedAt = video.UploadDate };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not fetch video metadata for {VideoId}", videoId);
            return null;
        }
    }

    private static List<StreamQualityOption> BuildVideoQualityOptions(
        List<MuxedStreamInfo> muxedStreams,
        List<VideoOnlyStreamInfo> videoOnlyStreams)
    {
        var options = new List<StreamQualityOption>();

        foreach (var (targetHeight, label) in VideoResolutionTiers)
        {
            int minHeight = targetHeight switch
            {
                144 => 100,
                360 => 300,
                480 => 420,
                720 => 650,
                1080 => 950,
                1440 => 1300,
                _ => 1900
            };
            int maxHeight = targetHeight + 120;

            var muxedMatch = muxedStreams
                .Where(s => s.VideoQuality.MaxHeight >= minHeight && s.VideoQuality.MaxHeight <= maxHeight)
                .OrderByDescending(s => s.Container == Container.Mp4)
                .ThenByDescending(s => s.Bitrate)
                .FirstOrDefault();

            if (muxedMatch is not null)
            {
                options.Add(new StreamQualityOption(
                    Id: $"vid-{targetHeight}",
                    Label: label,
                    Category: StreamQualityCategory.Video,
                    MaxHeight: muxedMatch.VideoQuality.MaxHeight,
                    BitrateKbps: (int)Math.Round(muxedMatch.Bitrate.KiloBitsPerSecond),
                    StreamUrl: muxedMatch.Url,
                    ContainerName: muxedMatch.Container.Name,
                    HasAudio: true,
                    SizeBytes: muxedMatch.Size.Bytes,
                    StreamInfo: muxedMatch));
                continue;
            }

            var videoOnlyMatch = videoOnlyStreams
                .Where(s => s.VideoQuality.MaxHeight >= minHeight && s.VideoQuality.MaxHeight <= maxHeight)
                .OrderByDescending(s => s.Container == Container.Mp4)
                .ThenByDescending(s => s.Bitrate)
                .FirstOrDefault();

            if (videoOnlyMatch is not null)
            {
                options.Add(new StreamQualityOption(
                    Id: $"vid-{targetHeight}",
                    Label: $"{label} (Video)",
                    Category: StreamQualityCategory.Video,
                    MaxHeight: videoOnlyMatch.VideoQuality.MaxHeight,
                    BitrateKbps: (int)Math.Round(videoOnlyMatch.Bitrate.KiloBitsPerSecond),
                    StreamUrl: videoOnlyMatch.Url,
                    ContainerName: videoOnlyMatch.Container.Name,
                    HasAudio: false,
                    SizeBytes: videoOnlyMatch.Size.Bytes,
                    StreamInfo: videoOnlyMatch));
            }
        }

        // Ensure at least one muxed stream appears if resolutions didn't align with standard tiers.
        if (options.Count == 0 && muxedStreams.Count > 0)
        {
            var fallback = muxedStreams.OrderByDescending(s => s.VideoQuality.MaxHeight).First();
            options.Add(new StreamQualityOption(
                Id: $"vid-{fallback.VideoQuality.MaxHeight}",
                Label: fallback.VideoQuality.Label,
                Category: StreamQualityCategory.Video,
                MaxHeight: fallback.VideoQuality.MaxHeight,
                BitrateKbps: (int)Math.Round(fallback.Bitrate.KiloBitsPerSecond),
                StreamUrl: fallback.Url,
                ContainerName: fallback.Container.Name,
                HasAudio: true,
                SizeBytes: fallback.Size.Bytes,
                StreamInfo: fallback));
        }

        return options;
    }

    private static List<StreamQualityOption> BuildAudioQualityOptions(List<AudioOnlyStreamInfo> audioStreams)
    {
        var results = new List<StreamQualityOption>();
        if (audioStreams.Count == 0)
        {
            return results;
        }

        var ordered = audioStreams
            .OrderBy(s => s.Bitrate.KiloBitsPerSecond)
            .ThenByDescending(s => s.Container == Container.Mp4)
            .ToList();

        var low = ordered
            .Where(s => s.Bitrate.KiloBitsPerSecond <= 72)
            .OrderByDescending(s => s.Container == Container.Mp4)
            .ThenBy(s => Math.Abs(s.Bitrate.KiloBitsPerSecond - 48))
            .FirstOrDefault() ?? ordered.First();

        var medium = ordered
            .Where(s => s.Bitrate.KiloBitsPerSecond is > 72 and <= 145)
            .OrderByDescending(s => s.Container == Container.Mp4)
            .ThenBy(s => Math.Abs(s.Bitrate.KiloBitsPerSecond - 128))
            .FirstOrDefault() ?? ordered[ordered.Count / 2];

        var high = ordered
            .Where(s => s.Bitrate.KiloBitsPerSecond > 145)
            .OrderByDescending(s => s.Container == Container.Mp4)
            .ThenByDescending(s => s.Bitrate)
            .FirstOrDefault() ?? ordered.Last();

        results.Add(new StreamQualityOption(
            Id: "audio-low",
            Label: $"Low (~{(int)Math.Round(low.Bitrate.KiloBitsPerSecond)}kbps - Data Saver)",
            Category: StreamQualityCategory.AudioOnly,
            MaxHeight: 0,
            BitrateKbps: (int)Math.Round(low.Bitrate.KiloBitsPerSecond),
            StreamUrl: low.Url,
            ContainerName: low.Container.Name,
            HasAudio: true,
            SizeBytes: low.Size.Bytes,
            StreamInfo: low));

        if (medium.Url != low.Url)
        {
            results.Add(new StreamQualityOption(
                Id: "audio-med",
                Label: $"Medium (~{(int)Math.Round(medium.Bitrate.KiloBitsPerSecond)}kbps)",
                Category: StreamQualityCategory.AudioOnly,
                MaxHeight: 0,
                BitrateKbps: (int)Math.Round(medium.Bitrate.KiloBitsPerSecond),
                StreamUrl: medium.Url,
                ContainerName: medium.Container.Name,
                HasAudio: true,
                SizeBytes: medium.Size.Bytes,
                StreamInfo: medium));
        }

        if (high.Url != medium.Url && high.Url != low.Url)
        {
            results.Add(new StreamQualityOption(
                Id: "audio-high",
                Label: $"High (~{(int)Math.Round(high.Bitrate.KiloBitsPerSecond)}kbps+)",
                Category: StreamQualityCategory.AudioOnly,
                MaxHeight: 0,
                BitrateKbps: (int)Math.Round(high.Bitrate.KiloBitsPerSecond),
                StreamUrl: high.Url,
                ContainerName: high.Container.Name,
                HasAudio: true,
                SizeBytes: high.Size.Bytes,
                StreamInfo: high));
        }

        // Append 320kbps Studio enhanced tier backed by the highest-bitrate native audio stream.
        results.Add(new StreamQualityOption(
            Id: "audio-studio-320",
            Label: "320kbps Studio",
            Category: StreamQualityCategory.AudioOnly,
            MaxHeight: 0,
            BitrateKbps: 320,
            StreamUrl: high.Url,
            ContainerName: high.Container.Name,
            HasAudio: true,
            SizeBytes: high.Size.Bytes,
            StreamInfo: high,
            IsUpscaled: true));

        return results;
    }

    private async Task<IReadOnlyList<StudyVideoItem>> FetchChannelUploadsSafeAsync(
        SubscribedChannel channel,
        int limit,
        CancellationToken cancellationToken)
    {
        ChannelId channelId;

        if (!string.IsNullOrWhiteSpace(channel.ResolvedChannelId) &&
            ChannelId.TryParse(channel.ResolvedChannelId) is { } cachedId)
        {
            channelId = cachedId;
        }
        else
        {
            var resolved = await ResolveYoutubeChannelAsync(channel.Identifier, cancellationToken).ConfigureAwait(false);
            channelId = resolved.Id;
            await _channelStore.UpdateResolvedMetadataAsync(
                channel.Id,
                resolved.Id.Value,
                resolved.Title,
                resolved.Thumbnails.TryGetWithHighestResolution()?.Url,
                cancellationToken).ConfigureAwait(false);
        }

        var items = new List<StudyVideoItem>(limit);
        try
        {
            await foreach (var upload in _youtube.Channels.GetUploadsAsync(channelId, cancellationToken).ConfigureAwait(false))
            {
                items.Add(MapToStudyVideo(upload, string.IsNullOrWhiteSpace(channel.DisplayName) ? null : channel.DisplayName));
                if (items.Count >= limit)
                {
                    break;
                }
            }
        }
        catch (PlaylistUnavailableException ex)
        {
            _logger.LogInformation(ex, "Channel uploads playlist unavailable for {ChannelId}; falling back to channel search.", channelId.Value);
            string searchTerm = string.IsNullOrWhiteSpace(channel.DisplayName) ? channel.Identifier : channel.DisplayName;
            int searched = 0;
            await foreach (var video in _youtube.Search.GetVideosAsync(searchTerm, cancellationToken).ConfigureAwait(false))
            {
                searched++;
                if (video.Author.ChannelId == channelId)
                {
                    items.Add(MapToStudyVideo(video, channel.DisplayName));
                    if (items.Count >= limit)
                    {
                        break;
                    }
                }
                if (searched >= 30)
                {
                    break;
                }
            }
        }

        return items;
    }

    private async Task<Channel> ResolveYoutubeChannelAsync(string rawIdentifier, CancellationToken cancellationToken)
    {
        var input = rawIdentifier.Trim();

        if (ChannelId.TryParse(input) is { } channelId)
        {
            return await _youtube.Channels.GetAsync(channelId, cancellationToken).ConfigureAwait(false);
        }

        if (ChannelHandle.TryParse(input) is { } handle)
        {
            return await _youtube.Channels.GetByHandleAsync(handle, cancellationToken).ConfigureAwait(false);
        }

        if (UserName.TryParse(input) is { } userName)
        {
            return await _youtube.Channels.GetByUserAsync(userName, cancellationToken).ConfigureAwait(false);
        }

        if (ChannelSlug.TryParse(input) is { } slug)
        {
            return await _youtube.Channels.GetBySlugAsync(slug, cancellationToken).ConfigureAwait(false);
        }

        if (!input.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !input.StartsWith('@'))
        {
            var prefixedHandle = $"@{input}";
            if (ChannelHandle.TryParse(prefixedHandle) is { } inferredHandle)
            {
                return await _youtube.Channels.GetByHandleAsync(inferredHandle, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new ArgumentException($"Unsupported YouTube channel identifier: '{rawIdentifier}'. Use a UC... ID, @handle, or channel URL.");
    }

    private static StudyVideoItem MapToStudyVideo(IVideo video, string? fallbackChannelName = null)
    {
        var channelName = string.IsNullOrWhiteSpace(video.Author.ChannelTitle)
            ? (fallbackChannelName ?? "Educational Channel")
            : video.Author.ChannelTitle;

        var thumb = video.Thumbnails.TryGetWithHighestResolution()?.Url
            ?? $"https://i.ytimg.com/vi/{video.Id.Value}/hqdefault.jpg";

        return new StudyVideoItem(
            VideoId: video.Id.Value,
            Title: video.Title,
            ChannelName: channelName,
            ChannelId: video.Author.ChannelId.Value,
            ThumbnailUrl: thumb,
            Duration: video.Duration,
            UploadedAt: null,
            VideoUrl: video.Url);
    }

    public async Task<StudyChannelItem?> GetChannelDetailHeaderAsync(
        string channelIdOrIdentifier,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(channelIdOrIdentifier))
        {
            return null;
        }

        try
        {
            var channel = await ResolveYoutubeChannelAsync(channelIdOrIdentifier, cancellationToken).ConfigureAwait(false);
            string channelId = channel.Id.Value;
            string? avatarUrl = channel.Thumbnails.TryGetWithHighestResolution()?.Url;

            var stored = await _channelStore.GetChannelByChannelIdAsync(channelId, cancellationToken).ConfigureAwait(false);
            string handle = stored?.Identifier.StartsWith('@') == true ? stored.Identifier : string.Empty;
            string subscriberDisplay = "Educational Channel";
            string? bannerUrl = null;

            string? html = await TryFetchYoutubeHtmlAsync($"https://www.youtube.com/channel/{channelId}", cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(html))
            {
                var handleMatch = ChannelHandleMetaRegex().Match(html);
                if (handleMatch.Success)
                {
                    handle = WebUtility.HtmlDecode(handleMatch.Groups["h"].Value).Trim();
                }

                var subMatch = SubscriberCountRegex().Match(html);
                if (subMatch.Success)
                {
                    subscriberDisplay = WebUtility.HtmlDecode(subMatch.Groups["s"].Value).Trim();
                }

                var bannerMatch = ChannelBannerRegex().Match(html);
                if (bannerMatch.Success)
                {
                    bannerUrl = WebUtility.HtmlDecode(bannerMatch.Groups["b"].Value)
                        .Replace("\\/", "/", StringComparison.Ordinal);
                }
            }

            if (string.IsNullOrWhiteSpace(handle))
            {
                handle = $"@{channel.Title.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant()}";
            }

            return new StudyChannelItem(
                ChannelId: channelId,
                Title: channel.Title,
                Handle: handle,
                SubscriberCountDisplay: subscriberDisplay,
                AvatarUrl: avatarUrl,
                BannerUrl: bannerUrl);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve channel header for {Channel}", channelIdOrIdentifier);
            return null;
        }
    }

    public async Task<IReadOnlyList<StudyVideoItem>> GetChannelUploadsPageAsync(
        string channelIdOrIdentifier,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(channelIdOrIdentifier) || take <= 0)
        {
            return [];
        }

        skip = Math.Max(0, skip);
        take = Math.Clamp(take, 1, 40);

        try
        {
            ChannelId resolvedId;
            string channelTitle = string.Empty;
            if (ChannelId.TryParse(channelIdOrIdentifier.Trim()) is { } directId)
            {
                resolvedId = directId;
            }
            else
            {
                var channel = await ResolveYoutubeChannelAsync(channelIdOrIdentifier, cancellationToken).ConfigureAwait(false);
                resolvedId = channel.Id;
                channelTitle = channel.Title;
            }

            var cursor = _channelUploadCursors.GetOrAdd(
                resolvedId.Value,
                id => new ChannelUploadCursor(
                    channelTitle,
                    _youtube.Channels.GetUploadsAsync(ChannelId.Parse(id), CancellationToken.None).GetAsyncEnumerator()));

            await cursor.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                int targetCount = skip + take;
                while (cursor.CachedItems.Count < targetCount && !cursor.IsExhausted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool moved;
                    try
                    {
                        moved = await cursor.Enumerator.MoveNextAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (PlaylistUnavailableException ex)
                    {
                        _logger.LogInformation(ex, "Uploads playlist unavailable for {ChannelId}; falling back to search.", resolvedId.Value);
                        string query = string.IsNullOrWhiteSpace(cursor.ChannelTitle) ? resolvedId.Value : cursor.ChannelTitle;
                        int scanned = 0;
                        try
                        {
                            await foreach (var sv in _youtube.Search.GetVideosAsync(query, cancellationToken).ConfigureAwait(false))
                            {
                                scanned++;
                                if (sv.Author.ChannelId == resolvedId)
                                {
                                    var mapped = MapToStudyVideo(sv, string.IsNullOrWhiteSpace(cursor.ChannelTitle) ? null : cursor.ChannelTitle);
                                    if (cursor.SeenIds.Add(mapped.VideoId))
                                    {
                                        cursor.CachedItems.Add(mapped);
                                    }
                                }
                                if (cursor.CachedItems.Count >= targetCount || scanned >= 35)
                                {
                                    break;
                                }
                            }
                        }
                        catch
                        {
                            // Return cached items safely on fallback failure
                        }

                        cursor.IsExhausted = true;
                        break;
                    }
                    catch (YoutubeExplodeException ex)
                    {
                        _logger.LogDebug(ex, "Channel uploads enumeration ended early for {ChannelId}.", resolvedId.Value);
                        cursor.IsExhausted = true;
                        break;
                    }

                    if (!moved)
                    {
                        cursor.IsExhausted = true;
                        break;
                    }

                    var item = MapToStudyVideo(cursor.Enumerator.Current, string.IsNullOrWhiteSpace(cursor.ChannelTitle) ? null : cursor.ChannelTitle);
                    if (cursor.SeenIds.Add(item.VideoId))
                    {
                        cursor.CachedItems.Add(item);
                    }
                }

                if (skip >= cursor.CachedItems.Count)
                {
                    return [];
                }

                int actualTake = Math.Min(take, cursor.CachedItems.Count - skip);
                return cursor.CachedItems.Skip(skip).Take(actualTake).ToList();
            }
            finally
            {
                cursor.Gate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load uploads page for {Channel}", channelIdOrIdentifier);
            return [];
        }
    }

    public async Task<IReadOnlyList<StudyPlaylistItem>> GetChannelPlaylistsAsync(
        string channelIdOrIdentifier,
        string? channelTitle = null,
        int maxPlaylists = 15,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(channelIdOrIdentifier))
        {
            return [];
        }

        try
        {
            var channel = await ResolveYoutubeChannelAsync(channelIdOrIdentifier, cancellationToken).ConfigureAwait(false);
            string channelId = channel.Id.Value;
            string resolvedTitle = string.IsNullOrWhiteSpace(channelTitle) ? channel.Title : channelTitle;
            maxPlaylists = Math.Clamp(maxPlaylists, 1, 25);

            var playlistIds = new HashSet<string>(StringComparer.Ordinal);

            // 1. Parse playlists directly from channel /playlists HTML tab
            string? html = await TryFetchYoutubeHtmlAsync($"https://www.youtube.com/channel/{channelId}/playlists", cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(html))
            {
                foreach (Match match in ChannelPlaylistIdRegex().Matches(html))
                {
                    playlistIds.Add(match.Groups["pid"].Value);
                    if (playlistIds.Count >= maxPlaylists)
                    {
                        break;
                    }
                }
            }

            // 2. Supplement via YoutubeExplode playlist search filtered strictly by ChannelId
            if (playlistIds.Count < maxPlaylists)
            {
                int searchChecked = 0;
                await foreach (var searchPl in _youtube.Search.GetPlaylistsAsync(resolvedTitle, cancellationToken).ConfigureAwait(false))
                {
                    searchChecked++;
                    if (searchPl.Author?.ChannelId.Value == channelId)
                    {
                        playlistIds.Add(searchPl.Id.Value);
                    }

                    if (playlistIds.Count >= maxPlaylists || searchChecked >= 25)
                    {
                        break;
                    }
                }
            }

            var results = new ConcurrentBag<StudyPlaylistItem>();
            using var gate = new SemaphoreSlim(4, 4);

            var tasks = playlistIds.Select(async pid =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var pl = await _youtube.Playlists.GetAsync(PlaylistId.Parse(pid), cancellationToken).ConfigureAwait(false);
                    var videos = new List<StudyVideoItem>(30);
                    await foreach (var pv in _youtube.Playlists.GetVideosAsync(pl.Id, cancellationToken).ConfigureAwait(false))
                    {
                        videos.Add(MapToStudyVideo(pv, resolvedTitle));
                        if (videos.Count >= 30)
                        {
                            break;
                        }
                    }

                    if (videos.Count == 0)
                    {
                        return;
                    }

                    string thumb = pl.Thumbnails.TryGetWithHighestResolution()?.Url
                        ?? videos[0].ThumbnailUrl;

                    results.Add(new StudyPlaylistItem(
                        PlaylistId: pl.Id.Value,
                        Title: pl.Title,
                        ChannelId: channelId,
                        ChannelTitle: resolvedTitle,
                        ThumbnailUrl: thumb,
                        VideoCount: videos.Count,
                        Videos: videos));
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Skipped playlist {PlaylistId}", pid);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return results.OrderByDescending(p => p.VideoCount).ThenBy(p => p.Title).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch playlists for channel {Channel}", channelIdOrIdentifier);
            return [];
        }
    }

    public async Task<IReadOnlyList<StudyVideoItem>> GetPlaylistVideosAsync(
        string playlistId,
        int maxVideos = 50,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return [];
        }

        try
        {
            var list = new List<StudyVideoItem>();
            var parsed = PlaylistId.Parse(playlistId.Trim());
            await foreach (var video in _youtube.Playlists.GetVideosAsync(parsed, cancellationToken).ConfigureAwait(false))
            {
                list.Add(MapToStudyVideo(video));
                if (list.Count >= maxVideos)
                {
                    break;
                }
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get videos for playlist {PlaylistId}", playlistId);
            return [];
        }
    }

    public async Task<IReadOnlyList<StudyVideoItem>> GetChannelShortsAsync(
        string channelIdOrIdentifier,
        int maxShorts = 20,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(channelIdOrIdentifier))
        {
            return [];
        }

        try
        {
            var channel = await ResolveYoutubeChannelAsync(channelIdOrIdentifier, cancellationToken).ConfigureAwait(false);
            string channelId = channel.Id.Value;
            var shortIds = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            string? html = await TryFetchYoutubeHtmlAsync($"https://www.youtube.com/channel/{channelId}/shorts", cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(html))
            {
                foreach (Match match in ChannelShortsIdRegex().Matches(html))
                {
                    string vid = match.Groups["vid"].Value;
                    if (seen.Add(vid))
                    {
                        shortIds.Add(vid);
                        if (shortIds.Count >= maxShorts)
                        {
                            break;
                        }
                    }
                }
            }

            var shorts = new List<StudyVideoItem>();
            foreach (string vid in shortIds.Take(12))
            {
                var detail = await GetVideoDetailsAsync(vid, cancellationToken).ConfigureAwait(false);
                if (detail is not null)
                {
                    shorts.Add(detail);
                }
            }

            if (shorts.Count == 0)
            {
                var firstUploads = await GetChannelUploadsPageAsync(channelId, 0, 30, cancellationToken).ConfigureAwait(false);
                shorts.AddRange(firstUploads.Where(u => u.Duration is { TotalSeconds: > 0 and <= 65 }).Take(maxShorts));
            }

            return shorts;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch Shorts for channel {Channel}", channelIdOrIdentifier);
            return [];
        }
    }

    private async Task<string?> TryFetchYoutubeHtmlAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            req.Headers.TryAddWithoutValidation("Cookie", "CONSENT=YES+cb.20210328-17-p0.en+FX+999");

            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    [GeneratedRegex(@"(?:""vanityChannelUrl""\s*:\s*""https?://www\.youtube\.com/(?<h>@[^""]+)""|""canonicalBaseUrl""\s*:\s*""/(?<h>@[^""]+)"")", RegexOptions.IgnoreCase)]
    private static partial Regex ChannelHandleMetaRegex();

    [GeneratedRegex(@"""subscriberCountText""\s*:\s*\{[^{}]*?(?:""simpleText""|""content"")\s*:\s*""(?<s>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex SubscriberCountRegex();

    [GeneratedRegex(@"""(?:banner|tvBanner|mobileBanner)""\s*:\s*\{\s*""thumbnails""\s*:\s*\[\s*\{[^{}]*?""url""\s*:\s*""(?<b>https://yt3\.googleusercontent\.com/[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ChannelBannerRegex();

    [GeneratedRegex(@"""playlistId""\s*:\s*""(?<pid>PL[A-Za-z0-9_-]{10,})""", RegexOptions.IgnoreCase)]
    private static partial Regex ChannelPlaylistIdRegex();

    [GeneratedRegex(@"/shorts/(?<vid>[A-Za-z0-9_-]{11})", RegexOptions.IgnoreCase)]
    private static partial Regex ChannelShortsIdRegex();

    public void Dispose()
    {
        foreach (var cursor in _channelUploadCursors.Values)
        {
            try
            {
                _ = cursor.Enumerator.DisposeAsync();
                cursor.Dispose();
            }
            catch
            {
                // Ignore disposal errors
            }
        }
        _channelUploadCursors.Clear();
        _channelGate.Dispose();
        _httpClient.Dispose();
    }
}
