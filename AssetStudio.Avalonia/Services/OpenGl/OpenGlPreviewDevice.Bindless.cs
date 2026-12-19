using System;
using AssetStudio.Avalonia.Services.Dxbc;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal sealed unsafe partial class OpenGlPreviewDevice
{
    private struct BindlessUniform(GlslCombinedSamplerBinding binding, int location)
    {
        public readonly GlslCombinedSamplerBinding Binding = binding;
        public readonly int Location = location;
        public ulong CurrentHandle;
    }

    private void BindTextureHandles(Span<BindlessUniform> uniforms)
    {
        foreach (ref var uniform in uniforms)
        {
            var binding = uniform.Binding;
            var stage = MapFromDxbcStage(binding.Stage);
            if (!_boundTextures.TryGetValue((stage, binding.TextureSlot), out var textureHandle))
                throw new InvalidOperationException($"Missing OpenGL {stage} texture t{binding.TextureSlot} for {binding.GlslUniformName}.");

            GpuSamplerHandle samplerHandle = default;
            if (binding.SamplerSlot >= 0 &&
                (!_boundSamplers.TryGetValue((stage, binding.SamplerSlot), out samplerHandle) || !samplerHandle.IsValid))
                throw new InvalidOperationException($"Missing OpenGL {stage} sampler s{binding.SamplerSlot} for {binding.GlslUniformName}.");

            var texture = GetTexture(textureHandle);
            uint target = binding.Dimension == DxbcResourceDimension.Texture2DArray
                ? GlDispatchTable.GL_TEXTURE_2D_ARRAY : GlDispatchTable.GL_TEXTURE_2D;
            if (texture.Target != target)
                throw new InvalidOperationException($"OpenGL {binding.GlslUniformName} requires {binding.Dimension}.");

            if (texture.ResidentHandles == null || !texture.ResidentHandles.TryGetValue(samplerHandle.Id, out ulong handle))
                handle = MakeTextureResident(texture, samplerHandle);
            if (uniform.CurrentHandle == handle) continue;
            _gl.UniformHandleui64ARB(uniform.Location, handle);
            uniform.CurrentHandle = handle;
        }
    }

    private ulong MakeTextureResident(GlTextureResource texture, GpuSamplerHandle samplerHandle)
    {
        var sampler = samplerHandle.IsValid ? GetSampler(samplerHandle) : null;
        if (sampler?.Desc.Comparison == true)
            throw new InvalidOperationException("A bindless color texture cannot use a comparison sampler.");
        ulong handle = sampler == null
            ? _gl.GetTextureHandleARB(texture.GlTexture)
            : _gl.GetTextureSamplerHandleARB(texture.GlTexture, sampler.GlSampler);
        _gl.CheckError("Get bindless texture handle");
        if (handle == 0) throw new InvalidOperationException("OpenGL returned an invalid bindless texture handle.");
        _gl.MakeTextureHandleResidentARB(handle);
        _gl.CheckError("Make bindless texture resident");
        (texture.ResidentHandles ??= []).Add(samplerHandle.Id, handle);
        if (sampler != null) (sampler.ResidentTextures ??= []).Add(texture);
        return handle;
    }

    private void ReleaseTextureHandles(GlTextureResource texture)
    {
        if (texture.ResidentHandles == null) return;
        foreach (var (samplerId, handle) in texture.ResidentHandles)
        {
            _gl.MakeTextureHandleNonResidentARB(handle);
            if (samplerId != 0) _samplers[samplerId].ResidentTextures!.Remove(texture);
        }
        texture.ResidentHandles = null;
    }

    private void ReleaseSamplerHandles(int samplerId, GlSamplerResource sampler)
    {
        if (sampler.ResidentTextures == null) return;
        foreach (var texture in sampler.ResidentTextures)
        {
            if (texture.ResidentHandles!.Remove(samplerId, out ulong handle))
                _gl.MakeTextureHandleNonResidentARB(handle);
        }
        sampler.ResidentTextures = null;
    }
}
