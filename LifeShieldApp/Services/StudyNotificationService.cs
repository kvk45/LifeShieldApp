using LifeShieldApp.Models;
using LifeShieldApp.Pages;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.Services;

/// <summary>
/// Lightweight background worker that periodically inspects subscribed channels in SQLite,
/// tracks the latest seen video ID per channel, and notifies on new uploads.
/// </summary>
public sealed class StudyNotificationService : IStudyNotificationService, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(20);

    private readonly IStudyChannelStore _channelStore;
    private readonly IStudyMediaService _mediaService;
    private readonly ILocalStudyNotifier _notifier;
    private readonly ILogger<StudyNotificationService> _logger;
    private readonly SemaphoreSlim _checkGate = new(1, 1);

    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;

    public StudyNotificationService(
        IStudyChannelStore channelStore,
        IStudyMediaService mediaService,
        ILocalStudyNotifier notifier,
        ILogger<StudyNotificationService> logger)
    {
        _channelStore = channelStore;
        _mediaService = mediaService;
        _notifier = notifier;
        _logger = logger;
    }

    public bool IsMonitoring => _monitorTask is { IsCompleted: false };

    public async Task StartMonitoringAsync(CancellationToken cancellationToken = default)
    {
        if (IsMonitoring)
        {
            return;
        }

        await _notifier.EnsureRegisteredAsync(cancellationToken).ConfigureAwait(false);

        _monitorCts = new CancellationTokenSource();
        var token = _monitorCts.Token;
        _monitorTask = Task.Run(() => RunPeriodicLoopAsync(token), token);
    }

    public void StopMonitoring()
    {
        var cts = Interlocked.Exchange(ref _monitorCts, null);
        cts?.Cancel();
        cts?.Dispose();
    }

    public async Task<int> CheckForNewUploadsOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!await _checkGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        int newUploadsCount = 0;

        try
        {
            var channels = await _channelStore.GetEnabledChannelsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var channel in channels)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var latest = await _mediaService
                        .GetLatestChannelUploadAsync(channel, cancellationToken)
                        .ConfigureAwait(false);

                    if (latest is null || string.IsNullOrWhiteSpace(latest.VideoId))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(channel.LastSeenVideoId))
                    {
                        // First baseline sync: record latest video ID without spamming historical uploads.
                        await _channelStore
                            .UpdateLastSeenVideoIdAsync(channel.Id, latest.VideoId, cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    if (!string.Equals(channel.LastSeenVideoId, latest.VideoId, StringComparison.Ordinal))
                    {
                        await _channelStore
                            .UpdateLastSeenVideoIdAsync(channel.Id, latest.VideoId, cancellationToken)
                            .ConfigureAwait(false);

                        if (channel.NotificationPreference == NotificationPreference.All)
                        {
                            await _notifier
                                .ShowNewUploadNotificationAsync(latest, cancellationToken)
                                .ConfigureAwait(false);

                            newUploadsCount++;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Upload check skipped for channel {Identifier}", channel.Identifier);
                }
            }
        }
        finally
        {
            _checkGate.Release();
        }

        return newUploadsCount;
    }

    public Task HandleNotificationTapAsync(StudyVideoItem video)
    {
        ArgumentNullException.ThrowIfNull(video);

        return MainThread.InvokeOnMainThreadAsync(async () =>
        {
            // Wait briefly if Shell is still initializing on cold app launch.
            for (int i = 0; i < 15 && Shell.Current is null; i++)
            {
                await Task.Delay(150).ConfigureAwait(false);
            }

            if (Shell.Current is null)
            {
                return;
            }

            await Shell.Current.GoToAsync(
                nameof(StudyPlayerPage),
                new Dictionary<string, object> { { "Video", video } }).ConfigureAwait(false);
        });
    }

    public async Task HandleNotificationTapByIdAsync(
        string videoId,
        string? title = null,
        string? channelName = null,
        string? thumbnailUrl = null)
    {
        if (string.IsNullOrWhiteSpace(videoId))
        {
            return;
        }

        var resolved = await _mediaService.GetVideoDetailsAsync(videoId).ConfigureAwait(false)
            ?? new StudyVideoItem(
                VideoId: videoId,
                Title: string.IsNullOrWhiteSpace(title) ? "New Study Lecture" : title,
                ChannelName: string.IsNullOrWhiteSpace(channelName) ? "Subscribed Channel" : channelName,
                ChannelId: string.Empty,
                ThumbnailUrl: string.IsNullOrWhiteSpace(thumbnailUrl)
                    ? $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg"
                    : thumbnailUrl,
                Duration: null,
                UploadedAt: DateTimeOffset.UtcNow,
                VideoUrl: $"https://www.youtube.com/watch?v={videoId}");

        await HandleNotificationTapAsync(resolved).ConfigureAwait(false);
    }

    private async Task RunPeriodicLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(StartupDelay, cancellationToken).ConfigureAwait(false);
            await CheckForNewUploadsOnceAsync(cancellationToken).ConfigureAwait(false);

            using var timer = new PeriodicTimer(PollInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await CheckForNewUploadsOnceAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Periodic study upload monitor exited.");
        }
    }

    public void Dispose()
    {
        StopMonitoring();
        _checkGate.Dispose();
    }
}
