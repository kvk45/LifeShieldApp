namespace LifeShieldApp.Pages;

public partial class SettingsPage : ContentPage
{
    private readonly SettingsViewModel _viewModel;
    private bool _suppressSwitchEvent;

    public SettingsPage(SettingsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _viewModel.InitializeAsync();
        SyncSwitchWithoutLoop();
    }

    private async void OnParentalShieldSwitchToggled(object? sender, ToggledEventArgs e)
    {
        if (_suppressSwitchEvent || e.Value == _viewModel.IsParentalShieldEnabled)
        {
            return;
        }

        await _viewModel.SetParentalShieldAsync(e.Value);
        SyncSwitchWithoutLoop();
    }

    private async void OnZeroAdVpnSwitchToggled(object? sender, ToggledEventArgs e)
    {
        if (_suppressSwitchEvent || e.Value == _viewModel.IsZeroAdVpnActive)
        {
            return;
        }

        await _viewModel.SetZeroAdVpnAsync(e.Value);
        SyncSwitchWithoutLoop();
    }

    private void SyncSwitchWithoutLoop()
    {
        _suppressSwitchEvent = true;
        try
        {
            if (ParentalShieldSwitch.IsToggled != _viewModel.IsParentalShieldEnabled)
            {
                ParentalShieldSwitch.IsToggled = _viewModel.IsParentalShieldEnabled;
            }

            if (ZeroAdVpnSwitch.IsToggled != _viewModel.IsZeroAdVpnActive)
            {
                ZeroAdVpnSwitch.IsToggled = _viewModel.IsZeroAdVpnActive;
            }
        }
        finally
        {
            _suppressSwitchEvent = false;
        }
    }
}
