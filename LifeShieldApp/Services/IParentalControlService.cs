namespace LifeShieldApp.Services;

/// <summary>
/// Manages Parental Shield enforcement across Family DNS (1.1.1.3 / CleanBrowsing),
/// adult domain sinkholing, and YouTube-Restrict: Strict filtering.
/// </summary>
public interface IParentalControlService
{
    bool IsParentalShieldEnabled { get; }

    event EventHandler<bool>? ParentalShieldChanged;

    Task<bool> EnableParentalShieldAsync();

    Task<bool> TryDisableParentalShieldAsync(string reasonTitle = "Unlock Parental Shield");
}
