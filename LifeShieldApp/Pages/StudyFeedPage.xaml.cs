using LifeShieldApp.PageModels;

namespace LifeShieldApp.Pages;

public partial class StudyFeedPage : ContentPage
{
    private readonly StudyFeedViewModel _viewModel;

    public StudyFeedPage(StudyFeedViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (Width > 0)
        {
            _viewModel.UpdateLayoutForWidth(Width);
        }

        _ = _viewModel.InitializeCommand.ExecuteAsync(null);
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _viewModel.CancelForegroundFetches();
    }

    private void OnPageSizeChanged(object? sender, EventArgs e)
    {
        _viewModel.UpdateLayoutForWidth(Width);
    }
}
