namespace LifeShieldApp.Pages;

public partial class PermissionOnboardingPage : ContentPage
{
    private readonly PermissionOnboardingViewModel _viewModel;

    public PermissionOnboardingPage(PermissionOnboardingViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _viewModel.InitializeAsync();
    }
}
