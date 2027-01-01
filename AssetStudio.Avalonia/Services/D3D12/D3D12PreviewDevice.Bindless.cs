using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    internal readonly record struct BindlessHandle(uint Index, uint Generation)
    {
        internal bool IsValid => Index != 0 && Generation != 0;
    }

    private readonly record struct RetiredBindlessSlot(uint Slot, ulong RetiredAtSubmission, ulong RetiredAtComputeSubmission = 0);

    private readonly record struct RetiredPersistentSrvRange(int LocalOffset, int SlotCount, ulong RetiredAtSubmission, ulong RetiredAtComputeSubmission = 0);

    private sealed class GlobalViewHeapState
    {
        public nint Pointer;
        public nuint Cpu;
        public ulong Gpu, Generation;
        public int PersistentCapacity, PersistentHighWater;
        public int CachedSrvCapacity;
        public int TransientSliceCapacity;
        public int TotalCapacity;
    }

    private sealed class GlobalSamplerHeapState
    {
        public nint Pointer;
        public nuint Cpu;
        public ulong Gpu, Generation;
        public int PersistentCapacity, PersistentHighWater;
        public int DynamicUsed, Capacity;
    }

    private sealed class CpuShadowHeap
    {
        public nint Pointer;
        public nuint Cpu;
        public int Capacity;
    }

    private readonly GlobalViewHeapState _globalViewHeap = new();
    private readonly GlobalSamplerHeapState _globalSamplerHeap = new();
    private readonly CpuShadowHeap _bindlessShadowViews = new();
    private readonly CpuShadowHeap _bindlessShadowSamplers = new();
    private readonly Dictionary<SamplerKey, ulong> _globalSamplerTables = [];
    private PreviewSamplerDesc[] _globalSamplerEntries = [];

    private uint[] _bindlessViewGenerations = [];
    private int[] _bindlessViewResourceIds = [];
    private int[] _bindlessViewMips = [];
    private readonly Queue<RetiredBindlessSlot> _retiredBindlessViews = new();
    private readonly Stack<uint> _readyBindlessViews = new();
    private readonly Dictionary<(int ResourceId, int Mip), uint> _bindlessViewSlotByResource = [];
    private readonly List<Resource> _bindlessPendingTransitions = [];
    private readonly List<Resource> _bindlessDefaultBuffers = [];
    private ulong _bindlessBuffersSyncedSubmission = ulong.MaxValue;

    private uint[] _bindlessSamplerGenerations = [];
    private int[] _bindlessSamplerIds = [];
    private readonly Queue<RetiredBindlessSlot> _retiredBindlessSamplers = new();
    private readonly Stack<uint> _readyBindlessSamplers = new();
    private readonly Dictionary<int, uint> _bindlessSamplerSlotById = [];
    private FreeRanges? _persistentSrvRanges;
    private readonly Queue<RetiredPersistentSrvRange> _retiredPersistentSrvRanges = new();
    private const int InitialPersistentSrvCapacity = 4096;

    private int _viewHeapLimit = 1_000_000;
    private int _samplerHeapLimit = 2048;
    private uint _viewIncrement, _samplerIncrement;

    internal bool BindlessEnabled { get; private set; }
    internal bool PersistentSrvTablesEnabled { get; private set; }
    internal int MaxBindlessTextureCapacity { get; private set; }
    internal int InitialBindlessViewCapacity { get; set; } = 1024;
    internal int InitialBindlessSamplerCapacity { get; set; } = 64;
    internal long BindlessDescriptorsWritten { get; private set; }
    internal long BindlessSlotReuses { get; private set; }
    internal long BindlessHeapGrows { get; private set; }
    internal int BindlessActiveViewSlots => _bindlessViewSlotByResource.Count;
    internal int BindlessActiveSamplerSlots => _bindlessSamplerSlotById.Count;
    internal int BindlessViewCapacity => _globalViewHeap.PersistentCapacity;
    internal int BindlessSamplerCapacity => _globalSamplerHeap.PersistentCapacity;
    internal int PersistentSrvCapacity => _globalViewHeap.CachedSrvCapacity;
    internal int GlobalViewHeapCapacity => _globalViewHeap.TotalCapacity;

    internal static bool SelectBindless(string? setting, bool hardwareSupported) => setting switch
    {
        null => hardwareSupported,
        "0" => false,
        "1" when hardwareSupported => true,
        "1" => throw new NotSupportedException(
            "The selected D3D12 device does not support Shader Model 6.6 dynamic descriptor heaps with Binding Tier 3."),
        _ => throw new ArgumentException("ASSETSTUDIO_D3D12_BINDLESS must be 0 or 1.")
    };

    private int TotalViewHeapSlices => AsyncComputeEnabled ? _frames.Length * 2 : _frames.Length;

    private void InitializeBindlessCapabilities(bool bindlessEnabled)
    {
        int? reportedViews = Optional(48, 10, 8);
        _viewHeapLimit = reportedViews is > 0 ? reportedViews.Value : 1_000_000;

        int? reportedSamplers = Optional(48, 10, 6);
        int? reportedStaticSamplers = Optional(48, 10, 7);
        _samplerHeapLimit = reportedSamplers is > 0 && reportedStaticSamplers is > 0
            ? Math.Min(reportedSamplers.Value, reportedStaticSamplers.Value)
            : reportedSamplers is > 0 ? reportedSamplers.Value : 2048;

        BindlessEnabled = bindlessEnabled;

        int reservedTransient = Math.Max(TotalViewHeapSlices * 4096, 16384);
        MaxBindlessTextureCapacity = BindlessEnabled && _viewHeapLimit > reservedTransient + 1
            ? _viewHeapLimit - 1 - reservedTransient
            : 0;
    }

    private void EnsureDescriptorIncrements()
    {
        if (_viewIncrement == 0) _viewIncrement = Increment(0);
        if (_samplerIncrement == 0) _samplerIncrement = Increment(1);
    }

    private void WriteNullFallbackSrv(nuint cpu)
    {
        var nullSrv = new ReadView
        {
            Format = 28,
            Dimension = 4,
            Components = 5768,
            Mip = 0,
            Levels = 1
        };
        ((delegate* unmanaged[Stdcall]<nint, nint, ReadView*, nuint, void>)V(_device)[18])(_device, 0, &nullSrv, cpu);
    }

    private void WriteDefaultFallbackSampler(nuint cpu)
    {
        var sampler = MakeSampler(new PreviewSamplerDesc(1, 1));
        ((delegate* unmanaged[Stdcall]<nint, SamplerState*, nuint, void>)V(_device)[22])(_device, &sampler, cpu);
    }

    private void EnsureShadowViewCapacity(int requiredPersistent)
    {
        if (requiredPersistent <= _bindlessShadowViews.Capacity) return;
        EnsureDescriptorIncrements();
        nint next = CreateHeap(0, requiredPersistent, visible: false);
        try
        {
            Name(next, "AssetStudio Bindless Shadow Views");
            nuint nextCpu = CpuStart(next);
            if (_bindlessShadowViews.Pointer != 0 && _globalViewHeap.PersistentHighWater > 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, nuint, nuint, int, void>)V(_device)[24])
                    (_device, checked((uint)_globalViewHeap.PersistentHighWater), nextCpu, _bindlessShadowViews.Cpu, 0);
            }
            else if (requiredPersistent > 0)
            {
                WriteNullFallbackSrv(nextCpu);
                _globalViewHeap.PersistentHighWater = 1;
            }
            Release(_bindlessShadowViews.Pointer);
            _bindlessShadowViews.Pointer = next;
            _bindlessShadowViews.Cpu = nextCpu;
            _bindlessShadowViews.Capacity = requiredPersistent;
        }
        catch
        {
            Release(next);
            throw;
        }

        int oldLen = _bindlessViewGenerations.Length;
        Array.Resize(ref _bindlessViewGenerations, requiredPersistent);
        Array.Resize(ref _bindlessViewResourceIds, requiredPersistent);
        Array.Resize(ref _bindlessViewMips, requiredPersistent);
        for (int i = oldLen; i < requiredPersistent; i++)
            _bindlessViewGenerations[i] = 1u;
    }

    private void EnsureShadowSamplerCapacity(int requiredPersistent)
    {
        if (requiredPersistent <= _bindlessShadowSamplers.Capacity) return;
        EnsureDescriptorIncrements();
        nint next = CreateHeap(1, requiredPersistent, visible: false);
        try
        {
            Name(next, "AssetStudio Bindless Shadow Samplers");
            nuint nextCpu = CpuStart(next);
            if (_bindlessShadowSamplers.Pointer != 0 && _globalSamplerHeap.PersistentHighWater > 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, nuint, nuint, int, void>)V(_device)[24])
                    (_device, checked((uint)_globalSamplerHeap.PersistentHighWater), nextCpu, _bindlessShadowSamplers.Cpu, 1);
            }
            else if (requiredPersistent > 0)
            {
                WriteDefaultFallbackSampler(nextCpu);
                _globalSamplerHeap.PersistentHighWater = 1;
            }
            Release(_bindlessShadowSamplers.Pointer);
            _bindlessShadowSamplers.Pointer = next;
            _bindlessShadowSamplers.Cpu = nextCpu;
            _bindlessShadowSamplers.Capacity = requiredPersistent;
        }
        catch
        {
            Release(next);
            throw;
        }

        int oldLen = _bindlessSamplerGenerations.Length;
        Array.Resize(ref _bindlessSamplerGenerations, requiredPersistent);
        Array.Resize(ref _bindlessSamplerIds, requiredPersistent);
        for (int i = oldLen; i < requiredPersistent; i++)
            _bindlessSamplerGenerations[i] = 1u;
    }

    private void EnsureGlobalViewHeap(int minTransientPerFrame = 4096, int minCachedSrv = 0)
    {
        if (_globalViewHeap.Pointer != 0) return;
        EnsureDescriptorIncrements();
        int requestedPersistent = Math.Max(2, InitialBindlessViewCapacity);
        int persistentCap = BindlessEnabled ? Math.Min(requestedPersistent, Math.Max(2, _viewHeapLimit / 4)) : 0;
        int sliceCount = TotalViewHeapSlices;
        int desiredCachedSrv = PersistentSrvTablesEnabled ? Math.Max(InitialPersistentSrvCapacity, minCachedSrv) : 0;
        int maxCachedSrv = Math.Max(0, _viewHeapLimit - persistentCap - sliceCount * Math.Max(4096, minTransientPerFrame));
        int cachedSrvCap = Math.Min(desiredCachedSrv, maxCachedSrv);
        int maxTransientSlice = (_viewHeapLimit - persistentCap - cachedSrvCap) / sliceCount;
        if (minTransientPerFrame > maxTransientSlice)
            throw new NotSupportedException($"A descriptor table needs {minTransientPerFrame} entries, above the device limit {_viewHeapLimit}.");
        int transientSlice = Math.Min(maxTransientSlice, Math.Max(4096, minTransientPerFrame));
        AllocateGlobalViewHeap(persistentCap, cachedSrvCap, transientSlice, isGrowth: false);
    }

    private void AllocateGlobalViewHeap(int persistentCap, int cachedSrvCap, int transientSlice, bool isGrowth)
    {
        EnsureDescriptorIncrements();
        int sliceCount = TotalViewHeapSlices;
        int totalCapacity = checked(persistentCap + cachedSrvCap + sliceCount * transientSlice);
        if (totalCapacity > _viewHeapLimit)
            throw new NotSupportedException($"Descriptor heap request {totalCapacity} exceeds hardware limit {_viewHeapLimit}.");

        if (persistentCap > 0) EnsureShadowViewCapacity(persistentCap);
        nint next = CreateHeap(0, totalCapacity, visible: true);
        try
        {
            Name(next, "AssetStudio Global CBV/SRV/UAV");
            nuint nextCpu = CpuStart(next);
            ulong nextGpu = GpuStart(next);
            if (_globalViewHeap.PersistentHighWater > 0 && _bindlessShadowViews.Pointer != 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, nuint, nuint, int, void>)V(_device)[24])
                    (_device, checked((uint)_globalViewHeap.PersistentHighWater), nextCpu, _bindlessShadowViews.Cpu, 0);
            }
            if (_globalViewHeap.Pointer != 0 && _computeQueue != 0 && _computeSubmitted > ComputeCompletedValue())
                WaitComputeFenceOnCpu(_computeSubmitted, D3D12CpuWaitReason.BindlessHeapGrowthComputeDrain);
            Retire(_globalViewHeap.Pointer);
            _globalViewHeap.Pointer = next;
            _globalViewHeap.Cpu = nextCpu;
            _globalViewHeap.Gpu = nextGpu;
            _globalViewHeap.PersistentCapacity = persistentCap;
            _globalViewHeap.CachedSrvCapacity = cachedSrvCap;
            _globalViewHeap.TransientSliceCapacity = transientSlice;
            _globalViewHeap.TotalCapacity = totalCapacity;
            _globalViewHeap.Generation++;
            _persistentSrvRanges = cachedSrvCap > 0 ? new FreeRanges(cachedSrvCap) : null;
            _retiredPersistentSrvRanges.Clear();
            ResetAllPersistentSrvTableCaches(_globalViewHeap.Generation);
            foreach (var f in _frames)
            {
                if (f?.Pages is { } p)
                {
                    p.TransientUsed = 0;
                    p.ClearViewCaches(_globalViewHeap.Generation);
                }
            }
            for (int c = 0; c < _computeFrames.Length; c++)
                if (_computeFrames[c] is { } cf) cf.TransientUsed = 0;
            if (isGrowth) DescriptorsInvalidated++;
        }
        catch
        {
            Release(next);
            throw;
        }
    }

    private void EnsureGlobalSamplerHeap(int minDynamicCount = 64)
    {
        if (_globalSamplerHeap.Pointer != 0) return;
        EnsureDescriptorIncrements();
        int requestedPersistent = Math.Max(2, InitialBindlessSamplerCapacity);
        int persistentCap = BindlessEnabled ? Math.Min(requestedPersistent, Math.Max(2, _samplerHeapLimit / 4)) : 0;
        int requiredTotal = checked(persistentCap + Math.Max(64, minDynamicCount));
        if (requiredTotal > _samplerHeapLimit)
            requiredTotal = _samplerHeapLimit;
        if (persistentCap + minDynamicCount > _samplerHeapLimit)
            throw new NotSupportedException($"A sampler table needs {minDynamicCount} entries, above the device limit {_samplerHeapLimit}.");
        int initialCap = Math.Min(_samplerHeapLimit, Math.Max(256, requiredTotal));
        AllocateGlobalSamplerHeap(persistentCap, initialCap, isGrowth: false);
    }

    private void AllocateGlobalSamplerHeap(int persistentCap, int totalCapacity, bool isGrowth)
    {
        EnsureDescriptorIncrements();
        if (totalCapacity > _samplerHeapLimit)
            throw new NotSupportedException($"Sampler heap request {totalCapacity} exceeds hardware limit {_samplerHeapLimit}.");

        if (persistentCap > 0) EnsureShadowSamplerCapacity(persistentCap);
        nint next = CreateHeap(1, totalCapacity, visible: true);
        try
        {
            Name(next, "AssetStudio Global Samplers");
            nuint nextCpu = CpuStart(next);
            ulong nextGpu = GpuStart(next);
            if (_globalSamplerHeap.PersistentHighWater > 0 && _bindlessShadowSamplers.Pointer != 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, nuint, nuint, int, void>)V(_device)[24])
                    (_device, checked((uint)_globalSamplerHeap.PersistentHighWater), nextCpu, _bindlessShadowSamplers.Cpu, 1);
            }
            if (_globalSamplerHeap.Pointer != 0 && _computeQueue != 0 && _computeSubmitted > ComputeCompletedValue())
                WaitComputeFenceOnCpu(_computeSubmitted, D3D12CpuWaitReason.BindlessHeapGrowthComputeDrain);
            Retire(_globalSamplerHeap.Pointer);
            _globalSamplerHeap.Pointer = next;
            _globalSamplerHeap.Cpu = nextCpu;
            _globalSamplerHeap.Gpu = nextGpu;
            _globalSamplerHeap.PersistentCapacity = persistentCap;
            _globalSamplerHeap.Capacity = totalCapacity;
            _globalSamplerHeap.DynamicUsed = 0;
            _globalSamplerHeap.Generation++;
            _globalSamplerTables.Clear();
            if (_globalSamplerEntries.Length < totalCapacity)
                _globalSamplerEntries = new PreviewSamplerDesc[totalCapacity];
            if (isGrowth) DescriptorsInvalidated++;
        }
        catch
        {
            Release(next);
            throw;
        }
    }

    private bool ReserveTransientViews(Frame frame, DescriptorPages pages, int count)
    {
        if (_globalViewHeap.Pointer == 0) EnsureGlobalViewHeap(Math.Max(4096, count));
        if (_globalViewHeap.TransientSliceCapacity - pages.TransientUsed >= count) return false;

        int sliceCount = TotalViewHeapSlices;
        int cachedSrvCap = _globalViewHeap.CachedSrvCapacity;
        int maxSlice = (_viewHeapLimit - _globalViewHeap.PersistentCapacity - cachedSrvCap) / sliceCount;
        if (count > maxSlice && cachedSrvCap > 0)
        {
            int maxCached = Math.Max(0, _viewHeapLimit - _globalViewHeap.PersistentCapacity - sliceCount * count);
            cachedSrvCap = Math.Min(cachedSrvCap, maxCached);
            maxSlice = (_viewHeapLimit - _globalViewHeap.PersistentCapacity - cachedSrvCap) / sliceCount;
        }
        if (count > maxSlice)
            throw new NotSupportedException($"A descriptor table needs {count} entries, above the device limit {_viewHeapLimit}.");

        long desired = Math.Max((long)_globalViewHeap.TransientSliceCapacity * 2, (long)pages.TransientUsed + count);
        int nextSlice = (int)Math.Min(maxSlice, Math.Max(count, desired));
        AllocateGlobalViewHeap(_globalViewHeap.PersistentCapacity, cachedSrvCap, nextSlice, isGrowth: true);
        return true;
    }

    private void ReserveComputeTransientViews(ComputeFrame computeFrame, int count)
    {
        if (_globalViewHeap.Pointer == 0) EnsureGlobalViewHeap(Math.Max(4096, count));
        if (_globalViewHeap.TransientSliceCapacity - computeFrame.TransientUsed >= count) return;

        int sliceCount = TotalViewHeapSlices;
        int cachedSrvCap = _globalViewHeap.CachedSrvCapacity;
        int maxSlice = (_viewHeapLimit - _globalViewHeap.PersistentCapacity - cachedSrvCap) / sliceCount;
        if (count > maxSlice && cachedSrvCap > 0)
        {
            int maxCached = Math.Max(0, _viewHeapLimit - _globalViewHeap.PersistentCapacity - sliceCount * count);
            cachedSrvCap = Math.Min(cachedSrvCap, maxCached);
            maxSlice = (_viewHeapLimit - _globalViewHeap.PersistentCapacity - cachedSrvCap) / sliceCount;
        }
        if (count > maxSlice)
            throw new NotSupportedException($"A compute descriptor table needs {count} entries, above the device limit {_viewHeapLimit}.");

        long desired = Math.Max((long)_globalViewHeap.TransientSliceCapacity * 2, (long)computeFrame.TransientUsed + count);
        int nextSlice = (int)Math.Min(maxSlice, Math.Max(count, desired));
        AllocateGlobalViewHeap(_globalViewHeap.PersistentCapacity, cachedSrvCap, nextSlice, isGrowth: true);
    }

    private void DrainRetiredPersistentSrvRanges()
    {
        if (_retiredPersistentSrvRanges.Count == 0 || _persistentSrvRanges == null) return;
        ulong completed = CompletedValue();
        ulong computeCompleted = _computeFence != 0 ? ComputeCompletedValue() : ulong.MaxValue;
        while (_retiredPersistentSrvRanges.Count > 0)
        {
            var head = _retiredPersistentSrvRanges.Peek();
            if (head.RetiredAtSubmission > completed || head.RetiredAtComputeSubmission > computeCompleted)
                break;
            var retired = _retiredPersistentSrvRanges.Dequeue();
            _persistentSrvRanges.Return(retired.LocalOffset, retired.SlotCount);
            PersistentSrvSlotsUsed = Math.Max(0, PersistentSrvSlotsUsed - retired.SlotCount);
        }
    }

    private bool TryReservePersistentSrvSlots(int count, bool allowHeapGrowth, out int localOffset, out int absoluteSlot)
    {
        localOffset = 0;
        absoluteSlot = 0;
        if (!PersistentSrvTablesEnabled || count <= 0) return false;
        if (_globalViewHeap.Pointer == 0) EnsureGlobalViewHeap(minCachedSrv: count);
        if (_persistentSrvRanges == null) return false;

        if (_persistentSrvRanges.TryRent(count, 1, out long rented))
        {
            localOffset = checked((int)rented);
            absoluteSlot = checked(_globalViewHeap.PersistentCapacity + localOffset);
            PersistentSrvSlotsUsed += count;
            return true;
        }

        DrainRetiredPersistentSrvRanges();
        if (_persistentSrvRanges.TryRent(count, 1, out rented))
        {
            localOffset = checked((int)rented);
            absoluteSlot = checked(_globalViewHeap.PersistentCapacity + localOffset);
            PersistentSrvSlotsUsed += count;
            return true;
        }

        if (!allowHeapGrowth) return false;

        int sliceCount = TotalViewHeapSlices;
        int transientTotal = checked(sliceCount * _globalViewHeap.TransientSliceCapacity);
        int maxCachedSrv = _viewHeapLimit - _globalViewHeap.PersistentCapacity - transientTotal;
        if (maxCachedSrv <= _globalViewHeap.CachedSrvCapacity)
            return false;

        long desired = Math.Max((long)_globalViewHeap.CachedSrvCapacity * 2L, (long)_globalViewHeap.CachedSrvCapacity + count);
        int nextCachedSrv = (int)Math.Min(maxCachedSrv, Math.Max(count, desired));
        if (nextCachedSrv <= _globalViewHeap.CachedSrvCapacity || nextCachedSrv < count)
            return false;

        AllocateGlobalViewHeap(_globalViewHeap.PersistentCapacity, nextCachedSrv, _globalViewHeap.TransientSliceCapacity, isGrowth: true);
        if (_persistentSrvRanges != null && _persistentSrvRanges.TryRent(count, 1, out rented))
        {
            localOffset = checked((int)rented);
            absoluteSlot = checked(_globalViewHeap.PersistentCapacity + localOffset);
            PersistentSrvSlotsUsed += count;
            return true;
        }
        return false;
    }

    private void ReturnUnusedPersistentSrvSlots(int localOffset, int count)
    {
        if (count <= 0 || _persistentSrvRanges == null) return;
        _persistentSrvRanges.Return(localOffset, count);
        PersistentSrvSlotsUsed = Math.Max(0, PersistentSrvSlotsUsed - count);
    }

    private void RetirePersistentSrvSlots(int localOffset, int count)
    {
        if (count <= 0 || _persistentSrvRanges == null) return;
        bool computeInFlight = !_disposed && _computeQueue != 0 && _computeSubmitted > ComputeCompletedValue();
        if (_disposed || (!computeInFlight && _recording == null && _submitted == 0))
        {
            _persistentSrvRanges.Return(localOffset, count);
            PersistentSrvSlotsUsed = Math.Max(0, PersistentSrvSlotsUsed - count);
            return;
        }
        _retiredPersistentSrvRanges.Enqueue(new RetiredPersistentSrvRange(
            localOffset, count, CurrentRetirementFence(), computeInFlight ? _computeSubmitted : 0UL));
    }

    private int TransientRegionBase => checked(_globalViewHeap.PersistentCapacity + _globalViewHeap.CachedSrvCapacity);

    private int FrameTransientBase(Frame frame)
    {
        int frameIndex = frame.SlotIndex;
        if ((uint)frameIndex >= (uint)_frames.Length) frameIndex = _cursor;
        return checked(TransientRegionBase + frameIndex * _globalViewHeap.TransientSliceCapacity);
    }

    private int ComputeFrameTransientBase(int computeCursor) =>
        checked(TransientRegionBase + (_frames.Length + computeCursor) * _globalViewHeap.TransientSliceCapacity);

    private void GrowPersistentBindlessViews()
    {
        int sliceCount = TotalViewHeapSlices;
        int minTransient = Math.Min(_globalViewHeap.TransientSliceCapacity, 1024);
        int maxPersistent = _viewHeapLimit - sliceCount * minTransient;
        if (_globalViewHeap.PersistentCapacity >= maxPersistent)
            throw new NotSupportedException($"Bindless view descriptor heap reached hardware limit {_viewHeapLimit}.");
        int nextPersistent = (int)Math.Min(maxPersistent,
            Math.Max((long)_globalViewHeap.PersistentCapacity * 2, (long)_globalViewHeap.PersistentCapacity + 1));
        int remaining = _viewHeapLimit - nextPersistent;
        int nextCachedSrv = Math.Min(_globalViewHeap.CachedSrvCapacity, Math.Max(0, remaining - sliceCount * minTransient));
        int nextTransient = Math.Min(_globalViewHeap.TransientSliceCapacity, (remaining - nextCachedSrv) / sliceCount);
        AllocateGlobalViewHeap(nextPersistent, nextCachedSrv, nextTransient, isGrowth: true);
        BindlessHeapGrows++;
    }

    private void GrowPersistentBindlessSamplers()
    {
        int maxPersistent = Math.Max(2, _samplerHeapLimit - 64);
        if (_globalSamplerHeap.PersistentCapacity >= maxPersistent)
        {
            if (_globalSamplerHeap.PersistentCapacity >= _samplerHeapLimit)
                throw new NotSupportedException($"Bindless sampler descriptor heap reached hardware limit {_samplerHeapLimit}.");
            maxPersistent = _samplerHeapLimit;
        }
        int nextPersistent = (int)Math.Min(maxPersistent,
            Math.Max((long)_globalSamplerHeap.PersistentCapacity * 2, (long)_globalSamplerHeap.PersistentCapacity + 1));
        int nextTotal = Math.Min(_samplerHeapLimit, Math.Max(_globalSamplerHeap.Capacity, nextPersistent + 64));
        AllocateGlobalSamplerHeap(nextPersistent, nextTotal, isGrowth: true);
        BindlessHeapGrows++;
    }

    private void DrainCompletedBindlessViewSlots()
    {
        if (_retiredBindlessViews.Count == 0) return;
        ulong completed = CompletedValue();
        ulong computeCompleted = _computeFence != 0 ? ComputeCompletedValue() : ulong.MaxValue;
        while (_retiredBindlessViews.Count > 0)
        {
            var head = _retiredBindlessViews.Peek();
            if (head.RetiredAtSubmission > completed || head.RetiredAtComputeSubmission > computeCompleted)
                break;
            _readyBindlessViews.Push(_retiredBindlessViews.Dequeue().Slot);
        }
    }

    private void DrainCompletedBindlessSamplerSlots()
    {
        if (_retiredBindlessSamplers.Count == 0) return;
        ulong completed = CompletedValue();
        ulong computeCompleted = _computeFence != 0 ? ComputeCompletedValue() : ulong.MaxValue;
        while (_retiredBindlessSamplers.Count > 0)
        {
            var head = _retiredBindlessSamplers.Peek();
            if (head.RetiredAtSubmission > completed || head.RetiredAtComputeSubmission > computeCompleted)
                break;
            _readyBindlessSamplers.Push(_retiredBindlessSamplers.Dequeue().Slot);
        }
    }

    private uint AcquireBindlessViewSlot()
    {
        if (!BindlessEnabled)
            throw new NotSupportedException("Direct3D 12 SM 6.6 bindless descriptor heaps are unavailable or disabled.");
        EnsureGlobalViewHeap();
        DrainCompletedBindlessViewSlots();
        if (_readyBindlessViews.TryPop(out uint recycled))
        {
            BindlessSlotReuses++;
            return recycled;
        }
        if (_globalViewHeap.PersistentHighWater >= _globalViewHeap.PersistentCapacity)
            GrowPersistentBindlessViews();
        return checked((uint)_globalViewHeap.PersistentHighWater++);
    }

    private uint AcquireBindlessSamplerSlot()
    {
        if (!BindlessEnabled)
            throw new NotSupportedException("Direct3D 12 SM 6.6 bindless sampler heaps are unavailable or disabled.");
        EnsureGlobalSamplerHeap();
        DrainCompletedBindlessSamplerSlots();
        if (_readyBindlessSamplers.TryPop(out uint recycled))
        {
            BindlessSlotReuses++;
            return recycled;
        }
        if (_globalSamplerHeap.PersistentHighWater >= _globalSamplerHeap.PersistentCapacity)
            GrowPersistentBindlessSamplers();
        return checked((uint)_globalSamplerHeap.PersistentHighWater++);
    }

    private static ReadView BuildBindlessTextureSrv(Resource r, int mipLevel)
    {
        if (r.IsBuffer) throw new InvalidDataException("Expected a texture resource for bindless texture registration.");
        var tex = r.Texture;
        if (mipLevel < -1 || mipLevel >= tex.MipLevels)
            throw new ArgumentOutOfRangeException(nameof(mipLevel), $"Mip {mipLevel} is outside texture mip count {tex.MipLevels}.");
        bool ms = tex.SampleCount > 1;
        int dim = tex.Dimension switch
        {
            ShaderPreviewTextureDimension.Texture2D when ms && tex.ArraySize > 1 => 7,
            ShaderPreviewTextureDimension.Texture2D when ms => 6,
            ShaderPreviewTextureDimension.Texture2D when tex.ArraySize > 1 => 5,
            ShaderPreviewTextureDimension.Texture2D => 4,
            ShaderPreviewTextureDimension.Texture2DArray when ms => 7,
            ShaderPreviewTextureDimension.Texture2DArray => 5,
            ShaderPreviewTextureDimension.Texture3D => 8,
            ShaderPreviewTextureDimension.Cube => 9,
            ShaderPreviewTextureDimension.TextureCubeArray => 10,
            _ => throw new NotSupportedException($"Unsupported bindless texture dimension {tex.Dimension}.")
        };
        if (dim is 9 or 10 && (tex.ArraySize < 6 || tex.ArraySize % 6 != 0))
            throw new InvalidDataException($"Incompatible cubemap array size {tex.ArraySize} for bindless texture registration.");
        var read = new ReadView
        {
            Format = r.Format,
            Dimension = dim,
            Components = 5768
        };
        int level = Math.Max(0, mipLevel);
        if (dim is not (6 or 7))
        {
            read.Mip = level;
            read.Levels = mipLevel < 0 ? tex.MipLevels : 1;
        }
        if (dim == 5) read.SliceCount = Math.Max(1, tex.ArraySize);
        if (dim == 7) read.MultisampleSliceCount = Math.Max(1, tex.ArraySize);
        if (dim == 10) read.SliceCount = Math.Max(1, tex.ArraySize / 6);
        return read;
    }

    private static ReadView BuildBindlessBufferSrv(Resource r)
    {
        if (!r.IsBuffer) throw new InvalidDataException("Expected a buffer resource for bindless buffer registration.");
        var read = new ReadView { Dimension = 1, Components = 5768 };
        if (r.Stride > 0)
        {
            if ((r.Stride & 3) != 0 || r.Stride > 2048 || r.Size % r.Stride != 0)
                throw new InvalidDataException($"Invalid bindless structured buffer stride {r.Stride} for size {r.Size}.");
            read.Stride = r.Stride;
            read.Elements = checked((uint)(r.Size / r.Stride));
        }
        else
        {
            if ((r.Size & 3) != 0)
                throw new InvalidDataException($"Raw bindless buffer size {r.Size} must be 4-byte aligned.");
            read.Format = 39;
            read.Raw = 1;
            read.Elements = checked((uint)(r.Size / 4));
        }
        return read;
    }

    private void WriteBindlessViewSlot(uint slot, nint resourcePtr, ReadView view)
    {
        nuint offset = (nuint)slot * _viewIncrement;
        nuint shadowCpu = _bindlessShadowViews.Cpu + offset;
        nuint visibleCpu = _globalViewHeap.Cpu + offset;
        ((delegate* unmanaged[Stdcall]<nint, nint, ReadView*, nuint, void>)V(_device)[18])(_device, resourcePtr, &view, shadowCpu);
        ((delegate* unmanaged[Stdcall]<nint, uint, nuint, nuint, int, void>)V(_device)[24])(_device, 1, visibleCpu, shadowCpu, 0);
        BindlessDescriptorsWritten++;
    }

    private void WriteBindlessSamplerSlot(uint slot, SamplerState sampler)
    {
        nuint offset = (nuint)slot * _samplerIncrement;
        nuint shadowCpu = _bindlessShadowSamplers.Cpu + offset;
        nuint visibleCpu = _globalSamplerHeap.Cpu + offset;
        ((delegate* unmanaged[Stdcall]<nint, SamplerState*, nuint, void>)V(_device)[22])(_device, &sampler, shadowCpu);
        ((delegate* unmanaged[Stdcall]<nint, uint, nuint, nuint, int, void>)V(_device)[24])(_device, 1, visibleCpu, shadowCpu, 1);
        BindlessDescriptorsWritten++;
    }

    internal BindlessHandle RegisterBindlessTexture(GpuTextureHandle texture, int mipLevel = -1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!BindlessEnabled)
            throw new NotSupportedException("Direct3D 12 SM 6.6 bindless descriptor heaps are unavailable or disabled.");
        if (!texture.IsValid)
        {
            EnsureGlobalViewHeap();
            return new(0u, 1u);
        }
        var r = Get(texture.Id);
        var key = (r.Id, mipLevel);
        if (_bindlessViewSlotByResource.TryGetValue(key, out uint existing))
            return new(existing, _bindlessViewGenerations[existing]);

        var view = BuildBindlessTextureSrv(r, mipLevel);
        uint slot = AcquireBindlessViewSlot();
        WriteBindlessViewSlot(slot, r.Ptr, view);
        _bindlessViewResourceIds[slot] = r.Id;
        _bindlessViewMips[slot] = mipLevel;
        _bindlessViewSlotByResource.Add(key, slot);
        r.IsBindlessRegistered = true;
        if (mipLevel == -1) r.BindlessSlot = slot;
        else (r.ExtraBindlessSlots ??= []).Add(slot);
        QueueBindlessTransition(r);
        return new(slot, _bindlessViewGenerations[slot]);
    }

    internal BindlessHandle RegisterBindlessBuffer(GpuBufferHandle buffer) => RegisterBindlessBufferCore(buffer.Id);
    internal BindlessHandle RegisterBindlessBuffer(GpuComputeBufferHandle buffer) => RegisterBindlessBufferCore(buffer.Id);

    private BindlessHandle RegisterBindlessBufferCore(int id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!BindlessEnabled)
            throw new NotSupportedException("Direct3D 12 SM 6.6 bindless descriptor heaps are unavailable or disabled.");
        if (id == 0)
        {
            EnsureGlobalViewHeap();
            return new(0u, 1u);
        }
        var r = Get(id);
        if (r.Kind == PreviewBufferKind.Constant || r.ArenaFrame != null)
            throw new InvalidDataException("Constant or arena-backed buffers cannot be registered as bindless shader resource buffers.");
        var key = (r.Id, -1);
        if (_bindlessViewSlotByResource.TryGetValue(key, out uint existing))
            return new(existing, _bindlessViewGenerations[existing]);

        var view = BuildBindlessBufferSrv(r);
        uint slot = AcquireBindlessViewSlot();
        WriteBindlessViewSlot(slot, r.Ptr, view);
        _bindlessViewResourceIds[slot] = r.Id;
        _bindlessViewMips[slot] = -1;
        _bindlessViewSlotByResource.Add(key, slot);
        r.IsBindlessRegistered = true;
        r.BindlessSlot = slot;
        if (r.Map == 0) _bindlessDefaultBuffers.Add(r);
        QueueBindlessTransition(r);
        return new(slot, _bindlessViewGenerations[slot]);
    }

    internal BindlessHandle RegisterBindlessSampler(GpuSamplerHandle sampler)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!BindlessEnabled)
            throw new NotSupportedException("Direct3D 12 SM 6.6 bindless sampler heaps are unavailable or disabled.");
        if (!sampler.IsValid)
        {
            EnsureGlobalSamplerHeap();
            return new(0u, 1u);
        }
        if (!_samplerHandles.TryGetValue(sampler.Id, out var record))
            throw new InvalidOperationException($"Invalid or retired D3D12 sampler {sampler.Id}.");
        if (_bindlessSamplerSlotById.TryGetValue(sampler.Id, out uint existing))
            return new(existing, _bindlessSamplerGenerations[existing]);

        uint slot = AcquireBindlessSamplerSlot();
        WriteBindlessSamplerSlot(slot, record.State);
        _bindlessSamplerIds[slot] = sampler.Id;
        _bindlessSamplerSlotById.Add(sampler.Id, slot);
        return new(slot, _bindlessSamplerGenerations[slot]);
    }

    internal bool IsBindlessHandleValid(BindlessHandle handle, bool isSampler = false)
    {
        if (!handle.IsValid) return false;
        if (isSampler)
        {
            return handle.Index < (uint)_bindlessSamplerGenerations.Length &&
                _bindlessSamplerIds[handle.Index] != 0 &&
                _bindlessSamplerGenerations[handle.Index] == handle.Generation;
        }
        return handle.Index < (uint)_bindlessViewGenerations.Length &&
            _bindlessViewResourceIds[handle.Index] != 0 &&
            _bindlessViewGenerations[handle.Index] == handle.Generation;
    }

    internal void ReleaseBindlessHandle(BindlessHandle handle, bool isSampler = false)
    {
        if (!IsBindlessHandleValid(handle, isSampler)) return;
        if (isSampler)
        {
            int samplerId = _bindlessSamplerIds[handle.Index];
            ReleaseSamplerBindlessSlot(samplerId);
            return;
        }
        int resourceId = _bindlessViewResourceIds[handle.Index];
        int mip = _bindlessViewMips[handle.Index];
        RetireBindlessViewSlot(handle.Index, resourceId, mip);
        if (_resources.TryGetValue(resourceId, out var r))
        {
            if (_lastBindlessComputeFence > r.ComputeFence)
                r.ComputeFence = _lastBindlessComputeFence;
            if (mip == -1 && r.BindlessSlot == handle.Index) r.BindlessSlot = 0;
            else r.ExtraBindlessSlots?.Remove(handle.Index);
            if (r.BindlessSlot == 0 && (r.ExtraBindlessSlots == null || r.ExtraBindlessSlots.Count == 0))
            {
                r.IsBindlessRegistered = false;
                if (r.IsBuffer && r.Map == 0) _bindlessDefaultBuffers.Remove(r);
            }
        }
    }

    public uint AllocateGlobalBindlessTextureIndex(GpuTextureHandle texture) =>
        RegisterBindlessTexture(texture).Index;

    public void FreeGlobalBindlessTextureIndex(GpuTextureHandle texture)
    {
        if (!texture.IsValid || !BindlessEnabled) return;
        if (_bindlessViewSlotByResource.TryGetValue((texture.Id, -1), out uint slot))
            ReleaseBindlessHandle(new(slot, _bindlessViewGenerations[slot]), isSampler: false);
    }

    public uint AllocateGlobalBindlessSamplerIndex(GpuSamplerHandle sampler) =>
        RegisterBindlessSampler(sampler).Index;

    public void FreeGlobalBindlessSamplerIndex(GpuSamplerHandle sampler)
    {
        if (!sampler.IsValid || !BindlessEnabled) return;
        ReleaseSamplerBindlessSlot(sampler.Id);
    }

    public uint AllocateGlobalBindlessBufferIndex(GpuBufferHandle buffer) =>
        RegisterBindlessBuffer(buffer).Index;

    public void FreeGlobalBindlessBufferIndex(GpuBufferHandle buffer)
    {
        if (!buffer.IsValid || !BindlessEnabled) return;
        if (_bindlessViewSlotByResource.TryGetValue((buffer.Id, -1), out uint slot))
            ReleaseBindlessHandle(new(slot, _bindlessViewGenerations[slot]), isSampler: false);
    }

    private ulong CurrentRetirementFence() => _recording != null ? checked(_submitted + 1) : _submitted;

    private static uint NextGeneration(uint current)
    {
        uint next = unchecked(current + 1u);
        return next == 0u ? 1u : next;
    }

    private void RetireBindlessViewSlot(uint slot, int resourceId, int mip)
    {
        _bindlessViewSlotByResource.Remove((resourceId, mip));
        _bindlessViewResourceIds[slot] = 0;
        _bindlessViewMips[slot] = -1;
        _bindlessViewGenerations[slot] = NextGeneration(_bindlessViewGenerations[slot]);
        if (_bindlessShadowViews.Pointer != 0)
            WriteNullFallbackSrv(_bindlessShadowViews.Cpu + (nuint)slot * _viewIncrement);
        _retiredBindlessViews.Enqueue(new(slot, CurrentRetirementFence(), _computeSubmitted));
    }

    private void ReleaseResourceBindlessSlots(Resource resource)
    {
        if (_lastBindlessComputeFence > resource.ComputeFence)
            resource.ComputeFence = _lastBindlessComputeFence;
        if (resource.BindlessSlot != 0)
        {
            RetireBindlessViewSlot(resource.BindlessSlot, resource.Id, -1);
            resource.BindlessSlot = 0;
        }
        if (resource.ExtraBindlessSlots is { Count: > 0 } extra)
        {
            for (int i = 0; i < extra.Count; i++)
            {
                uint slot = extra[i];
                RetireBindlessViewSlot(slot, resource.Id, _bindlessViewMips[slot]);
            }
            extra.Clear();
        }
        resource.IsBindlessRegistered = false;
        resource.BindlessTransitionQueued = false;
        if (resource.IsBuffer && resource.Map == 0) _bindlessDefaultBuffers.Remove(resource);
    }

    private void ReleaseSamplerBindlessSlot(int samplerId)
    {
        if (!_bindlessSamplerSlotById.Remove(samplerId, out uint slot)) return;
        _bindlessSamplerIds[slot] = 0;
        _bindlessSamplerGenerations[slot] = NextGeneration(_bindlessSamplerGenerations[slot]);
        if (_bindlessShadowSamplers.Pointer != 0)
            WriteDefaultFallbackSampler(_bindlessShadowSamplers.Cpu + (nuint)slot * _samplerIncrement);
        _retiredBindlessSamplers.Enqueue(new(slot, CurrentRetirementFence(), _computeSubmitted));
    }

    private bool TransitionBindlessResourcesToCommonForAsyncCompute()
    {
        bool transitioned = false;
        foreach (var pair in _bindlessViewSlotByResource)
        {
            if (!_resources.TryGetValue(pair.Key.ResourceId, out var r) || r.Disposed) continue;
            if (r.IsBuffer)
            {
                if (r.Map == 0 && r.State != 0)
                {
                    _ = Current;
                    Transition(r, 0);
                    transitioned = true;
                }
                continue;
            }
            if (HasNonCommonTextureState(r))
            {
                _ = Current;
                Transition(r, 0);
                transitioned = true;
            }
        }
        return transitioned;
    }

    private void QueueBindlessTransition(Resource resource)
    {
        if (!resource.IsBindlessRegistered || resource.Disposed || resource.BindlessTransitionQueued) return;
        if (resource.IsBuffer && resource.Map != 0) return;
        resource.BindlessTransitionQueued = true;
        _bindlessPendingTransitions.Add(resource);
    }

    private bool IsActivePassWriteTarget(Resource resource, PipelineLayout layout, bool compute)
    {
        if (!compute)
        {
            int id = resource.Id;
            if (_pass.ColorTarget.Id == id || _pass.SecondaryColorTarget.Id == id ||
                _pass.DepthTarget.Id == id || _pass.AppendTarget.Id == id)
                return true;
            if (_pass.AdditionalColorTargets is { } extra)
            {
                for (int i = 0; i < extra.Count; i++)
                    if (extra[i].Id == id) return true;
            }
        }
        if (!layout.HasUavs) return false;
        foreach (var table in layout.Tables)
        {
            if (table.Kind != TableKind.Uav) continue;
            foreach (var range in table.Ranges)
            {
                for (int e = 0; e < range.Count; e++)
                {
                    if (ResolveEffectiveBinding(range, range.Slot + e).Id == resource.Id)
                        return true;
                }
            }
        }
        return false;
    }

    private void TransitionBindlessResourcesForUse(PipelineLayout layout, bool compute)
    {
        // Legacy D3D12 buffers decay to COMMON after each submission. Sync active bindless
        // DEFAULT buffers once per submission via implicit promotion so CPU/GPU states stay exact.
        if (_bindlessDefaultBuffers.Count > 0 && _bindlessBuffersSyncedSubmission != _submitted)
        {
            int liveBuffers = 0;
            for (int i = 0; i < _bindlessDefaultBuffers.Count; i++)
            {
                var b = _bindlessDefaultBuffers[i];
                if (b.Disposed || !b.IsBindlessRegistered) continue;
                _bindlessDefaultBuffers[liveBuffers++] = b;
                if (IsActivePassWriteTarget(b, layout, compute))
                {
                    QueueBindlessTransition(b);
                    continue;
                }
                Transition(b, ReadSrvMask, allowImplicitPromotion: true);
            }
            if (liveBuffers < _bindlessDefaultBuffers.Count)
                _bindlessDefaultBuffers.RemoveRange(liveBuffers, _bindlessDefaultBuffers.Count - liveBuffers);
        }

        if (_bindlessPendingTransitions.Count == 0) return;
        int keep = 0;
        for (int i = 0; i < _bindlessPendingTransitions.Count; i++)
        {
            var r = _bindlessPendingTransitions[i];
            if (r.Disposed || !r.IsBindlessRegistered)
            {
                r.BindlessTransitionQueued = false;
                continue;
            }
            if (IsActivePassWriteTarget(r, layout, compute))
            {
                _bindlessPendingTransitions[keep++] = r;
                continue;
            }
            r.BindlessTransitionQueued = false;
            Transition(r, ReadSrvMask, allowImplicitPromotion: r.IsBuffer);
        }
        if (keep < _bindlessPendingTransitions.Count)
            _bindlessPendingTransitions.RemoveRange(keep, _bindlessPendingTransitions.Count - keep);
    }

    private void EnsureDescriptorHeapsBound(nint list, DescriptorPages pages, bool needViews, bool needSamplers)
    {
        if (needViews && _globalViewHeap.Pointer == 0) EnsureGlobalViewHeap();
        if (needSamplers && _globalSamplerHeap.Pointer == 0) EnsureGlobalSamplerHeap();
        nint wantViews = _globalViewHeap.Pointer;
        nint wantSamplers = _globalSamplerHeap.Pointer;
        if (pages.BoundViews == wantViews && pages.BoundSamplers == wantSamplers) return;
        nint* heaps = stackalloc nint[2];
        int count = 0;
        if (wantViews != 0) heaps[count++] = wantViews;
        if (wantSamplers != 0) heaps[count++] = wantSamplers;
        if (count == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, int, nint*, void>)V(list)[28])(list, count, heaps);
        pages.BoundViews = wantViews;
        pages.BoundSamplers = wantSamplers;
        pages.BoundGraphicsRootMask = 0;
        pages.BoundComputeRootMask = 0;
        if (pages.GraphicsRootDirectIndexed)
        {
            pages.GraphicsRoot = 0;
            pages.GraphicsRootDirectIndexed = false;
            pages.HasBoundGraphicsPush = false;
        }
        if (pages.ComputeRootDirectIndexed)
        {
            pages.ComputeRoot = 0;
            pages.ComputeRootDirectIndexed = false;
            pages.HasBoundComputePush = false;
        }
        DescriptorHeapSwitches++;
    }

    private void DisposeBindlessHeaps()
    {
        _bindlessViewSlotByResource.Clear();
        _bindlessSamplerSlotById.Clear();
        _retiredBindlessViews.Clear();
        _readyBindlessViews.Clear();
        _retiredBindlessSamplers.Clear();
        _readyBindlessSamplers.Clear();
        _bindlessPendingTransitions.Clear();
        _bindlessDefaultBuffers.Clear();
        _bindlessBuffersSyncedSubmission = ulong.MaxValue;
        _globalSamplerTables.Clear();
        _globalSamplerEntries = [];
        _retiredPersistentSrvRanges.Clear();
        _persistentSrvRanges = null;
        ResetAllPersistentSrvTableCaches(0UL);
        Release(_globalViewHeap.Pointer);
        Release(_globalSamplerHeap.Pointer);
        Release(_bindlessShadowViews.Pointer);
        Release(_bindlessShadowSamplers.Pointer);
        _globalViewHeap.Pointer = 0;
        _globalViewHeap.CachedSrvCapacity = 0;
        _globalSamplerHeap.Pointer = 0;
        _bindlessShadowViews.Pointer = 0;
        _bindlessShadowSamplers.Pointer = 0;
    }
}
