namespace LifeShieldApp.Pages;

public partial class StudyUrlStreamPage : ContentPage
{
    private readonly StudyUrlStreamViewModel _viewModel;

    public StudyUrlStreamPage(StudyUrlStreamViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (_viewModel.LoadFoldersCommand.CanExecute(null))
        {
            _viewModel.LoadFoldersCommand.Execute(null);
        }
        _viewModel.CheckPendingExternalShare();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        InlinePreviewPlayer.Stop();
    }
}
