using System;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal sealed class TexturePreviewRenderer(IShaderPreviewDevice device) : IDisposable
{
    private const PreviewTextureFormat OutputFormat = PreviewTextureFormat.Rgba8Unorm;
    private GpuTextureHandle _image;
    private GpuTextureHandle _target;
    private GpuGraphicsPipelineHandle _regular;
    private GpuGraphicsPipelineHandle _rgb24;
    private GpuBufferHandle _constants;
    private GpuSamplerHandle _sampler;
    private int _width;
    private int _height;
    private bool _packed;
    private bool _flip;
    private bool _premultiplied;

    internal IShaderPreviewDevice Device => device;
    internal int TargetWidth { get; private set; }
    internal int TargetHeight { get; private set; }

    internal void SetImage(PreparedGpuTexturePayload image)
    {
        using var scope = device.EnterContextScope();
        int width = image.Width, height = image.Height;
        int length = TextureGLPreviewControl.GetMip0Size(image.UploadFormat, width, height);
        if (length <= 0 || image.DataLength != length || image.Data.Length < length)
            throw new InvalidDataException($"Invalid {image.UploadFormat} texture data for {width} x {height}.");

        bool packed = image.UploadFormat == TextureFormat.RGB24;
        PreviewTextureFormat format = image.UploadFormat switch
        {
            TextureFormat.RGBA32 => PreviewTextureFormat.Rgba8Unorm,
            TextureFormat.BGRA32 => PreviewTextureFormat.Bgra8Unorm,
            TextureFormat.RGB24 => PreviewTextureFormat.R8Unorm,
            TextureFormat.DXT1 => PreviewTextureFormat.Bc1Unorm,
            TextureFormat.DXT3 => PreviewTextureFormat.Bc2Unorm,
            TextureFormat.DXT5 => PreviewTextureFormat.Bc3Unorm,
            TextureFormat.BC4 => PreviewTextureFormat.Bc4Unorm,
            TextureFormat.BC5 => PreviewTextureFormat.Bc5Unorm,
            TextureFormat.BC6H => PreviewTextureFormat.Bc6hUf16,
            TextureFormat.BC7 => PreviewTextureFormat.Bc7Unorm,
            _ => throw new NotSupportedException($"Cannot upload {image.UploadFormat} on {device.BackendName}.")
        };
        int slices = packed ? 3 : 1;
        int sliceBytes = length / slices;
        int rowBytes = checked((PreviewTextureFormatInfo.IsBlockCompressed(format) ? (width + 3) / 4 : width)
            * PreviewTextureFormatInfo.GetBytesPerBlock(format));
        Span<PreviewTextureSubresource> levels = stackalloc PreviewTextureSubresource[slices];
        for (int i = 0; i < slices; i++)
            levels[i] = new(i * sliceBytes, sliceBytes, rowBytes, sliceBytes);
        var desc = new PreviewTextureDesc(width, height, format, PreviewTextureUsage.ShaderResource,
            Dimension: packed ? ShaderPreviewTextureDimension.Texture2DArray : ShaderPreviewTextureDimension.Texture2D,
            ArraySize: slices);
        if (_image.IsValid)
        {
            device.ClearBindings();
            device.DestroyTexture(_image);
            _image = default;
        }
        _image = device.CreateTexture(desc, image.Data.AsSpan(0, length), levels);
        _width = width;
        _height = height;
        _flip = image.NeedsYFlip;
        _packed = packed;
        _premultiplied = image.Premultiplied;
    }

    private GpuGraphicsPipelineHandle GetPipeline()
    {
        ref var pipeline = ref (_packed ? ref _rgb24 : ref _regular);
        if (pipeline.IsValid) return pipeline;
        string resource = _packed ? "TexturePreviewRgb24.dxbc" : "TexturePreview.dxbc";
        using var stream = typeof(TexturePreviewRenderer).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException($"Missing shader {resource}.");
        byte[] shader = new byte[checked((int)stream.Length)];
        stream.ReadExactly(shader);
        pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
            SceneRendererBuiltinShaders.CreateStage(shader),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, Blend = false },
            SceneRendererBuiltinShaders.FullscreenVertexAttributes, 0, ColorTargetFormats: [OutputFormat]));
        return pipeline;
    }

    internal void ReleaseImages(bool includeSource)
    {
        using var scope = device.EnterContextScope();
        device.ClearBindings();
        if (_target.IsValid)
        {
            if (device is VulkanPreviewDevice vk)
                vk.WaitForSharedTextureConsumer(_target);
            device.DestroyTexture(_target);
            _target = default;
            TargetWidth = TargetHeight = 0;
        }
        if (includeSource && _image.IsValid)
        {
            device.DestroyTexture(_image);
            _image = default;
        }
    }

    private void CreateTarget(int width, int height)
    {
        if (device is VulkanPreviewDevice vk)
        {
            if (!vk.Capabilities.SupportsZeroCopyPresentation || !vk.Capabilities.SupportsZeroCopyExternalSemaphores)
                throw new NotSupportedException("Vulkan texture presentation requires shared images and semaphores.");
            var kind = OperatingSystem.IsWindows() ? PreviewZeroCopyHandleType.VulkanOpaqueWin32 : PreviewZeroCopyHandleType.VulkanOpaqueFd;
            _target = vk.CreateExportablePresentTexture(width, height, OutputFormat, kind);
            vk.SetSharedTextureExternalSemaphoreSync(_target, true);
        }
        else if (device is D3D11PreviewDevice dx)
        {
            _target = dx.CreateTexture(new PreviewTextureDesc(width, height, OutputFormat,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                SharedKeyedMutex: true));
            if (!dx.HasKeyedMutex(_target) || dx.GetTextureSharedHandle(_target) == 0)
                throw new NotSupportedException("Direct3D 11 texture presentation requires a shared keyed mutex.");
        }
        else throw new NotSupportedException($"Unsupported texture preview backend {device.BackendName}.");
        TargetWidth = width;
        TargetHeight = height;
    }

    internal GpuTextureHandle Render(int width, int height, float panX, float panY, float zoom, ReadOnlySpan<bool> channels)
    {
        using var scope = device.EnterContextScope();
        if (!_image.IsValid) throw new InvalidOperationException("No texture is available for preview.");
        if (!_target.IsValid) CreateTarget(width, height);
        if (TargetWidth != width || TargetHeight != height)
            throw new InvalidOperationException("Release the previous presentation surface before resizing.");

        float maxSide = Math.Max(_width, _height);
        float screenSide = Math.Min(width, height);
        float scaleX = maxSide / (_width * zoom);
        float scaleY = maxSide / (_height * zoom) * (_flip ? 1f : -1f);
        float dx = width / screenSide * scaleX;
        float dy = height / screenSide * scaleY;
        bool alphaOnly = !channels[0] && !channels[1] && !channels[2] && channels[3];
        ReadOnlySpan<float> values =
        [
            dx, dy, 0.5f * (1f - dx - panX * scaleX), 0.5f * (1f - dy + panY * scaleY),
            channels[0] ? 1 : 0, channels[1] ? 1 : 0, channels[2] ? 1 : 0, channels[3] ? 1 : 0,
            _width, _height, alphaOnly ? 1 : 0, _premultiplied ? 1 : 0
        ];
        var data = MemoryMarshal.AsBytes(values);
        if (!_constants.IsValid)
            _constants = device.CreateBuffer(data, PreviewBufferKind.Constant, mutable: true);
        else device.UpdateBuffer(_constants, data);
        if (!_packed && !_sampler.IsValid)
            _sampler = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
        var pipeline = GetPipeline();
        var dx11 = device as D3D11PreviewDevice;
        if (dx11 != null && !dx11.AcquireSharedTexture(_target, timeoutMs: 0))
            throw new InvalidOperationException("The compositor has not released the Direct3D 11 texture.");
        try
        {
            device.SetRenderPass(new PreviewRenderPassDesc(_target, default, pipeline, 0, 0, width, height));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _constants);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _image);
            if (!_packed) device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _sampler);
            device.DrawVertices(3);
        }
        finally
        {
            if (dx11 != null)
            {
                dx11.ClearBindings();
                dx11.ReleaseSharedTexture(_target);
            }
        }
        return _target;
    }

    public void Dispose() => device.Dispose();
}
