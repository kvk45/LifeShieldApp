using LifeShieldApp.PageModels;

namespace LifeShieldApp.Pages;

public partial class StudyBookmarksPage : ContentPage
{
    private readonly StudyBookmarksViewModel _viewModel;

    public StudyBookmarksPage(StudyBookmarksViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _ = _viewModel.LoadCommand.ExecuteAsync(null);
    }
}
