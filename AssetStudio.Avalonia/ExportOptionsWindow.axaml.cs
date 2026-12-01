using System;
using AssetStudio;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

public sealed partial class ExportOptionsWindow : Window
{
    public ExportOptionsWindow()
        : this(new ExportOptionsState())
    {
    }

    public ExportOptionsWindow(ExportOptionsState state)
        : this(new ExportOptionsViewModel(state))
    {
    }

    public ExportOptionsWindow(ExportOptionsViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = ViewModel;
        ViewModel.RequestClose += OnRequestClose;
    }

    public ExportOptionsViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        base.OnClosed(e);
    }

    private void OnRequestClose(bool saved)
    {
        Close(saved ? ViewModel.Result ?? ViewModel.TargetState : null);
    }
}
