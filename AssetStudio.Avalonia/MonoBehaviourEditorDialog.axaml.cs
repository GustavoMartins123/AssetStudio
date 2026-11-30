#nullable enable
using System;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;

namespace AssetStudio.Avalonia;

public sealed partial class MonoBehaviourEditorDialog : Window
{
    public MonoBehaviourEditorDialog()
        : this(new MonoBehaviourEditorViewModel(
            assetName: "MonoBehaviour",
            scriptOrClassName: "MonoBehaviour",
            pathId: 0,
            extraction: new MonoBehaviourFieldExtractionResult(Array.Empty<MonoBehaviourExtractedField>(), 0, false)))
    {
    }

    public MonoBehaviourEditorDialog(MonoBehaviourEditorViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = ViewModel;
        ViewModel.RequestClose += OnRequestClose;
    }

    public MonoBehaviourEditorViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        base.OnClosed(e);
    }

    private void OnRequestClose(bool confirmed)
    {
        Close(confirmed);
    }
}
