using LifeShieldApp.PageModels;

namespace LifeShieldApp.Pages;

public partial class StudyDownloadQualityPage : ContentPage
{
    public StudyDownloadQualityPage(StudyDownloadQualityViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
