using System.ComponentModel;
using CommunityToolkit.Maui.Core;
using LifeShieldApp.PageModels;

namespace LifeShieldApp.Pages;

public partial class StudyPlayerPage : ContentPage
{
    private readonly StudyPlayerViewModel _viewModel;
    private bool? _lastDesktopMode;
    private bool _videoStreamOpened;
    private bool _audioStreamOpened;
    private DateTimeOffset _lastSyncCorrectionUtc = DateTimeOffset.MinValue;
    private bool _syncSeekInProgress;

    public StudyPlayerPage(StudyPlayerViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _viewModel.RequestPlay = () => MainThread.BeginInvokeOnMainThread(() =>
        {
            StudyPlayer.IsVisible = true;
            StudyPlayer.Volume = _viewModel.Volume;
            StudyPlayer.ShouldMute = false;
            StudyPlayer.Play();
            if (_viewModel.CompanionAudioSource is not null && _videoStreamOpened && _audioStreamOpened)
            {
                CompanionAudioPlayer.Volume = _viewModel.Volume;
                CompanionAudioPlayer.ShouldMute = false;
                CompanionAudioPlayer.Play();
            }
        });
        _viewModel.OnMediaSourcesPrepared = () => MainThread.BeginInvokeOnMainThread(() =>
        {
            _videoStreamOpened = false;
            _audioStreamOpened = false;
            StudyPlayer.IsVisible = true;
            StudyPlayer.Volume = _viewModel.Volume;
            StudyPlayer.ShouldMute = false;
            StudyPlayer.Play();
            if (_viewModel.CompanionAudioSource is not null)
            {
                CompanionAudioPlayer.Volume = _viewModel.Volume;
                CompanionAudioPlayer.ShouldMute = true;
            }
        });
        _viewModel.RequestPause = () => MainThread.BeginInvokeOnMainThread(() =>
        {
            StudyPlayer.Pause();
            if (_viewModel.CompanionAudioSource is not null)
            {
                CompanionAudioPlayer.Pause();
            }
        });
        _viewModel.RequestStop = () => MainThread.BeginInvokeOnMainThread(() =>
        {
            StudyPlayer.Stop();
            CompanionAudioPlayer.Stop();
        });
        _viewModel.GetCurrentPlaybackPosition = () => StudyPlayer.Position;
        _viewModel.RequestAbsoluteSeekAsync = async target =>
        {
            await MainThread.InvokeOnMainThreadAsync(() => StudyPlayer.SeekTo(target));
        };
        _viewModel.RequestCompanionSeekAsync = async target =>
        {
            await MainThread.InvokeOnMainThreadAsync(() => CompanionAudioPlayer.SeekTo(target));
        };
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        BindingContext = _viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _ = _viewModel.RefreshSubscriptionStateAsync();
    }

