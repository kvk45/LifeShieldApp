using AVFoundation;
using Foundation;
using UIKit;

namespace LifeShieldApp;

[Register("AppDelegate")]
public class AppDelegate : MauiUIApplicationDelegate
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
    {
        var session = AVAudioSession.SharedInstance();
        session.SetCategory(AVAudioSessionCategory.Playback);
        session.SetActive(true);
        application.BeginReceivingRemoteControlEvents();

        return base.FinishedLaunching(application, launchOptions);
    }
}
