namespace LifeShieldApp.Models;

/// <summary>
/// Aggregated feed result with per-channel failure diagnostics so partial outages degrade gracefully.
/// </summary>
public sealed record StudyFeedResult(
    IReadOnlyList<StudyVideoItem> Videos,
    int TotalChannels,
    int SucceededChannels,
    int FailedChannels,
    IReadOnlyList<string> Warnings);
