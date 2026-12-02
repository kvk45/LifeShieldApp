using LifeShieldApp.Models;

namespace LifeShieldApp.Services;

public sealed record GoogleSyncResult(
    bool Success,
    int ImportedChannels,
    string Message);

/// <summary>
/// Handles Google OAuth 2.0 sign-in (youtube.readonly), WebView YouTube session sync,
/// authenticated YouTube feed extraction, and offline OPML/XML import.
/// </summary>
public interface IGoogleAuthService
{
    bool IsSignedIn { get; }

    string ConfiguredClientId { get; set; }

    event EventHandler? SessionChanged;

    Task<GoogleSyncResult> SignInAndSyncSubscriptionsAsync(CancellationToken cancellationToken = default);

    Task SignOutAsync(CancellationToken cancellationToken = default);

    Task<GoogleSyncResult> ImportSubscriptionsFromOpmlAsync(Stream opmlStream, CancellationToken cancellationToken = default);

    Task<GoogleSyncResult> SaveWebViewSessionAsync(string sessionCookies, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StudyVideoItem>> FetchAuthenticatedHomeAndSubscriptionsFeedAsync(
        int maxVideos = 48,
        CancellationToken cancellationToken = default);
}
