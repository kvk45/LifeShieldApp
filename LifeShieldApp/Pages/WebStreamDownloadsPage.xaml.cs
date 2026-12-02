using LifeShieldApp.PageModels;

namespace LifeShieldApp.Pages;

public partial class WebStreamDownloadsPage : ContentPage
{
    private readonly WebStreamDownloadsViewModel _viewModel;

    public WebStreamDownloadsPage(WebStreamDownloadsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (_viewModel.LoadLibraryCommand.CanExecute(null))
        {
            _viewModel.LoadLibraryCommand.Execute(null);
        }
    }

    private async void OnPrivacySwitchToggled(object? sender, ToggledEventArgs e)
    {
        await _viewModel.TogglePrivacyPolicyAsync(e.Value);
    }
}
