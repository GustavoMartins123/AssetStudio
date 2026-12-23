#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;

namespace AssetStudio.Avalonia.Controls;

public sealed partial class MaterialEditorPanel : UserControl
{
    private const int ReplacementThumbnailMaxDimension = 72;
    private const int MaxCachedThumbnails = 128;

    private readonly record struct ThumbnailCacheEntry(byte[] Key, Bitmap? Bitmap);
    private static readonly object ThumbnailCacheLock = new();
    private static readonly Dictionary<byte[], LinkedListNode<ThumbnailCacheEntry>> ThumbnailCacheMap = new(ReferenceEqualityComparer.Instance);
    private static readonly LinkedList<ThumbnailCacheEntry> ThumbnailCacheOrder = new();
    private static readonly ConditionalWeakTable<Image, ThumbnailImageState> ImageStates = new();

    private AsyncThumbnailBitmapCache? _thumbnailCache;
    private MaterialEditorViewModel? _boundViewModel;

    public static readonly AttachedProperty<byte[]?> AsyncThumbnailBytesProperty =
        AvaloniaProperty.RegisterAttached<MaterialEditorPanel, Image, byte[]?>("AsyncThumbnailBytes");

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

            lock (ThumbnailCacheLock)
            {
                if (ThumbnailCacheMap.TryGetValue(bytes, out var existingNode))
                {
                    ThumbnailCacheOrder.Remove(existingNode);
                    ThumbnailCacheOrder.AddFirst(existingNode);
                    return existingNode.Value.Bitmap;
                }
            }

            Bitmap? decoded = null;
            try
            {
                using var ms = new ReadOnlyMemoryStream(bytes);
                decoded = new Bitmap(ms);
            }
            catch
            {
                decoded?.Dispose();
                decoded = null;
            }

            lock (ThumbnailCacheLock)
            {
                if (ThumbnailCacheMap.TryGetValue(bytes, out var existingNode))
                {
                    decoded?.Dispose();
                    ThumbnailCacheOrder.Remove(existingNode);
                    ThumbnailCacheOrder.AddFirst(existingNode);
                    return existingNode.Value.Bitmap;
                }

                while (ThumbnailCacheMap.Count >= MaxCachedThumbnails && ThumbnailCacheOrder.Last != null)
                {
                    var victim = ThumbnailCacheOrder.Last;
                    ThumbnailCacheOrder.RemoveLast();
                    ThumbnailCacheMap.Remove(victim.Value.Key);
                }

                var newNode = new LinkedListNode<ThumbnailCacheEntry>(new ThumbnailCacheEntry(bytes, decoded));
                ThumbnailCacheOrder.AddFirst(newNode);
                ThumbnailCacheMap[bytes] = newNode;
            }

