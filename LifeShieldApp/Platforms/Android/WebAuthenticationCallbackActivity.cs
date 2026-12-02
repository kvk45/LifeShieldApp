using Android.App;
using Android.Content;
using Android.Content.PM;

namespace LifeShieldApp.Platforms.Android;

/// <summary>
/// Receives OAuth 2.0 redirect callbacks for MAUI WebAuthenticator on Android.
/// </summary>
[Activity(NoHistory = true, LaunchMode = LaunchMode.SingleTop, Exported = false)]
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "com.companyname.lifeshieldapp",
    DataPath = "/oauth2redirect")]
public sealed class WebAuthenticationCallbackActivity : Microsoft.Maui.Authentication.WebAuthenticatorCallbackActivity
{
}
