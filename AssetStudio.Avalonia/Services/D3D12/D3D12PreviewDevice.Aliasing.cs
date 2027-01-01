using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private const int D3D12FeatureTightAlignment = 54;
    private const int D3D12ResourceFlagUseTightAlignment = 0x400;
    private const ulong SmallTexturePlacementAlignment = 4096;

    internal readonly record struct D3D12MemoryAndAliasingStats(
        long PeakTransientVirtualBytes,
        long PeakTransientPhysicalBytes,
        long AliasingSavedBytes,
        int AliasedResourceCount,
        long ActiveHeapBytes,
        long UsedPlacedBytes,
        double FragmentationRatio,
        long AliasingBarriersIssued,
        int EvictedHeapCount,
        bool TightAlignmentSupported,
        bool GpuUploadHeapSupported);

    internal readonly record struct D3D12TransientAliasingPlacement(
        bool IsBuffer,
        int LogicalIndex,
        int HeapFlags,
        long HeapOffsetBytes,
        long SizeBytes,
        int AlignmentBytes,
        int FirstPass,
        int LastPass,
        int PhysicalResourceId,
        int PredecessorResourceId,
        bool RequiresActivationBarrier);

    private readonly record struct TransientAliasingResourceKey(
        nint HeapPtr,
        long HeapOffset,
        int Dimension,
        ulong Alignment,
        ulong Width,
        uint Height,
        ushort DepthOrArray,
        ushort Mips,
        int Format,
        int Samples,
        int Layout,
        int Flags,
        int TargetFormat,
        int SrvFormat,
        int Stride,
        PreviewBufferKind BufferKind,
        bool HasClearValue = false,
        int ClearFormat = 0,
        float ClearR = 0f,
        float ClearG = 0f,
        float ClearB = 0f,
        float ClearA = 0f,
        byte ClearStencil = 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct InfoQueueFilterDesc
    {
        internal uint NumCategories;
        internal int* CategoryList;
        internal uint NumSeverities;
        internal int* SeverityList;
        internal uint NumIds;
        internal int* IdList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InfoQueueFilter
    {
        internal InfoQueueFilterDesc AllowList;
        internal InfoQueueFilterDesc DenyList;
    }

    private sealed class TransientHeapBucket(int flags)
    {
        internal readonly int Flags = flags;
        internal HeapPage? Heap;
        internal long CapacityBytes;
        internal long ActivePeakBytes;
        internal readonly Dictionary<TransientAliasingResourceKey, int> CachedResources = [];
        internal readonly List<(long Start, long End, int PhysicalResourceId)> ActiveOccupants = [];
    }

    private bool _tightAlignmentProbed;
    private bool _tightAlignmentSupported;
    private int _tightAlignmentTier;
    private bool _tightAlignmentPreference = true;
    private bool _transientAliasingEnabled = true;

    private nint _device3;
    private bool _device3Probed;
    private nint _residencyFence;
    private ulong _residencyFenceValue;
    private EventWaitHandle? _residencyEvent;

    private readonly Dictionary<int, TransientHeapBucket> _transientHeapBuckets = [];
    private readonly HashSet<int> _transientAliasedResourceIds = [];
    private readonly HashSet<int> _uninitializedTransientRtDsvIds = [];
    private long _peakTransientVirtualBytes;
    private long _peakTransientPhysicalBytes;
    private int _aliasedResourceCount;

    private void ApplyAliasingPolicy(bool tightAlignmentPreference, bool transientAliasingEnabled)
    {
        _tightAlignmentPreference = tightAlignmentPreference;
        _transientAliasingEnabled = transientAliasingEnabled;
    }

    internal int TightAlignmentTier
    {
        get { EnsureTightAlignmentProbed(); return _tightAlignmentTier; }
    }

    internal bool TightAlignmentSupported
    {
        get { EnsureTightAlignmentProbed(); return _tightAlignmentSupported; }
    }

    internal bool TightAlignmentEnabled
    {
        get
        {
            EnsureTightAlignmentProbed();
            return _tightAlignmentSupported && _tightAlignmentPreference;
        }
    }

    internal bool TransientAliasingEnabled => _transientAliasingEnabled;

    internal bool GpuUploadHeapSupported => Hardware.GpuUpload == true && !IsSoftware;
    internal bool GpuUploadHeapPolicyActive => UseGpuUploadHeap && GpuUploadHeapSupported;
    internal bool SupportsEnqueueMakeResident => EnsureDevice3() != 0;
    internal int EvictedHeapCount { get; private set; }
    internal long ResidencyEvictions { get; private set; }
    internal long ResidencyMakeResidentCalls { get; private set; }
    internal long ResidencyAsyncMakeResidentCalls { get; private set; }
    internal long PeakTransientVirtualBytes => _peakTransientVirtualBytes;
    internal long PeakTransientPhysicalBytes => _peakTransientPhysicalBytes;
    internal long AliasingSavedBytes => Math.Max(0L, _peakTransientVirtualBytes - _peakTransientPhysicalBytes);
    internal int AliasedResourceCount => _aliasedResourceCount;

    private void DecrementEvictedHeapCount()
    {
        if (EvictedHeapCount > 0) EvictedHeapCount--;
    }

    private bool PushProbeInfoQueueFilter()
    {
        nint queue = _messages;
        if (queue == 0) return false;
        int* severities = stackalloc int[] { 0, 1, 2, 3, 4 };
        InfoQueueFilter filter = new()
        {
            DenyList = new InfoQueueFilterDesc
            {
                NumSeverities = 5,
                SeverityList = severities
            }
        };
        int hr = ((delegate* unmanaged[Stdcall]<nint, InfoQueueFilter*, int>)V(queue)[17])(queue, &filter);
        return hr >= 0;
    }

    private void PopProbeInfoQueueFilter(bool pushed)
    {
        if (!pushed) return;
        nint queue = _messages;
        if (queue != 0) ((delegate* unmanaged[Stdcall]<nint, void>)V(queue)[18])(queue);
    }

    private void EnsureTightAlignmentProbed()
    {
        if (_tightAlignmentProbed || _device == 0) return;
        _tightAlignmentProbed = true;
        bool filtered = PushProbeInfoQueueFilter();
        try
        {
            int tier = 0;
            int hr = Feature(D3D12FeatureTightAlignment, &tier, sizeof(int));
            if (hr < 0 || tier <= 0)
            {
                _tightAlignmentTier = 0;
                _tightAlignmentSupported = false;
                return;
            }

            ResourceDesc probe = BufferDesc(256);
            probe.Flags |= D3D12ResourceFlagUseTightAlignment;
            long* info = stackalloc long[2];
            ((delegate* unmanaged[Stdcall]<nint, long*, uint, uint, ResourceDesc*, long*>)V(_device)[25])
                (_device, info, 0, 1, &probe);
            if (info[0] > 0 && info[1] > 0 && info[1] < DefaultHeapAlignment && (info[1] & (info[1] - 1)) == 0)
            {
                _tightAlignmentTier = tier;
                _tightAlignmentSupported = true;
            }
            else
            {
                _tightAlignmentTier = 0;
                _tightAlignmentSupported = false;
            }
        }
        finally { PopProbeInfoQueueFilter(filtered); }
    }

    internal (long SizeBytes, int Alignment, ResourceDesc AdjustedDesc) QueryResourceAllocationInfo(
        ResourceDesc desc, bool allowTightAlignment = true, int minAlignment = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int enforcedMinAlignment = Math.Max(1, minAlignment);
        long* info = stackalloc long[2];

        if (allowTightAlignment && TightAlignmentEnabled && desc.Dimension == 1 &&
            (desc.Flags & D3D12ResourceFlagUseTightAlignment) == 0)
        {
            ResourceDesc tight = desc;
            tight.Flags |= D3D12ResourceFlagUseTightAlignment;
            bool filtered = PushProbeInfoQueueFilter();
            try
            {
                ((delegate* unmanaged[Stdcall]<nint, long*, uint, uint, ResourceDesc*, long*>)V(_device)[25])
                    (_device, info, 0, 1, &tight);
            }
            finally { PopProbeInfoQueueFilter(filtered); }

            if (info[0] > 0 && info[1] > 0 && info[1] <= int.MaxValue && (info[1] & (info[1] - 1)) == 0)
            {
                int effectiveAlign = Math.Max((int)info[1], enforcedMinAlignment);
                long effectiveSize = Align(info[0], effectiveAlign);
                return (effectiveSize, effectiveAlign, tight);
            }
        }

        ResourceDesc standard = desc;
        ((delegate* unmanaged[Stdcall]<nint, long*, uint, uint, ResourceDesc*, long*>)V(_device)[25])
            (_device, info, 0, 1, &standard);
        long defaultSize = info[0];
        long defaultAlign = info[1];

        if (allowTightAlignment && standard.Dimension == 3 && standard.Samples == 1 && standard.Flags == 0 &&
            standard.Layout == 0 && standard.Alignment == 0 && standard.DepthOrArray == 1 && standard.Mips == 1 &&
            defaultSize == DefaultHeapAlignment)
        {
            ResourceDesc small = standard;
            small.Alignment = SmallTexturePlacementAlignment;
            bool filtered = PushProbeInfoQueueFilter();
            try
            {
                ((delegate* unmanaged[Stdcall]<nint, long*, uint, uint, ResourceDesc*, long*>)V(_device)[25])
                    (_device, info, 0, 1, &small);
            }
            finally { PopProbeInfoQueueFilter(filtered); }

            if (info[0] > 0 && info[0] <= DefaultHeapAlignment && info[1] == (long)SmallTexturePlacementAlignment)
            {
                int effectiveAlign = Math.Max((int)SmallTexturePlacementAlignment, enforcedMinAlignment);
                long effectiveSize = Align(info[0], effectiveAlign);
                return (effectiveSize, effectiveAlign, small);
            }
        }

        if (defaultSize <= 0 || defaultAlign <= 0 || defaultAlign > int.MaxValue)
            return (0, 0, standard);
        int finalAlign = Math.Max((int)defaultAlign, enforcedMinAlignment);
        return (Align(defaultSize, finalAlign), finalAlign, standard);
    }

    // Write-combined GPU_UPLOAD (ReBAR) memory requires strictly sequential CPU writes without CPU readbacks.
    internal int SelectDynamicUploadHeapType(long bytes, bool highFrequency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        if (!UseGpuUploadHeap || !GpuUploadHeapSupported || Hardware.Uma) return 2;
        if (!highFrequency) return 2;
        var budget = QueryCachedMemoryBudget();
        long localLimit = LocalLimit(budget);
        if (localLimit > 0)
        {
            if (OverBudget(budget.LocalUsageBytes, localLimit)) return 2;
            long headroom = localLimit - budget.LocalUsageBytes;
            if (bytes > headroom) return 2;
        }
        return 5;
    }

    private nint EnsureDevice3()
    {
        if (_device3Probed || _device == 0) return _device3;
        _device3Probed = true;
        Guid iid = new("81dadc15-2bad-4392-93c5-101345c4aa98");
        nint device3 = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(_device)[0])(_device, &iid, &device3);
        if (hr >= 0 && device3 != 0) _device3 = device3;
        return _device3;
    }

    private nint EnsureResidencyFence()
    {
        if (_residencyFence != 0) return _residencyFence;
        Guid fenceId = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
        nint fence = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, ulong, int, Guid*, nint*, int>)V(_device)[36])
            (_device, 0, 0, &fenceId, &fence), "CreateFence(Residency)");
        Name(fence, "AssetStudio Residency");
        _residencyFence = fence;
        _residencyEvent ??= new EventWaitHandle(false, EventResetMode.AutoReset);
        return fence;
    }

    private void ReleaseResidencyInterfaces()
    {
        Release(_residencyFence);
        _residencyFence = 0;
        _residencyFenceValue = 0;
        _residencyEvent?.Dispose();
        _residencyEvent = null;
        Release(_device3);
        _device3 = 0;
        _device3Probed = false;
    }

    private bool HasInFlightCopyOrComputeWork()
    {
        if (_copyRecording != null || (_copyFence != 0 && CopyCompletedValue() < _copySubmitted))
            return true;
        if (_computeFence != 0 && ComputeCompletedValue() < _computeSubmitted)
            return true;
        return false;
    }

    private bool IsHeapInFlightOrActive(HeapPage page, ulong completed)
    {
        if (HasInFlightCopyOrComputeWork()) return true;
        if (page.IsTransient)
        {
            if (_recording != null && page.ActiveRangesSubmission == _submitted) return true;
            return page.LastUsedSubmission > completed;
        }
        // Non-transient resources may be referenced by any active recording or uncompleted submission.
        if (_recording != null || completed < _submitted) return true;
        return page.LastUsedSubmission > completed;
    }

    internal int EvictColdHeaps(ulong minIdleSubmissions = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost || _heaps.Count == 0) return 0;
        PollDeferredDestructions();
        ulong completed = CompletedValue();

        List<HeapPage>? candidates = null;
        for (int i = 0; i < _heaps.Count; ++i)
        {
            var page = _heaps[i];
            if (page.IsEvicted || page.ActiveResources == 0) continue;
            if (IsHeapInFlightOrActive(page, completed)) continue;
            if (minIdleSubmissions > 0 && (completed < page.LastUsedSubmission || completed - page.LastUsedSubmission < minIdleSubmissions))
                continue;
            (candidates ??= []).Add(page);
        }

        if (candidates == null || candidates.Count == 0) return 0;
        return EvictHeapBatch(candidates);
    }

    internal int EvictIdleTransientHeaps()
    {
        if (_disposed || _lost || _heaps.Count == 0) return 0;
        ulong completed = CompletedValue();
        List<HeapPage>? candidates = null;
        for (int i = 0; i < _heaps.Count; ++i)
        {
            var page = _heaps[i];
            if (!page.IsTransient || page.IsEvicted) continue;
            if (IsHeapInFlightOrActive(page, completed)) continue;
            (candidates ??= []).Add(page);
        }
        if (candidates == null || candidates.Count == 0) return 0;
        return EvictHeapBatch(candidates);
    }

    internal bool EvictHeapForResource(GpuTextureHandle handle) => EvictHeapForResourceId(handle.Id);
    internal bool EvictHeapForResource(GpuBufferHandle handle) => EvictHeapForResourceId(handle.Id);

    private bool EvictHeapForResourceId(int id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) return false;
        var resource = Get(id);
        if (resource.Placement is not { } placed) return false;
        var page = placed.Page;
        if (page.IsEvicted) return true;
        ulong completed = CompletedValue();
        if (IsHeapInFlightOrActive(page, completed)) return false;
        return EvictHeapBatch([page]) > 0;
    }

    private int EvictHeapBatch(List<HeapPage> pages)
    {
        Span<nint> stackBuffer = pages.Count <= 32 ? stackalloc nint[pages.Count] : default;
        nint[]? heapBuffer = pages.Count > 32 ? new nint[pages.Count] : null;
        Span<nint> span = heapBuffer != null ? heapBuffer.AsSpan() : stackBuffer;
        for (int i = 0; i < pages.Count; ++i) span[i] = pages[i].Ptr;
        fixed (nint* target = span)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)V(_device)[35])
                (_device, checked((uint)pages.Count), target);
            Check(hr, "ID3D12Device.Evict");
        }

        for (int i = 0; i < pages.Count; ++i)
        {
            pages[i].IsEvicted = true;
            EvictedHeapCount++;
            ResidencyEvictions++;
        }
        return pages.Count;
    }

    internal bool MakeResourceResident(GpuTextureHandle handle, bool preferAsync = true) =>
        MakeResourceResidentById(handle.Id, preferAsync);

    internal bool MakeResourceResident(GpuBufferHandle handle, bool preferAsync = true) =>
        MakeResourceResidentById(handle.Id, preferAsync);

    private bool MakeResourceResidentById(int id, bool preferAsync)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        var resource = Get(id);
        if (resource.Placement is not { } placed) return false;
        return EnsureHeapResident(placed.Page, preferAsync);
    }

    internal int EnsureAllHeapsResident(bool preferAsync = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        List<HeapPage>? evicted = null;
        for (int i = 0; i < _heaps.Count; ++i)
        {
            if (_heaps[i].IsEvicted) (evicted ??= []).Add(_heaps[i]);
        }
        if (evicted == null || evicted.Count == 0) return 0;
        MakeHeapBatchResident(evicted, preferAsync);
        return evicted.Count;
    }

    private bool EnsureHeapResident(HeapPage page, bool preferAsync)
    {
        if (!page.IsEvicted) return false;
        MakeHeapBatchResident([page], preferAsync);
        return true;
    }

    private void MakeHeapBatchResident(List<HeapPage> pages, bool preferAsync)
    {
        Span<nint> stackBuffer = pages.Count <= 32 ? stackalloc nint[pages.Count] : default;
        nint[]? heapBuffer = pages.Count > 32 ? new nint[pages.Count] : null;
        Span<nint> span = heapBuffer != null ? heapBuffer.AsSpan() : stackBuffer;
        for (int i = 0; i < pages.Count; ++i) span[i] = pages[i].Ptr;
        fixed (nint* target = span)
        {
            bool madeResidentAsync = false;
            if (preferAsync)
            {
                nint device3 = EnsureDevice3();
                if (device3 != 0)
                {
                    nint fence = EnsureResidencyFence();
                    ulong signalValue = checked(++_residencyFenceValue);
                    int hr = ((delegate* unmanaged[Stdcall]<nint, int, uint, nint*, nint, ulong, int>)V(device3)[50])
                        (device3, 0, checked((uint)pages.Count), target, fence, signalValue);
                    if (hr == unchecked((int)0x8007000e))
                    {
                        _ = TrimUnusedMemory(GpuMemoryTrimLevel.Aggressive);
                        hr = ((delegate* unmanaged[Stdcall]<nint, int, uint, nint*, nint, ulong, int>)V(device3)[50])
                            (device3, 0, checked((uint)pages.Count), target, fence, signalValue);
                    }
                    if (hr >= 0)
                    {
                        // Queue a GPU-side wait so DIRECT work cannot touch pages before residency completes.
                        Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_queue)[15])
                            (_queue, fence, signalValue), "CommandQueue.Wait(Residency)");
                        ulong observed = ((delegate* unmanaged[Stdcall]<nint, ulong>)V(fence)[8])(fence);
                        if (observed == ulong.MaxValue)
                        {
                            int reason = ((delegate* unmanaged[Stdcall]<nint, int>)V(_device)[37])(_device);
                            RecordCpuWaitEvent(D3D12CpuWaitQueue.Residency, D3D12CpuWaitReason.ResidencyMakeResident,
                                signalValue, observed, observed, 0.0, Stopwatch.GetTimestamp(), deviceRemoved: true);
                            var err = new COMException(
                                "D3D12 device removed during residency fence check.",
                                reason < 0 ? reason : unchecked((int)0x887A0005));
                            InvalidateQueue(err);
                            throw err;
                        }
                        if (observed < signalValue)
                        {
                            long waitStart = Stopwatch.GetTimestamp();
                            var ev = _residencyEvent!;
                            Check(((delegate* unmanaged[Stdcall]<nint, ulong, nint, int>)V(fence)[9])
                                (fence, signalValue, ev.SafeWaitHandle.DangerousGetHandle()), "Residency.SetEventOnCompletion");
                            ev.WaitOne();
                            ulong afterWait = ((delegate* unmanaged[Stdcall]<nint, ulong>)V(fence)[8])(fence);
                            double elapsedMs = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
                            bool removed = afterWait == ulong.MaxValue;
                            RecordCpuWaitEvent(D3D12CpuWaitQueue.Residency, D3D12CpuWaitReason.ResidencyMakeResident,
                                signalValue, observed, removed ? observed : afterWait, elapsedMs, waitStart, deviceRemoved: removed);
                            if (ActiveProfiler != null) ActiveProfiler.WaitMilliseconds += elapsedMs;
                            if (removed)
                            {
                                int reason = ((delegate* unmanaged[Stdcall]<nint, int>)V(_device)[37])(_device);
                                var err = new COMException(
                                    "D3D12 device removed during residency fence wait.",
                                    reason < 0 ? reason : unchecked((int)0x887A0005));
                                InvalidateQueue(err);
                                throw err;
                            }
                            if (afterWait < signalValue)
                            {
                                var err = new InvalidOperationException("D3D12 residency fence completion was not observed.");
                                InvalidateQueue(err);
                                throw err;
                            }
                        }
                        madeResidentAsync = true;
                        ResidencyAsyncMakeResidentCalls++;
                    }
                }
            }

            if (!madeResidentAsync)
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)V(_device)[34])
                    (_device, checked((uint)pages.Count), target);
                if (hr == unchecked((int)0x8007000e))
                {
                    _ = TrimUnusedMemory(GpuMemoryTrimLevel.Aggressive);
                    hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)V(_device)[34])
                        (_device, checked((uint)pages.Count), target);
                }
                Check(hr, "ID3D12Device.MakeResident");
            }
        }

        for (int i = 0; i < pages.Count; ++i)
        {
            pages[i].IsEvicted = false;
            DecrementEvictedHeapCount();
        }
        ResidencyMakeResidentCalls++;
    }

    internal GpuTextureHandle CreatePlacedTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default)
    {
        if (desc.SampleCount > 1 && !initialData.IsEmpty)
            throw new ArgumentException("Multisampled textures cannot be initialized with an upload.");
        ResourceDesc info = DescribeNormalizedTexture(desc, out var effectiveDesc, out int target, out int srv, out _);
        var r = new Resource
        {
            Texture = effectiveDesc,
            Desc = info,
            Format = srv,
            TargetFormat = target,
            Mutable = effectiveDesc.Mutable,
            Size = PreviewMemoryMetrics.EstimateTextureBytes(effectiveDesc)
        };
        _beforeOperation?.Invoke(Operation.CreateTexture);
        r.Ptr = Allocate(r);
        try
        {
            if (!initialData.IsEmpty)
            {
                UploadTexture(r, 0, initialData, 0, 0);
            }
            return new(Register(r));
        }
        catch { Destroy(r); throw; }
    }

    internal bool IsResourcePlaced(GpuTextureHandle handle) => Get(handle.Id).Placement.HasValue;
    internal bool IsResourcePlaced(GpuBufferHandle handle) => Get(handle.Id).Placement.HasValue;
    internal bool IsResourcePlaced(GpuComputeBufferHandle handle) => Get(handle.Id).Placement.HasValue;

    internal (nint HeapPtr, long Offset, long Size) GetResourcePlacementInfo(int resourceId)
    {
        var r = Get(resourceId);
        return r.Placement is { } p ? (p.Page.Ptr, p.Offset, p.Size) : default;
    }

    private void EmitDiscardResource(nint ptr)
    {
        FlushQueuedBarriers();
        nint commands = List;
        ((delegate* unmanaged[Stdcall]<nint, nint, void*, void>)V(commands)[51])(commands, ptr, null);
    }

    private void EmitEnhancedDiscardTexture(nint ptr, int targetState = 0)
    {
        // Use SyncBefore = All with AccessBefore = NoAccess + LayoutBefore = Undefined + DISCARD
        // so both newly created and previously accessed cached textures satisfy Enhanced Barrier validation.
        var discard = new EnhancedUsage(EnhancedSync.All, EnhancedAccess.NoAccess, EnhancedLayout.Undefined);
        var barrier = TextureTransition(ptr, discard, EnhancedState(targetState, false), -1);
        barrier.Flags = 1; // D3D12_TEXTURE_BARRIER_FLAG_DISCARD
        QueueEnhancedTexture(barrier);
    }

    private void EmitLegacyAliasingBarrier(nint beforePtr, nint afterPtr)
    {
        FlushQueuedBarriers();
        Barrier alias = new() { Type = 1, Resource = beforePtr, AliasAfter = afterPtr };
        nint commands = List;
        ((delegate* unmanaged[Stdcall]<nint, int, Barrier*, void>)V(commands)[26])(commands, 1, &alias);
        AliasingBarriersIssued++;
    }

    private void EmitEnhancedAliasingActivation(nint afterPtr, bool isBuffer, bool overlapsActiveSubmission, int targetState = 0)
    {
        if (overlapsActiveSubmission)
        {
            FlushQueuedBarriers();
            var global = new EnhancedScope
            {
                SyncBefore = EnhancedSync.All,
                SyncAfter = EnhancedSync.All,
                AccessBefore = EnhancedAccess.Common,
                AccessAfter = EnhancedAccess.Common
            };
            EmitEnhanced(0, &global, 1);
            AliasingBarriersIssued++;
        }
        if (!isBuffer)
        {
            EmitEnhancedDiscardTexture(afterPtr, targetState);
            if (!overlapsActiveSubmission) AliasingBarriersIssued++;
        }
    }

    internal void InitializeTransientTextureIfNeeded(int resourceId)
    {
        if (!_uninitializedTransientRtDsvIds.Remove(resourceId)) return;
        if (!_resources.TryGetValue(resourceId, out var resource) || resource.IsBuffer) return;
        if ((resource.Desc.Flags & 3) == 0) return;
        int discardState = (resource.Desc.Flags & 1) != 0 ? 4 : 16;
        if (EnhancedBarriersEnabled)
        {
            ActivateEnhancedPlacement(resource.Ptr, isBuffer: false, targetState: discardState);
            EmitDiscardResource(resource.Ptr);
            resource.State = discardState;
            resource.Substates = null;
            resource.SubUavDirty = null;
            resource.UavDirty = false;
        }
        else
        {
            Transition(resource, discardState);
            EmitDiscardResource(resource.Ptr);
        }
    }

    internal void EmitTransientAliasingActivation(int beforeResourceId, int afterResourceId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (beforeResourceId == afterResourceId && beforeResourceId > 0) return;
        var after = Get(afterResourceId);
        nint beforePtr = beforeResourceId > 0 && _resources.TryGetValue(beforeResourceId, out var before)
            ? before.Ptr
            : 0;
        if (beforePtr == after.Ptr) return;
        _uninitializedTransientRtDsvIds.Remove(afterResourceId);
        if (EnhancedBarriersEnabled)
        {
            bool isRtOrDsv = !after.IsBuffer && (after.Desc.Flags & 3) != 0;
            int targetState = isRtOrDsv ? ((after.Desc.Flags & 1) != 0 ? 4 : 16) : 0;
            EmitEnhancedAliasingActivation(after.Ptr, after.IsBuffer, overlapsActiveSubmission: true, targetState: targetState);
            if (!after.IsBuffer)
            {
                if (isRtOrDsv) EmitDiscardResource(after.Ptr);
                after.State = targetState;
                after.Substates = null;
                after.SubUavDirty = null;
                after.UavDirty = false;
            }
            else
            {
                after.State = 0;
                after.PendingPromotedState = 0;
                after.UavDirty = false;
            }
        }
        else
        {
            EmitLegacyAliasingBarrier(beforePtr, after.Ptr);
            if (!after.IsBuffer && (after.Desc.Flags & 3) != 0)
            {
                int discardState = (after.Desc.Flags & 1) != 0 ? 4 : 16;
                Transition(after, discardState);
                EmitDiscardResource(after.Ptr);
            }
        }

        ulong targetSubmission = checked(_submitted + 1);
        if (after.Placement is { } placed)
        {
            if (targetSubmission > placed.Page.LastUsedSubmission)
                placed.Page.LastUsedSubmission = targetSubmission;
            placed.Page.ActiveRangesSubmission = _submitted;
        }
        foreach (var bucket in _transientHeapBuckets.Values)
        {
            if (bucket.Heap == null) continue;
            if (targetSubmission > bucket.Heap.LastUsedSubmission)
                bucket.Heap.LastUsedSubmission = targetSubmission;
            bucket.Heap.ActiveRangesSubmission = _submitted;
        }
    }

    internal (long SizeBytes, int Alignment, int HeapFlags, ResourceDesc Desc, int TargetFormat, int SrvFormat, PreviewTextureDesc EffectiveDesc)
        QueryTransientTextureLayout(in RenderGraphTextureDesc desc)
    {
        PreviewTextureDesc preview = desc.ToPreviewDesc();
        ResourceDesc raw = DescribeNormalizedTexture(preview, out var effective, out int target, out int srv, out _);
        var (bytes, align, adjusted) = QueryResourceAllocationInfo(raw, allowTightAlignment: true);
        if (bytes <= 0 || align <= 0)
            throw new InvalidOperationException("D3D12 rejected the transient texture allocation layout.");
        int flags = ResolveHeapFlags(in adjusted);
        return (bytes, align, flags, adjusted, target, srv, effective);
    }

    internal (long SizeBytes, int Alignment, int HeapFlags, ResourceDesc Desc, long LogicalBytes, int Stride, PreviewBufferKind Kind)
        QueryTransientBufferLayout(in RenderGraphBufferDesc desc)
    {
        int elemCount = Math.Max(1, desc.ElementCount);
        int elemStride = desc.Kind == Scene3DGraphBufferKind.IndirectArgs
            ? Math.Max(20, desc.ElementStride)
            : Math.Max(4, desc.ElementStride);
        long totalBytes = checked((long)elemCount * elemStride);
        bool uav = desc.Kind is Scene3DGraphBufferKind.ComputeStructured or Scene3DGraphBufferKind.IndirectArgs or Scene3DGraphBufferKind.AppendConsume;
        ResourceDesc raw = BufferDesc(totalBytes, uav);
        var (bytes, align, adjusted) = QueryResourceAllocationInfo(raw, allowTightAlignment: true);
        if (bytes <= 0 || align <= 0)
            throw new InvalidOperationException("D3D12 rejected the transient buffer allocation layout.");
        int flags = ResolveHeapFlags(in adjusted);
        return (bytes, align, flags, adjusted, totalBytes, elemStride, PreviewBufferKind.StructuredShaderResource);
    }

    internal static bool QueryOverlappingDifferentOccupants(
        List<(long Start, long End, int PhysicalResourceId)> occupants,
        long start,
        long end,
        int physicalResourceId,
        out int singlePriorId)
    {
        singlePriorId = 0;
        int distinctCount = 0;
        int foundId = 0;
        for (int i = 0; i < occupants.Count; i++)
        {
            var prior = occupants[i];
            if (prior.PhysicalResourceId == physicalResourceId) continue;
            if (start < prior.End && prior.Start < end)
            {
                if (foundId == 0)
                {
                    foundId = prior.PhysicalResourceId;
                    distinctCount = 1;
                }
                else if (foundId != prior.PhysicalResourceId)
                {
                    distinctCount++;
                }
            }
        }
        if (distinctCount == 0) return false;
        singlePriorId = distinctCount == 1 ? foundId : 0;
        return true;
    }

    internal static void UpdateOccupancyIntervals(
        List<(long Start, long End, int PhysicalResourceId)> occupants,
        long start,
        long end,
        int physicalResourceId)
    {
        for (int i = occupants.Count - 1; i >= 0; i--)
        {
            var occ = occupants[i];
            if (occ.End <= start || occ.Start >= end) continue;
            if (occ.Start >= start && occ.End <= end)
            {
                occupants.RemoveAt(i);
            }
            else if (occ.Start < start && occ.End > end)
            {
                occupants[i] = (occ.Start, start, occ.PhysicalResourceId);
                occupants.Add((end, occ.End, occ.PhysicalResourceId));
            }
            else if (occ.Start < start)
            {
                occupants[i] = (occ.Start, start, occ.PhysicalResourceId);
            }
            else
            {
                occupants[i] = (end, occ.End, occ.PhysicalResourceId);
            }
        }
        occupants.Add((start, end, physicalResourceId));
    }

    internal void CopyTransientBucketOccupants(
        int heapFlags,
        List<(long Start, long End, int PhysicalResourceId)> destination)
    {
        destination.Clear();
        if (!_transientHeapBuckets.TryGetValue(heapFlags, out var bucket) || bucket.ActiveOccupants.Count == 0)
            return;
        destination.AddRange(bucket.ActiveOccupants);
    }

    internal void RecordTransientBucketOccupant(int heapFlags, long start, long end, int physicalResourceId)
    {
        if (!_transientHeapBuckets.TryGetValue(heapFlags, out var bucket)) return;
        UpdateOccupancyIntervals(bucket.ActiveOccupants, start, end, physicalResourceId);
    }

    private TransientHeapBucket EnsureTransientHeapBucket(int flags, long requiredBytes)
    {
        long alignedRequired = Align(Math.Max(requiredBytes, DefaultHeapAlignment), (int)DefaultHeapAlignment);
        if (!_transientHeapBuckets.TryGetValue(flags, out var bucket))
        {
            bucket = new TransientHeapBucket(flags);
            _transientHeapBuckets.Add(flags, bucket);
        }

        ulong targetSubmission = checked(_submitted + 1);
        if (bucket.Heap != null && bucket.CapacityBytes >= alignedRequired)
        {
            if (bucket.Heap.IsEvicted) EnsureHeapResident(bucket.Heap, preferAsync: true);
            if (targetSubmission > bucket.Heap.LastUsedSubmission)
                bucket.Heap.LastUsedSubmission = targetSubmission;
            bucket.Heap.ActiveRangesSubmission = _submitted;
            bucket.ActivePeakBytes = requiredBytes;
            return bucket;
        }

        ReleaseTransientBucketResources(bucket);
        if (bucket.Heap != null)
        {
            var oldHeap = bucket.Heap;
            bucket.Heap = null;
            bucket.CapacityBytes = 0;
            _heaps.Remove(oldHeap);
            if (oldHeap.IsEvicted) DecrementEvictedHeapCount();
            Retire(oldHeap.Ptr);
        }

        nint pointer = CreateDefaultHeap(alignedRequired, flags);
        if (pointer == 0)
            throw new GpuMemoryAllocationException(
                $"Failed to allocate D3D12 transient aliasing heap of {alignedRequired} bytes.",
                GpuAllocationFailureKind.OutOfDeviceMemory, BackendName, alignedRequired, unchecked((int)0x8007000e));
        var page = new HeapPage(pointer, flags, new FreeRanges(alignedRequired), isTransient: true);
        page.LastUsedSubmission = targetSubmission;
        page.ActiveRangesSubmission = _submitted;
        _heaps.Add(page);
        bucket.Heap = page;
        bucket.CapacityBytes = alignedRequired;
        bucket.ActivePeakBytes = requiredBytes;
        return bucket;
    }

    internal int AcquireAliasedTransientTexture(
        int heapFlags,
        long bucketPeakBytes,
        long heapOffset,
        in ResourceDesc resourceDesc,
        in PreviewTextureDesc effectiveDesc,
        int targetFormat,
        int srvFormat,
        GpuMemoryCategory category)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var bucket = EnsureTransientHeapBucket(heapFlags, bucketPeakBytes);
        var heap = bucket.Heap!;
        bool hasClearValue = TryBuildOptimizedClearValue(in resourceDesc, in effectiveDesc, targetFormat, out var clearValue);
        var key = new TransientAliasingResourceKey(
            heap.Ptr,
            heapOffset,
            resourceDesc.Dimension,
            resourceDesc.Alignment,
            resourceDesc.Width,
            resourceDesc.Height,
            resourceDesc.DepthOrArray,
            resourceDesc.Mips,
            resourceDesc.Format,
            resourceDesc.Samples,
            resourceDesc.Layout,
            resourceDesc.Flags,
            targetFormat,
            srvFormat,
            0,
            default,
            hasClearValue,
            hasClearValue ? clearValue.Format : 0,
            hasClearValue ? clearValue.R : 0f,
            hasClearValue ? clearValue.G : 0f,
            hasClearValue ? clearValue.B : 0f,
            hasClearValue ? clearValue.A : 0f,
            hasClearValue ? clearValue.Stencil : (byte)0);

        if (bucket.CachedResources.TryGetValue(key, out int existingId) && _resources.TryGetValue(existingId, out var existing))
        {
            if (existing.Category != category) Tag(existing, category, buffer: false);
            return existingId;
        }

        nint ptr = 0;
        ResourceDesc desc = resourceDesc;
        Guid iid = new("696442be-a72e-4059-bc79-5b5c98040fad");
        ClearValue* clearPtr = hasClearValue ? &clearValue : null;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, long, ResourceDesc*, int, void*, Guid*, nint*, int>)V(_device)[29])
            (_device, heap.Ptr, heapOffset, &desc, 0, clearPtr, &iid, &ptr), "CreatePlacedResource(TransientTexture)");

        int id = 0;
        try
        {
            var resource = new Resource
            {
                Ptr = ptr,
                Texture = effectiveDesc,
                Desc = desc,
                Format = srvFormat,
                TargetFormat = targetFormat,
                Mutable = effectiveDesc.Mutable,
                Size = PreviewMemoryMetrics.EstimateTextureBytes(effectiveDesc)
            };
            id = Register(resource);
            Tag(resource, category, buffer: false);
            heap.ActiveResources++;
            bucket.CachedResources[key] = id;
            _transientAliasedResourceIds.Add(id);
            if ((desc.Flags & 3) != 0) _uninitializedTransientRtDsvIds.Add(id);
            return id;
        }
        catch
        {
            if (id != 0 && _resources.ContainsKey(id)) Remove(id);
            else Release(ptr);
            throw;
        }
    }

    internal int AcquireAliasedTransientBuffer(
        int heapFlags,
        long bucketPeakBytes,
        long heapOffset,
        in ResourceDesc resourceDesc,
        long logicalBytes,
        int stride,
        PreviewBufferKind kind,
        GpuMemoryCategory category)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var bucket = EnsureTransientHeapBucket(heapFlags, bucketPeakBytes);
        var heap = bucket.Heap!;
        var key = new TransientAliasingResourceKey(
            heap.Ptr,
            heapOffset,
            resourceDesc.Dimension,
            resourceDesc.Alignment,
            resourceDesc.Width,
            resourceDesc.Height,
            resourceDesc.DepthOrArray,
            resourceDesc.Mips,
            resourceDesc.Format,
            resourceDesc.Samples,
            resourceDesc.Layout,
            resourceDesc.Flags,
            0,
            0,
            stride,
            kind);

        if (bucket.CachedResources.TryGetValue(key, out int existingId) && _resources.TryGetValue(existingId, out var existing))
        {
            if (existing.Category != category) Tag(existing, category, buffer: true);
            return existingId;
        }

        nint ptr = 0;
        ResourceDesc desc = resourceDesc;
        Guid iid = new("696442be-a72e-4059-bc79-5b5c98040fad");
        Check(((delegate* unmanaged[Stdcall]<nint, nint, long, ResourceDesc*, int, void*, Guid*, nint*, int>)V(_device)[29])
            (_device, heap.Ptr, heapOffset, &desc, 0, null, &iid, &ptr), "CreatePlacedResource(TransientBuffer)");

        int id = 0;
        try
        {
            var resource = new Resource
            {
                Ptr = ptr,
                Address = AddressOf(ptr),
                Desc = desc,
                Size = logicalBytes,
                Stride = stride,
                Kind = kind,
                Mutable = true,
                StateSubmission = _submitted
            };
            id = Register(resource);
            Tag(resource, category, buffer: true);
            heap.ActiveResources++;
            bucket.CachedResources[key] = id;
            _transientAliasedResourceIds.Add(id);
            return id;
        }
        catch
        {
            if (id != 0 && _resources.ContainsKey(id)) Remove(id);
            else Release(ptr);
            throw;
        }
    }

    internal void RecordTransientAliasingFrameMetrics(long virtualBytes, long physicalBytes, int aliasedResourceCount)
    {
        if (virtualBytes > _peakTransientVirtualBytes) _peakTransientVirtualBytes = virtualBytes;
        if (physicalBytes > _peakTransientPhysicalBytes) _peakTransientPhysicalBytes = physicalBytes;
        _aliasedResourceCount = Math.Max(_aliasedResourceCount, aliasedResourceCount);
    }

    internal void ReleaseTransientAliasingCache()
    {
        if (_disposed) return;
        foreach (var bucket in _transientHeapBuckets.Values)
        {
            ReleaseTransientBucketResources(bucket);
            if (bucket.Heap != null)
            {
                var heap = bucket.Heap;
                bucket.Heap = null;
                bucket.CapacityBytes = 0;
                _heaps.Remove(heap);
                if (heap.IsEvicted) DecrementEvictedHeapCount();
                Retire(heap.Ptr);
            }
        }
        _transientHeapBuckets.Clear();
    }

    private bool IsTransientAliasedResource(int id) => _transientAliasedResourceIds.Contains(id);

    private long QueryTransientHeapUsedBytes(HeapPage page)
    {
        foreach (var bucket in _transientHeapBuckets.Values)
        {
            if (ReferenceEquals(bucket.Heap, page))
                return Math.Min(page.Ranges.Capacity, Math.Max(0L, bucket.ActivePeakBytes));
        }
        return 0L;
    }

    private void OnTransientHeapReclaimed(HeapPage page)
    {
        foreach (var bucket in _transientHeapBuckets.Values)
        {
            if (!ReferenceEquals(bucket.Heap, page)) continue;
            bucket.Heap = null;
            bucket.CapacityBytes = 0;
            bucket.ActivePeakBytes = 0;
            bucket.ActiveOccupants.Clear();
            break;
        }
    }

    private void ReleaseTransientBucketResources(TransientHeapBucket bucket)
    {
        bucket.ActiveOccupants.Clear();
        if (bucket.CachedResources.Count == 0) return;
        foreach (int id in bucket.CachedResources.Values)
        {
            _transientAliasedResourceIds.Remove(id);
            _uninitializedTransientRtDsvIds.Remove(id);
            if (_resources.ContainsKey(id)) Remove(id);
        }
        bucket.CachedResources.Clear();
        bucket.ActivePeakBytes = 0;
        if (bucket.Heap != null) bucket.Heap.ActiveResources = 0;
    }

    private void ReleaseTransientAliasingState()
    {
        foreach (var bucket in _transientHeapBuckets.Values)
        {
            bucket.CachedResources.Clear();
            bucket.ActiveOccupants.Clear();
            bucket.Heap = null;
            bucket.CapacityBytes = 0;
            bucket.ActivePeakBytes = 0;
        }
        _transientHeapBuckets.Clear();
        _transientAliasedResourceIds.Clear();
        _uninitializedTransientRtDsvIds.Clear();
    }

    internal D3D12MemoryAndAliasingStats CaptureMemoryAndAliasingStats()
    {
        long activeHeapBytes = 0;
        long usedPlacedBytes = 0;
        long freeHeapBytes = 0;
        long largestFree = 0;
        foreach (var page in _heaps)
        {
            activeHeapBytes += page.Ranges.Capacity;
            if (page.IsTransient)
            {
                long used = QueryTransientHeapUsedBytes(page);
                usedPlacedBytes += used;
                long transientFree = Math.Max(0L, page.Ranges.Capacity - used);
                freeHeapBytes += transientFree;
                largestFree = Math.Max(largestFree, transientFree);
                continue;
            }
            usedPlacedBytes += page.Ranges.Used;
            freeHeapBytes += page.Ranges.Available;
            largestFree = Math.Max(largestFree, page.Ranges.Largest);
        }

        double fragmentation = freeHeapBytes <= 0
            ? 0.0
            : Math.Clamp(1.0 - (double)largestFree / freeHeapBytes, 0.0, 1.0);

        return new D3D12MemoryAndAliasingStats(
            PeakTransientVirtualBytes: _peakTransientVirtualBytes,
            PeakTransientPhysicalBytes: _peakTransientPhysicalBytes,
            AliasingSavedBytes: Math.Max(0L, _peakTransientVirtualBytes - _peakTransientPhysicalBytes),
            AliasedResourceCount: _aliasedResourceCount,
            ActiveHeapBytes: activeHeapBytes,
            UsedPlacedBytes: usedPlacedBytes,
            FragmentationRatio: fragmentation,
            AliasingBarriersIssued: AliasingBarriersIssued,
            EvictedHeapCount: EvictedHeapCount,
            TightAlignmentSupported: TightAlignmentSupported,
            GpuUploadHeapSupported: GpuUploadHeapSupported);
    }
}
