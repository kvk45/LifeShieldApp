using System.Diagnostics;
using CommunityToolkit.Maui;
using LifeShieldApp.Services;
using LifeShieldApp.Services.Dns;
using LifeShieldApp.Services.Download;
using LifeShieldApp.Services.Sharing;
using LifeShieldApp.PageModels;
using LifeShieldApp.Pages;
using Microsoft.Extensions.Logging;
using ZXing.Net.Maui.Controls;

namespace LifeShieldApp;

public static class MauiProgram
{
    private static int _exceptionHandlersRegistered;

    public static MauiApp CreateMauiApp()
    {
        RegisterGlobalExceptionHandlers();

        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseMauiCommunityToolkitMediaElement(isAndroidForegroundServiceEnabled: true)
            .UseBarcodeReader()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

#if DEBUG
        builder.Logging.AddDebug();
#endif

        // Pillar A: System-Wide DNS Sinkhole Engine & SQLite Persistence
        builder.Services.AddSingleton<IDnsStore, SqliteDnsStore>();
        builder.Services.AddSingleton<DnsResponseCache>();
        builder.Services.AddSingleton<IFilterEngine, DnsFilterEngine>();
        builder.Services.AddSingleton<IDnsUpstreamResolver, DnsUpstreamDoHResolver>();
        builder.Services.AddSingleton<IDnsPacketInterceptionEngine, DnsPacketInterceptionEngine>();
        builder.Services.AddSingleton<DnsFeedUpdaterService>();

        // Pillar B: Zero-Ad Study Mode Media, Auth, Channel Persistence, Downloads & Upload Monitor
        builder.Services.AddSingleton<IStudyChannelStore, SqliteStudyChannelStore>();
        builder.Services.AddSingleton<IStudyBookmarkService, StudyBookmarkService>();
        builder.Services.AddSingleton<ILocalMediaStreamProxy, LocalMediaStreamProxy>();
        builder.Services.AddSingleton<IStudyMediaService, YoutubeExplodeStudyMediaService>();
        builder.Services.AddSingleton<IGoogleAuthService, GoogleAuthService>();
        builder.Services.AddSingleton<IStudyNotificationService, StudyNotificationService>();
        builder.Services.AddSingleton<IStudyMediaDownloadService, StudyMediaDownloadService>();
        builder.Services.AddSingleton<IVaultEncryptionService, VaultEncryptionService>();
        builder.Services.AddSingleton<IAppIntegritySecurityService, AppIntegritySecurityService>();
        builder.Services.AddSingleton<IBiometricAuthService, BiometricAuthService>();
        builder.Services.AddSingleton<IParentalControlService, ParentalControlService>();

        // Platform-Specific Network Tunnel, Background Audio, Platform Capabilities & Notification Adapters
#if ANDROID
        builder.Services.AddSingleton<IPlatformService, LifeShieldApp.Platforms.Android.AndroidPlatformService>();
        builder.Services.AddSingleton<IVpnTunnelManager, LifeShieldApp.Platforms.Android.AndroidVpnTunnelManager>();
        builder.Services.AddSingleton<IBackgroundAudioPolicyService, LifeShieldApp.Platforms.Android.StudyAudioPolicyService>();
        builder.Services.AddSingleton<ILocalStudyNotifier, LifeShieldApp.Platforms.Android.AndroidStudyNotifier>();
#elif IOS
        builder.Services.AddSingleton<IPlatformService, LifeShieldApp.Platforms.iOS.ApplePlatformService>();
        builder.Services.AddSingleton<IVpnTunnelManager, LifeShieldApp.Platforms.iOS.ApplePacketTunnelManager>();
        builder.Services.AddSingleton<IBackgroundAudioPolicyService, LifeShieldApp.Platforms.iOS.StudyAudioPolicyService>();
        builder.Services.AddSingleton<ILocalStudyNotifier, LifeShieldApp.Platforms.iOS.AppleStudyNotifier>();
#elif MACCATALYST
        builder.Services.AddSingleton<IPlatformService, LifeShieldApp.Platforms.MacCatalyst.ApplePlatformService>();
        builder.Services.AddSingleton<IVpnTunnelManager, LifeShieldApp.Platforms.MacCatalyst.ApplePacketTunnelManager>();
        builder.Services.AddSingleton<IBackgroundAudioPolicyService, LifeShieldApp.Platforms.MacCatalyst.StudyAudioPolicyService>();
        builder.Services.AddSingleton<ILocalStudyNotifier, LifeShieldApp.Platforms.MacCatalyst.AppleStudyNotifier>();
#elif WINDOWS
        builder.Services.AddSingleton<IPlatformService, LifeShieldApp.Platforms.Windows.WindowsPlatformService>();
        builder.Services.AddSingleton<IVpnTunnelManager, LifeShieldApp.Platforms.Windows.WindowsDnsTunnelManager>();
        builder.Services.AddSingleton<IBackgroundAudioPolicyService, LifeShieldApp.Platforms.Windows.StudyAudioPolicyService>();
        builder.Services.AddSingleton<ILocalStudyNotifier, LifeShieldApp.Platforms.Windows.WindowsStudyNotifier>();
#endif

        // MVVM ViewModels & Pages
        builder.Services.AddTransient<DnsShieldViewModel>();
        builder.Services.AddTransient<MainPage>();

        builder.Services.AddTransient<StudyAuthViewModel>();
        builder.Services.AddTransient<StudyAuthPage>();

        builder.Services.AddTransient<StudyFeedViewModel>();
        builder.Services.AddTransient<StudyFeedPage>();

        builder.Services.AddTransient<StudyPlayerViewModel>();
        builder.Services.AddTransient<StudyPlayerPage>();

        builder.Services.AddTransient<StudyChannelDetailViewModel>();
        builder.Services.AddTransient<StudyChannelDetailPage>();

        builder.Services.AddTransient<StudyBookmarksViewModel>();
        builder.Services.AddTransient<StudyBookmarksPage>();

        builder.Services.AddTransient<StudyDownloadQualityViewModel>();
        builder.Services.AddTransient<StudyDownloadQualityPage>();

        builder.Services.AddTransient<StudyDownloadsViewModel>();
        builder.Services.AddTransient<StudyDownloadsPage>();

        builder.Services.AddSingleton<IWebUrlStreamExtractorService, WebUrlStreamExtractorService>();
        builder.Services.AddSingleton<IP2PShareService, LanP2PShareService>();

        builder.Services.AddTransient<StudyUrlStreamViewModel>();
        builder.Services.AddTransient<StudyUrlStreamPage>();

        builder.Services.AddTransient<WebStreamDownloadsViewModel>();
        builder.Services.AddTransient<WebStreamDownloadsPage>();

        builder.Services.AddTransient<LocalMediaViewModel>();
        builder.Services.AddTransient<LocalMediaPage>();

        builder.Services.AddTransient<LocalMediaCinemaViewModel>();
        builder.Services.AddTransient<LocalMediaCinemaPage>();

        builder.Services.AddTransient<ShareScannerViewModel>();
        builder.Services.AddTransient<ShareScannerPage>();

        builder.Services.AddTransient<SettingsViewModel>();
        builder.Services.AddTransient<SettingsPage>();

        builder.Services.AddTransient<PermissionOnboardingViewModel>();
        builder.Services.AddTransient<PermissionOnboardingPage>();

        return builder.Build();
    }

    private static void RegisterGlobalExceptionHandlers()
    {
        if (Interlocked.Exchange(ref _exceptionHandlersRegistered, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                Debug.WriteLine($"[LifeShieldApp] AppDomain UnhandledException (Terminating={args.IsTerminating}): {ex}");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Debug.WriteLine($"[LifeShieldApp] TaskScheduler UnobservedTaskException: {args.Exception}");
            args.SetObserved();
        };
    }
}
