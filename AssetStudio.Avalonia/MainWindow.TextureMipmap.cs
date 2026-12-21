using AssetStudio;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    public TextureMipmapViewModel TextureMipmap => WireTextureMipmapViewModel();

    private TextureMipmapViewModel WireTextureMipmapViewModel() => _mediaPreview.AttachTextureMipmap(
        PreviewSession.TextureMipmap,
        ExportCurrentTextureMipChainCommandHandlerAsync,
        ExportCurrentTextureHdrExrCommandHandlerAsync,
        ExportCurrentTextureHdrTiffCommandHandlerAsync,
        OnTextureMipChanged);

    private MediaPreviewExportContext CreateMediaPreviewExportContext() => new(
        GetSelectedAssets, EnsureLazyAssetReadyForPreview, PickExportFolderDialogAsync, ViewModel.DialogService,
        appSettings.ExportFolderPath, SaveExportFolder, exportOptions, StatusStripUpdate, OpenFolder);

    private void ResetTextureMipmapPreview() => _mediaPreview.ResetTextureMipmapPreview();
    private void OnTextureMipChanged(int mipLevel) { if (_mediaPreview.TrySelectTextureMipLevel(currentPreviewTexture != null, mipLevel)) UpdateImagePreview(); }

    internal SKBitmap? DecodeTextureMipForPreview(Texture2D texture, int mipLevel, bool flip = true) => MediaPreviewCoordinator.DecodeTextureMipForPreview(texture, mipLevel, flip);
    internal string BuildTextureMipPreviewInfo(Texture2D texture, int mipLevel) => MediaPreviewCoordinator.BuildTextureMipPreviewInfo(texture, mipLevel);
    internal Task ExportCurrentTextureMipChainCommandHandlerAsync() => _mediaPreview.ExportCurrentTextureMipChainAsync(currentPreviewTexture, CreateMediaPreviewExportContext());
    internal Task ExportCurrentTextureHdrExrCommandHandlerAsync() => _mediaPreview.ExportCurrentTextureHdrExrAsync(currentPreviewTexture, CreateMediaPreviewExportContext());
    internal Task ExportCurrentTextureHdrTiffCommandHandlerAsync() => _mediaPreview.ExportCurrentTextureHdrTiffAsync(currentPreviewTexture, CreateMediaPreviewExportContext());
    internal Task ExportSelectedSpriteAtlasMetadataCommandHandlerAsync() => _mediaPreview.ExportSelectedSpriteAtlasMetadataAsync(currentPreviewSprite, CreateMediaPreviewExportContext());
}
