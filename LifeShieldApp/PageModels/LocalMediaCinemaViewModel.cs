using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// Enterprise-grade VLC-style offline playback ViewModel with filtered continuous playlist looping,
/// video/audio presentation modes, auto-hiding Cinema controls (3.5s inactivity), and zero internet calls.
/// </summary>
public sealed partial class LocalMediaCinemaViewModel : ObservableObject, IQueryAttributable, IDisposable
{
    private readonly IBackgroundAudioPolicyService _audioPolicyService;
    private readonly ILogger<LocalMediaCinemaViewModel> _logger;

    private readonly List<OfflineMediaItem> _masterPlaylist = [];
    private CancellationTokenSource? _controlsAutoHideCts;
    private int _currentIndex = -1;
    private bool _isUserScrubbing;

    public Action? RequestPlay { get; set; }
    public Action? RequestPause { get; set; }
    public Action? RequestStop { get; set; }
    public Func<TimeSpan, Task>? RequestSeekAsync { get; set; }

    public ObservableCollection<OfflineMediaItem> PlaylistQueue { get; } = [];
    public IReadOnlyList<string> SpeedOptions { get; } = new[] { "0.5x", "0.75x", "1.0x", "1.25x", "1.5x", "2.0x" };

    [ObservableProperty]
    public partial OfflineMediaItem? CurrentItem { get; set; }

    [ObservableProperty]
    public partial MediaSource? CurrentMediaSource { get; set; }

    [ObservableProperty]
    public partial string CurrentTitle { get; set; } = "Offline Media";

