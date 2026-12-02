namespace LifeShieldApp.Models;

/// <summary>
/// Network-free descriptor for a local device file or downloaded vault item played in LocalMediaCinemaPage.
/// </summary>
public sealed record OfflineMediaItem(
    string Title,
    string FileName,
    string LocalFilePath,
    string SourceLabel,
    bool IsAudioOnly,
    long FileSizeBytes,
    string QualityLabel = "Offline")
{
    public string SizeDisplay => FileSizeBytes switch
    {
        <= 0 => "0 B",
        < 1024 => $"{FileSizeBytes} B",
        < 1024 * 1024 => $"{FileSizeBytes / 1024.0:0.0} KB",
        < 1024L * 1024 * 1024 => $"{FileSizeBytes / (1024.0 * 1024.0):0.0} MB",
        _ => $"{FileSizeBytes / (1024.0 * 1024.0 * 1024.0):0.00} GB"
    };

    public string MetadataDisplay => $"{QualityLabel} • {SizeDisplay} • {SourceLabel}";
}
