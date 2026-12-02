using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LifeShieldApp.Models;
using LifeShieldApp.Services.Sharing;
using LifeShieldApp.Pages;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

public sealed partial class LocalMediaViewModel : ObservableObject
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".mov", ".m4v", ".avi"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".flac", ".wav"
    };

    private readonly IP2PShareService _shareService;
    private readonly ILogger<LocalMediaViewModel> _logger;
    private readonly ConcurrentDictionary<string, PeerDiscoveryDevice> _peerMap = new(StringComparer.Ordinal);

    private CancellationTokenSource? _discoveryCts;
    private CancellationTokenSource? _transferCts;
    private string _activeSharePayloadJson = string.Empty;
    private bool _handlingQrDetection;
    private readonly List<LocalMediaFileItem> _allScannedFiles = [];

    public ObservableCollection<LocalMediaFileItem> LocalFiles { get; } = [];
    public ObservableCollection<PeerDiscoveryDevice> DiscoveredPeers { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAllFilterSelected))]
    [NotifyPropertyChangedFor(nameof(IsVideoFilterSelected))]
    [NotifyPropertyChangedFor(nameof(IsAudioFilterSelected))]
    public partial LocalMediaFilterMode FilterMode { get; set; } = LocalMediaFilterMode.All;

    public bool IsAllFilterSelected => FilterMode == LocalMediaFilterMode.All;

    public bool IsVideoFilterSelected => FilterMode == LocalMediaFilterMode.VideoOnly;

    public bool IsAudioFilterSelected => FilterMode == LocalMediaFilterMode.AudioOnly;

    [ObservableProperty]
    public partial bool IsScanningFiles { get; set; }

    [ObservableProperty]
    public partial int SelectedCount { get; set; }

    [ObservableProperty]
    public partial bool IsSharingActive { get; set; }

    [ObservableProperty]
    public partial ImageSource? QrCodeImage { get; set; }

    [ObservableProperty]
    public partial string ShareSummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsReceivePanelVisible { get; set; }

    [ObservableProperty]
    public partial bool IsQrScannerActive { get; set; }

    [ObservableProperty]
    public partial bool IsTransferring { get; set; }

    [ObservableProperty]
    public partial double TransferProgress { get; set; }

    [ObservableProperty]
    public partial string TransferStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ManualPayloadInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusMessage { get; set; } =
        "Select device media files to play offline or share high-speed over Wi-Fi (QR or Zero-Camera LAN).";

    public LocalMediaViewModel(
        IP2PShareService shareService,
        ILogger<LocalMediaViewModel> logger)
    {
        _shareService = shareService;
        _logger = logger;
    }

    [RelayCommand]
    private async Task ScanDeviceMediaAsync()
    {
        if (IsScanningFiles)
        {
            return;
        }

        try
        {
            IsScanningFiles = true;
            StatusMessage = "Scanning local device media & LifeShield folders...";

            await RequestMediaPermissionsIfNeededAsync().ConfigureAwait(false);

            var scanned = await Task.Run(CollectDeviceMediaFiles).ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                var existingPaths = _allScannedFiles
                    .Where(x => x.IsSelected)
                    .Select(x => x.FilePath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var old in _allScannedFiles)
                {
                    old.PropertyChanged -= OnFileSelectionChanged;
                }
                _allScannedFiles.Clear();

                foreach (var item in scanned)
                {
                    item.IsSelected = existingPaths.Contains(item.FilePath);
                    item.PropertyChanged += OnFileSelectionChanged;
                    _allScannedFiles.Add(item);
                }

                ApplyActiveMediaFilter();
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Device media scan failed.");
            await MainThread.InvokeOnMainThreadAsync(() =>
                StatusMessage = $"Scan warning: {ex.Message}").ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsScanningFiles = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task PickExtraFilesAsync()
    {
        try
        {
            var customFileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
            {
                { DevicePlatform.WinUI, new[] { ".mp4", ".mkv", ".webm", ".mov", ".mp3", ".m4a", ".aac" } },
                { DevicePlatform.Android, new[] { "video/*", "audio/*" } },
                { DevicePlatform.iOS, new[] { "public.movie", "public.audio" } },
                { DevicePlatform.MacCatalyst, new[] { "public.movie", "public.audio" } }
            });

            var picked = await FilePicker.Default.PickMultipleAsync(new PickOptions
            {
                PickerTitle = "Choose Video or Audio Files",
                FileTypes = customFileTypes
            });

            if (picked is null)
            {
                return;
            }

            int added = 0;
            foreach (var file in picked)
            {
                string path = file.FullPath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    continue;
                }

                if (LocalFiles.Any(x => x.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                string ext = Path.GetExtension(path);
                bool isAudio = AudioExtensions.Contains(ext);
                var item = new LocalMediaFileItem(path, "Picked File", new FileInfo(path).Length, isAudio)
                {
                    IsSelected = true
                };
                item.PropertyChanged += OnFileSelectionChanged;
                _allScannedFiles.Insert(0, item);
                added++;
            }

            if (added > 0)
            {
                ApplyActiveMediaFilter();
                StatusMessage = $"Added and selected {added} file(s) from device.";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FilePicker failed.");
            StatusMessage = $"Could not pick files: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleSelectAll()
    {
        bool selectAll = SelectedCount < LocalFiles.Count;
        foreach (var file in LocalFiles)
        {
            file.IsSelected = selectAll;
        }
        UpdateSelectedCount();
    }

    [RelayCommand]
    private void SelectFilter(string? filterKey)
    {
        FilterMode = filterKey?.ToLowerInvariant() switch
        {
            "video" => LocalMediaFilterMode.VideoOnly,
            "audio" => LocalMediaFilterMode.AudioOnly,
            _ => LocalMediaFilterMode.All
        };
        ApplyActiveMediaFilter();
    }

    [RelayCommand]
    private async Task PlayFilteredQueueAsync()
    {
        var first = LocalFiles.FirstOrDefault(f => File.Exists(f.FilePath));
        if (first is null)
        {
            StatusMessage = "No matching local media files to play in this filter.";
            return;
        }

        await PlayLocalFileAsync(first);
    }

    private void ApplyActiveMediaFilter()
    {
        IEnumerable<LocalMediaFileItem> filtered = FilterMode switch
        {
            LocalMediaFilterMode.VideoOnly => _allScannedFiles.Where(f => !f.IsAudioOnly),
            LocalMediaFilterMode.AudioOnly => _allScannedFiles.Where(f => f.IsAudioOnly),
            _ => _allScannedFiles
        };

        LocalFiles.Clear();
        foreach (var item in filtered)
        {
            LocalFiles.Add(item);
        }

        UpdateSelectedCount();
        string label = FilterMode switch
        {
            LocalMediaFilterMode.VideoOnly => "Video (MP4)",
            LocalMediaFilterMode.AudioOnly => "Audio (MP3)",
            _ => "All Media"
        };
        StatusMessage = LocalFiles.Count == 0
            ? $"No {label} files found. Switch filter or tap '+ Pick' to browse."
            : $"Showing {LocalFiles.Count} {label} file(s).";
    }

    [RelayCommand]
    private async Task PlayLocalFileAsync(LocalMediaFileItem? item)
    {
        if (item is null || !File.Exists(item.FilePath))
        {
            StatusMessage = "File not found on disk.";
            return;
        }

        var selectedOffline = LocalMediaCinemaViewModel.FromLocalFileItem(item);
        var masterPlaylist = _allScannedFiles
            .Where(f => File.Exists(f.FilePath))
            .Select(LocalMediaCinemaViewModel.FromLocalFileItem)
            .ToList();

        var navParams = new Dictionary<string, object>
        {
            { "SelectedItem", selectedOffline },
            { "Playlist", masterPlaylist },
            { "FilterMode", FilterMode }
        };

        await MainThread.InvokeOnMainThreadAsync(() =>
            Shell.Current.GoToAsync(nameof(LocalMediaCinemaPage), navParams));
    }

    [RelayCommand]
    private async Task StartShareSelectedAsync()
    {
        var selectedPaths = LocalFiles
            .Where(f => f.IsSelected && File.Exists(f.FilePath))
            .Select(f => f.FilePath)
            .ToArray();

        if (selectedPaths.Length == 0)
        {
            StatusMessage = "Check one or more media files first to share.";
            return;
        }

        try
        {
            IsReceivePanelVisible = false;
            IsQrScannerActive = false;
            StopPeerDiscovery();

            var session = await _shareService.StartSharingAsync(selectedPaths).ConfigureAwait(false);
            _activeSharePayloadJson = session.PayloadJson;

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                QrCodeImage = ImageSource.FromStream(() => new MemoryStream(session.QrPngBytes));
                ShareSummaryText =
                    $"Broadcasting Wi-Fi HTTP + UDP {LanP2PShareService.DiscoveryUdpPort} • {session.Payload.SummaryDisplay}";
                IsSharingActive = true;
                StatusMessage = "Sharing active! Receiver can tap your device card (Zero-Camera LAN) or scan the QR code.";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start sharing session.");
            await MainThread.InvokeOnMainThreadAsync(() =>
                StatusMessage = $"Share failed to start: {ex.Message}").ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task CopySharePayloadAsync()
    {
        if (string.IsNullOrWhiteSpace(_activeSharePayloadJson))
        {
            return;
        }

        await Clipboard.Default.SetTextAsync(_activeSharePayloadJson);
        StatusMessage = "Share token JSON copied to clipboard.";
    }

    [RelayCommand]
    private async Task StopSharingAsync()
    {
        await _shareService.StopSharingAsync().ConfigureAwait(false);
        _activeSharePayloadJson = string.Empty;

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            IsSharingActive = false;
            QrCodeImage = null;
            ShareSummaryText = string.Empty;
            StatusMessage = "P2P sharing stopped.";
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task OpenReceiveModeAsync()
    {
        if (IsSharingActive)
        {
            await StopSharingAsync().ConfigureAwait(false);
        }

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            IsReceivePanelVisible = !IsReceivePanelVisible;
            if (!IsReceivePanelVisible)
            {
                IsQrScannerActive = false;
                StopPeerDiscovery();
                StatusMessage = "Closed P2P Receive mode.";
            }
            else
            {
                StartPeerDiscovery();
                StatusMessage = $"Listening for nearby LifeShield senders on UDP {LanP2PShareService.DiscoveryUdpPort}...";
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task ToggleQrCameraAsync()
    {
        if (IsQrScannerActive)
        {
            IsQrScannerActive = false;
            return;
        }

        var camStatus = await Permissions.RequestAsync<Permissions.Camera>();
        if (camStatus != PermissionStatus.Granted)
        {
            StatusMessage = "Camera permission denied. Use Zero-Camera Nearby LAN discovery or paste the Share JSON below.";
            return;
        }

        _handlingQrDetection = false;
        IsQrScannerActive = true;
        StatusMessage = "Point camera at the sender's LifeShield QR code.";
    }

    [RelayCommand]
    private Task ReceiveFromPeerAsync(PeerDiscoveryDevice? peer) =>
        peer is null ? Task.CompletedTask : ReceiveFromPayloadAsync(peer.PayloadJson, peer.DeviceName);

    [RelayCommand]
    private Task ReceiveFromManualPayloadAsync()
    {
        if (string.IsNullOrWhiteSpace(ManualPayloadInput))
        {
            StatusMessage = "Paste a Share JSON payload first, or tap a discovered nearby device.";
            return Task.CompletedTask;
        }

        return ReceiveFromPayloadAsync(ManualPayloadInput.Trim(), "Manual Payload");
    }

    public async Task HandleScannedQrAsync(string qrText)
    {
        if (_handlingQrDetection || string.IsNullOrWhiteSpace(qrText))
        {
            return;
        }

        _handlingQrDetection = true;
        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsQrScannerActive = false;
                StatusMessage = "QR code detected! Connecting over Wi-Fi...";
            }).ConfigureAwait(false);

            await ReceiveFromPayloadAsync(qrText.Trim(), "QR Sender").ConfigureAwait(false);
        }
        finally
        {
            _handlingQrDetection = false;
        }
    }

    private async Task ReceiveFromPayloadAsync(string payloadJson, string peerLabel)
    {
        _transferCts?.Cancel();
        _transferCts?.Dispose();
        _transferCts = new CancellationTokenSource();
        var ct = _transferCts.Token;

        try
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsTransferring = true;
                TransferProgress = 0;
                TransferStatusText = $"Connecting to {peerLabel}...";
            }).ConfigureAwait(false);

            var progress = new Progress<P2PTransferProgress>(p =>
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    TransferProgress = p.FileProgress;
                    TransferStatusText = $"[{p.CurrentFileIndex}/{p.TotalFiles}] {p.FileName} ({p.FileProgress * 100:0}%)";
                });
            });

            var savedPaths = await _shareService
                .ReceiveFromPayloadAsync(payloadJson, progress, ct)
                .ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsTransferring = false;
                TransferProgress = 1.0;
                TransferStatusText = $"Received {savedPaths.Count} file(s) from {peerLabel}!";
                StatusMessage = $"Saved {savedPaths.Count} shared file(s) to LifeShield_Shared folder.";
            }).ConfigureAwait(false);

            await ScanDeviceMediaAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsTransferring = false;
                StatusMessage = "Transfer cancelled.";
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "P2P receive failed from {Peer}", peerLabel);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsTransferring = false;
                StatusMessage = $"Receive failed: {ex.Message}";
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void CancelTransfer()
    {
        _transferCts?.Cancel();
    }

    public void OnPageDisappearing()
    {
        IsQrScannerActive = false;
        StopPeerDiscovery();
    }

    private void StartPeerDiscovery()
    {
        StopPeerDiscovery();
        _peerMap.Clear();
        DiscoveredPeers.Clear();

        _discoveryCts = new CancellationTokenSource();
        var ct = _discoveryCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await _shareService.StartDiscoveryAsync(device =>
                {
                    _peerMap[device.SessionId] = device;
                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        var ordered = _peerMap.Values
                            .Where(p => DateTimeOffset.UtcNow - p.LastSeenUtc < TimeSpan.FromSeconds(12))
                            .OrderByDescending(p => p.LastSeenUtc)
                            .ToList();

                        DiscoveredPeers.Clear();
                        foreach (var p in ordered)
                        {
                            DiscoveredPeers.Add(p);
                        }
                    });
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on stop
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Discovery listener stopped.");
            }
        }, ct);
    }

    private void StopPeerDiscovery()
    {
        var cts = _discoveryCts;
        _discoveryCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void OnFileSelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocalMediaFileItem.IsSelected))
        {
            UpdateSelectedCount();
        }
    }

    private void UpdateSelectedCount()
    {
        SelectedCount = LocalFiles.Count(f => f.IsSelected);
    }

    private static async Task RequestMediaPermissionsIfNeededAsync()
    {
        try
        {
            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                await Permissions.RequestAsync<Permissions.StorageRead>().ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch
        {
            // Continue with app-accessible directories
        }
    }

    private static List<LocalMediaFileItem> CollectDeviceMediaFiles()
    {
        var roots = new List<(string Label, string Dir)>();

#if WINDOWS
        AddIfExists(roots, "Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        AddIfExists(roots, "Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        AddIfExists(roots, "Downloads", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
#elif ANDROID
#pragma warning disable CA1422
        AddIfExists(roots, "Movies", Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryMovies)?.AbsolutePath);
        AddIfExists(roots, "Music", Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryMusic)?.AbsolutePath);
        AddIfExists(roots, "Downloads", Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryDownloads)?.AbsolutePath);
#pragma warning restore CA1422
#endif

        AddIfExists(roots, "LifeShield Vault", Path.Combine(FileSystem.AppDataDirectory, "Vault"));
        AddIfExists(roots, "Shared Folder", Path.Combine(FileSystem.AppDataDirectory, "LifeShield_Shared"));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collected = new List<LocalMediaFileItem>();

        foreach (var (label, dir) in roots)
        {
            EnumerateMediaRecursive(dir, label, depth: 0, seen, collected);
        }

        return collected
            .OrderByDescending(f => File.GetLastWriteTimeUtc(f.FilePath))
            .Take(250)
            .ToList();
    }

    private static void AddIfExists(List<(string Label, string Dir)> roots, string label, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            roots.Add((label, path));
        }
    }

    private static void EnumerateMediaRecursive(
        string directory,
        string label,
        int depth,
        HashSet<string> seen,
        List<LocalMediaFileItem> results)
    {
        if (depth > 3 || results.Count >= 250)
        {
            return;
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(directory))
            {
                if (!seen.Add(file))
                {
                    continue;
                }

                string ext = Path.GetExtension(file);
                bool isVideo = VideoExtensions.Contains(ext);
                bool isAudio = AudioExtensions.Contains(ext);
                if (!isVideo && !isAudio)
                {
                    continue;
                }

                var info = new FileInfo(file);
                if (info.Length <= 0)
                {
                    continue;
                }

                results.Add(new LocalMediaFileItem(file, label, info.Length, isAudio));
                if (results.Count >= 250)
                {
                    return;
                }
            }

            foreach (string subDir in Directory.EnumerateDirectories(directory))
            {
                string name = Path.GetFileName(subDir);
                if (name.StartsWith('.'))
                {
                    continue;
                }
                EnumerateMediaRecursive(subDir, label, depth + 1, seen, results);
            }
        }
        catch
        {
            // Skip restricted directories safely
        }
    }
}
