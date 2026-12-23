using System;

namespace AssetStudio.Avalonia.Services;

/// <summary>Windows SDK COM slots and failure-only DXGI diagnostics.</summary>
internal static unsafe class D3D11Native
{
    internal const int EOutOfMemory = unchecked((int)0x8007000E);
    internal const uint DxgiErrorDeviceRemoved = 0x887A0005u;
    internal const uint DxgiErrorDeviceHung = 0x887A0006u;
    internal const uint DxgiErrorDeviceReset = 0x887A0007u;
    internal const uint DxgiErrorDriverInternalError = 0x887A0020u;

    internal static readonly Guid IidD3D11DeviceContext1 = new("bb2c6faa-b5fb-4082-8e6b-388b8cfa90e1");

    internal static bool IsOutOfMemory(int result) => result == EOutOfMemory;

    internal static void Check(int result, string operation, nint device = 0, long requestedBytes = 0, bool recoveryAttempted = false)
    {
        if (result >= 0)
            return;

        if (result == EOutOfMemory)
        {
            throw new GpuMemoryAllocationException(
                $"Direct3D 11 could not {operation} (0x{result:X8}, out of memory).",
                GpuAllocationFailureKind.OutOfDeviceMemory,
                "Direct3D 11",
                requestedBytes,
                result,
                recoveryAttempted);
        }

        // Querying GetDeviceRemovedReason on successful draws would add a native
        // round trip. Query only on DXGI removal, hang, reset or driver failure.
        uint code = unchecked((uint)result);
        if (code is DxgiErrorDeviceRemoved or DxgiErrorDeviceHung or DxgiErrorDeviceReset)
        {
            string reasonSuffix = string.Empty;
            if (device != 0)
            {
                int reason = ((delegate* unmanaged[Stdcall]<nint, int>)Slot(device, 39))(device);
                reasonSuffix = $", device removed reason 0x{reason:X8}";
            }
            throw new GpuMemoryAllocationException(
                $"Direct3D 11 could not {operation} (0x{result:X8}{reasonSuffix}).",
                GpuAllocationFailureKind.DeviceRemoved,
                "Direct3D 11",
                requestedBytes,
                result,
                recoveryAttempted);
        }
        if (device != 0 && code == DxgiErrorDriverInternalError)
        {
            int reason = ((delegate* unmanaged[Stdcall]<nint, int>)Slot(device, 39))(device);
            throw new InvalidOperationException(
                $"Direct3D 11 could not {operation} (0x{result:X8}, device removed reason 0x{reason:X8}).");
        }
        throw new InvalidOperationException($"Direct3D 11 could not {operation} (0x{result:X8}).");
    }

    internal static void* Slot(nint owner, int index) => (*(void***)owner)[index];

    internal static void Release(nint resource)
    {
        if (resource != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(resource, 2))(resource);
        }
    }
}