    private void OnCompanionAudioOpened(object? sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            _audioStreamOpened = true;
            if (!_videoStreamOpened)
            {
                CompanionAudioPlayer.ShouldMute = true;
                CompanionAudioPlayer.Pause();
                return;
            }
            await TryStartSynchronizedDualPlaybackAsync();
        });
    }

    private void OnCompanionAudioFailed(object? sender, MediaFailedEventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _audioStreamOpened = false;
            if (_viewModel.CompanionAudioSource is not null)
            {
                _viewModel.NotifyMediaFailed($"Companion audio error: {e.ErrorMessage}");
            }
        });
    }

    private void OnCompanionAudioEnded(object? sender, EventArgs e)
    {
        // Only stop companion audio gracefully; video stream controls real queue advancement & EOF checks.
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_viewModel.IsPlaying && _videoStreamOpened)
            {
                var pos = StudyPlayer.Position;
                var dur = StudyPlayer.Duration;
                if (dur > TimeSpan.FromSeconds(12) && pos < dur - TimeSpan.FromSeconds(6))
                {
                    _ = _viewModel.HandlePrematureEofAsync(pos);
                }
            }
        });
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _ = _viewModel.SaveCurrentWatchProgressAsync();
        if (!_viewModel.IsAudioOnlyMode)
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                StudyPlayer.Pause();
                CompanionAudioPlayer.Pause();
            });
        }
    }

    protected override void OnNavigatedFrom(NavigatedFromEventArgs args)
    {
        base.OnNavigatedFrom(args);
        bool popped = Navigation?.NavigationStack.Contains(this) != true;
        if (!popped)
        {
            return;
        }

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.OnMediaSourcesPrepared = null;
        _viewModel.RequestPlay = null;
        _viewModel.RequestPause = null;
        _viewModel.RequestStop = null;
        _viewModel.GetCurrentPlaybackPosition = null;
        _viewModel.RequestAbsoluteSeekAsync = null;
        _viewModel.RequestCompanionSeekAsync = null;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                StudyPlayer.Stop();
                CompanionAudioPlayer.Stop();
                StudyPlayer.Handler?.DisconnectHandler();
                CompanionAudioPlayer.Handler?.DisconnectHandler();
            }
            catch
            {
                // Ignore teardown race if native handler already disconnected.
            }
        });

        _viewModel.Dispose();
    }

    private void OnMediaOpened(object? sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            _videoStreamOpened = true;
            StudyPlayer.IsVisible = true;
            _viewModel.IsThumbnailOverlayVisible = false;
            _viewModel.IsBuffering = false;
            _viewModel.IsResolvingStream = false;
            _viewModel.ErrorMessage = null;
            _viewModel.NotifyMediaOpened(StudyPlayer.Duration);

            await TryStartSynchronizedDualPlaybackAsync();
        });
    }

    private async Task TryStartSynchronizedDualPlaybackAsync()
    {
        if (!_videoStreamOpened)
        {
            return;
        }

        // Always start primary video immediately so frames render without stalling behind loading/thumbnail overlays.
        bool hasCompanion = _viewModel.CompanionAudioSource is not null;
        TimeSpan? targetSeek = _viewModel.ConsumePendingSeekPosition();
        if (targetSeek is { } seekPosition && seekPosition > TimeSpan.FromSeconds(1))
        {
            try
            {
                await StudyPlayer.SeekTo(seekPosition);
                if (hasCompanion && _audioStreamOpened)
                {
                    await CompanionAudioPlayer.SeekTo(seekPosition);
                }
            }
            catch
            {
                // Best-effort seek restore.
            }
        }
        else if (hasCompanion && _audioStreamOpened && StudyPlayer.Position > TimeSpan.FromMilliseconds(150))
        {
            try
            {
                await CompanionAudioPlayer.SeekTo(StudyPlayer.Position);
            }
            catch
            {
                // Best-effort initial sync.
            }
        }

        StudyPlayer.ShouldMute = false;
        StudyPlayer.Volume = _viewModel.Volume;
        StudyPlayer.Speed = _viewModel.PlaybackSpeed;
        StudyPlayer.Play();

        if (hasCompanion && _audioStreamOpened)
        {
            CompanionAudioPlayer.ShouldMute = false;
            CompanionAudioPlayer.Volume = _viewModel.Volume;
            CompanionAudioPlayer.Speed = _viewModel.PlaybackSpeed;
            CompanionAudioPlayer.Play();
        }

        _viewModel.IsThumbnailOverlayVisible = false;
        _viewModel.IsBuffering = false;
        _viewModel.IsResolvingStream = false;
        EnforceUnmutedAudioOutput();
    }

    private void EnforceUnmutedAudioOutput()
    {
        try
        {
            double targetVolume = Math.Clamp(_viewModel.Volume, 0.0, 1.0);
            StudyPlayer.ShouldMute = false;
            StudyPlayer.Volume = targetVolume;

#if WINDOWS
            if (StudyPlayer.Handler?.PlatformView is Microsoft.UI.Xaml.DependencyObject root)
            {
                var mpe = FindWinUiChild<Microsoft.UI.Xaml.Controls.MediaPlayerElement>(root);
                if (mpe?.MediaPlayer is { } winPlayer)
                {
                    winPlayer.IsMuted = false;
                    winPlayer.Volume = targetVolume;
                    winPlayer.AudioCategory = global::Windows.Media.Playback.MediaPlayerAudioCategory.Media;
                    winPlayer.SystemMediaTransportControls.IsEnabled = true;
                }
            }
#elif ANDROID
            if (StudyPlayer.Handler?.PlatformView is global::Android.Views.ViewGroup group)
            {
                for (int i = 0; i < group.ChildCount; i++)
                {
                    if (group.GetChildAt(i) is AndroidX.Media3.UI.PlayerView playerView &&
                        playerView.Player is { } exoPlayer)
                    {
                        exoPlayer.Volume = (float)targetVolume;
                        break;
                    }
                }
            }
#endif
        }
        catch
        {
            // Non-fatal if platform handler is mid-teardown.
        }
    }

