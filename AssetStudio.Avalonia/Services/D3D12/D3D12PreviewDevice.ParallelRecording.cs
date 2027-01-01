using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    internal const int ParallelRecordingMinDraws = 64;

    internal sealed class ParallelWorkerLane
    {
        internal nint Allocator, Commands;
        internal bool Closed = true;
        internal int DescriptorSliceBase;
        internal int DescriptorSliceCapacity;
        internal int DescriptorSliceUsed;
        internal nint UploadPtr;
        internal nint UploadMap;
        internal long UploadCapacity;
        internal long UploadOffset;
    }

    private readonly record struct ParallelRootArg(int RootIndex, byte Kind, ulong Value);

    private readonly record struct ParallelDeferredCbvTable(int Offset, int Count, int AbsSlot);

    private struct ParallelTrackedResource
    {
        internal Resource Resource;
        internal int State;
        internal int Pending;
        internal int SubOffset;
        internal int SubLength;
        internal ulong CapturedStateEpoch;
    }

    internal readonly struct ParallelDrawPacket
    {
        internal nint RootSignature { get; init; }
        internal nint PipelineState { get; init; }
        internal int Topology { get; init; }
        internal byte StencilRef { get; init; }
        internal bool Indexed { get; init; }
        internal int Count { get; init; }
        internal int InstanceCount { get; init; }
        internal int StartIndex { get; init; }
        internal int BaseVertex { get; init; }
        internal int StartInstance { get; init; }
        internal int VertexStreamOffset { get; init; }
        internal int VertexStreamCount { get; init; }
        internal ulong IndexAddress { get; init; }
        internal uint IndexBytes { get; init; }
        internal int IndexFormat { get; init; }
        internal int RootArgOffset { get; init; }
        internal int RootArgCount { get; init; }
        internal int DeferredCbvCount { get; init; }
        internal int PushConstantRootIndex { get; init; }
        internal int PushConstantOffset { get; init; }
        internal int PushConstantDwords { get; init; }
        internal ulong ViewHeapGeneration { get; init; }
        internal ulong SamplerHeapGeneration { get; init; }
        internal ulong CaptureSubmission { get; init; }
    }

    private sealed class ResolvedPassHeader
    {
        internal readonly ulong[] ColorHandles = new ulong[8];
        internal int ColorCount;
        internal ulong DepthHandle;
        internal float ViewportX, ViewportY, ViewportWidth, ViewportHeight;
        internal int ScissorLeft, ScissorTop, ScissorRight, ScissorBottom;
        internal nint ViewHeap, SamplerHeap;
        internal int Topology;
        internal byte StencilRef;
        internal nint RootSignature, PipelineState;
        internal readonly BufferView[] VertexStreams = new BufferView[32];
        internal int VertexStreamCount;
        internal ulong IndexAddress;
        internal uint IndexBytes;
        internal int IndexFormat;
        internal int PushConstantRootIndex, PushConstantDwords;
        internal readonly uint[] PushConstants = new uint[64];
        internal int RootCbvCount;
        internal int[] RootCbvIndices = new int[16];
        internal ulong[] RootCbvAddresses = new ulong[16];
        internal int RootSrvCount;
        internal int[] RootSrvIndices = new int[16];
        internal ulong[] RootSrvAddresses = new ulong[16];
        internal int TableCount;
        internal int[] TableRootIndices = new int[16];
        internal ulong[] TableHandles = new ulong[16];
        internal byte[] TableArgKinds = new byte[16];
        internal int DeferredCbvCount;

        internal void EnsureRootCbvCapacity(int count)
        {
            if (RootCbvIndices.Length >= count) return;
            int next = RootCbvIndices.Length;
            while (next < count) next = checked(next * 2);
            RootCbvIndices = new int[next];
            RootCbvAddresses = new ulong[next];
        }

        internal void EnsureRootSrvCapacity(int count)
        {
            if (RootSrvIndices.Length >= count) return;
            int next = RootSrvIndices.Length;
            while (next < count) next = checked(next * 2);
            RootSrvIndices = new int[next];
            RootSrvAddresses = new ulong[next];
        }

        internal void EnsureTableCapacity(int count)
        {
            if (TableRootIndices.Length >= count) return;
            int next = TableRootIndices.Length;
            while (next < count) next = checked(next * 2);
            TableRootIndices = new int[next];
            TableHandles = new ulong[next];
            TableArgKinds = new byte[next];
        }
    }

    private readonly ResolvedPassHeader _parallelPassHeader = new();
    private ParallelDrawPacket[] _parallelPacketScratch = [];
    private BufferView[] _parallelVbStreams = [];
    private int _parallelVbStreamCount;
    private uint[] _parallelPushDwords = [];
    private int _parallelPushDwordCount;
    private ParallelRootArg[] _parallelRootArgs = [];
    private int _parallelRootArgCount;
    private ConstantView[] _parallelDeferredCbvs = [];
    private int _parallelDeferredCbvCount;
    private ParallelDeferredCbvTable[] _parallelDeferredCbvTables = [];
    private int _parallelDeferredCbvTableCount;
    private int[] _parallelSubstateScratch = [];
    private int _parallelSubstateCount;
    private readonly Dictionary<int, ParallelTrackedResource> _parallelCapturedResourceStates = [];
    private ulong _parallelCaptureSubmission = ulong.MaxValue;
    private ulong _parallelCapturePassTargetEpoch;
    private (int X, int Y, int Width, int Height) _parallelCaptureViewport;
    private int _parallelCapturedPacketCount;
    private long _parallelCaptureStartTicks;
    private bool _parallelCaptureActive;
    private int _framePeakParallelWorkers;

    internal bool ParallelRecordingEnabled { get; private set; }
    internal long ParallelRecordPasses { get; private set; }
    internal long ParallelCommandListsSubmitted { get; private set; }
    internal long ParallelDrawPacketsRecorded { get; private set; }
    internal long ParallelWorkerDescriptorsCreated { get; private set; }
    internal long ParallelActiveWorkerSum { get; private set; }
    internal int LastParallelActiveWorkers { get; private set; }
    internal int PeakParallelActiveWorkersInSubmission => _framePeakParallelWorkers;
    internal double ParallelCaptureMilliseconds { get; private set; }
    internal double ParallelRecordMilliseconds { get; private set; }
    internal double ParallelJoinMilliseconds { get; private set; }
    internal int? TestMaxTransientViewsPerParallelBatchOverride { get; set; }

    internal int MaxTransientViewsPerParallelBatch
    {
        get
        {
            int persistentCap = _globalViewHeap.Pointer != 0
                ? _globalViewHeap.PersistentCapacity
                : (BindlessEnabled ? Math.Min(Math.Max(2, InitialBindlessViewCapacity), Math.Max(2, _viewHeapLimit / 4)) : 0);
            int cachedSrvCap = _globalViewHeap.Pointer != 0
                ? _globalViewHeap.CachedSrvCapacity
                : (PersistentSrvTablesEnabled ? InitialPersistentSrvCapacity : 0);
            int maxSlice = Math.Max(0, (_viewHeapLimit - persistentCap - cachedSrvCap) / TotalViewHeapSlices);
            int used = _recording?.Pages?.TransientUsed ?? 0;
            int hardwareBudget = Math.Max(0, maxSlice - used);
            if (TestMaxTransientViewsPerParallelBatchOverride is { } testCap)
                return Math.Min(hardwareBudget, Math.Max(0, testCap));
            return hardwareBudget;
        }
    }

    internal bool HasParallelCaptureHeadroomForViews(int viewsNeeded)
    {
        if (!_parallelCaptureActive || viewsNeeded <= 0) return true;
        if (_globalViewHeap.Pointer == 0) return false;
        int used = Current.Pages?.TransientUsed ?? 0;
        return used + viewsNeeded <= _globalViewHeap.TransientSliceCapacity;
    }

    internal bool HasParallelCaptureHeadroomForSamplers(int samplersNeeded)
    {
        if (!_parallelCaptureActive || samplersNeeded <= 0) return true;
        if (_globalSamplerHeap.Pointer == 0) return false;
        int available = _globalSamplerHeap.Capacity - (_globalSamplerHeap.PersistentCapacity + _globalSamplerHeap.DynamicUsed);
        return samplersNeeded <= available;
    }

    internal int ComputeAdaptiveWorkerCount(int workItemCount, int requestedWorkers = 0)
    {
        if (!ParallelRecordingEnabled || workItemCount <= 1) return 1;
        int available = Math.Max(1, GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.GpuBound,
            WorkloadPriority.High,
            requestedWorkers > 0 ? Math.Min(workItemCount, requestedWorkers) : workItemCount));
        if (requestedWorkers > 0)
            return Math.Clamp(requestedWorkers, 1, Math.Min(workItemCount, Math.Max(1, available)));
        // Bypass parallel fan-out when per-worker work is too small to amortize command-list setup.
        const int minWorkItemsPerWorker = ParallelRecordingMinDraws / 2;
        if (workItemCount < ParallelRecordingMinDraws) return 1;
        int costPlanned = workItemCount / minWorkItemsPerWorker;
        return Math.Clamp(costPlanned, 1, Math.Min(workItemCount, available));
    }

    private void EnsureParallelWorkerLanes(Frame frame, int laneStart, int workerCount)
    {
        Guid allocatorId = new("6102dee4-af59-4b09-b999-b44d73f09b24");
        Guid listId = new("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");

        int requiredLanes = checked(laneStart + workerCount);
        while (frame.ParallelLanes.Count < requiredLanes)
        {
            int idx = frame.ParallelLanes.Count;
            nint allocator = 0, commands = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)V(_device)[9])
                (_device, 0, &allocatorId, &allocator), "CreateCommandAllocator(Parallel)");
            try
            {
                Check(((delegate* unmanaged[Stdcall]<nint, uint, int, nint, nint, Guid*, nint*, int>)V(_device)[12])
                    (_device, 0, 0, allocator, 0, &listId, &commands), "CreateCommandList(Parallel)");
                Name(commands, $"AssetStudio DIRECT Worker {idx}");
                Check(((delegate* unmanaged[Stdcall]<nint, int>)V(commands)[9])(commands), "CommandList.Close(ParallelInit)");
                frame.ParallelLanes.Add(new ParallelWorkerLane { Allocator = allocator, Commands = commands, Closed = true });
            }
            catch
            {
                Release(commands);
                Release(allocator);
                throw;
            }
        }

        for (int i = 0; i < workerCount; i++)
        {
            var lane = frame.ParallelLanes[laneStart + i];
            lane.DescriptorSliceBase = 0;
            lane.DescriptorSliceCapacity = 0;
            lane.DescriptorSliceUsed = 0;
            lane.UploadOffset = 0;
        }
    }

    private void ReleaseParallelLanes(Frame frame)
    {
        for (int i = 0; i < frame.ParallelLanes.Count; i++)
        {
            var lane = frame.ParallelLanes[i];
            if (!lane.Closed && lane.Commands != 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, int>)V(lane.Commands)[9])(lane.Commands);
                lane.Closed = true;
            }
            Release(lane.Commands);
            Release(lane.Allocator);
            if (lane.UploadPtr != 0)
            {
                Release(lane.UploadPtr);
                _stagingBytes -= lane.UploadCapacity;
                _mappedBytes -= lane.UploadCapacity;
            }
        }
        frame.ParallelLanes.Clear();
    }

    private void EnsureGlobalSamplerHeapCapacityForCapture(int estimatedSamplers)
    {
        if (_globalSamplerHeap.Pointer == 0)
        {
            int requestedPersistent = Math.Max(2, InitialBindlessSamplerCapacity);
            int persistentCap = BindlessEnabled ? Math.Min(requestedPersistent, Math.Max(2, _samplerHeapLimit / 4)) : 0;
            int maxDynamicInitial = Math.Max(0, _samplerHeapLimit - persistentCap);
            int targetInitial = Math.Min(Math.Max(64, estimatedSamplers), maxDynamicInitial);
            EnsureGlobalSamplerHeap(targetInitial);
            return;
        }
        int maxDynamic = Math.Max(0, _samplerHeapLimit - _globalSamplerHeap.PersistentCapacity);
        int targetNeeded = Math.Min(Math.Max(0, estimatedSamplers), maxDynamic);
        int available = _globalSamplerHeap.Capacity - (_globalSamplerHeap.PersistentCapacity + _globalSamplerHeap.DynamicUsed);
        if (available >= targetNeeded) return;
        int nextCap = _globalSamplerHeap.Capacity < _samplerHeapLimit
            ? (int)Math.Min(_samplerHeapLimit, Math.Max((long)_globalSamplerHeap.Capacity * 2L,
                (long)_globalSamplerHeap.PersistentCapacity + _globalSamplerHeap.DynamicUsed + targetNeeded))
            : _samplerHeapLimit;
        AllocateGlobalSamplerHeap(_globalSamplerHeap.PersistentCapacity, nextCap, isGrowth: true);
    }

    private void ResetParallelCaptureBatch()
    {
        _parallelVbStreamCount = 0;
        _parallelPushDwordCount = 0;
        _parallelRootArgCount = 0;
        _parallelDeferredCbvCount = 0;
        _parallelDeferredCbvTableCount = 0;
        _parallelSubstateCount = 0;
        _parallelCapturedPacketCount = 0;
        _parallelCapturedResourceStates.Clear();
        _parallelCaptureSubmission = _submitted;
        _parallelCapturePassTargetEpoch = _passTargetIdEpoch;
        _parallelCaptureViewport = (_pass.ViewportX, _pass.ViewportY, _pass.ViewportWidth, _pass.ViewportHeight);
        _parallelCaptureActive = true;
    }

    internal void BeginParallelPacketCapture(int estimatedPacketCount, int estimatedViewsPerPacket = 8, int estimatedSamplers = 64)
    {
        _parallelCaptureStartTicks = Stopwatch.GetTimestamp();
        var frame = Current;
        var pages = frame.Pages ??= new();
        int estViews = estimatedPacketCount > 0 && estimatedViewsPerPacket > 0
            ? checked(estimatedPacketCount * estimatedViewsPerPacket)
            : 0;
        if (estViews > 0)
            ReserveTransientViews(frame, pages, estViews);
        EnsureGlobalSamplerHeapCapacityForCapture(Math.Max(16, estimatedSamplers));
        ResetParallelCaptureBatch();
    }

    internal void AbortParallelPacketCapture()
    {
        if (!_parallelCaptureActive) return;
        DiscardPendingPromotions();
        _parallelCaptureActive = false;
        _parallelCaptureStartTicks = 0;
        _parallelCapturedPacketCount = 0;
        _parallelVbStreamCount = 0;
        _parallelPushDwordCount = 0;
        _parallelRootArgCount = 0;
        _parallelDeferredCbvCount = 0;
        _parallelDeferredCbvTableCount = 0;
        _parallelSubstateCount = 0;
        _parallelCapturedResourceStates.Clear();
    }

    private static void EnsureBackingCapacity<T>(ref T[] buffer, int needed, int initialCapacity)
    {
        if (buffer.Length >= needed) return;
        int next = buffer.Length == 0 ? Math.Max(initialCapacity, needed) : buffer.Length;
        while (next < needed) next = checked(next * 2);
        Array.Resize(ref buffer, next);
    }

    private static bool AreStatesCompatible(int prevState, int curState, int prevPending, int curPending)
    {
        if (prevState == curState && prevPending == curPending) return true;
        if (prevState == 0 && curState == 0 &&
            (prevPending & ~ReadSrvMask) == 0 && (curPending & ~ReadSrvMask) == 0)
            return true;
        return (prevState & ~ReadSrvMask) == 0 && (curState & ~ReadSrvMask) == 0 &&
            (curState & prevState) == prevState &&
            (prevPending & ~ReadSrvMask) == 0 && (curPending & ~ReadSrvMask) == 0;
    }

    private static bool AreSubstatesCompatible(ReadOnlySpan<int> prevSubs, int prevScalar, int[]? curSubs, int curScalar)
    {
        if (prevSubs.IsEmpty && curSubs == null) return true;
        if (curSubs == null) return false;
        for (int i = 0; i < curSubs.Length; i++)
        {
            int ps = i < prevSubs.Length ? prevSubs[i] : prevScalar;
            if (!AreStatesCompatible(ps, curSubs[i], 0, 0)) return false;
        }
        return true;
    }

    private void TrackParallelResourceState(Resource resource)
    {
        if (resource.IsBuffer && resource.Map != 0) return;
        ulong epoch = _stateEpoch;
        if (_parallelCapturedResourceStates.TryGetValue(resource.Id, out var prev))
        {
            if (prev.CapturedStateEpoch == epoch && prev.Pending == resource.PendingPromotedState)
                return;

            int curState = resource.State;
            int curPending = resource.PendingPromotedState;
            int[]? curSubs = resource.Substates;
            bool compatible = curSubs == null && prev.SubLength == 0
                ? AreStatesCompatible(prev.State, curState, prev.Pending, curPending)
                : AreSubstatesCompatible(
                    prev.SubLength > 0 ? _parallelSubstateScratch.AsSpan(prev.SubOffset, prev.SubLength) : ReadOnlySpan<int>.Empty,
                    prev.State, curSubs, curState);
            if (!compatible)
                throw new InvalidOperationException(
                    $"Cross-packet resource state conflict on D3D12 resource {resource.Id} during parallel packet capture.");

            int subOffset = prev.SubOffset;
            int subLen = curSubs?.Length ?? 0;
            if (subLen > 0)
            {
                if (subLen != prev.SubLength)
                {
                    subOffset = _parallelSubstateCount;
                    EnsureBackingCapacity(ref _parallelSubstateScratch, subOffset + subLen, 64);
                    _parallelSubstateCount = subOffset + subLen;
                }
                curSubs.AsSpan().CopyTo(_parallelSubstateScratch.AsSpan(subOffset, subLen));
            }
            _parallelCapturedResourceStates[resource.Id] = new ParallelTrackedResource
            {
                Resource = resource,
                State = curState,
                Pending = curPending,
                SubOffset = subOffset,
                SubLength = subLen,
                CapturedStateEpoch = epoch
            };
            return;
        }

        int newSubLen = resource.Substates?.Length ?? 0;
        int newSubOffset = 0;
        if (newSubLen > 0)
        {
            newSubOffset = _parallelSubstateCount;
            EnsureBackingCapacity(ref _parallelSubstateScratch, newSubOffset + newSubLen, 64);
            resource.Substates.AsSpan().CopyTo(_parallelSubstateScratch.AsSpan(newSubOffset, newSubLen));
            _parallelSubstateCount = newSubOffset + newSubLen;
        }
        _parallelCapturedResourceStates[resource.Id] = new ParallelTrackedResource
        {
            Resource = resource,
            State = resource.State,
            Pending = resource.PendingPromotedState,
            SubOffset = newSubOffset,
            SubLength = newSubLen,
            CapturedStateEpoch = epoch
        };
    }

    private void VerifyNoCrossPacketStateConflicts()
    {
        foreach (var pair in _parallelCapturedResourceStates)
        {
            var entry = pair.Value;
            var r = entry.Resource;
            if (r.Disposed) continue;
            bool ok = r.Substates == null && entry.SubLength == 0
                ? AreStatesCompatible(entry.State, r.State, entry.Pending, r.PendingPromotedState)
                : AreSubstatesCompatible(
                    entry.SubLength > 0 ? _parallelSubstateScratch.AsSpan(entry.SubOffset, entry.SubLength) : ReadOnlySpan<int>.Empty,
                    entry.State, r.Substates, r.State);
            if (!ok)
                throw new InvalidOperationException(
                    $"Cross-packet resource state conflict on D3D12 resource {r.Id} during parallel packet capture; submit or flush before changing access states.");
        }
    }

    private void CapturePassRenderTargetHeader(ResolvedPassHeader header)
    {
        header.ColorCount = 0;
        header.DepthHandle = 0UL;
        header.RootSignature = 0;
        header.PipelineState = 0;
        header.VertexStreamCount = 0;
        header.IndexAddress = 0UL;
        header.IndexBytes = 0u;
        header.IndexFormat = 0;
        header.PushConstantRootIndex = -1;
        header.PushConstantDwords = 0;
        header.RootCbvCount = 0;
        header.RootSrvCount = 0;
        header.TableCount = 0;
        header.DeferredCbvCount = 0;

        var p = _pass;
        Span<GpuTextureHandle> colorSlots = stackalloc GpuTextureHandle[8];
        int colorCount = ResolvePassColorTargets(in p, colorSlots);
        header.ColorCount = colorCount;
        for (int i = 0; i < colorCount; i++)
        {
            var handle = colorSlots[i];
            header.ColorHandles[i] = handle.IsValid
                ? (ulong)Target(Get(handle.Id), p.RenderTargetArraySlice, p.RenderTargetMipSlice)
                : (ulong)NullTarget();
        }
        header.DepthHandle = p.DepthTarget.IsValid
            ? (ulong)Target(Get(p.DepthTarget.Id), p.RenderTargetArraySlice)
            : 0UL;
        header.ViewportX = p.ViewportX;
        header.ViewportY = p.ViewportY;
        header.ViewportWidth = p.ViewportWidth;
        header.ViewportHeight = p.ViewportHeight;
        header.ScissorLeft = p.ViewportX;
        header.ScissorTop = p.ViewportY;
        header.ScissorRight = checked(p.ViewportX + p.ViewportWidth);
        header.ScissorBottom = checked(p.ViewportY + p.ViewportHeight);
        header.StencilRef = p.StencilReference;
        header.Topology = _topology switch
        {
            PreviewPrimitiveTopology.TriangleList => 4,
            PreviewPrimitiveTopology.TrianglePatchList => 35,
            PreviewPrimitiveTopology.PointList => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(_topology))
        };
        header.ViewHeap = _globalViewHeap.Pointer;
        header.SamplerHeap = _globalSamplerHeap.Pointer;
    }

    private void CaptureCurrentPassHeader(
        Frame frame,
        DescriptorPages pages,
        ResolvedPassHeader header,
        bool validateIndexed,
        int startIndex,
        int indexCount,
        bool trackForParallelBatch)
    {
        CapturePassRenderTargetHeader(header);

        var program = CurrentGraphics();
        var attachments = _passAttachmentValid ? _passAttachmentKey : (_passAttachmentKey = ResolveAttachments());
        _passAttachmentValid = true;
        var state = ResolveGraphicsPso(program, attachments);
        var layout = program.Layout;
        bool hasUavs = _pass.AppendTarget.IsValid || layout.HasUavs;
        if (trackForParallelBatch && hasUavs)
            throw new InvalidOperationException("Graphics pipelines with UAV or append outputs are not supported in multi-packet parallel capture.");
        _hasActiveGraphicsUavs = hasUavs;

        header.RootSignature = layout.Signature;
        header.PipelineState = state.Pointer;
        header.PushConstantRootIndex = layout.PushConstantRootIndex;
        header.PushConstantDwords = layout.PushConstantDwords;
        if (layout.PushConstantRootIndex >= 0 && layout.PushConstantDwords > 0)
        {
            for (int d = 0; d < layout.PushConstantDwords; d++)
                header.PushConstants[d] = _pushConstantData[d];
        }

        int mask = program.Streams;
        if (mask != 0)
        {
            if (_streamCount < 32 && ((uint)mask >> _streamCount) != 0)
                throw new InvalidOperationException("Missing D3D12 vertex stream.");
            header.VertexStreamCount = _streamCount;
            for (int i = 0; i < _streamCount; i++)
            {
                if ((mask & (1 << i)) == 0)
                {
                    header.VertexStreams[i] = default;
                    continue;
                }
                var binding = _streams[i];
                var r = Get(binding.Buffer.Id);
                if (r.Kind != PreviewBufferKind.Vertex || binding.Offset < 0 || binding.Offset >= r.Size || binding.Stride < 0)
                    throw new ArgumentException("Invalid D3D12 vertex stream.");
                Transition(r, 1, allowImplicitPromotion: true);
                if (trackForParallelBatch) TrackParallelResourceState(r);
                header.VertexStreams[i] = new BufferView
                {
                    Address = r.Address + (uint)binding.Offset,
                    Bytes = checked((uint)(r.Size - binding.Offset)),
                    StrideOrFormat = binding.Stride
                };
            }
        }

        if (validateIndexed || _indices.IsValid)
        {
            if (validateIndexed && !_indices.IsValid)
                throw new InvalidOperationException("Missing D3D12 index buffer for indexed draw.");
            if (_indices.IsValid)
            {
                var ir = Get(_indices.Id);
                int elemSize = ir.Kind switch
                {
                    PreviewBufferKind.Index16 => 2,
                    PreviewBufferKind.Index => 4,
                    _ => throw new ArgumentException("Expected an index buffer.")
                };
                if (validateIndexed && (startIndex < 0 || indexCount < 0 || _indexOffset % elemSize != 0 ||
                    ((long)startIndex + indexCount) * elemSize + _indexOffset > ir.Size))
                    throw new ArgumentOutOfRangeException(nameof(indexCount));
                Transition(ir, 2, allowImplicitPromotion: true);
                if (trackForParallelBatch) TrackParallelResourceState(ir);
                header.IndexAddress = ir.Address + (uint)_indexOffset;
                header.IndexBytes = checked((uint)(ir.Size - _indexOffset));
                header.IndexFormat = elemSize == 2 ? 57 : 42;
            }
        }

        int rootCbvCount = layout.RootCbvs.Length;
        header.RootCbvCount = rootCbvCount;
        if (rootCbvCount > 0)
        {
            header.EnsureRootCbvCapacity(rootCbvCount);
            ResolveRootCbvAddresses(frame, layout.RootCbvs, header.RootCbvAddresses.AsSpan(0, rootCbvCount));
            for (int c = 0; c < rootCbvCount; c++)
            {
                header.RootCbvIndices[c] = layout.RootCbvs[c].RootIndex;
                if (trackForParallelBatch)
                {
                    var b = GetBinding(layout.RootCbvs[c].Stage, RangeKind.Cbv, layout.RootCbvs[c].Slot);
                    if (b.Id != 0) TrackParallelResourceState(Get(b.Id));
                }
            }
        }

        int rootSrvCount = layout.RootSrvs.Length;
        header.RootSrvCount = rootSrvCount;
        if (rootSrvCount > 0)
        {
            header.EnsureRootSrvCapacity(rootSrvCount);
            ResolveRootSrvAddresses(layout, layout.RootSrvs, header.RootSrvAddresses.AsSpan(0, rootSrvCount));
            for (int s = 0; s < rootSrvCount; s++)
            {
                header.RootSrvIndices[s] = layout.RootSrvs[s].RootIndex;
                if (trackForParallelBatch)
                {
                    var b = GetBinding(layout.RootSrvs[s].Stage, RangeKind.Srv, layout.RootSrvs[s].Slot);
                    if (layout.RootSrvs[s].AllStages && b.Id == 0)
                        b = GetBinding(ShaderPreviewProgramKind.Pixel, RangeKind.Srv, layout.RootSrvs[s].Slot);
                    if (b.Id != 0) TrackParallelResourceState(Get(b.Id));
                }
            }
        }

        bool needViews = layout.Views > 0 || layout.UsesResourceDescriptorHeap;
        bool needSamplers = layout.Samplers > 0 || layout.UsesSamplerDescriptorHeap;
        if (needViews) ReserveTransientViews(frame, pages, layout.Views);
        if (needSamplers)
        {
            EnsureGlobalSamplerHeap(Math.Max(1, layout.Samplers));
            if (layout.Samplers > 0) PrepareSamplerTables(pages, layout);
        }
        if (layout.UsesResourceDescriptorHeap)
            TransitionBindlessResourcesForUse(layout, compute: false);

        int tableCount = layout.Tables.Length;
        header.TableCount = tableCount;
        header.DeferredCbvCount = 0;
        if (tableCount > 0)
            header.EnsureTableCapacity(tableCount);
        TableCache[]? caches = _cachePassState && layout.Views > 0 ? GetViewCaches(pages, layout) : null;
        ulong viewGenBefore = _globalViewHeap.Generation;
        bool allowPersistentGrowth = !trackForParallelBatch;
        for (int t = 0; t < tableCount; t++)
        {
            var table = layout.Tables[t];
            header.TableRootIndices[t] = table.RootIndex;
            header.TableArgKinds[t] = 0;
            if (table.Samplers)
            {
                header.TableHandles[t] = _samplerTables[t];
                continue;
            }

            if (trackForParallelBatch && table.Kind == TableKind.Cbv &&
                TryCaptureDeferredCbvTable(frame, pages, in table, out ulong packedDeferred))
            {
                header.TableHandles[t] = packedDeferred;
                header.TableArgKinds[t] = 3;
                header.DeferredCbvCount += table.TotalSlots;
                continue;
            }

            header.TableHandles[t] = ResolveViewTable(
                frame, pages, layout, t, in table, caches?[t],
                allowPersistentHeapGrowth: allowPersistentGrowth, out _, out _);
            if (_globalViewHeap.Generation != viewGenBefore)
            {
                viewGenBefore = _globalViewHeap.Generation;
                allowPersistentGrowth = false;
                if (needViews) ReserveTransientViews(frame, pages, layout.Views);
                header.DeferredCbvCount = 0;
                t = -1;
                continue;
            }
            if (trackForParallelBatch)
            {
                for (int r = 0; r < table.Ranges.Length; r++)
                {
                    var range = table.Ranges[r];
                    for (int e = 0; e < range.Count; e++)
                    {
                        var b = ResolveEffectiveBinding(range, range.Slot + e);
                        if (b.Id != 0) TrackParallelResourceState(Get(b.Id));
                    }
                }
            }
        }

        header.ViewHeap = _globalViewHeap.Pointer;
        header.SamplerHeap = _globalSamplerHeap.Pointer;
    }

    private bool TryCaptureDeferredCbvTable(Frame frame, DescriptorPages pages, in Table table, out ulong deferredTableIndex)
    {
        deferredTableIndex = 0UL;
        int totalSlots = table.TotalSlots;
        if (totalSlots <= 0) return false;
        // Reserve disjoint transient slots immediately so neither subsequent view tables nor worker slices can roll the heap.
        if (pages.TransientUsed + totalSlots > _globalViewHeap.TransientSliceCapacity)
            return false;

        int defOffset = _parallelDeferredCbvCount;
        EnsureBackingCapacity(ref _parallelDeferredCbvs, defOffset + totalSlots, 64);
        int cursor = defOffset;
        for (int r = 0; r < table.Ranges.Length; r++)
        {
            var range = table.Ranges[r];
            for (int e = 0; e < range.Count; e++)
            {
                var binding = GetBinding(range.Stage, RangeKind.Cbv, range.Slot + e);
                if (binding.Id == 0)
                {
                    _parallelDeferredCbvs[cursor++] = new ConstantView { Address = EnsureNullConstantBuffer(), Size = 65536u };
                    continue;
                }
                var resource = Get(binding.Id);
                if (!resource.IsBuffer || resource.Kind != PreviewBufferKind.Constant)
                    throw new System.IO.InvalidDataException("A non-constant buffer was assigned to a CBV.");
                EnsureArenaResourceValidForCurrentFrame(resource);
                uint alignedSize = binding.ValidatedAlignedSize != 0
                    ? binding.ValidatedAlignedSize
                    : ValidateConstantRange(resource.Size, binding.Offset,
                        binding.Size == 0 ? checked((int)resource.Size) : binding.Size);
                Transition(resource, 1, allowImplicitPromotion: true);
                TrackParallelResourceState(resource);
                _parallelDeferredCbvs[cursor++] = new ConstantView
                {
                    Address = resource.Address + (ulong)binding.Offset,
                    Size = alignedSize
                };
            }
        }

        int absSlot = FrameTransientBase(frame) + pages.TransientUsed;
        pages.TransientUsed += totalSlots;
        _parallelDeferredCbvCount = cursor;
        int tableIdx = _parallelDeferredCbvTableCount;
        EnsureBackingCapacity(ref _parallelDeferredCbvTables, tableIdx + 1, 32);
        _parallelDeferredCbvTables[tableIdx] = new ParallelDeferredCbvTable(defOffset, totalSlots, absSlot);
        _parallelDeferredCbvTableCount = tableIdx + 1;
        deferredTableIndex = (ulong)(uint)tableIdx;
        return true;
    }

    internal ParallelDrawPacket CaptureCurrentDrawPacket(bool indexed, int count, int instanceCount = 1,
        int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        if (count < 0 || instanceCount < 0 || startIndex < 0 || startInstance < 0)
            throw new ArgumentOutOfRangeException(nameof(count));

        var frame = Current;
        var pages = frame.Pages ??= new();
        if (!_parallelCaptureActive || _parallelCaptureSubmission != _submitted)
        {
            _parallelCaptureStartTicks = Stopwatch.GetTimestamp();
            ResetParallelCaptureBatch();
        }
        else if (_parallelCapturedPacketCount == 0)
        {
            _parallelCapturePassTargetEpoch = _passTargetIdEpoch;
            _parallelCaptureViewport = (_pass.ViewportX, _pass.ViewportY, _pass.ViewportWidth, _pass.ViewportHeight);
        }
        else if (_parallelCapturePassTargetEpoch != _passTargetIdEpoch ||
            _parallelCaptureViewport != (_pass.ViewportX, _pass.ViewportY, _pass.ViewportWidth, _pass.ViewportHeight))
            throw new InvalidOperationException("Render targets or viewport changed mid-batch during parallel packet capture; submit or start a new capture batch.");

        ulong epochBefore = _stateEpoch;
        var header = _parallelPassHeader;
        CaptureCurrentPassHeader(frame, pages, header, validateIndexed: indexed, startIndex, count, trackForParallelBatch: true);
        if (_stateEpoch != epochBefore)
            VerifyNoCrossPacketStateConflicts();

        int vbOffset = _parallelVbStreamCount;
        int vbCount = header.VertexStreamCount;
        if (vbCount > 0)
        {
            EnsureBackingCapacity(ref _parallelVbStreams, vbOffset + vbCount, 64);
            header.VertexStreams.AsSpan(0, vbCount).CopyTo(_parallelVbStreams.AsSpan(vbOffset, vbCount));
            _parallelVbStreamCount = vbOffset + vbCount;
        }

        int pushOffset = _parallelPushDwordCount;
        int pushCount = header.PushConstantRootIndex >= 0 ? header.PushConstantDwords : 0;
        if (pushCount > 0)
        {
            EnsureBackingCapacity(ref _parallelPushDwords, pushOffset + pushCount, 128);
            header.PushConstants.AsSpan(0, pushCount).CopyTo(_parallelPushDwords.AsSpan(pushOffset, pushCount));
            _parallelPushDwordCount = pushOffset + pushCount;
        }

        int totalArgs = header.RootCbvCount + header.RootSrvCount + header.TableCount;
        int argOffset = _parallelRootArgCount;
        if (totalArgs > 0)
        {
            EnsureBackingCapacity(ref _parallelRootArgs, argOffset + totalArgs, 128);
            int w = argOffset;
            for (int c = 0; c < header.RootCbvCount; c++)
                _parallelRootArgs[w++] = new ParallelRootArg(header.RootCbvIndices[c], 1, header.RootCbvAddresses[c]);
            for (int s = 0; s < header.RootSrvCount; s++)
                _parallelRootArgs[w++] = new ParallelRootArg(header.RootSrvIndices[s], 2, header.RootSrvAddresses[s]);
            for (int t = 0; t < header.TableCount; t++)
                _parallelRootArgs[w++] = new ParallelRootArg(header.TableRootIndices[t], header.TableArgKinds[t], header.TableHandles[t]);
            _parallelRootArgCount = w;
        }

        _parallelCapturedPacketCount++;
        return new ParallelDrawPacket
        {
            RootSignature = header.RootSignature,
            PipelineState = header.PipelineState,
            Topology = header.Topology,
            StencilRef = header.StencilRef,
            Indexed = indexed,
            Count = count,
            InstanceCount = instanceCount,
            StartIndex = startIndex,
            BaseVertex = baseVertex,
            StartInstance = startInstance,
            VertexStreamOffset = vbOffset,
            VertexStreamCount = vbCount,
            IndexAddress = header.IndexAddress,
            IndexBytes = header.IndexBytes,
            IndexFormat = header.IndexFormat,
            RootArgOffset = argOffset,
            RootArgCount = totalArgs,
            DeferredCbvCount = header.DeferredCbvCount,
            PushConstantRootIndex = header.PushConstantRootIndex,
            PushConstantOffset = pushOffset,
            PushConstantDwords = pushCount,
            ViewHeapGeneration = header.ViewHeap != 0 ? _globalViewHeap.Generation : 0UL,
            SamplerHeapGeneration = header.SamplerHeap != 0 ? _globalSamplerHeap.Generation : 0UL,
            CaptureSubmission = _submitted
        };
    }

    private static void BindPassHeaderOnWorkerList(nint list, ResolvedPassHeader header)
    {
        nint* heaps = stackalloc nint[2];
        int heapCount = 0;
        if (header.ViewHeap != 0) heaps[heapCount++] = header.ViewHeap;
        if (header.SamplerHeap != 0) heaps[heapCount++] = header.SamplerHeap;
        if (heapCount > 0)
            ((delegate* unmanaged[Stdcall]<nint, int, nint*, void>)V(list)[28])(list, heapCount, heaps);

        nuint* colors = stackalloc nuint[8];
        for (int i = 0; i < header.ColorCount; i++)
            colors[i] = (nuint)header.ColorHandles[i];
        nuint depth = (nuint)header.DepthHandle;
        ((delegate* unmanaged[Stdcall]<nint, int, nuint*, int, nuint*, void>)V(list)[46])
            (list, header.ColorCount, colors, 0, depth != 0 ? &depth : null);

        float* viewport = stackalloc float[] { header.ViewportX, header.ViewportY, header.ViewportWidth, header.ViewportHeight, 0f, 1f };
        int* rect = stackalloc int[] { header.ScissorLeft, header.ScissorTop, header.ScissorRight, header.ScissorBottom };
        ((delegate* unmanaged[Stdcall]<nint, int, float*, void>)V(list)[21])(list, 1, viewport);
        ((delegate* unmanaged[Stdcall]<nint, int, int*, void>)V(list)[22])(list, 1, rect);
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(list)[24])(list, header.StencilRef);
        ((delegate* unmanaged[Stdcall]<nint, int, void>)V(list)[20])(list, header.Topology);
    }

    private static void BindFullGraphicsStateOnWorkerList(nint list, ResolvedPassHeader header)
    {
        BindPassHeaderOnWorkerList(list, header);
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[30])(list, header.RootSignature);
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[25])(list, header.PipelineState);

        if (header.VertexStreamCount > 0)
        {
            fixed (BufferView* views = header.VertexStreams)
            {
                ((delegate* unmanaged[Stdcall]<nint, int, int, BufferView*, void>)V(list)[44])
                    (list, 0, header.VertexStreamCount, views);
            }
        }
        if (header.IndexAddress != 0)
        {
            BufferView idxView = new() { Address = header.IndexAddress, Bytes = header.IndexBytes, StrideOrFormat = header.IndexFormat };
            ((delegate* unmanaged[Stdcall]<nint, BufferView*, void>)V(list)[43])(list, &idxView);
        }
        if (header.PushConstantRootIndex >= 0 && header.PushConstantDwords > 0)
        {
            fixed (uint* pc = header.PushConstants)
            {
                ((delegate* unmanaged[Stdcall]<nint, int, int, void*, int, void>)V(list)[36])
                    (list, header.PushConstantRootIndex, header.PushConstantDwords, pc, 0);
            }
        }
        for (int c = 0; c < header.RootCbvCount; c++)
            ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[38])(list, header.RootCbvIndices[c], header.RootCbvAddresses[c]);
        for (int s = 0; s < header.RootSrvCount; s++)
            ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[40])(list, header.RootSrvIndices[s], header.RootSrvAddresses[s]);
        for (int t = 0; t < header.TableCount; t++)
            ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[32])(list, header.TableRootIndices[t], header.TableHandles[t]);
    }

    public void DrawIndexedIndirectParallel(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount, int workers)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        var args = Get(argsBuffer.Id);
        ValidateIndirect(args.Size, byteOffset, 20, drawCount);
        if (drawCount == 0) return;

        int workerCount = ComputeAdaptiveWorkerCount(drawCount, workers);
        if (workerCount <= 1)
        {
            MultiDrawIndexedIndirect(argsBuffer, byteOffset, drawCount);
            return;
        }

        var frame = Current;
        var pages = frame.Pages ??= new();
        try
        {
            long captureStart = Stopwatch.GetTimestamp();
            Transition(args, 512, allowImplicitPromotion: true);
            var header = _parallelPassHeader;
            CaptureCurrentPassHeader(frame, pages, header, validateIndexed: true, startIndex: 0, indexCount: 0, trackForParallelBatch: false);
            FlushQueuedBarriers();
            int laneStart = frame.ParallelLanesUsed;
            EnsureParallelWorkerLanes(frame, laneStart, workerCount);
            ParallelCaptureMilliseconds += Stopwatch.GetElapsedTime(captureStart).TotalMilliseconds;

            nint signature = Signature(ref _drawSignature, 1, 20);
            nint argsPtr = args.Ptr;
            int baseSlice = drawCount / workerCount;
            int remainder = drawCount % workerCount;
            var lanes = frame.ParallelLanes;

            long recordStart = Stopwatch.GetTimestamp();
            var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = workerCount };
            Parallel.For(0, workerCount, parallelOptions, workerIdx =>
            {
                int sliceStart = workerIdx * baseSlice + Math.Min(workerIdx, remainder);
                int sliceCount = baseSlice + (workerIdx < remainder ? 1 : 0);
                var lane = lanes[laneStart + workerIdx];
                Check(((delegate* unmanaged[Stdcall]<nint, int>)V(lane.Allocator)[8])(lane.Allocator), "WorkerAllocator.Reset");
                Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)V(lane.Commands)[10])
                    (lane.Commands, lane.Allocator, 0), "WorkerCommandList.Reset");
                lane.Closed = false;
                try
                {
                    BindFullGraphicsStateOnWorkerList(lane.Commands, header);
                    long sliceByteOffset = byteOffset + (long)sliceStart * 20;
                    ((delegate* unmanaged[Stdcall]<nint, nint, int, nint, long, nint, long, void>)V(lane.Commands)[59])
                        (lane.Commands, signature, sliceCount, argsPtr, sliceByteOffset, 0, 0);
                }
                finally
                {
                    Check(((delegate* unmanaged[Stdcall]<nint, int>)V(lane.Commands)[9])(lane.Commands), "WorkerCommandList.Close");
                    lane.Closed = true;
                }
            });
            ParallelRecordMilliseconds += Stopwatch.GetElapsedTime(recordStart).TotalMilliseconds;

            long joinStart = Stopwatch.GetTimestamp();
            CommitPendingPromotions();
            if (_hasActiveGraphicsUavs) MarkActiveGraphicsUavsDirty();
            CommitParallelWorkerLanesDeferred(frame, laneStart, workerCount);
            ParallelJoinMilliseconds += Stopwatch.GetElapsedTime(joinStart).TotalMilliseconds;

            ParallelRecordPasses++;
            ParallelCommandListsSubmitted += workerCount;
            LastParallelActiveWorkers = workerCount;
            ParallelActiveWorkerSum += workerCount;
            if (workerCount > _framePeakParallelWorkers) _framePeakParallelWorkers = workerCount;
            MultiDrawIndirectCalls += workerCount;
            IndirectCommandsExecuted += drawCount;
        }
        catch
        {
            DiscardPendingPromotions();
            throw;
        }
    }

    internal void RecordDrawPacketsParallel(
        ReadOnlySpan<ParallelDrawPacket> packets,
        int requestedWorkers = 0,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        if (packets.IsEmpty) return;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            int packetCount = packets.Length;
            ulong currentViewGen = _globalViewHeap.Generation;
            ulong currentSamplerGen = _globalSamplerHeap.Generation;
            for (int i = 0; i < packetCount; i++)
            {
                ref readonly var pkt = ref packets[i];
                if (pkt.CaptureSubmission != _submitted)
                    throw new InvalidOperationException("Parallel draw packet belongs to a different submission than the active recording.");
                if (pkt.ViewHeapGeneration != 0 && pkt.ViewHeapGeneration != currentViewGen)
                    throw new InvalidOperationException("Global view descriptor heap grew during parallel packet capture; call BeginParallelPacketCapture with sufficient capacity.");
                if (pkt.SamplerHeapGeneration != 0 && pkt.SamplerHeapGeneration != currentSamplerGen)
                    throw new InvalidOperationException("Global sampler descriptor heap grew during parallel packet capture.");
            }

            if (_parallelCaptureActive &&
                (_parallelCapturePassTargetEpoch != _passTargetIdEpoch ||
                 _parallelCaptureViewport != (_pass.ViewportX, _pass.ViewportY, _pass.ViewportWidth, _pass.ViewportHeight)))
                throw new InvalidOperationException("Render targets or viewport changed between CaptureCurrentDrawPacket and RecordDrawPacketsParallel.");

            int workerCount = ComputeAdaptiveWorkerCount(packetCount, requestedWorkers);
            var frame = Current;
            var pages = frame.Pages ??= new();
            var header = _parallelPassHeader;
            CapturePassRenderTargetHeader(header);
            FlushQueuedBarriers();

            if (_parallelCaptureStartTicks != 0)
            {
                ParallelCaptureMilliseconds += Stopwatch.GetElapsedTime(_parallelCaptureStartTicks).TotalMilliseconds;
                _parallelCaptureStartTicks = 0;
            }

            var vbPool = _parallelVbStreams;
            var pushPool = _parallelPushDwords;
            var rootArgPool = _parallelRootArgs;
            var deferredCbvPool = _parallelDeferredCbvs;
            var deferredCbvTablePool = _parallelDeferredCbvTables;
            nint nativeDevice = _device;
            nuint viewHeapCpu = _globalViewHeap.Cpu;
            ulong viewHeapGpu = _globalViewHeap.Gpu;
            uint viewIncrement = _viewIncrement;

            if (workerCount <= 1)
            {
                long serialRecordStart = Stopwatch.GetTimestamp();
                nint list = frame.ActiveCommands;
                int serialDescUsed = 0;
                try
                {
                    BindPassHeaderOnWorkerList(list, header);
                    RecordPacketSlice(list, packets, 0, packetCount, header.Topology, header.StencilRef,
                        vbPool, pushPool, rootArgPool, deferredCbvPool, deferredCbvTablePool,
                        nativeDevice, viewHeapCpu, viewHeapGpu, viewIncrement,
                        ref serialDescUsed, cancellationToken);
                }
                finally
                {
                    InvalidateStateCache();
                    pages.BoundViews = header.ViewHeap;
                    pages.BoundSamplers = header.SamplerHeap;
                    pages.GraphicsRoot = pages.ComputeRoot = pages.Pipeline = 0;
                    pages.GraphicsRootDirectIndexed = pages.ComputeRootDirectIndexed = false;
                    pages.BoundGraphicsRootMask = pages.BoundComputeRootMask = 0;
                    pages.HasBoundGraphicsPush = pages.HasBoundComputePush = false;
                }
                DescriptorWrites += serialDescUsed;
                DescriptorsCreated += serialDescUsed;
                CommitPendingPromotions();
                ParallelRecordMilliseconds += Stopwatch.GetElapsedTime(serialRecordStart).TotalMilliseconds;
                DirectDrawCalls += packetCount;
                ParallelDrawPacketsRecorded += packetCount;
                return;
            }

            int baseSlice = packetCount / workerCount;
            int remainder = packetCount % workerCount;
            int laneStart = frame.ParallelLanesUsed;
            EnsureParallelWorkerLanes(frame, laneStart, workerCount);
            if (_parallelPacketScratch.Length < packetCount)
            {
                int nextCap = _parallelPacketScratch.Length == 0 ? Math.Max(64, packetCount) : _parallelPacketScratch.Length;
                while (nextCap < packetCount) nextCap = checked(nextCap * 2);
                _parallelPacketScratch = new ParallelDrawPacket[nextCap];
            }
            packets.CopyTo(_parallelPacketScratch);
            var packetArray = _parallelPacketScratch;
            var lanes = frame.ParallelLanes;

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = workerCount,
                CancellationToken = cancellationToken
            };

            long recordStart = Stopwatch.GetTimestamp();
            Parallel.For(0, workerCount, parallelOptions, workerIdx =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                int sliceStart = workerIdx * baseSlice + Math.Min(workerIdx, remainder);
                int sliceCount = baseSlice + (workerIdx < remainder ? 1 : 0);
                var lane = lanes[laneStart + workerIdx];
                Check(((delegate* unmanaged[Stdcall]<nint, int>)V(lane.Allocator)[8])(lane.Allocator), "WorkerAllocator.Reset");
                Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)V(lane.Commands)[10])
                    (lane.Commands, lane.Allocator, 0), "WorkerCommandList.Reset");
                lane.Closed = false;
                try
                {
                    int descUsed = 0;
                    BindPassHeaderOnWorkerList(lane.Commands, header);
                    RecordPacketSlice(lane.Commands, packetArray, sliceStart, sliceCount, header.Topology, header.StencilRef,
                        vbPool, pushPool, rootArgPool, deferredCbvPool, deferredCbvTablePool,
                        nativeDevice, viewHeapCpu, viewHeapGpu, viewIncrement,
                        ref descUsed, cancellationToken);
                    lane.DescriptorSliceUsed = descUsed;
                }
                finally
                {
                    int closeHr = ((delegate* unmanaged[Stdcall]<nint, int>)V(lane.Commands)[9])(lane.Commands);
                    lane.Closed = true;
                    if (!cancellationToken.IsCancellationRequested)
                        Check(closeHr, "WorkerCommandList.Close");
                }
            });
            ParallelRecordMilliseconds += Stopwatch.GetElapsedTime(recordStart).TotalMilliseconds;

            cancellationToken.ThrowIfCancellationRequested();

            long joinStart = Stopwatch.GetTimestamp();
            int totalWorkerDescs = 0;
            for (int w = 0; w < workerCount; w++)
                totalWorkerDescs += lanes[laneStart + w].DescriptorSliceUsed;
            DescriptorWrites += totalWorkerDescs;
            DescriptorsCreated += totalWorkerDescs;
            ParallelWorkerDescriptorsCreated += totalWorkerDescs;

            CommitPendingPromotions();
            CommitParallelWorkerLanesDeferred(frame, laneStart, workerCount);
            ParallelJoinMilliseconds += Stopwatch.GetElapsedTime(joinStart).TotalMilliseconds;

            ParallelRecordPasses++;
            ParallelCommandListsSubmitted += workerCount;
            ParallelDrawPacketsRecorded += packetCount;
            LastParallelActiveWorkers = workerCount;
            ParallelActiveWorkerSum += workerCount;
            if (workerCount > _framePeakParallelWorkers) _framePeakParallelWorkers = workerCount;
            DirectDrawCalls += packetCount;
        }
        catch
        {
            DiscardPendingPromotions();
            throw;
        }
        finally
        {
            _parallelCaptureActive = false;
            _parallelCaptureStartTicks = 0;
            _parallelCapturedPacketCount = 0;
            _parallelVbStreamCount = 0;
            _parallelPushDwordCount = 0;
            _parallelRootArgCount = 0;
            _parallelDeferredCbvCount = 0;
            _parallelDeferredCbvTableCount = 0;
            _parallelSubstateCount = 0;
            _parallelCapturedResourceStates.Clear();
        }
    }

    private static void RecordPacketSlice(
        nint list,
        ReadOnlySpan<ParallelDrawPacket> packets,
        int start,
        int count,
        int initialTopology,
        byte initialStencilRef,
        BufferView[] vbPool,
        uint[] pushPool,
        ParallelRootArg[] rootArgPool,
        ConstantView[] deferredCbvPool,
        ParallelDeferredCbvTable[] deferredCbvTablePool,
        nint nativeDevice,
        nuint viewHeapCpu,
        ulong viewHeapGpu,
        uint viewIncrement,
        ref int descriptorSliceUsed,
        CancellationToken cancellationToken)
    {
        nint boundRoot = 0;
        nint boundPso = 0;
        int boundTopology = initialTopology;
        int boundStencil = initialStencilRef;
        int boundVbOffset = -1;
        int boundVbCount = 0;
        ulong boundIbAddress = 0;
        uint boundIbBytes = 0;
        int boundIbFormat = 0;
        ulong* boundRootValues = stackalloc ulong[64];
        ulong boundRootMask = 0UL;
        int boundPushOffset = -1;
        int boundPushDwords = 0;

        for (int i = 0; i < count; i++)
        {
            if ((i & 7) == 0) cancellationToken.ThrowIfCancellationRequested();
            ref readonly var pkt = ref packets[start + i];

            if (boundRoot != pkt.RootSignature)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[30])(list, pkt.RootSignature);
                boundRoot = pkt.RootSignature;
                boundRootMask = 0UL;
                boundPushOffset = -1;
                boundPushDwords = 0;
            }
            if (boundPso != pkt.PipelineState)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[25])(list, pkt.PipelineState);
                boundPso = pkt.PipelineState;
            }
            if (boundTopology != pkt.Topology)
            {
                ((delegate* unmanaged[Stdcall]<nint, int, void>)V(list)[20])(list, pkt.Topology);
                boundTopology = pkt.Topology;
            }
            if (boundStencil != pkt.StencilRef)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(list)[24])(list, pkt.StencilRef);
                boundStencil = pkt.StencilRef;
            }
            if (pkt.VertexStreamCount > 0)
            {
                var curStreams = vbPool.AsSpan(pkt.VertexStreamOffset, pkt.VertexStreamCount);
                bool sameStreams = boundVbCount == pkt.VertexStreamCount &&
                    (boundVbOffset == pkt.VertexStreamOffset ||
                     (boundVbOffset >= 0 && vbPool.AsSpan(boundVbOffset, boundVbCount).SequenceEqual(curStreams)));
                if (!sameStreams)
                {
                    fixed (BufferView* vbPtr = vbPool)
                    {
                        ((delegate* unmanaged[Stdcall]<nint, int, int, BufferView*, void>)V(list)[44])
                            (list, 0, pkt.VertexStreamCount, vbPtr + pkt.VertexStreamOffset);
                    }
                    boundVbOffset = pkt.VertexStreamOffset;
                    boundVbCount = pkt.VertexStreamCount;
                }
            }
            if (pkt.Indexed &&
                (boundIbAddress != pkt.IndexAddress || boundIbBytes != pkt.IndexBytes || boundIbFormat != pkt.IndexFormat))
            {
                BufferView idx = new() { Address = pkt.IndexAddress, Bytes = pkt.IndexBytes, StrideOrFormat = pkt.IndexFormat };
                ((delegate* unmanaged[Stdcall]<nint, BufferView*, void>)V(list)[43])(list, &idx);
                boundIbAddress = pkt.IndexAddress;
                boundIbBytes = pkt.IndexBytes;
                boundIbFormat = pkt.IndexFormat;
            }
            if (pkt.PushConstantRootIndex >= 0 && pkt.PushConstantDwords > 0)
            {
                bool samePush = boundPushOffset >= 0 && boundPushDwords == pkt.PushConstantDwords &&
                    pushPool.AsSpan(boundPushOffset, boundPushDwords)
                        .SequenceEqual(pushPool.AsSpan(pkt.PushConstantOffset, pkt.PushConstantDwords));
                if (!samePush)
                {
                    fixed (uint* pushPtr = pushPool)
                    {
                        ((delegate* unmanaged[Stdcall]<nint, int, int, void*, int, void>)V(list)[36])
                            (list, pkt.PushConstantRootIndex, pkt.PushConstantDwords, pushPtr + pkt.PushConstantOffset, 0);
                    }
                    boundPushOffset = pkt.PushConstantOffset;
                    boundPushDwords = pkt.PushConstantDwords;
                }
            }

            int argEnd = pkt.RootArgOffset + pkt.RootArgCount;
            for (int a = pkt.RootArgOffset; a < argEnd; a++)
            {
                var arg = rootArgPool[a];
                ulong argValue = arg.Value;
                int vtableSlot;
                if (arg.Kind == 3)
                {
                    var deferred = deferredCbvTablePool[(int)(uint)argValue];
                    ulong byteOffset = (ulong)deferred.AbsSlot * viewIncrement;
                    nuint cpu = viewHeapCpu + (nuint)byteOffset;
                    for (int d = 0; d < deferred.Count; d++)
                    {
                        var cbv = deferredCbvPool[deferred.Offset + d];
                        ((delegate* unmanaged[Stdcall]<nint, ConstantView*, nuint, void>)V(nativeDevice)[17])
                            (nativeDevice, &cbv, cpu);
                        cpu += viewIncrement;
                    }
                    descriptorSliceUsed += deferred.Count;
                    argValue = viewHeapGpu + byteOffset;
                    vtableSlot = 32;
                }
                else
                {
                    vtableSlot = arg.Kind switch { 1 => 38, 2 => 40, _ => 32 };
                }

                ulong bit = 1UL << arg.RootIndex;
                if ((boundRootMask & bit) != 0 && boundRootValues[arg.RootIndex] == argValue)
                    continue;
                ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[vtableSlot])(list, arg.RootIndex, argValue);
                boundRootValues[arg.RootIndex] = argValue;
                boundRootMask |= bit;
            }

            if (pkt.Indexed)
            {
                ((delegate* unmanaged[Stdcall]<nint, int, int, int, int, int, void>)V(list)[13])
                    (list, pkt.Count, pkt.InstanceCount, pkt.StartIndex, pkt.BaseVertex, pkt.StartInstance);
            }
            else
            {
                ((delegate* unmanaged[Stdcall]<nint, int, int, int, int, void>)V(list)[12])
                    (list, pkt.Count, pkt.InstanceCount, pkt.StartIndex, pkt.StartInstance);
            }
        }
    }
}
