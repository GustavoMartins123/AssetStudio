using System;
using AssetStudio.Avalonia.Services.Dxbc;

using static AssetStudio.Avalonia.Services.OpenGl.OpenGlConversions;
namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe partial class OpenGlPreviewDevice
{
    private void BindTextureHandles(Span<BindlessUniform> uniforms)
    {
        foreach (ref var uniform in uniforms)
        {
            var binding = uniform.Binding;
            var stage = MapFromDxbcStage(binding.Stage);
            if (!_boundTextures.TryGetValue((stage, binding.TextureSlot), out var textureHandle) || !textureHandle.IsValid)
                throw new InvalidOperationException($"Missing OpenGL {stage} texture t{binding.TextureSlot} for {binding.GlslUniformName}.");

            GpuSamplerHandle samplerHandle = default;
            if (binding.SamplerSlot >= 0 &&
                (!_boundSamplers.TryGetValue((stage, binding.SamplerSlot), out samplerHandle) || !samplerHandle.IsValid))
                throw new InvalidOperationException($"Missing OpenGL {stage} sampler s{binding.SamplerSlot} for {binding.GlslUniformName}.");

            var texture = _resources.GetTexture(textureHandle);
            uint target = binding.Dimension == DxbcResourceDimension.Texture2DArray
                ? GlDispatchTable.GL_TEXTURE_2D_ARRAY : GlDispatchTable.GL_TEXTURE_2D;
            if (texture.Target != target)
                throw new InvalidOperationException($"OpenGL {binding.GlslUniformName} requires {binding.Dimension}.");

            if (texture.ResidentHandles == null || !texture.ResidentHandles.TryGetValue(samplerHandle.Id, out ulong handle))
                handle = MakeTextureResident(textureHandle, texture, samplerHandle);
            if (uniform.CurrentHandle == handle) continue;
            _gl.UniformHandleui64ARB(uniform.Location, handle);
            uniform.CurrentHandle = handle;
        }
    }

    private ulong MakeTextureResident(GpuTextureHandle textureHandle, GlTextureResource texture, GpuSamplerHandle samplerHandle)
    {
        var sampler = samplerHandle.IsValid ? _resources.GetSampler(samplerHandle) : null;
        if (sampler?.Desc.Comparison == true)
            throw new InvalidOperationException("A bindless color texture cannot use a comparison sampler.");
        ulong handle = sampler == null
            ? _gl.GetTextureHandleARB(texture.GlTexture)
            : _gl.GetTextureSamplerHandleARB(texture.GlTexture, sampler.GlSampler);
        if (handle == 0)
        {
            _gl.CheckError("Get bindless texture handle");
            throw new InvalidOperationException("OpenGL returned an invalid bindless texture handle.");
        }
        long estimatedBytes = OpenGlResourceTable.EstimateTextureStorageBytes(texture);
        _resources.ExecuteWithOomRecovery(estimatedBytes, () =>
        {
            if (!_resources.IsTextureLive(textureHandle, texture) || !_resources.IsSamplerLive(samplerHandle, sampler))
            {
                throw new InvalidOperationException("Bindless texture or sampler was evicted during out-of-memory recovery.");
            }
            _gl.MakeTextureHandleResidentARB(handle);
#if DEBUG
            _gl.CheckError("Make bindless texture resident", estimatedBytes);
#endif
        });
        if (!_resources.IsTextureLive(textureHandle, texture) || !_resources.IsSamplerLive(samplerHandle, sampler))
        {
            try { _gl.MakeTextureHandleNonResidentARB(handle); } catch { }
            throw new InvalidOperationException("Bindless texture or sampler was evicted during out-of-memory recovery.");
        }
        bool addedToTexture = false;
        bool addedToSampler = false;
        try
        {
            (texture.ResidentHandles ??= []).Add(samplerHandle.Id, handle);
            addedToTexture = true;
            if (sampler != null)
            {
                (sampler.ResidentTextures ??= []).Add(texture);
                addedToSampler = true;
            }
            return handle;
        }
        catch
        {
            if (addedToSampler) sampler?.ResidentTextures?.Remove(texture);
            if (addedToTexture) texture.ResidentHandles?.Remove(samplerHandle.Id);
            try { _gl.MakeTextureHandleNonResidentARB(handle); } catch { }
            throw;
        }
    }

}