    [ObservableProperty]
    public partial string CurrentFileName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CurrentMetadataDisplay { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CurrentSizeDisplay { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string QueuePositionDisplay { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVideoMode))]
    public partial bool IsAudioMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChromeVisible))]
    [NotifyPropertyChangedFor(nameof(FullscreenButtonText))]
    public partial bool IsFullscreen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoopButtonText))]
    public partial bool IsLoopEnabled { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseButtonText))]
    public partial bool IsPlaying { get; set; }

    [ObservableProperty]
    public partial bool AreControlsVisible { get; set; } = true;

    [ObservableProperty]
    public partial double PlaybackSpeed { get; set; } = 1.0;

    [ObservableProperty]
    public partial string SelectedSpeedLabel { get; set; } = "1.0x";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumePercentageDisplay))]
    public partial double Volume { get; set; } = 1.0;

    [ObservableProperty]
    public partial double SliderPositionSeconds { get; set; }

    [ObservableProperty]
    public partial double SliderDurationSeconds { get; set; } = 1.0;

    [ObservableProperty]
    public partial string PositionDisplay { get; set; } = "00:00";

    [ObservableProperty]
    public partial string DurationDisplay { get; set; } = "00:00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAllFilterSelected))]
    [NotifyPropertyChangedFor(nameof(IsVideoFilterSelected))]
    [NotifyPropertyChangedFor(nameof(IsAudioFilterSelected))]
    public partial LocalMediaFilterMode FilterMode { get; set; } = LocalMediaFilterMode.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorBanner { get; set; }

    public bool IsVideoMode => !IsAudioMode;

    public bool IsChromeVisible => !IsFullscreen;

    public bool IsAllFilterSelected => FilterMode == LocalMediaFilterMode.All;

    public bool IsVideoFilterSelected => FilterMode == LocalMediaFilterMode.VideoOnly;

    public bool IsAudioFilterSelected => FilterMode == LocalMediaFilterMode.AudioOnly;

    public string FullscreenButtonText => IsFullscreen ? "Exit" : "Fullscreen";

    public string LoopButtonText => IsLoopEnabled ? "Loop: ON" : "Loop: OFF";

    public string PlayPauseButtonText => IsPlaying ? "⏸" : "▶";

    public string VolumePercentageDisplay => $"{Math.Round(Volume * 100):0}%";

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorBanner);

    public LocalMediaCinemaViewModel(
        IBackgroundAudioPolicyService audioPolicyService,
        ILogger<LocalMediaCinemaViewModel> logger)
    {
        _audioPolicyService = audioPolicyService;
        _logger = logger;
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
            ShowControlsAndResetAutoHideTimer();
        }
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        var resolvedList = new List<OfflineMediaItem>();

        if (query.TryGetValue("Playlist", out var playlistObj) ||
            query.TryGetValue("PlaylistQueue", out playlistObj))
        {
            ExtractPlaylistItems(playlistObj, resolvedList);
        }

        OfflineMediaItem? selected = null;
        if (query.TryGetValue("SelectedItem", out var selectedObj) ||
            query.TryGetValue("CurrentItem", out selectedObj))
        {
            selected = ConvertToOfflineItem(selectedObj);
        }

        if (selected is not null &&
            !resolvedList.Any(x => x.LocalFilePath.Equals(selected.LocalFilePath, StringComparison.OrdinalIgnoreCase)))
        {
            resolvedList.Insert(0, selected);
        }

        if (resolvedList.Count == 0)
        {
            ErrorBanner = "No playable offline file was provided.";
            return;
        }

        if (query.TryGetValue("FilterMode", out var filterObj) && filterObj is LocalMediaFilterMode mode)
        {
            FilterMode = mode;
        }
        else
        {
            FilterMode = LocalMediaFilterMode.All;
        }

        _masterPlaylist.Clear();
        _masterPlaylist.AddRange(resolvedList);

        ApplyFilterInternal(preferredSelection: selected);
    }

    [RelayCommand]
    private void SelectFilter(string? modeText)
    {
        FilterMode = modeText?.ToLowerInvariant() switch
        {
            "video" => LocalMediaFilterMode.VideoOnly,
            "audio" => LocalMediaFilterMode.AudioOnly,
            _ => LocalMediaFilterMode.All
        };

        ApplyFilterInternal(preferredSelection: CurrentItem);
    }

    private void ApplyFilterInternal(OfflineMediaItem? preferredSelection)
    {
        IEnumerable<OfflineMediaItem> filtered = FilterMode switch
        {
            LocalMediaFilterMode.VideoOnly => _masterPlaylist.Where(x => !x.IsAudioOnly),
            LocalMediaFilterMode.AudioOnly => _masterPlaylist.Where(x => x.IsAudioOnly),
            _ => _masterPlaylist
        };

        var filteredList = filtered.ToList();
        PlaylistQueue.Clear();
        foreach (var item in filteredList)
        {
            PlaylistQueue.Add(item);
        }

        if (PlaylistQueue.Count == 0)
        {
            _currentIndex = -1;
            QueuePositionDisplay = "0 of 0";
            ErrorBanner = $"No {(FilterMode == LocalMediaFilterMode.VideoOnly ? "video" : "audio")} files in this folder.";
            return;
        }

        int targetIdx = preferredSelection is not null
            ? filteredList.FindIndex(x => x.LocalFilePath.Equals(preferredSelection.LocalFilePath, StringComparison.OrdinalIgnoreCase))
            : 0;

        if (targetIdx < 0)
        {
            // Preferred track doesn't match the new filter -> switch immediately to first track in filtered queue
            LoadItemAtIndex(0);
            return;
        }

        // If already playing this exact file, just refresh queue index without restarting playback
        if (CurrentItem is not null &&
            CurrentItem.LocalFilePath.Equals(filteredList[targetIdx].LocalFilePath, StringComparison.OrdinalIgnoreCase) &&
            CurrentMediaSource is not null)
        {
            _currentIndex = targetIdx;
            ErrorBanner = null;
            QueuePositionDisplay = $"Track {targetIdx + 1} of {PlaylistQueue.Count}";
            return;
        }

        LoadItemAtIndex(targetIdx);
    }

    [RelayCommand]
    private async Task GoBackAsync()
    {
        CancelAutoHideTimer();
        RequestStop?.Invoke();
        _audioPolicyService.SetPlaybackActive(false);
        await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync("..");
            }
        });
    }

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
        if (IsAudioMode)
        {
            AreControlsVisible = true;
            return;
        }

        if (AreControlsVisible && IsPlaying)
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

            if (!IsPlaying || IsAudioMode || _isUserScrubbing)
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
                if (!ct.IsCancellationRequested && IsPlaying && !_isUserScrubbing && !IsAudioMode)
                {
                    AreControlsVisible = false;
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by user tap or pause
        }
    }

    private void CancelAutoHideTimer()
    {
        var old = Interlocked.Exchange(ref _controlsAutoHideCts, null);
        old?.Cancel();
        old?.Dispose();
    }

    [RelayCommand]
    private void NextTrack()
    {
        if (PlaylistQueue.Count == 0)
        {
            return;
        }

        int nextIndex = (_currentIndex + 1) % PlaylistQueue.Count;
        LoadItemAtIndex(nextIndex);
        ShowControlsAndResetAutoHideTimer();
    }

    [RelayCommand]
    private void PreviousTrack()
    {
        if (PlaylistQueue.Count == 0)
        {
            return;
        }

        int prevIndex = (_currentIndex - 1 + PlaylistQueue.Count) % PlaylistQueue.Count;
        LoadItemAtIndex(prevIndex);
        ShowControlsAndResetAutoHideTimer();
    }

    [RelayCommand]
    private void PlayQueueItem(OfflineMediaItem? item)
    {
        if (item is null)
        {
            return;
        }

        int idx = PlaylistQueue.IndexOf(item);
        if (idx >= 0)
        {
            LoadItemAtIndex(idx);
            ShowControlsAndResetAutoHideTimer();
        }
    }

    [RelayCommand]
    private void ToggleFullscreen()
    {
        IsFullscreen = !IsFullscreen;
        ShowControlsAndResetAutoHideTimer();
    }

    [RelayCommand]
    private void ToggleLoop()
    {
        IsLoopEnabled = !IsLoopEnabled;
        ShowControlsAndResetAutoHideTimer();
    }

    [RelayCommand]
    private void SetSpeed(string? speedText)
    {
        if (double.TryParse(speedText, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            parsed is >= 0.5 and <= 2.5)
        {
            PlaybackSpeed = parsed;
            SelectedSpeedLabel = $"{parsed:0.##}x".Replace("1x", "1.0x").Replace("2x", "2.0x");
            ShowControlsAndResetAutoHideTimer();
        }
    }

    [RelayCommand]
    private async Task SeekRelativeAsync(string? secondsText)
    {
        if (RequestSeekAsync is null ||
            !double.TryParse(secondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out double delta))
        {
            return;
        }

        double target = Math.Clamp(SliderPositionSeconds + delta, 0, SliderDurationSeconds);
        SliderPositionSeconds = target;
        PositionDisplay = FormatTime(TimeSpan.FromSeconds(target));
        await RequestSeekAsync(TimeSpan.FromSeconds(target));
        ShowControlsAndResetAutoHideTimer();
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
        PositionDisplay = FormatTime(TimeSpan.FromSeconds(clamped));

        if (RequestSeekAsync is not null)
        {
            try
            {
                await RequestSeekAsync(TimeSpan.FromSeconds(clamped));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Offline seek interrupted.");
            }
        }

        ShowControlsAndResetAutoHideTimer();
    }

    public void NotifyMediaOpened(TimeSpan mediaDuration)
    {
        ErrorBanner = null;
        double totalSeconds = mediaDuration.TotalSeconds > 0 ? mediaDuration.TotalSeconds : 1.0;
        SliderDurationSeconds = totalSeconds;
        DurationDisplay = FormatTime(mediaDuration);
        IsPlaying = true;
        ShowControlsAndResetAutoHideTimer();
    }

    public void NotifyMediaStateChanged(MediaElementState newState)
    {
        IsPlaying = newState == MediaElementState.Playing;
        bool active = newState is MediaElementState.Playing or MediaElementState.Opening or MediaElementState.Buffering;

        if (CurrentItem is not null)
        {
            var descriptor = new StudyVideoItem(
                VideoId: CurrentItem.FileName,
                Title: CurrentItem.Title,
                ChannelName: CurrentItem.SourceLabel,
                ChannelId: "offline",
                ThumbnailUrl: string.Empty,
                Duration: TimeSpan.FromSeconds(SliderDurationSeconds),
                UploadedAt: null,
                VideoUrl: CurrentItem.LocalFilePath);
            _audioPolicyService.SetPlaybackActive(active, descriptor);
        }
        else if (!active)
        {
            _audioPolicyService.SetPlaybackActive(false);
        }

        if (IsPlaying)
        {
            ShowControlsAndResetAutoHideTimer();
        }
        else if (newState == MediaElementState.Paused)
        {
            CancelAutoHideTimer();
            AreControlsVisible = true;
        }
    }

    public void NotifyPositionChanged(TimeSpan position, TimeSpan duration)
    {
        if (duration.TotalSeconds > 0 && Math.Abs(SliderDurationSeconds - duration.TotalSeconds) > 0.5)
        {
            SliderDurationSeconds = duration.TotalSeconds;
            DurationDisplay = FormatTime(duration);
        }

        if (_isUserScrubbing)
        {
            return;
        }

        double posSec = Math.Clamp(position.TotalSeconds, 0, SliderDurationSeconds);
        SliderPositionSeconds = posSec;
        PositionDisplay = FormatTime(position);
    }

    public void HandleMediaEnded()
    {
        if (PlaylistQueue.Count == 0)
        {
            IsPlaying = false;
            return;
        }

        int next = _currentIndex + 1;
        if (next >= PlaylistQueue.Count)
        {
            if (!IsLoopEnabled)
            {
                IsPlaying = false;
                AreControlsVisible = true;
                return;
            }
            next = 0;
        }

        LoadItemAtIndex(next);
    }

    public void NotifyMediaFailed(string? errorMessage)
    {
        IsPlaying = false;
        AreControlsVisible = true;
        ErrorBanner = string.IsNullOrWhiteSpace(errorMessage)
            ? "Could not decode this local media file."
            : $"Playback error: {errorMessage}";
    }

    private void LoadItemAtIndex(int index)
    {
        if (index < 0 || index >= PlaylistQueue.Count)
        {
            return;
        }

        var item = PlaylistQueue[index];
        if (!File.Exists(item.LocalFilePath))
        {
            ErrorBanner = $"File missing on disk: {item.FileName}";
            return;
        }

        _currentIndex = index;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            ErrorBanner = null;
            CurrentItem = item;
            IsAudioMode = item.IsAudioOnly;
            AreControlsVisible = true;
            CurrentTitle = item.Title;
            CurrentFileName = item.FileName;
            CurrentSizeDisplay = item.SizeDisplay;
            CurrentMetadataDisplay = item.MetadataDisplay;
            QueuePositionDisplay = $"Track {index + 1} of {PlaylistQueue.Count}";
            SliderPositionSeconds = 0;
            SliderDurationSeconds = 1.0;
            PositionDisplay = "00:00";
            DurationDisplay = "--:--";

            CurrentMediaSource = MediaSource.FromFile(item.LocalFilePath);
            RequestPlay?.Invoke();
            _ = _audioPolicyService.EnsurePolicyConfiguredAsync();
        });
    }

    private static void ExtractPlaylistItems(object? raw, List<OfflineMediaItem> target)
    {
        if (raw is IEnumerable<OfflineMediaItem> offlineItems)
        {
            target.AddRange(offlineItems.Where(x => !string.IsNullOrWhiteSpace(x.LocalFilePath)));
            return;
        }

        if (raw is IEnumerable<DownloadedMediaItem> downloadedItems)
        {
            foreach (var d in downloadedItems)
            {
                target.Add(FromDownloadedItem(d));
            }
            return;
        }

        if (raw is IEnumerable<LocalMediaFileItem> localItems)
        {
            foreach (var l in localItems)
            {
                target.Add(FromLocalFileItem(l));
            }
        }
    }

    private static OfflineMediaItem? ConvertToOfflineItem(object? raw) => raw switch
    {
        OfflineMediaItem o => o,
        DownloadedMediaItem d => FromDownloadedItem(d),
        LocalMediaFileItem l => FromLocalFileItem(l),
        _ => null
    };

    public static OfflineMediaItem FromDownloadedItem(DownloadedMediaItem item) =>
        new(
            Title: item.Title,
            FileName: Path.GetFileName(item.FilePath),
            LocalFilePath: item.FilePath,
            SourceLabel: item.FolderName,
            IsAudioOnly: item.MediaType == DownloadMediaType.Audio,
            FileSizeBytes: item.FileSizeBytes,
            QualityLabel: string.IsNullOrWhiteSpace(item.QualityLabel) ? item.ContainerName.ToUpperInvariant() : item.QualityLabel);

    public static OfflineMediaItem FromLocalFileItem(LocalMediaFileItem item) =>
        new(
            Title: Path.GetFileNameWithoutExtension(item.FileName),
            FileName: item.FileName,
            LocalFilePath: item.FilePath,
            SourceLabel: item.SourceLocation,
            IsAudioOnly: item.IsAudioOnly,
            FileSizeBytes: item.SizeBytes,
            QualityLabel: item.ExtensionBadge);

    private static string FormatTime(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero)
        {
            ts = TimeSpan.Zero;
        }

        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    public void Dispose()
    {
        CancelAutoHideTimer();
    }
}
