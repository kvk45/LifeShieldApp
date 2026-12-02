using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LifeShieldApp.Models;
using LifeShieldApp.Services;
using LifeShieldApp.Pages;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// ViewModel for the YouTube-style Channel Detail Hub featuring Banner/Avatar/Bell Subscription controls,
/// priority Study Playlists tab with ordered playback, infinite-scroll Videos tab, and 9:16 Shorts tab.
/// </summary>
public sealed partial class StudyChannelDetailViewModel : ObservableObject, IQueryAttributable
{
    private readonly IStudyMediaService _mediaService;
    private readonly IStudyChannelStore _channelStore;
    private readonly ILogger<StudyChannelDetailViewModel> _logger;

    private string _channelId = string.Empty;
    private int _videosNextSkip;
    private bool _hasMoreVideos = true;
    private bool _isLoadingMoreVideos;
    private bool _videosInitialized;
    private bool _shortsInitialized;

    public ObservableCollection<StudyPlaylistItem> Playlists { get; } = [];
    public ObservableCollection<StudyVideoItem> SelectedPlaylistVideos { get; } = [];
    public ObservableCollection<StudyVideoItem> Videos { get; } = [];
    public ObservableCollection<StudyVideoItem> Shorts { get; } = [];

    [ObservableProperty]
    public partial string ChannelTitle { get; set; } = "Educational Channel";

    [ObservableProperty]
    public partial string ChannelHandle { get; set; } = "@channel";

    [ObservableProperty]
    public partial string SubscriberCountText { get; set; } = "Educational Channel";

    [ObservableProperty]
    public partial string? AvatarUrl { get; set; }

    [ObservableProperty]
    public partial string? BannerUrl { get; set; }

