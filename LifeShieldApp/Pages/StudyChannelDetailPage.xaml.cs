using LifeShieldApp.PageModels;

namespace LifeShieldApp.Pages;

public partial class StudyChannelDetailPage : ContentPage
{
    public StudyChannelDetailPage(StudyChannelDetailViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
