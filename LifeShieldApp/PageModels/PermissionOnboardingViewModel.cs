using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LifeShieldApp.PageModels;

/// <summary>
/// ViewModel guiding first-launch users through transparent Storage, Notification, and Local Network permission requests.
/// </summary>
public sealed partial class PermissionOnboardingViewModel : ObservableObject
{
    public const string OnboardingCompletedPreferenceKey = "HasCompletedPermissionOnboarding";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StorageStatusText))]
    [NotifyPropertyChangedFor(nameof(StorageStatusColor))]
    public partial bool IsStorageGranted { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NotificationStatusText))]
    [NotifyPropertyChangedFor(nameof(NotificationStatusColor))]
    public partial bool IsNotificationGranted { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NetworkStatusText))]
    [NotifyPropertyChangedFor(nameof(NetworkStatusColor))]
    public partial bool IsNetworkGranted { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    public partial bool IsBusy { get; set; }

    public bool IsNotBusy => !IsBusy;

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    public string StorageStatusText => IsStorageGranted ? "GRANTED" : "PENDING";
    public Color StorageStatusColor => IsStorageGranted ? Color.FromArgb("#22C55E") : Color.FromArgb("#F59E0B");

    public string NotificationStatusText => IsNotificationGranted ? "GRANTED" : "PENDING";
    public Color NotificationStatusColor => IsNotificationGranted ? Color.FromArgb("#22C55E") : Color.FromArgb("#F59E0B");

    public string NetworkStatusText => IsNetworkGranted ? "GRANTED" : "PENDING";
    public Color NetworkStatusColor => IsNetworkGranted ? Color.FromArgb("#22C55E") : Color.FromArgb("#F59E0B");

    public async Task InitializeAsync()
    {
        await RefreshPermissionStatusesAsync();
    }

    [RelayCommand]
    private async Task RefreshPermissionStatusesAsync()
    {
        bool storageWrite = await SafeCheckAsync<Permissions.StorageWrite>();
        bool storageRead = await SafeCheckAsync<Permissions.StorageRead>();
        bool notifications = await SafeCheckAsync<Permissions.PostNotifications>();
        bool nearbyWifi = await SafeCheckAsync<Permissions.NearbyWifiDevices>();

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            IsStorageGranted = storageWrite && storageRead;
            IsNotificationGranted = notifications;
            IsNetworkGranted = nearbyWifi;
        });
    }

    [RelayCommand]
    private async Task GrantPermissionsAndStartAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            IsBusy = true;
            StatusMessage = "Requesting permissions...";

            bool writeOk = await SafeRequestAsync<Permissions.StorageWrite>();
            bool readOk = await SafeRequestAsync<Permissions.StorageRead>();
            bool notifyOk = await SafeRequestAsync<Permissions.PostNotifications>();
            bool wifiOk = await SafeRequestAsync<Permissions.NearbyWifiDevices>();

            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                IsStorageGranted = writeOk && readOk;
                IsNotificationGranted = notifyOk;
                IsNetworkGranted = wifiOk;
            });

            Preferences.Default.Set(OnboardingCompletedPreferenceKey, true);
            await NavigateToStudyFeedAsync();
        }
        catch (Exception ex)
        {
            await MainThread.InvokeOnMainThreadAsync(() =>
                StatusMessage = $"Permission prompt notice: {ex.Message}");
        }
        finally
        {
            await MainThread.InvokeOnMainThreadAsync(() => IsBusy = false);
        }
    }

    [RelayCommand]
    private async Task SkipForNowAsync()
    {
        if (IsBusy)
        {
            return;
        }

        Preferences.Default.Set(OnboardingCompletedPreferenceKey, true);
        await NavigateToStudyFeedAsync();
    }

    private static async Task NavigateToStudyFeedAsync()
    {
        await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (Shell.Current is not null)
            {
                if (Shell.Current.Navigation.NavigationStack.Count > 1)
                {
                    await Shell.Current.GoToAsync("..");
                }
                else
                {
                    await Shell.Current.GoToAsync($"//{nameof(StudyFeedPage)}");
                }
                return;
            }

            if (Application.Current?.Windows.FirstOrDefault() is { } window)
            {
                window.Page = new AppShell();
                if (Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync($"//{nameof(StudyFeedPage)}");
                }
            }
        });
    }

    private static async Task<bool> SafeCheckAsync<TPermission>() where TPermission : Permissions.BasePermission, new()
    {
        try
        {
            PermissionStatus status = await MainThread.InvokeOnMainThreadAsync(Permissions.CheckStatusAsync<TPermission>);
            return status == PermissionStatus.Granted;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> SafeRequestAsync<TPermission>() where TPermission : Permissions.BasePermission, new()
    {
        try
        {
            PermissionStatus current = await MainThread.InvokeOnMainThreadAsync(Permissions.CheckStatusAsync<TPermission>);
            if (current == PermissionStatus.Granted)
            {
                return true;
            }

            PermissionStatus requested = await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<TPermission>);
            return requested == PermissionStatus.Granted;
        }
        catch
        {
            return false;
        }
    }
}
