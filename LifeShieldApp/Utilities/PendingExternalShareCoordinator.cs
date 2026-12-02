namespace LifeShieldApp.Utilities;

/// <summary>
/// Coordinates URLs shared from Android ACTION_SEND intents or Windows protocol/CLI activation
/// so StudyUrlStreamPage receives and auto-extracts them cleanly even across cold startups.
/// </summary>
public static class PendingExternalShareCoordinator
{
    private static readonly object SyncRoot = new();
    private static string? _pendingUrl;

    public static void EnqueueAndNavigate(string? rawTextOrUrl)
    {
        string? extracted = MediaFormatters.ExtractFirstHttpUrl(rawTextOrUrl);
        if (string.IsNullOrWhiteSpace(extracted))
        {
            return;
        }

        lock (SyncRoot)
        {
            _pendingUrl = extracted;
        }

        MainThread.BeginInvokeOnMainThread(async () =>
        {
            for (int i = 0; i < 20 && Shell.Current is null; i++)
            {
                await Task.Delay(150);
            }

            if (Shell.Current is null)
            {
                return;
            }

            await Shell.Current.GoToAsync($"///StudyUrlStreamPage?ExternalUrl={Uri.EscapeDataString(extracted)}");
        });
    }

    public static string? ConsumePendingUrl()
    {
        lock (SyncRoot)
        {
            string? url = _pendingUrl;
            _pendingUrl = null;
            return url;
        }
    }
}
