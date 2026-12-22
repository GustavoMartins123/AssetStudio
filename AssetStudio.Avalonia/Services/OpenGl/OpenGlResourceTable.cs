using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Dxbc;
using Texture2DDecoder;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.OpenGl;

// One table owns every registered GL name. Binding state borrows these records.
internal sealed unsafe class OpenGlResourceTable(GlDispatchTable _gl) : IDisposable
{
    private int _nextHandleId = 1;
    private bool _disposed;
    private readonly Dictionary<int, GlBufferResource> _buffers = new();
    private readonly Dictionary<int, GlComputeBufferResource> _computeBuffers = new();
    private readonly Dictionary<int, GlAppendBufferResource> _appendBuffers = new();
    private readonly Dictionary<int, GlTextureResource> _textures = new();
    private readonly Dictionary<int, GlSamplerResource> _samplers = new();
    private readonly Dictionary<int, GlGraphicsPipelineResource> _graphicsPipelines = new();
    private readonly Dictionary<int, GlComputePipelineResource> _computePipelines = new();


    public GpuFrameProfiler? Profiler { get; set; }
    public int NextId() => _nextHandleId++;

    internal PreviewMemoryMetrics CaptureMemoryMetrics(int readbackBytes)
    {
        long buffers = 0, textures = 0, managed = 0;
        foreach (var buffer in _buffers.Values)
        {
            buffers += buffer.ByteSize;
            managed += buffer.CpuShadow?.LongLength ?? 0;
            if (!ReferenceEquals(buffer.ConstantReadbackCache, buffer.CpuShadow))
                managed += buffer.ConstantReadbackCache?.LongLength ?? 0;
        }
        foreach (var buffer in _computeBuffers.Values)
            buffers += buffer.ByteSize;
        foreach (var buffer in _appendBuffers.Values)
            buffers += (long)buffer.Capacity * buffer.ElementStride + sizeof(uint);
        foreach (var texture in _textures.Values)
        {
            if (texture.IsLayerView) continue;
            var desc = texture.Desc with { IncludeStencil = false };
            if (!texture.Format.IsCompressed && PreviewTextureFormatInfo.IsBlockCompressed(desc.Format))
                desc = desc with { Format = PreviewTextureFormat.Rgba8Unorm };
            textures += PreviewMemoryMetrics.EstimateTextureBytes(desc);
            if (texture.ShadowDepthMirror != 0)
                textures += (long)desc.Width * desc.Height * sizeof(float);
        }
        return new(buffers, textures, readbackBytes, 0, managed);
    }

    internal void Add(int id, GlBufferResource value) => _buffers.Add(id, value);

    internal void Add(int id, GlTextureResource value) => _textures.Add(id, value);

    internal void Add(int id, GlGraphicsPipelineResource value) => _graphicsPipelines.Add(id, value);

    internal void Add(int id, GlSamplerResource value) => _samplers.Add(id, value);

    internal void Add(int id, GlAppendBufferResource value) => _appendBuffers.Add(id, value);

    internal void Add(int id, GlComputeBufferResource value) => _computeBuffers.Add(id, value);

    internal void Add(int id, GlComputePipelineResource value) => _computePipelines.Add(id, value);

    internal GlBufferResource GetBuffer(GpuBufferHandle handle) =>
        _buffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU buffer handle {handle.Id}.");

    internal GlComputeBufferResource GetComputeBuffer(GpuComputeBufferHandle handle) =>
        _computeBuffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU compute buffer handle {handle.Id}.");

    internal GlAppendBufferResource GetAppendBuffer(GpuAppendBufferHandle handle) =>
        _appendBuffers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU append buffer handle {handle.Id}.");

    internal GlTextureResource GetTexture(GpuTextureHandle handle) =>
        _textures.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU texture handle {handle.Id}.");

    internal GlSamplerResource GetSampler(GpuSamplerHandle handle) =>
        _samplers.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU sampler handle {handle.Id}.");

    internal GlGraphicsPipelineResource GetGraphicsPipeline(GpuGraphicsPipelineHandle handle) =>
        _graphicsPipelines.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU graphics pipeline handle {handle.Id}.");

    internal GlComputePipelineResource GetComputePipeline(GpuComputePipelineHandle handle) =>
        _computePipelines.TryGetValue(handle.Id, out var res) ? res : throw new InvalidOperationException($"Invalid GPU compute pipeline handle {handle.Id}.");

    private void ReleaseTextureHandles(GlTextureResource texture)
    {
        if (texture.ResidentHandles == null) return;
        foreach (var (samplerId, handle) in texture.ResidentHandles)
        {
            _gl.MakeTextureHandleNonResidentARB(handle);
            if (samplerId != 0 && _samplers.TryGetValue(samplerId, out var sampler))
                sampler.ResidentTextures?.Remove(texture);
        }
        texture.ResidentHandles = null;
    }

    private void ReleaseSamplerHandles(int samplerId, GlSamplerResource sampler)
    {
        if (sampler.ResidentTextures == null) return;
        foreach (var texture in sampler.ResidentTextures)
        {
            if (texture.ResidentHandles != null && texture.ResidentHandles.Remove(samplerId, out ulong handle))
                _gl.MakeTextureHandleNonResidentARB(handle);
        }
        sampler.ResidentTextures = null;
    }

