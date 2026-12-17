#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct RenderGraphTextureDesc(
    int Width,
    int Height,
    PreviewTextureFormat Format,
    PreviewTextureUsage Usage,
    int MipLevels = 1,
    int ArraySize = 1,
    ShaderPreviewTextureDimension Dimension = ShaderPreviewTextureDimension.Texture2D,
    int Depth = 1,
    int SampleCount = 1)
{
    public PreviewTextureDesc ToPreviewDesc() => new(
        Width: Math.Max(1, Width),
        Height: Math.Max(1, Height),
        Format: Format,
        Usage: Usage,
        MipLevels: Math.Max(1, MipLevels),
        ArraySize: Math.Max(1, ArraySize),
        Dimension: Dimension,
        Depth: Math.Max(1, Depth),
        SampleCount: Math.Max(1, SampleCount));

    public long EstimateBytes()
    {
        int bpp = Format switch
        {
            PreviewTextureFormat.R8Unorm => 1,
            PreviewTextureFormat.R16Float => 2,
            PreviewTextureFormat.Rg16Float => 4,
            PreviewTextureFormat.R32Float => 4,
            PreviewTextureFormat.Rgba8Unorm or PreviewTextureFormat.Bgra8Unorm => 4,
            PreviewTextureFormat.Depth32Float => 4,
            PreviewTextureFormat.Rgba16Float => 8,
            PreviewTextureFormat.Rgba32Float => 16,
            _ => 4
        };

        int mips = Math.Max(1, MipLevels);
        int slices = Math.Max(1, ArraySize);
        int samples = Math.Max(1, SampleCount);
        int w = Math.Max(1, Width);
        int h = Math.Max(1, Height);
        int d = Dimension == ShaderPreviewTextureDimension.Texture3D ? Math.Max(1, Depth) : 1;

        long total = 0;
        for (int m = 0; m < mips; m++)
        {
            total += (long)w * h * d * bpp * slices * samples;
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
            if (Dimension == ShaderPreviewTextureDimension.Texture3D)
            {
                d = Math.Max(1, d >> 1);
            }
        }
        return total;
    }
}

internal readonly record struct RenderGraphResourceHandle(int Index)
{
    public bool IsValid => Index >= 0;
    public static RenderGraphResourceHandle Invalid => new(-1);
}

internal readonly record struct RenderGraphFrameMetrics(
    int PassCount,
    int LogicalTransientResourceCount,
    int PhysicalTransientPoolCount,
    int PhysicalTargetsUsedThisFrame,
    int AliasedResourceReuseCount,
    int EliminatedCopyCount,
    long ActiveTransientVramBytes,
    long NaiveDedicatedVramBytes,
    long SavedVramBytes,
    int PersistentHistoryTargetCount,
    long PersistentHistoryVramBytes);

internal readonly struct RenderGraphExecutionContext
{
    private readonly Scene3DRenderGraph _graph;

    internal RenderGraphExecutionContext(Scene3DRenderGraph graph, int passIndex)
    {
        _graph = graph;
        PassIndex = passIndex;
    }

    public int PassIndex { get; }
    public IShaderPreviewDevice Device => _graph.Device;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public GpuTextureHandle GetTexture(RenderGraphResourceHandle handle) => _graph.ResolveTexture(handle);
}

internal sealed class Scene3DRenderGraph : IDisposable
{
    private enum ResourceKind : byte
    {
        Imported = 0,
        Transient = 1,
        Persistent = 2
    }

    private struct LogicalResource
    {
        public string Name;
        public ResourceKind Kind;
        public RenderGraphTextureDesc Desc;
        public GpuTextureHandle ExternalHandle;
        public int PhysicalPoolIndex;
        public int FirstPass;
        public int LastPass;
    }

    private struct PhysicalTransientSlot
    {
        public RenderGraphTextureDesc Desc;
        public GpuTextureHandle Handle;
        public long EstimatedBytes;
        public int LastAssignedPass;
        public int LastUsedFrameId;
        public bool UsedThisFrame;
        public bool Released;
    }

    private sealed class PersistentTextureEntry
    {
        public string Name;
        public RenderGraphTextureDesc Desc;
        public GpuTextureHandle Handle;
        public long EstimatedBytes;
        public int LastUsedFrameId;

        public PersistentTextureEntry(string name, RenderGraphTextureDesc desc, GpuTextureHandle handle)
        {
            Name = name;
            Desc = desc;
            Handle = handle;
            EstimatedBytes = desc.EstimateBytes();
        }
    }

