#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Owns the size- and format-dependent camera surfaces. The renderer borrows the
/// active bindings and may exchange color/copy during SSR or temporarily point
/// depth at a planar reflection. Neither operation transfers ownership.
/// </summary>
internal sealed class SceneFrameTargets(IShaderPreviewDevice device) : IDisposable
{
    private readonly List<GpuTextureHandle> _textures = new(8);
    private readonly List<GpuTextureHandle> _decalTextures = new(2);
    private readonly List<GpuSamplerHandle> _samplers = new(2);
    private bool _disposed;
    private bool _unified;

    internal int Width { get; private set; }
    internal int Height { get; private set; }
    internal bool Linear { get; private set; }
    internal bool HasStencil { get; private set; }
    internal PreviewTextureFormat ColorFormat => Color.IsValid
        ? ((_unified || Linear) ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba8Unorm)
        : PreviewTextureFormat.Rgba16Float;
    internal GpuTextureHandle Color { get; private set; }
    internal GpuTextureHandle Depth { get; private set; }
    internal GpuTextureHandle TransparentDepth { get; private set; }
    internal GpuTextureHandle DepthArrayCopy { get; private set; }
    internal ShaderPreviewRenderer.GpuTexture OpaqueCopy { get; private set; }
    internal ShaderPreviewRenderer.GpuTexture DepthCopy { get; private set; }

    internal bool Matches(int width, int height, bool linear, bool unified, bool stencil) =>
        Color.IsValid && Width == width && Height == height && Linear == linear
        && _unified == unified && HasStencil == stencil;

    internal void Recreate(int width, int height, bool linear, bool unifiedMode, bool needStencil)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Release();
        try
        {
            Width = width;
            Height = height;
            Linear = linear;
            _unified = unifiedMode;
            HasStencil = needStencil;
            bool useHdrTarget = unifiedMode || Linear;
            var colorFormat = useHdrTarget ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba8Unorm;
            bool colorSrgb = Linear && !useHdrTarget;

            var colorUsage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource
                | (unifiedMode ? PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination : PreviewTextureUsage.None);

            Color = TrackTexture(device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: colorFormat,
                Usage: colorUsage,
                Srgb: colorSrgb)
            {
                OptimizedClearColor = new System.Numerics.Vector4(0f, 0f, 0f, 1f)
            }));
            Depth = TrackTexture(device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource | PreviewTextureUsage.ShaderResource,
                IncludeStencil: needStencil)
            {
                OptimizedClearDepth = 0f,
                OptimizedClearStencil = 0
            }));

            if (!unifiedMode)
            {
                TransparentDepth = TrackTexture(device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Depth32Float,
                    Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource)
                {
                    OptimizedClearDepth = 0f,
                    OptimizedClearStencil = 0
                }));
            }
            else
            {
                TransparentDepth = default;
            }

            var opaque = TrackTexture(device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: colorFormat,
                Usage: unifiedMode ? colorUsage : PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                Srgb: colorSrgb)
            {
                OptimizedClearColor = unifiedMode ? new System.Numerics.Vector4(0f, 0f, 0f, 1f) : null
            }));
            OpaqueCopy = new ShaderPreviewRenderer.GpuTexture(opaque, TrackSampler(device.CreateSampler(new PreviewSamplerDesc(1, 1, 1, 0))));

            var depthCopy = TrackTexture(device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                IncludeStencil: needStencil)));
            DepthCopy = new ShaderPreviewRenderer.GpuTexture(depthCopy, TrackSampler(device.CreateSampler(new PreviewSamplerDesc(0, 1, 1, 0))));
        }
        catch
        {
            // Do not publish an incomplete set or let an immediate retry pass Matches.
            Release();
            throw;
        }
    }

    internal void CopyArrayDepth(GpuTextureHandle source)
    {
        if (!DepthArrayCopy.IsValid)
        {
            DepthArrayCopy = TrackTexture(device.CreateTexture(new PreviewTextureDesc(Width, Height,
                PreviewTextureFormat.Depth32Float, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                Dimension: ShaderPreviewTextureDimension.Texture2DArray, IncludeStencil: HasStencil)));
        }
        device.CopyColor(source, DepthArrayCopy, resolveMultisample: false);
    }

    internal GpuTextureHandle CreateDecalTarget(System.Numerics.Vector4 clearColor)
    {
        var image = device.CreateTexture(new PreviewTextureDesc(Width, Height,
            PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.RenderTarget)
        {
            OptimizedClearColor = clearColor
        });
        try
        {
            device.ClearColor(image, clearColor);
            _decalTextures.Add(image);
            return image;
        }
        catch
        {
            device.DestroyTexture(image);
            throw;
        }
    }

    internal void ReleaseDecalTargets()
    {
        foreach (var texture in _decalTextures)
            if (texture.IsValid)
                device.DestroyTexture(texture);
        _decalTextures.Clear();
    }

    private GpuTextureHandle TrackTexture(GpuTextureHandle handle)
    {
        _textures.Add(handle);
        return handle;
    }

    private GpuSamplerHandle TrackSampler(GpuSamplerHandle handle)
    {
        _samplers.Add(handle);
        return handle;
    }

    private void Release()
    {
        ReleaseDecalTargets();
        foreach (var texture in _textures)
            if (texture.IsValid)
                device.DestroyTexture(texture);
        foreach (var sampler in _samplers)
            if (sampler.IsValid)
                device.DestroySampler(sampler);
        _textures.Clear();
        _samplers.Clear();
        Color = Depth = TransparentDepth = DepthArrayCopy = default;
        OpaqueCopy = DepthCopy = default;
        HasStencil = false;
        Width = Height = 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Release();
    }
}
