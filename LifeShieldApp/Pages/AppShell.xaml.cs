using LifeShieldApp.Pages;

namespace LifeShieldApp.Pages;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();
        RootTabBar.CurrentItem = StudyFeedShellContent;

        Routing.RegisterRoute(nameof(StudyPlayerPage), typeof(StudyPlayerPage));
        Routing.RegisterRoute(nameof(StudyAuthPage), typeof(StudyAuthPage));
        Routing.RegisterRoute(nameof(StudyDownloadQualityPage), typeof(StudyDownloadQualityPage));
        Routing.RegisterRoute(nameof(StudyChannelDetailPage), typeof(StudyChannelDetailPage));
        Routing.RegisterRoute(nameof(LocalMediaCinemaPage), typeof(LocalMediaCinemaPage));
        Routing.RegisterRoute(nameof(ShareScannerPage), typeof(ShareScannerPage));
        Routing.RegisterRoute(nameof(PermissionOnboardingPage), typeof(PermissionOnboardingPage));
    }
}