#if WINDOWS
    private static T? FindWinUiChild<T>(Microsoft.UI.Xaml.DependencyObject parent)
        where T : Microsoft.UI.Xaml.DependencyObject
    {
        if (parent is T match)
        {
            return match;
        }

        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if (FindWinUiChild<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }
#endif

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            TimeSpan pos = StudyPlayer.Position;
            TimeSpan knownDuration = StudyPlayer.Duration > TimeSpan.Zero
                ? StudyPlayer.Duration
                : (_viewModel.CurrentVideo?.Duration ?? TimeSpan.Zero);

            // Prevent artificial 2-3s premature skips when YouTube/network terminates early before real EOF.
            bool isPrematureCutoff =
                (knownDuration > TimeSpan.FromSeconds(12) && pos < knownDuration - TimeSpan.FromSeconds(6))
                || (knownDuration <= TimeSpan.Zero && pos > TimeSpan.Zero && pos < TimeSpan.FromSeconds(10));

            if (isPrematureCutoff)
            {
                CompanionAudioPlayer.Pause();
                _ = _viewModel.HandlePrematureEofAsync(pos);
                return;
            }

            CompanionAudioPlayer.Stop();
            _ = _viewModel.PlayNextInQueueCommand.ExecuteAsync(null);
        });
    }

    private void OnMediaStateChanged(object? sender, MediaStateChangedEventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            if (e.NewState == MediaElementState.Playing)
            {
                _viewModel.IsThumbnailOverlayVisible = false;
                if (_viewModel.CompanionAudioSource is not null && _audioStreamOpened)
                {
                    if (Math.Abs((StudyPlayer.Position - CompanionAudioPlayer.Position).TotalMilliseconds) > 200)
                    {
                        try
                        {
                            await CompanionAudioPlayer.SeekTo(StudyPlayer.Position);
                        }
                        catch
                        {
                            // Ignore transient seek error on resume.
                        }
                    }

                    CompanionAudioPlayer.Play();
                }
            }
            else if (e.NewState is MediaElementState.Buffering or MediaElementState.Opening or MediaElementState.Paused)
            {
                if (_viewModel.CompanionAudioSource is not null)
                {
                    CompanionAudioPlayer.Pause();
                }
            }

            _viewModel.NotifyMediaStateChanged(e.NewState);
        });
    }

    private void OnMediaFailed(object? sender, MediaFailedEventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            CompanionAudioPlayer.Stop();
            _viewModel.IsThumbnailOverlayVisible = false;
            _viewModel.NotifyMediaFailed(e.ErrorMessage);
        });
    }

    private void OnPositionChanged(object? sender, MediaPositionChangedEventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            if (!_viewModel.IsAudioOnlyMode && e.Position > TimeSpan.Zero)
            {
                _viewModel.IsThumbnailOverlayVisible = false;
            }

            _viewModel.NotifyPositionChanged(e.Position, StudyPlayer.Duration);

            // Lockstep A+V drift correction when using separate adaptive video + companion audio tracks.
            if (!_syncSeekInProgress &&
                _viewModel.CompanionAudioSource is not null &&
                _videoStreamOpened &&
                _audioStreamOpened &&
                _viewModel.IsPlaying &&
                (DateTimeOffset.UtcNow - _lastSyncCorrectionUtc) > TimeSpan.FromMilliseconds(1200))
            {
                double driftMs = Math.Abs((e.Position - CompanionAudioPlayer.Position).TotalMilliseconds);
                if (driftMs > 280)
                {
                    _syncSeekInProgress = true;
                    _lastSyncCorrectionUtc = DateTimeOffset.UtcNow;
                    try
                    {
                        await CompanionAudioPlayer.SeekTo(e.Position);
                    }
                    catch
                    {
                        // Ignore transient seek race.
                    }
                    finally
                    {
                        _syncSeekInProgress = false;
                    }
                }
            }
        });
    }

    private void OnSeekSliderDragStarted(object? sender, EventArgs e)
    {
        _viewModel.BeginScrubbing();
    }

    private async void OnSeekSliderDragCompleted(object? sender, EventArgs e)
    {
        if (sender is Slider slider)
        {
            await _viewModel.EndScrubbingAsync(slider.Value);
        }
    }

    private void OnPageSizeChanged(object? sender, EventArgs e)
    {
        UpdateResponsiveCinemaLayout();
        UpdatePlayerContainerHeight();
    }

    private void OnVideoContainerSizeChanged(object? sender, EventArgs e)
    {
        UpdatePlayerContainerHeight();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StudyPlayerViewModel.IsAudioOnlyMode))
        {
            MainThread.BeginInvokeOnMainThread(UpdatePlayerContainerHeight);
        }
        else if (e.PropertyName == nameof(StudyPlayerViewModel.Volume))
        {
            MainThread.BeginInvokeOnMainThread(EnforceUnmutedAudioOutput);
        }
        else if (e.PropertyName == nameof(StudyPlayerViewModel.AreControlsVisible))
        {
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                if (_viewModel.AreControlsVisible)
                {
                    DarkCinemaBar.IsVisible = true;
                    await DarkCinemaBar.FadeToAsync(1.0, 160, Easing.CubicOut);
                }
                else
                {
                    await DarkCinemaBar.FadeToAsync(0.0, 220, Easing.CubicIn);
                    if (!_viewModel.AreControlsVisible)
                    {
                        DarkCinemaBar.IsVisible = false;
                    }
                }
            });
        }
    }

    private void UpdateResponsiveCinemaLayout()
    {
        if (Width <= 0)
        {
            return;
        }

        bool isDesktop = Width > 900;
        if (_lastDesktopMode == isDesktop)
        {
            return;
        }

        _lastDesktopMode = isDesktop;

        if (isDesktop)
        {
            ResponsiveBodyGrid.ColumnDefinitions =
            [
                new ColumnDefinition(new GridLength(2.5, GridUnitType.Star)),
                new ColumnDefinition(new GridLength(1.0, GridUnitType.Star))
            ];
            ResponsiveBodyGrid.RowDefinitions =
            [
                new RowDefinition(GridLength.Star)
            ];

            Grid.SetColumn(PlayerPrimaryPanel, 0);
            Grid.SetRow(PlayerPrimaryPanel, 0);
            Grid.SetColumn(UpNextSidebarPanel, 1);
            Grid.SetRow(UpNextSidebarPanel, 0);
        }
        else
        {
            ResponsiveBodyGrid.ColumnDefinitions =
            [
                new ColumnDefinition(GridLength.Star)
            ];
            ResponsiveBodyGrid.RowDefinitions =
            [
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star)
            ];

            Grid.SetColumn(PlayerPrimaryPanel, 0);
            Grid.SetRow(PlayerPrimaryPanel, 0);
            Grid.SetColumn(UpNextSidebarPanel, 0);
            Grid.SetRow(UpNextSidebarPanel, 1);
        }
    }

    private void UpdatePlayerContainerHeight()
    {
        if (_viewModel.IsAudioOnlyMode)
        {
            VideoContainer.HeightRequest = 92;
            return;
        }

        bool isDesktop = Width > 900;
        if (!isDesktop)
        {
            double mobileWidth = VideoContainer.Width;
            VideoContainer.HeightRequest = mobileWidth > 0
                ? Math.Clamp(mobileWidth * 9.0 / 16.0, 200, 240)
                : 230;
            return;
        }

        double width = VideoContainer.Width;
        if (width > 0)
        {
            double aspect16x9 = width * 9.0 / 16.0;
            VideoContainer.HeightRequest = Math.Clamp(aspect16x9, 260, 560);
        }
        else
        {
            VideoContainer.HeightRequest = 380;
        }
    }
}