    private struct PassRecord
    {
        public string Name;
        public int ReadStart;
        public int ReadCount;
        public int WriteStart;
        public int WriteCount;
        public Action<RenderGraphExecutionContext, object?>? Execute;
        public object? State;
    }

    private readonly IShaderPreviewDevice _device;
    private readonly List<LogicalResource> _logicalResources = new(32);
    private readonly List<PhysicalTransientSlot> _transientPool = new(16);
    private readonly Dictionary<string, PersistentTextureEntry> _persistentTextures = new(StringComparer.Ordinal);
    private readonly List<PassRecord> _passes = new(16);
    private readonly List<int> _passReadRefs = new(64);
    private readonly List<int> _passWriteRefs = new(32);
    private readonly List<string> _pruneScratch = new(8);
    private int _frameId;
    private int _eliminatedCopiesThisFrame;
    private bool _compiled;
    private bool _disposed;

    public Scene3DRenderGraph(IShaderPreviewDevice device)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
    }

    public IShaderPreviewDevice Device => _device;
    public RenderGraphFrameMetrics LastFrameMetrics { get; private set; }
    public int PhysicalPoolCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _transientPool.Count; i++)
            {
                if (!_transientPool[i].Released && _transientPool[i].Handle.IsValid)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public void BeginFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _frameId++;
        _logicalResources.Clear();
        _passes.Clear();
        _passReadRefs.Clear();
        _passWriteRefs.Clear();
        _eliminatedCopiesThisFrame = 0;
        _compiled = false;
    }

    public RenderGraphResourceHandle ImportTexture(string name, GpuTextureHandle handle, RenderGraphTextureDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idx = _logicalResources.Count;
        _logicalResources.Add(new LogicalResource
        {
            Name = name,
            Kind = ResourceKind.Imported,
            Desc = desc,
            ExternalHandle = handle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1
        });
        return new RenderGraphResourceHandle(idx);
    }

    public RenderGraphResourceHandle CreateTransientTexture(string name, RenderGraphTextureDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idx = _logicalResources.Count;
        _logicalResources.Add(new LogicalResource
        {
            Name = name,
            Kind = ResourceKind.Transient,
            Desc = desc,
            ExternalHandle = default,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1
        });
        return new RenderGraphResourceHandle(idx);
    }

    public RenderGraphResourceHandle GetOrCreatePersistentTexture(string name, RenderGraphTextureDesc desc, out bool wasRecreated)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_persistentTextures.TryGetValue(name, out var existing))
        {
            if (existing.Desc == desc && existing.Handle.IsValid)
            {
                existing.LastUsedFrameId = _frameId;
                wasRecreated = false;
                return RegisterPersistentLogical(name, desc, existing.Handle);
            }

            if (existing.Handle.IsValid)
            {
                _device.DestroyTexture(existing.Handle);
            }

            var recreated = _device.CreateTexture(desc.ToPreviewDesc());
            existing.Desc = desc;
            existing.Handle = recreated;
            existing.EstimatedBytes = desc.EstimateBytes();
            existing.LastUsedFrameId = _frameId;
            wasRecreated = true;
            return RegisterPersistentLogical(name, desc, recreated);
        }

        var handle = _device.CreateTexture(desc.ToPreviewDesc());
        var entry = new PersistentTextureEntry(name, desc, handle) { LastUsedFrameId = _frameId };
        _persistentTextures[name] = entry;
        wasRecreated = true;
        return RegisterPersistentLogical(name, desc, handle);
    }

    public bool TryGetPersistentTextureHandle(string name, out GpuTextureHandle handle)
    {
        if (_persistentTextures.TryGetValue(name, out var entry) && entry.Handle.IsValid)
        {
            handle = entry.Handle;
            return true;
        }
        handle = default;
        return false;
    }

    public bool SwapPersistentTextures(string nameA, string nameB)
    {
        if (!_persistentTextures.TryGetValue(nameA, out var a) || !_persistentTextures.TryGetValue(nameB, out var b))
        {
            return false;
        }

        (a.Handle, b.Handle) = (b.Handle, a.Handle);
        (a.Desc, b.Desc) = (b.Desc, a.Desc);
        (a.EstimatedBytes, b.EstimatedBytes) = (b.EstimatedBytes, a.EstimatedBytes);
        return true;
    }

    public void ReleasePersistentTexture(string name)
    {
        if (_persistentTextures.Remove(name, out var entry) && entry.Handle.IsValid)
        {
            _device.DestroyTexture(entry.Handle);
        }
    }

    public int AddPass(
        string name,
        ReadOnlySpan<RenderGraphResourceHandle> reads,
        ReadOnlySpan<RenderGraphResourceHandle> writes,
        Action<RenderGraphExecutionContext, object?>? execute,
        object? state = null,
        int eliminatedCopies = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int passIndex = _passes.Count;
        int readStart = _passReadRefs.Count;
        for (int i = 0; i < reads.Length; i++)
        {
            var r = reads[i];
            if (r.IsValid && (uint)r.Index < (uint)_logicalResources.Count)
            {
                _passReadRefs.Add(r.Index);
                TouchLifetime(r.Index, passIndex);
            }
        }

        int writeStart = _passWriteRefs.Count;
        for (int i = 0; i < writes.Length; i++)
        {
            var w = writes[i];
            if (w.IsValid && (uint)w.Index < (uint)_logicalResources.Count)
            {
                _passWriteRefs.Add(w.Index);
                TouchLifetime(w.Index, passIndex);
            }
        }

        _passes.Add(new PassRecord
        {
            Name = name,
            ReadStart = readStart,
            ReadCount = _passReadRefs.Count - readStart,
            WriteStart = writeStart,
            WriteCount = _passWriteRefs.Count - writeStart,
            Execute = execute,
            State = state
        });
        _eliminatedCopiesThisFrame += Math.Max(0, eliminatedCopies);
        return passIndex;
    }

    public void Compile()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            slot.LastAssignedPass = -1;
            slot.UsedThisFrame = false;
            _transientPool[p] = slot;
        }

        int logicalTransientCount = 0;
        int aliasedReuses = 0;
        long naiveTransientBytes = 0;

        for (int i = 0; i < _logicalResources.Count; i++)
        {
            var res = _logicalResources[i];
            if (res.Kind != ResourceKind.Transient || res.LastPass < res.FirstPass)
            {
                continue;
            }

            logicalTransientCount++;
            long estBytes = res.Desc.EstimateBytes();
            naiveTransientBytes += estBytes;

            int chosenSlot = -1;
            int freeReleasedSlot = -1;
            for (int p = 0; p < _transientPool.Count; p++)
            {
                var slot = _transientPool[p];
                if (slot.Released)
                {
                    if (freeReleasedSlot < 0)
                    {
                        freeReleasedSlot = p;
                    }
                    continue;
                }

                // Alias whenever descriptors match and lifetimes do not overlap (previous last read strictly before new first write).
                if (slot.Desc == res.Desc && slot.LastAssignedPass < res.FirstPass)
                {
                    chosenSlot = p;
                    break;
                }
            }

            if (chosenSlot >= 0)
            {
                var slot = _transientPool[chosenSlot];
                if (slot.UsedThisFrame)
                {
                    aliasedReuses++;
                }
                slot.LastAssignedPass = res.LastPass;
                slot.LastUsedFrameId = _frameId;
                slot.UsedThisFrame = true;
                _transientPool[chosenSlot] = slot;
                res.PhysicalPoolIndex = chosenSlot;
                _logicalResources[i] = res;
            }
            else
            {
                var gpuHandle = _device.CreateTexture(res.Desc.ToPreviewDesc());
                var newSlot = new PhysicalTransientSlot
                {
                    Desc = res.Desc,
                    Handle = gpuHandle,
                    EstimatedBytes = estBytes,
                    LastAssignedPass = res.LastPass,
                    LastUsedFrameId = _frameId,
                    UsedThisFrame = true,
                    Released = false
                };
                if (freeReleasedSlot >= 0)
                {
                    _transientPool[freeReleasedSlot] = newSlot;
                    chosenSlot = freeReleasedSlot;
                }
                else
                {
                    chosenSlot = _transientPool.Count;
                    _transientPool.Add(newSlot);
                }

                res.PhysicalPoolIndex = chosenSlot;
                _logicalResources[i] = res;
            }
        }

        int activePhysicalCount = 0;
        int totalPhysicalPool = 0;
        long activeVramBytes = 0;
        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            if (slot.Released || !slot.Handle.IsValid)
            {
                continue;
            }

            totalPhysicalPool++;
            if (slot.UsedThisFrame)
            {
                activePhysicalCount++;
                activeVramBytes += slot.EstimatedBytes;
            }
        }

        int persistentCount = 0;
        long persistentBytes = 0;
        foreach (var entry in _persistentTextures.Values)
        {
            if (entry.Handle.IsValid)
            {
                persistentCount++;
                persistentBytes += entry.EstimatedBytes;
            }
        }

        LastFrameMetrics = new RenderGraphFrameMetrics(
            PassCount: _passes.Count,
            LogicalTransientResourceCount: logicalTransientCount,
            PhysicalTransientPoolCount: totalPhysicalPool,
            PhysicalTargetsUsedThisFrame: activePhysicalCount,
            AliasedResourceReuseCount: aliasedReuses,
            EliminatedCopyCount: _eliminatedCopiesThisFrame,
            ActiveTransientVramBytes: activeVramBytes,
            NaiveDedicatedVramBytes: naiveTransientBytes,
            SavedVramBytes: Math.Max(0L, naiveTransientBytes - activeVramBytes),
            PersistentHistoryTargetCount: persistentCount,
            PersistentHistoryVramBytes: persistentBytes);
        _compiled = true;
    }

    public void Execute()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_compiled)
        {
            Compile();
        }

        for (int i = 0; i < _passes.Count; i++)
        {
            var pass = _passes[i];
            if (pass.Execute != null)
            {
                pass.Execute(new RenderGraphExecutionContext(this, i), pass.State);
            }
        }
    }

    public void PruneUnusedPoolEntries(int maxIdleFrames = 8)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int idleThreshold = Math.Max(1, maxIdleFrames);
        for (int p = 0; p < _transientPool.Count; p++)
        {
            var slot = _transientPool[p];
            if (!slot.Released && slot.Handle.IsValid && (_frameId - slot.LastUsedFrameId) >= idleThreshold)
            {
                _device.DestroyTexture(slot.Handle);
                slot.Handle = default;
                slot.Released = true;
                _transientPool[p] = slot;
            }
        }

        _pruneScratch.Clear();
        foreach (var kv in _persistentTextures)
        {
            if ((_frameId - kv.Value.LastUsedFrameId) >= idleThreshold * 4)
            {
                _pruneScratch.Add(kv.Key);
            }
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
        {
            ReleasePersistentTexture(_pruneScratch[i]);
        }
    }

    internal GpuTextureHandle ResolveTexture(RenderGraphResourceHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalResources.Count)
        {
            return default;
        }

        var res = _logicalResources[handle.Index];
        if (res.Kind == ResourceKind.Transient)
        {
            return (uint)res.PhysicalPoolIndex < (uint)_transientPool.Count
                ? _transientPool[res.PhysicalPoolIndex].Handle
                : default;
        }
        return res.ExternalHandle;
    }

    internal int GetPhysicalSlotIndex(RenderGraphResourceHandle handle)
    {
        if (!handle.IsValid || (uint)handle.Index >= (uint)_logicalResources.Count)
        {
            return -1;
        }
        return _logicalResources[handle.Index].PhysicalPoolIndex;
    }

    private RenderGraphResourceHandle RegisterPersistentLogical(string name, RenderGraphTextureDesc desc, GpuTextureHandle handle)
    {
        int idx = _logicalResources.Count;
        _logicalResources.Add(new LogicalResource
        {
            Name = name,
            Kind = ResourceKind.Persistent,
            Desc = desc,
            ExternalHandle = handle,
            PhysicalPoolIndex = -1,
            FirstPass = int.MaxValue,
            LastPass = -1
        });
        return new RenderGraphResourceHandle(idx);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TouchLifetime(int resourceIndex, int passIndex)
    {
        var res = _logicalResources[resourceIndex];
        if (passIndex < res.FirstPass) res.FirstPass = passIndex;
        if (passIndex > res.LastPass) res.LastPass = passIndex;
        _logicalResources[resourceIndex] = res;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        for (int i = 0; i < _transientPool.Count; i++)
        {
            var slot = _transientPool[i];
            if (!slot.Released && slot.Handle.IsValid)
            {
                _device.DestroyTexture(slot.Handle);
            }
        }
        _transientPool.Clear();

        foreach (var entry in _persistentTextures.Values)
        {
            if (entry.Handle.IsValid)
            {
                _device.DestroyTexture(entry.Handle);
            }
        }
        _persistentTextures.Clear();

        _logicalResources.Clear();
        _passes.Clear();
        _passReadRefs.Clear();
        _passWriteRefs.Clear();
        _disposed = true;
    }
}