    internal GlBufferResource? DestroyBuffer(GpuBufferHandle handle)
    {
        if (!_buffers.Remove(handle.Id, out var resource)) return null;
        if (resource.TboTexture != 0)
        {
            _gl.DeleteTexture(resource.TboTexture);
        }
        if (resource.GlBuffer != 0)
        {
            _gl.DeleteBuffer(resource.GlBuffer);
        }
        return resource;
    }

    internal GlGraphicsPipelineResource? DestroyGraphicsPipeline(GpuGraphicsPipelineHandle handle)
    {
        if (!_graphicsPipelines.Remove(handle.Id, out var pipeline)) return null;
        if (pipeline.Vao != 0)
        {
            _gl.DeleteVertexArray(pipeline.Vao);
        }
        if (pipeline.Program != 0)
        {
            _gl.DeleteProgram(pipeline.Program);
        }
        return pipeline;
    }

    internal GlComputePipelineResource? DestroyComputePipeline(GpuComputePipelineHandle handle)
    {
        if (!_computePipelines.Remove(handle.Id, out var pipeline)) return null;
        foreach (var variant in pipeline.CompiledVariants)
        {
            if (variant.Program != 0)
            {
                _gl.DeleteProgram(variant.Program);
            }
        }
        pipeline.CompiledVariants.Clear();
        pipeline.LastVariant = null;
        return pipeline;
    }

    public void DestroyTexture(GpuTextureHandle handle)
    {
        if (!handle.IsValid || !_textures.Remove(handle.Id, out var resource))
        {
            return;
        }

        ReleaseTextureHandles(resource);
        if (resource.ShadowDepthMirror != 0)
        {
            _gl.DeleteTexture(resource.ShadowDepthMirror);
        }
        if (resource.GlTexture != 0)
        {
            _gl.DeleteTexture(resource.GlTexture);
        }
    }

    public void DestroySampler(GpuSamplerHandle handle)
    {
        if (!handle.IsValid || !_samplers.Remove(handle.Id, out var resource))
        {
            return;
        }

        if (resource.GlSampler != 0)
        {
            ReleaseSamplerHandles(handle.Id, resource);
            _gl.DeleteSampler(resource.GlSampler);
        }
    }


    internal void DestroyComputeBuffer(GpuComputeBufferHandle handle)
    {
        if (!_computeBuffers.Remove(handle.Id, out var resource)) return;
        if (resource.TboTexture != 0) _gl.DeleteTexture(resource.TboTexture);
        _gl.DeleteBuffer(resource.GlBuffer);
    }

    internal void DestroyAppendBuffer(GpuAppendBufferHandle handle)
    {
        if (!_appendBuffers.Remove(handle.Id, out var resource)) return;
        _gl.DeleteBuffer(resource.CounterBuffer);
        _gl.DeleteBuffer(resource.DataBuffer);
    }

    internal void ClearWithoutContext()
    {
        _disposed = true;
        foreach (var t in _textures.Values) t.ResidentHandles = null;
        foreach (var s in _samplers.Values) s.ResidentTextures = null;
        foreach (var cp in _computePipelines.Values)
        {
            cp.CompiledVariants.Clear();
            cp.LastVariant = null;
        }
        _graphicsPipelines.Clear();
        _computePipelines.Clear();
        _samplers.Clear();
        _textures.Clear();
        _buffers.Clear();
        _computeBuffers.Clear();
        _appendBuffers.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            foreach (var p in _graphicsPipelines.Values)
            {
                _gl.DeleteVertexArray(p.Vao);
                _gl.DeleteProgram(p.Program);
            }
            foreach (var cp in _computePipelines.Values)
            {
                foreach (var v in cp.CompiledVariants)
                {
                    _gl.DeleteProgram(v.Program);
                }
            }
            foreach (var t in _textures.Values)
            {
                ReleaseTextureHandles(t);
                if (t.ShadowDepthMirror != 0) _gl.DeleteTexture(t.ShadowDepthMirror);
                _gl.DeleteTexture(t.GlTexture);
            }
            foreach (var s in _samplers.Values) _gl.DeleteSampler(s.GlSampler);
            foreach (var b in _buffers.Values)
            {
                _gl.DeleteTexture(b.TboTexture);
                _gl.DeleteBuffer(b.GlBuffer);
            }
            foreach (var cb in _computeBuffers.Values)
            {
                _gl.DeleteTexture(cb.TboTexture);
                _gl.DeleteBuffer(cb.GlBuffer);
            }
            foreach (var ab in _appendBuffers.Values)
            {
                _gl.DeleteBuffer(ab.CounterBuffer);
                _gl.DeleteBuffer(ab.DataBuffer);
            }
        }
        finally
        {
            _graphicsPipelines.Clear();
            _computePipelines.Clear();
            _samplers.Clear();
            _textures.Clear();
            _buffers.Clear();
            _computeBuffers.Clear();
            _appendBuffers.Clear();
        }
    }
}
