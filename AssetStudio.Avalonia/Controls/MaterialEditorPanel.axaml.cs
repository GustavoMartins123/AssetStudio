#nullable enable
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using SkiaSharp;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class MaterialEditorPanel : UserControl
{
    private const int ReplacementThumbnailMaxDimension = 72;

    private static readonly ConditionalWeakTable<byte[], Bitmap?> DecodedThumbnailCache = new();

    private MaterialEditorViewModel? _boundViewModel;

    public static readonly IValueConverter PreviewColorToBrushConverter =
        new FuncValueConverter<PreviewRgbaColor, IBrush>(static c =>
            new ImmutableSolidColorBrush(global::Avalonia.Media.Color.FromArgb(c.A, c.R, c.G, c.B)));

    public static readonly IValueConverter PngBytesToBitmapConverter =
        new FuncValueConverter<byte[]?, Bitmap?>(static bytes =>
        {
            if (bytes is not { Length: > 0 })
            {
                return null;
            }

            if (DecodedThumbnailCache.TryGetValue(bytes, out var cached))
            {
                return cached;
            }

            Bitmap? decoded = null;
            try
            {
                using var ms = new ReadOnlyMemoryStream(bytes);
                decoded = new Bitmap(ms);
            }
            catch
            {
                decoded = null;
            }

            DecodedThumbnailCache.AddOrUpdate(bytes, decoded);
            return decoded;
        });

    public IDialogService? DialogService { get; set; }

    public MaterialEditorPanel()
    {
        InitializeComponent();
    }

    private IDialogService ResolveDialogService()
        => DialogService ?? new AvaloniaDialogService(() => TopLevel.GetTopLevel(this) as Window);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        RebindViewModel(DataContext as MaterialEditorViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RebindViewModel(DataContext as MaterialEditorViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        RebindViewModel(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void RebindViewModel(MaterialEditorViewModel? next)
    {
        if (ReferenceEquals(_boundViewModel, next))
        {
            return;
        }

        if (_boundViewModel != null)
        {
            if (_boundViewModel.PickImportJsonFileAsync == PickImportJsonFileAsync)
                _boundViewModel.PickImportJsonFileAsync = null;
            if (_boundViewModel.PickExportJsonFileAsync == PickExportJsonFileAsync)
                _boundViewModel.PickExportJsonFileAsync = null;
            if (_boundViewModel.PickReplacementImageFileAsync == PickReplacementImageFileAsync)
                _boundViewModel.PickReplacementImageFileAsync = null;
            if (_boundViewModel.DecodeReplacementImageAsync == DecodeLocalReplacementThumbnailAsync)
                _boundViewModel.DecodeReplacementImageAsync = null;
            if (_boundViewModel.ShowErrorAsync == ShowPanelErrorAsync)
                _boundViewModel.ShowErrorAsync = null;
        }

        _boundViewModel = next;

        if (_boundViewModel != null)
        {
            _boundViewModel.PickImportJsonFileAsync ??= PickImportJsonFileAsync;
            _boundViewModel.PickExportJsonFileAsync ??= PickExportJsonFileAsync;
            _boundViewModel.PickReplacementImageFileAsync ??= PickReplacementImageFileAsync;
            _boundViewModel.DecodeReplacementImageAsync ??= DecodeLocalReplacementThumbnailAsync;
            _boundViewModel.ShowErrorAsync ??= ShowPanelErrorAsync;
        }
    }

    private async Task<string?> PickImportJsonFileAsync(string title)
    {
        var files = await ResolveDialogService().PickOpenFilesAsync(new FilePickerRequest(
            title: title,
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Material Patch JSON", "*.json"),
                new FileTypeFilterSpec("All Files", "*")
            }));

        return files.Count > 0 ? files[0] : null;
    }

    private Task<string?> PickExportJsonFileAsync(string title, string suggestedFileName)
    {
        return ResolveDialogService().PickSaveFileAsync(new SaveFilePickerRequest(
            title: title,
            suggestedFileName: suggestedFileName,
            defaultExtension: "json",
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Material Patch JSON", "*.json"),
                new FileTypeFilterSpec("All Files", "*")
            }));
    }

    private async Task<string?> PickReplacementImageFileAsync(string title)
    {
        var files = await ResolveDialogService().PickOpenFilesAsync(new FilePickerRequest(
            title: title,
            allowMultiple: false,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec("Image Files", "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp"),
                new FileTypeFilterSpec("All Files", "*")
            }));

        return files.Count > 0 ? files[0] : null;
    }

    private static Task<(byte[]? ThumbnailPng, int Width, int Height)?> DecodeLocalReplacementThumbnailAsync(string filePath)
    {
        return Task.Run(() => ImageThumbnailHelper.DecodeLocalImageThumbnail(filePath, ReplacementThumbnailMaxDimension));
    }

    internal static byte[]? EncodeDownscaledPng(SKBitmap sourceBitmap, int maxDim)
    {
        return ImageThumbnailHelper.EncodeDownscaledPng(sourceBitmap, maxDim);
    }

    private async Task ShowPanelErrorAsync(string title, string message)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
        {
            var boxVm = MessageBoxViewModel.CreateOk(message, title);
            await MessageBox.ShowDialogAsync(owner, boxVm);
        }
    }
}
