using System;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed class PreviewMemoryMetricsTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("DX11")]
    [InlineData("Vulkan")]
    [InlineData("OpenGL")]
    public void LiveResourcesAndRetainedReadbackAreCountedOnce(string backend)
    {
        if (backend == "DX11" && (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost()))
            return;
        if (backend == "Vulkan" && !VulkanPreviewDevice.IsAvailable(out _, forceSoftware: false))
            return;
        if (backend == "OpenGL" && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using IShaderPreviewDevice device = backend switch
        {
            "DX11" => new D3D11PreviewDevice(),
            "Vulkan" => new VulkanPreviewDevice(forceSoftware: false),
            "OpenGL" => new OpenGlPreviewDevice(),
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };
        using var scope = device.EnterContextScope();
        var baseline = PreviewMemoryMetrics.Capture(device);
        const int width = 127, height = 63, pixelBytes = width * height * 4;
        var vertices = device.CreateBuffer(new byte[256], PreviewBufferKind.Vertex);
        var color = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        device.ClearColor(color, new(1, 0, 0, 1));
        if (device is OpenGlPreviewDevice gl)
        {
            Assert.True(gl.TryQueuePresentationReadback(color, width, height));
            Assert.Equal(pixelBytes, gl.TryCompletePresentationReadback(5_000_000_000)?.Length);
        }
        else
        {
            Assert.Equal(pixelBytes, device.ReadPixels(color, width, height, PreviewTextureFormat.Rgba8Unorm).Length);
        }

        var live = PreviewMemoryMetrics.Capture(device);
        output.WriteLine($"{device.BackendName} {live}");
        Assert.Equal(256, live.BufferBytes - baseline.BufferBytes);
        Assert.Equal(pixelBytes, live.TextureBytes - baseline.TextureBytes);
        Assert.Equal(pixelBytes, live.StagingBytes - baseline.StagingBytes);
        Assert.Equal(256 + pixelBytes * 2, live.DeviceResourceBytes - baseline.DeviceResourceBytes);
        // Immutable static vertex buffers on Vulkan live in DEVICE_LOCAL VRAM (not persistently mapped);
        // only host-visible mutable/constant buffers and the retained readback staging buffer stay mapped.
        Assert.Equal(device is VulkanPreviewDevice ? pixelBytes : 0,
            live.PersistentlyMappedBytes - baseline.PersistentlyMappedBytes);
        Assert.Equal(live, PreviewMemoryMetrics.Capture(device));

        var mutableCb = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: true);
        var withMutable = PreviewMemoryMetrics.Capture(device);
        Assert.Equal(512, withMutable.BufferBytes - baseline.BufferBytes);
        Assert.Equal(device is VulkanPreviewDevice ? 256 + pixelBytes : 0,
            withMutable.PersistentlyMappedBytes - baseline.PersistentlyMappedBytes);

        device.DestroyBuffer(mutableCb);
        device.DestroyBuffer(vertices);
        device.DestroyTexture(color);
        var retained = PreviewMemoryMetrics.Capture(device);
        Assert.Equal(baseline.BufferBytes, retained.BufferBytes);
        Assert.Equal(baseline.TextureBytes, retained.TextureBytes);
        Assert.Equal(live.StagingBytes, retained.StagingBytes);
        Assert.Equal(baseline.DeviceResourceBytes + pixelBytes, retained.DeviceResourceBytes);
    }

    [Fact]
    public void TextureCapacityCountsCompressedMipBlocksCubeFacesDepthAndSamples()
    {
        var cube = new PreviewTextureDesc(7, 7, PreviewTextureFormat.Bc1Unorm, PreviewTextureUsage.ShaderResource,
            Dimension: ShaderPreviewTextureDimension.Cube, MipLevels: 3);
        Assert.Equal((4 + 1 + 1) * 8 * 6, PreviewMemoryMetrics.EstimateTextureBytes(cube));
        var volume = new PreviewTextureDesc(4, 4, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource,
            Dimension: ShaderPreviewTextureDimension.Texture3D, MipLevels: 3, Depth: 4);
        Assert.Equal((64 + 8 + 1) * 8, PreviewMemoryMetrics.EstimateTextureBytes(volume));
        var depth = new PreviewTextureDesc(4, 4, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil,
            SampleCount: 4, IncludeStencil: true);
        Assert.Equal(4 * 4 * 8 * 4, PreviewMemoryMetrics.EstimateTextureBytes(depth));
    }
}
