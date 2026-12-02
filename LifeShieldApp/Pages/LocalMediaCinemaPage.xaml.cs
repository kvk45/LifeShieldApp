using System.ComponentModel;
using CommunityToolkit.Maui.Core;

namespace LifeShieldApp.Pages;

public partial class LocalMediaCinemaPage : ContentPage
{
    private readonly LocalMediaCinemaViewModel _viewModel;
    private bool? _lastDesktopMode;

    public LocalMediaCinemaPage(LocalMediaCinemaViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _viewModel.RequestPlay = () => MainThread.BeginInvokeOnMainThread(() =>
        {
            CinemaPlayer.Volume = _viewModel.Volume;
            CinemaPlayer.ShouldMute = false;
            CinemaPlayer.Play();
        });
        _viewModel.RequestPause = () => MainThread.BeginInvokeOnMainThread(() => CinemaPlayer.Pause());
        _viewModel.RequestStop = () => MainThread.BeginInvokeOnMainThread(() => CinemaPlayer.Stop());
        _viewModel.RequestSeekAsync = async target =>
        {
            await MainThread.InvokeOnMainThreadAsync(() => CinemaPlayer.SeekTo(target));
        };
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        BindingContext = _viewModel;
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        MainThread.BeginInvokeOnMainThread(() => CinemaPlayer.Pause());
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
        _viewModel.RequestPlay = null;
        _viewModel.RequestPause = null;
        _viewModel.RequestStop = null;
        _viewModel.RequestSeekAsync = null;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                CinemaPlayer.Stop();
                CinemaPlayer.Handler?.DisconnectHandler();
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
        MainThread.BeginInvokeOnMainThread(() =>
        {
            CinemaPlayer.Volume = _viewModel.Volume;
            CinemaPlayer.ShouldMute = false;
            CinemaPlayer.Play();
            _viewModel.NotifyMediaOpened(CinemaPlayer.Duration);
        });
    }

    private void OnMediaStateChanged(object? sender, MediaStateChangedEventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _viewModel.NotifyMediaStateChanged(e.NewState);
        });
    }

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _viewModel.HandleMediaEnded();
        });
    }

    private void OnPositionChanged(object? sender, MediaPositionChangedEventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _viewModel.NotifyPositionChanged(e.Position, CinemaPlayer.Duration);
        });
    }

    private void OnMediaFailed(object? sender, MediaFailedEventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _viewModel.NotifyMediaFailed(e.ErrorMessage);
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

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LocalMediaCinemaViewModel.IsFullscreen)
            or nameof(LocalMediaCinemaViewModel.IsAudioMode))
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                UpdateResponsiveLayout(force: true);
                UpdateStageHeight();
            });
        }
        else if (e.PropertyName == nameof(LocalMediaCinemaViewModel.AreControlsVisible))
        {
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                if (_viewModel.IsAudioMode)
                {
                    return;
                }

                if (_viewModel.AreControlsVisible)
                {
                    VideoTransportOverlay.IsVisible = true;
                    await VideoTransportOverlay.FadeToAsync(1.0, 160, Easing.CubicOut);
                }
                else
                {
                    await VideoTransportOverlay.FadeToAsync(0.0, 220, Easing.CubicIn);
                    if (!_viewModel.AreControlsVisible && _viewModel.IsVideoMode)
                    {
                        VideoTransportOverlay.IsVisible = false;
                    }
                }
            });
        }
        else if (e.PropertyName == nameof(LocalMediaCinemaViewModel.Volume))
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                CinemaPlayer.ShouldMute = false;
                CinemaPlayer.Volume = _viewModel.Volume;
            });
        }
    }

    private void OnPageSizeChanged(object? sender, EventArgs e)
    {
        UpdateResponsiveLayout(force: false);
        UpdateStageHeight();
    }

    private void OnStageContainerSizeChanged(object? sender, EventArgs e)
    {
        UpdateStageHeight();
    }

    private void UpdateResponsiveLayout(bool force)
    {
        if (Width <= 0)
        {
            return;
        }

        bool isDesktop = Width > 900 && !_viewModel.IsFullscreen;
        if (!force && _lastDesktopMode == isDesktop)
        {
            return;
        }

        _lastDesktopMode = isDesktop;

        if (isDesktop)
        {
            CinemaBodyGrid.ColumnDefinitions =
            [
                new ColumnDefinition(new GridLength(2.4, GridUnitType.Star)),
                new ColumnDefinition(new GridLength(1.0, GridUnitType.Star))
            ];
            CinemaBodyGrid.RowDefinitions =
            [
                new RowDefinition(GridLength.Star)
            ];
            Grid.SetColumn(PrimaryStagePanel, 0);
            Grid.SetRow(PrimaryStagePanel, 0);
            Grid.SetColumn(PlaylistQueuePanel, 1);
            Grid.SetRow(PlaylistQueuePanel, 0);
        }
        else
        {
            CinemaBodyGrid.ColumnDefinitions =
            [
                new ColumnDefinition(GridLength.Star)
            ];
            CinemaBodyGrid.RowDefinitions =
            [
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star)
            ];
            Grid.SetColumn(PrimaryStagePanel, 0);
            Grid.SetRow(PrimaryStagePanel, 0);
            Grid.SetColumn(PlaylistQueuePanel, 0);
            Grid.SetRow(PlaylistQueuePanel, 1);
        }
    }

    private void UpdateStageHeight()
    {
        if (_viewModel.IsAudioMode)
        {
            StageContainer.HeightRequest = 270;
            return;
        }

        if (_viewModel.IsFullscreen && Height > 0)
        {
            StageContainer.HeightRequest = Math.Clamp(Height - 36, 260, 780);
            return;
        }

        double stageWidth = StageContainer.Width;
        if (Width <= 900)
        {
            StageContainer.HeightRequest = stageWidth > 0
                ? Math.Clamp(stageWidth * 9.0 / 16.0, 210, 270)
                : 235;
            return;
        }

        StageContainer.HeightRequest = stageWidth > 0
            ? Math.Clamp(stageWidth * 9.0 / 16.0, 300, 560)
            : 380;
    }
}
