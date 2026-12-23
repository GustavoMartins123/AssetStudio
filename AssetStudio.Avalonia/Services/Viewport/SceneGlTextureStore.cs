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

                int mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(item.Width, item.Height);
                long estimatedBytes = EstimateRgba8MipChainBytes(item.Width, item.Height, mipCount);
                int existingId = Ids[item.TextureIndex];
                var existingMeta = _metadata[item.TextureIndex];

                if (existingId != 0
                    && existingMeta.Width == item.Width
                    && existingMeta.Height == item.Height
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
                        item.Width,
                        item.Height,
                        PixelFormat.Rgba,
                        PixelType.UnsignedByte,
                        item.Rgba);
                    GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                    CheckGlError("SceneGlTextureStore.Upload.SubImage", estimatedBytes);

                    Alpha![item.TextureIndex] = item.PreserveAlpha && MeshPreviewControl.HasTransparentPixels(item.Rgba);
                    Revision++;
                    continue;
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
                            item.Width,
                            item.Height,
                            0,
                            PixelFormat.Rgba,
                            PixelType.UnsignedByte,
                            item.Rgba);
                        GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                        CheckGlError("SceneGlTextureStore.Upload", estimatedBytes);
                    });

                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
                    bool alpha = item.PreserveAlpha && MeshPreviewControl.HasTransparentPixels(item.Rgba);
                    int previous = Ids[item.TextureIndex];
                    long previousBytes = existingMeta.ByteSize;
                    Ids[item.TextureIndex] = texId;
                    Alpha![item.TextureIndex] = alpha;
                    _metadata[item.TextureIndex] = new TextureSlotMetadata
                    {
                        Width = item.Width,
                        Height = item.Height,
                        MipLevels = mipCount,
                        Format = PixelInternalFormat.Rgba8,
                        ByteSize = estimatedBytes
                    };
                    _totalTextureBytes = Math.Max(0L, SaturatingAdd(_totalTextureBytes - previousBytes, estimatedBytes));
                    Revision++;
                    texId = 0;
                    if (previous != 0) GL.DeleteTexture(previous);
                }
                finally
                {
                    if (texId != 0) GL.DeleteTexture(texId);
                }
            }
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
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
