using LifeShieldApp.PageModels;

namespace LifeShieldApp.Pages;

public partial class StudyDownloadsPage : ContentPage
{
    private readonly StudyDownloadsViewModel _viewModel;

    public StudyDownloadsPage(StudyDownloadsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _ = _viewModel.LoadLibraryCommand.ExecuteAsync(null);
    }

    private async void OnPrivacySwitchToggled(object? sender, ToggledEventArgs e)
    {
        await _viewModel.ApplyPublicStorageToggleAsync(e.Value);
    }
}
