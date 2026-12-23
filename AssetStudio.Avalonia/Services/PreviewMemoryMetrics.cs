using System;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

// Logical capacity of live resources, excluding driver padding. Mapped bytes are a
// subset of buffers and staging. Capture on the render thread, outside the frame loop.
internal readonly record struct PreviewMemoryMetrics(
    long BufferBytes,
    long TextureBytes,
    long StagingBytes,
    long PersistentlyMappedBytes,
    long ManagedBufferBytes)
{
    internal long DeviceResourceBytes => BufferBytes + TextureBytes + StagingBytes;

    internal static PreviewMemoryMetrics Capture(IShaderPreviewDevice device) => device switch
    {
        D3D11PreviewDevice dx => dx.CaptureMemoryMetrics(),
        OpenGlPreviewDevice gl => gl.CaptureMemoryMetrics(),
        VulkanPreviewDevice vk => vk.CaptureMemoryMetrics(),
        _ => throw new NotSupportedException($"Memory metrics are unavailable on {device.BackendName}.")
    };

    internal static long EstimateTextureBytes(PreviewTextureDesc desc)
    {
        bool isCompressed = PreviewTextureFormatInfo.IsBlockCompressed(desc.Format);
        int bytesPerBlock = desc.Format == PreviewTextureFormat.Depth32Float && desc.IncludeStencil
            ? 8
            : PreviewTextureFormatInfo.GetBytesPerBlock(desc.Format);
        int mipLevels = Math.Max(1, desc.MipLevels);
        int arraySlices = desc.Dimension is ShaderPreviewTextureDimension.Cube or ShaderPreviewTextureDimension.TextureCubeArray
            ? Math.Max(6, desc.ArraySize)
            : Math.Max(1, desc.ArraySize);
        int samples = Math.Max(1, desc.SampleCount);
        bool is3D = desc.Dimension == ShaderPreviewTextureDimension.Texture3D;
        int w = Math.Max(1, desc.Width);
        int h = Math.Max(1, desc.Height);
        int d = is3D ? Math.Max(1, desc.Depth) : 1;

        int blockWidth = PreviewTextureFormatInfo.GetBlockWidth(desc.Format);
        int blockHeight = PreviewTextureFormatInfo.GetBlockHeight(desc.Format);
        long perSlice = 0;
        for (int mip = 0; mip < mipLevels; mip++)
        {
            long blocksW = isCompressed ? Math.Max(1, (w + blockWidth - 1) / blockWidth) : w;
            long blocksH = isCompressed ? Math.Max(1, (h + blockHeight - 1) / blockHeight) : h;
            perSlice += blocksW * blocksH * d * bytesPerBlock;
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
            if (is3D)
            {
                d = Math.Max(1, d >> 1);
            }
        }
        return perSlice * arraySlices * samples;
    }
}

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        internal PreviewMemoryMetrics CaptureMemoryMetrics()
        {
            var memory = PreviewMemoryMetrics.Capture(_device);
            return memory with { ManagedBufferBytes = memory.ManagedBufferBytes + _readback.ManagedBytes };
        }
    }
}
