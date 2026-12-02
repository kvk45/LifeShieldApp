using LifeShieldApp.Data;
using LifeShieldApp.Models;

namespace LifeShieldApp.Services;

/// <summary>
/// Manages user-editable timestamp bookmarks (hours:minutes:seconds + optional study label)
/// backed by SQLite persistence.
/// </summary>
public interface IStudyBookmarkService
{
    Task<IReadOnlyList<StudyTimestampBookmark>> GetBookmarksAsync(CancellationToken cancellationToken = default);

    Task<StudyTimestampBookmark> SaveBookmarkAsync(
        StudyVideoItem video,
        TimeSpan timestamp,
        string? label,
        CancellationToken cancellationToken = default);

    Task DeleteBookmarkAsync(int bookmarkId, CancellationToken cancellationToken = default);

    Task<bool> HasBookmarksForVideoAsync(string videoId, CancellationToken cancellationToken = default);
}
