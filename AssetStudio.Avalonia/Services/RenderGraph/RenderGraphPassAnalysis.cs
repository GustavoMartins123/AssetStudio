#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Vulkan;
using static AssetStudio.Avalonia.Services.Scene3DRenderGraph;

namespace AssetStudio.Avalonia.Services;

internal sealed class RenderGraphPassAnalysis(
    List<LogicalResource> _logicalResources,
    List<LogicalBufferResource> _logicalBuffers,
    List<PassRecord> _passes,
    List<Scene3DGraphResourceAccess> _passAccesses,
    List<Scene3DGraphBarrier> _compiledBarriers,
    List<Scene3DGraphQueueSyncPoint> _compiledSyncPoints)
{
    internal void RunDeadPassCulling(out int culledPassCount)
    {
        for (int i = 0; i < _logicalResources.Count; i++)
        {
            var r = _logicalResources[i];
            r.IsLive = r.Kind != ResourceKind.Transient;
            _logicalResources[i] = r;
        }
        for (int i = 0; i < _logicalBuffers.Count; i++)
        {
            var b = _logicalBuffers[i];
            b.IsLive = b.Kind != ResourceKind.Transient;
            _logicalBuffers[i] = b;
        }

        // Seed live passes: pinned passes (!AllowPassCulling) or passes writing an external/persistent resource.
        for (int p = 0; p < _passes.Count; p++)
        {
            var pass = _passes[p];
            bool live = !pass.AllowPassCulling;
            if (!live)
            {
                int end = pass.AccessStart + pass.AccessCount;
                for (int a = pass.AccessStart; a < end; a++)
                {
                    var acc = _passAccesses[a];
                    if (!acc.Access.IsWrite())
                    {
                        continue;
                    }
                    bool externalOrPersistent = acc.IsBuffer
                        ? _logicalBuffers[acc.ResourceIndex].Kind != ResourceKind.Transient
                        : _logicalResources[acc.ResourceIndex].Kind != ResourceKind.Transient;
                    if (externalOrPersistent)
                    {
                        live = true;
                        break;
                    }
                }
            }
            pass.IsLive = live;
            _passes[p] = pass;
        }

        // Backward propagation: any pass writing a resource consumed by a downstream live pass is live.
        for (int p = _passes.Count - 1; p >= 0; p--)
        {
            var pass = _passes[p];
            int end = pass.AccessStart + pass.AccessCount;

            if (!pass.IsLive)
            {
                for (int a = pass.AccessStart; a < end; a++)
                {
                    var acc = _passAccesses[a];
                    if (!acc.Access.IsWrite())
                    {
                        continue;
                    }
                    bool consumedDownstream = acc.IsBuffer
                        ? _logicalBuffers[acc.ResourceIndex].IsLive
                        : _logicalResources[acc.ResourceIndex].IsLive;
                    if (consumedDownstream)
                    {
                        pass.IsLive = true;
                        _passes[p] = pass;
                        break;
                    }
                }
            }

            if (pass.IsLive)
            {
                for (int a = pass.AccessStart; a < end; a++)
                {
                    var acc = _passAccesses[a];
                    if (!acc.Access.IsRead())
                    {
                        continue;
                    }
                    if (acc.IsBuffer)
                    {
                        var b = _logicalBuffers[acc.ResourceIndex];
                        b.IsLive = true;
                        _logicalBuffers[acc.ResourceIndex] = b;
                    }
                    else
                    {
                        var r = _logicalResources[acc.ResourceIndex];
                        r.IsLive = true;
                        _logicalResources[acc.ResourceIndex] = r;
                    }
                }
            }
        }

        culledPassCount = 0;
        for (int p = 0; p < _passes.Count; p++)
        {
            if (!_passes[p].IsLive)
            {
                culledPassCount++;
            }
        }
    }

    internal int ExtendAsyncComputeTransientLifetimes()
    {
        // Initialize effective lifetimes equal to raw lifetimes.
        for (int i = 0; i < _logicalResources.Count; i++)
        {
            var r = _logicalResources[i];
            r.EffectiveFirstPass = r.FirstPass;
            r.EffectiveLastPass = r.LastPass;
            _logicalResources[i] = r;
        }
        for (int i = 0; i < _logicalBuffers.Count; i++)
        {
            var b = _logicalBuffers[i];
            b.EffectiveFirstPass = b.FirstPass;
            b.EffectiveLastPass = b.LastPass;
            _logicalBuffers[i] = b;
        }

        if (_passes.Count == 0)
        {
            return 0;
        }

        // For every live async compute pass, determine its graphics fork pass (wait-on-graphics)
        // and its graphics join pass (first graphics pass waiting on the async compute fence).
        int lastLivePass = _passes.Count - 1;
        while (lastLivePass >= 0 && !_passes[lastLivePass].IsLive)
        {
            lastLivePass--;
        }

        for (int p = 0; p < _passes.Count; p++)
        {
            var pass = _passes[p];
            if (!pass.IsLive || !pass.RunsOnAsyncComputeQueue)
            {
                continue;
            }

            int forkPass = p;
            int joinPass = -1;

            for (int s = 0; s < _compiledSyncPoints.Count; s++)
            {
                var sync = _compiledSyncPoints[s];
                if (sync.Kind == Scene3DGraphSyncPointKind.GraphicsToAsyncComputeFence && sync.WaitPassIndex == p)
                {
                    if (sync.SignalPassIndex < forkPass)
                    {
                        forkPass = sync.SignalPassIndex;
                    }
                }
                else if (sync.Kind == Scene3DGraphSyncPointKind.AsyncComputeToGraphicsFence && sync.SignalPassIndex == p)
                {
                    if (joinPass < 0 || sync.WaitPassIndex > joinPass)
                    {
                        joinPass = sync.WaitPassIndex;
                    }
                }
            }

            pass.AsyncForkPass = forkPass;
            pass.AsyncJoinPass = joinPass;
            _passes[p] = pass;
        }

        // Propagate join pass backward along async-to-async dependency chains so intermediate
        // async passes stay pinned through their downstream async consumer's graphics join fence.
        for (int i = _compiledBarriers.Count - 1; i >= 0; i--)
        {
            var b = _compiledBarriers[i];
            if (b.ProducerPassIndex < 0 || b.ConsumerPassIndex < 0)
            {
                continue;
            }
            var prod = _passes[b.ProducerPassIndex];
            var cons = _passes[b.ConsumerPassIndex];
            if (prod.IsLive && cons.IsLive && prod.RunsOnAsyncComputeQueue && cons.RunsOnAsyncComputeQueue)
            {
                if (cons.AsyncJoinPass >= 0 && (prod.AsyncJoinPass < 0 || cons.AsyncJoinPass > prod.AsyncJoinPass))
                {
                    prod.AsyncJoinPass = cons.AsyncJoinPass;
                    _passes[b.ProducerPassIndex] = prod;
                }
            }
        }

        for (int p = 0; p < _passes.Count; p++)
        {
            var pass = _passes[p];
            if (!pass.IsLive || !pass.RunsOnAsyncComputeQueue)
            {
                continue;
            }
            if (pass.AsyncJoinPass < 0)
            {
                pass.AsyncJoinPass = Math.Max(p, lastLivePass);
                _passes[p] = pass;
            }
        }

        // Propagate extended lifetimes to every transient resource touched by an async compute pass.
        int extensions = 0;
        for (int p = 0; p < _passes.Count; p++)
        {
            var pass = _passes[p];
            if (!pass.IsLive || !pass.RunsOnAsyncComputeQueue)
            {
                continue;
            }

            int forkPass = pass.AsyncForkPass;
            int joinPass = pass.AsyncJoinPass;
            int end = pass.AccessStart + pass.AccessCount;

            for (int a = pass.AccessStart; a < end; a++)
            {
                var acc = _passAccesses[a];
                if (acc.IsBuffer)
                {
                    var b = _logicalBuffers[acc.ResourceIndex];
                    if (b.Kind != ResourceKind.Transient || b.EffectiveLastPass < b.EffectiveFirstPass)
                    {
                        continue;
                    }
                    bool extended = false;
                    if (forkPass < b.EffectiveFirstPass)
                    {
                        b.EffectiveFirstPass = forkPass;
                        extended = true;
                    }
                    if (joinPass > b.EffectiveLastPass)
                    {
                        b.EffectiveLastPass = joinPass;
                        extended = true;
                    }
                    if (extended)
                    {
                        _logicalBuffers[acc.ResourceIndex] = b;
                        extensions++;
                    }
                }
                else
                {
                    var r = _logicalResources[acc.ResourceIndex];
                    if (r.Kind != ResourceKind.Transient || r.EffectiveLastPass < r.EffectiveFirstPass)
                    {
                        continue;
                    }
                    bool extended = false;
                    if (forkPass < r.EffectiveFirstPass)
                    {
                        r.EffectiveFirstPass = forkPass;
                        extended = true;
                    }
                    if (joinPass > r.EffectiveLastPass)
                    {
                        r.EffectiveLastPass = joinPass;
                        extended = true;
                    }
                    if (extended)
                    {
                        _logicalResources[acc.ResourceIndex] = r;
                        extensions++;
                    }
                }
            }
        }

        return extensions;
    }

}
