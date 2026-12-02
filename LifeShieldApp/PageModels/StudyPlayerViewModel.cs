using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LifeShieldApp.Models;
using LifeShieldApp.Services;
using LifeShieldApp.Pages;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// ViewModel for the dedicated Cinema Player page: 16:9 native playback, quality/speed switching
/// with position preservation, double-tap +/-10s seek, audio-only lock-screen mode, and continuous auto-play.
/// </summary>
public sealed partial class StudyPlayerViewModel : ObservableObject, IQueryAttributable, IDisposable
{
    private readonly IStudyMediaService _mediaService;
    private readonly IStudyChannelStore _channelStore;
    private readonly IStudyBookmarkService _bookmarkService;
    private readonly IBackgroundAudioPolicyService _audioPolicyService;
    private readonly ILocalMediaStreamProxy _streamProxy;
    private readonly ILogger<StudyPlayerViewModel> _logger;

    private ResolvedMediaOptions? _activeMediaOptions;
    private TimeSpan? _pendingSeekPosition;
    private CancellationTokenSource? _streamCts;
    private CancellationTokenSource? _hudCts;
    private CancellationTokenSource? _controlsAutoHideCts;
    private readonly HashSet<string> _triedFallbackUrls = new(StringComparer.OrdinalIgnoreCase);
    private int _prematureEofRecoveryAttempts;
    private int _queueNextSkip;
    private bool _hasMoreQueueVideos = true;
    private bool _isLoadingMoreQueue;
    private string? _queueChannelId;
    private bool _isUserScrubbing;
    private string? _activePlayingUrl;

    public ObservableCollection<StreamQualityOption> AvailableQualities { get; } = [];
    public ObservableCollection<StudyVideoItem> UpNextQueue { get; } = [];
    public IReadOnlyList<string> SpeedOptions { get; } = new[] { "0.5x", "0.75x", "1.0x", "1.25x", "1.5x", "2.0x" };

    public Action? OnMediaSourcesPrepared { get; set; }
    public Action? RequestPlay { get; set; }
    public Action? RequestPause { get; set; }
    public Action? RequestStop { get; set; }
    public Func<TimeSpan>? GetCurrentPlaybackPosition { get; set; }
    public Func<TimeSpan, Task>? RequestAbsoluteSeekAsync { get; set; }
    public Func<TimeSpan, Task>? RequestCompanionSeekAsync { get; set; }

    [ObservableProperty]
    public partial StudyVideoItem? CurrentVideo { get; set; }

    [ObservableProperty]
    public partial MediaSource? CurrentMediaSource { get; set; }

    [ObservableProperty]
    public partial MediaSource? CompanionAudioSource { get; set; }

    [ObservableProperty]
    public partial bool AreControlsVisible { get; set; } = true;

    [ObservableProperty]
    public partial StreamQualityOption? SelectedQuality { get; set; }

