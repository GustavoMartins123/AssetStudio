using AssetStudio;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private Texture2DArrayConverter? currentPreviewTextureArray => _mediaPreview.CurrentTextureArray;
    public TextureArraySliceViewModel TextureArraySlice => WireTextureArraySliceViewModel();

    private TextureArraySliceViewModel WireTextureArraySliceViewModel() =>
        _mediaPreview.AttachTextureArraySlice(PreviewSession.TextureArraySlice, OnTextureArraySliceChanged);

    private void PreviewTexture2DArray(AssetItem assetItem, Texture2DArrayConverter textureArray)
    {
        _mediaPreview.BeginTextureArrayPreview(textureArray, TextureArraySlice);
        PreviewSession.ActivateSurface(PreviewSurfaceKind.Texture, assetItem, isLoading: true);
        UpdateImagePreview();
    }

    private void ResetTextureArrayPreview() => _mediaPreview.ResetTextureArrayPreview();
    private void OnTextureArraySliceChanged(int slice) { if (_mediaPreview.TrySelectTextureArraySlice(slice)) UpdateImagePreview(); }
}
