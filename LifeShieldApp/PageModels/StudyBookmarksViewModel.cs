using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LifeShieldApp.Data;
using LifeShieldApp.Pages;
using LifeShieldApp.Services;

namespace LifeShieldApp.PageModels;

/// <summary>
/// ViewModel for Saved Lectures &amp; Custom Timestamp Bookmarks backed by SQLite (lifeshield_study.db3).
/// </summary>
public sealed partial class StudyBookmarksViewModel : ObservableObject
{
    private readonly IStudyChannelStore _channelStore;
    private readonly IStudyBookmarkService _bookmarkService;

    public ObservableCollection<StudyTimestampBookmark> TimestampBookmarks { get; } = [];
    public ObservableCollection<SavedLecture> Lectures { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    [NotifyPropertyChangedFor(nameof(ShowTimestampBookmarks))]
    public partial bool ShowingHistory { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public bool ShowTimestampBookmarks => !ShowingHistory;

    public string EmptyMessage => ShowingHistory
        ? "No study watch history recorded yet."
        : "No bookmarked timestamps yet. Tap ★ Bookmark inside the player to save a timestamp.";

    public StudyBookmarksViewModel(
        IStudyChannelStore channelStore,
        IStudyBookmarkService bookmarkService)
    {
        _channelStore = channelStore;
        _bookmarkService = bookmarkService;
    }

    [RelayCommand]
    private async Task LoadAsync()
    {
        try
        {
            IsBusy = true;
            if (ShowingHistory)
            {
                var historyRows = await _channelStore.GetWatchHistoryAsync(50).ConfigureAwait(false);
                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    Lectures.Clear();
                    foreach (var row in historyRows)
                    {
                        Lectures.Add(row);
                    }
                }).ConfigureAwait(false);
            }
            else
            {
                var tsBookmarks = await _bookmarkService.GetBookmarksAsync().ConfigureAwait(false);
                var legacySaved = await _channelStore.GetBookmarksAsync().ConfigureAwait(false);

                var combined = new List<StudyTimestampBookmark>(tsBookmarks);
                var coveredVideoIds = tsBookmarks
                    .Select(b => b.VideoId)
                    .ToHashSet(StringComparer.Ordinal);

                // Include any quick-saved cards from the Feed that don't yet have a custom timestamp entry.
                foreach (var saved in legacySaved)
                {
                    if (coveredVideoIds.Add(saved.VideoId))
                    {
                        combined.Add(new StudyTimestampBookmark
                        {
                            Id = -saved.Id, // Negative synthetic ID marks legacy SavedLecture fallback
                            VideoId = saved.VideoId,
                            Title = saved.Title,
                            ChannelName = saved.ChannelName,
                            ChannelId = saved.ChannelId,
                            ThumbnailUrl = saved.ThumbnailUrl,
                            DurationTicks = saved.DurationTicks,
                            VideoUrl = saved.VideoUrl,
                            TimestampSeconds = Math.Max(0, saved.LastWatchedPositionSeconds),
                            Label = string.Empty,
                            CreatedUtc = saved.SavedUtc
                        });
                    }
                }

                await MainThread.InvokeOnMainThreadAsync(() =>
                {
                    TimestampBookmarks.Clear();
                    foreach (var item in combined)
                    {
                        TimestampBookmarks.Add(item);
                    }
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task SelectBookmarksTabAsync()
    {
        ShowingHistory = false;
        await LoadAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task SelectHistoryTabAsync()
    {
        ShowingHistory = true;
        await LoadAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task OpenTimestampBookmarkAsync(StudyTimestampBookmark? bookmark)
    {
        if (bookmark is null)
        {
            return;
        }

        var video = bookmark.ToStudyVideoItem();
        var queue = TimestampBookmarks
            .Where(b => b.VideoId != bookmark.VideoId)
            .DistinctBy(b => b.VideoId)
            .Take(15)
            .Select(b => b.ToStudyVideoItem())
            .ToList();

        await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.GoToAsync(
                nameof(StudyPlayerPage),
                new Dictionary<string, object>
                {
                    { "Video", video },
                    { "StartTimestampSeconds", bookmark.TimestampSeconds },
                    { "Queue", queue }
                })).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task DeleteTimestampBookmarkAsync(StudyTimestampBookmark? bookmark)
    {
        if (bookmark is null)
        {
            return;
        }

        if (bookmark.Id > 0)
        {
            await _bookmarkService.DeleteBookmarkAsync(bookmark.Id).ConfigureAwait(false);
        }
        else
        {
            await _channelStore.RemoveBookmarkAsync(bookmark.VideoId).ConfigureAwait(false);
        }

        await LoadAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task OpenLectureAsync(SavedLecture? lecture)
    {
        if (lecture is null)
        {
            return;
        }

        var video = lecture.ToStudyVideoItem();
        var queue = Lectures
            .Where(l => l.VideoId != lecture.VideoId)
            .Take(15)
            .Select(l => l.ToStudyVideoItem())
            .ToList();

        var navParams = new Dictionary<string, object>
        {
            { "Video", video },
            { "Queue", queue }
        };

        if (lecture.LastWatchedPositionSeconds > 2)
        {
            navParams["StartTimestampSeconds"] = lecture.LastWatchedPositionSeconds;
        }

        await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.GoToAsync(nameof(StudyPlayerPage), navParams)).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task RemoveBookmarkAsync(SavedLecture? lecture)
    {
        if (lecture is null)
        {
            return;
        }

        await _channelStore.RemoveBookmarkAsync(lecture.VideoId).ConfigureAwait(false);
        await LoadAsync().ConfigureAwait(false);
    }
}
