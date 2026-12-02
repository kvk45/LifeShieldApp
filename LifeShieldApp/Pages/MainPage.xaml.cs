using LifeShieldApp.PageModels;

namespace LifeShieldApp.Pages;

public partial class MainPage : ContentPage
{
    private readonly DnsShieldViewModel _viewModel;

    public MainPage(DnsShieldViewModel viewModel)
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
}
