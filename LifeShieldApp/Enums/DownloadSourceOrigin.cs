namespace LifeShieldApp.Enums;

/// <summary>
/// Segregates downloaded media vaults strictly by source origin (YouTube Lecture vs External Web/Social URL).
/// </summary>
public enum DownloadSourceOrigin
{
    YouTubeLecture = 0,
    WebUrlStream = 1
}