            return decoded;
        });

    static MaterialEditorPanel()
    {
        AsyncThumbnailBytesProperty.Changed.AddClassHandler<Image>(OnAsyncThumbnailBytesChanged);
    }

    public static byte[]? GetAsyncThumbnailBytes(Image image) => image.GetValue(AsyncThumbnailBytesProperty);

    public static void SetAsyncThumbnailBytes(Image image, byte[]? value) => image.SetValue(AsyncThumbnailBytesProperty, value);

    public static void ClearDecodedThumbnailCache()
    {
        List<Bitmap>? toDispose = null;
        lock (ThumbnailCacheLock)
        {
            for (var node = ThumbnailCacheOrder.First; node != null; node = node.Next)
            {
                if (node.Value.Bitmap != null)
                {
                    toDispose ??= new List<Bitmap>(ThumbnailCacheOrder.Count);
                    toDispose.Add(node.Value.Bitmap);
                }
            }

            ThumbnailCacheMap.Clear();
            ThumbnailCacheOrder.Clear();
        }

        if (toDispose != null)
        {
            for (var i = 0; i < toDispose.Count; i++)
            {
                try
                {
                    toDispose[i].Dispose();
                }
                catch
                {
                }
            }
        }
    }

    public IDialogService? DialogService { get; set; }

    public MaterialEditorPanel()
    {
        InitializeComponent();
        _thumbnailCache = new AsyncThumbnailBitmapCache(MaxCachedThumbnails);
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
        _thumbnailCache ??= new AsyncThumbnailBitmapCache(MaxCachedThumbnails);
        RebindViewModel(DataContext as MaterialEditorViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        RebindViewModel(null);
        var cache = _thumbnailCache;
        _thumbnailCache = null;
        cache?.Dispose();
        base.OnDetachedFromVisualTree(e);
    }

    private static void OnAsyncThumbnailBytesChanged(Image image, AvaloniaPropertyChangedEventArgs e)
    {
        var state = EnsureImageState(image);
        state.Generation++;
        var bytes = e.NewValue as byte[];
        var owner = state.Owner ?? image.FindAncestorOfType<MaterialEditorPanel>();
        if (owner != null)
        {
            state.Owner = owner;
        }

        if (owner?._thumbnailCache is { } cache)
        {
            cache.BindImage(image, state, bytes);
        }
        else
        {
            image.Source = null;
        }
    }

    private static ThumbnailImageState EnsureImageState(Image image)
    {
        if (ImageStates.TryGetValue(image, out var existing))
        {
            return existing;
        }

        var state = new ThumbnailImageState();
        ImageStates.Add(image, state);
        image.AttachedToVisualTree += OnThumbnailImageAttached;
        image.DetachedFromVisualTree += OnThumbnailImageDetached;
        return state;
    }

    private static void OnThumbnailImageAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not Image image || !ImageStates.TryGetValue(image, out var state))
        {
            return;
        }

        var owner = image.FindAncestorOfType<MaterialEditorPanel>();
        state.Owner = owner;
        state.Generation++;
        if (owner != null)
        {
            owner._thumbnailCache ??= new AsyncThumbnailBitmapCache(MaxCachedThumbnails);
            owner._thumbnailCache.BindImage(image, state, GetAsyncThumbnailBytes(image));
        }
    }

    private static void OnThumbnailImageDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not Image image || !ImageStates.TryGetValue(image, out var state))
        {
            return;
        }

        state.Generation++;
        state.Owner?._thumbnailCache?.ReleaseImage(image, state);
        state.Owner = null;
        image.Source = null;
    }

    private sealed class ThumbnailImageState
    {
        public MaterialEditorPanel? Owner { get; set; }
        public int Generation { get; set; }
        public byte[]? ActiveKey { get; set; }
    }

    private sealed class AsyncThumbnailBitmapCache : IDisposable
    {
        private readonly int _maxEntries;
        private readonly CancellationTokenSource _disposeCts = new();
        private readonly Dictionary<byte[], LinkedListNode<CacheEntry>> _map = new(ReferenceEqualityComparer.Instance);
        private readonly LinkedList<CacheEntry> _lru = new();
        private readonly Dictionary<byte[], List<(Image Image, int Generation)>> _inFlightWaiters = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Image, CacheEntry> _activeImages = new();
        private bool _disposed;

        public AsyncThumbnailBitmapCache(int maxEntries)
        {
            _maxEntries = Math.Max(1, maxEntries);
        }

        public void BindImage(Image image, ThumbnailImageState state, byte[]? bytes)
        {
            ReleaseImage(image, state);
            if (_disposed || bytes is not { Length: > 0 })
            {
                image.Source = null;
                return;
            }

            state.ActiveKey = bytes;
            if (_map.TryGetValue(bytes, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                var entry = node.Value;
                entry.RefCount++;
                _activeImages[image] = entry;
                image.Source = entry.Bitmap;
                return;
            }

            image.Source = null;
            if (_inFlightWaiters.TryGetValue(bytes, out var waiters))
            {
                waiters.Add((image, state.Generation));
                return;
            }

            var newWaiters = new List<(Image Image, int Generation)>(1) { (image, state.Generation) };
            _inFlightWaiters[bytes] = newWaiters;
            CancellationToken ct = _disposeCts.Token;

            _ = Task.Run(() => DecodeBitmapAsync(bytes, ct), ct);
        }

        public void ReleaseImage(Image image, ThumbnailImageState state)
        {
            state.ActiveKey = null;
            if (_activeImages.Remove(image, out var previous))
            {
                image.Source = null;
                previous.RefCount--;
                if (previous.Evicted && previous.RefCount <= 0)
                {
                    previous.Dispose();
                }
            }
        }

        private void DecodeBitmapAsync(byte[] bytes, CancellationToken ct)
        {
            Bitmap? decoded = null;
            try
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                using var ms = new ReadOnlyMemoryStream(bytes);
                decoded = new Bitmap(ms);
            }
            catch
            {
                decoded?.Dispose();
                decoded = null;
            }

            Dispatcher.UIThread.Post(() => CompleteDecodeOnUiThread(bytes, decoded, ct), DispatcherPriority.Background);
        }

        private void CompleteDecodeOnUiThread(byte[] bytes, Bitmap? decoded, CancellationToken ct)
        {
            if (_disposed || ct.IsCancellationRequested)
            {
                decoded?.Dispose();
                return;
            }

            _inFlightWaiters.Remove(bytes, out var waiters);

            CacheEntry entry;
            if (_map.TryGetValue(bytes, out var existingNode))
            {
                decoded?.Dispose();
                _lru.Remove(existingNode);
                _lru.AddFirst(existingNode);
                entry = existingNode.Value;
            }
            else
            {
                entry = new CacheEntry(bytes, decoded);
                var newNode = new LinkedListNode<CacheEntry>(entry);
                _lru.AddFirst(newNode);
                _map[bytes] = newNode;
                EvictOverflowOnUiThread();
            }

            if (waiters == null)
            {
                return;
            }

            for (int i = 0; i < waiters.Count; i++)
            {
                var (image, expectedGeneration) = waiters[i];
                if (!ImageStates.TryGetValue(image, out var state)
                    || state.Generation != expectedGeneration
                    || !ReferenceEquals(state.ActiveKey, bytes))
                {
                    continue;
                }

                if (_activeImages.Remove(image, out var oldEntry))
                {
                    oldEntry.RefCount--;
                    if (oldEntry.Evicted && oldEntry.RefCount <= 0)
                    {
                        oldEntry.Dispose();
                    }
                }

                entry.RefCount++;
                _activeImages[image] = entry;
                image.Source = entry.Bitmap;
            }
        }

        private void EvictOverflowOnUiThread()
        {
            while (_map.Count > _maxEntries && _lru.Last != null)
            {
                var victimNode = _lru.Last;
                _lru.RemoveLast();
                var victim = victimNode.Value;
                _map.Remove(victim.Key);
                victim.Evicted = true;
                if (victim.RefCount <= 0)
                {
                    victim.Dispose();
                }
            }
        }

        private static void DisposeOnUiThread(Bitmap bitmap)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                bitmap.Dispose();
            }
            else
            {
                Dispatcher.UIThread.Post(bitmap.Dispose, DispatcherPriority.Background);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _disposeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            var toDispose = new List<Bitmap>(_lru.Count + _activeImages.Count);
            var seen = new HashSet<Bitmap>(ReferenceEqualityComparer.Instance);

            foreach (var pair in _activeImages)
            {
                pair.Key.Source = null;
                if (pair.Value.Bitmap != null && seen.Add(pair.Value.Bitmap))
                {
                    toDispose.Add(pair.Value.Bitmap);
                    pair.Value.Bitmap = null;
                }
                pair.Value.RefCount = 0;
                pair.Value.Evicted = true;
            }
            _activeImages.Clear();
            _inFlightWaiters.Clear();

            foreach (var entry in _lru)
            {
                entry.Evicted = true;
                entry.RefCount = 0;
                if (entry.Bitmap != null && seen.Add(entry.Bitmap))
                {
                    toDispose.Add(entry.Bitmap);
                    entry.Bitmap = null;
                }
            }

            _lru.Clear();
            _map.Clear();
            _disposeCts.Dispose();

            if (toDispose.Count == 0)
            {
                return;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                for (int i = 0; i < toDispose.Count; i++)
                {
                    toDispose[i].Dispose();
                }
            }
            else
            {
                Dispatcher.UIThread.Post(() =>
                {
                    for (int i = 0; i < toDispose.Count; i++)
                    {
                        toDispose[i].Dispose();
                    }
                }, DispatcherPriority.Background);
            }
        }

        private sealed class CacheEntry : IDisposable
        {
            public CacheEntry(byte[] key, Bitmap? bitmap)
            {
                Key = key;
                Bitmap = bitmap;
            }

            public byte[] Key { get; }
            public Bitmap? Bitmap { get; set; }
            public int RefCount { get; set; }
            public bool Evicted { get; set; }

            public void Dispose()
            {
                var bitmap = Bitmap;
                Bitmap = null;
                if (bitmap != null)
                {
                    DisposeOnUiThread(bitmap);
                }
            }
        }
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
