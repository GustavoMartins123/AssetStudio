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

    private readonly EventWaitHandle _budgetChanged = new(false, EventResetMode.AutoReset);
    private SafeWaitHandle? _systemPressure;
    private uint _budgetCookie;
    private bool _registeredBudget;
    private bool _wasLow;
    private long? _localBudgetLimit;
    internal long PressureReclaimedBytes { get; private set; }
    internal long BudgetPressureEvents { get; private set; }

    internal void SetLocalBudgetLimit(long? bytes)
    {
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _localBudgetLimit = bytes;
            _budgetChanged.Set();
        }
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
        ResourceDesc desc = DescribeTexture(target, out _, out _);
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
        var budget = QueryMemoryBudget();
        long limit = LocalLimit(budget);
        if (bytes <= limit - budget.LocalUsageBytes) return;

        bool attempted = _localBudgetLimit is not long quota || bytes <= quota;
        if (attempted)
        {
            PressureReclaimedBytes += TrimUnusedMemory(GpuMemoryTrimLevel.EmergencyOom).ReclaimedBytes;
            // Staging pages can reside in another segment. Only a fresh local
            // measurement can confirm headroom for a DEFAULT allocation.
            budget = QueryMemoryBudget();
            limit = LocalLimit(budget);
            long missing = LocalShortfall(bytes, budget.LocalUsageBytes, limit);
            if (missing == 0) return;
            if (_evict != null)
            {
                _evict(missing);
                budget = QueryMemoryBudget();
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
        _systemPressure = CreateMemoryResourceNotification(0);
        if (_systemPressure.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        uint cookie;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)V(_adapter)[16])
            (_adapter, _budgetChanged.SafeWaitHandle.DangerousGetHandle(), &cookie), "Register video memory budget notification");
        _budgetCookie = cookie;
        _registeredBudget = true;
    }

    private void StopBudgetNotifications()
    {
        if (_registeredBudget)
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(_adapter)[17])(_adapter, _budgetCookie);
        _registeredBudget = false;
        _budgetChanged.Dispose();
        _systemPressure?.Dispose();
    }

    internal static bool OverBudget(long usage, long budget) => usage > 0 && usage > budget;

    private void RespondToPressure()
    {
        if (QueryMemoryResourceNotification(_systemPressure!, out int signal) == 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        bool enteringLowMemory = signal != 0 && !_wasLow;
        _wasLow = signal != 0;
        if (!_budgetChanged.WaitOne(0) && !enteringLowMemory) return;
        var budget = QueryMemoryBudget();
        if (!enteringLowMemory && !OverBudget(budget.LocalUsageBytes, LocalLimit(budget)) &&
            !OverBudget(budget.NonLocalUsageBytes, budget.NonLocalBudgetBytes)) return;
        BudgetPressureEvents++;
        PressureReclaimedBytes += TrimUnusedMemory(GpuMemoryTrimLevel.Aggressive).ReclaimedBytes;
    }
}
