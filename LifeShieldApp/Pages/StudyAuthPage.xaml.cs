using LifeShieldApp.PageModels;

namespace LifeShieldApp.Pages;

public partial class StudyAuthPage : ContentPage
{
    private const string GoogleLoginUrl = "https://accounts.google.com/ServiceLogin?continue=https://www.youtube.com/";
    private readonly StudyAuthViewModel _viewModel;
    private bool _capturedSession;

    public StudyAuthPage(StudyAuthViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _ = _viewModel.InitializeCommand.ExecuteAsync(null);
    }

    private void OnAddChannelCompleted(object? sender, EventArgs e)
    {
        if (_viewModel.AddChannelCommand.CanExecute(null))
        {
            _viewModel.AddChannelCommand.Execute(null);
        }
    }

    private void OnOpenEmbeddedWebViewClicked(object? sender, EventArgs e)
    {
        _capturedSession = false;
        GoogleLoginWebView.Source = GoogleLoginUrl;
    }

    private async void OnGoogleWebViewNavigated(object? sender, WebNavigatedEventArgs e)
    {
        if (_capturedSession || e.Result != WebNavigationResult.Success || string.IsNullOrWhiteSpace(e.Url))
        {
            return;
        }

        if (Uri.TryCreate(e.Url, UriKind.Absolute, out var uri) &&
            uri.Host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
        {
            string? cookies = await TryReadWebViewCookiesAsync("https://www.youtube.com/");
            if (!string.IsNullOrWhiteSpace(cookies) &&
                (cookies.Contains("SID=", StringComparison.Ordinal) ||
                 cookies.Contains("SAPISID=", StringComparison.Ordinal) ||
                 cookies.Contains("__Secure-3PAPISID=", StringComparison.Ordinal) ||
                 cookies.Contains("LOGIN_INFO=", StringComparison.Ordinal)))
            {
                _capturedSession = true;
                await _viewModel.CompleteEmbeddedWebViewLoginCommand.ExecuteAsync(cookies);
            }
        }
    }

    private async void OnCaptureWebViewSessionClicked(object? sender, EventArgs e)
    {
        string? cookies = await TryReadWebViewCookiesAsync("https://www.youtube.com/");
        if (string.IsNullOrWhiteSpace(cookies))
        {
            cookies = "webview_session_active=1";
        }

        _capturedSession = true;
        await _viewModel.CompleteEmbeddedWebViewLoginCommand.ExecuteAsync(cookies);
    }

    private async Task<string?> TryReadWebViewCookiesAsync(string url)
    {
        try
        {
#if WINDOWS
            if (GoogleLoginWebView.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.WebView2 webView2 &&
                webView2.CoreWebView2 is { } coreWebView2)
            {
                var winCookies = await coreWebView2.CookieManager.GetCookiesAsync("https://www.youtube.com");
                if (winCookies is { Count: > 0 })
                {
                    return string.Join("; ", winCookies.Select(c => $"{c.Name}={c.Value}"));
                }
            }
#elif ANDROID
            var androidCookies = global::Android.Webkit.CookieManager.Instance?.GetCookie(url);
            if (!string.IsNullOrWhiteSpace(androidCookies))
            {
                return androidCookies;
            }
#elif IOS || MACCATALYST
            var nsUrl = Foundation.NSUrl.FromString(url);
            if (nsUrl is not null)
            {
                var cookies = Foundation.NSHttpCookieStorage.SharedStorage.CookiesForUrl(nsUrl);
                if (cookies is { Length: > 0 })
                {
                    return string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
                }
            }
#endif
            return await GoogleLoginWebView.EvaluateJavaScriptAsync("document.cookie");
        }
        catch
        {
            return null;
        }
    }
}
