using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    private readonly Dictionary<(int Width, int Height, int Format), (nint Texture, long Bytes)> _stagingTextures = new();

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) =>
        ReadPixelsCore(source, width, height, format, default, 0, allocate: true)!;

    internal byte[] ReadPixelsMip(GpuTextureHandle source, int mipLevel, int width, int height, PreviewTextureFormat format)
    {
        int bytesPerPixel = PreviewTextureFormatInfo.GetBytesPerBlock(format);
        var result = new byte[checked(width * bytesPerPixel * height)];
        ReadPixelsInto(source, width, height, format, result, mipLevel);
        return result;
    }

    public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination) =>
        ReadPixelsCore(source, width, height, format, destination, 0, allocate: false);

    internal void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination, int mipLevel) =>
        ReadPixelsCore(source, width, height, format, destination, mipLevel, allocate: false);

    private byte[]? ReadPixelsCore(GpuTextureHandle source, int width, int height, PreviewTextureFormat format,
        Span<byte> destination, int mipLevel, bool allocate)
    {
        var src = GetTexture(source);
        if (mipLevel < 0 || mipLevel >= src.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel,
                $"Mip level {mipLevel} is outside the texture mip range [0, {src.Desc.MipLevels - 1}].");
        }
        int bytesPerPixel = PreviewTextureFormatInfo.GetBytesPerBlock(format);
        int rowBytes = checked(width * bytesPerPixel);
        int totalBytes = checked(rowBytes * height);
        if (!allocate && destination.Length < totalBytes)
        {
            throw new ArgumentException("Destination buffer is smaller than the requested pixel region.", nameof(destination));
        }

        bool unpackDepth32Stencil8 = format == PreviewTextureFormat.Depth32Float
            && src.Desc.Format == PreviewTextureFormat.Depth32Float
            && src.Desc.IncludeStencil;
        int stagingFormat = unpackDepth32Stencil8
            ? DxgiR32G8X24Typeless
            : format == PreviewTextureFormat.Depth32Float
                ? DxgiR32Float
                : format == src.Desc.Format ? src.DxgiFormat : ToDxgiFormat(format);
        bool fullRgba = format == PreviewTextureFormat.Rgba8Unorm && src.DxgiFormat == DxgiRgba8
            && src.Desc is { Dimension: ShaderPreviewTextureDimension.Texture2D, MipLevels: 1,
                ArraySize: 1, SampleCount: 1, SharedKeyedMutex: false }
            && width == src.Desc.Width && height == src.Desc.Height;
        // Distinct heights keep both regions in separate entries of the staging texture cache.
        bool split = !allocate && fullRgba && totalBytes >= 1024 * 1024 && height >= 3;
        int firstRows = split ? (height - 1) / 2 : height;
        nint staging = GetOrCreateStagingTexture(width, firstRows, stagingFormat, format, pinnedStaging: 0);
        nint second = split ? GetOrCreateStagingTexture(width, height - firstRows, stagingFormat, format, pinnedStaging: staging) : 0;
        var profiler = ActiveProfiler is { IsFinalCopy: true } current ? current : null;
        profiler?.BeginTransfer(totalBytes);
        if (split)
        {
            var copy = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11Box*, void>)Slot(_context, 46);
            D3D11Box box = new() { Right = (uint)width, Bottom = (uint)firstRows, Back = 1 };
            copy(_context, staging, 0, 0, 0, 0, src.Image, 0, &box);
            box.Top = box.Bottom;
            box.Bottom = (uint)height;
            copy(_context, second, 0, 0, 0, 0, src.Image, 0, &box);
        }
        else if (mipLevel == 0 && src.Desc.MipLevels == 1 && src.Desc.ArraySize <= 1)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(_context, 47))(_context, staging, src.Image);
        }
        else
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, void*, void>)Slot(_context, 46))(
                _context, staging, 0u, 0u, 0u, 0u, src.Image, checked((uint)mipLevel), null);
        }

        profiler?.EndTransfer();
        // Issue a single flush only when allocating a large managed buffer so the GPU copy overlaps CPU allocation;
        // Map(READ) on staging flushes implicitly when needed, avoiding redundant double-Flush stalls.
        if (allocate && fullRgba)
        {
            Flush();
        }
        byte[]? result = null;
        if (allocate)
        {
            result = GC.AllocateUninitializedArray<byte>(totalBytes);
            destination = result;
        }
        CopyMappedRows(staging, rowBytes, firstRows, destination, unpackDepth32Stencil8, profiler);
        if (split)
        {
            CopyMappedRows(second, rowBytes, height - firstRows, destination[(firstRows * rowBytes)..], false, profiler);
        }
        return result;
    }

    private void CopyMappedRows(nint staging, int rowBytes, int height, Span<byte> destination,
        bool unpackDepth32Stencil8, GpuFrameProfiler? profiler)
    {
        int totalBytes = checked(rowBytes * height);
        int expectedMinPitch = unpackDepth32Stencil8 ? checked(rowBytes * 2) : rowBytes;
        MappedResource mapped = default;
        long start = profiler == null ? 0 : Stopwatch.GetTimestamp();
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
            _context, staging, 0, 1 /* read */, 0, &mapped);
        Check(hr, "read the rendered pixels");
        try
        {
            if (profiler != null)
            {
                profiler.WaitMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                start = Stopwatch.GetTimestamp();
            }
            if (mapped.Data == null || mapped.RowPitch < expectedMinPitch || mapped.RowPitch > int.MaxValue / height)
            {
                throw new InvalidDataException("Direct3D 11 returned an invalid staging row pitch.");
            }
            if (unpackDepth32Stencil8)
            {
                int width = rowBytes / sizeof(float);
                var dstFloats = MemoryMarshal.Cast<byte, float>(destination[..totalBytes]);
                for (int row = 0; row < height; row++)
                {
                    byte* srcRow = (byte*)mapped.Data + row * (int)mapped.RowPitch;
                    int dstOffset = row * width;
                    for (int col = 0; col < width; col++)
                    {
                        dstFloats[dstOffset + col] = *(float*)(srcRow + col * 8);
                    }
                }
            }
            else if (mapped.RowPitch == rowBytes)
            {
                new ReadOnlySpan<byte>(mapped.Data, totalBytes).CopyTo(destination[..totalBytes]);
            }
            else
            {
                for (int row = 0; row < height; row++)
                {
                    new ReadOnlySpan<byte>((byte*)mapped.Data + row * (int)mapped.RowPitch, rowBytes)
                        .CopyTo(destination.Slice(row * rowBytes, rowBytes));
                }
            }
            if (profiler != null)
            {
                profiler.CpuCopyMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, staging, 0);
        }
    }

    internal void ReleaseReadback()
    {
        foreach (var entry in _stagingTextures.Values)
            _lifetime.ReleaseTracked(entry.Texture);
        _stagingTextures.Clear();
        _lifetime.ClearStaging();
    }

    private nint GetOrCreateStagingTexture(int width, int height, int dxgiFormat, PreviewTextureFormat format, nint pinnedStaging)
    {
        var key = (width, height, dxgiFormat);
        if (!_stagingTextures.TryGetValue(key, out var entry))
        {
            List<(int Width, int Height, int Format)>? evictKeys = null;
            foreach (var kv in _stagingTextures)
            {
                if (kv.Key.Format == dxgiFormat && kv.Value.Texture != pinnedStaging)
                {
                    (evictKeys ??= []).Add(kv.Key);
                }
            }
            if (evictKeys != null)
            {
                for (int i = 0; i < evictKeys.Count; i++)
                {
                    if (_stagingTextures.Remove(evictKeys[i], out var stale))
                    {
                        _lifetime.ReleaseTracked(stale.Texture);
                    }
                }
                _lifetime.ClearStaging();
                long remainingBytes = 0;
                foreach (var remaining in _stagingTextures.Values)
                {
                    remainingBytes += remaining.Bytes;
                }
                if (remainingBytes > 0)
                {
                    _lifetime.TrackStaging(remainingBytes);
                }
            }

            nint staging = CreateTexture2DRaw(new TextureDesc
            {
                Width = checked((uint)width),
                Height = checked((uint)height),
                MipLevels = 1,
                ArraySize = 1,
                Format = dxgiFormat,
                SampleCount = 1,
                Usage = 3, // staging
                CpuAccess = 0x20000 // read
            });
            long bytes = PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(
                width, height, format, PreviewTextureUsage.CopyDestination, IncludeStencil: dxgiFormat == DxgiR32G8X24Typeless));
            _stagingTextures.Add(key, (staging, bytes));
            _lifetime.TrackStaging(bytes);
            return staging;
        }
        return entry.Texture;
    }
}
