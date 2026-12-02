namespace LifeShieldApp.Services;

/// <summary>
/// Loopback HTTP Range streaming proxy that preserves platform-specific User-Agent / Referer headers
/// and transparently recovers from YouTube chunk throttling or premature TCP EOFs.
/// </summary>
public interface ILocalMediaStreamProxy : IDisposable
{
    string RegisterStream(
        string remoteUrl,
        string userAgent,
        string contentType = "video/mp4",
        long knownContentLength = 0);
}
