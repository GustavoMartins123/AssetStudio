#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

internal enum D3D12CpuWaitQueue
{
    Direct = 0,
    Copy = 1,
    Compute = 2,
    Residency = 3,
    Bridge = 4
}

internal enum D3D12CpuWaitReason
{
    Unspecified = 0,
    FrameSlotReuse = 1,
    FrameSlotComputeReuse = 2,
    SynchronousReadback = 3,
    ComputeReadback = 4,
    TimestampProfilerDrain = 5,
    DeviceDrain = 6,
    CopySlotReuse = 7,
    ResourceDestroyCopyDrain = 8,
    CopyQueueDrain = 9,
    ComputeSlotReuse = 10,
    ResourceDestroyComputeDrain = 11,
    ComputeQueueDrain = 12,
    TrimMemoryComputeDrain = 13,
    BindlessHeapGrowthComputeDrain = 14,
    ResidencyMakeResident = 15,
    CompositionBridgeDrain = 16
}

internal readonly record struct D3D12CpuWaitEvent(
    D3D12CpuWaitQueue Queue,
    D3D12CpuWaitReason Reason,
    ulong TargetFence,
    ulong CompletedBefore,
    ulong CompletedAfter,
    double DurationMilliseconds,
    long StartTimestamp,
    bool DeviceRemoved);

internal readonly record struct D3D12CpuWaitSummary(
    long TotalWaits,
    double TotalWaitMilliseconds,
    double MaxWaitMilliseconds,
    long DirectWaits,
    long CopyWaits,
    long ComputeWaits,
    long ResidencyWaits,
    long BridgeWaits,
    int? LastDeviceRemovedHResult,
    string? LastDredSummary,
    D3D12CpuWaitEvent[] RecentEvents);

internal readonly record struct D3D12BridgeSlotTelemetry(
    int SlotIndex,
    bool Allocated,
    int Width,
    int Height,
    int Generation,
    long Sequence,
    long ProducerAdapterLuid,
    bool ConsumerLoanActive,
    bool KeyedMutexHeldByProducer,
    bool LastMutexBusy,
    ulong ReadyFence,
    ulong DoneFence,
    ulong CompletedFence,
    ulong PendingDoneFence,
    double AgeMilliseconds,
    string? BusyReason);

internal sealed unsafe partial class D3D12PreviewDevice
{
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct ClearValue
    {
        [FieldOffset(0)] internal int Format;
        [FieldOffset(4)] internal float R;
        [FieldOffset(8)] internal float G;
        [FieldOffset(12)] internal float B;
        [FieldOffset(16)] internal float A;
        [FieldOffset(4)] internal float Depth;
        [FieldOffset(8)] internal byte Stencil;
    }

    private const int DefaultWaitEventHistoryCapacity = 128;
    private readonly Lock _waitDiagnosticsLock = new();
    private readonly D3D12CpuWaitEvent[] _waitEventRing = new D3D12CpuWaitEvent[DefaultWaitEventHistoryCapacity];
    private int _waitEventWriteIndex;
    private int _waitEventCount;
    private long _totalCpuWaits;
    private double _totalCpuWaitMilliseconds;
    private double _maxCpuWaitMilliseconds;
    private long _directCpuWaits;
    private long _copyCpuWaits;
    private long _computeCpuWaits;
    private long _residencyCpuWaits;
    private long _bridgeCpuWaits;
    private int _hasDeviceRemovedHResult;
    private int _lastDeviceRemovedHResult;
    private string? _lastDredSummary;

    internal int? LastDeviceRemovedHResult =>
        Volatile.Read(ref _hasDeviceRemovedHResult) != 0 ? Volatile.Read(ref _lastDeviceRemovedHResult) : null;

    internal string? LastDredSummary => Volatile.Read(ref _lastDredSummary);

    private void RecordDeviceRemovedDiagnostic(int hresult, string? dredSummary)
    {
        if (hresult < 0)
        {
            Volatile.Write(ref _lastDeviceRemovedHResult, hresult);
            Volatile.Write(ref _hasDeviceRemovedHResult, 1);
        }

        if (!string.IsNullOrEmpty(dredSummary))
        {
            Volatile.Write(ref _lastDredSummary, dredSummary);
        }
    }

