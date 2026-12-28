using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Preview;

public sealed class FontPreviewPrepareResult : IDisposable
{
    private readonly IDisposable? _ownedResource;

    public FontPreviewPrepareResult(
        byte[]? renderedPngBytes = null,
        SKBitmap? atlasBitmap = null,
        IDisposable? ownedResource = null,
        string? infoText = null,
        string? fallbackText = null,
        string statusText = "")
    {
        RenderedPngBytes = renderedPngBytes;
        AtlasBitmap = atlasBitmap;
        _ownedResource = ownedResource;
        InfoText = infoText;
        FallbackText = fallbackText;
        StatusText = statusText;
    }

    public byte[]? RenderedPngBytes { get; }
    public SKBitmap? AtlasBitmap { get; }
    public string? InfoText { get; }
    public string? FallbackText { get; }
    public string StatusText { get; }

    public void Dispose()
    {
        _ownedResource?.Dispose();
    }
}

public sealed class GpuTextureSourceResult : IDisposable
{
    public Texture2D? DirectTexture { get; init; }
    public SKBitmap? DecodedBitmap { get; init; }
    public required string InfoText { get; init; }

    public void Dispose()
    {
        DecodedBitmap?.Dispose();
    }
}

public sealed class CpuImagePreviewResult : IDisposable
{
    private readonly IDisposable? _ownedResource;

    public CpuImagePreviewResult(
        SKBitmap? image,
        IDisposable? ownedResource,
        string infoText,
        string? failureReason,
        bool isTexture,
        bool fromCache,
        string? sourceKind,
        string statusText)
    {
        Image = image;
        _ownedResource = ownedResource;
        InfoText = infoText;
        FailureReason = failureReason;
        IsTexture = isTexture;
        FromCache = fromCache;
        SourceKind = sourceKind;
        StatusText = statusText;
    }

    public SKBitmap? Image { get; }
    public string InfoText { get; }
    public string? FailureReason { get; }
    public bool IsTexture { get; }
    public bool FromCache { get; }
    public string? SourceKind { get; }
    public string StatusText { get; }

    public void Dispose()
    {
        _ownedResource?.Dispose();
    }
}

public sealed record MediaPreviewExportContext(
    Func<IReadOnlyList<AssetItem>> GetSelectedAssets,
    Action<AssetItem> EnsureLazyAssetReady,
    Func<string, Task<string?>> PickExportFolderAsync,
    IDialogService DialogService,
    string? SuggestedStartDirectory,
    Action<string> SaveExportFolder,
    ExportOptionsState ExportOptions,
    Action<string> StatusUpdate,
    Action<string> OpenFolder);

public sealed class MediaPreviewCoordinator : IDisposable
{
    private TextureMipmapViewModel? _textureMipmap;
    private TextureArraySliceViewModel? _textureArraySlice;
    private Action<int>? _onMipChanged;
    private Action<int>? _onSliceChanged;

    public int CurrentTextureMipLevel { get; private set; }
    public Texture2DArrayConverter? CurrentTextureArray { get; private set; }
    public int CurrentTextureArraySlice { get; private set; }
    public string? TextureGpuInfo { get; private set; }
    public string? TextureGpuBackend { get; private set; }
    public TextAssetPreviewResult? CurrentTextAssetPreview { get; set; }
    public TextAssetDisplayMode CurrentTextAssetDisplayMode { get; set; } = TextAssetDisplayMode.Cards;
    public int ActiveExportMipLevel => _textureMipmap is { IsVisible: true } ? _textureMipmap.MipIndex : 0;

    public TextureMipmapViewModel AttachTextureMipmap(
        TextureMipmapViewModel viewModel,
        Func<Task> exportAllMipsHandler,
        Func<Task> exportHdrExrHandler,
        Func<Task> exportHdrTiffHandler,
        Action<int> onMipChanged)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        if (ReferenceEquals(_textureMipmap, viewModel))
        {
            _onMipChanged = onMipChanged;
            viewModel.ExportAllMipsHandler = exportAllMipsHandler;
            viewModel.ExportHdrExrHandler = exportHdrExrHandler;
            viewModel.ExportHdrTiffHandler = exportHdrTiffHandler;
            return viewModel;
        }

        if (_textureMipmap != null)
        {
            _textureMipmap.MipChanged -= HandleMipChanged;
            _textureMipmap.ExportAllMipsHandler = null;
            _textureMipmap.ExportHdrExrHandler = null;
            _textureMipmap.ExportHdrTiffHandler = null;
        }

