#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

public sealed partial class ObjectExportDialog : Window
{
    public ObjectExportDialog()
        : this(new ObjectExportDialogViewModel())
    {
    }

    public ObjectExportDialog(ObjectExportDialogViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = ViewModel;
        ViewModel.RequestClose += OnRequestClose;
    }

    internal ObjectExportDialog(IReadOnlyList<ObjectExportItem> items, IEnumerable<SerializedFile> files)
        : this(new ObjectExportDialogViewModel(items, files))
    {
    }

    public ObjectExportDialogViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        base.OnClosed(e);
    }

    private void OnRequestClose(ObjectExportDialogResult? result)
    {
        Close(result);
    }
}
