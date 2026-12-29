#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    private const int StagingShrinkHysteresisUses = 30;
    private const int StagingModerateTrimHysteresisUses = 15;
    private const uint MapRead = 1u;
    private const uint MapFlagDoNotFlush = 0x100000u;
    private const int DxgiErrorWasStillDrawing = unchecked((int)0x887A000A);

    private enum DepthStencilUnpackMode : byte
    {
        None,
        Depth32Stencil8,
        Depth24Stencil8
    }

    private readonly List<StagingEntry> _stagingTextures = new();
    private nint _activeReadbackPinnedStaging;
    private nint _activeReadbackPinnedSecond;
    private StagingEntry? _pendingAsyncReadbackEntry;
    private int _pendingAsyncRowBytes;
    private int _pendingAsyncHeight;
    private DepthStencilUnpackMode _pendingAsyncUnpackMode;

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

    internal bool HasPendingAsyncReadback => !_disposed && _pendingAsyncReadbackEntry != null;

    internal bool TryQueueReadback(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, int mipLevel = 0)
    {
        if (_disposed || _pendingAsyncReadbackEntry != null)
        {
            return false;
        }
        var src = GetTexture(source);
        if (mipLevel < 0 || mipLevel >= src.Desc.MipLevels)
        {
            throw new ArgumentOutOfRangeException(nameof(mipLevel), mipLevel,
                $"Mip level {mipLevel} is outside the texture mip range [0, {src.Desc.MipLevels - 1}].");
        }
        int bytesPerPixel = PreviewTextureFormatInfo.GetBytesPerBlock(format);
        int rowBytes = checked(width * bytesPerPixel);
        _ = checked(rowBytes * height);

        ResolveReadbackFormat(src, format, out DepthStencilUnpackMode unpackMode, out int stagingFormat, out bool allowBoxReuse);

        nint staging = GetOrCreateStagingTexture(width, height, stagingFormat, format, pinnedStaging: 0, allowBoxReuse, out bool requiresBoxCopy);
        StagingEntry? entry = FindStagingEntry(staging);
        if (entry == null)
        {
            return false;
        }

        if (requiresBoxCopy || (allowBoxReuse && (width != src.Desc.Width || height != src.Desc.Height)))
        {
            D3D11Box box = new() { Left = 0u, Top = 0u, Front = 0u, Right = checked((uint)width), Bottom = checked((uint)height), Back = 1u };
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11Box*, void>)Slot(_context, 46))(
                _context, staging, 0u, 0u, 0u, 0u, src.Image, checked((uint)mipLevel), &box);
        }
        else if (mipLevel == 0 && src.Desc.MipLevels == 1 && src.Desc.ArraySize <= 1
            && width == src.Desc.Width && height == src.Desc.Height)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(_context, 47))(_context, staging, src.Image);
        }
        else
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, void*, void>)Slot(_context, 46))(
                _context, staging, 0u, 0u, 0u, 0u, src.Image, checked((uint)mipLevel), null);
        }
        _hasUnflushedCommands = true;
        entry.IsPendingAsync = true;
        _pendingAsyncReadbackEntry = entry;
        _pendingAsyncRowBytes = rowBytes;
        _pendingAsyncHeight = height;
        _pendingAsyncUnpackMode = unpackMode;
        Flush();
        return true;
    }

    internal bool TryCompleteReadback(Span<byte> destination)
    {
        var entry = _pendingAsyncReadbackEntry;
        if (entry == null || _disposed)
        {
            return false;
        }
        int totalBytes = checked(_pendingAsyncRowBytes * _pendingAsyncHeight);
        if (destination.Length < totalBytes)
        {
            throw new ArgumentException("Destination buffer is smaller than the requested pixel region.", nameof(destination));
        }
        var profiler = ActiveProfiler is { IsFinalCopy: true } current ? current : null;
        bool completed = false;
        bool faulted = true;
        try
        {
            completed = TryCopyMappedRows(entry.Texture, _pendingAsyncRowBytes, _pendingAsyncHeight, destination,
                _pendingAsyncUnpackMode, profiler, doNotFlush: true);
            faulted = false;
            return completed;
        }
        finally
        {
            if (completed || faulted)
            {
                entry.IsPendingAsync = false;
                _pendingAsyncReadbackEntry = null;
                _pendingAsyncRowBytes = 0;
                _pendingAsyncHeight = 0;
                _pendingAsyncUnpackMode = DepthStencilUnpackMode.None;
            }
        }
    }

    internal void CancelPendingReadback()
    {
        if (_pendingAsyncReadbackEntry != null)
        {
            _pendingAsyncReadbackEntry.IsPendingAsync = false;
            _pendingAsyncReadbackEntry = null;
            _pendingAsyncRowBytes = 0;
            _pendingAsyncHeight = 0;
            _pendingAsyncUnpackMode = DepthStencilUnpackMode.None;
        }
    }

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

        ResolveReadbackFormat(src, format, out DepthStencilUnpackMode unpackMode, out int stagingFormat, out bool allowBoxReuse);
        bool fullRgba = format == PreviewTextureFormat.Rgba8Unorm && src.DxgiFormat == DxgiRgba8
            && src.Desc is { Dimension: ShaderPreviewTextureDimension.Texture2D, MipLevels: 1,
                ArraySize: 1, SampleCount: 1, SharedKeyedMutex: false }
            && width == src.Desc.Width && height == src.Desc.Height;
        // Distinct heights keep both regions in separate entries of the staging texture cache.
        bool split = !allocate && fullRgba && totalBytes >= 1024 * 1024 && height >= 3;
        int firstRows = split ? (height - 1) / 2 : height;
        nint prevPinnedFirst = _activeReadbackPinnedStaging;
        nint prevPinnedSecond = _activeReadbackPinnedSecond;
        byte[]? result = null;
        try
        {
            nint staging = GetOrCreateStagingTexture(width, firstRows, stagingFormat, format, pinnedStaging: 0, allowBoxReuse, out bool requiresBoxCopy);
            _activeReadbackPinnedStaging = staging;
            nint second = split ? GetOrCreateStagingTexture(width, height - firstRows, stagingFormat, format, pinnedStaging: staging, allowBoxReuse, out _) : 0;
            _activeReadbackPinnedSecond = second;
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
            else if (requiresBoxCopy || (allowBoxReuse && (width != src.Desc.Width || height != src.Desc.Height)))
            {
                D3D11Box box = new() { Left = 0u, Top = 0u, Front = 0u, Right = checked((uint)width), Bottom = checked((uint)firstRows), Back = 1u };
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11Box*, void>)Slot(_context, 46))(
                    _context, staging, 0u, 0u, 0u, 0u, src.Image, checked((uint)mipLevel), &box);
            }
            else if (mipLevel == 0 && src.Desc.MipLevels == 1 && src.Desc.ArraySize <= 1
                && width == src.Desc.Width && height == src.Desc.Height)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(_context, 47))(_context, staging, src.Image);
            }
            else
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, void*, void>)Slot(_context, 46))(
                    _context, staging, 0u, 0u, 0u, 0u, src.Image, checked((uint)mipLevel), null);
            }
            _hasUnflushedCommands = true;

            profiler?.EndTransfer();
            if (allocate)
            {
                result = GC.AllocateUninitializedArray<byte>(totalBytes);
                destination = result;
            }
            CopyMappedRows(staging, rowBytes, firstRows, destination, unpackMode, profiler);
            if (split)
            {
                CopyMappedRows(second, rowBytes, height - firstRows, destination[(firstRows * rowBytes)..], DepthStencilUnpackMode.None, profiler);
            }
            return result;
        }
        finally
        {
            _activeReadbackPinnedStaging = prevPinnedFirst;
            _activeReadbackPinnedSecond = prevPinnedSecond;
        }
    }

    private static void ResolveReadbackFormat(TextureResource src, PreviewTextureFormat format,
        out DepthStencilUnpackMode unpackMode, out int stagingFormat, out bool allowBoxReuse)
    {
        unpackMode = DepthStencilUnpackMode.None;
        if (format == PreviewTextureFormat.Depth32Float && src.Desc.Format == PreviewTextureFormat.Depth32Float && src.Desc.IncludeStencil)
        {
            unpackMode = DepthStencilUnpackMode.Depth32Stencil8;
        }
        else if (format == PreviewTextureFormat.Depth32Float && src.Desc.Format == PreviewTextureFormat.Depth24Stencil8)
        {
            unpackMode = DepthStencilUnpackMode.Depth24Stencil8;
        }
        stagingFormat = unpackMode switch
        {
            DepthStencilUnpackMode.Depth32Stencil8 => DxgiR32G8X24Typeless,
            DepthStencilUnpackMode.Depth24Stencil8 => DxgiR24G8Typeless,
            _ => format == PreviewTextureFormat.Depth32Float
                ? DxgiR32Float
                : format == src.Desc.Format ? src.DxgiFormat : ToDxgiFormat(format)
        };
        // D3D11 forbids partial-box copies on depth-stencil resources, so keep exact sizing for them.
        allowBoxReuse = format != PreviewTextureFormat.Depth32Float
            && !PreviewTextureFormatInfo.IsDepthFormat(format)
            && unpackMode == DepthStencilUnpackMode.None
            && (src.Desc.Usage & PreviewTextureUsage.DepthStencil) == 0;
    }

    private void CopyMappedRows(nint staging, int rowBytes, int height, Span<byte> destination,
        DepthStencilUnpackMode unpackMode, GpuFrameProfiler? profiler) =>
        _ = TryCopyMappedRows(staging, rowBytes, height, destination, unpackMode, profiler, doNotFlush: false);

    private bool TryCopyMappedRows(nint staging, int rowBytes, int height, Span<byte> destination,
        DepthStencilUnpackMode unpackMode, GpuFrameProfiler? profiler, bool doNotFlush)
    {
        int totalBytes = checked(rowBytes * height);
        int expectedMinPitch = unpackMode == DepthStencilUnpackMode.Depth32Stencil8 ? checked(rowBytes * 2) : rowBytes;
        MappedResource mapped = default;
        long start = profiler == null ? 0 : Stopwatch.GetTimestamp();
        uint mapFlags = doNotFlush ? MapFlagDoNotFlush : 0u;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedResource*, int>)Slot(_context, 14))(
            _context, staging, 0, MapRead, mapFlags, &mapped);
        if (doNotFlush && hr == DxgiErrorWasStillDrawing)
        {
            return false;
        }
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
            if (unpackMode == DepthStencilUnpackMode.Depth32Stencil8)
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
            else if (unpackMode == DepthStencilUnpackMode.Depth24Stencil8)
            {
                int width = rowBytes / sizeof(float);
                var dstFloats = MemoryMarshal.Cast<byte, float>(destination[..totalBytes]);
                for (int row = 0; row < height; row++)
                {
                    byte* srcRow = (byte*)mapped.Data + row * (int)mapped.RowPitch;
                    int dstOffset = row * width;
                    for (int col = 0; col < width; col++)
                    {
                        uint packed = *(uint*)(srcRow + col * 4);
                        dstFloats[dstOffset + col] = (packed & 0x00FFFFFFu) / 16777215.0f;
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
            return true;
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(_context, 15))(_context, staging, 0);
        }
    }

    private StagingEntry? FindStagingEntry(nint texture)
    {
        for (int i = 0; i < _stagingTextures.Count; i++)
        {
            var entry = _stagingTextures[i];
            if (entry.Texture == texture)
            {
                return entry;
            }
        }
        return null;
    }

    internal void ReleaseReadback() => _ = ReleaseReadbackCore(releaseImmediately: false);

    private (long ReclaimedBytes, int ReleasedCount) ReleaseReadbackCore(bool releaseImmediately)
    {
        if (_stagingTextures.Count == 0)
        {
            return (0L, 0);
        }
        long reclaimedBytes = 0L;
        int releasedCount = 0;
        for (int i = _stagingTextures.Count - 1; i >= 0; i--)
        {
            var entry = _stagingTextures[i];
            if (entry.Texture == _activeReadbackPinnedStaging || entry.Texture == _activeReadbackPinnedSecond
                || (!releaseImmediately && !_disposed && entry.IsPendingAsync))
            {
                continue;
            }
            if (entry.IsPendingAsync)
            {
                CancelPendingReadback();
            }
            _lifetime.UntrackCategory(GpuMemoryCategory.StagingBuffers, entry.Bytes);
            bool releasedNow;
            if (releaseImmediately || _disposed)
            {
                _lifetime.ReleaseTracked(entry.Texture);
                releasedNow = true;
            }
            else
            {
                releasedNow = ReleaseOrDefer(entry.Texture, entry.Bytes);
            }
            if (releasedNow)
            {
                reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, entry.Bytes);
            }
            _stagingTextures.RemoveAt(i);
            releasedCount++;
        }
        return (reclaimedBytes, releasedCount);
    }

    private (long ReclaimedBytes, int ReleasedCount) TrimOversizedStagingTextures()
    {
        if (_stagingTextures.Count == 0)
        {
            return (0L, 0);
        }
        long reclaimedBytes = 0L;
        int releasedCount = 0;
        for (int i = _stagingTextures.Count - 1; i >= 0; i--)
        {
            var entry = _stagingTextures[i];
            if (entry.Texture == _activeReadbackPinnedStaging || entry.Texture == _activeReadbackPinnedSecond || entry.IsPendingAsync)
            {
                continue;
            }
            if (entry.ConsecutiveSmallerUses >= StagingModerateTrimHysteresisUses
                && entry.PeakSmallerWidth > 0
                && entry.PeakSmallerHeight > 0
                && (entry.PeakSmallerWidth < entry.Width || entry.PeakSmallerHeight < entry.Height))
            {
                _lifetime.UntrackCategory(GpuMemoryCategory.StagingBuffers, entry.Bytes);
                if (ReleaseOrDefer(entry.Texture, entry.Bytes))
                {
                    reclaimedBytes = GpuMemoryMath.SaturatingAdd(reclaimedBytes, entry.Bytes);
                }
                _stagingTextures.RemoveAt(i);
                releasedCount++;
            }
        }
        return (reclaimedBytes, releasedCount);
    }

    private nint GetOrCreateStagingTexture(
        int width,
        int height,
        int dxgiFormat,
        PreviewTextureFormat format,
        nint pinnedStaging,
        bool allowBoxReuse,
        out bool requiresBoxCopy)
    {
        requiresBoxCopy = false;
        for (int i = 0; i < _stagingTextures.Count; i++)
        {
            var exact = _stagingTextures[i];
            if (exact.DxgiFormat == dxgiFormat
                && exact.Width == width
                && exact.Height == height
                && exact.Texture != pinnedStaging
                && !exact.IsPendingAsync)
            {
                exact.ConsecutiveSmallerUses = 0;
                exact.PeakSmallerWidth = 0;
                exact.PeakSmallerHeight = 0;
                return exact.Texture;
            }
        }

        if (allowBoxReuse)
        {
            long requestedArea = (long)width * height;
            int bestIndex = -1;
            long bestArea = long.MaxValue;
            for (int i = 0; i < _stagingTextures.Count; i++)
            {
                var candidate = _stagingTextures[i];
                if (candidate.DxgiFormat != dxgiFormat
                    || candidate.Texture == pinnedStaging
                    || candidate.IsPendingAsync
                    || candidate.Width < width
                    || candidate.Height < height)
                {
                    continue;
                }
                long candidateArea = (long)candidate.Width * candidate.Height;
                if (candidateArea <= (long)(requestedArea * 9L / 4L) && candidateArea < bestArea)
                {
                    bestArea = candidateArea;
                    bestIndex = i;
                }
            }

            if (bestIndex >= 0)
            {
                var reused = _stagingTextures[bestIndex];
                reused.ConsecutiveSmallerUses++;
                reused.PeakSmallerWidth = Math.Max(reused.PeakSmallerWidth, width);
                reused.PeakSmallerHeight = Math.Max(reused.PeakSmallerHeight, height);
                long peakArea = (long)reused.PeakSmallerWidth * reused.PeakSmallerHeight;
                if (reused.ConsecutiveSmallerUses >= StagingShrinkHysteresisUses
                    && bestArea > peakArea * 5L / 4L)
                {
                    int targetWidth = reused.PeakSmallerWidth;
                    int targetHeight = reused.PeakSmallerHeight;
                    _lifetime.UntrackCategory(GpuMemoryCategory.StagingBuffers, reused.Bytes);
                    ReleaseOrDefer(reused.Texture, reused.Bytes);
                    _stagingTextures.RemoveAt(bestIndex);
                    nint shrunk = AllocateStagingTexture(targetWidth, targetHeight, dxgiFormat, format);
                    requiresBoxCopy = targetWidth > width || targetHeight > height;
                    return shrunk;
                }
                requiresBoxCopy = reused.Width > width || reused.Height > height;
                return reused.Texture;
            }
        }

        for (int i = _stagingTextures.Count - 1; i >= 0; i--)
        {
            var stale = _stagingTextures[i];
            if (stale.DxgiFormat == dxgiFormat && stale.Texture != pinnedStaging && !stale.IsPendingAsync)
            {
                _lifetime.UntrackCategory(GpuMemoryCategory.StagingBuffers, stale.Bytes);
                ReleaseOrDefer(stale.Texture, stale.Bytes);
                _stagingTextures.RemoveAt(i);
            }
        }

        return AllocateStagingTexture(width, height, dxgiFormat, format);
    }

    private nint AllocateStagingTexture(int width, int height, int dxgiFormat, PreviewTextureFormat format)
    {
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
        _stagingTextures.Add(new StagingEntry(staging, width, height, dxgiFormat, bytes));
        _lifetime.TrackCategory(GpuMemoryCategory.StagingBuffers, bytes);
        return staging;
    }

    private sealed class StagingEntry(nint texture, int width, int height, int dxgiFormat, long bytes)
    {
        public nint Texture { get; } = texture;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public int DxgiFormat { get; } = dxgiFormat;
        public long Bytes { get; } = bytes;
        public int ConsecutiveSmallerUses { get; set; }
        public int PeakSmallerWidth { get; set; }
        public int PeakSmallerHeight { get; set; }
        public bool IsPendingAsync { get; set; }
    }
}
