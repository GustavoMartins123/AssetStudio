#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Threading;

namespace AssetStudio.Avalonia.Controls;

/// <summary>
/// View-layer converter that decodes immutable PNG byte arrays into Avalonia <see cref="Bitmap"/> instances
/// cached in a bounded LRU cache keyed by the byte array reference.
/// Eviction removes entries without force-disposing instances that may still be bound by active controls;
/// call <see cref="ClearDecodedBitmapCache"/> after gallery teardown to dispose all cached bitmaps deterministically.
/// </summary>
public sealed class PngBytesToBitmapConverter : IValueConverter
{
    public static readonly PngBytesToBitmapConverter Instance = new();

    private const int MaxCachedBitmaps = 256;
    private readonly record struct BitmapCacheEntry(byte[] Key, Bitmap? Bitmap);
    private static readonly object CacheLock = new();
    private static readonly Dictionary<byte[], LinkedListNode<BitmapCacheEntry>> CacheMap = new(ReferenceEqualityComparer.Instance);
    private static readonly LinkedList<BitmapCacheEntry> CacheOrder = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not byte[] { Length: > 0 } bytes)
        {
            return null;
        }

        lock (CacheLock)
        {
            if (CacheMap.TryGetValue(bytes, out var existingNode))
            {
                CacheOrder.Remove(existingNode);
                CacheOrder.AddFirst(existingNode);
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

        lock (CacheLock)
        {
            if (CacheMap.TryGetValue(bytes, out var existingNode))
            {
                decoded?.Dispose();
                CacheOrder.Remove(existingNode);
                CacheOrder.AddFirst(existingNode);
                return existingNode.Value.Bitmap;
            }

            while (CacheMap.Count >= MaxCachedBitmaps && CacheOrder.Last != null)
            {
                var victim = CacheOrder.Last;
                CacheOrder.RemoveLast();
                CacheMap.Remove(victim.Value.Key);
            }

            var newNode = new LinkedListNode<BitmapCacheEntry>(new BitmapCacheEntry(bytes, decoded));
            CacheOrder.AddFirst(newNode);
            CacheMap[bytes] = newNode;
        }

        return decoded;
    }

    public static object? DecodeBitmapOffThread(byte[]? pngBytes)
    {
        if (pngBytes is not { Length: > 0 })
        {
            return null;
        }

        Bitmap? decoded = null;
        try
        {
            using var ms = new ReadOnlyMemoryStream(pngBytes);
            decoded = new Bitmap(ms);
            return decoded;
        }
        catch
        {
            decoded?.Dispose();
            return null;
        }
    }

    public static unsafe Bitmap? CreateBitmapFromBgraOffThread(byte[]? bgraPixels, int width, int height)
    {
        if (bgraPixels == null || width <= 0 || height <= 0)
        {
            return null;
        }

        int stride;
        long requiredBytes;
        try
        {
            stride = checked(width * 4);
            requiredBytes = (long)stride * height;
        }
        catch (OverflowException)
        {
            return null;
        }

        if (requiredBytes <= 0 || bgraPixels.Length < requiredBytes)
        {
            return null;
        }

        Bitmap? decoded = null;
        try
        {
            fixed (byte* ptr = bgraPixels)
            {
                decoded = new Bitmap(
                    PixelFormat.Bgra8888,
                    AlphaFormat.Unpremul,
                    (IntPtr)ptr,
                    new PixelSize(width, height),
                    new Vector(96, 96),
                    stride);
            }

            return decoded;
        }
        catch
        {
            decoded?.Dispose();
            return null;
        }
    }

    public static void DisposeBitmapsBatchSafely(IReadOnlyList<object>? bitmaps)
    {
        if (bitmaps == null || bitmaps.Count == 0)
        {
            return;
        }

        List<IDisposable>? disposables = null;
        for (int i = 0; i < bitmaps.Count; i++)
        {
            if (bitmaps[i] is IDisposable disposable)
            {
                disposables ??= new List<IDisposable>(bitmaps.Count - i);
                disposables.Add(disposable);
            }
        }

        if (disposables == null || disposables.Count == 0)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            DisposeListQuietly(disposables);
            return;
        }

        Dispatcher.UIThread.Post(() => DisposeListQuietly(disposables), DispatcherPriority.Background);
    }

    public static void DisposeBitmapSafely(object? bitmap)
    {
        if (bitmap is not IDisposable disposable)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            try
            {
                disposable.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                disposable.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }, DispatcherPriority.Background);
    }

    public static void ClearDecodedBitmapCache()
    {
        List<object>? toDispose = null;
        lock (CacheLock)
        {
            if (CacheOrder.Count > 0)
            {
                toDispose = new List<object>(CacheOrder.Count);
                foreach (var entry in CacheOrder)
                {
                    if (entry.Bitmap != null)
                    {
                        toDispose.Add(entry.Bitmap);
                    }
                }
            }

            CacheMap.Clear();
            CacheOrder.Clear();
        }

        DisposeBitmapsBatchSafely(toDispose);
    }

    private static void DisposeListQuietly(List<IDisposable> disposables)
    {
        for (int i = 0; i < disposables.Count; i++)
        {
            try
            {
                disposables[i].Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BindingOperations.DoNothing;
}

/// <summary>
/// View-layer converter that passes an already-decoded <see cref="IImage"/> instance straight to
/// <c>Image.Source</c> under compiled bindings without invoking synchronous decoding on the UI thread.
/// </summary>
public sealed class DecodedBitmapToImageSourceConverter : IValueConverter
{
    public static readonly DecodedBitmapToImageSourceConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value as IImage;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BindingOperations.DoNothing;
}

/// <summary>
/// View-layer converter that maps hex color strings (for example <c>#2E7D9E</c>) to cached
/// <see cref="ImmutableSolidColorBrush"/> instances.
/// </summary>
public sealed class HexColorToBrushConverter : IValueConverter
{
    public static readonly HexColorToBrushConverter Instance = new();

    private const int MaxCachedBrushes = 256;
    private static readonly IBrush FallbackBrush = new ImmutableSolidColorBrush(global::Avalonia.Media.Color.Parse("#3A404B"));
    private static readonly Dictionary<string, IBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string hex || string.IsNullOrWhiteSpace(hex))
        {
            return null;
        }

        return GetCachedBrush(hex);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BindingOperations.DoNothing;

    internal static IBrush GetCachedBrush(string hex)
    {
        lock (BrushCache)
        {
            if (BrushCache.TryGetValue(hex, out var cached))
            {
                return cached;
            }

            IBrush created = global::Avalonia.Media.Color.TryParse(hex, out var parsed)
                ? new ImmutableSolidColorBrush(parsed)
                : FallbackBrush;

            if (BrushCache.Count < MaxCachedBrushes)
            {
                BrushCache[hex] = created;
            }

            return created;
        }
    }
}

/// <summary>
/// View-layer converter that maps gallery card selection state to border thickness (<c>2</c> when selected, <c>1</c> otherwise).
/// </summary>
public sealed class BoolToSelectionBorderThicknessConverter : IValueConverter
{
    public static readonly BoolToSelectionBorderThicknessConverter Instance = new();

    private static readonly Thickness SelectedThickness = new(2);
    private static readonly Thickness DefaultThickness = new(1);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? SelectedThickness : DefaultThickness;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BindingOperations.DoNothing;
}

/// <summary>
/// View-layer converter that maps gallery card selection state to border brush (<c>#4DA3FF</c> when selected, <c>#3A404B</c> otherwise).
/// </summary>
public sealed class BoolToSelectionBorderBrushConverter : IValueConverter
{
    public static readonly BoolToSelectionBorderBrushConverter Instance = new();

    private static readonly IBrush SelectedBorderBrush = new ImmutableSolidColorBrush(global::Avalonia.Media.Color.Parse("#4DA3FF"));
    private static readonly IBrush DefaultBorderBrush = new ImmutableSolidColorBrush(global::Avalonia.Media.Color.Parse("#3A404B"));

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? SelectedBorderBrush : DefaultBorderBrush;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BindingOperations.DoNothing;
}
