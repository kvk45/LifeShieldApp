using ZXing.Net.Maui;

namespace LifeShieldApp.Pages;

public partial class ShareScannerPage : ContentPage
{
    private readonly ShareScannerViewModel _viewModel;

    public ShareScannerPage(ShareScannerViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;

        QrCameraView.Options = new BarcodeReaderOptions
        {
            Formats = BarcodeFormat.QrCode,
            AutoRotate = true,
            Multiple = false
        };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _ = _viewModel.StartListeningAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _viewModel.StopListening();
    }

    private void OnBarcodesDetected(object? sender, BarcodeDetectionEventArgs e)
    {
        string? value = e.Results?.FirstOrDefault()?.Value;
        if (!string.IsNullOrWhiteSpace(value))
        {
            _ = _viewModel.HandleScannedQrAsync(value);
        }
    }
}
