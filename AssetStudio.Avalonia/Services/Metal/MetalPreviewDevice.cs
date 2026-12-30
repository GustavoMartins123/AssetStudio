using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using AssetStudio.Shaders.SpirV;
using static AssetStudio.Avalonia.Services.MetalNative;

namespace AssetStudio.Avalonia.Services;

// Opt-in, offscreen Metal. No device is registered for normal previews until
// direct Metal presentation has been validated separately from MoltenVK.
internal sealed partial class MetalPreviewDevice : IShaderPreviewDevice
{
    private readonly record struct Resource(nint Object, int Bytes = 0, PreviewTextureDesc Texture = default);
    private sealed record Graphics(nint Pipeline, nint Depth, MetalProgramPlan Plan);
    private sealed record Compute(nint Pipeline, MetalStageSource Stage);
    private readonly Dictionary<int, Resource> objects = [];
    private readonly Dictionary<int, Graphics> graphics = [];
    private readonly Dictionary<int, Compute> compute = [];
    private readonly Dictionary<(ShaderPreviewProgramKind Kind, string Register, int Slot), int> bindings = [];
    private nint device;
    private nint queue;
    private int sequence;
    private PreviewRenderPassDesc pass;
    private GpuComputePipelineHandle currentCompute;
    private GpuBufferHandle vertices;
    private GpuBufferHandle indices;
    private int stride;

    public string BackendName { get; }
    public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Metal;
    public bool TranslatesSpirvGraphics => true;
    public bool TranslatesSpirvCompute => true;
    public PreviewDeviceCapabilities Capabilities { get; } =
        new(true, false, false, true, false, false, false, 1, false, SupportsSeparateSamplers: true);

    internal MetalPreviewDevice()
    {
        device = Device();
        try
        {
            using var pool = new Pool();
            queue = Required(Get(device, "newCommandQueue"), "MTLCommandQueue");
            BackendName = $"Metal / {Text(Get(device, "name"))} / MSL 2.3";
        }
        catch { Dispose(); throw; }
    }

    public IDisposable EnterContextScope()
    {
        ObjectDisposedException.ThrowIf(device == 0, this);
        return new Pool();
    }

    public void Dispose()
    {
        foreach (var item in graphics.Values) { Release(item.Pipeline); Release(item.Depth); }
        foreach (var item in compute.Values) Release(item.Pipeline);
        foreach (var item in objects.Values) Release(item.Object);
        graphics.Clear();
        compute.Clear();
        objects.Clear();
        bindings.Clear();
        Release(queue);
        Release(device);
        queue = device = 0;
    }

    private int Save(Resource resource)
    {
        try
        {
            objects.Add(checked(++sequence), resource);
            return sequence;
        }
        catch { Release(resource.Object); throw; }
    }

    private void Destroy(int id)
    {
        if (objects.Remove(id, out var resource)) Release(resource.Object);
    }

    private nint Commands() => Required(Get(queue, "commandBuffer"), "MTLCommandBuffer");

    // Only used by the explicit offscreen adapter. Wait on our submission,
    // never the device or a queue shared by another backend.
    private static void Complete(nint command, nint encoder)
    {
        Get(encoder, "endEncoding");
        Get(command, "commit");
        Get(command, "waitUntilCompleted");
        if (Get(command, "status") != 4)
            throw new InvalidOperationException($"Metal command failed. {Error(Get(command, "error"))}");
    }

    private nint NewBuffer(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        if (bytes > Get(device, "maxBufferLength")) throw new NotSupportedException("Metal buffer exceeds maxBufferLength.");
        return Required(Get(device, "newBufferWithLength:options:", bytes, 0), "shared MTLBuffer");
    }

    private static unsafe Span<byte> Memory(Resource buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(buffer.Bytes);
        return new Span<byte>((void*)Required(Get(buffer.Object, "contents"), "shared buffer contents"), buffer.Bytes);
    }

