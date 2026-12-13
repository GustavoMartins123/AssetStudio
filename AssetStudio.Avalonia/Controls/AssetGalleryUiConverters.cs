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

namespace AssetStudio.Avalonia.Controls;

/// <summary>
/// View-layer converter that decodes immutable PNG byte arrays into Avalonia <see cref="Bitmap"/> instances
/// cached in a <see cref="ConditionalWeakTable{TKey,TValue}"/> keyed by the byte array reference.
/// While a materialized card or bounded thumbnail cache keeps the byte array alive, the corresponding
/// bitmap is never prematurely disposed; once the byte array is released, GC collects the entry safely.
/// </summary>
public sealed class PngBytesToBitmapConverter : IValueConverter
{
    public static readonly PngBytesToBitmapConverter Instance = new();

    private static readonly ConditionalWeakTable<byte[], Bitmap?> DecodedBitmapCache = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not byte[] { Length: > 0 } bytes)
        {
            return null;
        }

        if (DecodedBitmapCache.TryGetValue(bytes, out var cached))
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
            decoded?.Dispose();
            decoded = null;
        }

        if (!DecodedBitmapCache.TryAdd(bytes, decoded))
        {
            decoded?.Dispose();
            return DecodedBitmapCache.TryGetValue(bytes, out var existing) ? existing : null;
        }

        return decoded;
    }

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
