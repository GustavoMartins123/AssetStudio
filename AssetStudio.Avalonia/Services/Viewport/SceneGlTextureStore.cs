#nullable enable
using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>Exclusive owner of base GL texture names. Edited texture views borrow
/// these names and invalidate their cached index tables only when residency changes.</summary>
internal sealed class SceneGlTextureStore
{
    private struct TextureSlotMetadata
    {
        public int Width;
        public int Height;
        public int MipLevels;
        public PixelInternalFormat Format;
        public long ByteSize;
    }

    private TextureSlotMetadata[]? _metadata;
    private long _totalTextureBytes;

    internal int[]? Ids { get; private set; }
    internal bool[]? Alpha { get; private set; }
    internal int Revision { get; private set; }
    internal long TotalTextureBytes => _totalTextureBytes;

    internal GpuMemoryCategoryBreakdown CaptureMemoryBreakdown() => new(TexturesBytes: _totalTextureBytes);

    internal void EnsureCapacity(int count)
    {
        if (count <= 0 || Ids is { } existing && existing.Length >= count) return;
        var ids = new int[count];
        var alpha = new bool[count];
        var metadata = new TextureSlotMetadata[count];
        if (Ids != null) Array.Copy(Ids, ids, Ids.Length);
        if (Alpha != null) Array.Copy(Alpha, alpha, Alpha.Length);
        if (_metadata != null) Array.Copy(_metadata, metadata, _metadata.Length);
        Ids = ids;
        Alpha = alpha;
        _metadata = metadata;
        Revision++;
    }

    public bool EvictTexture(int textureIndex)
    {
        var ids = Ids;
        var metadata = _metadata;
        if (ids == null || metadata == null || (uint)textureIndex >= (uint)ids.Length)
        {
            return false;
        }

        int texId = ids[textureIndex];
        long previousBytes = metadata[textureIndex].ByteSize;
        if (texId == 0 && previousBytes == 0L)
        {
            return false;
        }

        ids[textureIndex] = 0;
        if (Alpha != null)
        {
            Alpha[textureIndex] = false;
        }
        metadata[textureIndex] = default;
        _totalTextureBytes = Math.Max(0L, _totalTextureBytes - previousBytes);
        Revision++;
        if (texId != 0)
        {
            GL.DeleteTexture(texId);
        }
        return true;
    }

    public bool UpgradeTexture(
        int textureIndex,
        byte[] rgba,
        int width,
        int height,
        bool preserveAlpha,
        bool isSrgb = false)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (textureIndex < 0 || width <= 0 || height <= 0)
        {
            return false;
        }

        EnsureCapacity(textureIndex + 1);
        try
        {
            var internalFormat = isSrgb ? PixelInternalFormat.Srgb8Alpha8 : PixelInternalFormat.Rgba8;
            return UploadOrUpgradeSlot(textureIndex, rgba, width, height, preserveAlpha, rejectDowngrade: true, internalFormat);
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }

    public bool UpgradeFloatTexture(
        int textureIndex,
        Half[] rgba16,
        int width,
        int height,
        bool preserveAlpha)
    {
        ArgumentNullException.ThrowIfNull(rgba16);
        if (textureIndex < 0 || width <= 0 || height <= 0)
        {
            return false;
        }

        EnsureCapacity(textureIndex + 1);
        try
        {
            return UploadOrUpgradeFloatSlot(
                textureIndex,
                rgba16,
                width,
                height,
                preserveAlpha,
                PixelInternalFormat.Rgba16f,
                PixelType.HalfFloat,
                bytesPerPixel: 8L);
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }

    public bool UpgradeFloatTexture(
        int textureIndex,
        float[] rgba32,
        int width,
        int height,
        bool preserveAlpha)
    {
        ArgumentNullException.ThrowIfNull(rgba32);
        if (textureIndex < 0 || width <= 0 || height <= 0)
        {
            return false;
        }

        EnsureCapacity(textureIndex + 1);
        try
        {
            return UploadOrUpgradeFloatSlot(
                textureIndex,
                rgba32,
                width,
                height,
                preserveAlpha,
                PixelInternalFormat.Rgba32f,
                PixelType.Float,
                bytesPerPixel: 16L);
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }

    internal void Release()
    {
        var ids = Ids;
        Ids = null;
        Alpha = null;
        _metadata = null;
        _totalTextureBytes = 0L;
        if (ids == null) return;
        Revision++;
        foreach (int id in ids)
        {
            if (id != 0)
            {
                try { GL.DeleteTexture(id); } catch { }
            }
        }
    }

    internal void Upload(List<PendingScene3DTextureUpload> texBatch, int expectedTextureSlots, int currentLoadId)
    {
        if (texBatch.Count == 0) return;
        int maxIdx = expectedTextureSlots;
        for (int i = 0; i < texBatch.Count; i++)
        {
            if (texBatch[i].LoadId == currentLoadId && texBatch[i].TextureIndex + 1 > maxIdx)
            {
                maxIdx = texBatch[i].TextureIndex + 1;
            }
        }
        EnsureCapacity(maxIdx);
        if (Ids == null || _metadata == null) return;
        try
        {
            for (int i = 0; i < texBatch.Count; i++)
            {
                var item = texBatch[i];
                if (item.LoadId != currentLoadId || (uint)item.TextureIndex >= (uint)Ids.Length)
                {
                    continue;
                }

                if (item.HighPrecisionTexture is { } hpTex)
                {
                    if (TryConvertHighPrecisionToTopDownFloat(hpTex, out Half[]? halves, out float[]? floats))
                    {
                        if (halves != null)
                        {
                            UpgradeFloatTexture(item.TextureIndex, halves, hpTex.Width, hpTex.Height, item.PreserveAlpha);
                        }
                        else if (floats != null)
                        {
                            UpgradeFloatTexture(item.TextureIndex, floats, hpTex.Width, hpTex.Height, item.PreserveAlpha);
                        }
                    }
                    continue;
                }

                if (item.Width <= 0 || item.Height <= 0 || item.Rgba.Length < checked((long)item.Width * item.Height * 4L))
                {
                    continue;
                }

                UploadOrUpgradeSlot(item.TextureIndex, item.Rgba, item.Width, item.Height, item.PreserveAlpha, rejectDowngrade: false);
            }
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }

    internal static bool IsSupportedHighPrecisionFormat(PreviewTextureFormat format) =>
        PreviewTextureFormatInfo.IsUncompressedHighPrecisionFormat(format);

    internal static bool TryConvertHighPrecisionToTopDownFloat(
        ShaderPreviewTexture texture,
        out Half[]? rgba16,
        out float[]? rgba32)
    {
        rgba16 = null;
        rgba32 = null;
        if (texture.Width <= 0 || texture.Height <= 0 || texture.Pixels.Length == 0)
        {
            return false;
        }

        int width = texture.Width;
        int height = texture.Height;
        int pixelCount = checked(width * height);
        ReadOnlySpan<byte> bytes = texture.Pixels;

        switch (texture.Format)
        {
            case PreviewTextureFormat.Rgba32Float:
                if (bytes.Length < checked(pixelCount * 16)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.Slice(0, pixelCount * 16));
                    var dst = new float[checked(pixelCount * 4)];
                    int rowFloats = width * 4;
                    for (int y = 0; y < height; y++)
                    {
                        src.Slice((height - 1 - y) * rowFloats, rowFloats).CopyTo(dst.AsSpan(y * rowFloats, rowFloats));
                    }
                    rgba32 = dst;
                    return true;
                }
            case PreviewTextureFormat.R32Float:
                if (bytes.Length < checked(pixelCount * 4)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.Slice(0, pixelCount * 4));
                    var dst = new float[checked(pixelCount * 4)];
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = (height - 1 - y) * width;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            int o = dstRow + x * 4;
                            dst[o] = src[srcRow + x];
                            dst[o + 3] = 1f;
                        }
                    }
                    rgba32 = dst;
                    return true;
                }
            case PreviewTextureFormat.Rgba16Float:
                if (bytes.Length < checked(pixelCount * 8)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(bytes.Slice(0, pixelCount * 8));
                    var dst = new Half[checked(pixelCount * 4)];
                    int rowHalves = width * 4;
                    for (int y = 0; y < height; y++)
                    {
                        src.Slice((height - 1 - y) * rowHalves, rowHalves).CopyTo(dst.AsSpan(y * rowHalves, rowHalves));
                    }
                    rgba16 = dst;
                    return true;
                }
            case PreviewTextureFormat.Rg16Float:
                if (bytes.Length < checked(pixelCount * 4)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(bytes.Slice(0, pixelCount * 4));
                    var dst = new Half[checked(pixelCount * 4)];
                    Half zero = (Half)0f;
                    Half one = (Half)1f;
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = (height - 1 - y) * width * 2;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            int s = srcRow + x * 2;
                            int o = dstRow + x * 4;
                            dst[o] = src[s];
                            dst[o + 1] = src[s + 1];
                            dst[o + 2] = zero;
                            dst[o + 3] = one;
                        }
                    }
                    rgba16 = dst;
                    return true;
                }
            case PreviewTextureFormat.R16Float:
                if (bytes.Length < checked(pixelCount * 2)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(bytes.Slice(0, pixelCount * 2));
                    var dst = new Half[checked(pixelCount * 4)];
                    Half zero = (Half)0f;
                    Half one = (Half)1f;
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = (height - 1 - y) * width;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            int o = dstRow + x * 4;
                            dst[o] = src[srcRow + x];
                            dst[o + 1] = zero;
                            dst[o + 2] = zero;
                            dst[o + 3] = one;
                        }
                    }
                    rgba16 = dst;
                    return true;
                }
            case PreviewTextureFormat.R16Unorm:
                if (bytes.Length < checked(pixelCount * 2)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(bytes.Slice(0, pixelCount * 2));
                    var dst = new Half[checked(pixelCount * 4)];
                    Half zero = (Half)0f;
                    Half one = (Half)1f;
                    const float inv65535 = 1f / 65535f;
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = (height - 1 - y) * width;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            int o = dstRow + x * 4;
                            dst[o] = (Half)(src[srcRow + x] * inv65535);
                            dst[o + 1] = zero;
                            dst[o + 2] = zero;
                            dst[o + 3] = one;
                        }
                    }
                    rgba16 = dst;
                    return true;
                }
            case PreviewTextureFormat.R11G11B10Float:
                if (bytes.Length < checked(pixelCount * 4)) return false;
                {
                    var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes.Slice(0, pixelCount * 4));
                    var dst = new Half[checked(pixelCount * 4)];
                    Half one = (Half)1f;
                    for (int y = 0; y < height; y++)
                    {
                        int srcRow = (height - 1 - y) * width;
                        int dstRow = y * width * 4;
                        for (int x = 0; x < width; x++)
                        {
                            uint packed = src[srcRow + x];
                            int o = dstRow + x * 4;
                            dst[o] = (Half)UnpackUnsignedMiniFloat(packed & 0x7FFu, 6);
                            dst[o + 1] = (Half)UnpackUnsignedMiniFloat((packed >> 11) & 0x7FFu, 6);
                            dst[o + 2] = (Half)UnpackUnsignedMiniFloat((packed >> 22) & 0x3FFu, 5);
                            dst[o + 3] = one;
                        }
                    }
                    rgba16 = dst;
                    return true;
                }
            default:
                return false;
        }
    }

    private static float UnpackUnsignedMiniFloat(uint bits, int mantissaBits)
    {
        uint exp = (bits >> mantissaBits) & 0x1Fu;
        uint mant = bits & ((1u << mantissaBits) - 1u);
        if (exp == 0u)
        {
            return mant == 0u ? 0f : mant * MathF.ScaleB(1f, -14 - mantissaBits);
        }
        if (exp == 31u)
        {
            return mant == 0u ? float.PositiveInfinity : float.NaN;
        }
        uint f32Bits = ((exp + 112u) << 23) | (mant << (23 - mantissaBits));
        return BitConverter.UInt32BitsToSingle(f32Bits);
    }

    private bool UploadOrUpgradeSlot(
        int textureIndex,
        byte[] rgba,
        int width,
        int height,
        bool preserveAlpha,
        bool rejectDowngrade,
        PixelInternalFormat internalFormat = PixelInternalFormat.Rgba8)
    {
        if (Ids == null || _metadata == null || (uint)textureIndex >= (uint)Ids.Length)
        {
            return false;
        }

        int mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(width, height);
        long estimatedBytes = EstimateMipChainBytes(width, height, mipCount, bytesPerPixel: 4L);
        int existingId = Ids[textureIndex];
        var existingMeta = _metadata[textureIndex];

        if (rejectDowngrade && existingId != 0 && (width < existingMeta.Width || height < existingMeta.Height))
        {
            return false;
        }

        if (existingId != 0
            && existingMeta.Width == width
            && existingMeta.Height == height
            && existingMeta.MipLevels == mipCount
            && existingMeta.Format == internalFormat)
        {
            DrainGlErrors();
            GL.BindTexture(TextureTarget.Texture2D, existingId);
            GL.TexSubImage2D(
                TextureTarget.Texture2D,
                0,
                0,
                0,
                width,
                height,
                PixelFormat.Rgba,
                PixelType.UnsignedByte,
                rgba);
            GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
            CheckGlError("SceneGlTextureStore.Upload.SubImage", estimatedBytes);

            Alpha![textureIndex] = preserveAlpha && MeshPreviewControl.HasTransparentPixels(rgba);
            Revision++;
            return true;
        }

        int texId = 0;
        try
        {
            ExecuteWithGlOomRetry(() =>
            {
                if (texId == 0)
                {
                    texId = GL.GenTexture();
                }
                DrainGlErrors();
                GL.BindTexture(TextureTarget.Texture2D, texId);
                GL.TexImage2D(
                    TextureTarget.Texture2D,
                    0,
                    internalFormat,
                    width,
                    height,
                    0,
                    PixelFormat.Rgba,
                    PixelType.UnsignedByte,
                    rgba);
                GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                CheckGlError("SceneGlTextureStore.Upload", estimatedBytes);
            });

            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            bool alpha = preserveAlpha && MeshPreviewControl.HasTransparentPixels(rgba);
            int previous = Ids[textureIndex];
            long previousBytes = existingMeta.ByteSize;
            Ids[textureIndex] = texId;
            Alpha![textureIndex] = alpha;
            _metadata[textureIndex] = new TextureSlotMetadata
            {
                Width = width,
                Height = height,
                MipLevels = mipCount,
                Format = internalFormat,
                ByteSize = estimatedBytes
            };
            _totalTextureBytes = Math.Max(0L, SaturatingAdd(_totalTextureBytes - previousBytes, estimatedBytes));
            Revision++;
            texId = 0;
            if (previous != 0) GL.DeleteTexture(previous);
            return true;
        }
        finally
        {
            if (texId != 0) GL.DeleteTexture(texId);
        }
    }

    private bool UploadOrUpgradeFloatSlot<T>(
        int textureIndex,
        T[] pixels,
        int width,
        int height,
        bool preserveAlpha,
        PixelInternalFormat internalFormat,
        PixelType pixelType,
        long bytesPerPixel)
        where T : unmanaged
    {
        if (Ids == null || _metadata == null || (uint)textureIndex >= (uint)Ids.Length)
        {
            return false;
        }

        int mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(width, height);
        long estimatedBytes = EstimateMipChainBytes(width, height, mipCount, bytesPerPixel);
        var existingMeta = _metadata[textureIndex];

        int texId = 0;
        try
        {
            ExecuteWithGlOomRetry(() =>
            {
                if (texId == 0)
                {
                    texId = GL.GenTexture();
                }
                DrainGlErrors();
                GL.BindTexture(TextureTarget.Texture2D, texId);
                GL.TexImage2D(
                    TextureTarget.Texture2D,
                    0,
                    internalFormat,
                    width,
                    height,
                    0,
                    PixelFormat.Rgba,
                    pixelType,
                    pixels);
                GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                CheckGlError("SceneGlTextureStore.UploadFloat", estimatedBytes);
            });

            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            int previous = Ids[textureIndex];
            long previousBytes = existingMeta.ByteSize;
            Ids[textureIndex] = texId;
            Alpha![textureIndex] = preserveAlpha;
            _metadata[textureIndex] = new TextureSlotMetadata
            {
                Width = width,
                Height = height,
                MipLevels = mipCount,
                Format = internalFormat,
                ByteSize = estimatedBytes
            };
            _totalTextureBytes = Math.Max(0L, SaturatingAdd(_totalTextureBytes - previousBytes, estimatedBytes));
            Revision++;
            texId = 0;
            if (previous != 0) GL.DeleteTexture(previous);
            return true;
        }
        finally
        {
            if (texId != 0) GL.DeleteTexture(texId);
        }
    }

    private static long EstimateMipChainBytes(int width, int height, int mipLevels, long bytesPerPixel)
    {
        long total = 0L;
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        for (int mip = 0; mip < mipLevels; mip++)
        {
            total = SaturatingAdd(total, (long)w * h * bytesPerPixel);
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
        }
        return total;
    }

    private static long SaturatingAdd(long a, long b)
    {
        if (b <= 0L) return a;
        return a > long.MaxValue - b ? long.MaxValue : a + b;
    }

    private static void ExecuteWithGlOomRetry(Action action)
    {
        try
        {
            action();
        }
        catch (GpuMemoryAllocationException ex) when (ex.FailureKind == GpuAllocationFailureKind.OutOfDeviceMemory && !ex.RecoveryAttempted)
        {
            GL.Finish();
            DrainGlErrors();
            try
            {
                action();
            }
            catch (GpuMemoryAllocationException retryEx)
            {
                throw new GpuMemoryAllocationException(
                    retryEx.Message,
                    retryEx.FailureKind,
                    retryEx.BackendName,
                    requestedBytes: retryEx.RequestedBytes,
                    nativeErrorCode: retryEx.NativeErrorCode,
                    recoveryAttempted: true,
                    innerException: retryEx);
            }
        }
    }

    private static void DrainGlErrors()
    {
        for (int i = 0; i < 32 && GL.GetError() != ErrorCode.NoError; i++)
        {
        }
    }

    private static void CheckGlError(string operation, long requestedBytes = 0L)
    {
        ErrorCode firstError = ErrorCode.NoError;
        bool sawOom = false;
        for (int i = 0; i < 32; i++)
        {
            ErrorCode err = GL.GetError();
            if (err == ErrorCode.NoError)
            {
                break;
            }
            if (err == ErrorCode.OutOfMemory)
            {
                sawOom = true;
            }
            else if (firstError == ErrorCode.NoError)
            {
                firstError = err;
            }
        }

        if (sawOom)
        {
            throw new GpuMemoryAllocationException(
                $"OpenGL out of memory during {operation}.",
                GpuAllocationFailureKind.OutOfDeviceMemory,
                "OpenGL",
                requestedBytes: requestedBytes,
                nativeErrorCode: (int)ErrorCode.OutOfMemory);
        }
        if (firstError != ErrorCode.NoError)
        {
            throw new InvalidOperationException($"OpenGL error {firstError} during {operation}.");
        }
    }
}