    [ObservableProperty]
    public partial string ChannelInitial { get; set; } = "L";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscribeButtonText))]
    [NotifyPropertyChangedFor(nameof(SubscribeButtonBackgroundColor))]
    public partial bool IsSubscribed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscribeButtonText))]
    public partial NotificationPreference NotificationState { get; set; } = NotificationPreference.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlaylistsTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsVideosTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsShortsTabSelected))]
    public partial ChannelDetailTab SelectedTab { get; set; } = ChannelDetailTab.Playlists;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedPlaylist))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistListVisible))]
    public partial StudyPlaylistItem? SelectedPlaylist { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingMoreVideos { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    public bool IsPlaylistsTabSelected => SelectedTab == ChannelDetailTab.Playlists;

    public bool IsVideosTabSelected => SelectedTab == ChannelDetailTab.Videos;

    public bool IsShortsTabSelected => SelectedTab == ChannelDetailTab.Shorts;

    public bool HasSelectedPlaylist => SelectedPlaylist is not null;

    public bool IsPlaylistListVisible => SelectedPlaylist is null;

    public string SubscribeButtonText => !IsSubscribed
        ? "Subscribe"
        : NotificationState switch
        {
            NotificationPreference.All => "🔔 All ▾",
            NotificationPreference.Personalized => "🔕 Personalized ▾",
            _ => "🔕 None ▾"
        };

    public Color SubscribeButtonBackgroundColor => IsSubscribed
        ? Color.FromArgb("#272730")
        : Color.FromArgb("#DC2626");

    public StudyChannelDetailViewModel(
        IStudyMediaService mediaService,
        IStudyChannelStore channelStore,
        ILogger<StudyChannelDetailViewModel> logger)
    {
        _mediaService = mediaService;
        _channelStore = channelStore;
        _logger = logger;
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        string? newId = query.TryGetValue("ChannelId", out var idObj) ? idObj as string : null;
        string? newTitle = query.TryGetValue("ChannelTitle", out var titleObj) ? titleObj as string : null;

        if (string.IsNullOrWhiteSpace(newId))
        {
            return;
        }

        if (!string.Equals(_channelId, newId, StringComparison.Ordinal))
        {
            _channelId = newId.Trim();
            if (!string.IsNullOrWhiteSpace(newTitle))
            {
                ChannelTitle = newTitle.Trim();
                ChannelInitial = char.ToUpperInvariant(ChannelTitle[0]).ToString();
            }

            SelectedTab = ChannelDetailTab.Playlists;
            SelectedPlaylist = null;
            _videosNextSkip = 0;
            _hasMoreVideos = true;
            _videosInitialized = false;
            _shortsInitialized = false;

            Playlists.Clear();
            SelectedPlaylistVideos.Clear();
            Videos.Clear();
            Shorts.Clear();

            _ = LoadChannelHubAsync();
        }
    }

    [RelayCommand]
    private async Task GoBackAsync()
    {
        await Shell.Current.GoToAsync("..");
    }

    [RelayCommand]
    private Task SelectPlaylistsTabAsync()
    {
        SelectedTab = ChannelDetailTab.Playlists;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task SelectVideosTabAsync()
    {
        SelectedTab = ChannelDetailTab.Videos;
        if (!_videosInitialized)
        {
            _videosInitialized = true;
            await LoadMoreVideosAsync().ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task SelectShortsTabAsync()
    {
        SelectedTab = ChannelDetailTab.Shorts;
        if (!_shortsInitialized)
        {
            _shortsInitialized = true;
            await LoadShortsAsync().ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task SubscribeButtonAsync()
    {
        if (string.IsNullOrWhiteSpace(_channelId))
        {
            return;
        }

        if (!IsSubscribed)
        {
            await _channelStore.SubscribeChannelAsync(
                channelId: _channelId,
                displayName: ChannelTitle,
                handleOrIdentifier: ChannelHandle.StartsWith('@') ? ChannelHandle : _channelId,
                thumbnailUrl: AvatarUrl,
                notificationPreference: NotificationPreference.All).ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsSubscribed = true;
                NotificationState = NotificationPreference.All;
            }).ConfigureAwait(false);
            return;
        }

        string? action = await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = Application.Current?.Windows.FirstOrDefault()?.Page;
            return page is null
                ? null
                : await page.DisplayActionSheetAsync(
                    ChannelTitle,
                    "Cancel",
                    null,
                    "🔔 All",
                    "🔕 Personalized / Silent",
                    "✕ Unsubscribe");
        });

        if (string.IsNullOrWhiteSpace(action) || action == "Cancel")
        {
            return;
        }

        if (action == "🔔 All")
        {
            await _channelStore.UpdateNotificationPreferenceAsync(_channelId, NotificationPreference.All).ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() => NotificationState = NotificationPreference.All).ConfigureAwait(false);
            return;
        }

        if (action == "🔕 Personalized / Silent")
        {
            await _channelStore.UpdateNotificationPreferenceAsync(_channelId, NotificationPreference.Personalized).ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() => NotificationState = NotificationPreference.Personalized).ConfigureAwait(false);
            return;
        }

        if (action == "✕ Unsubscribe")
        {
            bool confirm = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var page = Application.Current?.Windows.FirstOrDefault()?.Page;
                return page is not null && await page.DisplayAlertAsync(
                    "Unsubscribe",
                    $"Unsubscribe from {ChannelTitle}?",
                    "Unsubscribe",
                    "Cancel");
            });

            if (!confirm)
            {
                return;
            }

            await _channelStore.UnsubscribeByChannelIdAsync(_channelId).ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsSubscribed = false;
                NotificationState = NotificationPreference.All;
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task OpenPlaylistAsync(StudyPlaylistItem? playlist)
    {
        if (playlist is null)
        {
            return;
        }

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            SelectedPlaylist = playlist;
            SelectedPlaylistVideos.Clear();
            foreach (var v in playlist.Videos)
            {
                SelectedPlaylistVideos.Add(v);
            }
        }).ConfigureAwait(false);

        // Fetch full playlist list if the summary capped at 30
        if (playlist.Videos.Count >= 30)
        {
            var full = await _mediaService.GetPlaylistVideosAsync(playlist.PlaylistId, 80).ConfigureAwait(false);
            if (full.Count > playlist.Videos.Count)
            {
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    SelectedPlaylistVideos.Clear();
                    foreach (var v in full)
                    {
                        SelectedPlaylistVideos.Add(v);
                    }
                }).ConfigureAwait(false);
            }
        }
    }

    [RelayCommand]
    private void CloseSelectedPlaylist()
    {
        SelectedPlaylist = null;
        SelectedPlaylistVideos.Clear();
    }

    [RelayCommand]
    private async Task PlayAllSelectedPlaylistAsync()
    {
        if (SelectedPlaylistVideos.Count == 0)
        {
            return;
        }

        await OpenVideoInPlayerAsync(SelectedPlaylistVideos[0], SelectedPlaylistVideos.Skip(1).ToList()).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task PlayPlaylistVideoAsync(StudyVideoItem? video)
    {
        if (video is null)
        {
            return;
        }

        int idx = SelectedPlaylistVideos.IndexOf(video);
        var queue = idx >= 0
            ? SelectedPlaylistVideos.Skip(idx + 1).ToList()
            : SelectedPlaylistVideos.ToList();

        await OpenVideoInPlayerAsync(video, queue).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task PlayChannelVideoAsync(StudyVideoItem? video)
    {
        if (video is null)
        {
            return;
        }

        int idx = Videos.IndexOf(video);
        var queue = idx >= 0
            ? Videos.Skip(idx + 1).Take(20).ToList()
            : [];

        await OpenVideoInPlayerAsync(video, queue).ConfigureAwait(false);
    }

    [RelayCommand]
    private Task PlayShortAsync(StudyVideoItem? shortVideo) =>
        shortVideo is null ? Task.CompletedTask : OpenVideoInPlayerAsync(shortVideo, []);

    [RelayCommand]
    private async Task LoadMoreVideosAsync()
    {
        if (_isLoadingMoreVideos || !_hasMoreVideos || string.IsNullOrWhiteSpace(_channelId))
        {
            return;
        }

        _isLoadingMoreVideos = true;
        await MainThread.InvokeOnMainThreadAsync(() => IsLoadingMoreVideos = true).ConfigureAwait(false);

        try
        {
            const int pageSize = 20;
            var batch = await _mediaService
                .GetChannelUploadsPageAsync(_channelId, _videosNextSkip, pageSize)
                .ConfigureAwait(false);

            _videosNextSkip += pageSize;
            if (batch.Count < pageSize)
            {
                _hasMoreVideos = false;
            }

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                var existing = Videos.Select(v => v.VideoId).ToHashSet(StringComparer.Ordinal);
                foreach (var item in batch)
                {
                    if (existing.Add(item.VideoId))
                    {
                        Videos.Add(item);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load channel videos page for {ChannelId}", _channelId);
        }
        finally
        {
            _isLoadingMoreVideos = false;
            await MainThread.InvokeOnMainThreadAsync(() => IsLoadingMoreVideos = false).ConfigureAwait(false);
        }
    }

    private async Task LoadChannelHubAsync()
    {
        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsLoading = true;
                StatusMessage = "Loading channel playlists & metadata...";
            }).ConfigureAwait(false);

            var headerTask = _mediaService.GetChannelDetailHeaderAsync(_channelId);
            var storedTask = _channelStore.GetChannelByChannelIdAsync(_channelId);

            await Task.WhenAll(headerTask, storedTask).ConfigureAwait(false);

            var header = await headerTask.ConfigureAwait(false);
            var stored = await storedTask.ConfigureAwait(false);

            string resolvedTitle = header?.Title ?? stored?.DisplayName ?? ChannelTitle;

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                ChannelTitle = resolvedTitle;
                ChannelInitial = string.IsNullOrWhiteSpace(resolvedTitle)
                    ? "L"
                    : char.ToUpperInvariant(resolvedTitle.Trim()[0]).ToString();
                ChannelHandle = header?.Handle ?? (stored?.Identifier ?? $"@{resolvedTitle}");
                SubscriberCountText = header?.SubscriberCountDisplay ?? "Educational Channel";
                AvatarUrl = header?.AvatarUrl ?? stored?.ThumbnailUrl;
                BannerUrl = header?.BannerUrl;

                IsSubscribed = stored is not null;
                NotificationState = stored?.NotificationPreference ?? NotificationPreference.All;
            }).ConfigureAwait(false);

            // Load Tab 1 (Playlists) immediately as priority study notes view
            var playlists = await _mediaService
                .GetChannelPlaylistsAsync(_channelId, resolvedTitle, maxPlaylists: 15)
                .ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                Playlists.Clear();
                foreach (var pl in playlists)
                {
                    Playlists.Add(pl);
                }

                StatusMessage = Playlists.Count > 0
                    ? $"{Playlists.Count} playlist(s) ready"
                    : "No public playlists found — check Videos tab for chronological lectures.";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load channel detail hub for {ChannelId}", _channelId);
            await MainThread.InvokeOnMainThreadAsync(() =>
                StatusMessage = $"Could not load full channel details: {ex.Message}").ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsLoading = false).ConfigureAwait(false);
        }
    }

    private async Task LoadShortsAsync()
    {
        try
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsLoading = true).ConfigureAwait(false);
            var shorts = await _mediaService.GetChannelShortsAsync(_channelId, maxShorts: 20).ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                Shorts.Clear();
                foreach (var s in shorts)
                {
                    Shorts.Add(s);
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load channel Shorts for {ChannelId}", _channelId);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsLoading = false).ConfigureAwait(false);
        }
    }

    private static Task OpenVideoInPlayerAsync(StudyVideoItem video, IReadOnlyList<StudyVideoItem> queue)
    {
        var parameters = new Dictionary<string, object>
        {
            { "Video", video }
        };

        if (queue.Count > 0)
        {
            parameters["Queue"] = queue;
        }

        return MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.GoToAsync(nameof(StudyPlayerPage), parameters));
    }
}
