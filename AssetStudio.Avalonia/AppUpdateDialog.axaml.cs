using System;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AssetStudio.Avalonia;

public partial class AppUpdateDialog : Window
{
    public AppUpdateDialog()
        : this(App.TryGetCompositionRoot()?.EnsureUpdateViewModel() ?? new AppUpdateViewModel())
    {
    }

    public AppUpdateDialog(AppUpdateViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();

        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://AssetStudio.Avalonia/Assets/as.png"));
            Icon = new WindowIcon(new Bitmap(iconStream));
        }
        catch
        {
        }

        DataContext = ViewModel;
        ViewModel.RequestCloseDialog += OnRequestCloseDialog;
    }

    public AppUpdateViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestCloseDialog -= OnRequestCloseDialog;
        base.OnClosed(e);
    }

    private void OnRequestCloseDialog()
    {
        Close();
    }
}
