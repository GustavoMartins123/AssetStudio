using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    internal readonly record struct AttachmentKey(ulong Colors, int Count, int Depth, int Samples, int Topology)
    {
        internal int Format(int index) => (byte)(Colors >> (8 * index));
    }

    private sealed class GraphicsProgram(PreviewGraphicsPipelineDesc desc, PipelineLayout layout, int streams)
    {
        public readonly PreviewGraphicsPipelineDesc Description = desc;
        public readonly PipelineLayout Layout = layout;
        public readonly int Streams = streams;
        public readonly Dictionary<AttachmentKey, NativePso> Variants = [];
        public AttachmentKey MruKey;
        public NativePso? MruState;
    }

    private sealed class NativePso(ShaderContentDigest key, nint pointer)
    {
        public readonly ShaderContentDigest Key = key;
        public readonly nint Pointer = pointer;
        public int References = 1;
    }

    private readonly Dictionary<int, GraphicsProgram> _graphicsPrograms = [];
    private readonly Dictionary<int, (PipelineLayout Layout, NativePso State)> _computePrograms = [];
    private readonly Dictionary<ShaderContentDigest, NativePso> _pipelineStates = [];
    private int _computeProgram;
    private int _lastGraphicsProgramId;
    private GraphicsProgram? _lastGraphicsProgram;
    private int _lastComputeProgramId;
    private (PipelineLayout Layout, NativePso State) _lastComputeEntry;
    internal long PipelineCreations { get; private set; }
    internal long PipelineHits { get; private set; }
    internal double PipelineCreationMilliseconds { get; private set; }
    internal double PipelineLibraryMilliseconds { get; private set; }

    private GpuGraphicsPipelineHandle CreateNativeGraphics(PreviewGraphicsPipelineDesc desc,
        ReadOnlySpan<StaticSamplerDesc> staticSamplers = default)
    {
        if (desc.VertexLayout != PreviewVertexLayoutKind.Monolithic240)
            desc = desc with { VertexAttributes = ShaderPreviewRenderer.ResolveVertexAttributesForLayout(desc.VertexAttributes, desc.VertexLayout) };
        int id = NextId();
        if ((desc.Hull == null) != (desc.Domain == null))
            throw new InvalidDataException("Tessellation requires both hull and domain shaders.");
        List<ReflectedStageInput> stages = [];
        AddStage(stages, ShaderPreviewProgramKind.Vertex, desc.NativeVertex?.Bytecode ?? desc.Vertex.Bytecode,
            isEngineInternal: desc.NativeVertex?.IsEngineInternal == true);
        AddStage(stages, ShaderPreviewProgramKind.Hull, desc.NativeHull?.Bytecode ?? desc.Hull?.Bytecode,
            isEngineInternal: desc.NativeHull?.IsEngineInternal == true);
        AddStage(stages, ShaderPreviewProgramKind.Domain, desc.NativeDomain?.Bytecode ?? desc.Domain?.Bytecode,
            isEngineInternal: desc.NativeDomain?.IsEngineInternal == true);
        AddStage(stages, ShaderPreviewProgramKind.Geometry, desc.NativeGeometry?.Bytecode ?? desc.Geometry?.Bytecode,
            isEngineInternal: desc.NativeGeometry?.IsEngineInternal == true);
        AddStage(stages, ShaderPreviewProgramKind.Pixel, desc.NativeFragment?.Bytecode ?? desc.Fragment?.Bytecode,
            isEngineInternal: desc.NativeFragment?.IsEngineInternal == true);
        int streams = 0;
        foreach (var attribute in desc.VertexAttributes)
        {
            if ((uint)attribute.InputSlot >= 32 || attribute.ByteOffset < 0 || attribute.SemanticIndex < 0 ||
                attribute.InstanceStepRate < 0 ||
                string.IsNullOrWhiteSpace(attribute.SemanticName) || attribute.SemanticName.Contains('\0'))
                throw new InvalidDataException("Invalid input assembler element.");
            _ = AttributeFormat(attribute);
            streams |= 1 << attribute.InputSlot;
        }
        var layout = CreateLayout(stages, graphics: true, staticSamplers);
        try
        {
            _graphicsPrograms.Add(id, new(desc, layout, streams));
            return new(id);
        }
        catch { DestroyLayout(layout); throw; }
    }

    public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline)
    {
        if (!_graphicsPrograms.Remove(pipeline.Id, out var program)) return;
        if (_lastGraphicsProgramId == pipeline.Id)
        {
            _lastGraphicsProgramId = 0;
            _lastGraphicsProgram = null;
        }
        EvictLayoutFromCaches(program.Layout);
        program.MruState = null;
        foreach (var state in program.Variants.Values) DropState(state);
        DestroyLayout(program.Layout);
    }

    private GpuComputePipelineHandle CreateNativeCompute(PreviewComputePipelineDesc desc)
    {
        int id = NextId();
        var code = desc.NativeCompute?.Bytecode ?? desc.Kernel.Stage.Bytecode;
        List<ReflectedStageInput> stages = [];
        AddStage(stages, ShaderPreviewProgramKind.Compute, code, desc.Kernel);
        var layout = CreateLayout(stages, graphics: false);
        NativePso? state = null;
        try
        {
            var key = ShaderContentDigest.ComputeCombined([layout.SignatureDigest, ShaderContentDigest.Compute(code)]);
            if (TryReferenceState(key, out var existing)) state = existing;
            else
            {
                fixed (byte* data = code)
                {
                    var native = new ComputeStateDesc { Root = layout.Signature, Code = new(data, code) };
                    state = MakeState(key, &native, compute: true);
                }
            }
            _computePrograms.Add(id, (layout, state));
            return new(id);
        }
        catch
        {
            if (state != null) DropState(state);
            DestroyLayout(layout);
            throw;
        }
    }

    public void DestroyComputePipeline(GpuComputePipelineHandle pipeline)
    {
        if (!_computePrograms.Remove(pipeline.Id, out var program)) return;
        if (_computeProgram == pipeline.Id) _computeProgram = 0;
        if (_lastComputeProgramId == pipeline.Id)
        {
            _lastComputeProgramId = 0;
            _lastComputeEntry = default;
        }
        EvictLayoutFromCaches(program.Layout);
        DropState(program.State);
        DestroyLayout(program.Layout);
    }

    public void BindComputePipeline(GpuComputePipelineHandle pipeline)
    {
        if (pipeline.IsValid && !_computePrograms.ContainsKey(pipeline.Id))
            throw new InvalidOperationException("Stale Direct3D 12 compute pipeline.");
        _computeProgram = pipeline.Id;
        if (_lastComputeProgramId != pipeline.Id)
        {
            _lastComputeProgramId = 0;
            _lastComputeEntry = default;
        }
    }

    private (PipelineLayout Layout, NativePso State) CurrentCompute()
    {
        int id = _computeProgram;
        if (id != 0 && _lastComputeProgramId == id) return _lastComputeEntry;
        if (!_computePrograms.TryGetValue(id, out var program))
            throw new InvalidOperationException("No Direct3D 12 compute pipeline is bound.");
        _lastComputeProgramId = id;
        _lastComputeEntry = program;
        return program;
    }

    private void PrepareCompute()
    {
        try
        {
            var program = CurrentCompute();
            BindTables(program.Layout, program.State.Pointer, compute: true);
        }
        catch
        {
            DiscardPendingPromotions();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private GraphicsProgram CurrentGraphics()
    {
        int id = _pass.Pipeline.Id;
        if (id != 0 && _lastGraphicsProgramId == id && _lastGraphicsProgram != null)
            return _lastGraphicsProgram;
        if (!_graphicsPrograms.TryGetValue(id, out var program))
            throw new InvalidOperationException("No Direct3D 12 graphics pipeline is bound.");
        _lastGraphicsProgramId = id;
        _lastGraphicsProgram = program;
        return program;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int RequiredStreamMask() => CurrentGraphics().Streams;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool GraphicsPipelineHasUavs(GpuGraphicsPipelineHandle pipeline)
    {
        if (!pipeline.IsValid) return false;
        if (pipeline.Id == _lastGraphicsProgramId && _lastGraphicsProgram != null)
            return _lastGraphicsProgram.Layout.HasUavs;
        return _graphicsPrograms.TryGetValue(pipeline.Id, out var program) && program.Layout.HasUavs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetGraphicsPipelineViewCount(GpuGraphicsPipelineHandle pipeline)
    {
        if (!pipeline.IsValid) return 0;
        if (pipeline.Id == _lastGraphicsProgramId && _lastGraphicsProgram != null)
            return _lastGraphicsProgram.Layout.Views;
        return _graphicsPrograms.TryGetValue(pipeline.Id, out var program) ? program.Layout.Views : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetGraphicsPipelineSamplerCount(GpuGraphicsPipelineHandle pipeline)
    {
        if (!pipeline.IsValid) return 0;
        if (pipeline.Id == _lastGraphicsProgramId && _lastGraphicsProgram != null)
            return _lastGraphicsProgram.Layout.Samplers;
        return _graphicsPrograms.TryGetValue(pipeline.Id, out var program) ? program.Layout.Samplers : 0;
    }

    private NativePso ResolveGraphicsPso(GraphicsProgram program, AttachmentKey attachments)
    {
        if (program.MruState != null && program.MruKey == attachments)
        {
            PipelineHits++;
            return program.MruState;
        }
        if (program.Variants.TryGetValue(attachments, out var state))
        {
            program.MruKey = attachments;
            program.MruState = state;
            PipelineHits++;
            return state;
        }
        var key = GraphicsKey(program.Description, program.Layout.SignatureDigest, attachments);
        ThrowIfCachedPsoFailure(key);
        if (TryResolveInFlightAsyncPsoLocked(program, attachments, key, out var asyncState, out var claimedSyncItem))
        {
            program.MruKey = attachments;
            program.MruState = asyncState!;
            return asyncState!;
        }
        Exception? syncError = null;
        try
        {
            if (!TryReferenceState(key, out state))
                state = CreateGraphicsState(key, program, attachments);
            try
            {
                program.Variants.Add(attachments, state);
                program.MruKey = attachments;
                program.MruState = state;
                return state;
            }
            catch { DropState(state); throw; }
        }
        catch (Exception ex)
        {
            syncError = ex;
            throw;
        }
        finally
        {
            if (claimedSyncItem != null)
                CompleteClaimedSyncAsyncPso(claimedSyncItem, syncError);
        }
    }

    private void PrepareGraphics()
    {
        var program = CurrentGraphics();
        _hasActiveGraphicsUavs = _pass.AppendTarget.IsValid || program.Layout.HasUavs;
        var attachments = _passAttachmentValid ? _passAttachmentKey : (_passAttachmentKey = ResolveAttachments());
        _passAttachmentValid = true;
        var state = ResolveGraphicsPso(program, attachments);
        BindTables(program.Layout, state.Pointer, compute: false);
    }

    private AttachmentKey ResolveAttachments()
    {
        int count = 0, depth = 0, samples = 0;
        ulong formats = 0;
        Span<GpuTextureHandle> colorSlots = stackalloc GpuTextureHandle[8];
        int slotCount = ResolvePassColorTargets(in _pass, colorSlots);
        for (int i = 0; i < slotCount; i++) Add(colorSlots[i], i);
        if (_pass.DepthTarget.IsValid) Add(_pass.DepthTarget, -1);
        int topology = _topology switch
        {
            PreviewPrimitiveTopology.TriangleList => 3,
            PreviewPrimitiveTopology.TrianglePatchList => 4,
            PreviewPrimitiveTopology.PointList => 1,
            _ => throw new NotSupportedException($"Unsupported topology {_topology}.")
        };
        return new(formats, count, depth, Math.Max(1, samples), topology);

        void Add(GpuTextureHandle target, int index)
        {
            if (!target.IsValid) return;
            if (index >= 8) throw new InvalidDataException("More than eight Direct3D color attachments.");
            var resource = Get(target.Id);
            if (samples != 0 && samples != resource.Texture.SampleCount)
                throw new InvalidDataException("Render target sample counts disagree.");
            samples = resource.Texture.SampleCount;
            if (index < 0) depth = resource.TargetFormat;
            else
            {
                count = Math.Max(count, index + 1);
                formats |= (ulong)checked((byte)resource.TargetFormat) << (8 * index);
            }
        }
    }

    private bool TryReferenceState(ShaderContentDigest key, out NativePso state)
    {
        if (!_pipelineStates.TryGetValue(key, out state!)) return false;
        state.References++;
        PipelineHits++;
        return true;
    }

    private NativePso MakeState(ShaderContentDigest key, void* description, bool compute)
    {
        ThrowIfCachedPsoFailure(key);
        EnsurePipelineLibrary();
        Guid iid = new("765a30f3-f624-4c6f-a828-ace948622445");
        nint native = 0;
        bool cached = _pipelineLibrary?.Contains(key) == true;
        long start = Stopwatch.GetTimestamp();
        int result = TestForcePsoCreationHResult ?? (cached
            ? (TestForcePipelineLibraryLoadFailure
                ? unchecked((int)0x80004005)
                : _pipelineLibrary!.Load(key, description, compute, &iid, &native))
            : ((delegate* unmanaged[Stdcall]<nint, void*, Guid*, nint*, int>)V(_device)[compute ? 11 : 10])
                (_device, description, &iid, &native));
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (cached) PipelineLibraryMilliseconds += elapsed;
        else PipelineCreationMilliseconds += elapsed;
        if (result < 0 && cached && !TestForcePsoCreationHResult.HasValue)
        {
            long fallbackStart = Stopwatch.GetTimestamp();
            result = ((delegate* unmanaged[Stdcall]<nint, void*, Guid*, nint*, int>)V(_device)[compute ? 11 : 10])
                (_device, description, &iid, &native);
            PipelineCreationMilliseconds += Stopwatch.GetElapsedTime(fallbackStart).TotalMilliseconds;
            cached = false;
            System.Threading.Interlocked.Increment(ref _pipelineLibraryLoadFallbacks);
        }
        if (result < 0)
        {
            string operation = compute ? $"CreateComputePipelineState {key}" : $"CreateGraphicsPipelineState {key}";
            RecordDeterministicPsoFailureIfApplicable(_device, key, result, operation);
            ValidateMessages();
            Check(result, operation);
        }
        try
        {
            if (!cached && _pipelineLibrary != null)
            {
                start = Stopwatch.GetTimestamp();
                try { _pipelineLibrary.Store(key, native); }
                finally { PipelineLibraryMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
            }
            var state = new NativePso(key, native);
            _pipelineStates.Add(key, state);
            if (cached) PipelineLibraryHits++;
            else PipelineCreations++;
            return state;
        }
        catch { Release(native); throw; }
    }

    private void DropState(NativePso state)
    {
        if (--state.References != 0) return;
        _pipelineStates.Remove(state.Key);
        Retire(state.Pointer);
    }

    private NativePso CreateGraphicsState(ShaderContentDigest key, GraphicsProgram program, AttachmentKey attachments)
    {
        var desc = program.Description;
        var vs = desc.NativeVertex?.Bytecode ?? desc.Vertex.Bytecode;
        var ps = desc.NativeFragment?.Bytecode ?? desc.Fragment?.Bytecode;
        var hs = desc.NativeHull?.Bytecode ?? desc.Hull?.Bytecode;
        var ds = desc.NativeDomain?.Bytecode ?? desc.Domain?.Bytecode;
        var gs = desc.NativeGeometry?.Bytecode ?? desc.Geometry?.Bytecode;
        var elements = new InputElement[desc.VertexAttributes.Count];
        var native = GraphicsState(desc, attachments);
        native.Root = program.Layout.Signature;
        try
        {
            for (int i = 0; i < elements.Length; i++)
            {
                var attr = desc.VertexAttributes[i];
                elements[i] = new InputElement
                {
                    Index = attr.SemanticIndex, Format = AttributeFormat(attr),
                    Stream = attr.InputSlot, Offset = attr.ByteOffset,
                    Classification = attr.InstanceStepRate > 0 ? 1 : 0,
                    StepRate = attr.InstanceStepRate,
                    Semantic = Marshal.StringToCoTaskMemUTF8(attr.SemanticName)
                };
            }
            fixed (InputElement* layout = elements)
            fixed (byte* v = vs, p = ps, h = hs, d = ds, g = gs)
            {
                native.Vertex = new(v, vs);
                native.Pixel = new(p, ps);
                native.Hull = new(h, hs);
                native.Domain = new(d, ds);
                native.Geometry = new(g, gs);
                native.Layout = new() { Elements = layout, Count = elements.Length };
                return MakeState(key, &native, compute: false);
            }
        }
        finally
        {
            foreach (var element in elements) Marshal.FreeCoTaskMem(element.Semantic);
        }
    }

    private void DisposePipelines()
    {
        foreach (var state in _pipelineStates.Values) Release(state.Pointer);
        foreach (var entry in _signatures.Values) Release(entry.Native);
        _pipelineStates.Clear();
        lock (_psoFailureGate) _psoFailureCache.Clear();
        _signatures.Clear();
        _graphicsPrograms.Clear();
        _computePrograms.Clear();
        _samplerHandles.Clear();
        _samplerStates.Clear();
        _lastGraphicsProgramId = 0;
        _lastGraphicsProgram = null;
        _lastComputeProgramId = 0;
        _lastComputeEntry = default;
        _mip2dPipeline = default;
        _mip2dArrayPipeline = default;
        _mip3dPipeline = default;
        ClearBindings();
    }
}
