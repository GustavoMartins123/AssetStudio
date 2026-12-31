using System;

namespace AssetStudio.Avalonia.Services;

internal static class ScenePassTarget
{
    internal static GpuTextureHandle Create(IShaderPreviewDevice device, string pass,
        in PreviewTextureDesc description, GpuMemoryCategory category, bool clearDepth = false,
        PreviewTextureDesc? companion = null)
    {
        GpuTextureHandle texture = default;
        try
        {
            if (device is D3D12PreviewDevice d3d12)
                d3d12.RequireTargetBudget(pass, description, companion);
            texture = device.CreateTexture(description);
            if (!texture.IsValid)
                throw new InvalidOperationException($"{pass} received an invalid texture.");
            device.TagTextureCategory(texture, category);
            if (clearDepth) device.ClearDepth(texture, 0f, clearStencil: false);
            return texture;
        }
        catch (Exception failure)
        {
            failure.Data["RenderPass"] = pass;
            failure.Data["Target.Format"] = description.Format;
            failure.Data["Target.Width"] = description.Width;
            failure.Data["Target.Height"] = description.Height;
            if (texture.IsValid) device.DestroyTexture(texture);
            throw;
        }
    }
}

internal struct SceneOcclusionTargets
{
    internal GpuTextureHandle Scratch { get; private set; }
    internal GpuTextureHandle Output { get; private set; }
    internal int Width { get; private set; }
    internal int Height { get; private set; }
    private bool _arrayOutput;
    internal long LogicalBytes => (long)Width * Height * (2 * 2 * sizeof(ushort));

    internal void Ensure(IShaderPreviewDevice device, int width, int height, bool hdrp)
    {
        if (Scratch.IsValid && Output.IsValid && Width == width && Height == height && _arrayOutput == hdrp) return;
        Release(device);
        var desc = new PreviewTextureDesc(width, height, PreviewTextureFormat.Rg16Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var output = hdrp ? desc with { Dimension = ShaderPreviewTextureDimension.Texture2DArray } : desc;
        var scratch = ScenePassTarget.Create(device, hdrp ? "HDRP SSAO scratch" : "URP SSAO scratch",
            desc, GpuMemoryCategory.ComputeResources, companion: output);
        try
        {
            Output = ScenePassTarget.Create(device, hdrp ? "HDRP SSAO output" : "URP SSAO output",
                output, GpuMemoryCategory.ComputeResources);
        }
        catch
        {
            device.DestroyTexture(scratch);
            throw;
        }
        Scratch = scratch;
        _arrayOutput = hdrp;
        Width = width;
        Height = height;
    }

    internal void Release(IShaderPreviewDevice device)
    {
        var scratch = Scratch;
        var output = Output;
        this = default;
        try
        {
            if (scratch.IsValid) device.DestroyTexture(scratch);
        }
        finally
        {
            if (output.IsValid) device.DestroyTexture(output);
        }
    }
}
