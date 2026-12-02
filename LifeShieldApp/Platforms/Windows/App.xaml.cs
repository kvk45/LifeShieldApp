using LifeShieldApp.Utilities;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace LifeShieldApp.WinUI;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class,
/// handling Windows protocol (lifeshield://) and command-line external URL activations.
/// </summary>
public partial class App : MauiWinUIApplication
{
    public App()
    {
        InitializeComponent();
        UnhandledException += OnWinUiUnhandledException;
    }

    private static void OnWinUiUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        System.Diagnostics.Debug.WriteLine($"[LifeShieldApp.WinUI] UnhandledException: {e.Message}\n{e.Exception}");
        e.Handled = true;
    }

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        base.OnLaunched(args);
        TryForwardActivationUrl(args.Arguments);
    }

    private static void TryForwardActivationUrl(string? launchArguments)
    {
        try
        {
            var activatedArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activatedArgs.Kind == ExtendedActivationKind.Protocol &&
                activatedArgs.Data is global::Windows.ApplicationModel.Activation.IProtocolActivatedEventArgs protocolArgs &&
                protocolArgs.Uri is { } protocolUri)
            {
                string candidate = ExtractUrlFromProtocolUri(protocolUri);
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    PendingExternalShareCoordinator.EnqueueAndNavigate(candidate);
                    return;
                }
            }
        }
        catch
        {
            // Ignore unpackaged activation metadata errors and fall through to CLI args.
        }

        if (!string.IsNullOrWhiteSpace(launchArguments))
        {
            string candidate = ExtractUrlFromRawArgument(launchArguments);
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                PendingExternalShareCoordinator.EnqueueAndNavigate(candidate);
                return;
            }
        }

        foreach (string cliArg in Environment.GetCommandLineArgs().Skip(1))
        {
            string candidate = ExtractUrlFromRawArgument(cliArg);
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                PendingExternalShareCoordinator.EnqueueAndNavigate(candidate);
                break;
            }
        }
    }

    private static string ExtractUrlFromRawArgument(string raw)
    {
        if (Uri.TryCreate(raw.Trim('"'), UriKind.Absolute, out var uri) &&
            uri.Scheme.Equals("lifeshield", StringComparison.OrdinalIgnoreCase))
        {
            return ExtractUrlFromProtocolUri(uri);
        }

        return MediaFormatters.ExtractFirstHttpUrl(raw) ?? string.Empty;
    }

    private static string ExtractUrlFromProtocolUri(Uri protocolUri)
    {
        string query = protocolUri.Query.TrimStart('?');
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0 && part[..eq].Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                string decoded = Uri.UnescapeDataString(part[(eq + 1)..]);
                return MediaFormatters.ExtractFirstHttpUrl(decoded) ?? decoded;
            }
        }

        string? direct = MediaFormatters.ExtractFirstHttpUrl(protocolUri.AbsoluteUri);
        return direct ?? string.Empty;
    }
}
