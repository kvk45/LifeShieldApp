using CommunityToolkit.Mvvm.ComponentModel;

namespace LifeShieldApp.Models;

public sealed partial class LocalMediaFileItem : ObservableObject
{
    public string FilePath { get; }
    public string FileName { get; }
    public string ExtensionBadge { get; }
    public string SourceLocation { get; }
    public long SizeBytes { get; }
    public bool IsAudioOnly { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public string MetadataDisplay =>
        $"{ExtensionBadge} • {MediaFormatters.FormatBytes(SizeBytes)} • {SourceLocation}";

    public LocalMediaFileItem(
        string filePath,
        string sourceLocation,
        long sizeBytes,
        bool isAudioOnly)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        ExtensionBadge = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(ExtensionBadge))
        {
            ExtensionBadge = isAudioOnly ? "AUDIO" : "VIDEO";
        }
        SourceLocation = sourceLocation;
        SizeBytes = sizeBytes;
        IsAudioOnly = isAudioOnly;
    }
}