    public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind,
        bool mutable = false, int structureStride = 0)
    {
        if (kind == PreviewBufferKind.Index16) throw Unsupported("16-bit index data");
        var resource = new Resource(NewBuffer(initialData.Length), initialData.Length);
        try { initialData.CopyTo(Memory(resource)); }
        catch { Release(resource.Object); throw; }
        return new(Save(resource));
    }

    public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) => data.CopyTo(Memory(objects[buffer.Id]));
    public void DestroyBuffer(GpuBufferHandle buffer) => Destroy(buffer.Id);

    public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(elementCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(elementStride);
        int bytes = checked(elementCount * elementStride);
        return new(Save(new(NewBuffer(bytes), bytes)));
    }

    internal void Upload(GpuComputeBufferHandle buffer, ReadOnlySpan<byte> data) => data.CopyTo(Memory(objects[buffer.Id]));
    internal void Read(GpuComputeBufferHandle buffer, Span<byte> data) => Memory(objects[buffer.Id]).CopyTo(data);
    public void DestroyComputeBuffer(GpuComputeBufferHandle buffer) => Destroy(buffer.Id);
    public void ClearComputeOutput(GpuComputeBufferHandle buffer) => Memory(objects[buffer.Id]).Clear();

    public void ClearBindings()
    {
        bindings.Clear();
        pass = default;
        vertices = indices = default;
        currentCompute = default;
    }

    private void Bind(ShaderPreviewProgramKind kind, string register, int slot, int id)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        if (id == 0) bindings.Remove((kind, register, slot));
        else if (!objects.ContainsKey(id)) throw new InvalidDataException("Stale Metal resource handle.");
        else bindings[(kind, register, slot)] = id;
    }

    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        Bind(stage, "uniform", slot, buffer.Id);
    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) =>
        Bind(stage, "texture", slot, texture.Id);
    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) =>
        Bind(stage, "sampler", slot, sampler.Id);
    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) =>
        Bind(stage, "storage", slot, buffer.Id);
    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        Bind(stage, "storage", slot, buffer.Id);
    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) =>
        Bind(ShaderPreviewProgramKind.Compute, "storage", slot, buffer.Id);
    public void BindComputePipeline(GpuComputePipelineHandle pipeline) => currentCompute = pipeline;

    private void Apply(nint encoder, MetalStageSource stage)
    {
        string prefix = stage.Kind switch
        {
            ShaderPreviewProgramKind.Vertex => "setVertex",
            ShaderPreviewProgramKind.Pixel => "setFragment",
            _ => "set"
        };
        foreach (var binding in stage.Source.Bindings)
        {
            var resource = Find(stage, binding.Id);
            string source = binding.Register == "buffer"
                ? resource.Kind == ResourceKind.UniformBuffer ? "uniform" : "storage" : binding.Register;
            int slot = checked((int)binding.Binding!.Value);
            if (!bindings.TryGetValue((stage.Kind, source, slot), out int handle) || !objects.TryGetValue(handle, out var item))
                throw new InvalidDataException($"Missing Metal {stage.Kind} {source} at binding {slot}.");
            int index = checked((int)binding.Slot);
            if (binding.Register == "buffer")
            {
                if ((ulong)item.Bytes < resource.Layout!.MinimumSize)
                    throw new InvalidDataException($"Buffer at binding {slot} does not cover its declared fields.");
                Set(encoder, prefix + "Buffer:offset:atIndex:", item.Object, 0, index);
            }
            else if (binding.Register == "texture")
                Set(encoder, prefix + "Texture:atIndex:", item.Object, index);
            else
                Set(encoder, prefix + "SamplerState:atIndex:", item.Object, index);
        }
    }

    private static ShaderResource Find(MetalStageSource stage, uint id)
    {
        foreach (var resource in stage.Query.Interface.Resources)
            if (resource.Id == id) return resource;
        throw new InvalidDataException($"No Metal descriptor for %{id}.");
    }

    private static NotSupportedException Unsupported(string feature) =>
        new($"Direct Metal preview does not support {feature}.");

    public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) => throw Unsupported("multisampling");
    public void RequireVertexRenderTargetArrayIndex() => throw Unsupported("layered rendering");
    public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => throw Unsupported("append buffers");
    public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) => throw Unsupported("append points");
    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) => throw Unsupported("append buffers");
    public void SetComputeOutput(int slot, GpuTextureHandle texture) => throw Unsupported("writable textures");
    public void ClearComputeOutput(GpuTextureHandle texture) => throw Unsupported("writable textures");
    public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) =>
        throw Unsupported("render target copies");
    public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice,
        GpuTextureHandle destination, int destinationMip, int destinationSlice) => throw Unsupported("subresource copies");
}
