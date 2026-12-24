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

    public bool UpgradeTexture(int textureIndex, byte[] rgba, int width, int height, bool preserveAlpha)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (textureIndex < 0 || width <= 0 || height <= 0)
        {
            return false;
        }

        EnsureCapacity(textureIndex + 1);
        try
        {
            return UploadOrUpgradeSlot(textureIndex, rgba, width, height, preserveAlpha, rejectDowngrade: true);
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

                UploadOrUpgradeSlot(item.TextureIndex, item.Rgba, item.Width, item.Height, item.PreserveAlpha, rejectDowngrade: false);
            }
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }

    private bool UploadOrUpgradeSlot(int textureIndex, byte[] rgba, int width, int height, bool preserveAlpha, bool rejectDowngrade)
    {
        if (Ids == null || _metadata == null || (uint)textureIndex >= (uint)Ids.Length)
        {
            return false;
        }

        int mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(width, height);
        long estimatedBytes = EstimateRgba8MipChainBytes(width, height, mipCount);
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
            && existingMeta.Format == PixelInternalFormat.Rgba8)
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
                    PixelInternalFormat.Rgba8,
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
                Format = PixelInternalFormat.Rgba8,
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

    private static long EstimateRgba8MipChainBytes(int width, int height, int mipLevels)
    {
        long total = 0L;
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        for (int mip = 0; mip < mipLevels; mip++)
        {
            total = SaturatingAdd(total, (long)w * h * 4L);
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
