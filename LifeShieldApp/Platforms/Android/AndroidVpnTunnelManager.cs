using Android.App;
using Android.Content;
using Android.Net;
using LifeShieldApp.Platforms.Android.Services;
using LifeShieldApp.Services.Dns;

namespace LifeShieldApp.Platforms.Android;

/// <summary>
/// Manages Android VpnService consent flow and lifecycle state machine.
/// </summary>
public sealed class AndroidVpnTunnelManager : IVpnTunnelManager
{
    public const int VpnConsentRequestCode = 4202;

    private static TaskCompletionSource<bool>? _pendingConsentTcs;
    private TunnelState _currentState = TunnelState.Stopped;

    public TunnelState CurrentState => _currentState;

    public string PlatformStatusDetail { get; private set; } = "Android TUN DNS Shield ready";

    public event EventHandler<TunnelState>? StateChanged;

    public Task<bool> RequestPermissionAsync(CancellationToken cancellationToken = default)
    {
        var context = global::Android.App.Application.Context;
        var prepareIntent = VpnService.Prepare(context);
        if (prepareIntent is null)
        {
            return Task.FromResult(true);
        }

        var activity = Platform.CurrentActivity;
        if (activity is null)
        {
            PlatformStatusDetail = "Cannot show VPN consent dialog without active Activity.";
            return Task.FromResult(false);
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingConsentTcs = tcs;

        cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        MainThread.BeginInvokeOnMainThread(() => activity.StartActivityForResult(prepareIntent, VpnConsentRequestCode));
        return tcs.Task;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_currentState is TunnelState.Running or TunnelState.Starting)
        {
            return;
        }

        bool granted = await RequestPermissionAsync(cancellationToken).ConfigureAwait(false);
        if (!granted)
        {
            NotifyState(TunnelState.Stopped, "VPN permission declined.");
            return;
        }

        NotifyState(TunnelState.Starting, "Starting Zero-Ad VPN DNS sinkhole...");
        var context = global::Android.App.Application.Context;
        var intent = new Intent(context, typeof(ZeroAdVpnService));
        intent.SetAction(ZeroAdVpnService.ActionStart);

        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            context.StartForegroundService(intent);
        }
        else
        {
            context.StartService(intent);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_currentState == TunnelState.Stopped)
        {
            return Task.CompletedTask;
        }

        NotifyState(TunnelState.Stopping, "Stopping Zero-Ad VPN DNS sinkhole...");
        var context = global::Android.App.Application.Context;
        var intent = new Intent(context, typeof(ZeroAdVpnService));
        intent.SetAction(ZeroAdVpnService.ActionStop);
        context.StartService(intent);
        return Task.CompletedTask;
    }

    public void NotifyState(TunnelState state, string detail)
    {
        _currentState = state;
        PlatformStatusDetail = detail;
        StateChanged?.Invoke(this, state);
    }

    public static void OnVpnActivityResult(Result resultCode)
    {
        _pendingConsentTcs?.TrySetResult(resultCode == Result.Ok);
        _pendingConsentTcs = null;
    }
}
