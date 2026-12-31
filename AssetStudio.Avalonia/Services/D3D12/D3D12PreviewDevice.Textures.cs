using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Footprint
    {
        internal long Offset;
        internal int Format, Width, Height, Depth, Pitch;
    }

    [StructLayout(LayoutKind.Explicit, Size = 48)]
    internal struct CopyLocation
    {
        [FieldOffset(0)] internal nint Ptr;
        [FieldOffset(8)] internal int Type;
        [FieldOffset(16)] internal int Subresource;
        [FieldOffset(16)] internal Footprint Layout;
    }

    private static int DxFormat(PreviewTextureFormat format, bool srgb = false) => format switch
    {
        PreviewTextureFormat.Rgba32Float => 2,
        PreviewTextureFormat.Rgba16Float => 10,
        PreviewTextureFormat.Rgba8Unorm => srgb ? 29 : 28,
        PreviewTextureFormat.Bgra8Unorm => srgb ? 91 : 87,
        PreviewTextureFormat.Rg16Float => 34,
        PreviewTextureFormat.Depth32Float => 40,
        PreviewTextureFormat.Depth24Stencil8 => 45,
        PreviewTextureFormat.R32Float => 41,
        PreviewTextureFormat.Rg8Unorm => 49,
        PreviewTextureFormat.R16Float => 54,
        PreviewTextureFormat.R16Unorm => 56,
        PreviewTextureFormat.R8Unorm => 61,
        PreviewTextureFormat.A8Unorm => 65,
        PreviewTextureFormat.Bc1Unorm => srgb ? 72 : 71,
        PreviewTextureFormat.Bc2Unorm => srgb ? 75 : 74,
        PreviewTextureFormat.Bc3Unorm => srgb ? 78 : 77,
        PreviewTextureFormat.Bc4Unorm => 80,
        PreviewTextureFormat.Bc5Unorm => 83,
        PreviewTextureFormat.Bc6hUf16 => 95,
        PreviewTextureFormat.Bc7Unorm => srgb ? 99 : 98,
        PreviewTextureFormat.B5G6R5Unorm => 85,
        PreviewTextureFormat.B4G4R4A4Unorm => 115,
        PreviewTextureFormat.R11G11B10Float => 26,
        _ => throw new NotSupportedException($"No D3D12 texture format for {format}.")
    };

    private static ResourceDesc DescribeTexture(in PreviewTextureDesc desc, out int target, out int srv)
    {
        if (desc.Width <= 0 || desc.Height <= 0 || desc.Depth <= 0 || desc.ArraySize <= 0 || desc.MipLevels <= 0 ||
            desc.SampleCount <= 0 || desc.SampleCount > 1 && desc.MipLevels != 1)
            throw new ArgumentException("Invalid texture dimensions or samples.");
        if (desc.SharedKeyedMutex) throw new NotSupportedException("D3D12 does not support keyed mutex presentation.");
        bool volume = desc.Dimension == ShaderPreviewTextureDimension.Texture3D;
        bool depth = PreviewTextureFormatInfo.IsDepthFormat(desc.Format);
        target = desc.Format == PreviewTextureFormat.Depth32Float && desc.IncludeStencil ? 20 :
            DxFormat(desc.BgraOrder && desc.Format == PreviewTextureFormat.Rgba8Unorm ? PreviewTextureFormat.Bgra8Unorm : desc.Format, desc.Srgb);
        int format = target switch { 20 => 19, 40 => 39, 45 => 44, _ => target };
        srv = target switch { 20 => 21, 40 => 41, 45 => 46, _ => target };
        int flags = ((desc.Usage & PreviewTextureUsage.RenderTarget) != 0 ? 1 : 0) |
            ((desc.Usage & PreviewTextureUsage.DepthStencil) != 0 ? 2 : 0) |
            ((desc.Usage & PreviewTextureUsage.UnorderedAccess) != 0 ? 4 : 0);
        if (!depth && (flags & 2) != 0) throw new ArgumentException("Expected a depth format.");
        return new()
        {
            Dimension = volume ? 4 : 3, Width = (uint)desc.Width, Height = (uint)desc.Height,
            DepthOrArray = checked((ushort)(volume ? desc.Depth : desc.ArraySize)), Mips = checked((ushort)desc.MipLevels),
            Format = format, Samples = desc.SampleCount, Flags = flags
        };
    }

    public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
        ReadOnlySpan<PreviewTextureSubresource> subresources = default)
    {
        if (desc.SampleCount > 1 && !initialData.IsEmpty)
            throw new ArgumentException("Multisampled textures cannot be initialized with an upload.");
        ResourceDesc info = DescribeTexture(desc, out int target, out int srv);
        var r = new Resource { Texture = desc, Desc = info, Format = srv, TargetFormat = target, Mutable = desc.Mutable,
            Size = PreviewMemoryMetrics.EstimateTextureBytes(desc) };
        _beforeOperation?.Invoke(Operation.CreateTexture);
        r.Ptr = initialData.IsEmpty ? Committed(info, 1, 0) : Allocate(r);
        try
        {
            if (!initialData.IsEmpty)
            {
                int count = checked((info.Dimension == 4 ? 1 : desc.ArraySize) * desc.MipLevels);
                if (subresources.Length > count) throw new ArgumentException("Too many texture subresources.");
                int offset = 0;
                int supplied = subresources.IsEmpty ? count : subresources.Length;
                for (int i = 0; i < supplied; ++i)
                {
                    if (subresources.IsEmpty)
                        offset += UploadTexture(r, i, initialData[offset..], 0, 0);
                    else
                    {
                        var data = subresources[i];
                        UploadTexture(r, i, initialData.Slice(data.Offset, data.Length), data.RowPitch, data.SlicePitch);
                    }
                }
            }
            return new(Register(r));
        }
        catch { Destroy(r); throw; }
    }

    private static int Subresource(Resource resource, int slice, int mip)
    {
        if ((uint)slice >= (resource.Desc.Dimension == 4 ? 1u : resource.Desc.DepthOrArray) ||
            (uint)mip >= resource.Desc.Mips) throw new ArgumentOutOfRangeException(nameof(slice));
        return slice * resource.Desc.Mips + mip;
    }

    public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
    {
        var r = Get(texture.Id);
        UploadTexture(r, Subresource(r, arraySlice, mipLevel), pixels, rowPitch, 0);
    }

    private Footprint Layout(Resource r, int index, out int rows, out int rowBytes, out long length)
    {
        ResourceDesc desc = r.Desc;
        Footprint layout;
        int height;
        long bytes, size;
        ((delegate* unmanaged[Stdcall]<nint, ResourceDesc*, int, int, ulong, Footprint*, int*, long*, long*, void>)V(_device)[38])
            (_device, &desc, index, 1, 0, &layout, &height, &bytes, &size);
        if (size <= 0 || height <= 0 || bytes <= 0 || bytes > layout.Pitch)
            throw new InvalidOperationException("Invalid D3D12 copy footprint.");
        rowBytes = checked((int)bytes);
        rows = height;
        length = size;
        return layout;
    }

    private int UploadTexture(Resource r, int index, ReadOnlySpan<byte> source, int rowPitch, int slicePitch)
    {
        if (r.Desc.Samples != 1) throw new ArgumentException("D3D12 cannot upload a linear buffer into a multisampled texture.");
        var layout = Layout(r, index, out int rows, out int bytes, out long size);
        int pitch = rowPitch == 0 ? bytes : rowPitch;
        int slice = slicePitch == 0 ? checked(rows * pitch) : slicePitch;
        int required = checked((rows - 1) * pitch + bytes);
        if (pitch < bytes || slice < required || source.Length < checked((layout.Depth - 1) * slice + required))
            throw new ArgumentException($"Invalid source for D3D12 subresource {index}, expected {rows} rows of {bytes} bytes.");
        var upload = Upload(size, 512);
        layout.Offset = upload.Offset;
        for (int z = 0; z < layout.Depth; ++z)
            for (int y = 0; y < rows; ++y)
                source.Slice(z * slice + y * pitch, bytes).CopyTo(
                    new Span<byte>((byte*)upload.Map + ((long)z * rows + y) * layout.Pitch, bytes));
        Transition(r, CopyDestination, index);
        CopyTexture(new() { Ptr = r.Ptr, Subresource = index }, new() { Ptr = upload.Ptr, Type = 1, Layout = layout });
        int copied = checked(layout.Depth * rows * bytes);
        ActiveProfiler?.RecordUpload(copied);
        return copied;
    }

    private void CopyTexture(CopyLocation dst, CopyLocation src)
    {
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, CopyLocation*, uint, uint, uint, CopyLocation*, void*, void>)V(list)[16])
            (list, &dst, 0, 0, 0, &src, null);
    }

    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
    {
        var src = Get(source.Id);
        var dst = Get(destination.Id);
        if (src == dst || src.Desc.Dimension != dst.Desc.Dimension || src.Desc.Width != dst.Desc.Width || src.Desc.Height != dst.Desc.Height ||
            src.Desc.DepthOrArray != dst.Desc.DepthOrArray || src.Desc.Format != dst.Desc.Format)
            throw new ArgumentException("D3D12 copy requires distinct compatible textures.");
        if (resolveMultisample)
        {
            if (src.Desc.Samples <= 1 || dst.Desc.Samples != 1) throw new ArgumentException("Invalid resolve samples.");
            Transition(src, 0x2000);
            Transition(dst, 0x1000);
            nint list = List;
            for (int i = 0; i < src.Desc.DepthOrArray; ++i)
                ((delegate* unmanaged[Stdcall]<nint, nint, int, nint, int, int, void>)V(list)[19])
                    (list, dst.Ptr, i * dst.Desc.Mips, src.Ptr, i, dst.TargetFormat);
        }
        else
        {
            if (src.Desc.Samples != dst.Desc.Samples) throw new ArgumentException("Different sample counts.");
            if (src.Desc.Mips != dst.Desc.Mips)
            {
                for (int i = 0; i < src.Texture.ArraySize; ++i) CopySubresource(source, 0, i, destination, 0, i);
                return;
            }
            Transition(src, CopySource);
            Transition(dst, CopyDestination);
            nint list = List;
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(list)[17])(list, dst.Ptr, src.Ptr);
        }
    }

    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice)
    {
        var src = Get(source.Id);
        var dst = Get(destination.Id);
        int from = Subresource(src, sourceSlice, sourceMip);
        int to = Subresource(dst, destinationSlice, destinationMip);
        if (src == dst && from == to || src.Desc.Format != dst.Desc.Format || src.Desc.Samples != dst.Desc.Samples ||
            src.Desc.Dimension != dst.Desc.Dimension ||
            Math.Max(1, src.Texture.Depth >> sourceMip) != Math.Max(1, dst.Texture.Depth >> destinationMip) ||
            Math.Max(1, src.Texture.Width >> sourceMip) != Math.Max(1, dst.Texture.Width >> destinationMip) ||
            Math.Max(1, src.Texture.Height >> sourceMip) != Math.Max(1, dst.Texture.Height >> destinationMip))
            throw new ArgumentException("Incompatible D3D12 subresource copy.");
        Transition(src, CopySource, from);
        Transition(dst, CopyDestination, to);
        CopyTexture(new() { Ptr = dst.Ptr, Subresource = to }, new() { Ptr = src.Ptr, Subresource = from });
        if (src.Desc.Format is 19 or 44)
        {
            from += src.Desc.Mips * src.Desc.DepthOrArray;
            to += dst.Desc.Mips * dst.Desc.DepthOrArray;
            Transition(src, CopySource, from);
            Transition(dst, CopyDestination, to);
            CopyTexture(new() { Ptr = dst.Ptr, Subresource = to }, new() { Ptr = src.Ptr, Subresource = from });
        }
    }

    private nint Readback(long size)
    {
        _beforeOperation?.Invoke(Operation.Readback);
        Frame frame = Current;
        if (frame.ReadbackSize < size)
        {
            nint ptr = Committed(BufferDesc(size), 3, CopyDestination);
            Retire(frame.Readback);
            _stagingBytes += size - frame.ReadbackSize;
            frame.ReadbackSize = size;
            frame.Readback = ptr;
        }
        return frame.Readback;
    }

    public void ReleaseReadback()
    {
        foreach (var frame in _frames)
        {
            if (frame == null || frame.Readback == 0) continue;
            Retire(frame.Readback);
            _stagingBytes -= frame.ReadbackSize;
            frame.Readback = 0;
            frame.ReadbackSize = 0;
        }
    }

    public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
    {
        byte[] result = GC.AllocateUninitializedArray<byte>(PreviewTextureFormatInfo.ComputeCompressedSliceBytes(format, width, height));
        ReadPixelsInto(source, width, height, format, result);
        return result;
    }

    public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination)
    {
        var r = Get(source.Id);
        bool packed = r.Texture.Format == PreviewTextureFormat.Depth24Stencil8 && format == PreviewTextureFormat.Depth32Float;
        bool bgra = r.TargetFormat is 87 or 91 && format == PreviewTextureFormat.Rgba8Unorm;
        if (r.Texture.Width != width || r.Texture.Height != height || r.Texture.SampleCount != 1 ||
            (!packed && !bgra && r.Texture.Format != format)) throw new ArgumentException("Readback size, samples or format mismatch.");
        var layout = Layout(r, 0, out int rows, out int bytes, out long size);
        int stride = PreviewTextureFormatInfo.ComputeCompressedSliceBytes(format, width, 1);
        int payload = PreviewTextureFormatInfo.ComputeCompressedSliceBytes(format, width, height);
        if (stride > bytes || payload != checked(rows * stride) || destination.Length < payload)
            throw new ArgumentException("Readback storage does not match the texture.");
        var profiler = ActiveProfiler is { IsFinalCopy: true } p ? p : null;
        profiler?.BeginTransfer(payload);
        nint buffer = Readback(size);
        Transition(r, CopySource, 0);
        CopyTexture(new() { Ptr = buffer, Type = 1, Layout = layout }, new() { Ptr = r.Ptr });
        profiler?.EndTransfer();
        Wait(Submit());
        long start = Stopwatch.GetTimestamp();
        nint map = Map(buffer, size);
        try
        {
            for (int y = 0; y < rows; y++)
            {
                byte* row = (byte*)map + (long)y * layout.Pitch;
                var dst = destination.Slice(y * stride, stride);
                if (packed)
                {
                    var values = MemoryMarshal.Cast<byte, float>(dst);
                    for (int x = 0; x < width; ++x) values[x] = (((uint*)row)[x] & 0xffffff) / 16777215f;
                }
                else if (r.Desc.Format == 19 && bytes == 8 * width)
                {
                    var values = MemoryMarshal.Cast<byte, float>(dst);
                    for (int x = 0; x < width; ++x) values[x] = ((float*)row)[2 * x];
                }
                else
                {
                    new ReadOnlySpan<byte>(row, stride).CopyTo(dst);
                    if (bgra) for (int x = 0; x < stride; x += 4) (dst[x], dst[x + 2]) = (dst[x + 2], dst[x]);
                }
            }
        }
        finally { UnmapRead(buffer); }
        if (profiler != null) profiler.CpuCopyMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
}
