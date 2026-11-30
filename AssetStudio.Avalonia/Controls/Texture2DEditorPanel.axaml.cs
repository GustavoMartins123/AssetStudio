#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using SkiaSharp;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class Texture2DEditorPanel : UserControl
{
    private const int ReplacementThumbnailMaxDimension = 160;

    public Texture2DEditorPanel()
    {
        InitializeComponent();
    }

    private Texture2DEditorViewModel? ViewModel => DataContext as Texture2DEditorViewModel;

    private async void OnChooseReplacementImageClicked(object? sender, RoutedEventArgs e)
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
                Title = $"Choose Replacement Image for '{vm.AssetName}'",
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

            var decoded = await Task.Run(() => DecodeReplacementImage(filePath, ReplacementThumbnailMaxDimension));
            if (decoded == null)
            {
                vm.StatusText = $"Could not decode image '{Path.GetFileName(filePath)}'.";
                await ShowPanelErrorAsync("Choose Replacement Image", $"Could not decode image file:\n\n{filePath}");
                return;
            }

            vm.SetReplacementImage(filePath, decoded.Value.Width, decoded.Value.Height, decoded.Value.ThumbnailPng);
        }
        catch (Exception ex)
        {
            vm.StatusText = $"Failed to load replacement image: {ex.Message}";
            await ShowPanelErrorAsync("Choose Replacement Image", $"Failed to load replacement image:\n\n{ex.Message}");
        }
    }

    private static (byte[]? ThumbnailPng, int Width, int Height)? DecodeReplacementImage(string filePath, int maxDim)
    {
        using var sourceBitmap = SKBitmap.Decode(filePath);
        if (sourceBitmap == null || sourceBitmap.Width <= 0 || sourceBitmap.Height <= 0)
        {
            return null;
        }

        int width = sourceBitmap.Width;
        int height = sourceBitmap.Height;
        byte[]? pngBytes = MaterialEditorPanel.EncodeDownscaledPng(sourceBitmap, maxDim);
        return (pngBytes, width, height);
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
