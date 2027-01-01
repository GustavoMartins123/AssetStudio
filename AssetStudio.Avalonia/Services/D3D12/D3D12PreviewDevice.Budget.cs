using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeWaitHandle CreateMemoryResourceNotification(int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int QueryMemoryResourceNotification(SafeWaitHandle handle, out int signaled);

    private sealed class NativeWaitHandle : WaitHandle
    {
        internal NativeWaitHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    private readonly EventWaitHandle _budgetChanged = new(false, EventResetMode.AutoReset);
    private NativeWaitHandle? _systemPressure;
    private RegisteredWaitHandle? _budgetWait;
    private RegisteredWaitHandle? _systemPressureWait;
    private int _budgetEventPending;
    private int _lowMemoryEventPending;
    private int _systemPressureArmed;
    private uint _budgetCookie;
    private bool _registeredBudget;
    private bool _wasLow;
    private long? _localBudgetLimit;
    private GpuMemoryBudgetInfo _cachedBudget;
    private bool _hasCachedBudget;
    private long _budgetCacheVersion;
    private long _budgetInvalidationVersion;
    internal long PressureReclaimedBytes { get; private set; }
    internal long BudgetPressureEvents { get; private set; }

    internal void SetLocalBudgetLimit(long? bytes)
    {
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _localBudgetLimit = bytes;
            Interlocked.Increment(ref _budgetInvalidationVersion);
            Volatile.Write(ref _budgetEventPending, 1);
            _budgetChanged.Set();
        }
    }

    private GpuMemoryBudgetInfo QueryCachedMemoryBudget(bool forceRefresh = false)
    {
        long currentVersion = Volatile.Read(ref _budgetInvalidationVersion);
        if (!forceRefresh && _hasCachedBudget && _budgetCacheVersion == currentVersion &&
            Volatile.Read(ref _budgetEventPending) == 0 && Volatile.Read(ref _lowMemoryEventPending) == 0)
        {
            return _cachedBudget;
        }
        _cachedBudget = QueryMemoryBudget();
        _hasCachedBudget = true;
        _budgetCacheVersion = currentVersion;
        return _cachedBudget;
    }

    private long LocalLimit(in GpuMemoryBudgetInfo budget) =>
        _localBudgetLimit is long limit ? Math.Min(limit, budget.LocalBudgetBytes) : budget.LocalBudgetBytes;

    internal static long LocalShortfall(long request, long usage, long limit)
    {
        long free = limit - usage;
        if (request <= free) return 0;
        return free < request - long.MaxValue ? long.MaxValue : request - free;
    }

    private long TargetAllocationSize(in PreviewTextureDesc target)
    {
        ResourceDesc desc = DescribeNormalizedTexture(target, out _, out _, out _, out _);
        long* info = stackalloc long[2];
        ((delegate* unmanaged[Stdcall]<nint, long*, uint, uint, ResourceDesc*, long*>)V(_device)[25])
            (_device, info, 0, 1, &desc);
        if (info[0] <= 0 || info[1] <= 0)
            throw new InvalidOperationException("D3D12 rejected the pass target allocation layout.");
        return info[0];
    }

    // Each target is committed separately. Charge both aligned sizes before the first
    // creation and query the remaining demand again before publishing the pair.
    internal void RequireTargetBudget(string pass, in PreviewTextureDesc target, PreviewTextureDesc? companion = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long bytes = TargetAllocationSize(target);
        if (companion is { } next) bytes = checked(bytes + TargetAllocationSize(next));
        _beforeOperation?.Invoke(Operation.CheckTargetBudget);
        var budget = QueryCachedMemoryBudget(forceRefresh: true);
        long limit = LocalLimit(budget);
        if (bytes <= limit - budget.LocalUsageBytes) return;

        bool attempted = _localBudgetLimit is not long quota || bytes <= quota;
        if (attempted)
        {
            PressureReclaimedBytes += TrimUnusedMemory(GpuMemoryTrimLevel.EmergencyOom).ReclaimedBytes;
            // Staging pages can reside in another segment. Only a fresh local
            // measurement can confirm headroom for a DEFAULT allocation.
            budget = QueryCachedMemoryBudget(forceRefresh: true);
            limit = LocalLimit(budget);
            long missing = LocalShortfall(bytes, budget.LocalUsageBytes, limit);
            if (missing == 0) return;
            if (_evict != null)
            {
                _evict(missing);
                budget = QueryCachedMemoryBudget(forceRefresh: true);
                limit = LocalLimit(budget);
                if (bytes <= limit - budget.LocalUsageBytes) return;
            }
        }

        var error = new GpuMemoryAllocationException(
            $"D3D12 local usage {budget.LocalUsageBytes} bytes, available budget {limit} bytes, DXGI budget {budget.LocalBudgetBytes} bytes.",
            GpuAllocationFailureKind.OutOfDeviceMemory, BackendName, bytes, recoveryAttempted: attempted);
        error.Data["RenderPass"] = pass;
        error.Data["D3D12.LocalUsage"] = budget.LocalUsageBytes;
        error.Data["D3D12.LocalLimit"] = limit;
        error.Data["D3D12.LocalBudget"] = budget.LocalBudgetBytes;
        error.Data["D3D12.Generation"] = Generation;
        throw error;
    }

    private void ListenForBudgetChanges()
    {
        var handle = CreateMemoryResourceNotification(0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new System.ComponentModel.Win32Exception(error);
        }
        _systemPressure = new NativeWaitHandle(handle);
        uint cookie;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)V(_adapter)[16])
            (_adapter, _budgetChanged.SafeWaitHandle.DangerousGetHandle(), &cookie), "Register video memory budget notification");
        _budgetCookie = cookie;
        _registeredBudget = true;
        _budgetWait = ThreadPool.RegisterWaitForSingleObject(_budgetChanged,
            static (state, _) =>
            {
                var device = (D3D12PreviewDevice)state!;
                Interlocked.Increment(ref device._budgetInvalidationVersion);
                Interlocked.Exchange(ref device._budgetEventPending, 1);
            },
            this, Timeout.Infinite, executeOnlyOnce: false);
        ArmSystemPressureWait();
    }

    private static void DrainRegisteredWait(ref RegisteredWaitHandle? registration)
    {
        var handle = Interlocked.Exchange(ref registration, null);
        if (handle == null) return;
        using var drained = new ManualResetEvent(false);
        if (handle.Unregister(drained)) drained.WaitOne();
    }

    private void ArmSystemPressureWait()
    {
        var waitHandle = _systemPressure;
        if (waitHandle == null || waitHandle.SafeWaitHandle.IsInvalid || waitHandle.SafeWaitHandle.IsClosed) return;
        if (Interlocked.CompareExchange(ref _systemPressureArmed, 1, 0) != 0) return;
        DrainRegisteredWait(ref _systemPressureWait);
        _systemPressureWait = ThreadPool.RegisterWaitForSingleObject(waitHandle,
            static (state, _) =>
            {
                var device = (D3D12PreviewDevice)state!;
                Interlocked.Increment(ref device._budgetInvalidationVersion);
                Interlocked.Exchange(ref device._lowMemoryEventPending, 1);
                Interlocked.Exchange(ref device._systemPressureArmed, 0);
            },
            this, Timeout.Infinite, executeOnlyOnce: true);
    }

    private void StopBudgetNotifications()
    {
        DisposeHeaps();
        if (_registeredBudget)
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(_adapter)[17])(_adapter, _budgetCookie);
        _registeredBudget = false;
        DrainRegisteredWait(ref _budgetWait);
        DrainRegisteredWait(ref _systemPressureWait);
        Interlocked.Exchange(ref _systemPressureArmed, 0);
        _budgetChanged.Dispose();
        _systemPressure?.Dispose();
        _systemPressure = null;
    }

    internal static bool OverBudget(long usage, long budget) => usage > 0 && usage > budget;

    private void RespondToPressure()
    {
        bool budgetSignaled = Volatile.Read(ref _budgetEventPending) != 0 &&
            Interlocked.Exchange(ref _budgetEventPending, 0) != 0;
        bool lowSignaled = Volatile.Read(ref _lowMemoryEventPending) != 0 &&
            Interlocked.Exchange(ref _lowMemoryEventPending, 0) != 0;
        if (!budgetSignaled && !lowSignaled && !_wasLow) return;

        bool enteringLowMemory = false;
        if (lowSignaled || _wasLow)
        {
            if (QueryMemoryResourceNotification(_systemPressure!.SafeWaitHandle, out int signal) == 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            enteringLowMemory = signal != 0 && !_wasLow;
            _wasLow = signal != 0;
            if (!_wasLow) ArmSystemPressureWait();
        }
        if (!enteringLowMemory && !budgetSignaled) return;
        var budget = QueryCachedMemoryBudget(forceRefresh: true);
        if (!enteringLowMemory && !OverBudget(budget.LocalUsageBytes, LocalLimit(budget)) &&
            !OverBudget(budget.NonLocalUsageBytes, budget.NonLocalBudgetBytes)) return;
        BudgetPressureEvents++;
        PressureReclaimedBytes += TrimUnusedMemory(GpuMemoryTrimLevel.Aggressive).ReclaimedBytes;
        budget = QueryCachedMemoryBudget(forceRefresh: true);
        if (enteringLowMemory || OverBudget(budget.LocalUsageBytes, LocalLimit(budget)))
        {
            EvictIdleTransientHeaps();
        }
    }
}
