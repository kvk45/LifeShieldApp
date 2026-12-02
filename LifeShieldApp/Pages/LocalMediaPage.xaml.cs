using LifeShieldApp.PageModels;
using ZXing.Net.Maui;

namespace LifeShieldApp.Pages;

public partial class LocalMediaPage : ContentPage
{
    private readonly LocalMediaViewModel _viewModel;

    public LocalMediaPage(LocalMediaViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = _viewModel;

        BarcodeReaderView.Options = new BarcodeReaderOptions
        {
            Formats = BarcodeFormat.QrCode,
            AutoRotate = true,
            Multiple = false
        };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (_viewModel.LocalFiles.Count == 0 && _viewModel.ScanDeviceMediaCommand.CanExecute(null))
        {
            _viewModel.ScanDeviceMediaCommand.Execute(null);
        }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _viewModel.OnPageDisappearing();
    }

    private void OnBarcodesDetected(object? sender, BarcodeDetectionEventArgs e)
    {
        string? qrValue = e.Results?.FirstOrDefault()?.Value;
        if (string.IsNullOrWhiteSpace(qrValue))
        {
            return;
        }

        _ = _viewModel.HandleScannedQrAsync(qrValue);
    }
}
