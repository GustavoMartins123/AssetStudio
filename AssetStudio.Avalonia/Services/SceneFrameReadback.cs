#nullable enable
using System;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// CPU mirrors with frame-local views, explicit owned copies and a four-slot
/// presentation ring. Neither shared nor external presentation requires a copy.
/// </summary>
internal sealed class SceneFrameReadback(IShaderPreviewDevice device)
{
    private readonly IShaderPreviewDevice _device = device;
    private const int ReadbackRingSlotCount = 4;
    private readonly byte[]?[] _readbackBufferRing = new byte[]?[ReadbackRingSlotCount];
    private int _readbackRingCursor;
    private int _readbackWidth;
    private int _readbackHeight;
    private Half[]? _hdrReadbackScratch;
    private Half[]? _legacySrpHdrScratch;
    private float[]? _legacySrpDepthScratch;

    internal long ManagedBytes
    {
        get
        {
            long bytes = ((_hdrReadbackScratch?.LongLength ?? 0) + (_legacySrpHdrScratch?.LongLength ?? 0)) * sizeof(ushort)
                + (_legacySrpDepthScratch?.LongLength ?? 0) * sizeof(float);
            foreach (var buffer in _readbackBufferRing)
                bytes += buffer?.LongLength ?? 0;
            return bytes;
        }
    }

    internal void UpdateReadbackStorage(int width, int height, Scene3DShaderRenderOptions options)
    {
        bool readback = !options.UnifiedMode || options.RequireCpuReadback;
        if (_readbackWidth != 0 && (!readback || _readbackWidth != width || _readbackHeight != height))
        {
            if (_device is D3D11PreviewDevice dx11)
                dx11.ReleaseReadback();
            else if (_device is VulkanPreviewDevice vulkan)
                vulkan.ReleaseReadback();
            else if (_device is OpenGlPreviewDevice gl)
                gl.TrimReadback();
            Clear();
        }
        _readbackWidth = readback ? width : 0;
        _readbackHeight = readback ? height : 0;
    }

    internal byte[] AcquireReadbackBuffer(int width, int height)
    {
        int byteCount = checked(width * height * 4);
        int idx = _readbackRingCursor;
        _readbackRingCursor = (idx + 1) & (ReadbackRingSlotCount - 1);
        var existing = _readbackBufferRing[idx];
        if (existing == null || existing.Length != byteCount)
        {
            existing = GC.AllocateUninitializedArray<byte>(byteCount);
            _readbackBufferRing[idx] = existing;
        }
        return existing;
    }

    internal byte[] ReadPresentPixels(
        GpuTextureHandle source,
        int width,
        int height,
        bool reuseBuffer)
    {
        if (reuseBuffer)
        {
            var buf = AcquireReadbackBuffer(width, height);
            _device.ReadPixelsInto(source, width, height, PreviewTextureFormat.Rgba8Unorm, buf);
            return buf;
        }

        return _device.ReadPixels(source, width, height, PreviewTextureFormat.Rgba8Unorm);
    }

    internal ReadOnlySpan<Half> ReadRawHdrPixelsView(GpuTextureHandle colorTarget, int width, int height)
    {
        int halfCount = checked(width * height * 4);
        if (_hdrReadbackScratch == null || _hdrReadbackScratch.Length < halfCount)
            _hdrReadbackScratch = GC.AllocateUninitializedArray<Half>(halfCount);
        var span = _hdrReadbackScratch.AsSpan(0, halfCount);
        _device.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(span));
        return span;
    }

    internal Span<Half> ReadRawHdrPixelsSecondaryView(GpuTextureHandle colorTarget, int width, int height)
    {
        int halfCount = checked(width * height * 4);
        if (_legacySrpHdrScratch == null || _legacySrpHdrScratch.Length < halfCount)
            _legacySrpHdrScratch = GC.AllocateUninitializedArray<Half>(halfCount);
        var span = _legacySrpHdrScratch.AsSpan(0, halfCount);
        _device.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(span));
        return span;
    }

    internal Half[] ReadRawHdrPixelsCopy(GpuTextureHandle colorTarget, int width, int height)
    {
        int halfCount = checked(width * height * 4);
        var copy = GC.AllocateUninitializedArray<Half>(halfCount);
        _device.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(copy.AsSpan()));
        return copy;
    }

    internal byte[] ReadHdrColorPixels(
        GpuTextureHandle colorTarget,
        int width,
        int height,
        bool transparent,
        float[]? unblendedDepth = null,
        bool reuseBuffer = false)
    {
        var hdr = ReadRawHdrPixelsView(colorTarget, width, height);
        int pixelCount = checked(width * height);
        if (reuseBuffer)
        {
            var buf = AcquireReadbackBuffer(width, height);
            D3D11ShaderPreviewRenderer.ResolveHdrToRgba8(hdr, pixelCount, transparent, buf, unblendedDepth);
            return buf;
        }
        return D3D11ShaderPreviewRenderer.ResolveHdrToRgba8(hdr, pixelCount, transparent, unblendedDepth);
    }

    internal ReadOnlySpan<float> ReadDepthPixelsView(GpuTextureHandle depthTarget, int width, int height)
    {
        int pixelCount = checked(width * height);
        if (_legacySrpDepthScratch == null || _legacySrpDepthScratch.Length < pixelCount)
            _legacySrpDepthScratch = GC.AllocateUninitializedArray<float>(pixelCount);
        var depth = _legacySrpDepthScratch.AsSpan(0, pixelCount);
        ReadDepthPixelsCore(depthTarget, width, height, depth);
        return depth;
    }

    internal float[] ReadDepthPixels(GpuTextureHandle depthTarget, int width, int height)
    {
        var depth = GC.AllocateUninitializedArray<float>(checked(width * height));
        ReadDepthPixelsCore(depthTarget, width, height, depth);
        return depth;
    }

    private void ReadDepthPixelsCore(GpuTextureHandle depthTarget, int width, int height, Span<float> depth)
    {
        _device.ReadPixelsInto(depthTarget, width, height, PreviewTextureFormat.Depth32Float, MemoryMarshal.AsBytes(depth));

        for (int i = 0; i < depth.Length; i++)
        {
            float rev = depth[i];
            depth[i] = float.IsFinite(rev) ? Math.Clamp(1f - rev, 0f, 1f) : 1f;
        }
    }

    internal void Clear()
    {
        _hdrReadbackScratch = null;
        _legacySrpHdrScratch = null;
        _legacySrpDepthScratch = null;
        Array.Clear(_readbackBufferRing);
        _readbackRingCursor = 0;
        _readbackWidth = _readbackHeight = 0;
    }
}
