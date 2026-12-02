using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml.Linq;
using LifeShieldApp.Models;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services;

/// <summary>
/// Google OAuth 2.0 (PKCE) YouTube subscription sync with:
/// - Windows desktop system browser launch + local HttpListener loopback callback
/// - Mobile WebAuthenticator flow with graceful fallback
/// - Clear UI alert feedback when credentials are missing or auth fails
/// - Zero-credential OPML/XML subscription import fallback
/// </summary>
public sealed class GoogleAuthService : IGoogleAuthService, IDisposable
{
    public const string CallbackScheme = "com.companyname.lifeshieldapp";
    private const string MobileRedirectUri = $"{CallbackScheme}:/oauth2redirect";
    private const int PreferredLoopbackPort = 5000;
    private const string YoutubeReadOnlyScope = "https://www.googleapis.com/auth/youtube.readonly";
    private const string ClientIdPrefKey = "lifeshield_google_oauth_client_id";
    private const string AccessTokenKey = "lifeshield_google_access_token";
    private const string WebSessionCookieKey = "lifeshield_google_webview_cookie";

    private const string YoutubeBrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly HashSet<string> DefaultSeedIdentifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "@khanacademy",
        "@3blue1brown",
        "@mitocw",
        "@crashcourse",
        "@freecodecamp"
    };

    private readonly IStudyChannelStore _channelStore;
    private readonly IVaultEncryptionService _vaultEncryption;
    private readonly ILogger<GoogleAuthService> _logger;
    private readonly HttpClient _httpClient;
    private volatile bool _hasActiveToken;

    public event EventHandler? SessionChanged;

    public GoogleAuthService(
        IStudyChannelStore channelStore,
        IVaultEncryptionService vaultEncryption,
        ILogger<GoogleAuthService> logger)
    {
        _channelStore = channelStore;
        _vaultEncryption = vaultEncryption;
        _logger = logger;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public bool IsSignedIn =>
        _hasActiveToken ||
        !string.IsNullOrWhiteSpace(Preferences.Default.Get<string?>($"lifeshield_sec_v1_{AccessTokenKey}", null)) ||
        !string.IsNullOrWhiteSpace(Preferences.Default.Get<string?>($"lifeshield_sec_v1_{WebSessionCookieKey}", null)) ||
        !string.IsNullOrWhiteSpace(Preferences.Default.Get<string?>(AccessTokenKey, null)) ||
        !string.IsNullOrWhiteSpace(Preferences.Default.Get<string?>(WebSessionCookieKey, null));

    public string ConfiguredClientId
    {
        get => Preferences.Default.Get(ClientIdPrefKey, string.Empty);
        set => Preferences.Default.Set(ClientIdPrefKey, value?.Trim() ?? string.Empty);
    }

    public async Task<GoogleSyncResult> SignInAndSyncSubscriptionsAsync(CancellationToken cancellationToken = default)
    {
        string clientId = ConfiguredClientId;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            const string missingIdMsg =
                "No Google OAuth Client ID is configured yet.\n\n" +
                "To sign in with Google, open Channels and paste your Google Cloud OAuth Client ID (Desktop/Mobile), " +
                "or tap 'Import Subscriptions' to import your YouTube subscriptions via an OPML/XML file immediately without any cloud credentials.";

            Debug.WriteLine("[GoogleAuthService] Missing Google OAuth Client ID.");
            await ShowAlertAsync("Google Sign-In Setup", missingIdMsg).ConfigureAwait(false);
            return new GoogleSyncResult(false, 0, "Missing Google OAuth Client ID. Use Channels -> Client ID or Import OPML/XML.");
        }

        try
        {
            string? accessToken = await TryGetSavedTokenAsync().ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                accessToken = await AuthenticateWithPkceAsync(clientId, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(accessToken))
                {
                    const string noTokenMsg = "Google sign-in completed without an access token.";
                    await ShowAlertAsync("Google Sign-In", noTokenMsg).ConfigureAwait(false);
                    return new GoogleSyncResult(false, 0, noTokenMsg);
                }

                await SaveTokenAsync(accessToken).ConfigureAwait(false);
            }

            int count = await PullYoutubeSubscriptionsAsync(accessToken, cancellationToken).ConfigureAwait(false);
            SessionChanged?.Invoke(this, EventArgs.Empty);
            return new GoogleSyncResult(
                Success: true,
                ImportedChannels: count,
                Message: $"Synced {count} YouTube subscriptions from your Google account.");
        }
        catch (OperationCanceledException)
        {
            const string cancelMsg = "Google sign-in timed out or was cancelled.";
            Debug.WriteLine($"[GoogleAuthService] {cancelMsg}");
            await ShowAlertAsync("Google Sign-In", cancelMsg).ConfigureAwait(false);
            return new GoogleSyncResult(false, 0, cancelMsg);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GoogleAuthService] Sign-in error: {ex}");
            _logger.LogWarning(ex, "Google sign-in / subscription sync failed.");
            await ShowAlertAsync("Google Sign-In Error", $"{ex.Message}\n\nTip: You can also use 'Import Subscriptions' with an OPML/XML file without cloud credentials.").ConfigureAwait(false);
            return new GoogleSyncResult(false, 0, $"Google sync failed: {ex.Message}");
        }
    }

    public Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        _hasActiveToken = false;
        _vaultEncryption.RemoveProtectedSecret(AccessTokenKey);
        _vaultEncryption.RemoveProtectedSecret(WebSessionCookieKey);
        Preferences.Default.Remove(AccessTokenKey);
        Preferences.Default.Remove(WebSessionCookieKey);
        SessionChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public async Task<GoogleSyncResult> SaveWebViewSessionAsync(
        string sessionCookies,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionCookies))
        {
            return new GoogleSyncResult(false, 0, "No browser session cookies captured yet.");
        }

        await _vaultEncryption.SetProtectedSecretAsync(WebSessionCookieKey, sessionCookies, cancellationToken).ConfigureAwait(false);
        Preferences.Default.Remove(WebSessionCookieKey);
        _hasActiveToken = true;

        int imported = await SyncWebSessionChannelsAsync(sessionCookies, cancellationToken).ConfigureAwait(false);
        SessionChanged?.Invoke(this, EventArgs.Empty);

        string msg = imported > 0
            ? $"Web session signed in and synced {imported} YouTube subscriptions."
            : "YouTube WebView session saved. Refreshing your authenticated feed.";
        return new GoogleSyncResult(true, imported, msg);
    }

    public async Task<IReadOnlyList<StudyVideoItem>> FetchAuthenticatedHomeAndSubscriptionsFeedAsync(
        int maxVideos = 48,
        CancellationToken cancellationToken = default)
    {
        var results = new List<StudyVideoItem>();
        var seenVideoIds = new HashSet<string>(StringComparer.Ordinal);
        int limit = Math.Clamp(maxVideos, 8, 80);

        string? cookies = await TryGetSavedWebSessionCookiesAsync().ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(cookies))
        {
            // Keep subscribed channels updated in the background store on feed refresh.
            _ = SyncWebSessionChannelsAsync(cookies, cancellationToken);

            // Fetch real authenticated Subscriptions Feed first, then Home Recommended Feed.
            string[] feedEndpoints =
            [
                "https://www.youtube.com/feed/subscriptions",
                "https://www.youtube.com/"
            ];

            foreach (string endpoint in feedEndpoints)
            {
                if (results.Count >= limit)
                {
                    break;
                }

                try
                {
                    string? html = await FetchAuthenticatedYouTubeHtmlAsync(endpoint, cookies, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(html) || !TryExtractYtInitialData(html, out var initialData))
                    {
                        continue;
                    }

                    using (initialData)
                    {
                        ExtractVideosFromInitialData(initialData.RootElement, results, seenVideoIds, limit);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Authenticated YouTube page parse skipped for {Endpoint}.", endpoint);
                }
            }
        }
        else
        {
            string? accessToken = await TryGetSavedTokenAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(accessToken))
            {
                try
                {
                    await PullYoutubeSubscriptionsAsync(accessToken, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Background OAuth subscription refresh failed.");
                }
            }
        }

        return results;
    }

    public async Task<GoogleSyncResult> ImportSubscriptionsFromOpmlAsync(
        Stream opmlStream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opmlStream);

        try
        {
            var doc = await XDocument.LoadAsync(opmlStream, LoadOptions.None, cancellationToken).ConfigureAwait(false);
            var outlines = doc.Descendants("outline");
            int imported = 0;

            foreach (var outline in outlines)
            {
                string? xmlUrl = outline.Attribute("xmlUrl")?.Value;
                string? htmlUrl = outline.Attribute("htmlUrl")?.Value;
                string title = outline.Attribute("title")?.Value
                    ?? outline.Attribute("text")?.Value
                    ?? string.Empty;

                string? channelId = ExtractChannelIdFromUrl(xmlUrl) ?? ExtractChannelIdFromUrl(htmlUrl);
                string? identifier = !string.IsNullOrWhiteSpace(channelId)
                    ? channelId
                    : (!string.IsNullOrWhiteSpace(htmlUrl) ? htmlUrl : null);

                if (string.IsNullOrWhiteSpace(identifier))
                {
                    continue;
                }

                await _channelStore.UpsertChannelAsync(new SubscribedChannel
                {
                    Identifier = identifier,
                    ResolvedChannelId = channelId,
                    DisplayName = string.IsNullOrWhiteSpace(title) ? identifier : title,
                    IsEnabled = true
                }, cancellationToken).ConfigureAwait(false);

                imported++;
            }

            if (imported > 0)
            {
                await PruneDefaultSeedChannelsIfReplacedAsync([], cancellationToken).ConfigureAwait(false);
                SessionChanged?.Invoke(this, EventArgs.Empty);
            }

            return imported > 0
                ? new GoogleSyncResult(true, imported, $"Imported {imported} channels from OPML/XML.")
                : new GoogleSyncResult(false, 0, "No valid YouTube channel entries found in the selected OPML/XML file.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GoogleAuthService] OPML import error: {ex}");
            _logger.LogWarning(ex, "OPML/XML subscription import failed.");
            return new GoogleSyncResult(false, 0, $"OPML import failed: {ex.Message}");
        }
    }

    private async Task<string?> AuthenticateWithPkceAsync(string clientId, CancellationToken cancellationToken)
    {
        string codeVerifier = GenerateCodeVerifier();
        string codeChallenge = CreateCodeChallenge(codeVerifier);
        string state = Guid.NewGuid().ToString("N");

        bool useWindowsLoopback = DeviceInfo.Platform == DevicePlatform.WinUI;
        string redirectUri = useWindowsLoopback
            ? BuildWindowsLoopbackRedirectUri()
            : MobileRedirectUri;

        var authUrl = BuildGoogleAuthUri(clientId, redirectUri, codeChallenge, state);

        string? authCode;
        if (useWindowsLoopback)
        {
            authCode = await AuthenticateViaSystemBrowserLoopbackAsync(authUrl, redirectUri, state, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            try
            {
                Debug.WriteLine($"[GoogleAuthService] Launching WebAuthenticator: {authUrl}");
                var callbackResult = await WebAuthenticator.Default
                    .AuthenticateAsync(authUrl, new Uri(redirectUri))
                    .ConfigureAwait(false);

                callbackResult.Properties.TryGetValue("code", out authCode);
            }
            catch (Exception ex) when (ex is NotSupportedException or NotImplementedException or PlatformNotSupportedException)
            {
                Debug.WriteLine($"[GoogleAuthService] WebAuthenticator unavailable ({ex.Message}); falling back to browser loopback.");
                redirectUri = BuildWindowsLoopbackRedirectUri();
                authUrl = BuildGoogleAuthUri(clientId, redirectUri, codeChallenge, state);
                authCode = await AuthenticateViaSystemBrowserLoopbackAsync(authUrl, redirectUri, state, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (string.IsNullOrWhiteSpace(authCode))
        {
            return null;
        }

        using var tokenBody = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["code"] = authCode,
            ["code_verifier"] = codeVerifier,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code"
        });

        using var response = await _httpClient
            .PostAsync("https://oauth2.googleapis.com/token", tokenBody, cancellationToken)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return doc.RootElement.TryGetProperty("access_token", out var tokenProp)
            ? tokenProp.GetString()
            : null;
    }

    private async Task<string?> AuthenticateViaSystemBrowserLoopbackAsync(
        Uri authUrl,
        string redirectUri,
        string expectedState,
        CancellationToken cancellationToken)
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        Debug.WriteLine($"[GoogleAuthService] Listening on {redirectUri} and launching browser for {authUrl}");

        bool opened = await MainThread.InvokeOnMainThreadAsync(async () =>
            await Launcher.Default.OpenAsync(authUrl).ConfigureAwait(false)).ConfigureAwait(false);

        if (!opened)
        {
            throw new InvalidOperationException("Could not launch the system web browser for Google sign-in.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));

        using var reg = timeoutCts.Token.Register(() =>
        {
            try
            {
                if (listener.IsListening)
                {
                    listener.Stop();
                }
            }
            catch
            {
                // Ignore listener shutdown errors.
            }
        });

        var context = await listener.GetContextAsync().ConfigureAwait(false);
        var query = HttpUtility.ParseQueryString(context.Request.Url?.Query ?? string.Empty);
        string? error = query["error"];
        string? code = query["code"];
        string? state = query["state"];

        string html = string.IsNullOrWhiteSpace(error) && !string.IsNullOrWhiteSpace(code)
            ? "<html><body style='font-family:sans-serif;background:#0F0F12;color:#F8FAFC;text-align:center;padding:48px'><h2>LifeShield Sign-In Complete</h2><p>You can close this browser tab and return to LifeShield.</p></body></html>"
            : $"<html><body style='font-family:sans-serif;background:#0F0F12;color:#FCA5A5;text-align:center;padding:48px'><h2>Sign-In Incomplete</h2><p>{WebUtility.HtmlEncode(error ?? "Authorization code missing.")}</p></body></html>";

        byte[] buffer = Encoding.UTF8.GetBytes(html);
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = buffer.Length;
        await context.Response.OutputStream.WriteAsync(buffer, CancellationToken.None).ConfigureAwait(false);
        context.Response.OutputStream.Close();
        listener.Stop();

        if (!string.IsNullOrWhiteSpace(error))
        {
            throw new InvalidOperationException($"Google returned OAuth error: {error}");
        }

        if (!string.Equals(state, expectedState, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("OAuth state verification failed.");
        }

        return code;
    }

    private static string BuildWindowsLoopbackRedirectUri()
    {
        int port = IsPortAvailable(PreferredLoopbackPort)
            ? PreferredLoopbackPort
            : FindFreeLoopbackPort();
        return $"http://localhost:{port}/auth/callback/";
    }

    private static bool IsPortAvailable(int port)
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int FindFreeLoopbackPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static Uri BuildGoogleAuthUri(string clientId, string redirectUri, string codeChallenge, string state) =>
        new(
            $"https://accounts.google.com/o/oauth2/v2/auth" +
            $"?client_id={Uri.EscapeDataString(clientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&response_type=code" +
            $"&scope={Uri.EscapeDataString(YoutubeReadOnlyScope)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&code_challenge_method=S256" +
            $"&state={Uri.EscapeDataString(state)}");

    private static Task ShowAlertAsync(string title, string message) =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = Application.Current?.Windows.FirstOrDefault()?.Page;
            if (page is not null)
            {
                await page.DisplayAlertAsync(title, message, "OK");
            }
        });

    private async Task<int> PullYoutubeSubscriptionsAsync(string accessToken, CancellationToken cancellationToken)
    {
        int imported = 0;
        string? nextPageToken = null;

        do
        {
            string url = "https://www.googleapis.com/youtube/v3/subscriptions?part=snippet&mine=true&maxResults=50";
            if (!string.IsNullOrWhiteSpace(nextPageToken))
            {
                url += $"&pageToken={Uri.EscapeDataString(nextPageToken)}";
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await SignOutAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("Google token expired. Please sign in again.");
            }

            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            if (doc.RootElement.TryGetProperty("items", out var items))
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("snippet", out var snippet))
                    {
                        continue;
                    }

                    string? channelId = snippet.TryGetProperty("resourceId", out var resId) &&
                                        resId.TryGetProperty("channelId", out var cidProp)
                        ? cidProp.GetString()
                        : null;

                    if (string.IsNullOrWhiteSpace(channelId))
                    {
                        continue;
                    }

                    string title = snippet.TryGetProperty("title", out var titleProp)
                        ? (titleProp.GetString() ?? channelId)
                        : channelId;

                    string? thumbUrl = null;
                    if (snippet.TryGetProperty("thumbnails", out var thumbs) &&
                        thumbs.TryGetProperty("default", out var defThumb) &&
                        defThumb.TryGetProperty("url", out var thumbUrlProp))
                    {
                        thumbUrl = thumbUrlProp.GetString();
                    }

                    await _channelStore.UpsertChannelAsync(new SubscribedChannel
                    {
                        Identifier = channelId,
                        ResolvedChannelId = channelId,
                        DisplayName = title,
                        ThumbnailUrl = thumbUrl,
                        IsEnabled = true
                    }, cancellationToken).ConfigureAwait(false);

                    imported++;
                }
            }

            nextPageToken = doc.RootElement.TryGetProperty("nextPageToken", out var pageProp)
                ? pageProp.GetString()
                : null;
        }
        while (!string.IsNullOrWhiteSpace(nextPageToken) && imported < 250);

        if (imported > 0)
        {
            await PruneDefaultSeedChannelsIfReplacedAsync([], cancellationToken).ConfigureAwait(false);
        }

        return imported;
    }

    private static string? ExtractChannelIdFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        const string marker = "channel_id=";
        int idx = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            string rest = url[(idx + marker.Length)..];
            int amp = rest.IndexOf('&');
            return amp >= 0 ? rest[..amp] : rest;
        }

        return null;
    }

    private static string GenerateCodeVerifier()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64UrlEncode(bytes);
    }

    private static string CreateCodeChallenge(string verifier)
    {
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(hash);
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<string?> TryGetSavedTokenAsync()
    {
        string? protectedToken = await _vaultEncryption.GetProtectedSecretAsync(AccessTokenKey).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(protectedToken))
        {
            _hasActiveToken = true;
            return protectedToken;
        }

        string? legacy = Preferences.Default.Get<string?>(AccessTokenKey, null);
        if (!string.IsNullOrWhiteSpace(legacy))
        {
            await SaveTokenAsync(legacy).ConfigureAwait(false);
            return legacy;
        }

        return null;
    }

    private async Task SaveTokenAsync(string token)
    {
        await _vaultEncryption.SetProtectedSecretAsync(AccessTokenKey, token).ConfigureAwait(false);
        Preferences.Default.Remove(AccessTokenKey);
        _hasActiveToken = true;
    }

    private async Task<string?> TryGetSavedWebSessionCookiesAsync()
    {
        string? protectedCookies = await _vaultEncryption.GetProtectedSecretAsync(WebSessionCookieKey).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(protectedCookies))
        {
            _hasActiveToken = true;
            return protectedCookies;
        }

        string? legacy = Preferences.Default.Get<string?>(WebSessionCookieKey, null);
        if (!string.IsNullOrWhiteSpace(legacy))
        {
            await _vaultEncryption.SetProtectedSecretAsync(WebSessionCookieKey, legacy).ConfigureAwait(false);
            Preferences.Default.Remove(WebSessionCookieKey);
            _hasActiveToken = true;
            return legacy;
        }

        return null;
    }

    private async Task<int> SyncWebSessionChannelsAsync(string sessionCookies, CancellationToken cancellationToken)
    {
        var importedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int imported = 0;

        try
        {
            string? html = await FetchAuthenticatedYouTubeHtmlAsync("https://www.youtube.com/feed/channels", sessionCookies, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(html))
            {
                return 0;
            }

            if (TryExtractYtInitialData(html, out var doc))
            {
                using (doc)
                {
                    var foundChannels = new List<(string Id, string Title, string? Thumb)>();
                    ExtractChannelsFromInitialData(doc.RootElement, foundChannels, importedIds);

                    foreach (var ch in foundChannels)
                    {
                        await _channelStore.UpsertChannelAsync(new SubscribedChannel
                        {
                            Identifier = ch.Id,
                            ResolvedChannelId = ch.Id,
                            DisplayName = string.IsNullOrWhiteSpace(ch.Title) ? ch.Id : ch.Title,
                            ThumbnailUrl = ch.Thumb,
                            IsEnabled = true
                        }, cancellationToken).ConfigureAwait(false);
                        imported++;
                    }
                }
            }

            if (imported == 0)
            {
                var matches = Regex.Matches(
                    html,
                    @"""channelRenderer"".*?""channelId""\s*:\s*""(UC[a-zA-Z0-9_-]{22})"".*?""title""\s*:\s*\{\s*""simpleText""\s*:\s*""([^""]+)""",
                    RegexOptions.Singleline,
                    TimeSpan.FromSeconds(2));

                foreach (Match match in matches)
                {
                    if (!match.Success)
                    {
                        continue;
                    }

                    string channelId = match.Groups[1].Value;
                    if (!importedIds.Add(channelId))
                    {
                        continue;
                    }

                    string title = Regex.Unescape(match.Groups[2].Value);
                    await _channelStore.UpsertChannelAsync(new SubscribedChannel
                    {
                        Identifier = channelId,
                        ResolvedChannelId = channelId,
                        DisplayName = string.IsNullOrWhiteSpace(title) ? channelId : title,
                        IsEnabled = true
                    }, cancellationToken).ConfigureAwait(false);
                    imported++;
                }
            }

            if (imported > 0)
            {
                await PruneDefaultSeedChannelsIfReplacedAsync(importedIds, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WebView cookie subscription sync finished with fallback.");
        }

        return imported;
    }

    private async Task PruneDefaultSeedChannelsIfReplacedAsync(HashSet<string> importedIds, CancellationToken cancellationToken)
    {
        var all = await _channelStore.GetAllChannelsAsync(cancellationToken).ConfigureAwait(false);
        bool hasNonSeed = all.Any(c => !DefaultSeedIdentifiers.Contains(c.Identifier));
        if (!hasNonSeed)
        {
            return;
        }

        foreach (var ch in all)
        {
            if (DefaultSeedIdentifiers.Contains(ch.Identifier) &&
                (string.IsNullOrWhiteSpace(ch.ResolvedChannelId) || !importedIds.Contains(ch.ResolvedChannelId)))
            {
                await _channelStore.DeleteChannelAsync(ch.Id, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<string?> FetchAuthenticatedYouTubeHtmlAsync(
        string url,
        string sessionCookies,
        CancellationToken cancellationToken)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Cookie", sessionCookies);
        req.Headers.TryAddWithoutValidation("User-Agent", YoutubeBrowserUserAgent);
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        req.Headers.TryAddWithoutValidation("Origin", "https://www.youtube.com");

        if (TryBuildSapisidHash(sessionCookies) is { } sapisidAuth)
        {
            req.Headers.TryAddWithoutValidation("Authorization", sapisidAuth);
            req.Headers.TryAddWithoutValidation("X-Origin", "https://www.youtube.com");
        }

        using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        return resp.IsSuccessStatusCode
            ? await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : null;
    }

    private static string? TryBuildSapisidHash(string cookies)
    {
        string? sapisid = ExtractCookieValue(cookies, "SAPISID") ?? ExtractCookieValue(cookies, "__Secure-3PAPISID");
        if (string.IsNullOrWhiteSpace(sapisid))
        {
            return null;
        }

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string input = $"{ts} {sapisid} https://www.youtube.com";
        string hex = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
        return $"SAPISIDHASH {ts}_{hex}";
    }

    private static string? ExtractCookieValue(string cookies, string name)
    {
        foreach (string part in cookies.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && string.Equals(part[..eq].Trim(), name, StringComparison.Ordinal))
            {
                return part[(eq + 1)..].Trim();
            }
        }

        return null;
    }

    private static bool TryExtractYtInitialData(string html, out JsonDocument document)
    {
        document = null!;
        string[] markers = ["var ytInitialData = ", "window[\"ytInitialData\"] = ", "ytInitialData = "];
        int startIdx = -1;

        foreach (string marker in markers)
        {
            int idx = html.IndexOf(marker, StringComparison.Ordinal);
            if (idx >= 0)
            {
                startIdx = html.IndexOf('{', idx + marker.Length);
                if (startIdx >= 0)
                {
                    break;
                }
            }
        }

        if (startIdx < 0)
        {
            return false;
        }

        int depth = 0;
        bool inString = false;
        bool escaped = false;
        int endIdx = -1;

        for (int i = startIdx; i < html.Length; i++)
        {
            char c = html[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (c == '\\' && inString)
            {
                escaped = true;
                continue;
            }

            if (c == '"')
            {
                inString = !inString;
                continue;
            }

            if (inString)
            {
                continue;
            }

            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    endIdx = i;
                    break;
                }
            }
        }

        if (endIdx <= startIdx)
        {
            return false;
        }

        try
        {
            document = JsonDocument.Parse(html.AsMemory(startIdx, endIdx - startIdx + 1));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ExtractChannelsFromInitialData(
        JsonElement node,
        List<(string Id, string Title, string? Thumb)> output,
        HashSet<string> seenIds)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                ExtractChannelsFromInitialData(item, output, seenIds);
            }

            return;
        }

        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if ((node.TryGetProperty("channelRenderer", out var chNode) || node.TryGetProperty("gridChannelRenderer", out chNode)) &&
            chNode.ValueKind == JsonValueKind.Object)
        {
            string? channelId = ReadString(chNode, "channelId");
            if (!string.IsNullOrWhiteSpace(channelId) && channelId.StartsWith("UC", StringComparison.Ordinal) && seenIds.Add(channelId))
            {
                string title = ReadText(chNode, "title") ?? channelId;
                string? thumb = ReadLastThumbnailUrl(chNode, "thumbnail");
                output.Add((channelId, title, thumb));
            }
        }

        foreach (var prop in node.EnumerateObject())
        {
            ExtractChannelsFromInitialData(prop.Value, output, seenIds);
        }
    }

    private static void ExtractVideosFromInitialData(
        JsonElement node,
        List<StudyVideoItem> output,
        HashSet<string> seenVideoIds,
        int maxCount)
    {
        if (output.Count >= maxCount)
        {
            return;
        }

        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                ExtractVideosFromInitialData(item, output, seenVideoIds, maxCount);
                if (output.Count >= maxCount)
                {
                    return;
                }
            }

            return;
        }

        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if ((node.TryGetProperty("videoRenderer", out var vNode) ||
             node.TryGetProperty("gridVideoRenderer", out vNode) ||
             node.TryGetProperty("compactVideoRenderer", out vNode)) &&
            vNode.ValueKind == JsonValueKind.Object)
        {
            string? videoId = ReadString(vNode, "videoId");
            if (!string.IsNullOrWhiteSpace(videoId) && videoId.Length == 11 && seenVideoIds.Add(videoId))
            {
                string title = ReadText(vNode, "title") ?? "YouTube Video";
                string channelName = ReadText(vNode, "ownerText")
                    ?? ReadText(vNode, "shortBylineText")
                    ?? ReadText(vNode, "longBylineText")
                    ?? "Subscribed Channel";
                string channelId = ReadBrowseId(vNode, "ownerText")
                    ?? ReadBrowseId(vNode, "shortBylineText")
                    ?? string.Empty;
                string thumb = ReadLastThumbnailUrl(vNode, "thumbnail")
                    ?? $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";
                string? avatar = ReadChannelAvatarUrl(vNode);
                TimeSpan? duration = ParseDurationText(ReadText(vNode, "lengthText"));
                string? published = ReadText(vNode, "publishedTimeText") ?? ReadText(vNode, "shortViewCountText");

                output.Add(new StudyVideoItem(
                    VideoId: videoId,
                    Title: title,
                    ChannelName: channelName,
                    ChannelId: channelId,
                    ThumbnailUrl: thumb,
                    Duration: duration,
                    UploadedAt: null,
                    VideoUrl: $"https://www.youtube.com/watch?v={videoId}",
                    ChannelAvatarUrl: avatar,
                    PublishedText: published));
            }
        }
        else if (node.TryGetProperty("lockupViewModel", out var lockup) && lockup.ValueKind == JsonValueKind.Object)
        {
            string? contentType = ReadString(lockup, "contentType");
            string? videoId = ReadString(lockup, "contentId");
            if (string.Equals(contentType, "LOCKUP_CONTENT_TYPE_VIDEO", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(videoId) &&
                videoId.Length == 11 &&
                seenVideoIds.Add(videoId))
            {
                string title = ReadLockupTitle(lockup) ?? "YouTube Video";
                var (channelName, published) = ReadLockupChannelAndMeta(lockup);
                string? avatar = ReadLockupAvatarUrl(lockup);
                string thumb = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

                output.Add(new StudyVideoItem(
                    VideoId: videoId,
                    Title: title,
                    ChannelName: channelName,
                    ChannelId: string.Empty,
                    ThumbnailUrl: thumb,
                    Duration: null,
                    UploadedAt: null,
                    VideoUrl: $"https://www.youtube.com/watch?v={videoId}",
                    ChannelAvatarUrl: avatar,
                    PublishedText: published));
            }
        }

        foreach (var prop in node.EnumerateObject())
        {
            ExtractVideosFromInitialData(prop.Value, output, seenVideoIds, maxCount);
            if (output.Count >= maxCount)
            {
                return;
            }
        }
    }

    private static string? ReadString(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string? ReadText(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (ReadString(el, "simpleText") is { } simple)
        {
            return simple;
        }

        if (el.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var r in runs.EnumerateArray())
            {
                if (ReadString(r, "text") is { } t)
                {
                    sb.Append(t);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        return null;
    }

    private static string? ReadBrowseId(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el) ||
            !el.TryGetProperty("runs", out var runs) ||
            runs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var r in runs.EnumerateArray())
        {
            if (r.TryGetProperty("navigationEndpoint", out var nav) &&
                nav.TryGetProperty("browseEndpoint", out var browse) &&
                ReadString(browse, "browseId") is { } id)
            {
                return id;
            }
        }

        return null;
    }

    private static string? ReadLastThumbnailUrl(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el) ||
            !el.TryGetProperty("thumbnails", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? url = null;
        foreach (var t in arr.EnumerateArray())
        {
            if (ReadString(t, "url") is { } u)
            {
                url = u.StartsWith("//", StringComparison.Ordinal) ? $"https:{u}" : u;
            }
        }

        return url;
    }

    private static string? ReadChannelAvatarUrl(JsonElement videoRenderer)
    {
        if (videoRenderer.TryGetProperty("channelThumbnailSupportedRenderers", out var wrapper) &&
            wrapper.TryGetProperty("channelThumbnailWithLinkRenderer", out var linkRenderer))
        {
            return ReadLastThumbnailUrl(linkRenderer, "thumbnail");
        }

        return null;
    }

    private static string? ReadLockupTitle(JsonElement lockup)
    {
        if (lockup.TryGetProperty("metadata", out var m) &&
            m.TryGetProperty("lockupMetadataViewModel", out var lvm) &&
            lvm.TryGetProperty("title", out var titleObj))
        {
            return ReadString(titleObj, "content");
        }

        return null;
    }

    private static (string ChannelName, string? Published) ReadLockupChannelAndMeta(JsonElement lockup)
    {
        string channel = "YouTube";
        string? published = null;
        if (lockup.TryGetProperty("metadata", out var m) &&
            m.TryGetProperty("lockupMetadataViewModel", out var lvm) &&
            lvm.TryGetProperty("metadata", out var metaWrap) &&
            metaWrap.TryGetProperty("contentMetadataViewModel", out var cvm) &&
            cvm.TryGetProperty("metadataRows", out var rows) &&
            rows.ValueKind == JsonValueKind.Array)
        {
            int rowIdx = 0;
            foreach (var row in rows.EnumerateArray())
            {
                if (!row.TryGetProperty("metadataParts", out var parts) || parts.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var txtObj) &&
                        ReadString(txtObj, "content") is { } val &&
                        !string.IsNullOrWhiteSpace(val))
                    {
                        if (rowIdx == 0 && channel == "YouTube")
                        {
                            channel = val;
                        }
                        else if (published is null)
                        {
                            published = val;
                        }
                        else
                        {
                            published = $"{published} • {val}";
                        }
                    }
                }

                rowIdx++;
            }
        }

        return (channel, published);
    }

    private static string? ReadLockupAvatarUrl(JsonElement lockup)
    {
        if (lockup.TryGetProperty("metadata", out var m) &&
            m.TryGetProperty("lockupMetadataViewModel", out var lvm) &&
            lvm.TryGetProperty("image", out var imgWrap) &&
            imgWrap.TryGetProperty("decoratedAvatarViewModel", out var dav) &&
            dav.TryGetProperty("avatar", out var av) &&
            av.TryGetProperty("avatarViewModel", out var avm) &&
            avm.TryGetProperty("image", out var innerImg) &&
            innerImg.TryGetProperty("sources", out var sources) &&
            sources.ValueKind == JsonValueKind.Array)
        {
            foreach (var src in sources.EnumerateArray())
            {
                if (ReadString(src, "url") is { } u)
                {
                    return u.StartsWith("//", StringComparison.Ordinal) ? $"https:{u}" : u;
                }
            }
        }

        return null;
    }

    private static TimeSpan? ParseDurationText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var parts = raw.Trim().Split(':');
        if (parts.Length == 2 && int.TryParse(parts[0], out int m) && int.TryParse(parts[1], out int s))
        {
            return new TimeSpan(0, m, s);
        }

        if (parts.Length == 3 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m2) && int.TryParse(parts[2], out int s2))
        {
            return new TimeSpan(h, m2, s2);
        }

        return null;
    }

    public void Dispose() => _httpClient.Dispose();
}