    [ObservableProperty]
    public partial string NowPlayingTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NowPlayingArtist { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? NowPlayingArtworkUrl { get; set; }

    [ObservableProperty]
    public partial string ActiveStreamQuality { get; set; } = "Loading stream...";

    [ObservableProperty]
    public partial double PlaybackSpeed { get; set; } = 1.0;

    [ObservableProperty]
    public partial string SelectedSpeedLabel { get; set; } = "1.0x";

    partial void OnSelectedQualityChanged(StreamQualityOption? value)
    {
        if (value is null ||
            CurrentVideo is null ||
            string.IsNullOrWhiteSpace(value.StreamUrl) ||
            string.Equals(value.StreamUrl, _activePlayingUrl, StringComparison.Ordinal))
        {
            return;
        }

        ApplyQualityOption(value, preservePosition: true, CurrentVideo);
    }

    partial void OnSelectedSpeedLabelChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        string cleaned = value.TrimEnd('x', 'X');
        if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            parsed is >= 0.5 and <= 2.5)
        {
            PlaybackSpeed = parsed;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumePercentageDisplay))]
    public partial double Volume { get; set; } = 1.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseButtonText))]
    public partial bool IsPlaying { get; set; }

    [ObservableProperty]
    public partial double SliderPositionSeconds { get; set; }

    [ObservableProperty]
    public partial double SliderDurationSeconds { get; set; } = 1.0;

    [ObservableProperty]
    public partial string PositionDisplay { get; set; } = "00:00";

    [ObservableProperty]
    public partial string DurationDisplay { get; set; } = "00:00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeepScreenOn))]
    [NotifyPropertyChangedFor(nameof(IsVideoVisible))]
    [NotifyPropertyChangedFor(nameof(AudioModeButtonText))]
    public partial bool IsAudioOnlyMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading))]
    public partial bool IsResolvingStream { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoading))]
    public partial bool IsBuffering { get; set; }

    [ObservableProperty]
    public partial bool IsThumbnailOverlayVisible { get; set; }

    public bool IsLoading
    {
        get => IsResolvingStream || IsBuffering;
        set
        {
            IsResolvingStream = value;
            IsBuffering = value;
        }
    }

    public string PlayPauseButtonText => IsPlaying ? "⏸" : "▶";

    public string VolumePercentageDisplay => $"{Math.Round(Volume * 100):0}%";

    public string? ErrorMessage
    {
        get => ErrorBanner;
        set => ErrorBanner = value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BookmarkButtonText))]
    public partial bool IsBookmarked { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscribeButtonText))]
    [NotifyPropertyChangedFor(nameof(SubscribeButtonBackgroundColor))]
    public partial bool IsSubscribed { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscribeButtonText))]
    public partial NotificationPreference NotificationState { get; set; } = NotificationPreference.All;

    [ObservableProperty]
    public partial string SeekOverlayText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSeekOverlayVisible { get; set; }

    [ObservableProperty]
    public partial bool IsBookmarkModalVisible { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BookmarkTimestampPreview))]
    public partial string BookmarkHoursText { get; set; } = "00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BookmarkTimestampPreview))]
    public partial string BookmarkMinutesText { get; set; } = "00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BookmarkTimestampPreview))]
    public partial string BookmarkSecondsText { get; set; } = "00";

    [ObservableProperty]
    public partial string BookmarkLabelText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? BookmarkToastText { get; set; }

    public string BookmarkTimestampPreview =>
        LifeShieldApp.Data.StudyTimestampBookmark.FormatTimestamp(ParseBookmarkModalTimestamp());

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorBanner { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorBanner);

    public bool KeepScreenOn => CurrentMediaSource is not null && !IsAudioOnlyMode;

    public bool IsVideoVisible => !IsAudioOnlyMode;

    public string AudioModeButtonText => IsAudioOnlyMode ? "Audio Mode: ON" : "Audio-Only";

    public string BookmarkButtonText => IsBookmarked ? "★ Bookmarked" : "★ Bookmark";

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

    public string ChannelInitial => string.IsNullOrWhiteSpace(NowPlayingArtist)
        ? "L"
        : char.ToUpperInvariant(NowPlayingArtist.Trim()[0]).ToString();

    public StudyPlayerViewModel(
        IStudyMediaService mediaService,
        IStudyChannelStore channelStore,
        IStudyBookmarkService bookmarkService,
        IBackgroundAudioPolicyService audioPolicyService,
        ILocalMediaStreamProxy streamProxy,
        ILogger<StudyPlayerViewModel> logger)
    {
        _mediaService = mediaService;
        _channelStore = channelStore;
        _bookmarkService = bookmarkService;
        _audioPolicyService = audioPolicyService;
        _streamProxy = streamProxy;
        _logger = logger;
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("Queue", out var queueObj) && queueObj is IEnumerable<StudyVideoItem> queueItems)
        {
            var itemsCopy = queueItems.ToList();
            void ApplyQueue()
            {
                UpNextQueue.Clear();
                foreach (var item in itemsCopy)
                {
                    UpNextQueue.Add(item);
                }
            }

            if (MainThread.IsMainThread)
            {
                ApplyQueue();
            }
            else
            {
                MainThread.BeginInvokeOnMainThread(ApplyQueue);
            }
        }

        TimeSpan? initialSeek = null;
        if (query.TryGetValue("StartTimestampSeconds", out var tsObj) && tsObj is not null)
        {
            try
            {
                double startSec = Convert.ToDouble(tsObj, CultureInfo.InvariantCulture);
                if (startSec > 0)
                {
                    initialSeek = TimeSpan.FromSeconds(startSec);
                }
            }
            catch
            {
                // Ignore invalid timestamp navigation parameter.
            }
        }

        if (query.TryGetValue("Video", out var videoObj) && videoObj is StudyVideoItem video)
        {
            if (query.TryGetValue("LocalFilePath", out var localPathObj) &&
                localPathObj is string localPath &&
                !string.IsNullOrWhiteSpace(localPath))
            {
                bool offlineAudio = query.TryGetValue("IsOfflineAudio", out var audioObj) && audioObj is true;
                string? qualityLabel = query.TryGetValue("LocalQualityLabel", out var labelObj) ? labelObj as string : null;
                _ = LoadOfflineFileAsync(video, localPath, offlineAudio, qualityLabel, initialSeek);
                return;
            }

            if (query.TryGetValue("DirectStreamUrl", out var directUrlObj) &&
                directUrlObj is string directUrl &&
                !string.IsNullOrWhiteSpace(directUrl))
            {
                IsAudioOnlyMode = false;
                _ = LoadDirectStreamAsync(video, directUrl, initialSeek);
                return;
            }

            // Strictly default to full Muxed Video+Audio playback on launch (never auto-select Audio-Only).
            IsAudioOnlyMode = false;
            _ = LoadAndPlayVideoAsync(video, initialSeek);
            return;
        }

        if (query.TryGetValue("VideoId", out var idObj) && idObj is string videoId && !string.IsNullOrWhiteSpace(videoId))
        {
            IsAudioOnlyMode = false;
            _ = LoadVideoByIdAsync(videoId, initialSeek);
        }
    }

    public TimeSpan? ConsumePendingSeekPosition()
    {
        var pos = _pendingSeekPosition;
        _pendingSeekPosition = null;
        return pos;
    }

    [RelayCommand]
    private async Task GoBackAsync()
    {
        MainThread.BeginInvokeOnMainThread(() => RequestStop?.Invoke());
        _audioPolicyService.SetPlaybackActive(false);
        await SaveCurrentWatchProgressAsync().ConfigureAwait(false);
        await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync("..");
            }
        });
    }

    [RelayCommand]
    private async Task DownloadLectureAsync()
    {
        if (CurrentVideo is null)
        {
            return;
        }

        string? choice = await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = Application.Current?.Windows.FirstOrDefault()?.Page;
            return page is null
                ? null
                : await page.DisplayActionSheetAsync(
                    "Download Lecture",
                    "Cancel",
                    null,
                    "Download Video",
                    "Download Audio");
        });

        if (choice is not ("Download Video" or "Download Audio"))
        {
            return;
        }

        var mediaType = choice == "Download Audio" ? DownloadMediaType.Audio : DownloadMediaType.Video;
        await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.GoToAsync(
                nameof(StudyDownloadQualityPage),
                new Dictionary<string, object>
                {
                    { "Video", CurrentVideo },
                    { "MediaType", mediaType }
                })).ConfigureAwait(false);
    }

    private async Task LoadOfflineFileAsync(
        StudyVideoItem video,
        string localFilePath,
        bool isAudioOnly,
        string? qualityLabel,
        TimeSpan? initialSeek = null)
    {
        CancelStreamResolution();
        _pendingSeekPosition = initialSeek;
        await _audioPolicyService.EnsurePolicyConfiguredAsync().ConfigureAwait(false);
        bool bookmarked = await _bookmarkService.HasBookmarksForVideoAsync(video.VideoId).ConfigureAwait(false)
            || await _channelStore.IsBookmarkedAsync(video.VideoId).ConfigureAwait(false);

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            IsResolvingStream = false;
            IsBuffering = false;
            IsThumbnailOverlayVisible = false;
            ErrorBanner = null;
            CurrentVideo = video;
            IsBookmarked = bookmarked;
            IsAudioOnlyMode = isAudioOnly;
            NowPlayingTitle = video.Title;
            NowPlayingArtist = video.ChannelName;
            OnPropertyChanged(nameof(ChannelInitial));
            NowPlayingArtworkUrl = video.ThumbnailUrl;
            AvailableQualities.Clear();
            ActiveStreamQuality = string.IsNullOrWhiteSpace(qualityLabel)
                ? "Offline Vault / Local Playback"
                : $"Offline • {qualityLabel}";
            CurrentMediaSource = MediaSource.FromFile(localFilePath);
            CompanionAudioSource = null;
            OnMediaSourcesPrepared?.Invoke();
            OnPropertyChanged(nameof(KeepScreenOn));
            _audioPolicyService.SetPlaybackActive(true, video);
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private void SelectQuality(StreamQualityOption? option)
    {
        if (option is null || CurrentVideo is null)
        {
            return;
        }

        if (SelectedQuality?.Id == option.Id && SelectedQuality.StreamUrl == option.StreamUrl)
        {
            return;
        }

        ApplyQualityOption(option, preservePosition: true, CurrentVideo);
    }

    [RelayCommand]
    private void SetPlaybackSpeed(string? speedText)
    {
        if (double.TryParse(speedText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            parsed is >= 0.5 and <= 2.5)
        {
            PlaybackSpeed = parsed;
            SelectedSpeedLabel = $"{parsed:0.##}x".Replace("1x", "1.0x").Replace("2x", "2.0x");
        }
    }

    [RelayCommand]
    private async Task ToggleAudioOnlyModeAsync()
    {
        IsAudioOnlyMode = !IsAudioOnlyMode;
        OnPropertyChanged(nameof(KeepScreenOn));

        if (CurrentVideo is null)
        {
            return;
        }

        if (_activeMediaOptions is null || _activeMediaOptions.Video.VideoId != CurrentVideo.VideoId)
        {
            await LoadAndPlayVideoAsync(CurrentVideo).ConfigureAwait(false);
            return;
        }

        var targetOption = IsAudioOnlyMode
            ? _activeMediaOptions.DefaultAudioQuality ?? _activeMediaOptions.DefaultVideoQuality
            : _activeMediaOptions.DefaultVideoQuality ?? _activeMediaOptions.DefaultAudioQuality;

        if (targetOption is null)
        {
            return;
        }

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            PopulateAvailableQualities(_activeMediaOptions, IsAudioOnlyMode);
            ApplyQualityOption(targetOption, preservePosition: true, CurrentVideo);
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private void ToggleBookmark()
    {
        OpenBookmarkModal();
    }

    [RelayCommand]
    private void OpenBookmarkModal()
    {
        if (CurrentVideo is null)
        {
            return;
        }

        TimeSpan current = GetCurrentPlaybackPosition?.Invoke() ?? TimeSpan.FromSeconds(SliderPositionSeconds);
        SetBookmarkModalFields(current);
        BookmarkLabelText = string.Empty;
        BookmarkToastText = null;
        IsBookmarkModalVisible = true;
    }

    [RelayCommand]
    private void CloseBookmarkModal()
    {
        IsBookmarkModalVisible = false;
    }

    [RelayCommand]
    private void ResetBookmarkToCurrent()
    {
        TimeSpan current = GetCurrentPlaybackPosition?.Invoke() ?? TimeSpan.FromSeconds(SliderPositionSeconds);
        SetBookmarkModalFields(current);
    }

    [RelayCommand]
    private void AddBookmarkOffset(string? offsetSecondsText)
    {
        if (!double.TryParse(offsetSecondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out double deltaSec))
        {
            return;
        }

        TimeSpan current = ParseBookmarkModalTimestamp();
        TimeSpan updated = current + TimeSpan.FromSeconds(deltaSec);
        if (updated < TimeSpan.Zero)
        {
            updated = TimeSpan.Zero;
        }

        if (CurrentVideo?.Duration is { TotalSeconds: > 0 } maxDur && updated > maxDur)
        {
            updated = maxDur;
        }

        SetBookmarkModalFields(updated);
    }

    [RelayCommand]
    private async Task ConfirmSaveBookmarkAsync()
    {
        if (CurrentVideo is null)
        {
            return;
        }

        TimeSpan chosenTimestamp = ParseBookmarkModalTimestamp();
        await _bookmarkService
            .SaveBookmarkAsync(CurrentVideo, chosenTimestamp, BookmarkLabelText)
            .ConfigureAwait(false);

        if (!await _channelStore.IsBookmarkedAsync(CurrentVideo.VideoId).ConfigureAwait(false))
        {
            await _channelStore.ToggleBookmarkAsync(CurrentVideo).ConfigureAwait(false);
        }

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            IsBookmarked = true;
            IsBookmarkModalVisible = false;
            BookmarkToastText = $"Bookmarked at {LifeShieldApp.Data.StudyTimestampBookmark.FormatTimestamp(chosenTimestamp)}";
        });
    }

    private void SetBookmarkModalFields(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero)
        {
            ts = TimeSpan.Zero;
        }

        BookmarkHoursText = ((int)ts.TotalHours).ToString("D2", CultureInfo.InvariantCulture);
        BookmarkMinutesText = ts.Minutes.ToString("D2", CultureInfo.InvariantCulture);
        BookmarkSecondsText = ts.Seconds.ToString("D2", CultureInfo.InvariantCulture);
    }

    private TimeSpan ParseBookmarkModalTimestamp()
    {
        int.TryParse(BookmarkHoursText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h);
        int.TryParse(BookmarkMinutesText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int m);
        int.TryParse(BookmarkSecondsText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s);

        h = Math.Clamp(h, 0, 99);
        m = Math.Clamp(m, 0, 59);
        s = Math.Clamp(s, 0, 59);
        return new TimeSpan(h, m, s);
    }

    [RelayCommand]
    private async Task SubscribeButtonAsync()
    {
        if (CurrentVideo is null)
        {
            return;
        }

        string channelKey = string.IsNullOrWhiteSpace(CurrentVideo.ChannelId)
            ? CurrentVideo.ChannelName
            : CurrentVideo.ChannelId;
        if (string.IsNullOrWhiteSpace(channelKey))
        {
            return;
        }

        if (!IsSubscribed)
        {
            await _channelStore.SubscribeChannelAsync(
                channelId: channelKey,
                displayName: CurrentVideo.ChannelName,
                handleOrIdentifier: channelKey,
                thumbnailUrl: null,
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
                    CurrentVideo.ChannelName,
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
            await _channelStore.UpdateNotificationPreferenceAsync(channelKey, NotificationPreference.All).ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() => NotificationState = NotificationPreference.All).ConfigureAwait(false);
            return;
        }

        if (action == "🔕 Personalized / Silent")
        {
            await _channelStore.UpdateNotificationPreferenceAsync(channelKey, NotificationPreference.Personalized).ConfigureAwait(false);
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
                    $"Unsubscribe from {CurrentVideo.ChannelName}?",
                    "Unsubscribe",
                    "Cancel");
            });

            if (!confirm)
            {
                return;
            }

            await _channelStore.UnsubscribeByChannelIdAsync(channelKey).ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsSubscribed = false;
                NotificationState = NotificationPreference.All;
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task OpenChannelDetailAsync()
    {
        if (CurrentVideo is null || string.IsNullOrWhiteSpace(CurrentVideo.ChannelId))
        {
            return;
        }

        await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.GoToAsync(
                nameof(StudyChannelDetailPage),
                new Dictionary<string, object>
                {
                    { "ChannelId", CurrentVideo.ChannelId },
                    { "ChannelTitle", CurrentVideo.ChannelName }
                })).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task LoadMoreQueueVideosAsync()
    {
        if (_isLoadingMoreQueue || !_hasMoreQueueVideos || CurrentVideo is null)
        {
            return;
        }

        string? channelId = _queueChannelId ?? CurrentVideo.ChannelId;
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return;
        }

        _isLoadingMoreQueue = true;
        try
        {
            const int pageSize = 10;
            var batch = await _mediaService
                .GetChannelUploadsPageAsync(channelId, _queueNextSkip, pageSize)
                .ConfigureAwait(false);

            _queueNextSkip += pageSize;
            if (batch.Count < pageSize)
            {
                _hasMoreQueueVideos = false;
            }

            if (batch.Count == 0)
            {
                return;
            }

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                var existingIds = UpNextQueue
                    .Select(v => v.VideoId)
                    .ToHashSet(StringComparer.Ordinal);
                existingIds.Add(CurrentVideo.VideoId);

                foreach (var item in batch)
                {
                    if (existingIds.Add(item.VideoId))
                    {
                        UpNextQueue.Add(item);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Up Next queue pagination failed.");
        }
        finally
        {
            _isLoadingMoreQueue = false;
        }
    }

    public async Task RefreshSubscriptionStateAsync()
    {
        if (CurrentVideo is null)
        {
            return;
        }

        string key = string.IsNullOrWhiteSpace(CurrentVideo.ChannelId)
            ? CurrentVideo.ChannelName
            : CurrentVideo.ChannelId;

        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        try
        {
            var stored = await _channelStore.GetChannelByChannelIdAsync(key).ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsSubscribed = stored is not null;
                NotificationState = stored?.NotificationPreference ?? NotificationPreference.All;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to refresh channel subscription state.");
        }
    }

    [RelayCommand]
    private async Task SeekBackwardAsync() => await SeekRelativeSecondsAsync(-10).ConfigureAwait(false);

    [RelayCommand]
    private async Task SeekForwardAsync() => await SeekRelativeSecondsAsync(10).ConfigureAwait(false);

    [RelayCommand]
    private async Task PlayNextInQueueAsync()
    {
        await SaveCurrentWatchProgressAsync().ConfigureAwait(false);

        StudyVideoItem? next = null;
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            if (UpNextQueue.Count == 0)
            {
                return;
            }

            next = UpNextQueue[0];
            UpNextQueue.RemoveAt(0);
        }).ConfigureAwait(false);

        if (next is null)
        {
            _audioPolicyService.SetPlaybackActive(false);
            return;
        }

        await LoadAndPlayVideoAsync(next).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task PlayQueuedVideoAsync(StudyVideoItem? queuedVideo)
    {
        if (queuedVideo is null)
        {
            return;
        }

        await SaveCurrentWatchProgressAsync().ConfigureAwait(false);

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            int idx = UpNextQueue.IndexOf(queuedVideo);
            if (idx >= 0)
            {
                for (int i = 0; i <= idx; i++)
                {
                    UpNextQueue.RemoveAt(0);
                }
            }
        }).ConfigureAwait(false);

        await LoadAndPlayVideoAsync(queuedVideo).ConfigureAwait(false);
    }

    [RelayCommand]
    private void DismissError() => ErrorBanner = null;

    [RelayCommand]
    private void PlayPause()
    {
        if (IsPlaying)
        {
            RequestPause?.Invoke();
        }
        else
        {
            RequestPlay?.Invoke();
        }
        ShowControlsAndResetAutoHideTimer();
    }

    [RelayCommand]
    private void ToggleControlsVisibility()
    {
        if (AreControlsVisible && IsPlaying && !IsAudioOnlyMode)
        {
            CancelAutoHideTimer();
            AreControlsVisible = false;
        }
        else
        {
            ShowControlsAndResetAutoHideTimer();
        }
    }

    public void ShowControlsAndResetAutoHideTimer()
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            AreControlsVisible = true;
            CancelAutoHideTimer();

            if (!IsPlaying || IsAudioOnlyMode || _isUserScrubbing)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            _controlsAutoHideCts = cts;
            _ = AutoHideControlsAfterDelayAsync(cts.Token);
        });
    }

    private async Task AutoHideControlsAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3.5), ct).ConfigureAwait(false);
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (!ct.IsCancellationRequested && IsPlaying && !_isUserScrubbing && !IsAudioOnlyMode)
                {
                    AreControlsVisible = false;
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by user interaction
        }
    }

    private void CancelAutoHideTimer()
    {
        var old = Interlocked.Exchange(ref _controlsAutoHideCts, null);
        old?.Cancel();
        old?.Dispose();
    }

    public void BeginScrubbing()
    {
        _isUserScrubbing = true;
        CancelAutoHideTimer();
        AreControlsVisible = true;
    }

    public async Task EndScrubbingAsync(double targetSeconds)
    {
        _isUserScrubbing = false;
        double clamped = Math.Clamp(targetSeconds, 0, SliderDurationSeconds);
        PositionDisplay = MediaFormatters.FormatTime(TimeSpan.FromSeconds(clamped));

        if (RequestAbsoluteSeekAsync is not null)
        {
            try
            {
                await RequestAbsoluteSeekAsync(TimeSpan.FromSeconds(clamped));
                if (CompanionAudioSource is not null && RequestCompanionSeekAsync is not null)
                {
                    await RequestCompanionSeekAsync(TimeSpan.FromSeconds(clamped));
                }
            }
            catch
            {
                // Ignore transient seek interrupts.
            }
        }

        ShowControlsAndResetAutoHideTimer();
    }

    public void NotifyPositionChanged(TimeSpan position, TimeSpan duration)
    {
        if (duration.TotalSeconds > 0 && Math.Abs(SliderDurationSeconds - duration.TotalSeconds) > 0.5)
        {
            SliderDurationSeconds = duration.TotalSeconds;
            DurationDisplay = MediaFormatters.FormatTime(duration);
        }

        if (_isUserScrubbing)
        {
            return;
        }

        double posSec = Math.Clamp(position.TotalSeconds, 0, SliderDurationSeconds);
        SliderPositionSeconds = posSec;
        PositionDisplay = MediaFormatters.FormatTime(position);

        if (!IsAudioOnlyMode && position > TimeSpan.FromMilliseconds(50))
        {
            IsThumbnailOverlayVisible = false;
            IsBuffering = false;
            IsResolvingStream = false;
        }
    }

    public void NotifyMediaOpened(TimeSpan mediaDuration = default)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsResolvingStream = false;
            IsBuffering = false;
            IsThumbnailOverlayVisible = false;
            ErrorBanner = null;
            IsPlaying = true;
            if (mediaDuration.TotalSeconds > 0)
            {
                SliderDurationSeconds = mediaDuration.TotalSeconds;
                DurationDisplay = MediaFormatters.FormatTime(mediaDuration);
            }
            ShowControlsAndResetAutoHideTimer();
        });
    }

    public void NotifyMediaStateChanged(MediaElementState newState)
    {
        bool buffering = newState is MediaElementState.Buffering or MediaElementState.Opening;
        bool playing = newState == MediaElementState.Playing;
        bool active = buffering || playing;
        _audioPolicyService.SetPlaybackActive(active, CurrentVideo);

        MainThread.BeginInvokeOnMainThread(() =>
        {
            IsBuffering = buffering;
            IsPlaying = playing;
            if (playing)
            {
                IsResolvingStream = false;
                IsThumbnailOverlayVisible = false;
                ErrorBanner = null;
                ShowControlsAndResetAutoHideTimer();
            }
            else if (newState == MediaElementState.Paused)
            {
                CancelAutoHideTimer();
                AreControlsVisible = true;
            }
        });
    }

    public async Task HandlePrematureEofAsync(TimeSpan lastPosition)
    {
        if (CurrentVideo is null)
        {
            return;
        }

        _logger.LogInformation(
            "Intercepted premature MediaEnded at {Position}s for {VideoId}; recovering stream instead of skipping.",
            lastPosition.TotalSeconds,
            CurrentVideo.VideoId);

        if (lastPosition > TimeSpan.FromSeconds(1))
        {
            _pendingSeekPosition = lastPosition;
        }

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            var currentOption = SelectedQuality;
            _activePlayingUrl = null;
            CurrentMediaSource = null;
            CompanionAudioSource = null;

            if (currentOption is not null && _prematureEofRecoveryAttempts < 1)
            {
                _prematureEofRecoveryAttempts++;
                ApplyQualityOption(currentOption, preservePosition: false, CurrentVideo);
                return;
            }

            if (!string.IsNullOrWhiteSpace(currentOption?.StreamUrl))
            {
                _triedFallbackUrls.Add(currentOption.StreamUrl);
            }

            var fallback = FindNextProgressiveMp4Fallback();
            if (fallback is not null)
            {
                ApplyQualityOption(fallback, preservePosition: false, CurrentVideo);
                return;
            }

            _audioPolicyService.SetPlaybackActive(false);
            IsBuffering = false;
            IsPlaying = false;
            ErrorBanner = "Stream interrupted by network throttling. Tap Retry to resume.";
        });
    }

    public void NotifyMediaFailed(string? errorMessage)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            // Clear stale source and try the next progressive MP4 fallback before failing.
            if (!string.IsNullOrWhiteSpace(SelectedQuality?.StreamUrl))
            {
                _triedFallbackUrls.Add(SelectedQuality.StreamUrl);
            }

            CurrentMediaSource = null;

            var fallback = FindNextProgressiveMp4Fallback();
            if (fallback is not null && CurrentVideo is not null)
            {
                _logger.LogInformation("Stream failed ({Error}); auto-retrying progressive fallback {Label}", errorMessage, fallback.Label);
                ErrorBanner = null;
                ApplyQualityOption(fallback, preservePosition: false, CurrentVideo);
                return;
            }

            _audioPolicyService.SetPlaybackActive(false);
            IsBuffering = false;
            IsResolvingStream = false;
            IsPlaying = false;
            IsThumbnailOverlayVisible = false;
            ErrorBanner = string.IsNullOrWhiteSpace(errorMessage)
                ? "Native media playback interrupted."
                : $"Playback error: {errorMessage}";
        });
    }

    private StreamQualityOption? FindNextProgressiveMp4Fallback()
    {
        if (_activeMediaOptions is null)
        {
            return null;
        }

        return _activeMediaOptions.VideoQualities
            .Where(q => !string.IsNullOrWhiteSpace(q.StreamUrl) &&
                        !q.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) &&
                        !_triedFallbackUrls.Contains(q.StreamUrl))
            .OrderByDescending(q => q.ContainerName.Equals("mp4", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(q => q.HasAudio)
            .ThenByDescending(q => q.MaxHeight)
            .FirstOrDefault()
            ?? _activeMediaOptions.AudioQualities
                .FirstOrDefault(q => !string.IsNullOrWhiteSpace(q.StreamUrl) &&
                                     !q.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) &&
                                     !_triedFallbackUrls.Contains(q.StreamUrl));
    }

    public async Task SaveCurrentWatchProgressAsync()
    {
        if (CurrentVideo is null || GetCurrentPlaybackPosition is null)
        {
            return;
        }

        try
        {
            double posSeconds = GetCurrentPlaybackPosition().TotalSeconds;
            await _channelStore.RecordWatchProgressAsync(CurrentVideo, posSeconds).ConfigureAwait(false);
        }
        catch
        {
            // Non-critical watch history save.
        }
    }

    private async Task LoadDirectStreamAsync(StudyVideoItem video, string directUrl, TimeSpan? initialSeek = null)
    {
        CancelStreamResolution();
        _pendingSeekPosition = initialSeek;
        await _audioPolicyService.EnsurePolicyConfiguredAsync().ConfigureAwait(false);

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            IsResolvingStream = false;
            IsBuffering = true;
            IsThumbnailOverlayVisible = false;
            ErrorBanner = null;
            CurrentVideo = video;
            NowPlayingTitle = video.Title;
            NowPlayingArtist = video.ChannelName;
            OnPropertyChanged(nameof(ChannelInitial));
            NowPlayingArtworkUrl = video.ThumbnailUrl;
            AvailableQualities.Clear();
            ActiveStreamQuality = "Web Stream • Native Direct Playback";
            string proxied = _streamProxy.RegisterStream(directUrl, string.Empty);
            CurrentMediaSource = Uri.TryCreate(proxied, UriKind.Absolute, out var uri)
                ? MediaSource.FromUri(uri)
                : MediaSource.FromUri(proxied);
            CompanionAudioSource = null;
            OnMediaSourcesPrepared?.Invoke();
            OnPropertyChanged(nameof(KeepScreenOn));
            _audioPolicyService.SetPlaybackActive(true, video);
        }).ConfigureAwait(false);
    }

    private async Task LoadVideoByIdAsync(string videoId, TimeSpan? initialSeek = null)
    {
        var item = await _mediaService.GetVideoDetailsAsync(videoId).ConfigureAwait(false);
        if (item is not null)
        {
            await LoadAndPlayVideoAsync(item, initialSeek).ConfigureAwait(false);
        }
    }

    private async Task LoadAndPlayVideoAsync(StudyVideoItem video, TimeSpan? initialSeek = null)
    {
        CancelStreamResolution();
        var cts = new CancellationTokenSource();
        _streamCts = cts;
        _pendingSeekPosition = initialSeek;
        _triedFallbackUrls.Clear();
        _prematureEofRecoveryAttempts = 0;

        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsResolvingStream = true;
                IsBuffering = true;
                IsThumbnailOverlayVisible = true;
                ErrorBanner = null;
                CurrentVideo = video;
                NowPlayingTitle = video.Title;
                NowPlayingArtist = video.ChannelName;
                OnPropertyChanged(nameof(ChannelInitial));
                NowPlayingArtworkUrl = video.ThumbnailUrl;
                ActiveStreamQuality = "Resolving native muxed HD stream...";
                AvailableQualities.Clear();
            }).ConfigureAwait(false);

            await _audioPolicyService.EnsurePolicyConfiguredAsync(cts.Token).ConfigureAwait(false);
            bool bookmarked = await _channelStore.IsBookmarkedAsync(video.VideoId, cts.Token).ConfigureAwait(false);
            var storedChannel = string.IsNullOrWhiteSpace(video.ChannelId)
                ? null
                : await _channelStore.GetChannelByChannelIdAsync(video.ChannelId, cts.Token).ConfigureAwait(false);

            if (!string.Equals(_queueChannelId, video.ChannelId, StringComparison.Ordinal))
            {
                _queueChannelId = video.ChannelId;
                _queueNextSkip = 0;
                _hasMoreQueueVideos = true;
            }

            if (UpNextQueue.Count == 0 && !string.IsNullOrWhiteSpace(video.ChannelId))
            {
                _ = LoadMoreQueueVideosAsync();
            }

            var options = await _mediaService
                .ResolveStreamOptionsAsync(video, cts.Token)
                .ConfigureAwait(false);

                if (!options.Success)
                {
                    await MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        IsBuffering = false;
                        IsBookmarked = bookmarked;
                        IsSubscribed = storedChannel is not null;
                        NotificationState = storedChannel?.NotificationPreference ?? NotificationPreference.All;
                        ErrorBanner = options.ErrorMessage ?? "Stream unavailable for this video.";
                        ActiveStreamQuality = "Stream unavailable";
                    }).ConfigureAwait(false);
                    return;
                }

                _activeMediaOptions = options;
                // Prefer native muxed Video+Audio stream, falling back seamlessly to adaptive HD/HLS/audio without aborting playback.
                var initialOption = IsAudioOnlyMode
                    ? options.DefaultAudioQuality ?? options.AudioQualities.FirstOrDefault() ?? options.DefaultVideoQuality
                    : options.DefaultVideoQuality ?? options.VideoQualities.FirstOrDefault() ?? options.DefaultAudioQuality ?? options.AudioQualities.FirstOrDefault();

                if (initialOption is null)
                {
                    await MainThread.InvokeOnMainThreadAsync(() =>
                    {
                        IsBuffering = false;
                        IsThumbnailOverlayVisible = false;
                        IsBookmarked = bookmarked;
                        IsSubscribed = storedChannel is not null;
                        NotificationState = storedChannel?.NotificationPreference ?? NotificationPreference.All;
                        ErrorBanner = "This lecture stream could not be resolved right now.";
                    }).ConfigureAwait(false);
                    return;
                }

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsBookmarked = bookmarked;
                IsSubscribed = storedChannel is not null;
                NotificationState = storedChannel?.NotificationPreference ?? NotificationPreference.All;
                PopulateAvailableQualities(options, IsAudioOnlyMode);
                ApplyQualityOption(initialOption, preservePosition: false, video);
            }).ConfigureAwait(false);

            await _channelStore.RecordWatchProgressAsync(video, 0, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another video selection.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load video {VideoId}", video.VideoId);
            await MainThread.InvokeOnMainThreadAsync(() => ErrorBanner = $"Playback failed: {ex.Message}").ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsResolvingStream = false).ConfigureAwait(false);
        }
    }

    private async Task SeekRelativeSecondsAsync(int deltaSeconds)
    {
        if (GetCurrentPlaybackPosition is null || RequestAbsoluteSeekAsync is null)
        {
            return;
        }

        var current = GetCurrentPlaybackPosition();
        var target = current + TimeSpan.FromSeconds(deltaSeconds);
        if (target < TimeSpan.Zero)
        {
            target = TimeSpan.Zero;
        }

        if (CurrentVideo?.Duration is { } maxDuration && target > maxDuration)
        {
            target = maxDuration;
        }

        await RequestAbsoluteSeekAsync(target).ConfigureAwait(false);
        if (CompanionAudioSource is not null && RequestCompanionSeekAsync is not null)
        {
            await RequestCompanionSeekAsync(target).ConfigureAwait(false);
        }
        ShowSeekHud(deltaSeconds < 0 ? $"{deltaSeconds}s" : $"+{deltaSeconds}s");
        ShowControlsAndResetAutoHideTimer();
    }

    private void ShowSeekHud(string text)
    {
        var oldCts = Interlocked.Exchange(ref _hudCts, new CancellationTokenSource());
        oldCts?.Cancel();
        oldCts?.Dispose();

        var token = _hudCts!.Token;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            SeekOverlayText = text;
            IsSeekOverlayVisible = true;
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(750, token).ConfigureAwait(false);
                MainThread.BeginInvokeOnMainThread(() => IsSeekOverlayVisible = false);
            }
            catch (OperationCanceledException)
            {
                // Superseded by another tap.
            }
        }, token);
    }

    private void PopulateAvailableQualities(ResolvedMediaOptions options, bool audioOnly)
    {
        AvailableQualities.Clear();
        var list = audioOnly
            ? options.AudioQualities
            : options.VideoQualities;

        foreach (var q in list)
        {
            AvailableQualities.Add(q);
        }
    }

    private void ApplyQualityOption(StreamQualityOption option, bool preservePosition, StudyVideoItem video)
    {
        if (preservePosition && GetCurrentPlaybackPosition is not null)
        {
            var currentPos = GetCurrentPlaybackPosition();
            if (currentPos > TimeSpan.FromSeconds(1))
            {
                _pendingSeekPosition = currentPos;
            }
        }

        ErrorBanner = null;
        _activePlayingUrl = option.StreamUrl;
        SelectedQuality = option;
        IsBuffering = true;
        ActiveStreamQuality = option.Category == StreamQualityCategory.AudioOnly
            ? $"Audio-Only • {option.Label}"
            : option.HasAudio
                ? $"{option.Label} • Muxed A+V ({option.ContainerName}) • {option.BitrateKbps} kbps"
                : $"{option.Label} • Adaptive Stream ({option.ContainerName}) • {option.BitrateKbps} kbps";

        var headers = new Dictionary<string, string>(_mediaService.GetPlaybackHttpHeaders(), StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(option.RequiredUserAgent))
        {
            headers["User-Agent"] = option.RequiredUserAgent;
        }

        // Never feed .m3u8 URLs into Windows MediaPlayerElement; require direct progressive HTTP URI.
        if (option.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var mp4Alternative = FindNextProgressiveMp4Fallback();
            if (mp4Alternative is not null)
            {
                option = mp4Alternative;
                _activePlayingUrl = option.StreamUrl;
                SelectedQuality = option;
                if (!string.IsNullOrWhiteSpace(option.RequiredUserAgent))
                {
                    headers["User-Agent"] = option.RequiredUserAgent;
                }
            }
        }

        string effectiveUa = headers.TryGetValue("User-Agent", out var ua) ? ua : string.Empty;
        string mimeType = option.Category == StreamQualityCategory.AudioOnly ? "audio/mp4" : "video/mp4";
        string proxiedVideoUrl = _streamProxy.RegisterStream(option.StreamUrl, effectiveUa, mimeType, option.SizeBytes);

        CurrentMediaSource = Uri.TryCreate(proxiedVideoUrl, UriKind.Absolute, out var streamUri)
            ? MediaSource.FromUri(streamUri)
            : MediaSource.FromUri(proxiedVideoUrl);

        // If the video stream is adaptive video-only (!HasAudio), pair it with the best audio track on CompanionAudioPlayer so sound always plays!
        if (option.Category == StreamQualityCategory.Video && !option.HasAudio)
        {
            var audioPartner = _activeMediaOptions?.DefaultAudioQuality
                ?? _activeMediaOptions?.AudioQualities.LastOrDefault();

            if (audioPartner is not null && Uri.TryCreate(audioPartner.StreamUrl, UriKind.Absolute, out _))
            {
                string audioUa = !string.IsNullOrWhiteSpace(audioPartner.RequiredUserAgent)
                    ? audioPartner.RequiredUserAgent
                    : effectiveUa;
                string proxiedAudioUrl = _streamProxy.RegisterStream(audioPartner.StreamUrl, audioUa, "audio/mp4", audioPartner.SizeBytes);
                CompanionAudioSource = Uri.TryCreate(proxiedAudioUrl, UriKind.Absolute, out var proxiedAudioUri)
                    ? MediaSource.FromUri(proxiedAudioUri)
                    : MediaSource.FromUri(proxiedAudioUrl);
                ActiveStreamQuality = $"{option.Label} • Synced A+V ({option.ContainerName}) • {option.BitrateKbps} kbps";
            }
            else
            {
                CompanionAudioSource = null;
            }
        }
        else
        {
            CompanionAudioSource = null;
        }

        MainThread.BeginInvokeOnMainThread(() => OnMediaSourcesPrepared?.Invoke());

        OnPropertyChanged(nameof(KeepScreenOn));
        _audioPolicyService.SetPlaybackActive(true, video);
    }

    private void CancelStreamResolution()
    {
        var existing = Interlocked.Exchange(ref _streamCts, null);
        existing?.Cancel();
        existing?.Dispose();
    }

    public void Dispose()
    {
        CancelStreamResolution();
        CancelAutoHideTimer();
        _hudCts?.Cancel();
        _hudCts?.Dispose();
    }
}
