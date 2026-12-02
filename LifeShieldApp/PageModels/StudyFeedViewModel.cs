using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LifeShieldApp.Models;
using LifeShieldApp.Pages;
using LifeShieldApp.Services;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// ViewModel for the Study Feed page: connects authenticated YouTube sessions and synced subscriptions,
/// manages distraction-free search, and drives a responsive multi-column YouTube desktop/mobile grid.
/// </summary>
public sealed partial class StudyFeedViewModel : ObservableObject, IDisposable
{
    private const int VideosPerChannelLimit = 9;
    private const int MaxSearchResults = 25;

    private readonly IStudyMediaService _mediaService;
    private readonly IStudyChannelStore _channelStore;
    private readonly IStudyNotificationService _notificationService;
    private readonly IGoogleAuthService _googleAuthService;
    private readonly ILogger<StudyFeedViewModel> _logger;

    private readonly List<StudyVideoItem> _cachedSubscribedFeed = [];
    private CancellationTokenSource? _feedCts;
    private CancellationTokenSource? _searchCts;
    private bool _initialized;
    private bool _sessionDirty;
    private bool _lastSignedInState;
    private double _lastMeasuredWidth;

    public ObservableCollection<StudyVideoItem> Videos { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FeedSectionTitle))]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsRefreshing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FeedSectionTitle))]
    public partial bool IsSearchMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FeedSectionTitle))]
    [NotifyPropertyChangedFor(nameof(AccountStatusPillText))]
    public partial bool IsSignedIn { get; set; }

    [ObservableProperty]
    public partial int DynamicSpanCount { get; set; } = DeviceInfo.Idiom == DeviceIdiom.Phone ? 1 : 4;

    [ObservableProperty]
    public partial double CardThumbnailHeight { get; set; } = DeviceInfo.Idiom == DeviceIdiom.Phone ? 200 : 162;

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Loading your feed...";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorBanner { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorBanner);

    public string AccountStatusPillText => IsSignedIn ? "Account Synced" : "Sign In / Channels";

    public string FeedSectionTitle => IsSearchMode
        ? $"Search: \"{SearchQuery.Trim()}\""
        : IsSignedIn
            ? "Your YouTube Feed"
            : "Subscribed Study Feed";

    public StudyFeedViewModel(
        IStudyMediaService mediaService,
        IStudyChannelStore channelStore,
        IStudyNotificationService notificationService,
        IGoogleAuthService googleAuthService,
        ILogger<StudyFeedViewModel> logger)
    {
        _mediaService = mediaService;
        _channelStore = channelStore;
        _notificationService = notificationService;
        _googleAuthService = googleAuthService;
        _logger = logger;

        _lastSignedInState = _googleAuthService.IsSignedIn;
        IsSignedIn = _lastSignedInState;
        _googleAuthService.SessionChanged += OnAuthSessionChanged;
    }

    private void OnAuthSessionChanged(object? sender, EventArgs e)
    {
        _sessionDirty = true;
        MainThread.BeginInvokeOnMainThread(() => IsSignedIn = _googleAuthService.IsSignedIn);
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            CancelSearch();
            if (IsSearchMode)
            {
                IsSearchMode = false;
                RestoreCachedSubscribedFeed();
            }
        }
    }

    public void UpdateLayoutForWidth(double width)
    {
        if (width <= 0 || (_lastMeasuredWidth > 0 && Math.Abs(width - _lastMeasuredWidth) < 16))
        {
            return;
        }

        _lastMeasuredWidth = width;

        // Enforce 4-column YouTube desktop grid even on DPI-scaled Windows laptops (900+ DIPs).
        int newSpan = DeviceInfo.Idiom == DeviceIdiom.Desktop
            ? (width >= 820 ? 4 : width >= 580 ? 3 : width >= 400 ? 2 : 1)
            : (width >= 1000 ? 4 : width >= 720 ? 3 : width >= 500 ? 2 : 1);

        double horizontalPadding = 32; // CollectionView left (16) + right (16)
        double spacing = (newSpan - 1) * 16.0;
        double cardWidth = Math.Max(150, (width - horizontalPadding - spacing) / newSpan);
        double thumbHeight = Math.Clamp(Math.Round(cardWidth * 9.0 / 16.0), 128, 220);

        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (DynamicSpanCount != newSpan)
            {
                DynamicSpanCount = newSpan;
            }

            if (Math.Abs(CardThumbnailHeight - thumbHeight) > 1.5)
            {
                CardThumbnailHeight = thumbHeight;
            }
        });
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        bool currentSignedIn = _googleAuthService.IsSignedIn;
        bool needsReload = !_initialized || _sessionDirty || currentSignedIn != _lastSignedInState || Videos.Count == 0;

        if (!needsReload)
        {
            return;
        }

        _initialized = true;
        _sessionDirty = false;
        _lastSignedInState = currentSignedIn;
        await MainThread.InvokeOnMainThreadAsync(() => IsSignedIn = currentSignedIn).ConfigureAwait(false);

        _ = _notificationService.StartMonitoringAsync();
        await LoadSubscribedFeedAsync(isPullToRefresh: false).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task RefreshFeedAsync()
    {
        if (IsSearchMode && !string.IsNullOrWhiteSpace(SearchQuery))
        {
            await SearchAsync().ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() => IsRefreshing = false).ConfigureAwait(false);
            return;
        }

        _sessionDirty = false;
        await LoadSubscribedFeedAsync(isPullToRefresh: true).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        var query = SearchQuery?.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            ClearSearch();
            return;
        }

        CancelSearch();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsBusy = true;
                IsSearchMode = true;
                ErrorBanner = null;
                StatusMessage = $"Searching ad-free lessons for \"{query}\"...";
            }).ConfigureAwait(false);

            var results = await _mediaService
                .SearchEducationalVideosAsync(query, MaxSearchResults, cts.Token)
                .ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                Videos.Clear();
                foreach (var item in results)
                {
                    Videos.Add(item);
                }

                StatusMessage = results.Count == 0
                    ? $"No videos found for \"{query}\"."
                    : $"Showing {results.Count} ad-free videos.";
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search or clear.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Educational search failed for query {Query}", query);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                ErrorBanner = $"Search failed: {ex.Message}";
                StatusMessage = "Could not complete search.";
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void ClearSearch()
    {
        CancelSearch();
        SearchQuery = string.Empty;
        IsSearchMode = false;
        RestoreCachedSubscribedFeed();
    }

    [RelayCommand]
    private async Task OpenVideoAsync(StudyVideoItem? selectedVideo)
    {
        if (selectedVideo is null)
        {
            return;
        }

        int idx = Videos.IndexOf(selectedVideo);
        var queue = idx >= 0
            ? Videos.Skip(idx + 1).Take(20).ToList()
            : Videos.Where(v => v.VideoId != selectedVideo.VideoId).Take(20).ToList();

        await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.GoToAsync(
                nameof(StudyPlayerPage),
                new Dictionary<string, object>
                {
                    { "Video", selectedVideo },
                    { "Queue", queue }
                })).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task BookmarkVideoAsync(StudyVideoItem? video)
    {
        if (video is null)
        {
            return;
        }

        bool saved = await _channelStore.ToggleBookmarkAsync(video).ConfigureAwait(false);
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            StatusMessage = saved
                ? $"Bookmarked \"{video.Title}\" for quick study access."
                : $"Removed \"{video.Title}\" from bookmarks.";
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private Task OpenBookmarksAsync() =>
        MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync("//StudyBookmarksPage"));

    [RelayCommand]
    private Task OpenAuthHubAsync() =>
        MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync(nameof(StudyAuthPage)));

    [RelayCommand]
    private void DismissError() => ErrorBanner = null;

    public void CancelForegroundFetches()
    {
        CancelFeedLoad();
        CancelSearch();
    }

    private async Task LoadSubscribedFeedAsync(bool isPullToRefresh)
    {
        CancelFeedLoad();
        var cts = new CancellationTokenSource();
        _feedCts = cts;

        try
        {
            bool signedIn = _googleAuthService.IsSignedIn;
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsSignedIn = signedIn;
                if (!isPullToRefresh)
                {
                    IsBusy = true;
                }

                ErrorBanner = null;
                StatusMessage = signedIn
                    ? "Loading your authenticated YouTube subscriptions & home feed..."
                    : "Fetching latest lessons from your followed channels...";
            }).ConfigureAwait(false);

            IReadOnlyList<StudyVideoItem> authFeedVideos = [];
            if (signedIn)
            {
                // Run authenticated session sync/home scrape before or concurrently with channel uploads.
                authFeedVideos = await _googleAuthService
                    .FetchAuthenticatedHomeAndSubscriptionsFeedAsync(48, cts.Token)
                    .ConfigureAwait(false);
            }

            var channelResult = await _mediaService
                .GetSubscribedFeedAsync(VideosPerChannelLimit, cts.Token)
                .ConfigureAwait(false);

            var merged = new List<StudyVideoItem>(authFeedVideos.Count + channelResult.Videos.Count);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var item in authFeedVideos)
            {
                if (seenIds.Add(item.VideoId))
                {
                    merged.Add(item);
                }
            }

            foreach (var item in channelResult.Videos)
            {
                if (seenIds.Add(item.VideoId))
                {
                    merged.Add(item);
                }
            }

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                _cachedSubscribedFeed.Clear();
                _cachedSubscribedFeed.AddRange(merged);

                if (!IsSearchMode)
                {
                    Videos.Clear();
                    foreach (var item in merged)
                    {
                        Videos.Add(item);
                    }
                }

                if (signedIn && authFeedVideos.Count > 0)
                {
                    StatusMessage = $"Showing {merged.Count} videos from your YouTube home & subscriptions feed.";
                }
                else if (channelResult.TotalChannels == 0)
                {
                    StatusMessage = "No channels followed yet. Sign in or import OPML to populate your feed.";
                }
                else
                {
                    StatusMessage = $"Loaded {merged.Count} ad-free videos from {channelResult.SucceededChannels}/{channelResult.TotalChannels} channels.";
                }

                if (channelResult.FailedChannels > 0 && merged.Count == 0)
                {
                    ErrorBanner = $"Some channels could not be reached ({channelResult.FailedChannels}/{channelResult.TotalChannels}): {string.Join(" | ", channelResult.Warnings.Take(2))}";
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by refresh or navigation.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load subscribed feed.");
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                ErrorBanner = $"Could not load feed: {ex.Message}";
                StatusMessage = "Offline or network unreachable.";
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsBusy = false;
                IsRefreshing = false;
            }).ConfigureAwait(false);
        }
    }

    private void RestoreCachedSubscribedFeed()
    {
        Videos.Clear();
        foreach (var item in _cachedSubscribedFeed)
        {
            Videos.Add(item);
        }

        StatusMessage = _cachedSubscribedFeed.Count == 0
            ? "Pull down to refresh your YouTube feed."
            : $"Showing {_cachedSubscribedFeed.Count} ad-free videos.";
    }

    private void CancelFeedLoad()
    {
        var existing = Interlocked.Exchange(ref _feedCts, null);
        existing?.Cancel();
        existing?.Dispose();
    }

    private void CancelSearch()
    {
        var existing = Interlocked.Exchange(ref _searchCts, null);
        existing?.Cancel();
        existing?.Dispose();
    }

    public void Dispose()
    {
        _googleAuthService.SessionChanged -= OnAuthSessionChanged;
        CancelFeedLoad();
        CancelSearch();
    }
}
