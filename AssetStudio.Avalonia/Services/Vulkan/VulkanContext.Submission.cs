using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed unsafe partial class VulkanContext
{
    private Exception? _submissionFailure;

    private void RequireHealthySubmission()
    {
        if (Volatile.Read(ref _submissionFailure) is { } cause)
            throw new InvalidOperationException("Vulkan submission failed. Recreate the device before recording more commands.", cause);
        if (_submissionFailed)
            throw new InvalidOperationException("Vulkan submission failed. Recreate the device before recording more commands.");
    }

    internal void MarkSubmissionFailed(Exception error, string operation)
    {
        if (!error.Data.Contains("Vulkan.Submission")) error.Data["Vulkan.Submission"] = operation;
        Interlocked.CompareExchange(ref _submissionFailure, error, null);
        _submissionFailed = true;
    }

    private readonly List<ulong> _pendingBinaryWaits = new(8);
    private readonly ulong[] _slotTimelineValue;
    private readonly ulong[] _slotCoveredWaitSeq;
    private readonly ulong[] _transferSlotTimelineValue;
    private ulong _graphicsTimelineSemaphore;
    private ulong _transferTimelineSemaphore;
    private ulong _computeTimelineSemaphore;
    private ulong _graphicsTimelineSubmitted;
    private ulong _graphicsTimelineCompleted;
    private ulong _transferTimelineSubmitted;
    private ulong _computeTimelineSubmitted;
    private ulong _pendingTransferTimelineWaitValue;
    private ulong _pendingComputeTimelineWaitValue;
    private ulong _pendingComputeWaitStageMask;
    private ulong _completedGraphicsBatchSeq;
    private bool _notifyingSlotCompletion;
    private long _transferSubmissionCount;
    private bool _timelineSyncEnabled;
    private bool _prePassTransferOpen;
    private int _prePassTransferSlot;
    private nint _prePassTransferCmd;
    private nint _pendingInlinePrePassCmd;

    internal bool UsesTimelineSync => _timelineSyncEnabled && _graphicsTimelineSemaphore != 0;
    internal ulong GraphicsTimelineSemaphore => _graphicsTimelineSemaphore;
    internal ulong TransferTimelineSemaphore => _transferTimelineSemaphore;
    internal ulong ComputeTimelineSemaphore => _computeTimelineSemaphore;
    internal ulong CurrentGraphicsTimelineSubmitted => _graphicsTimelineSubmitted;
    internal long TransferSubmissionCount => _transferSubmissionCount;
    internal long WaitTicks { get; private set; }
    internal long ImmediateSubmitCompletions { get; private set; }
    internal long SubmitProbeTicks { get; private set; }
    internal long SubmitProbes { get; private set; }
    internal long SubmitSpinCompletions { get; private set; }
    internal long GraphicsQueueSubmitTicks { get; private set; }
    internal long ComputeQueueSubmitTicks { get; private set; }
    internal long TransferQueueSubmitTicks { get; private set; }
    internal long GraphicsQueueSubmissions { get; private set; }
    internal long ComputeQueueSubmissions { get; private set; }
    internal long TransferQueueSubmissions { get; private set; }
    internal long ComputeSemaphoreWaits { get; private set; }
    internal long SynchronizationOnlySubmissions { get; private set; }

    internal VulkanSubmissionJournal? SubmissionJournal { get; set; }

    internal void RecordGraphicsSubmit(long start, uint commands, int waits, string reason,
        ulong batch = 0, ulong signal = 0, ulong transfer = 0, ulong compute = 0)
    {
        long elapsed = Stopwatch.GetTimestamp() - start;
        GraphicsQueueSubmitTicks += elapsed;
        SubmissionJournal?.Complete("graphics", GraphicsQueueSubmissions + 1, reason, commands, waits,
            elapsed, batch, signal, transfer: transfer, compute: compute);
        GraphicsQueueSubmissions++;
        GraphicsSemaphoreWaits += waits;
        PrimaryCommandBuffers += commands;
        if (commands == 0) SynchronizationOnlySubmissions++;
    }

    internal void RecordComputeSubmit(long start, int waits, ulong signal = 0, ulong graphics = 0)
    {
        if (signal != 0) _computeTimelineSubmitted = signal;
        long elapsed = Stopwatch.GetTimestamp() - start;
        ComputeQueueSubmitTicks += elapsed;
        SubmissionJournal?.Complete("compute", ComputeQueueSubmissions + 1, "compute", 1, waits, elapsed,
            signal: signal, graphics: graphics);
        ComputeQueueSubmissions++;
        ComputeSemaphoreWaits += waits;
    }

    internal long GraphicsSemaphoreWaits { get; private set; }
    internal long PrimaryCommandBuffers { get; private set; }

    internal void RecordCompletedWait(long start, string reason, string primitive,
        ulong target = 0, string completion = "wait")
    {
        long elapsed = Stopwatch.GetTimestamp() - start;
        SubmissionJournal?.RecordHostWait(reason, primitive, target, completion, elapsed);
        WaitTicks += elapsed;
        _gpuWaitCount++;
        if (ActiveProfiler is { } profiler)
            profiler.WaitMilliseconds += elapsed * (1000.0 / Stopwatch.Frequency);
    }
    internal bool HasPendingPrePassTransfers => _prePassTransferOpen || _pendingInlinePrePassCmd != 0;

    internal ulong RecordingTransferValue =>
        _prePassTransferOpen && HasDedicatedTransferQueue && UsesTimelineSync && _transferTimelineSemaphore != 0
            ? checked(_transferTimelineSubmitted + 1)
            : throw new InvalidOperationException("No dedicated timeline transfer is recording.");

    internal void SubmitTransferForRetirement(ulong value)
    {
        if (value > _transferTimelineSubmitted)
            FlushPrePassTransfersBeforeGraphics();
        if (value > _transferTimelineSubmitted)
            throw new InvalidOperationException("The transfer was not submitted.");
    }

    internal ulong CompletedTransferValue
    {
        get
        {
            ulong completed = 0;
            CheckSubmissionResult(_dev.GetSemaphoreCounterValue(_device, _transferTimelineSemaphore, &completed),
                "vkGetSemaphoreCounterValue(transfer-retirement)");
            return completed;
        }
    }

    internal void WaitForRetiredTransfer(ulong value)
    {
        if (value == 0) return;
        if (value > _transferTimelineSubmitted || _transferTimelineSemaphore == 0)
            throw new InvalidOperationException("Cannot wait for an unsubmitted transfer.");
        WaitForTimelineSemaphoreValue(_transferTimelineSemaphore, value, "vkWaitSemaphores(transfer-retirement)", "transfer-retirement");
    }

    internal bool IsTransferSlotInUse(int slot)
    {
        if ((uint)slot >= (uint)CommandSlotCount)
        {
            return false;
        }
        if ((_prePassTransferOpen || _pendingInlinePrePassCmd != 0) && _prePassTransferSlot == slot)
        {
            return true;
        }
        ulong transferVal = _transferSlotTimelineValue[slot];
        if (transferVal == 0UL)
        {
            return false;
        }
        if (_disposed || _device == 0 || _transferTimelineSemaphore == 0 || _dev.GetSemaphoreCounterValue == null)
        {
            return false;
        }
        ulong current = 0;
        int res = _dev.GetSemaphoreCounterValue(_device, _transferTimelineSemaphore, &current);
        if (res != VK_SUCCESS)
        {
            return true;
        }
        if (current >= transferVal)
        {
            _transferSlotTimelineValue[slot] = 0UL;
            return false;
        }
        return true;
    }

    internal ulong CompletedGraphicsSequence
    {
        get
        {
            PollCompletedSlots();
            return _completedGraphicsBatchSeq;
        }
    }

    internal bool IsTimelineSequenceInFlight(ulong sequence)
    {
        if (sequence == 0)
        {
            return false;
        }
        if (sequence <= _completedGraphicsBatchSeq)
        {
            return false;
        }
        PollCompletedSlots();
        return IsBatchSeqInFlight(sequence);
    }

    internal void EnableTimelineSync()
    {
        if (_timelineSyncEnabled || _disposed || _device == 0)
        {
            return;
        }
        if (!Capabilities.SupportsTimelineSemaphore ||
            !Capabilities.SupportsSynchronization2 ||
            _dev.QueueSubmit2 == null ||
            _dev.WaitSemaphores == null ||
            _dev.GetSemaphoreCounterValue == null)
        {
            return;
        }

        lock (_sync)
        {
            if (_timelineSyncEnabled || _disposed || _device == 0)
            {
                return;
            }

            ulong gfxSem = 0;
            ulong xferSem = 0;
            ulong cmpSem = 0;
            try
            {
                gfxSem = CreateTimelineSemaphore("vkCreateSemaphore(graphics-timeline)");
                if (HasDedicatedTransferQueue)
                {
                    xferSem = CreateTimelineSemaphore("vkCreateSemaphore(transfer-timeline)");
                }
                if (Capabilities.AsyncCompute)
                {
                    cmpSem = CreateTimelineSemaphore("vkCreateSemaphore(compute-timeline)");
                }

                _graphicsTimelineSemaphore = gfxSem;
                _transferTimelineSemaphore = xferSem;
                _computeTimelineSemaphore = cmpSem;
                _timelineSyncEnabled = true;
            }
            catch
            {
                if (cmpSem != 0) _dev.DestroySemaphore(_device, cmpSem, null);
                if (xferSem != 0) _dev.DestroySemaphore(_device, xferSem, null);
                if (gfxSem != 0) _dev.DestroySemaphore(_device, gfxSem, null);
                throw;
            }
        }
    }

    private ulong CreateTimelineSemaphore(string operation)
    {
        var typeInfo = new VkSemaphoreTypeCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_SEMAPHORE_TYPE_CREATE_INFO,
            SemaphoreType = VK_SEMAPHORE_TYPE_TIMELINE,
            InitialValue = 0UL
        };
        var createInfo = new VkSemaphoreCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_SEMAPHORE_CREATE_INFO,
            PNext = &typeInfo
        };
        ulong sem = 0;
        CheckResult(_dev.CreateSemaphore(_device, &createInfo, null, &sem), operation);
        return sem;
    }

    internal void ReleaseSubmissionSyncObjectsAfterDeviceIdle()
    {
        lock (_sync)
        {
            _timelineSyncEnabled = false;
            _pendingBinaryWaits.Clear();
            _hasPendingUnfencedWait = false;
            _unfencedWaitBatchSeq = 0;
            _prePassTransferOpen = false;
            _prePassTransferCmd = 0;
            _pendingInlinePrePassCmd = 0;
            _pendingTransferTimelineWaitValue = 0;
            _pendingComputeTimelineWaitValue = 0;
            _pendingComputeWaitStageMask = 0;
            _graphicsTimelineSubmitted = 0;
            _graphicsTimelineCompleted = 0;
            _transferTimelineSubmitted = 0;
            _computeTimelineSubmitted = 0;
            _completedGraphicsBatchSeq = 0;
            Array.Clear(_slotTimelineValue);
            Array.Clear(_slotCoveredWaitSeq);
            Array.Clear(_transferSlotTimelineValue);

            if (_device != 0)
            {
                if (_computeTimelineSemaphore != 0)
                {
                    _dev.DestroySemaphore(_device, _computeTimelineSemaphore, null);
                    _computeTimelineSemaphore = 0;
                }
                if (_transferTimelineSemaphore != 0)
                {
                    _dev.DestroySemaphore(_device, _transferTimelineSemaphore, null);
                    _transferTimelineSemaphore = 0;
                }
                if (_graphicsTimelineSemaphore != 0)
                {
                    _dev.DestroySemaphore(_device, _graphicsTimelineSemaphore, null);
                    _graphicsTimelineSemaphore = 0;
                }
            }
        }
    }

    internal ulong NextComputeTimelineSignalValue => checked(_computeTimelineSubmitted + 1);

    internal void CoverPendingComputeConsumers(ulong signal)
    {
        // After host retirement no per-resource consumer can widen this wait.
        // A submitted wait has already been removed from the pending batch.
        if (signal != 0 && _pendingComputeTimelineWaitValue == signal)
            _pendingComputeWaitStageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT;
    }

    internal void QueueGraphicsWaitOnComputeTimeline(ulong computeTimelineValue, ulong waitStageMask)
    {
        if (computeTimelineValue == 0)
        {
            return;
        }
        if (computeTimelineValue > _pendingComputeTimelineWaitValue)
        {
            _pendingComputeTimelineWaitValue = computeTimelineValue;
        }
        _pendingComputeWaitStageMask |= waitStageMask != 0UL
            ? waitStageMask
            : VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT;
    }

    internal bool TryPollComputeTimelineValue(ulong targetValue)
    {
        if (targetValue == 0 || _computeTimelineSemaphore == 0 || _dev.GetSemaphoreCounterValue == null)
        {
            return true;
        }
        ulong current = 0;
        int res = _dev.GetSemaphoreCounterValue(_device, _computeTimelineSemaphore, &current);
        CheckSubmissionResult(res, "vkGetSemaphoreCounterValue(compute)");
        // A host observation cannot replace a semaphore memory dependency between queues.
        return current >= targetValue;
    }

    internal void WaitForComputeTimelineValue(ulong targetValue)
    {
        if (targetValue == 0 || _computeTimelineSemaphore == 0 || _dev.WaitSemaphores == null)
        {
            return;
        }
        if (TryPollComputeTimelineValue(targetValue))
        {
            return;
        }
        ulong sem = _computeTimelineSemaphore;
        ulong val = targetValue;
        var waitInfo = new VkSemaphoreWaitInfo
        {
            SType = VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO,
            SemaphoreCount = 1,
            PSemaphores = &sem,
            PValues = &val
        };
        SubmissionJournal?.ReserveHostWait();
        long start = Stopwatch.GetTimestamp();
        int res = _dev.WaitSemaphores(_device, &waitInfo, ulong.MaxValue);
        CheckSubmissionResult(res, "vkWaitSemaphores(compute)");
        RecordCompletedWait(start, "compute", "timeline", targetValue);
    }

    internal nint BeginPrePassTransferCommandBuffer()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_prePassTransferOpen)
        {
            return _prePassTransferCmd;
        }

        int slot = PrepareCommandSlot();
        if (HasDedicatedTransferQueue && UsesTimelineSync && _transferTimelineSemaphore != 0)
        {
            ulong prevTransferVal = _transferSlotTimelineValue[slot];
            if (prevTransferVal != 0)
            {
                WaitForTimelineSemaphoreValue(_transferTimelineSemaphore, prevTransferVal, "vkWaitSemaphores(transfer)", "transfer-slot");
                _transferSlotTimelineValue[slot] = 0;
            }
        }

        if (_transferCommandPools[slot] != 0 && _transferCommandBuffers[slot] != 0)
        {
            ResetTransferCommandPool(slot);
            nint cmd = _transferCommandBuffers[slot];
            var beginInfo = new VkCommandBufferBeginInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
                Flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT
            };
            CheckSubmissionResult(_dev.BeginCommandBuffer(cmd, &beginInfo), "vkBeginCommandBuffer(transfer)");
            _prePassTransferOpen = true;
            _prePassTransferSlot = slot;
            _prePassTransferCmd = cmd;
            return cmd;
        }

        return GetPrimaryCommandBufferForSlot(slot);
    }

    internal void FlushPrePassTransfersBeforeGraphics()
    {
        if (!_prePassTransferOpen || _prePassTransferCmd == 0)
        {
            return;
        }

        nint cmd = _prePassTransferCmd;
        int slot = _prePassTransferSlot;
        _prePassTransferOpen = false;
        _prePassTransferCmd = 0;

        CheckSubmissionResult(_dev.EndCommandBuffer(cmd), "vkEndCommandBuffer(transfer)");

        if (HasDedicatedTransferQueue && UsesTimelineSync && _transferTimelineSemaphore != 0)
        {
            ulong signalVal = checked(_transferTimelineSubmitted + 1);
            var cmdInfo = new VkCommandBufferSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO,
                CommandBuffer = cmd
            };
            var signalInfo = new VkSemaphoreSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                Semaphore = _transferTimelineSemaphore,
                Value = signalVal,
                // The release of queue-family ownership must finish before the signal.
                StageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT
            };
            var submit2 = new VkSubmitInfo2
            {
                SType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2,
                CommandBufferInfoCount = 1,
                PCommandBufferInfos = &cmdInfo,
                SignalSemaphoreInfoCount = 1,
                PSignalSemaphoreInfos = &signalInfo
            };
            lock (_sync)
            {
                _idleForDisposal = false;
            }
            SubmissionJournal?.Reserve();
            long submitStart = Stopwatch.GetTimestamp();
            CheckSubmissionResult(_dev.QueueSubmit2(_transferQueue, 1, &submit2, 0UL), "vkQueueSubmit2(transfer)");
            _transferTimelineSubmitted = signalVal;
            long elapsed = Stopwatch.GetTimestamp() - submitStart;
            TransferQueueSubmitTicks += elapsed;
            SubmissionJournal?.Complete("transfer", TransferQueueSubmissions + 1, "upload", 1, 0, elapsed, signal: signalVal);
            TransferQueueSubmissions++;
            _transferSubmissionCount++;
            _transferSlotTimelineValue[slot] = signalVal;
            _pendingTransferTimelineWaitValue = signalVal;
            return;
        }

        _pendingInlinePrePassCmd = cmd;
    }

    internal void AbandonPrePassTransferCommandBuffer()
    {
        if (_prePassTransferOpen && _prePassTransferCmd != 0)
        {
            _ = _dev.EndCommandBuffer(_prePassTransferCmd);
        }
        _prePassTransferOpen = false;
        _prePassTransferCmd = 0;
        _pendingInlinePrePassCmd = 0;
    }

    public void WaitForPendingTransferTimeline()
    {
        if (_disposed || _device == 0)
        {
            return;
        }
        if (_prePassTransferOpen)
        {
            FlushPrePassTransfersBeforeGraphics();
        }

        if (_pendingInlinePrePassCmd != 0)
        {
            nint inlineCmd = _pendingInlinePrePassCmd;
            _pendingInlinePrePassCmd = 0;
            SubmitAndWaitStandaloneCommandBuffer(inlineCmd);
        }

        // Retiring staging on the host cannot consume the GPU memory dependency.
        // Every dedicated transfer is registered in its slot after a successful submit.
        ulong lastOutstanding = 0;
        foreach (ulong value in _transferSlotTimelineValue)
            lastOutstanding = Math.Max(lastOutstanding, value);
        if (lastOutstanding == 0) return;
        if (!UsesTimelineSync || _transferTimelineSemaphore == 0)
            throw new InvalidOperationException("An outstanding transfer has no timeline semaphore.");
        WaitForTimelineSemaphoreValue(_transferTimelineSemaphore, lastOutstanding, "vkWaitSemaphores(transfer-destroy)", "transfer-destroy");
        Array.Clear(_transferSlotTimelineValue);
    }

    private void SubmitAndWaitStandaloneCommandBuffer(nint cmd)
    {
        const string label = "transfer-destroy";
        lock (_sync)
        {
            _idleForDisposal = false;
        }
        if (UsesTimelineSync)
        {
            ulong signalVal = checked(_graphicsTimelineSubmitted + 1);
            var cmdInfo = new VkCommandBufferSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO,
                CommandBuffer = cmd
            };
            var signalInfo = new VkSemaphoreSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                Semaphore = _graphicsTimelineSemaphore,
                Value = signalVal,
                StageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT
            };
            var submit2 = new VkSubmitInfo2
            {
                SType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2,
                CommandBufferInfoCount = 1,
                PCommandBufferInfos = &cmdInfo,
                SignalSemaphoreInfoCount = 1,
                PSignalSemaphoreInfos = &signalInfo
            };
            SubmissionJournal?.Reserve();
            long submitStart = Stopwatch.GetTimestamp();
            CheckSubmissionResult(_dev.QueueSubmit2(_queue, 1, &submit2, 0UL), "vkQueueSubmit2(transfer-destroy)");
            _graphicsTimelineSubmitted = signalVal;
            RecordGraphicsSubmit(submitStart, 1, 0, label, signal: signalVal);
            _transferSubmissionCount++;
            WaitForTimelineSemaphoreValue(_graphicsTimelineSemaphore, signalVal, "vkWaitSemaphores(transfer-destroy)", label);
            return;
        }

        var fenceInfo = new VkFenceCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO
        };
        ulong tempFence = 0;
        CheckResult(_dev.CreateFence(_device, &fenceInfo, null, &tempFence), "vkCreateFence(transfer-destroy)");
        try
        {
            nint localCmd = cmd;
            var submit = new VkSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                CommandBufferCount = 1,
                PCommandBuffers = &localCmd
            };
            SubmissionJournal?.Reserve();
            long submitStart = Stopwatch.GetTimestamp();
            CheckSubmissionResult(_dev.QueueSubmit(_queue, 1, &submit, tempFence), "vkQueueSubmit(transfer-destroy)");
            RecordGraphicsSubmit(submitStart, 1, 0, label);
            _transferSubmissionCount++;

            SubmissionJournal?.ReserveHostWait();
            long start = Stopwatch.GetTimestamp();
            int waitRes = _dev.WaitForFences(_device, 1, &tempFence, VK_TRUE, ulong.MaxValue);
            CheckSubmissionResult(waitRes, "vkWaitForFences(transfer-destroy)");
            RecordCompletedWait(start, label, "fence");
        }
        finally
        {
            if (tempFence != 0)
            {
                _dev.DestroyFence(_device, tempFence, null);
            }
        }
    }

    private nint GetPrimaryCommandBufferForSlot(int slot) =>
        _slotCommandBuffers[slot] != 0 ? _slotCommandBuffers[slot] : _commandBuffers[slot];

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
                return _hasPendingUnfencedWait || _pendingBinaryWaits.Count > 0;
            }
        }
    }

    internal bool IsBatchSeqInFlight(ulong batchSeq)
    {
        if (batchSeq == 0)
        {
            return false;
        }
        for (int i = 0; i < CommandSlotCount; i++)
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
        if (UsesTimelineSync)
        {
            PollTimelineCompletions();
            if (sequence <= _completedGraphicsBatchSeq)
            {
                return;
            }
        }
        for (int i = 0; i < CommandSlotCount; i++)
        {
            if (_slotInFlight[i] && _slotBatchSeq[i] == sequence)
            {
                WaitSlotFenceIfInFlight(i, "resource-reuse");
                return;
            }
        }
    }

    internal void WaitForCoveringBatchSequence(ulong sequence)
    {
        bool hasQueuedBinaryWaits;
        lock (_sync)
        {
            hasQueuedBinaryWaits = _pendingBinaryWaits.Count > 0;
        }
        if (hasQueuedBinaryWaits)
        {
            DrainQueuedBinaryWaitsWithTrackedSubmit(waitForCompletion: true, sequence);
        }

        if (sequence == 0)
        {
            if (HasPendingUnfencedWait)
            {
                WaitAllInFlightSubmits();
            }
            return;
        }

        if (UsesTimelineSync)
        {
            PollTimelineCompletions();
        }

        int bestSlot = -1;
        ulong bestSeq = ulong.MaxValue;
        for (int i = 0; i < CommandSlotCount; i++)
        {
            if (!_slotInFlight[i])
            {
                continue;
            }
            ulong slotSeq = _slotBatchSeq[i];
            if (slotSeq == sequence)
            {
                WaitSlotFenceIfInFlight(i, "covering-batch");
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
            WaitSlotFenceIfInFlight(bestSlot, "covering-batch");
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
        bool hasQueuedBinaryWaits;
        lock (_sync)
        {
            hasQueuedBinaryWaits = _pendingBinaryWaits.Count > 0;
        }
        if (hasQueuedBinaryWaits)
        {
            DrainQueuedBinaryWaitsWithTrackedSubmit(waitForCompletion: true, batchSeq: 0);
        }

        if (UsesTimelineSync && _graphicsTimelineSubmitted > _graphicsTimelineCompleted)
        {
            WaitForTimelineSemaphoreValue(_graphicsTimelineSemaphore, _graphicsTimelineSubmitted, "vkWaitSemaphores(all)", "drain-graphics");
            PollTimelineCompletions();
        }
        for (int i = 0; i < CommandSlotCount; i++)
        {
            WaitSlotFenceIfInFlight(i, "drain-graphics");
        }

        if (_transferTimelineSemaphore != 0 && _transferTimelineSubmitted > 0)
        {
            WaitForTimelineSemaphoreValue(_transferTimelineSemaphore, _transferTimelineSubmitted, "vkWaitSemaphores(transfer-all)", "drain-transfer");
            Array.Clear(_transferSlotTimelineValue);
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
            SubmissionJournal?.ReserveHostWait();
            long start = Stopwatch.GetTimestamp();
            CheckSubmissionResult(_dev.QueueWaitIdle(_queue), "vkQueueWaitIdle");
            RecordCompletedWait(start, "unfenced-wait", "queue-idle");
            lock (_sync)
            {
                _hasPendingUnfencedWait = false;
                _unfencedWaitBatchSeq = 0;
            }
        }
    }

    private void WaitForTimelineSemaphoreValue(ulong semaphore, ulong targetValue, string operation,
        string reason, bool synchronousSubmit = false)
    {
        if (targetValue == 0 || semaphore == 0)
        {
            return;
        }
        var waitInfo = new VkSemaphoreWaitInfo
        {
            SType = VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO,
            SemaphoreCount = 1,
            PSemaphores = &semaphore,
            PValues = &targetValue
        };
        ulong current = 0;
        SubmissionJournal?.ReserveHostWait();
        long probeStart = synchronousSubmit ? Stopwatch.GetTimestamp() : 0;
        CheckSubmissionResult(_dev.GetSemaphoreCounterValue(_device, semaphore, &current), "vkGetSemaphoreCounterValue");
        if (synchronousSubmit)
        {
            if (current >= targetValue)
            {
                // The counter tells us that the wait can complete immediately. Still perform
                // the host wait for the submitted work before exposing the readback memory.
                CheckSubmissionResult(_dev.WaitSemaphores(_device, &waitInfo, ulong.MaxValue), operation);
                _gpuWaitCount++;
                ImmediateSubmitCompletions++;
                SubmissionJournal?.RecordHostWait(reason, "timeline", targetValue, "immediate", Stopwatch.GetTimestamp() - probeStart);
            }
            SubmitProbeTicks += Stopwatch.GetTimestamp() - probeStart;
            SubmitProbes++;
        }
        if (semaphore == _graphicsTimelineSemaphore && current > _graphicsTimelineCompleted)
            _graphicsTimelineCompleted = current;
        if (current >= targetValue)
            return;

        long start = Stopwatch.GetTimestamp();

        // Brief user-mode adaptive pause poll on the mapped timeline counter before entering a kernel wait.
        var spin = new SpinWait();
        while (!spin.NextSpinWillYield)
        {
            spin.SpinOnce();
            CheckSubmissionResult(_dev.GetSemaphoreCounterValue(_device, semaphore, &current), "vkGetSemaphoreCounterValue");
            if (current >= targetValue)
            {
                if (synchronousSubmit)
                {
                    // Complete the host wait even if the timeline advanced during polling.
                    CheckSubmissionResult(_dev.WaitSemaphores(_device, &waitInfo, ulong.MaxValue), operation);
                    SubmitSpinCompletions++;
                }
                RecordCompletedWait(start, reason, "timeline", targetValue, "spin");
                if (semaphore == _graphicsTimelineSemaphore && current > _graphicsTimelineCompleted)
                {
                    _graphicsTimelineCompleted = current;
                }
                return;
            }
        }

        int res = _dev.WaitSemaphores(_device, &waitInfo, ulong.MaxValue);
        CheckSubmissionResult(res, operation);
        RecordCompletedWait(start, reason, "timeline", targetValue);
        if (semaphore == _graphicsTimelineSemaphore && targetValue > _graphicsTimelineCompleted)
        {
            _graphicsTimelineCompleted = targetValue;
        }
    }

    private void WaitSlotFenceIfInFlight(int slot, string reason)
    {
        if (!_slotInFlight[slot])
        {
            return;
        }
        WaitForSubmitFence(slot, reason);
    }

    private void CompleteSlot(int slot)
    {
        ulong completedSeq = _slotBatchSeq[slot];
        ulong coveredWaitSeq = _slotCoveredWaitSeq[slot];
        _slotInFlight[slot] = false;
        _slotBatchSeq[slot] = 0;
        _slotTimelineValue[slot] = 0;
        _slotCoveredWaitSeq[slot] = 0;
        if (completedSeq > _completedGraphicsBatchSeq)
        {
            _completedGraphicsBatchSeq = completedSeq;
        }
        ulong effectiveSeq = Math.Max(completedSeq, coveredWaitSeq);
        lock (_sync)
        {
            if (_hasPendingUnfencedWait &&
                _pendingBinaryWaits.Count == 0 &&
                (_unfencedWaitBatchSeq == 0 || effectiveSeq >= _unfencedWaitBatchSeq))
            {
                _hasPendingUnfencedWait = false;
                _unfencedWaitBatchSeq = 0;
            }
        }
        _pools.ResetTransientDescriptorPoolsForSlot(slot);
        // The retirement callback queries CompletedGraphicsSequence. Recursing into another
        // slot's callback would mutate the same upload and descriptor retirement lists.
        _notifyingSlotCompletion = true;
        try
        {
            OnSlotCompleted?.Invoke(slot, completedSeq);
        }
        finally
        {
            _notifyingSlotCompletion = false;
        }
    }

    private void PollTimelineCompletions()
    {
        if (!UsesTimelineSync)
        {
            return;
        }
        bool anyTimelineInFlight = false;
        bool anyLegacyInFlight = false;
        for (int i = 0; i < CommandSlotCount; i++)
        {
            if (!_slotInFlight[i])
            {
                continue;
            }
            if (_slotTimelineValue[i] != 0)
            {
                anyTimelineInFlight = true;
            }
            else
            {
                anyLegacyInFlight = true;
            }
        }
        if (!anyTimelineInFlight && !anyLegacyInFlight)
        {
            return;
        }

        if (anyTimelineInFlight)
        {
            ulong completed = 0;
            int res = _dev.GetSemaphoreCounterValue(_device, _graphicsTimelineSemaphore, &completed);
            CheckSubmissionResult(res, "vkGetSemaphoreCounterValue(graphics)");
            if (completed > _graphicsTimelineCompleted)
            {
                _graphicsTimelineCompleted = completed;
            }
        }

        RetireObservedSlots();
    }

    private void RetireObservedSlots()
    {
        for (int i = 0; i < CommandSlotCount; i++)
        {
            if (!_slotInFlight[i])
            {
                continue;
            }
            ulong slotTimeline = _slotTimelineValue[i];
            if (slotTimeline != 0)
            {
                if (slotTimeline <= _graphicsTimelineCompleted)
                {
                    CompleteSlot(i);
                }
            }
            else
            {
                ulong fence = _submitFences[i];
                int fenceRes = _dev.WaitForFences(_device, 1, &fence, VK_TRUE, 0);
                if (fenceRes == VK_SUCCESS)
                {
                    CompleteSlot(i);
                }
                else if (fenceRes != VK_TIMEOUT)
                {
                    CheckSubmissionResult(fenceRes, "vkWaitForFences(mixed-slot)");
                }
            }
        }
    }

    private void WaitForSubmitFence(int slot, string reason)
    {
        ulong targetVal = _slotTimelineValue[slot];
        if (UsesTimelineSync && targetVal != 0)
        {
            WaitForTimelineSemaphoreValue(_graphicsTimelineSemaphore, targetVal, "vkWaitSemaphores(graphics)", reason);
            CompleteSlot(slot);
            return;
        }

        ulong fence = _submitFences[slot];
        SubmissionJournal?.ReserveHostWait();
        long start = Stopwatch.GetTimestamp();
        int result = _dev.WaitForFences(_device, 1, &fence, VK_TRUE, ulong.MaxValue);
        CheckSubmissionResult(result, "vkWaitForFences");
        RecordCompletedWait(start, reason, "fence", _slotBatchSeq[slot]);
        CompleteSlot(slot);
    }

    internal int PrepareCommandSlot()
    {
        // A draw can allocate descriptors before it begins the primary command buffer.
        // Retire the previous submission before touching any resource in this slot.
        if (!CanBeginOneShot()) WaitForSubmitFence(_activeCommandSlot, "command-slot");
        return _activeCommandSlot;
    }

    internal nint BeginOneShot()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int slot = PrepareCommandSlot();

        nint cmd;
        if (_slotCommandPools[slot] != 0 && _slotCommandBuffers[slot] != 0)
        {
            ResetSlotCommandPool(slot);
            cmd = _slotCommandBuffers[slot];
        }
        else
        {
            cmd = _commandBuffers[slot];
            CheckSubmissionResult(_dev.ResetCommandBuffer(cmd, 0), "vkResetCommandBuffer");
        }
        var beginInfo = new VkCommandBufferBeginInfo
        {
            SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO,
            Flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT
        };
        CheckSubmissionResult(_dev.BeginCommandBuffer(cmd, &beginInfo), "vkBeginCommandBuffer");
        return cmd;
    }

    internal void EndAndSubmitOneShot(ulong batchSeq = 0) =>
        EndAndSubmitOneShotWithSync(waitSemaphore: 0UL, waitStageMask: 0u, signalSemaphore: 0UL, waitForFence: true, batchSeq: batchSeq);

    internal (int Slot, ulong Signal) EndAndSubmitOneShotAsync(ulong batchSeq)
    {
        int slot = _activeCommandSlot;
        EndAndSubmitOneShotWithSync(waitSemaphore: 0UL, waitStageMask: 0u, signalSemaphore: 0UL, waitForFence: false, batchSeq: batchSeq);
        return (slot, _slotTimelineValue[slot]);
    }

    internal bool TryAcquireReadbackForHost(int slot, ulong batchSeq, ulong signal)
    {
        RequireHealthySubmission();
        if (signal == 0)
            return TryCompleteSubmit(slot, batchSeq);

        // A later frame may already own the command slot. Acquire the original
        // copy's signal without blocking the compositor on any subsequent work.
        ulong semaphore = _graphicsTimelineSemaphore;
        var info = new VkSemaphoreWaitInfo
        {
            SType = VK_STRUCTURE_TYPE_SEMAPHORE_WAIT_INFO,
            SemaphoreCount = 1,
            PSemaphores = &semaphore,
            PValues = &signal
        };
        int result = _dev.WaitSemaphores(_device, &info, 0);
        if (result == VK_TIMEOUT) return false;
        CheckSubmissionResult(result, "vkWaitSemaphores(async readback)");
        if (signal > _graphicsTimelineCompleted)
            _graphicsTimelineCompleted = signal;
        if (_slotInFlight[slot] && _slotBatchSeq[slot] == batchSeq)
            RetireObservedSlots();
        return true;
    }

    internal bool CanBeginOneShot()
    {
        RequireHealthySubmission();
        return TryCompleteSubmit(_activeCommandSlot, _slotBatchSeq[_activeCommandSlot]);
    }

    internal bool TryCompleteSubmit(int slot, ulong batchSeq)
    {
        if (!_slotInFlight[slot] || _slotBatchSeq[slot] != batchSeq)
        {
            return true;
        }
        if (UsesTimelineSync && _slotTimelineValue[slot] != 0)
        {
            PollTimelineCompletions();
            return !_slotInFlight[slot] || _slotBatchSeq[slot] != batchSeq;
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
        if (_notifyingSlotCompletion) return;
        if (UsesTimelineSync)
        {
            PollTimelineCompletions();
            return;
        }
        for (int i = 0; i < CommandSlotCount; i++)
        {
            if (_slotInFlight[i])
            {
                _ = TryCompleteSubmit(i, _slotBatchSeq[i]);
            }
        }
    }

    // Queue external binary presentation semaphore waits to be attached directly onto the next primary submission.
    internal void EnqueueSemaphoreWait(ulong semaphore, ulong batchSeq = 0)
    {
        if (semaphore == 0)
        {
            return;
        }
        lock (_sync)
        {
            if (!_pendingBinaryWaits.Contains(semaphore))
            {
                _pendingBinaryWaits.Add(semaphore);
            }
            _hasPendingUnfencedWait = true;
            if (batchSeq != 0 && batchSeq > _unfencedWaitBatchSeq)
            {
                _unfencedWaitBatchSeq = batchSeq;
            }
        }
    }

    private void DrainQueuedBinaryWaitsWithTrackedSubmit(bool waitForCompletion, ulong batchSeq)
    {
        ulong[] drained;
        ulong drainedSeq;
        lock (_sync)
        {
            if (_pendingBinaryWaits.Count == 0)
            {
                return;
            }
            SubmissionJournal?.Reserve();
            drained = _pendingBinaryWaits.ToArray();
            _pendingBinaryWaits.Clear();
            drainedSeq = _unfencedWaitBatchSeq;
            _idleForDisposal = false;
        }

        if (UsesTimelineSync)
        {
            ulong signalVal = checked(_graphicsTimelineSubmitted + 1);
            var waitInfos = new VkSemaphoreSubmitInfo[drained.Length];
            for (int i = 0; i < drained.Length; i++)
            {
                waitInfos[i] = new VkSemaphoreSubmitInfo
                {
                    SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                    Semaphore = drained[i],
                    Value = 0UL,
                    StageMask = VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT
                };
            }
            var signalInfo = new VkSemaphoreSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                Semaphore = _graphicsTimelineSemaphore,
                Value = signalVal,
                StageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT
            };
            fixed (VkSemaphoreSubmitInfo* pWaits = waitInfos)
            {
                var submit2 = new VkSubmitInfo2
                {
                    SType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2,
                    WaitSemaphoreInfoCount = (uint)waitInfos.Length,
                    PWaitSemaphoreInfos = pWaits,
                    SignalSemaphoreInfoCount = 1,
                    PSignalSemaphoreInfos = &signalInfo
                };
                long submitStart = Stopwatch.GetTimestamp();
                CheckSubmissionResult(_dev.QueueSubmit2(_queue, 1, &submit2, 0UL), "vkQueueSubmit2(presentation-wait)");
                _graphicsTimelineSubmitted = signalVal;
                RecordGraphicsSubmit(submitStart, 0, drained.Length, "presentation-wait", batchSeq, signalVal);
            }
            _submissionCount++;
            if (waitForCompletion)
            {
                WaitForTimelineSemaphoreValue(_graphicsTimelineSemaphore, signalVal, "vkWaitSemaphores(presentation-wait)", "presentation-wait");
                lock (_sync)
                {
                    if (_pendingBinaryWaits.Count == 0 && _unfencedWaitBatchSeq <= drainedSeq)
                    {
                        _hasPendingUnfencedWait = false;
                        _unfencedWaitBatchSeq = 0;
                    }
                }
            }
            return;
        }

        var fenceInfo = new VkFenceCreateInfo
        {
            SType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO
        };
        ulong tempFence = 0;
        CheckResult(_dev.CreateFence(_device, &fenceInfo, null, &tempFence), "vkCreateFence(presentation-wait)");
        try
        {
            uint[] stages = new uint[drained.Length];
            Array.Fill(stages, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT);
            fixed (ulong* pSems = drained)
            fixed (uint* pStages = stages)
            {
                var submit = new VkSubmitInfo
                {
                    SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                    WaitSemaphoreCount = (uint)drained.Length,
                    PWaitSemaphores = pSems,
                    PWaitDstStageMask = pStages
                };
                long submitStart = Stopwatch.GetTimestamp();
                CheckSubmissionResult(_dev.QueueSubmit(_queue, 1, &submit, tempFence), "vkQueueSubmit(presentation-wait)");
                RecordGraphicsSubmit(submitStart, 0, drained.Length, "presentation-wait", batchSeq);
            }
            _submissionCount++;

            SubmissionJournal?.ReserveHostWait();
            long start = Stopwatch.GetTimestamp();
            int waitRes = _dev.WaitForFences(_device, 1, &tempFence, VK_TRUE, ulong.MaxValue);
            CheckSubmissionResult(waitRes, "vkWaitForFences(presentation-wait)");
            RecordCompletedWait(start, "presentation-wait", "fence");

            lock (_sync)
            {
                if (_pendingBinaryWaits.Count == 0 && _unfencedWaitBatchSeq <= drainedSeq)
                {
                    _hasPendingUnfencedWait = false;
                    _unfencedWaitBatchSeq = 0;
                }
            }
        }
        finally
        {
            if (tempFence != 0)
            {
                _dev.DestroyFence(_device, tempFence, null);
            }
        }
    }

    internal void EndAndSubmitOneShotWithSync(ulong waitSemaphore, uint waitStageMask, ulong signalSemaphore, bool waitForFence, ulong batchSeq = 0)
    {
        RequireHealthySubmission();
        try
        {
            SubmitCore(waitSemaphore, waitStageMask, signalSemaphore, waitForFence, batchSeq);
        }
        catch (Exception error)
        {
            // Recording already advanced image layouts. No submission path can safely reuse this context.
            MarkSubmissionFailed(error, "SubmitCore");
            throw;
        }
    }

    private void SubmitCore(ulong waitSemaphore, uint waitStageMask, ulong signalSemaphore, bool waitForFence, ulong batchSeq)
    {
        if (_prePassTransferOpen)
        {
            FlushPrePassTransfersBeforeGraphics();
        }

        int slot = _activeCommandSlot;
        nint cmd = GetPrimaryCommandBufferForSlot(slot);
        CheckSubmissionResult(_dev.EndCommandBuffer(cmd), "vkEndCommandBuffer");

        ulong[]? queuedBinaryWaits = null;
        ulong drainedWaitSeq = 0;
        bool conflictWithSignal = false;
        lock (_sync)
        {
            if (_pendingBinaryWaits.Count > 0)
            {
                drainedWaitSeq = _unfencedWaitBatchSeq;
                if (signalSemaphore != 0 && _pendingBinaryWaits.Contains(signalSemaphore))
                {
                    conflictWithSignal = true;
                }
                else
                {
                    queuedBinaryWaits = _pendingBinaryWaits.ToArray();
                    _pendingBinaryWaits.Clear();
                }
            }
            _idleForDisposal = false;
        }

        // If a discarded external binary semaphore is immediately re-signaled by this same submit,
        // consume the queued wait in a separate tracked submit first to avoid same-handle WDDM quirks.
        if (conflictWithSignal)
        {
            DrainQueuedBinaryWaitsWithTrackedSubmit(waitForCompletion: false, batchSeq);
        }

        ulong localWaitSem = waitSemaphore;
        if (localWaitSem != 0 && queuedBinaryWaits != null)
        {
            for (int i = 0; i < queuedBinaryWaits.Length; i++)
            {
                if (queuedBinaryWaits[i] == localWaitSem)
                {
                    localWaitSem = 0;
                    break;
                }
            }
        }

        nint inlinePrePassCmd = _pendingInlinePrePassCmd;
        _pendingInlinePrePassCmd = 0;

        if (UsesTimelineSync)
        {
            SubmitCoreSync2Timeline(slot, inlinePrePassCmd, cmd, queuedBinaryWaits, drainedWaitSeq, localWaitSem, waitStageMask, signalSemaphore, waitForFence, batchSeq);
            return;
        }

        ulong fence = _submitFences[slot];
        CheckSubmissionResult(_dev.ResetFences(_device, 1, &fence), "vkResetFences");

        int waitCount = (queuedBinaryWaits?.Length ?? 0) + (localWaitSem != 0 ? 1 : 0);
        Span<ulong> waitSemsSpan = waitCount <= 16 ? stackalloc ulong[Math.Max(1, waitCount)] : new ulong[waitCount];
        Span<uint> waitStagesSpan = waitCount <= 16 ? stackalloc uint[Math.Max(1, waitCount)] : new uint[waitCount];
        int wi = 0;
        if (queuedBinaryWaits != null)
        {
            for (int i = 0; i < queuedBinaryWaits.Length; i++)
            {
                waitSemsSpan[wi] = queuedBinaryWaits[i];
                waitStagesSpan[wi] = VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_TRANSFER_BIT;
                wi++;
            }
        }
        if (localWaitSem != 0)
        {
            waitSemsSpan[wi] = localWaitSem;
            waitStagesSpan[wi] = waitStageMask != 0 ? waitStageMask : VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT;
            wi++;
        }

        nint* cmdBufs = stackalloc nint[2];
        uint cmdCount = 0;
        if (inlinePrePassCmd != 0)
        {
            cmdBufs[cmdCount++] = inlinePrePassCmd;
        }
        cmdBufs[cmdCount++] = cmd;

        ulong localSignalSem = signalSemaphore;
        fixed (ulong* waitSems = waitSemsSpan)
        fixed (uint* waitStages = waitStagesSpan)
        {
            var submit = new VkSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SUBMIT_INFO,
                WaitSemaphoreCount = (uint)wi,
                PWaitSemaphores = wi > 0 ? waitSems : null,
                PWaitDstStageMask = wi > 0 ? waitStages : null,
                CommandBufferCount = cmdCount,
                PCommandBuffers = cmdBufs,
                SignalSemaphoreCount = localSignalSem != 0 ? 1u : 0u,
                PSignalSemaphores = localSignalSem != 0 ? &localSignalSem : null
            };
            SubmissionJournal?.Reserve();
            long submitStart = Stopwatch.GetTimestamp();
            CheckSubmissionResult(_dev.QueueSubmit(_queue, 1, &submit, fence), "vkQueueSubmit");
            RecordGraphicsSubmit(submitStart, cmdCount, wi,
                signalSemaphore != 0 ? "external-signal" : waitForFence ? "flush" : "offscreen", batchSeq);
        }
        _submissionCount++;

        _slotBatchSeq[slot] = batchSeq;
        _slotCoveredWaitSeq[slot] = drainedWaitSeq;
        _slotInFlight[slot] = true;
        if (waitForFence)
        {
            WaitForSubmitFence(slot, SubmissionJournal?.SynchronousReason ?? "flush");
        }
        else
        {
            _activeCommandSlot = (slot + 1) % CommandSlotCount;
        }
    }

    private void SubmitCoreSync2Timeline(
        int slot,
        nint inlinePrePassCmd,
        nint cmd,
        ulong[]? queuedBinaryWaits,
        ulong drainedWaitSeq,
        ulong localWaitSem,
        uint waitStageMask,
        ulong signalSemaphore,
        bool waitForFence,
        ulong batchSeq)
    {
        ulong pendingTransferWait = _pendingTransferTimelineWaitValue;
        ulong pendingComputeWait = _pendingComputeTimelineWaitValue;
        ulong pendingComputeStage = _pendingComputeWaitStageMask;

        int waitCount = (queuedBinaryWaits?.Length ?? 0)
            + (localWaitSem != 0 ? 1 : 0)
            + (pendingTransferWait != 0 && _transferTimelineSemaphore != 0 ? 1 : 0)
            + (pendingComputeWait != 0 && _computeTimelineSemaphore != 0 ? 1 : 0);

        Span<VkSemaphoreSubmitInfo> waitInfosSpan = waitCount <= 16
            ? stackalloc VkSemaphoreSubmitInfo[Math.Max(1, waitCount)]
            : new VkSemaphoreSubmitInfo[waitCount];
        int wi = 0;
        if (queuedBinaryWaits != null)
        {
            for (int i = 0; i < queuedBinaryWaits.Length; i++)
            {
                waitInfosSpan[wi++] = new VkSemaphoreSubmitInfo
                {
                    SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                    Semaphore = queuedBinaryWaits[i],
                    Value = 0UL,
                    StageMask = VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT
                };
            }
        }
        if (localWaitSem != 0)
        {
            waitInfosSpan[wi++] = new VkSemaphoreSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                Semaphore = localWaitSem,
                Value = 0UL,
                StageMask = waitStageMask != 0u
                    ? (ulong)waitStageMask | VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT
                    : VK_PIPELINE_STAGE_2_COLOR_ATTACHMENT_OUTPUT_BIT | VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT
            };
        }
        if (pendingTransferWait != 0 && _transferTimelineSemaphore != 0)
        {
            waitInfosSpan[wi++] = new VkSemaphoreSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                Semaphore = _transferTimelineSemaphore,
                Value = pendingTransferWait,
                StageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT
            };
        }
        if (pendingComputeWait != 0 && _computeTimelineSemaphore != 0)
        {
            waitInfosSpan[wi++] = new VkSemaphoreSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                Semaphore = _computeTimelineSemaphore,
                Value = pendingComputeWait,
                StageMask = pendingComputeStage != 0UL ? pendingComputeStage : VK_PIPELINE_STAGE_2_ALL_GRAPHICS_BIT | VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT
            };
        }

        VkCommandBufferSubmitInfo* cmdInfos = stackalloc VkCommandBufferSubmitInfo[2];
        uint cmdCount = 0;
        if (inlinePrePassCmd != 0)
        {
            cmdInfos[cmdCount++] = new VkCommandBufferSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO,
                CommandBuffer = inlinePrePassCmd
            };
        }
        cmdInfos[cmdCount++] = new VkCommandBufferSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO,
            CommandBuffer = cmd
        };

        ulong signalVal = checked(_graphicsTimelineSubmitted + 1);
        VkSemaphoreSubmitInfo* signalInfos = stackalloc VkSemaphoreSubmitInfo[2];
        uint signalCount = 0;
        signalInfos[signalCount++] = new VkSemaphoreSubmitInfo
        {
            SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
            Semaphore = _graphicsTimelineSemaphore,
            Value = signalVal,
            StageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT
        };
        if (signalSemaphore != 0)
        {
            signalInfos[signalCount++] = new VkSemaphoreSubmitInfo
            {
                SType = VK_STRUCTURE_TYPE_SEMAPHORE_SUBMIT_INFO,
                Semaphore = signalSemaphore,
                Value = 0UL,
                StageMask = VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT
            };
        }

        fixed (VkSemaphoreSubmitInfo* waitInfos = waitInfosSpan)
        {
            var submit2 = new VkSubmitInfo2
            {
                SType = VK_STRUCTURE_TYPE_SUBMIT_INFO_2,
                WaitSemaphoreInfoCount = (uint)wi,
                PWaitSemaphoreInfos = wi > 0 ? waitInfos : null,
                CommandBufferInfoCount = cmdCount,
                PCommandBufferInfos = cmdInfos,
                SignalSemaphoreInfoCount = signalCount,
                PSignalSemaphoreInfos = signalInfos
            };
            SubmissionJournal?.Reserve();
            long submitStart = Stopwatch.GetTimestamp();
            CheckSubmissionResult(_dev.QueueSubmit2(_queue, 1, &submit2, 0UL), "vkQueueSubmit2");
            _graphicsTimelineSubmitted = signalVal;
            _pendingTransferTimelineWaitValue = 0;
            _pendingComputeTimelineWaitValue = 0;
            _pendingComputeWaitStageMask = 0;
            RecordGraphicsSubmit(submitStart, cmdCount, wi,
                signalSemaphore != 0 ? "external-signal" : waitForFence ? "flush" : "offscreen", batchSeq,
                signalVal, pendingTransferWait, pendingComputeWait);
        }
        _submissionCount++;

        _slotTimelineValue[slot] = signalVal;
        _slotBatchSeq[slot] = batchSeq;
        _slotCoveredWaitSeq[slot] = drainedWaitSeq;
        _slotInFlight[slot] = true;
        if (waitForFence)
        {
            WaitForTimelineSemaphoreValue(_graphicsTimelineSemaphore, signalVal,
                "vkWaitSemaphores(graphics)", SubmissionJournal?.SynchronousReason ?? "flush", synchronousSubmit: true);
            CompleteSlot(slot);
        }
        else
        {
            _activeCommandSlot = (slot + 1) % CommandSlotCount;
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
        try
        {
            CheckResult(result, operation);
        }
        catch (Exception failure)
        {
            failure.Data["Vulkan.Result"] = result;
            MarkSubmissionFailed(failure, operation);
            throw;
        }
    }
}
