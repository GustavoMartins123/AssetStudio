#nullable enable
using System;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace AssetStudio.Avalonia;

public sealed partial class MaterialEditorDialog : Window
{
    public static readonly IValueConverter PreviewColorToBrushConverter =
        Controls.MaterialEditorPanel.PreviewColorToBrushConverter;

    public MaterialEditorDialog()
        : this(new MaterialEditorViewModel(new MaterialEditorSnapshot(
            MaterialName: "Material",
            PathId: 0,
            Colors: Array.Empty<System.Collections.Generic.KeyValuePair<string, Color>>(),
            Floats: Array.Empty<System.Collections.Generic.KeyValuePair<string, float>>(),
            Ints: Array.Empty<System.Collections.Generic.KeyValuePair<string, int>>(),
            Textures: Array.Empty<MaterialEditorTextureSnapshot>(),
            ValidKeywords: Array.Empty<string>(),
            ShaderFileId: 0,
            ShaderPathId: 0,
            CustomRenderQueue: -1,
            EnableInstancingVariants: false,
            DoubleSidedGI: false)))
    {
    }

    public MaterialEditorDialog(MaterialEditorViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = ViewModel;
        ViewModel.RequestClose += OnRequestClose;
    }

    public MaterialEditorViewModel ViewModel { get; }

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
