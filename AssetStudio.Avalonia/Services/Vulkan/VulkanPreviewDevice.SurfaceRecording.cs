using System;
using System.Diagnostics;
using System.Threading.Tasks;
using AssetStudio.Scheduling;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanPreviewDevice
{
    // Only the recording owner resolves resources, transitions and descriptor lifetimes.
    // No managed resource or pointer into mutable binding state crosses into a worker.
    private struct SurfaceDraw
    {
        internal ulong Pipeline, Layout, IndexBuffer, IndexOffset;
        internal uint IndexType, Stencil;
        internal int VertexStart, VertexCount, SetStart, SetCount, OffsetStart, OffsetCount;
        internal uint Start, Count;
        internal VkViewport Viewport;
        internal VkRect2D Scissor;
        internal float BiasUnits, BiasFactor;
        internal long Cost;
        internal bool VerticesChanged, IndexChanged;
    }

    private struct SurfaceLane
    {
        internal long Begin, End;
        internal int Thread, Binds, First;
    }

    private SurfaceDraw[] _surfaceDraws = [];
    private SurfaceLane[] _surfaceLanes = [];
    private ulong[] _surfaceVertices = [], _surfaceVertexOffsets = [], _surfaceSets = [];
    private uint[] _surfaceOffsets = [];
    private int _surfaceWorkers, _surfaceDrawCount, _surfaceVertexCount, _surfaceSetCount, _surfaceOffsetCount;
    private long _secondaryIndexedDraws, _overlappingSurfacePasses, _surfaceRecordTicks;

    public void BeginSurfaceRecording(int workers)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workers, 2);
        if (_surfaceWorkers != 0 || _pipelines.UsesAnyExtendedDynamicState)
            throw new InvalidOperationException("Surface recording requires a non-nested pass with fixed rasterization state.");
        EndActiveRenderPass();
        _surfaceWorkers = workers;
    }

    public void EndSurfaceRecording()
    {
        if (_surfaceWorkers == 0) throw new InvalidOperationException("No surface recording is active.");
        try { EndActiveRenderPass(); }
        finally { _surfaceWorkers = 0; }
    }

    private static void GrowSurfaceStorage<T>(ref T[] storage, int required)
    {
        if (storage.Length < required)
            Array.Resize(ref storage, Math.Max(required, (int)Math.Min(Array.MaxLength, storage.Length * 2L)));
    }

    private void CaptureSurfaceDraw(VkGraphicsPipelineResource pipeline, ulong vkPipeline, VkViewport viewport,
        VkRect2D scissor, ulong[] sets, int setCount, uint[] offsets, int offsetCount, int count, int start)
    {
        int vertices = Math.Max(_boundVertexStreamCount, pipeline.VertexBindings.Length);
        int nextVertex = checked(_surfaceVertexCount + vertices);
        int nextSet = checked(_surfaceSetCount + setCount);
        int nextOffset = checked(_surfaceOffsetCount + offsetCount);
        GrowSurfaceStorage(ref _surfaceDraws, checked(_surfaceDrawCount + 1));
        GrowSurfaceStorage(ref _surfaceVertices, nextVertex);
        GrowSurfaceStorage(ref _surfaceVertexOffsets, nextVertex);
        GrowSurfaceStorage(ref _surfaceSets, nextSet);
        GrowSurfaceStorage(ref _surfaceOffsets, nextOffset);

        for (int i = 0; i < vertices; i++)
        {
            ulong handle = _resources.DummyBuffer, offset = 0;
            if (i < _boundVertexStreamCount && _boundVertexStreams[i].Buffer is not null)
            {
                (handle, offset) = _secondaryVertexBindings[i];
                offset += (ulong)Math.Max(0, _boundVertexStreams[i].Offset);
            }
            _surfaceVertices[_surfaceVertexCount + i] = handle;
            _surfaceVertexOffsets[_surfaceVertexCount + i] = offset;
        }
        var (index, indexBase) = _secondaryIndexBinding;
        var setSpan = sets.AsSpan(0, setCount);
        var offsetSpan = offsets.AsSpan(0, offsetCount);
        setSpan.CopyTo(_surfaceSets.AsSpan(_surfaceSetCount));
        offsetSpan.CopyTo(_surfaceOffsets.AsSpan(_surfaceOffsetCount));
        ref var draw = ref _surfaceDraws[_surfaceDrawCount];
        draw = new SurfaceDraw
        {
            Pipeline = vkPipeline, Layout = pipeline.PipelineLayout,
            Viewport = viewport, Scissor = scissor, Stencil = _activeRenderPass.StencilReference,
            BiasUnits = pipeline.Desc.State.OffsetUnits, BiasFactor = pipeline.Desc.State.OffsetFactor,
            IndexBuffer = index, IndexOffset = indexBase + (ulong)_boundIndexByteOffset,
            IndexType = _boundIndexBuffer!.Kind == PreviewBufferKind.Index16 ? VK_INDEX_TYPE_UINT16 : VK_INDEX_TYPE_UINT32,
            VertexStart = _surfaceVertexCount, VertexCount = vertices,
            SetStart = _surfaceSetCount, SetCount = setCount, OffsetStart = _surfaceOffsetCount, OffsetCount = offsetCount,
            Start = (uint)start, Count = (uint)count
        };
        // Split at command boundaries using the cumulative number of binds and draws.
        long cost = 1 + (setCount == 0 ? 0 : 1);
        if (_surfaceDrawCount == 0) cost += 3;
        else
        {
            ref readonly var previous = ref _surfaceDraws[_surfaceDrawCount - 1];
            cost += previous.Cost;
            if (previous.Pipeline != draw.Pipeline) cost++;
            draw.VerticesChanged = !SameSurfaceVertices(in previous, in draw);
            draw.IndexChanged = !SameSurfaceIndex(in previous, in draw);
            if (draw.VerticesChanged) cost++;
            if (draw.IndexChanged) cost++;
        }
        draw.Cost = cost;
        _passState.ShadowBoundPipeline = vkPipeline;
        if (!ReferenceEquals(sets, _passState.ShadowDescriptorSets))
        {
            _passState.CacheDescriptorLayout(pipeline);
            _passState.CacheDescriptorSets(setSpan);
            _passState.CacheDynamicOffsets(offsetSpan);
        }
        _surfaceVertexCount = nextVertex;
        _surfaceSetCount = nextSet;
        _surfaceOffsetCount = nextOffset;
        _surfaceDrawCount++;
    }

    private bool SameSurfaceVertices(in SurfaceDraw a, in SurfaceDraw b) =>
        a.VertexCount == b.VertexCount &&
        _surfaceVertices.AsSpan(a.VertexStart, a.VertexCount).SequenceEqual(_surfaceVertices.AsSpan(b.VertexStart, b.VertexCount)) &&
        _surfaceVertexOffsets.AsSpan(a.VertexStart, a.VertexCount).SequenceEqual(_surfaceVertexOffsets.AsSpan(b.VertexStart, b.VertexCount));

    private static bool SameSurfaceIndex(in SurfaceDraw a, in SurfaceDraw b) =>
        a.IndexBuffer == b.IndexBuffer && a.IndexOffset == b.IndexOffset && a.IndexType == b.IndexType;

    private int SurfaceBoundary(int lane, int workers)
    {
        long total = _surfaceDraws[_surfaceDrawCount - 1].Cost;
        long target = total / workers * lane + total % workers * lane / workers;
        int lo = 0, hi = _surfaceDrawCount;
        while (lo < hi)
        {
            int middle = lo + ((hi - lo) >> 1);
            if (_surfaceDraws[middle].Cost <= target) lo = middle + 1;
            else hi = middle;
        }
        return lo;
    }

    private void SubmitSurfaceDraws()
    {
        int count = _surfaceDrawCount;
        if (count == 0) return;
        long begin = Stopwatch.GetTimestamp();
        try
        {
            int requested = Math.Min(count, _surfaceWorkers);
            int workers = Math.Clamp(GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.CpuBound, WorkloadPriority.High, requested), 1, requested);
            var recorders = GetRecorders(workers);
            GrowSurfaceStorage(ref _surfaceLanes, workers);
            _surfaceLanes[0].First = 0;
            for (int i = 1; i < workers; i++)
                _surfaceLanes[i].First = Math.Clamp(SurfaceBoundary(i, workers),
                    _surfaceLanes[i - 1].First + 1, count - (workers - i));

            if (workers == 1) RecordSurfaceLane(recorders[0], 0, count);
            else Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers },
                i => RecordSurfaceLane(recorders[i], i, i + 1 == workers ? count : _surfaceLanes[i + 1].First));

            ExecuteSecondaries(_batch.Command, recorders, workers);
            bool overlap = false;
            for (int i = 0; i < workers; i++)
            {
                ref readonly var lane = ref _surfaceLanes[i];
                _graphicsPipelineBinds += lane.Binds;
                for (int j = 0; !overlap && j < i; j++)
                {
                    ref readonly var other = ref _surfaceLanes[j];
                    overlap = lane.Thread != other.Thread && lane.Begin < other.End && other.Begin < lane.End;
                }
            }
            if (overlap) _overlappingSurfacePasses++;
            _secondaryIndexedDraws += count;
            DynamicOffsetsBound += _surfaceOffsetCount;
            _surfaceRecordTicks += Stopwatch.GetTimestamp() - begin;
        }
        finally
        {
            _surfaceDrawCount = _surfaceVertexCount = _surfaceSetCount = _surfaceOffsetCount = 0;
        }
    }

    private void RecordSurfaceLane(VulkanCommandLane lane, int worker, int end)
    {
        ref var stats = ref _surfaceLanes[worker];
        stats.Thread = Environment.CurrentManagedThreadId;
        stats.Begin = Stopwatch.GetTimestamp();
        stats.Binds = 0;
        if (_inDynamicRendering)
            lane.BeginDynamicRendering(_passState.ActiveColorFormats.AsSpan(0, _passState.ActiveColorCount),
                _passState.ActiveDepthFormat, _passState.ActiveHasStencil ? _passState.ActiveDepthFormat : VK_FORMAT_UNDEFINED,
                _passState.ActiveSampleBits);
        else
            lane.Begin(_passState.ActiveRenderPass, _passState.ActiveFramebuffer);

        nint cmd = lane.Command;
        fixed (ulong* buffers = _surfaceVertices, vertexOffsets = _surfaceVertexOffsets, sets = _surfaceSets)
        fixed (uint* offsets = _surfaceOffsets)
        {
            for (int i = stats.First; i < end; i++)
            {
                bool first = i == stats.First;
                ref readonly var draw = ref _surfaceDraws[i];
                ref readonly var previous = ref _surfaceDraws[first ? i : i - 1];
                if (first || previous.Pipeline != draw.Pipeline)
                {
                    _dev.CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, draw.Pipeline);
                    stats.Binds++;
                }
                if (first || previous.BiasUnits != draw.BiasUnits || previous.BiasFactor != draw.BiasFactor)
                    _dev.CmdSetDepthBias(cmd, draw.BiasUnits, 0, draw.BiasFactor);
                if (first || previous.Stencil != draw.Stencil)
                    _dev.CmdSetStencilReference(cmd, VK_STENCIL_FACE_FRONT_AND_BACK, draw.Stencil);
                if (first || previous.Viewport.X != draw.Viewport.X || previous.Viewport.Y != draw.Viewport.Y ||
                    previous.Viewport.Width != draw.Viewport.Width || previous.Viewport.Height != draw.Viewport.Height ||
                    previous.Viewport.MinDepth != draw.Viewport.MinDepth || previous.Viewport.MaxDepth != draw.Viewport.MaxDepth)
                {
                    var viewport = draw.Viewport;
                    _dev.CmdSetViewport(cmd, 0, 1, &viewport);
                }
                if (first || previous.Scissor.Offset.X != draw.Scissor.Offset.X || previous.Scissor.Offset.Y != draw.Scissor.Offset.Y ||
                    previous.Scissor.Extent.Width != draw.Scissor.Extent.Width || previous.Scissor.Extent.Height != draw.Scissor.Extent.Height)
                {
                    var scissor = draw.Scissor;
                    _dev.CmdSetScissor(cmd, 0, 1, &scissor);
                }
                if (draw.SetCount != 0)
                    _dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_GRAPHICS, draw.Layout, 0,
                        (uint)draw.SetCount, sets + draw.SetStart, (uint)draw.OffsetCount,
                        draw.OffsetCount == 0 ? null : offsets + draw.OffsetStart);
                if (first || draw.VerticesChanged)
                    _dev.CmdBindVertexBuffers(cmd, 0, (uint)draw.VertexCount,
                        buffers + draw.VertexStart, vertexOffsets + draw.VertexStart);
                if (first || draw.IndexChanged)
                    _dev.CmdBindIndexBuffer(cmd, draw.IndexBuffer, draw.IndexOffset, draw.IndexType);
                _dev.CmdDrawIndexed(cmd, draw.Count, 1, draw.Start, 0, 0);
            }
        }
        lane.End();
        stats.End = Stopwatch.GetTimestamp();
    }
}
