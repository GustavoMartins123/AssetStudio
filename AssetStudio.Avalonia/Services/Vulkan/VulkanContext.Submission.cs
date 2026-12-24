using System;
using System.Diagnostics;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanContext
{
    internal ulong UnfencedWaitBatchSeq
    {
        get
        {
            lock (_sync)
            {
                return _unfencedWaitBatchSeq;
            }
        }
    }

    internal bool HasPendingUnfencedWait
    {
        get
        {
            lock (_sync)
            {
                return _hasPendingUnfencedWait;
            }
        }
    }

    internal bool IsBatchSeqInFlight(ulong batchSeq)
    {
        if (batchSeq == 0)
        {
            return false;
        }
        for (int i = 0; i < CommandRingSlots; i++)
        {
            if (_slotInFlight[i] && _slotBatchSeq[i] == batchSeq)
            {
                return true;
            }
        }
        return false;
    }

    internal void WaitForBatchSeqIfInFlight(ulong batchSeq) => WaitForBatchSequence(batchSeq);

    internal void WaitForBatchSequence(ulong sequence)
    {
        if (sequence == 0)
        {
            return;
        }
        for (int i = 0; i < CommandRingSlots; i++)
        {
            if (_slotInFlight[i] && _slotBatchSeq[i] == sequence)
            {
                WaitSlotFenceIfInFlight(i);
                return;
            }
        }
    }

    internal void WaitForCoveringBatchSequence(ulong sequence)
    {
        if (sequence == 0)
        {
            if (HasPendingUnfencedWait)
            {
                WaitQueueIdle();
            }
            return;
        }

        int bestSlot = -1;
        ulong bestSeq = ulong.MaxValue;
        for (int i = 0; i < CommandRingSlots; i++)
        {
            if (!_slotInFlight[i])
            {
                continue;
            }
            ulong slotSeq = _slotBatchSeq[i];
            if (slotSeq == sequence)
            {
                WaitSlotFenceIfInFlight(i);
                return;
            }
            if (slotSeq > sequence && slotSeq < bestSeq)
            {
                bestSeq = slotSeq;
                bestSlot = i;
            }
        }

        if (bestSlot >= 0)
        {
            WaitSlotFenceIfInFlight(bestSlot);
            return;
        }

        bool needQueueWait;
        lock (_sync)
        {
            needQueueWait = _hasPendingUnfencedWait && (_unfencedWaitBatchSeq == 0 || _unfencedWaitBatchSeq >= sequence);
        }
        if (needQueueWait)
        {
            WaitQueueIdle();
        }
    }

    internal void WaitAllInFlightSubmits()
    {
        for (int i = 0; i < CommandRingSlots; i++)
        {
            WaitSlotFenceIfInFlight(i);
        }
        bool waitQueue;
        lock (_sync)
        {
            waitQueue = _hasPendingUnfencedWait;
        }
        if (waitQueue)
        {
            WaitQueueIdle();
        }
    }

    internal void WaitQueueIdle()
    {
        if (_queue != 0 && _dev.QueueWaitIdle != null)
        {
            CheckSubmissionResult(_dev.QueueWaitIdle(_queue), "vkQueueWaitIdle");
            lock (_sync)
            {
                _hasPendingUnfencedWait = false;
                _unfencedWaitBatchSeq = 0;
            }
        }
    }

    private void WaitSlotFenceIfInFlight(int slot)
    {
        if (!_slotInFlight[slot])
        {
            return;
        }
        WaitForSubmitFence(slot);
    }

    private void CompleteSlot(int slot)
    {
        ulong completedSeq = _slotBatchSeq[slot];
        _slotInFlight[slot] = false;
        _slotBatchSeq[slot] = 0;
        lock (_sync)
        {
            if (_hasPendingUnfencedWait && _unfencedWaitBatchSeq != 0 && completedSeq >= _unfencedWaitBatchSeq)
            {
                _hasPendingUnfencedWait = false;
                _unfencedWaitBatchSeq = 0;
            }
        }
        _pools.ResetTransientDescriptorPoolsForSlot(slot);
        OnSlotCompleted?.Invoke(slot, completedSeq);
    }

    private void WaitForSubmitFence(int slot)
    {
        ulong fence = _submitFences[slot];
        var profiler = ActiveProfiler;
        long start = profiler != null ? Stopwatch.GetTimestamp() : 0;
        int result = _dev.WaitForFences(_device, 1, &fence, VK_TRUE, ulong.MaxValue);
        if (profiler != null)
        {
            profiler.WaitMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        CheckSubmissionResult(result, "vkWaitForFences");
        _gpuWaitCount++;
        CompleteSlot(slot);
    }

    internal int PrepareCommandSlot()
    {
        // A draw can allocate descriptors before it begins the primary command buffer.
        // Retire the previous submission before touching any resource in this slot.
        if (!CanBeginOneShot()) WaitForSubmitFence(_activeCommandSlot);
        return _activeCommandSlot;
    }

    internal nint BeginOneShot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int slot = PrepareCommandSlot();

        nint cmd = _commandBuffers[slot];
        CheckResult(_dev.ResetCommandBuffer(cmd, 0), "vkResetCommandBuffer");
        var beginInfo = new VkCommandBufferBeginInfo
        {
            SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
            Flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT
        };
        CheckResult(_dev.BeginCommandBuffer(cmd, &beginInfo), "vkBeginCommandBuffer");
        return cmd;
    }

    internal void EndAndSubmitOneShot(ulong batchSeq = 0) =>
        EndAndSubmitOneShotWithSync(waitSemaphore: 0UL, waitStageMask: 0u, signalSemaphore: 0UL, waitForFence: true, batchSeq: batchSeq);

    internal int EndAndSubmitOneShotAsync(ulong batchSeq)
    {
        int slot = _activeCommandSlot;
        EndAndSubmitOneShotWithSync(waitSemaphore: 0UL, waitStageMask: 0u, signalSemaphore: 0UL, waitForFence: false, batchSeq: batchSeq);
        return slot;
    }

    internal bool CanBeginOneShot()
    {
        if (_submissionFailed)
            throw new InvalidOperationException("Vulkan submission failed. Recreate the device before recording more commands.");
        return TryCompleteSubmit(_activeCommandSlot, _slotBatchSeq[_activeCommandSlot]);
    }

    internal bool TryCompleteSubmit(int slot, ulong batchSeq)
    {
        if (!_slotInFlight[slot] || _slotBatchSeq[slot] != batchSeq)
        {
            return true;
        }
        ulong fence = _submitFences[slot];
        int result = _dev.WaitForFences(_device, 1, &fence, VK_TRUE, 0);
        if (result == VK_TIMEOUT)
        {
            return false;
        }
        CheckSubmissionResult(result, "vkWaitForFences(async readback)");
        CompleteSlot(slot);
        return true;
    }

    internal void PollCompletedSlots()
    {
        for (int i = 0; i < CommandRingSlots; i++)
        {
            if (_slotInFlight[i])
            {
                _ = TryCompleteSubmit(i, _slotBatchSeq[i]);
            }
        }
    }

    // Consume a binary semaphore without recording a new frame or waiting on the host.
    internal void EnqueueSemaphoreWait(ulong semaphore, ulong batchSeq = 0)
    {
        uint stage = VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
        var submit = new VkSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &semaphore,
            PWaitDstStageMask = &stage
        };
        lock (_sync)
        {
            _idleForDisposal = false;
        }
        CheckSubmissionResult(_dev.QueueSubmit(_queue, 1, &submit, 0), "vkQueueSubmit(presentation wait)");
        lock (_sync)
        {
            _hasPendingUnfencedWait = true;
            if (batchSeq != 0 && batchSeq > _unfencedWaitBatchSeq)
            {
                _unfencedWaitBatchSeq = batchSeq;
            }
        }
        _submissionCount++;
    }

    internal void EndAndSubmitOneShotWithSync(ulong waitSemaphore, uint waitStageMask, ulong signalSemaphore, bool waitForFence, ulong batchSeq = 0)
    {
        if (_submissionFailed)
            throw new InvalidOperationException("Vulkan submission failed. Recreate the device before recording more commands.");
        try
        {
            SubmitCore(waitSemaphore, waitStageMask, signalSemaphore, waitForFence, batchSeq);
        }
        catch
        {
            // Recording already advanced image layouts. No submission path can safely reuse this context.
            _submissionFailed = true;
            throw;
        }
    }

    private void SubmitCore(ulong waitSemaphore, uint waitStageMask, ulong signalSemaphore, bool waitForFence, ulong batchSeq)
    {
        int slot = _activeCommandSlot;
        nint cmd = _commandBuffers[slot];
        CheckResult(_dev.EndCommandBuffer(cmd), "vkEndCommandBuffer");

        ulong fence = _submitFences[slot];
        CheckResult(_dev.ResetFences(_device, 1, &fence), "vkResetFences");

        ulong localWaitSem = waitSemaphore;
        uint localWaitStage = waitStageMask != 0 ? waitStageMask : VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
        ulong localSignalSem = signalSemaphore;

        var submit = new VkSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
            WaitSemaphoreCount = localWaitSem != 0 ? 1u : 0u,
            PWaitSemaphores = localWaitSem != 0 ? &localWaitSem : null,
            PWaitDstStageMask = localWaitSem != 0 ? &localWaitStage : null,
            CommandBufferCount = 1,
            PCommandBuffers = &cmd,
            SignalSemaphoreCount = localSignalSem != 0 ? 1u : 0u,
            PSignalSemaphores = localSignalSem != 0 ? &localSignalSem : null
        };
        lock (_sync)
        {
            _idleForDisposal = false;
        }
        CheckResult(_dev.QueueSubmit(_queue, 1, &submit, fence), "vkQueueSubmit");
        _submissionCount++;

        _slotBatchSeq[slot] = batchSeq;
        if (waitForFence)
        {
            WaitForSubmitFence(slot);
        }
        else
        {
            _slotInFlight[slot] = true;
            _activeCommandSlot = (slot + 1) % CommandRingSlots;
        }
    }

    internal void ExecuteOneShot(Action<nint> recordCommands)
    {
        nint cmd = BeginOneShot();
        recordCommands(cmd);
        EndAndSubmitOneShot();
    }

    internal void CheckSubmissionResult(int result, string operation)
    {
        if (result == VK_SUCCESS) return;
        _submissionFailed = true;
        CheckResult(result, operation);
    }
}
