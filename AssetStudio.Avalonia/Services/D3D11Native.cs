using System;

namespace AssetStudio.Avalonia.Services;

/// <summary>Windows SDK COM slots and failure-only DXGI diagnostics.</summary>
internal static unsafe class D3D11Native
{
    internal static readonly Guid IidD3D11DeviceContext1 = new("bb2c6faa-b5fb-4082-8e6b-388b8cfa90e1");

    internal static void Check(int result, string operation, nint device = 0)
    {
        if (result >= 0)
            return;

        // Querying GetDeviceRemovedReason on successful draws would add a native
        // round trip. Query only on DXGI removal, hang, reset or driver failure.
        if (device != 0 && unchecked((uint)result) is 0x887A0005u or 0x887A0006u or 0x887A0007u or 0x887A0020u)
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
