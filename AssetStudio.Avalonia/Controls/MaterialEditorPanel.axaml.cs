#nullable enable
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using SkiaSharp;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class MaterialEditorPanel : UserControl
{
    private const int ReplacementThumbnailMaxDimension = 72;

    private static readonly ConditionalWeakTable<byte[], Bitmap?> DecodedThumbnailCache = new();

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
                using var ms = new MemoryStream(bytes, writable: false);
                decoded = new Bitmap(ms);
            }
            catch
            {
                decoded = null;
            }

            DecodedThumbnailCache.AddOrUpdate(bytes, decoded);
            return decoded;
        });

    public MaterialEditorPanel()
    {
        InitializeComponent();
    }

    private MaterialEditorViewModel? ViewModel => DataContext as MaterialEditorViewModel;

    private async void OnImportJsonClicked(object? sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        var topLevel = TopLevel.GetTopLevel(this);
        if (vm == null || topLevel == null)
        {
            return;
        }

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Import Material Patch JSON for '{vm.MaterialName}'",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Material Patch JSON") { Patterns = new[] { "*.json" } },
                    FilePickerFileTypes.All
                }
            });

            if (files == null || files.Count == 0)
            {
                return;
            }

            string path = files[0].Path.LocalPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                vm.ApplySpecFromJsonFile(path);
            }
        }
        catch (Exception ex)
        {
            await ShowPanelErrorAsync("Import Material Patch JSON", $"Failed to import Material patch JSON:\n\n{ex.Message}");
        }
    }

    private async void OnExportJsonClicked(object? sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        var topLevel = TopLevel.GetTopLevel(this);
        if (vm == null || topLevel == null)
        {
            return;
        }

        try
        {
            string safeName = AssetExportHelper.FixFileName(vm.MaterialName);
            if (string.IsNullOrWhiteSpace(safeName))
            {
                safeName = "material";
            }

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export Material Patch JSON",
                SuggestedFileName = $"{safeName}_patch.json",
                DefaultExtension = "json",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("Material Patch JSON") { Patterns = new[] { "*.json" } },
                    FilePickerFileTypes.All
                }
            });

            if (file == null)
            {
                return;
            }

            string path = file.Path.LocalPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                vm.ExportSpecToJsonFile(path);
            }
        }
        catch (Exception ex)
        {
            await ShowPanelErrorAsync("Export Material Patch JSON", $"Failed to export Material patch JSON:\n\n{ex.Message}");
        }
    }

    private async void OnReplaceSlotImageClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MaterialTextureRowViewModel row })
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return;
        }

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Select replacement image for '{row.PropertyName}' ({row.ResolvedTextureName})",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Image Files") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp" } },
                    FilePickerFileTypes.All
                }
            });

            if (files == null || files.Count == 0)
            {
                return;
            }

            string filePath = files[0].Path.LocalPath;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return;
            }

            var decoded = await Task.Run(() => DecodeLocalReplacementThumbnail(filePath, ReplacementThumbnailMaxDimension));
            if (decoded == null)
            {
                await ShowPanelErrorAsync("Replace Slot Image", $"Could not decode image file:\n\n{filePath}");
                return;
            }

            row.SetLocalReplacementImage(filePath, decoded.Value.ThumbnailPng, decoded.Value.Width, decoded.Value.Height);
            if (ViewModel != null)
            {
                ViewModel.StatusText = $"Staged local image '{Path.GetFileName(filePath)}' ({decoded.Value.Width}×{decoded.Value.Height}) for {row.PropertyName}.";
            }
        }
        catch (Exception ex)
        {
            await ShowPanelErrorAsync("Replace Slot Image", $"Failed to load replacement image:\n\n{ex.Message}");
        }
    }

    private void OnPickTextureChoiceClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control control || control.DataContext is not MaterialTextureChoice choice)
        {
            return;
        }

        var row = FindAncestorTextureRow(control);
        row?.SelectTextureChoice(choice);
    }

    private static MaterialTextureRowViewModel? FindAncestorTextureRow(Visual start)
    {
        for (Visual? current = start.GetVisualParent(); current != null; current = current.GetVisualParent())
        {
            if (current is StyledElement { DataContext: MaterialTextureRowViewModel row })
            {
                return row;
            }
        }

        return null;
    }

    private static (byte[]? ThumbnailPng, int Width, int Height)? DecodeLocalReplacementThumbnail(string filePath, int maxDim)
    {
        using var sourceBitmap = SKBitmap.Decode(filePath);
        if (sourceBitmap == null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
        {
            return null;
        }

        int width = sourceBitmap.Width;
        int height = sourceBitmap.Height;

        byte[]? pngBytes = EncodeDownscaledPng(sourceBitmap, maxDim);
        return (pngBytes, width, height);
    }

    internal static byte[]? EncodeDownscaledPng(SKBitmap sourceBitmap, int maxDim)
    {
        if (sourceBitmap == null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
        {
            return null;
        }

        int targetW = sourceBitmap.Width;
        int targetH = sourceBitmap.Height;
        SKBitmap? resized = null;
        try
        {
            if (targetW > maxDim || targetH > maxDim)
            {
                double scale = Math.Min((double)maxDim / targetW, (double)maxDim / targetH);
                targetW = Math.Max(1, (int)Math.Round(targetW * scale));
                targetH = Math.Max(1, (int)Math.Round(targetH * scale));
                var info = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                resized = sourceBitmap.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            }

            var toEncode = resized ?? sourceBitmap;
            using var image = SKImage.FromBitmap(toEncode);
            using var data = image?.Encode(SKEncodedImageFormat.Png, 85);
            return data?.ToArray();
        }
        finally
        {
            resized?.Dispose();
        }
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