    private void RecordCpuWaitEvent(
        D3D12CpuWaitQueue queue,
        D3D12CpuWaitReason reason,
        ulong targetFence,
        ulong completedBefore,
        ulong completedAfter,
        double durationMilliseconds,
        long startTimestamp,
        bool deviceRemoved = false)
    {
        double safeDuration = double.IsFinite(durationMilliseconds) && durationMilliseconds > 0.0
            ? durationMilliseconds
            : 0.0;
        var entry = new D3D12CpuWaitEvent(
            queue,
            reason,
            targetFence,
            completedBefore,
            completedAfter,
            safeDuration,
            startTimestamp,
            deviceRemoved);

        lock (_waitDiagnosticsLock)
        {
            _waitEventRing[_waitEventWriteIndex] = entry;
            _waitEventWriteIndex = (_waitEventWriteIndex + 1) % _waitEventRing.Length;
            if (_waitEventCount < _waitEventRing.Length)
            {
                _waitEventCount++;
            }

            _totalCpuWaits++;
            _totalCpuWaitMilliseconds += safeDuration;
            if (safeDuration > _maxCpuWaitMilliseconds)
            {
                _maxCpuWaitMilliseconds = safeDuration;
            }

            switch (queue)
            {
                case D3D12CpuWaitQueue.Direct: _directCpuWaits++; break;
                case D3D12CpuWaitQueue.Copy: _copyCpuWaits++; break;
                case D3D12CpuWaitQueue.Compute: _computeCpuWaits++; break;
                case D3D12CpuWaitQueue.Residency: _residencyCpuWaits++; break;
                case D3D12CpuWaitQueue.Bridge: _bridgeCpuWaits++; break;
            }
        }
    }

    internal D3D12CpuWaitSummary CaptureWaitDiagnostics()
    {
        lock (_waitDiagnosticsLock)
        {
            var events = _waitEventCount == 0 ? Array.Empty<D3D12CpuWaitEvent>() : new D3D12CpuWaitEvent[_waitEventCount];
            int start = _waitEventCount == _waitEventRing.Length ? _waitEventWriteIndex : 0;
            for (int i = 0; i < _waitEventCount; i++)
            {
                events[i] = _waitEventRing[(start + i) % _waitEventRing.Length];
            }

            return new D3D12CpuWaitSummary(
                TotalWaits: _totalCpuWaits,
                TotalWaitMilliseconds: _totalCpuWaitMilliseconds,
                MaxWaitMilliseconds: _maxCpuWaitMilliseconds,
                DirectWaits: _directCpuWaits,
                CopyWaits: _copyCpuWaits,
                ComputeWaits: _computeCpuWaits,
                ResidencyWaits: _residencyCpuWaits,
                BridgeWaits: _bridgeCpuWaits,
                LastDeviceRemovedHResult: LastDeviceRemovedHResult,
                LastDredSummary: LastDredSummary,
                RecentEvents: events);
        }
    }

    private static bool TryBuildOptimizedClearValue(
        in ResourceDesc desc,
        in PreviewTextureDesc preview,
        int targetFormat,
        out ClearValue clearValue)
    {
        clearValue = default;
        if (desc.Dimension == 1 || targetFormat <= 0 || (desc.Flags & 3) == 0)
        {
            return false;
        }

        if ((desc.Flags & 2) != 0)
        {
            if (preview.OptimizedClearDepth is not { } explicitDepth
                || !float.IsFinite(explicitDepth)
                || explicitDepth < 0f
                || explicitDepth > 1f)
            {
                return false;
            }

            clearValue.Format = targetFormat;
            clearValue.Depth = explicitDepth;
            clearValue.Stencil = preview.OptimizedClearStencil;
            return true;
        }

        if ((desc.Flags & 1) != 0 && preview.OptimizedClearColor is { } explicitColor)
        {
            clearValue.Format = targetFormat;
            clearValue.R = explicitColor.X;
            clearValue.G = explicitColor.Y;
            clearValue.B = explicitColor.Z;
            clearValue.A = explicitColor.W;
            return true;
        }

        return false;
    }
}
