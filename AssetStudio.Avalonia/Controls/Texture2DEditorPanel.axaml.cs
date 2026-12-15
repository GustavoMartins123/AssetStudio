#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class Texture2DEditorPanel : UserControl
{
    private const int ReplacementThumbnailMaxDimension = 160;

    private Texture2DEditorViewModel? _boundViewModel;

    public Texture2DEditorPanel()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        RebindViewModel(DataContext as Texture2DEditorViewModel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RebindViewModel(DataContext as Texture2DEditorViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        RebindViewModel(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void RebindViewModel(Texture2DEditorViewModel? next)
    {
        if (ReferenceEquals(_boundViewModel, next))
        {
            return;
        }

        if (_boundViewModel != null)
        {
            if (_boundViewModel.PickReplacementImageFileAsync == PickReplacementImageFileAsync)
                _boundViewModel.PickReplacementImageFileAsync = null;
            if (_boundViewModel.DecodeReplacementImageAsync == DecodeReplacementImageAsync)
                _boundViewModel.DecodeReplacementImageAsync = null;
            if (_boundViewModel.ShowErrorAsync == ShowPanelErrorAsync)
                _boundViewModel.ShowErrorAsync = null;
        }

        _boundViewModel = next;

        if (_boundViewModel != null)
        {
            _boundViewModel.PickReplacementImageFileAsync ??= PickReplacementImageFileAsync;
            _boundViewModel.DecodeReplacementImageAsync ??= DecodeReplacementImageAsync;
            _boundViewModel.ShowErrorAsync ??= ShowPanelErrorAsync;
        }
    }

    private async Task<string?> PickReplacementImageFileAsync(string title)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return null;
        }

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Image Files") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.bmp", "*.webp" } },
                FilePickerFileTypes.All
            }
        });

        return files != null && files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    private static Task<(byte[]? ThumbnailPng, int Width, int Height)?> DecodeReplacementImageAsync(string filePath)
    {
        return Task.Run(() => ImageThumbnailHelper.DecodeLocalImageThumbnail(filePath, ReplacementThumbnailMaxDimension));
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