        _onMipChanged = onMipChanged;
        viewModel.ExportAllMipsHandler = exportAllMipsHandler;
        viewModel.ExportHdrExrHandler = exportHdrExrHandler;
        viewModel.ExportHdrTiffHandler = exportHdrTiffHandler;
        viewModel.MipChanged += HandleMipChanged;
        _textureMipmap = viewModel;
        return viewModel;
    }

    public TextureArraySliceViewModel AttachTextureArraySlice(
        TextureArraySliceViewModel viewModel,
        Action<int> onSliceChanged)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        if (ReferenceEquals(_textureArraySlice, viewModel))
        {
            _onSliceChanged = onSliceChanged;
            return viewModel;
        }

        if (_textureArraySlice != null)
        {
            _textureArraySlice.SliceChanged -= HandleSliceChanged;
        }

        _onSliceChanged = onSliceChanged;
        viewModel.SliceChanged += HandleSliceChanged;
        _textureArraySlice = viewModel;
        return viewModel;
    }

    public TextureMipmapViewModel GetTextureMipmap(
        Func<Task> exportAllMipsHandler,
        Func<Task> exportHdrExrHandler,
        Func<Task> exportHdrTiffHandler,
        Action<int> onMipChanged)
    {
        return AttachTextureMipmap(
            _textureMipmap ?? new TextureMipmapViewModel(),
            exportAllMipsHandler,
            exportHdrExrHandler,
            exportHdrTiffHandler,
            onMipChanged);
    }

    public TextureArraySliceViewModel GetTextureArraySlice(Action<int> onSliceChanged)
    {
        return AttachTextureArraySlice(
            _textureArraySlice ?? new TextureArraySliceViewModel(),
            onSliceChanged);
    }

    public void BeginTexturePreview(Texture2D texture, TextureMipmapViewModel mipmapViewModel)
    {
        ArgumentNullException.ThrowIfNull(texture);
        ArgumentNullException.ThrowIfNull(mipmapViewModel);

        CurrentTextureMipLevel = 0;
        var mipChain = TextureMipmapService.ComputeMipChain(texture);
        mipmapViewModel.Show(texture, mipChain);
    }

    public void ResetTextureMipmapPreview()
    {
        CurrentTextureMipLevel = 0;
        _textureMipmap?.Hide();
    }

    public bool TrySelectTextureMipLevel(bool hasTexture, int mipLevel)
    {
        if (!hasTexture || mipLevel == CurrentTextureMipLevel)
        {
            return false;
        }

        CurrentTextureMipLevel = mipLevel;
        return true;
    }

    public void BeginTextureArrayPreview(Texture2DArrayConverter textureArray, TextureArraySliceViewModel sliceViewModel)
    {
        ArgumentNullException.ThrowIfNull(textureArray);
        ArgumentNullException.ThrowIfNull(sliceViewModel);

        CurrentTextureArray = textureArray;
        CurrentTextureArraySlice = 0;
        sliceViewModel.Show(textureArray.SliceCount);
    }

    public void ResetTextureArrayPreview()
    {
        CurrentTextureArray = null;
        CurrentTextureArraySlice = 0;
        _textureArraySlice?.Hide();
    }

    public bool TrySelectTextureArraySlice(int slice)
    {
        if (CurrentTextureArray == null || slice == CurrentTextureArraySlice)
        {
            return false;
        }

        CurrentTextureArraySlice = slice;
        return true;
    }

    public void SetGpuTextureInfo(string infoText, string backendName)
    {
        TextureGpuInfo = infoText;
        TextureGpuBackend = backendName;
    }

    public string? BuildGpuTextureInfoOverlay(bool[] channels)
    {
        if (TextureGpuInfo == null)
        {
            return null;
        }

        string activeChannels = FormatActiveChannels(channels);
        return $"{TextureGpuInfo}\nChannels: {activeChannels}\nRender mode: GPU ({TextureGpuBackend})";
    }

    public void ClearTextAssetPreview()
    {
        CurrentTextAssetPreview = null;
    }

    public void Dispose()
    {
        if (_textureMipmap != null)
        {
            _textureMipmap.MipChanged -= HandleMipChanged;
            _textureMipmap.ExportAllMipsHandler = null;
            _textureMipmap.ExportHdrExrHandler = null;
            _textureMipmap.ExportHdrTiffHandler = null;
        }

        if (_textureArraySlice != null)
        {
            _textureArraySlice.SliceChanged -= HandleSliceChanged;
        }

        _onMipChanged = null;
        _onSliceChanged = null;
        CurrentTextureArray = null;
        CurrentTextureArraySlice = 0;
        CurrentTextureMipLevel = 0;
        TextureGpuInfo = null;
        TextureGpuBackend = null;
        CurrentTextAssetPreview = null;
    }

    private void HandleMipChanged(int mipLevel) => _onMipChanged?.Invoke(mipLevel);

    private void HandleSliceChanged(int slice) => _onSliceChanged?.Invoke(slice);

    public static void ApplyPreviewChannelMask(SKBitmap image, bool[] channels, int validChannel)
    {
        bool keepR = channels[0];
        bool keepG = channels[1];
        bool keepB = channels[2];
        bool keepA = channels[3];
        if (keepR && keepG && keepB && keepA)
        {
            GC.KeepAlive(image);
            return;
        }

        var pixels = image.GetWritablePixelSpan();
        int width = image.Width;
        int height = image.Height;
        int rowBytes = image.RowBytes;
        int rowDataBytes = width * 4;
        byte fillColor = (validChannel == 1 && keepA) ? byte.MaxValue : byte.MinValue;

        byte andB = keepB ? byte.MaxValue : byte.MinValue;
        byte andG = keepG ? byte.MaxValue : byte.MinValue;
        byte andR = keepR ? byte.MaxValue : byte.MinValue;
        byte andA = keepA ? byte.MaxValue : byte.MinValue;
        byte orB = keepB ? byte.MinValue : fillColor;
        byte orG = keepG ? byte.MinValue : fillColor;
        byte orR = keepR ? byte.MinValue : fillColor;
        byte orA = keepA ? byte.MinValue : byte.MaxValue;

        var andMask128 = Vector128.Create(
            andB, andG, andR, andA, andB, andG, andR, andA,
            andB, andG, andR, andA, andB, andG, andR, andA);
        var orMask128 = Vector128.Create(
            orB, orG, orR, orA, orB, orG, orR, orA,
            orB, orG, orR, orA, orB, orG, orR, orA);
        var andMask256 = Vector256.Create(andMask128, andMask128);
        var orMask256 = Vector256.Create(orMask128, orMask128);

        for (int y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * rowBytes, rowDataBytes);
            int offset = 0;
            if (Vector256.IsHardwareAccelerated && rowDataBytes >= 32)
            {
                ref byte rowRef = ref MemoryMarshal.GetReference(row);
                int simdLimit = rowDataBytes - 32;
                while (offset <= simdLimit)
                {
                    var vec = Vector256.LoadUnsafe(ref rowRef, (nuint)offset);
                    ((vec & andMask256) | orMask256).StoreUnsafe(ref rowRef, (nuint)offset);
                    offset += 32;
                }
            }
            if (Vector128.IsHardwareAccelerated && offset <= rowDataBytes - 16)
            {
                ref byte rowRef = ref MemoryMarshal.GetReference(row);
                int simdLimit = rowDataBytes - 16;
                while (offset <= simdLimit)
                {
                    var vec = Vector128.LoadUnsafe(ref rowRef, (nuint)offset);
                    ((vec & andMask128) | orMask128).StoreUnsafe(ref rowRef, (nuint)offset);
                    offset += 16;
                }
            }
            for (; offset < rowDataBytes; offset += 4)
            {
                if (!keepB) row[offset] = fillColor;
                if (!keepG) row[offset + 1] = fillColor;
                if (!keepR) row[offset + 2] = fillColor;
                if (!keepA) row[offset + 3] = byte.MaxValue;
            }
        }

        GC.KeepAlive(image);
    }

    public static void MakeAlphaOnlyTextureVisible(SKBitmap image)
    {
        long rgbSignal = 0;
        long alphaSignal = 0;
        int samples = 0;
        byte minAlpha = byte.MaxValue;
        byte maxAlpha = byte.MinValue;
        int width = image.Width;
        int height = image.Height;
        int rowBytes = image.RowBytes;
        int stepX = Math.Max(1, width / 128);
        int stepY = Math.Max(1, height / 128);

        var pixels = image.GetWritablePixelSpan();
        for (int y = 0; y < height; y += stepY)
        {
            var row = pixels.Slice(y * rowBytes, width * 4);
            for (int x = 0; x < width; x += stepX)
            {
                int offset = x * 4;
                byte b = row[offset];
                byte g = row[offset + 1];
                byte r = row[offset + 2];
                byte a = row[offset + 3];
                rgbSignal += r + g + b;
                alphaSignal += a;
                minAlpha = Math.Min(minAlpha, a);
                maxAlpha = Math.Max(maxAlpha, a);
                samples++;
            }
        }

        if (samples == 0
            || rgbSignal / (samples * 3) >= 8
            || alphaSignal / samples <= 8
            || maxAlpha - minAlpha <= 16)
        {
            GC.KeepAlive(image);
            return;
        }

        int rowDataBytes = width * 4;
        var shuffle128 = Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
        var opaque128 = Vector128.Create((byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
        var shuffle256 = Vector256.Create(
            (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
            19, 19, 19, 19, 23, 23, 23, 23, 27, 27, 27, 27, 31, 31, 31, 31);
        var opaque256 = Vector256.Create(opaque128, opaque128);

        for (int y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * rowBytes, rowDataBytes);
            int offset = 0;
            if (Vector256.IsHardwareAccelerated && rowDataBytes >= 32)
            {
                ref byte rowRef = ref MemoryMarshal.GetReference(row);
                int simdLimit = rowDataBytes - 32;
                while (offset <= simdLimit)
                {
                    var vec = Vector256.LoadUnsafe(ref rowRef, (nuint)offset);
                    (Vector256.Shuffle(vec, shuffle256) | opaque256).StoreUnsafe(ref rowRef, (nuint)offset);
                    offset += 32;
                }
            }
            if (Vector128.IsHardwareAccelerated && offset <= rowDataBytes - 16)
            {
                ref byte rowRef = ref MemoryMarshal.GetReference(row);
                int simdLimit = rowDataBytes - 16;
                while (offset <= simdLimit)
                {
                    var vec = Vector128.LoadUnsafe(ref rowRef, (nuint)offset);
                    (Vector128.Shuffle(vec, shuffle128) | opaque128).StoreUnsafe(ref rowRef, (nuint)offset);
                    offset += 16;
                }
            }
            for (; offset < rowDataBytes; offset += 4)
            {
                byte value = row[offset + 3];
                row[offset] = value;
                row[offset + 1] = value;
                row[offset + 2] = value;
                row[offset + 3] = byte.MaxValue;
            }
        }

        GC.KeepAlive(image);
    }

    public static bool LimitPreviewImage(ref SKBitmap image, int maxDimension)
    {
        var maxSide = Math.Max(image.Width, image.Height);
        if (maxSide <= maxDimension)
        {
            return false;
        }

        var scale = maxDimension / (float)maxSide;
        var width = Math.Max(1, (int)Math.Round(image.Width * scale));
        var height = Math.Max(1, (int)Math.Round(image.Height * scale));
        var resizedInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var resized = image.Resize(resizedInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        if (resized == null)
        {
            return false;
        }

        image.Dispose();
        image = resized;
        return true;
    }

    public static SKBitmap? ConvertToBgra8888IfNeeded(SKBitmap image, out SKBitmap source)
    {
        ArgumentNullException.ThrowIfNull(image);

        int width = image.Width;
        int height = image.Height;
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(image), $"Bitmap dimensions must be positive ({width}x{height}).");
        }

        if (image.ColorType == SKColorType.Bgra8888)
        {
            source = image;
            return null;
        }

        var targetAlpha = image.AlphaType switch
        {
            SKAlphaType.Opaque => SKAlphaType.Opaque,
            SKAlphaType.Premul => SKAlphaType.Premul,
            _ => SKAlphaType.Unpremul
        };
        var targetInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, targetAlpha);
        var converted = new SKBitmap(targetInfo);
        try
        {
            using var pixmap = image.PeekPixels();
            bool copied = pixmap != null
                ? pixmap.ReadPixels(targetInfo, converted.GetPixels(), converted.RowBytes, 0, 0)
                : image.CopyTo(converted, SKColorType.Bgra8888);
            if (!copied)
            {
                throw new InvalidOperationException($"Failed to convert bitmap from {image.ColorType} to Bgra8888.");
            }

            source = converted;
            return converted;
        }
        catch
        {
            converted.Dispose();
            throw;
        }
    }

    public static unsafe void CopyBgraBitmapToFramebuffer(SKBitmap source, IntPtr destinationAddress, int destinationRowBytes)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (destinationAddress == IntPtr.Zero)
        {
            throw new ArgumentException("Destination framebuffer address is zero.", nameof(destinationAddress));
        }

        int width = source.Width;
        int height = source.Height;
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(source), $"Bitmap dimensions must be positive ({width}x{height}).");
        }

        int bytesPerRow = checked(width * 4);
        int srcRowBytes = source.RowBytes;
        if (srcRowBytes < bytesPerRow)
        {
            throw new InvalidOperationException($"Source bitmap RowBytes ({srcRowBytes}) is smaller than row byte width ({bytesPerRow}).");
        }

        if (destinationRowBytes < bytesPerRow)
        {
            throw new ArgumentOutOfRangeException(nameof(destinationRowBytes), $"Destination RowBytes ({destinationRowBytes}) is smaller than row byte width ({bytesPerRow}).");
        }

        IntPtr srcPtr = source.GetPixels();
        if (srcPtr == IntPtr.Zero)
        {
            throw new InvalidOperationException("Source bitmap has no accessible pixel buffer.");
        }

        if (srcRowBytes == bytesPerRow && destinationRowBytes == bytesPerRow)
        {
            long totalBytes = (long)bytesPerRow * height;
            Buffer.MemoryCopy((void*)srcPtr, (void*)destinationAddress, totalBytes, totalBytes);
        }
        else
        {
            byte* srcBase = (byte*)srcPtr;
            byte* dstBase = (byte*)destinationAddress;
            for (int y = 0; y < height; y++)
            {
                Buffer.MemoryCopy(
                    srcBase + (long)y * srcRowBytes,
                    dstBase + (long)y * destinationRowBytes,
                    destinationRowBytes,
                    bytesPerRow);
            }
        }

        GC.KeepAlive(source);
    }

    public static int CountActiveChannels(bool[] channels)
    {
        int count = 0;
        int len = Math.Min(4, channels.Length);
        for (int i = 0; i < len; i++)
        {
            if (channels[i])
            {
                count++;
            }
        }

        return count;
    }

    public static string FormatActiveChannels(bool[] channels)
    {
        string[] names = ["R", "G", "B", "A"];
        var active = new List<string>(4);
        int len = Math.Min(4, channels.Length);
        for (int i = 0; i < len; i++)
        {
            if (channels[i])
            {
                active.Add(names[i]);
            }
        }

        return active.Count > 0 ? string.Join(" ", active) : "None";
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }

    public static SKBitmap? DecodeTextureMipForPreview(Texture2D? texture, int mipLevel, bool flip = true)
    {
        if (texture == null)
        {
            return null;
        }

        var decoded = TextureMipmapService.DecodeMipLevel(
            texture,
            mipLevel,
            flip: flip,
            unpackNormalMap: true,
            forceNormalMapUnpack: false);

        if (decoded == null && mipLevel == 0)
        {
            return texture.ConvertToImage(flip);
        }

        return decoded;
    }

    public static string BuildTextureMipPreviewInfo(Texture2D? texture, int mipLevel)
    {
        if (texture == null)
        {
            return string.Empty;
        }

        var chain = TextureMipmapService.ComputeMipChain(texture);
        int clampedMip = chain.Count > 0 ? Math.Clamp(mipLevel, 0, chain.Count - 1) : 0;
        var sb = new StringBuilder();
        sb.Append($"Width: {texture.m_Width}");
        sb.Append($"\nHeight: {texture.m_Height}");

        bool isHdr = HdrTextureExporter.IsHdrFormat(texture.m_TextureFormat);
        sb.Append(isHdr
            ? $"\nFormat: {texture.m_TextureFormat} (HDR)"
            : $"\nFormat: {texture.m_TextureFormat}");

        if (chain.Count > 0)
        {
            var mip = chain[clampedMip];
            sb.Append($"\nMip Level: {mip.Level} / {chain.Count} ({mip.Width}×{mip.Height})");
            sb.Append($"\nMip Bytes: {FormatBytes(mip.ByteSize)}");
        }

        if (texture.m_TextureSettings != null)
        {
            switch (texture.m_TextureSettings.m_FilterMode)
            {
                case 0: sb.Append("\nFilter Mode: Point"); break;
                case 1: sb.Append("\nFilter Mode: Bilinear"); break;
                case 2: sb.Append("\nFilter Mode: Trilinear"); break;
            }

            sb.Append($"\nAnisotropic level: {texture.m_TextureSettings.m_Aniso}");
            sb.Append($"\nMip map bias: {texture.m_TextureSettings.m_MipBias}");
            switch (texture.m_TextureSettings.m_WrapMode)
            {
                case 0: sb.Append("\nWrap mode: Repeat"); break;
                case 1: sb.Append("\nWrap mode: Clamp"); break;
            }
        }

        return sb.ToString();
    }

    public static SKBitmap? DecodeTextureArraySliceForPreview(Texture2DArrayConverter textureArray, int slice)
    {
        return textureArray.ConvertSliceToImage(slice, flip: true);
    }

    public static SKBitmap? DecodeTextureArraySliceForPreview(Texture2DArrayConverter textureArray, int slice, int maxSide)
    {
        return maxSide > 0
            ? textureArray.ConvertSliceToImage(slice, maxSide, flip: true)
            : textureArray.ConvertSliceToImage(slice, flip: true);
    }

    public static string BuildTextureArrayPreviewInfo(Texture2DArrayConverter textureArray, int slice)
    {
        return $"Width: {textureArray.Width}\nHeight: {textureArray.Height}\nFormat: {textureArray.Format}"
            + $"\nSlice: {slice + 1} of {Math.Max(1, textureArray.SliceCount)}\nMip count: {textureArray.MipCount}";
    }

    public static string DescribeTextureArrayFailure(Texture2DArrayConverter textureArray)
    {
        if (textureArray.IsTruncated)
        {
            return "Texture2DArray data is truncated";
        }

        return textureArray.IsFormatSupported
            ? $"Could not decode Texture2DArray slice ({textureArray.Format})"
            : $"Unsupported Texture2DArray format: {textureArray.Format}";
    }

    public static GpuTextureSourceResult PrepareGpuTextureSource(
        Texture2D? previewTexture,
        int previewTextureMipLevel,
        Sprite? previewSprite,
        Texture2DArrayConverter? previewTextureArray,
        int previewTextureArraySlice,
        Action<Sprite, CancellationToken> ensureSpriteDependencies,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (previewTexture != null)
        {
            string infoText = BuildTextureMipPreviewInfo(previewTexture, previewTextureMipLevel);
            if (previewTextureMipLevel > 0)
            {
                var mipImage = DecodeTextureMipForPreview(previewTexture, previewTextureMipLevel, flip: true)
                    ?? throw new InvalidOperationException($"Failed to decode mip level {previewTextureMipLevel} for {previewTexture.m_Name}.");
                return new GpuTextureSourceResult { DecodedBitmap = mipImage, InfoText = infoText };
            }

            return new GpuTextureSourceResult { DirectTexture = previewTexture, InfoText = infoText };
        }

        if (previewTextureArray != null)
        {
            var sliceImage = DecodeTextureArraySliceForPreview(previewTextureArray, previewTextureArraySlice)
                ?? throw new InvalidOperationException(DescribeTextureArrayFailure(previewTextureArray));
            string infoText = BuildTextureArrayPreviewInfo(previewTextureArray, previewTextureArraySlice);
            return new GpuTextureSourceResult { DecodedBitmap = sliceImage, InfoText = infoText };
        }

        var sprite = previewSprite ?? throw new InvalidOperationException("No texture or sprite selected for preview.");
        ensureSpriteDependencies(sprite, token);
        token.ThrowIfCancellationRequested();

        var decodedImage = sprite.GetImage()
            ?? throw new InvalidOperationException("Failed to decode sprite image on CPU.");
        return new GpuTextureSourceResult
        {
            DecodedBitmap = decodedImage,
            InfoText = $"Width: {decodedImage.Width}\nHeight: {decodedImage.Height}\n"
        };
    }

    internal static CpuImagePreviewResult PrepareCpuImagePreview(
        Texture2D? previewTexture,
        int previewTextureMipLevel,
        Sprite? previewSprite,
        Texture2DArrayConverter? previewTextureArray,
        int previewTextureArraySlice,
        bool[] channelsSnapshot,
        int maxInlineDimension,
        Func<Texture2D, int, TexturePreviewImageResult?> loadThumbnail,
        Action<Sprite, CancellationToken> ensureSpriteDependencies,
        CancellationToken token)
    {
        IDisposable? ownedResource = null;
        try
        {
            token.ThrowIfCancellationRequested();
            bool isTexture = previewTexture != null || previewTextureArray != null;
            var decoded = DecodeCpuPreviewSource(
                previewTexture,
                previewTextureMipLevel,
                previewSprite,
                previewTextureArray,
                previewTextureArraySlice,
                maxInlineDimension,
                loadThumbnail,
                ensureSpriteDependencies,
                token);
            ownedResource = decoded.OwnedResource;

            token.ThrowIfCancellationRequested();

            if (decoded.Image == null)
            {
                ownedResource?.Dispose();
                return new CpuImagePreviewResult(
                    image: null,
                    ownedResource: null,
                    infoText: string.Empty,
                    failureReason: DescribeCpuPreviewFailure(previewTexture, previewSprite, previewTextureArray),
                    isTexture: isTexture,
                    fromCache: false,
                    sourceKind: null,
                    statusText: string.Empty);
            }

            int validChannel = CountActiveChannels(channelsSnapshot);
            if (validChannel != 4)
            {
                ApplyPreviewChannelMask(decoded.Image, channelsSnapshot, validChannel);
            }

            token.ThrowIfCancellationRequested();

            string finalInfoText = decoded.InfoText
                + $"\nChannels: {FormatActiveChannels(channelsSnapshot)}"
                + "\nRender mode: CPU (Fallback)";
            string sourceKind = isTexture ? "texture-thumbnail-png" : "sprite";
            string statusText = isTexture ? "'Ctrl'+'R'/'G'/'B'/'A' for Channel Toggle" : string.Empty;

            var result = new CpuImagePreviewResult(
                image: decoded.Image,
                ownedResource: ownedResource,
                infoText: finalInfoText,
                failureReason: null,
                isTexture: isTexture,
                fromCache: decoded.FromCache,
                sourceKind: sourceKind,
                statusText: statusText);
            ownedResource = null;
            return result;
        }
        catch
        {
            ownedResource?.Dispose();
            throw;
        }
    }

    private static (SKBitmap? Image, IDisposable? OwnedResource, string InfoText, bool FromCache) DecodeCpuPreviewSource(
        Texture2D? previewTexture,
        int previewTextureMipLevel,
        Sprite? previewSprite,
        Texture2DArrayConverter? previewTextureArray,
        int previewTextureArraySlice,
        int maxInlineDimension,
        Func<Texture2D, int, TexturePreviewImageResult?> loadThumbnail,
        Action<Sprite, CancellationToken> ensureSpriteDependencies,
        CancellationToken token)
    {
        if (previewTexture != null)
        {
            if (previewTextureMipLevel > 0)
            {
                var mipBitmap = DecodeTextureMipForPreview(previewTexture, previewTextureMipLevel, flip: true);
                if (mipBitmap == null)
                {
                    return (null, null, string.Empty, false);
                }

                bool downscaled = LimitPreviewImage(ref mipBitmap, maxInlineDimension);
                string infoText = BuildTextureMipPreviewInfo(previewTexture, previewTextureMipLevel);
                if (downscaled)
                {
                    infoText += $"\nPreview texture downscaled to {mipBitmap.Width}x{mipBitmap.Height}";
                }

                return (mipBitmap, mipBitmap, infoText, false);
            }

            var cachedResult = loadThumbnail(previewTexture, maxInlineDimension);
            if (cachedResult == null || cachedResult.Image == null)
            {
                cachedResult?.Dispose();
                return (null, null, string.Empty, false);
            }

            var image = cachedResult.Image;
            string baseInfo = BuildTextureMipPreviewInfo(previewTexture, 0);
            if (cachedResult.Downscaled)
            {
                baseInfo += $"\nPreview texture downscaled to {image.Width}x{image.Height}";
            }

            if (cachedResult.FromCache)
            {
                baseInfo += "\nPreview texture loaded from cache";
            }

            return (image, cachedResult, baseInfo, cachedResult.FromCache);
        }

        if (previewTextureArray != null)
        {
            var sliceImage = DecodeTextureArraySliceForPreview(previewTextureArray, previewTextureArraySlice, maxInlineDimension);
            if (sliceImage == null)
            {
                return (null, null, string.Empty, false);
            }

            bool downscaled = LimitPreviewImage(ref sliceImage, maxInlineDimension)
                || sliceImage.Width < previewTextureArray.Width
                || sliceImage.Height < previewTextureArray.Height;
            string infoText = BuildTextureArrayPreviewInfo(previewTextureArray, previewTextureArraySlice);
            if (downscaled)
            {
                infoText += $"\nPreview texture downscaled to {sliceImage.Width}x{sliceImage.Height}";
            }

            return (sliceImage, sliceImage, infoText, false);
        }

        if (previewSprite != null)
        {
            ensureSpriteDependencies(previewSprite, token);
            token.ThrowIfCancellationRequested();
            var spriteImage = previewSprite.GetImage();
            if (spriteImage == null)
            {
                return (null, null, string.Empty, false);
            }

            return (spriteImage, spriteImage, $"Width: {spriteImage.Width}\nHeight: {spriteImage.Height}\n", false);
        }

        return (null, null, string.Empty, false);
    }

    private static string DescribeCpuPreviewFailure(
        Texture2D? previewTexture,
        Sprite? previewSprite,
        Texture2DArrayConverter? previewTextureArray)
    {
        if (previewTexture != null)
        {
            return $"Unsupported Texture Format: {previewTexture.m_TextureFormat}";
        }

        if (previewTextureArray != null)
        {
            return DescribeTextureArrayFailure(previewTextureArray);
        }

        if (previewSprite != null)
        {
            if (previewSprite.m_SpriteAtlas != null
                && previewSprite.m_SpriteAtlas.TryGet(out var atlas)
                && atlas.m_RenderDataMap.TryGetValue(previewSprite.m_RenderDataKey, out var atlasData)
                && atlasData.texture.TryGet(out var tex1))
            {
                return $"Unsupported Sprite Texture Format: {tex1.m_TextureFormat}";
            }

            if (previewSprite.m_RD.texture.TryGet(out var tex2))
            {
                return $"Unsupported Sprite Texture Format: {tex2.m_TextureFormat}";
            }
        }

        return "Unsupported image for preview";
    }

    public static async Task RunGpuTexturePreparationAsync<TBackend, TPayload>(
        Func<Task<(TBackend, string)>> getBackendAsync,
        Texture2D? texture,
        int mipLevel,
        Sprite? sprite,
        Texture2DArrayConverter? textureArray,
        int textureArraySlice,
        Action<Sprite, CancellationToken> ensureSpriteDependencies,
        Func<Texture2D, TBackend, CancellationToken, TPayload> prepareDirectTexture,
        Func<SKBitmap, TBackend, CancellationToken, TPayload> prepareDecodedBitmap,
        Action<TPayload, string, string> onPrepared,
        Action<string> onError,
        CancellationToken token)
    {
        try
        {
            var (capabilities, backendName) = await getBackendAsync();
            await Task.Run(() =>
            {
                using var source = PrepareGpuTextureSource(
                    texture,
                    mipLevel,
                    sprite,
                    textureArray,
                    textureArraySlice,
                    ensureSpriteDependencies,
                    token);
                token.ThrowIfCancellationRequested();
                var payload = source.DirectTexture != null
                    ? prepareDirectTexture(source.DirectTexture, capabilities, token)
                    : prepareDecodedBitmap(source.DecodedBitmap!, capabilities, token);
                token.ThrowIfCancellationRequested();
                onPrepared(payload, source.InfoText, backendName);
            }, token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            onError(ex.Message);
        }
    }

    internal static void RunFontPreview(
        AssetsManager assetsManager,
        AssetStudio.Font font,
        int maxInlineDimension,
        Func<bool> isCancelled,
        CancellationToken token,
        Action<AssetStudio.Object?[]> setActiveDependencies,
        Func<Texture2D, int, TexturePreviewImageResult?> loadThumbnail,
        Func<AssetHandle, AssetStudio.Object?> resolveSemanticHandle,
        Func<Material, Texture2D?> findTextureForMaterial,
        Action<byte[], string, string> onPngReady,
        Action<SKBitmap, string, string> onAtlasReady,
        Action<string, string> onFallback)
    {
        bool hasEmbeddedData = font.m_FontData is { Length: > 0 };
        _ = Task.Run(() =>
        {
            try
            {
                using var result = hasEmbeddedData
                    ? PrepareEmbeddedFontPreview(font, isCancelled)
                    : PrepareLegacyFontPreview(
                        assetsManager,
                        font,
                        maxInlineDimension,
                        setActiveDependencies,
                        loadThumbnail,
                        resolveSemanticHandle,
                        findTextureForMaterial,
                        token);

                if (result.RenderedPngBytes != null)
                {
                    onPngReady(result.RenderedPngBytes, result.InfoText ?? string.Empty, result.StatusText);
                }
                else if (result.AtlasBitmap != null)
                {
                    onAtlasReady(result.AtlasBitmap, result.InfoText ?? string.Empty, result.StatusText);
                }
                else
                {
                    onFallback(result.FallbackText ?? string.Empty, result.StatusText);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Font preview failed for {font.m_Name}: {ex.Message}");
                string statusText = hasEmbeddedData
                    ? $"Unsupported font preview: {ex.Message}"
                    : $"Legacy font preview error: {ex.Message}";
                string fallbackText;
                try
                {
                    fallbackText = PreviewSessionViewModel.TruncatePreviewText(
                        hasEmbeddedData
                            ? FontAssetPreviewRenderer.BuildFallbackText(font, ex.Message)
                            : FontAssetPreviewRenderer.BuildLegacyFontFallbackText(font, ex.Message));
                }
                catch
                {
                    fallbackText = PreviewSessionViewModel.TruncatePreviewText(
                        $"Failed to preview font {font.m_Name}:{Environment.NewLine}{ex.Message}");
                }

                onFallback(fallbackText, statusText);
            }
        }, token);
    }

    internal static void RunCpuImagePreview(
        Texture2D? texture,
        int mipLevel,
        Sprite? sprite,
        Texture2DArrayConverter? textureArray,
        int textureArraySlice,
        bool[] channelsSnapshot,
        int maxInlineDimension,
        Func<Texture2D, int, TexturePreviewImageResult?> loadThumbnail,
        Action<Sprite, CancellationToken> ensureSpriteDependencies,
        CancellationToken token,
        Action<CpuImagePreviewResult> onImageReady,
        Action<string> onFailure)
    {
        _ = Task.Run(() =>
        {
            try
            {
                using var result = PrepareCpuImagePreview(
                    texture,
                    mipLevel,
                    sprite,
                    textureArray,
                    textureArraySlice,
                    channelsSnapshot,
                    maxInlineDimension,
                    loadThumbnail,
                    ensureSpriteDependencies,
                    token);

                if (result.Image == null)
                {
                    onFailure(result.FailureReason ?? "Unsupported image for preview");
                    return;
                }

                token.ThrowIfCancellationRequested();
                onImageReady(result);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"CPU image preview failed: {ex.Message}");
                onFailure($"Error generating preview: {ex.Message}");
            }
        }, token);
    }

    public static FontPreviewPrepareResult PrepareEmbeddedFontPreview(AssetStudio.Font font, Func<bool> isCancelled)
    {
        ArgumentNullException.ThrowIfNull(font);
        try
        {
            if (isCancelled())
            {
                throw new OperationCanceledException();
            }

            var fontData = font.m_FontData ?? Array.Empty<byte>();
            var pngBytes = FontAssetPreviewRenderer.RenderToPngBytes(font.m_Name, fontData, isCancelled, out var infoText);
            if (isCancelled())
            {
                throw new OperationCanceledException();
            }

            return new FontPreviewPrepareResult(
                renderedPngBytes: pngBytes,
                infoText: infoText,
                statusText: $"Font loaded: {font.m_Name}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            string fallbackText = PreviewSessionViewModel.TruncatePreviewText(
                FontAssetPreviewRenderer.BuildFallbackText(font, ex.Message));
            return new FontPreviewPrepareResult(
                fallbackText: fallbackText,
                statusText: $"Unsupported font preview: {ex.Message}");
        }
    }

    internal static FontPreviewPrepareResult PrepareLegacyFontPreview(
        AssetsManager assetsManager,
        AssetStudio.Font font,
        int maxInlineDimension,
        Action<AssetStudio.Object?[]> setActiveDependencies,
        Func<Texture2D, int, TexturePreviewImageResult?> loadThumbnail,
        Func<AssetHandle, AssetStudio.Object?> resolveSemanticHandle,
        Func<Material, Texture2D?> findTextureForMaterial,
        CancellationToken token)
    {
        TexturePreviewImageResult? previewImage = null;
        try
        {
            token.ThrowIfCancellationRequested();
            Texture2D? atlasTexture = ResolveLegacyFontAtlasTexture(
                assetsManager,
                font,
                resolveSemanticHandle,
                findTextureForMaterial);
            token.ThrowIfCancellationRequested();

            string? atlasError = null;
            if (atlasTexture != null)
            {
                try
                {
                    setActiveDependencies([font, atlasTexture]);
                    previewImage = loadThumbnail(atlasTexture, maxInlineDimension);
                    var image = previewImage?.Image;
                    if (image != null)
                    {
                        FontAssetPreviewRenderer.EnhanceFontAtlasVisibility(image);
                        token.ThrowIfCancellationRequested();
                        string infoText = FontAssetPreviewRenderer.BuildLegacyFontInfoText(font, atlasTexture);
                        var owned = previewImage;
                        previewImage = null;
                        return new FontPreviewPrepareResult(
                            atlasBitmap: image,
                            ownedResource: owned,
                            infoText: infoText,
                            statusText: $"Legacy bitmap font loaded: {font.m_Name} ({atlasTexture.m_Width}x{atlasTexture.m_Height})");
                    }

                    previewImage?.Dispose();
                    previewImage = null;
                    atlasError = $"Atlas texture '{atlasTexture.m_Name}' ({atlasTexture.m_TextureFormat}) could not be decoded.";
                }
                catch (OperationCanceledException)
                {
                    previewImage?.Dispose();
                    previewImage = null;
                    throw;
                }
                catch (Exception ex)
                {
                    previewImage?.Dispose();
                    previewImage = null;
                    atlasError = ex.Message;
                }
            }

            string fallbackText = PreviewSessionViewModel.TruncatePreviewText(
                FontAssetPreviewRenderer.BuildLegacyFontFallbackText(font, atlasError));
            string statusText = atlasError != null
                ? $"Legacy font metadata loaded ({atlasError})."
                : "Legacy system/custom font metadata loaded (no bitmap atlas).";
            return new FontPreviewPrepareResult(fallbackText: fallbackText, statusText: statusText);
        }
        catch (OperationCanceledException)
        {
            previewImage?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            previewImage?.Dispose();
            string fallbackText = PreviewSessionViewModel.TruncatePreviewText(
                FontAssetPreviewRenderer.BuildLegacyFontFallbackText(font, ex.Message));
            return new FontPreviewPrepareResult(
                fallbackText: fallbackText,
                statusText: $"Legacy font preview error: {ex.Message}");
        }
    }

    public static Texture2D? ResolveLegacyFontAtlasTexture(
        AssetsManager assetsManager,
        AssetStudio.Font font,
        Func<AssetHandle, AssetStudio.Object?> resolveSemanticHandle,
        Func<Material, Texture2D?> findTextureForMaterial)
    {
        if (font.m_Texture != null && !font.m_Texture.IsNull)
        {
            if (font.m_Texture.TryGet<Texture2D>(out var directTex) && directTex != null)
            {
                return directTex;
            }

            var resolved = ResolveTexturePPtrForOwnerPreview(assetsManager, font, font.m_Texture, resolveSemanticHandle);
            if (resolved != null)
            {
                return resolved;
            }
        }

        if (font.m_DefaultMaterial != null
            && !font.m_DefaultMaterial.IsNull
            && font.m_DefaultMaterial.TryGet(out var defaultMat)
            && defaultMat != null)
        {
            var matTex = findTextureForMaterial(defaultMat);
            if (matTex != null)
            {
                return matTex;
            }
        }

        return null;
    }

    public static Texture2D? ResolveTexturePPtrForOwnerPreview(
        AssetsManager assetsManager,
        AssetStudio.Object owner,
        PPtr<Texture> textureRef,
        Func<AssetHandle, AssetStudio.Object?> resolveSemanticHandle)
    {
        if (owner?.assetsFile == null || textureRef == null || textureRef.IsNull)
        {
            return null;
        }

        if (textureRef.TryGet<Texture2D>(out var directTex) && directTex != null)
        {
            return directTex;
        }

        if (!assetsManager.LazyLoading)
        {
            return null;
        }

        if (textureRef.TryGetAssetsFile(out var loadedSourceFile) && loadedSourceFile != null)
        {
            var handle = assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(loadedSourceFile, textureRef.m_PathID));
            if (handle != null && handle.Type == ClassIDType.Texture2D)
            {
                return resolveSemanticHandle(handle) as Texture2D;
            }
        }

        var candidateFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (textureRef.m_FileID == 0)
        {
            if (!string.IsNullOrWhiteSpace(owner.assetsFile.fileName))
            {
                candidateFileNames.Add(owner.assetsFile.fileName);
            }
        }
        else if (textureRef.m_FileID > 0
            && owner.assetsFile.m_Externals != null
            && textureRef.m_FileID - 1 < owner.assetsFile.m_Externals.Count)
        {
            var external = owner.assetsFile.m_Externals[textureRef.m_FileID - 1];
            AddCandidateFileName(candidateFileNames, external.fileName);
            AddCandidateFileName(candidateFileNames, external.pathName);

            if (assetsManager.TryFindSerializedFile(external.fileName, external.pathName, out var sourceFile) && sourceFile != null)
            {
                AddCandidateFileName(candidateFileNames, sourceFile.fileName);
                var handle = assetsManager.ProjectIndex.GetHandle(AssetHandle.BuildUniqueID(sourceFile, textureRef.m_PathID));
                if (handle != null && handle.Type == ClassIDType.Texture2D)
                {
                    return resolveSemanticHandle(handle) as Texture2D;
                }
            }
        }

        string? extPath = textureRef.m_FileID > 0
            && owner.assetsFile.m_Externals != null
            && textureRef.m_FileID - 1 < owner.assetsFile.m_Externals.Count
            ? owner.assetsFile.m_Externals[textureRef.m_FileID - 1]?.pathName
            : null;
        foreach (var fileName in candidateFileNames)
        {
            var handle = assetsManager.ProjectIndex
                .GetHandlesForFile(fileName)
                .FirstOrDefault(candidate => candidate.PathID == textureRef.m_PathID
                    && candidate.Type == ClassIDType.Texture2D
                    && UnityPlayerScope.MatchesReference(owner.assetsFile.originalPath, extPath, candidate.OriginalPath));
            if (handle != null)
            {
                return resolveSemanticHandle(handle) as Texture2D;
            }
        }

        return null;
    }

    private static void AddCandidateFileName(HashSet<string> candidates, string? fileNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
        {
            return;
        }

        candidates.Add(fileNameOrPath);
        var safeName = Path.GetFileName(
            fileNameOrPath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
        if (!string.IsNullOrWhiteSpace(safeName))
        {
            candidates.Add(safeName);
        }
    }

    public async Task ExportCurrentTextureMipChainAsync(Texture2D? currentPreviewTexture, MediaPreviewExportContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var texture = ResolveTargetTexture2DForAction(currentPreviewTexture, ctx.GetSelectedAssets(), ctx.EnsureLazyAssetReady);
        if (texture == null)
        {
            ctx.StatusUpdate("No Texture2D selected for mipmap export.");
            return;
        }

        var savePath = await ctx.PickExportFolderAsync("Select folder to export mipmap chain");
        if (string.IsNullOrWhiteSpace(savePath))
        {
            return;
        }

        ctx.SaveExportFolder(savePath);
        var imageFormat = ctx.ExportOptions.ConvertTextureFormat;
        ctx.StatusUpdate($"Exporting mipmap chain for '{texture.m_Name}'...");

        try
        {
            var result = await Task.Run(() => TextureMipmapService.ExportMipChain(
                texture,
                savePath,
                imageFormat: imageFormat,
                flip: true,
                unpackNormalMap: true,
                forceNormalMapUnpack: false));

            ctx.StatusUpdate($"Exported {result.ExportedMipLevels}/{result.TotalMipLevels} mip level(s) for '{result.TextureName}'.");
            if (ctx.ExportOptions.OpenAfterExport && result.ExportedMipLevels > 0)
            {
                ctx.OpenFolder(result.OutputDirectory);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error exporting texture mipmap chain", ex);
            ctx.StatusUpdate($"Mipmap export failed: {ex.Message}");
        }
    }

    public Task ExportCurrentTextureHdrExrAsync(Texture2D? currentPreviewTexture, MediaPreviewExportContext ctx) =>
        ExportCurrentTextureHdrAsync(isExr: true, currentPreviewTexture, ctx);

    public Task ExportCurrentTextureHdrTiffAsync(Texture2D? currentPreviewTexture, MediaPreviewExportContext ctx) =>
        ExportCurrentTextureHdrAsync(isExr: false, currentPreviewTexture, ctx);

    private async Task ExportCurrentTextureHdrAsync(bool isExr, Texture2D? currentPreviewTexture, MediaPreviewExportContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        string formatName = isExr ? "OpenEXR" : "32-bit Float TIFF";
        string shortLabel = isExr ? "OpenEXR" : "Float32 TIFF";

        var texture = ResolveTargetTexture2DForAction(currentPreviewTexture, ctx.GetSelectedAssets(), ctx.EnsureLazyAssetReady);
        if (texture == null)
        {
            ctx.StatusUpdate($"No Texture2D selected for {formatName} export.");
            return;
        }

        string safeName = AssetExportHelper.FixFileName(
            string.IsNullOrWhiteSpace(texture.m_Name) ? $"Texture2D_{texture.m_PathID}" : texture.m_Name);
        int mipLevel = ActiveExportMipLevel;
        string extension = isExr ? "exr" : "tif";
        FileTypeFilterSpec filter = isExr
            ? new FileTypeFilterSpec("OpenEXR (.exr)", "*.exr")
            : new FileTypeFilterSpec("32-bit Float TIFF (.tif)", "*.tif", "*.tiff");

        var savePath = await ctx.DialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: $"Export HDR Texture as {formatName}",
            suggestedFileName: $"{safeName}.{extension}",
            defaultExtension: extension,
            suggestedStartDirectory: ctx.SuggestedStartDirectory,
            fileTypeFilters: [filter]));

        if (string.IsNullOrWhiteSpace(savePath))
        {
            return;
        }

        var folder = Path.GetDirectoryName(savePath);
        if (!string.IsNullOrEmpty(folder))
        {
            ctx.SaveExportFolder(folder);
        }

        ctx.StatusUpdate($"Exporting '{texture.m_Name}' as {formatName}...");

        try
        {
            var result = await Task.Run(() => isExr
                ? HdrTextureExporter.ExportTextureToExr(
                    texture,
                    savePath,
                    pixelFormat: ExrPixelFormat.HalfFloat,
                    flipVertical: true,
                    mipLevel: mipLevel)
                : HdrTextureExporter.ExportTextureToFloat32Tiff(
                    texture,
                    savePath,
                    flipVertical: true,
                    mipLevel: mipLevel));

            if (result.Success)
            {
                var rangeNote = result.Metadata is { PreservedTrueFloatRange: true }
                    ? $"true HDR range (max lum {result.Metadata.MaxLuminance:0.##})"
                    : "converted linear float";
                ctx.StatusUpdate($"Exported {shortLabel}: {Path.GetFileName(result.OutputPath)} ({rangeNote}).");
                if (ctx.ExportOptions.OpenAfterExport && !string.IsNullOrEmpty(folder))
                {
                    ctx.OpenFolder(folder);
                }
            }
            else
            {
                var detail = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "Exporter returned failure without a diagnostic message."
                    : result.ErrorMessage;
                ctx.StatusUpdate($"{shortLabel} export failed: {detail}");
            }
        }
        catch (Exception ex)
        {
            if (!DiagnosticExceptionClassifier.IsRecorded(ex))
            {
                using (GUILogger.SuppressInteractivePresentation())
                {
                    Logger.Error(isExr ? "Error exporting HDR OpenEXR" : "Error exporting 32-bit Float TIFF", ex);
                }
                DiagnosticExceptionClassifier.MarkRecorded(ex);
            }
            ctx.StatusUpdate($"{shortLabel} export failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
        }
    }

    public async Task ExportSelectedSpriteAtlasMetadataAsync(Sprite? currentPreviewSprite, MediaPreviewExportContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var atlases = ResolveSelectedSpriteAtlasesForAction(currentPreviewSprite, ctx.GetSelectedAssets(), ctx.EnsureLazyAssetReady);
        if (atlases.Count == 0)
        {
            ctx.StatusUpdate("No SpriteAtlas selected for batch/metadata export.");
            return;
        }

        var savePath = await ctx.PickExportFolderAsync("Select folder to export SpriteAtlas batch & metadata");
        if (string.IsNullOrWhiteSpace(savePath))
        {
            return;
        }

        ctx.SaveExportFolder(savePath);
        var options = new SpriteAtlasExportOptions
        {
            ImageFormat = ctx.ExportOptions.ConvertTextureFormat,
            WebpQuality = ctx.ExportOptions.WebpQuality,
            WebpLossless = ctx.ExportOptions.WebpLossless,
            PreserveOriginalRect = false,
            ApplyAlphaMask = true,
            ExportImages = true,
            ExportManifestJson = true
        };

        ctx.StatusUpdate($"Exporting {atlases.Count} SpriteAtlas manifest(s)...");

        try
        {
            int totalSpritesExported = 0;
            int totalAtlasesExported = 0;

            await Task.Run(() =>
            {
                for (int i = 0; i < atlases.Count; i++)
                {
                    var atlas = atlases[i];
                    string targetDir = atlases.Count == 1
                        ? savePath
                        : Path.Combine(
                            savePath,
                            AssetExportHelper.FixFileName(
                                string.IsNullOrWhiteSpace(atlas.m_Name) ? $"SpriteAtlas_{atlas.m_PathID}" : atlas.m_Name));

                    var result = SpriteAtlasMetadataExporter.ExportSpriteAtlasBatch(atlas, targetDir, options);
                    totalSpritesExported += result.ExportedImages;
                    totalAtlasesExported++;
                }
            });

            ctx.StatusUpdate($"Exported {totalAtlasesExported} SpriteAtlas manifest(s) and {totalSpritesExported} sprite image(s).");
            if (ctx.ExportOptions.OpenAfterExport)
            {
                ctx.OpenFolder(savePath);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Error exporting SpriteAtlas metadata", ex);
            ctx.StatusUpdate($"SpriteAtlas export failed: {ex.Message}");
        }
    }

    public static Texture2D? ResolveTargetTexture2DForAction(
        Texture2D? currentPreviewTexture,
        IReadOnlyList<AssetItem> selectedAssets,
        Action<AssetItem> ensureLazyAssetReady)
    {
        if (currentPreviewTexture != null)
        {
            return currentPreviewTexture;
        }

        for (int i = 0; i < selectedAssets.Count; i++)
        {
            var item = selectedAssets[i];
            if (item.Type != ClassIDType.Texture2D && item.Asset is not Texture2D)
            {
                continue;
            }

            if (item.Asset == null)
            {
                ensureLazyAssetReady(item);
            }

            if (item.Asset is Texture2D texture)
            {
                return texture;
            }
        }

        return null;
    }

    public static List<SpriteAtlas> ResolveSelectedSpriteAtlasesForAction(
        Sprite? currentPreviewSprite,
        IReadOnlyList<AssetItem> selectedAssets,
        Action<AssetItem> ensureLazyAssetReady)
    {
        var atlases = new List<SpriteAtlas>();
        var seen = new HashSet<SpriteAtlas>(ReferenceEqualityComparer.Instance);

        for (int i = 0; i < selectedAssets.Count; i++)
        {
            var item = selectedAssets[i];
            if (item.Type == ClassIDType.SpriteAtlas || item.Asset is SpriteAtlas)
            {
                if (item.Asset == null)
                {
                    ensureLazyAssetReady(item);
                }

                if (item.Asset is SpriteAtlas atlas && seen.Add(atlas))
                {
                    atlases.Add(atlas);
                }
            }
            else if (item.Type == ClassIDType.Sprite || item.Asset is Sprite)
            {
                if (item.Asset == null)
                {
                    ensureLazyAssetReady(item);
                }

                if (item.Asset is Sprite sprite
                    && sprite.m_SpriteAtlas != null
                    && sprite.m_SpriteAtlas.TryGet(out var parentAtlas)
                    && parentAtlas != null
                    && seen.Add(parentAtlas))
                {
                    atlases.Add(parentAtlas);
                }
            }
        }

        if (atlases.Count == 0
            && currentPreviewSprite?.m_SpriteAtlas != null
            && currentPreviewSprite.m_SpriteAtlas.TryGet(out var previewAtlas)
            && previewAtlas != null)
        {
            atlases.Add(previewAtlas);
        }

        return atlases;
    }
}
