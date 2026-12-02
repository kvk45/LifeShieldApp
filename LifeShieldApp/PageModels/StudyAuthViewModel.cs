using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LifeShieldApp.Models;
using LifeShieldApp.Services;
using Microsoft.Extensions.Logging;

namespace LifeShieldApp.PageModels;

/// <summary>
/// ViewModel for the dedicated Auth &amp; Sync Hub (Google OAuth loopback/WebAuthenticator, OPML import, and channel CRUD).
/// </summary>
public sealed partial class StudyAuthViewModel : ObservableObject
{
    private readonly IGoogleAuthService _googleAuthService;
    private readonly IStudyChannelStore _channelStore;
    private readonly IStudyMediaService _mediaService;
    private readonly ILogger<StudyAuthViewModel> _logger;

    public ObservableCollection<SubscribedChannel> Channels { get; } = [];

    [ObservableProperty]
    public partial string GoogleClientId { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GoogleButtonText))]
    public partial bool IsGoogleSignedIn { get; set; }

    [ObservableProperty]
    public partial string NewChannelIdentifier { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsEmbeddedWebViewVisible { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Connect your Google account or import an OPML/XML file.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorBanner { get; set; }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorBanner);

    public string GoogleButtonText => IsGoogleSignedIn ? "Sync Google Subscriptions" : "Sign In with Google";

    public StudyAuthViewModel(
        IGoogleAuthService googleAuthService,
        IStudyChannelStore channelStore,
        IStudyMediaService mediaService,
        ILogger<StudyAuthViewModel> logger)
    {
        _googleAuthService = googleAuthService;
        _channelStore = channelStore;
        _mediaService = mediaService;
        _logger = logger;

        GoogleClientId = _googleAuthService.ConfiguredClientId;
        IsGoogleSignedIn = _googleAuthService.IsSignedIn;
    }

    partial void OnGoogleClientIdChanged(string value)
    {
        _googleAuthService.ConfiguredClientId = value;
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        await LoadChannelsAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private void OpenEmbeddedWebView()
    {
        ErrorBanner = null;
        IsEmbeddedWebViewVisible = true;
    }

    [RelayCommand]
    private void CloseEmbeddedWebView()
    {
        IsEmbeddedWebViewVisible = false;
    }

    [RelayCommand]
    private async Task CompleteEmbeddedWebViewLoginAsync(string? cookies)
    {
        try
        {
            IsBusy = true;
            var result = await _googleAuthService.SaveWebViewSessionAsync(cookies ?? string.Empty).ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                IsEmbeddedWebViewVisible = false;
                IsGoogleSignedIn = _googleAuthService.IsSignedIn;

                if (!result.Success)
                {
                    ErrorBanner = result.Message;
                    await ShowAlertAsync("WebView Sign-In", result.Message).ConfigureAwait(false);
                    return;
                }

                StatusMessage = result.Message;
            }).ConfigureAwait(false);

            if (result.Success)
            {
                await LoadChannelsAsync().ConfigureAwait(false);
                await MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync("//StudyFeedPage")).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Embedded WebView login capture failed.");
            await MainThread.InvokeOnMainThreadAsync(() => ErrorBanner = ex.Message).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task SignInGoogleAsync()
    {
        try
        {
            Debug.WriteLine("[StudyAuthViewModel] SignInGoogleCommand invoked.");
            IsBusy = true;
            ErrorBanner = null;
            StatusMessage = "Connecting Google account (youtube.readonly)...";

            var result = await _googleAuthService.SignInAndSyncSubscriptionsAsync().ConfigureAwait(false);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsGoogleSignedIn = _googleAuthService.IsSignedIn;
                if (!result.Success)
                {
                    ErrorBanner = result.Message;
                    StatusMessage = "Google sync not completed.";
                }
                else
                {
                    StatusMessage = result.Message;
                }
            }).ConfigureAwait(false);

            if (result.Success)
            {
                await LoadChannelsAsync().ConfigureAwait(false);
                await MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync("//StudyFeedPage")).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[StudyAuthViewModel] SignInGoogleCommand failed: {ex}");
            _logger.LogError(ex, "SignInGoogleCommand failed unexpectedly.");
            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                ErrorBanner = ex.Message;
                await ShowAlertAsync("Sign In Status", ex.Message).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task ImportOpmlAsync()
    {
        try
        {
            var opmlFileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
            {
                { DevicePlatform.WinUI, new[] { ".opml", ".xml" } },
                { DevicePlatform.Android, new[] { "text/xml", "application/xml", "text/x-opml", "application/octet-stream" } },
                { DevicePlatform.iOS, new[] { "public.xml", "public.opml", "public.plain-text" } },
                { DevicePlatform.MacCatalyst, new[] { "public.xml", "public.opml", "public.plain-text" } }
            });

            var fileResult = await MainThread.InvokeOnMainThreadAsync(async () =>
                await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = "Select YouTube OPML / XML Subscriptions File",
                    FileTypes = opmlFileTypes
                }).ConfigureAwait(false)).ConfigureAwait(false);

            if (fileResult is null)
            {
                return;
            }

            IsBusy = true;
            ErrorBanner = null;
            await using var stream = await fileResult.OpenReadAsync().ConfigureAwait(false);
            var importResult = await _googleAuthService.ImportSubscriptionsFromOpmlAsync(stream).ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                if (!importResult.Success)
                {
                    ErrorBanner = importResult.Message;
                    await ShowAlertAsync("Import Subscriptions", importResult.Message).ConfigureAwait(false);
                }
                else
                {
                    StatusMessage = importResult.Message;
                }
            }).ConfigureAwait(false);

            if (importResult.Success)
            {
                await LoadChannelsAsync().ConfigureAwait(false);
                await MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync("//StudyFeedPage")).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OPML file import failed.");
            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                ErrorBanner = $"OPML import failed: {ex.Message}";
                await ShowAlertAsync("Import Subscriptions", $"OPML import failed: {ex.Message}").ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task AddChannelAsync()
    {
        var input = NewChannelIdentifier?.Trim();
        if (string.IsNullOrWhiteSpace(input))
        {
            ErrorBanner = "Enter a YouTube @handle, UC... channel ID, or channel URL.";
            return;
        }

        try
        {
            IsBusy = true;
            ErrorBanner = null;
            StatusMessage = $"Resolving channel {input}...";

            var resolved = await _mediaService.ResolveChannelAsync(input).ConfigureAwait(false);
            await _channelStore.UpsertChannelAsync(resolved).ConfigureAwait(false);

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                NewChannelIdentifier = string.Empty;
                StatusMessage = $"Following {resolved.DisplayName}.";
            }).ConfigureAwait(false);

            await LoadChannelsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to add channel {Identifier}", input);
            await MainThread.InvokeOnMainThreadAsync(() => ErrorBanner = $"Could not add channel: {ex.Message}").ConfigureAwait(false);
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private async Task ToggleChannelEnabledAsync(SubscribedChannel? channel)
    {
        if (channel is null)
        {
            return;
        }

        await _channelStore.SetChannelEnabledAsync(channel.Id, !channel.IsEnabled).ConfigureAwait(false);
        await LoadChannelsAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task RemoveChannelAsync(SubscribedChannel? channel)
    {
        if (channel is null)
        {
            return;
        }

        await _channelStore.DeleteChannelAsync(channel.Id).ConfigureAwait(false);
        await LoadChannelsAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private Task GoToFeedAsync() =>
        MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync("//StudyFeedPage"));

    [RelayCommand]
    private void DismissError() => ErrorBanner = null;

    private async Task LoadChannelsAsync()
    {
        var list = await _channelStore.GetAllChannelsAsync().ConfigureAwait(false);
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            Channels.Clear();
            foreach (var c in list)
            {
                Channels.Add(c);
            }
        }).ConfigureAwait(false);
    }

    private static Task ShowAlertAsync(string title, string message) =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            var page = Application.Current?.Windows.FirstOrDefault()?.Page;
            if (page is not null)
            {
                await page.DisplayAlertAsync(title, message, "OK");
            }
        });
}
