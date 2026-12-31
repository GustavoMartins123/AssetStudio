using System;
using System.IO;

namespace AssetStudio.Avalonia.Services;

internal struct UrpDepthTargets
{
    public GpuTextureHandle Normals { get; private set; }
    public GpuTextureHandle Layers { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public void Ensure(IShaderPreviewDevice device, int width, int height, bool withLayers)
    {
        // Retire incompatible targets before reserving their replacements. A failed
        // extension of a matching pair must leave the existing normals intact.
        if (Width != width || Height != height)
            Release(device);
        if (Normals.IsValid && (!withLayers || Layers.IsValid))
            return;

        GpuTextureHandle normals = Normals;
        GpuTextureHandle layers = Layers;
        PreviewTextureFormat format = PreviewTextureFormat.Rgba16Float;
        try
        {
            if (!normals.IsValid)
                normals = Create(device, width, height, format, withLayers && !layers.IsValid);
            if (withLayers && !layers.IsValid)
            {
                format = PreviewTextureFormat.R8Unorm;
                layers = Create(device, width, height, format);
            }
        }
        catch (Exception error)
        {
            error.Data["DepthNormals.Target"] = format;
            error.Data["DepthNormals.Width"] = width;
            error.Data["DepthNormals.Height"] = height;
            if (!Normals.IsValid && normals.IsValid)
                device.DestroyTexture(normals);
            throw;
        }
        Normals = normals;
        Layers = layers;
        Width = width;
        Height = height;
    }

    private static GpuTextureHandle Create(IShaderPreviewDevice device, int width, int height, PreviewTextureFormat format,
        bool includeLayers = false)
    {
        var desc = new PreviewTextureDesc(width, height, format,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        if (device is D3D12PreviewDevice d3d12)
            d3d12.RequireTargetBudget("URP DepthNormals", desc,
                includeLayers ? desc with { Format = PreviewTextureFormat.R8Unorm } : null);
        var handle = device.CreateTexture(desc);
        return handle.IsValid ? handle : throw new InvalidOperationException($"DepthNormals received an invalid {format} texture.");
    }

    public void Release(IShaderPreviewDevice device)
    {
        var normals = Normals;
        var layers = Layers;
        this = default;
        try
        {
            if (normals.IsValid) device.DestroyTexture(normals);
        }
        finally
        {
            if (layers.IsValid) device.DestroyTexture(layers);
        }
    }
}

internal enum UrpDepthStatus { NotRequested, Cleared, Empty, Partial, Complete, Failed }

internal struct UrpDepthCoverage
{
    public UrpDepthStatus Status { get; private set; }
    public int Eligible { get; private set; }
    public int Recorded { get; private set; }
    public int LayerWrites { get; private set; }
    public readonly bool Valid => Status is UrpDepthStatus.Empty or UrpDepthStatus.Complete;
    public readonly bool LayersValid => Status == UrpDepthStatus.Complete && LayerWrites != 0;

    public void Clear() => this = new UrpDepthCoverage { Status = UrpDepthStatus.Cleared };
    public void Include(int count) => Eligible += count;

    public void Record(int count, bool layers)
    {
        Recorded += count;
        if (layers) LayerWrites += count;
    }

    public void Complete()
    {
        if (Status != UrpDepthStatus.Cleared || Recorded != Eligible)
            throw new InvalidOperationException($"Incomplete DepthNormals pass ({Recorded}/{Eligible}).");
        Status = Recorded == 0 ? UrpDepthStatus.Empty : UrpDepthStatus.Complete;
    }

    public void Fail(Exception error)
    {
        Status = Recorded == 0 ? UrpDepthStatus.Failed : UrpDepthStatus.Partial;
        error.Data["RenderPass"] = "URP DepthNormals";
        error.Data["DepthNormals.Recorded"] = Recorded;
        error.Data["DepthNormals.Eligible"] = Eligible;
    }

    internal static bool IsContentFailure(Exception error) =>
        error is InvalidDataException or NotSupportedException && error.InnerException == null;
}
