using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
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
    private readonly Dictionary<int, (Resource Resource, int State, int Pending, int[]? Substates)> _parallelCapturedResourceStates = [];
    private ulong _parallelCaptureSubmission = ulong.MaxValue;
    private ulong _parallelCapturePassTargetEpoch;
    private (int X, int Y, int Width, int Height) _parallelCaptureViewport;
    private bool _parallelCaptureActive;

    internal bool ParallelRecordingEnabled { get; private set; }
    internal long ParallelRecordPasses { get; private set; }
    internal long ParallelCommandListsSubmitted { get; private set; }
    internal long ParallelDrawPacketsRecorded { get; private set; }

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
        const int minWorkItemsPerWorker = 32;
        if (workItemCount < minWorkItemsPerWorker * 2) return 1;
        int costPlanned = workItemCount / minWorkItemsPerWorker;
        return Math.Clamp(costPlanned, 1, Math.Min(workItemCount, available));
    }

    private void EnsureParallelWorkerLanes(Frame frame, int workerCount, int descriptorsPerWorker = 0)
    {
        Guid allocatorId = new("6102dee4-af59-4b09-b999-b44d73f09b24");
        Guid listId = new("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");

        var pages = frame.Pages ??= new();
        int totalNeededDescriptors = checked(workerCount * descriptorsPerWorker);
        if (totalNeededDescriptors > 0)
            ReserveTransientViews(frame, pages, totalNeededDescriptors);

        int descBase = totalNeededDescriptors > 0 ? FrameTransientBase(frame) + pages.TransientUsed : 0;
        pages.TransientUsed += totalNeededDescriptors;

        while (frame.ParallelLanes.Count < workerCount)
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
            var lane = frame.ParallelLanes[i];
            lane.DescriptorSliceBase = descriptorsPerWorker > 0 ? descBase + i * descriptorsPerWorker : 0;
            lane.DescriptorSliceCapacity = descriptorsPerWorker;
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

    private void ResetParallelCaptureBatch()
    {
        _parallelVbStreamCount = 0;
        _parallelPushDwordCount = 0;
        _parallelRootArgCount = 0;
        _parallelCapturedResourceStates.Clear();
        _parallelCaptureSubmission = _submitted;
        _parallelCapturePassTargetEpoch = _passTargetIdEpoch;
        _parallelCaptureViewport = (_pass.ViewportX, _pass.ViewportY, _pass.ViewportWidth, _pass.ViewportHeight);
        _parallelCaptureActive = true;
    }

    internal void BeginParallelPacketCapture(int estimatedPacketCount, int estimatedViewsPerPacket = 8)
    {
        var frame = Current;
        var pages = frame.Pages ??= new();
        if (estimatedPacketCount > 0 && estimatedViewsPerPacket > 0)
            ReserveTransientViews(frame, pages, checked(estimatedPacketCount * estimatedViewsPerPacket));
        ResetParallelCaptureBatch();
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

    private static bool AreSubstatesCompatible(int[]? prevSubs, int prevScalar, int[]? curSubs, int curScalar)
    {
        if (prevSubs == null && curSubs == null) return true;
        if (curSubs == null) return false;
        for (int i = 0; i < curSubs.Length; i++)
        {
            int ps = prevSubs != null && i < prevSubs.Length ? prevSubs[i] : prevScalar;
            if (!AreStatesCompatible(ps, curSubs[i], 0, 0)) return false;
        }
        return true;
    }

    private void TrackParallelResourceState(Resource resource)
    {
        if (resource.IsBuffer && resource.Map != 0) return;
        int curState = resource.State;
        int curPending = resource.PendingPromotedState;
        int[]? curSubs = resource.Substates;
        if (_parallelCapturedResourceStates.TryGetValue(resource.Id, out var prev))
        {
            bool compatible = curSubs == null && prev.Substates == null
                ? AreStatesCompatible(prev.State, curState, prev.Pending, curPending)
                : AreSubstatesCompatible(prev.Substates, prev.State, curSubs, curState);
            if (!compatible)
                throw new InvalidOperationException(
                    $"Cross-packet resource state conflict on D3D12 resource {resource.Id} during parallel packet capture.");
            int[]? updatedSubs = curSubs != null ? (int[])curSubs.Clone() : null;
            _parallelCapturedResourceStates[resource.Id] = (resource, curState, curPending, updatedSubs);
            return;
        }
        _parallelCapturedResourceStates[resource.Id] = (resource, curState, curPending, curSubs != null ? (int[])curSubs.Clone() : null);
    }

    private void VerifyNoCrossPacketStateConflicts()
    {
        foreach (var pair in _parallelCapturedResourceStates)
        {
            var entry = pair.Value;
            var r = entry.Resource;
            if (r.Disposed) continue;
            bool ok = r.Substates == null && entry.Substates == null
                ? AreStatesCompatible(entry.State, r.State, entry.Pending, r.PendingPromotedState)
                : AreSubstatesCompatible(entry.Substates, entry.State, r.Substates, r.State);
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

        var p = _pass;
        int colorCount = p.SecondaryColorTarget.IsValid ? 2 : p.ColorTarget.IsValid ? 1 : 0;
        if (p.AdditionalColorTargets is { } additional)
            for (int i = 0; i < additional.Count; i++)
                if (additional[i].IsValid) colorCount = i + 3;
        header.ColorCount = colorCount;
        for (int i = 0; i < colorCount; i++)
        {
            var handle = i switch { 0 => p.ColorTarget, 1 => p.SecondaryColorTarget, _ => p.AdditionalColorTargets![i - 2] };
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
        if (tableCount > 0)
            header.EnsureTableCapacity(tableCount);
        TableCache[]? caches = _cachePassState && layout.Views > 0 ? GetViewCaches(pages, layout) : null;
        for (int t = 0; t < tableCount; t++)
        {
            var table = layout.Tables[t];
            header.TableRootIndices[t] = table.RootIndex;
            header.TableHandles[t] = table.Samplers
                ? _samplerTables[t]
                : ResolveViewTable(frame, pages, layout, in table, caches?[t], out _);
            if (trackForParallelBatch && !table.Samplers)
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

    internal ParallelDrawPacket CaptureCurrentDrawPacket(bool indexed, int count, int instanceCount = 1,
        int startIndex = 0, int baseVertex = 0, int startInstance = 0)
    {
        if (count < 0 || instanceCount < 0 || startIndex < 0 || startInstance < 0)
            throw new ArgumentOutOfRangeException(nameof(count));

        var frame = Current;
        var pages = frame.Pages ??= new();
        if (!_parallelCaptureActive || _parallelCaptureSubmission != _submitted)
            ResetParallelCaptureBatch();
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
                _parallelRootArgs[w++] = new ParallelRootArg(header.TableRootIndices[t], 0, header.TableHandles[t]);
            _parallelRootArgCount = w;
        }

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
            Transition(args, 512, allowImplicitPromotion: true);
            var header = _parallelPassHeader;
            CaptureCurrentPassHeader(frame, pages, header, validateIndexed: true, startIndex: 0, indexCount: 0, trackForParallelBatch: false);
            FlushQueuedBarriers();
            EnsureParallelWorkerLanes(frame, workerCount);

            nint signature = Signature(ref _drawSignature, 1, 20);
            nint argsPtr = args.Ptr;
            int baseSlice = drawCount / workerCount;
            int remainder = drawCount % workerCount;
            var lanes = frame.ParallelLanes;

            var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = workerCount };
            Parallel.For(0, workerCount, parallelOptions, workerIdx =>
            {
                int sliceStart = workerIdx * baseSlice + Math.Min(workerIdx, remainder);
                int sliceCount = baseSlice + (workerIdx < remainder ? 1 : 0);
                var lane = lanes[workerIdx];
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

            CommitPendingPromotions();
            SubmitWithParallelWorkerLanes(frame, workerCount);
            ParallelRecordPasses++;
            ParallelCommandListsSubmitted += workerCount;
            MultiDrawIndirectCalls += workerCount;
            IndirectCommandsExecuted += drawCount;
            MarkActiveGraphicsUavsDirty();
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

            var vbPool = _parallelVbStreams;
            var pushPool = _parallelPushDwords;
            var rootArgPool = _parallelRootArgs;

            if (workerCount <= 1)
            {
                nint list = frame.Commands;
                BindPassHeaderOnWorkerList(list, header);
                RecordPacketSlice(list, packets, 0, packetCount, vbPool, pushPool, rootArgPool, cancellationToken);
                CommitPendingPromotions();
                InvalidateStateCache();
                pages.GraphicsRoot = pages.Pipeline = 0;
                pages.BoundGraphicsRootMask = 0;
                pages.HasBoundGraphicsPush = false;
                DirectDrawCalls += packetCount;
                ParallelDrawPacketsRecorded += packetCount;
                MarkActiveGraphicsUavsDirty();
                return;
            }

            EnsureParallelWorkerLanes(frame, workerCount);
            if (_parallelPacketScratch.Length < packetCount)
            {
                int nextCap = _parallelPacketScratch.Length == 0 ? Math.Max(64, packetCount) : _parallelPacketScratch.Length;
                while (nextCap < packetCount) nextCap = checked(nextCap * 2);
                _parallelPacketScratch = new ParallelDrawPacket[nextCap];
            }
            packets.CopyTo(_parallelPacketScratch);
            var packetArray = _parallelPacketScratch;
            int baseSlice = packetCount / workerCount;
            int remainder = packetCount % workerCount;
            var lanes = frame.ParallelLanes;

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = workerCount,
                CancellationToken = cancellationToken
            };

            Parallel.For(0, workerCount, parallelOptions, workerIdx =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                int sliceStart = workerIdx * baseSlice + Math.Min(workerIdx, remainder);
                int sliceCount = baseSlice + (workerIdx < remainder ? 1 : 0);
                var lane = lanes[workerIdx];
                Check(((delegate* unmanaged[Stdcall]<nint, int>)V(lane.Allocator)[8])(lane.Allocator), "WorkerAllocator.Reset");
                Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)V(lane.Commands)[10])
                    (lane.Commands, lane.Allocator, 0), "WorkerCommandList.Reset");
                lane.Closed = false;
                try
                {
                    BindPassHeaderOnWorkerList(lane.Commands, header);
                    RecordPacketSlice(lane.Commands, packetArray, sliceStart, sliceCount, vbPool, pushPool, rootArgPool, cancellationToken);
                }
                finally
                {
                    int closeHr = ((delegate* unmanaged[Stdcall]<nint, int>)V(lane.Commands)[9])(lane.Commands);
                    lane.Closed = true;
                    if (!cancellationToken.IsCancellationRequested)
                        Check(closeHr, "WorkerCommandList.Close");
                }
            });

            cancellationToken.ThrowIfCancellationRequested();
            CommitPendingPromotions();
            SubmitWithParallelWorkerLanes(frame, workerCount);
            ParallelRecordPasses++;
            ParallelCommandListsSubmitted += workerCount;
            ParallelDrawPacketsRecorded += packetCount;
            DirectDrawCalls += packetCount;
            MarkActiveGraphicsUavsDirty();
        }
        catch
        {
            DiscardPendingPromotions();
            throw;
        }
        finally
        {
            _parallelCaptureActive = false;
            _parallelVbStreamCount = 0;
            _parallelPushDwordCount = 0;
            _parallelRootArgCount = 0;
            _parallelCapturedResourceStates.Clear();
        }
    }

    private static void RecordPacketSlice(
        nint list,
        ReadOnlySpan<ParallelDrawPacket> packets,
        int start,
        int count,
        BufferView[] vbPool,
        uint[] pushPool,
        ParallelRootArg[] rootArgPool,
        CancellationToken cancellationToken)
    {
        nint boundRoot = 0;
        nint boundPso = 0;
        int boundTopology = 0;
        int boundStencil = -1;
        int boundVbOffset = -1;
        int boundVbCount = 0;
        ulong boundIbAddress = 0;
        uint boundIbBytes = 0;
        int boundIbFormat = 0;

        for (int i = 0; i < count; i++)
        {
            if ((i & 7) == 0) cancellationToken.ThrowIfCancellationRequested();
            ref readonly var pkt = ref packets[start + i];

            if (boundRoot != pkt.RootSignature)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(list)[30])(list, pkt.RootSignature);
                boundRoot = pkt.RootSignature;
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
                fixed (uint* pushPtr = pushPool)
                {
                    ((delegate* unmanaged[Stdcall]<nint, int, int, void*, int, void>)V(list)[36])
                        (list, pkt.PushConstantRootIndex, pkt.PushConstantDwords, pushPtr + pkt.PushConstantOffset, 0);
                }
            }

            int argEnd = pkt.RootArgOffset + pkt.RootArgCount;
            for (int a = pkt.RootArgOffset; a < argEnd; a++)
            {
                var arg = rootArgPool[a];
                int vtableSlot = arg.Kind switch { 1 => 38, 2 => 40, _ => 32 };
                ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(list)[vtableSlot])(list, arg.RootIndex, arg.Value);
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
