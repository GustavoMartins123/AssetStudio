using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>Owns the async compute lane and keeps its descriptor sets alive until the queue fence signals.</summary>
internal sealed class VulkanComputeSubmission(VulkanContext context) : IDisposable
{
    private VulkanCommandLane? _lane;
    private ulong _bufferSequence;
    internal bool IsPending { get; private set; }
    internal readonly List<(ulong Pool, ulong Set)> AllocatedSets = new();

    // The compute fence is independent of the graphics command slots. Each attempt, including a
    // failed descriptor resolution, gets a distinct sequence so old references cannot become live.
    internal ulong BeginBufferTracking() => ++_bufferSequence;
    internal ulong PendingBufferSequence => IsPending ? _bufferSequence : 0;

    internal nint Begin()
    {
        _lane ??= new VulkanCommandLane(context, secondary: false);
        _lane.Begin();
        return _lane.Command;
    }

    internal void Submit()
    {
        _lane!.End();
        _lane.SubmitCompute();
        IsPending = true;
    }

    internal void Wait()
    {
        if (!IsPending) return;
        _lane!.Wait();
        IsPending = false;
        ReleaseUnsubmittedSets();
    }

    internal void ReleaseUnsubmittedSets()
    {
        if (IsPending) return;
        foreach (var (pool, set) in AllocatedSets)
            context.FreeDescriptorSet(pool, set);
        AllocatedSets.Clear();
    }

    internal void ReleaseAfterDeviceIdle()
    {
        IsPending = false;
        ReleaseUnsubmittedSets();
        _lane?.ReleaseAfterDeviceIdle();
        _lane = null;
    }

    public void Dispose()
    {
        try
        {
            Wait();
        }
        finally
        {
            ReleaseAfterDeviceIdle();
        }
    }
}
