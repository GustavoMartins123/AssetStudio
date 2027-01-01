using System;
using System.Runtime.InteropServices;
using System.Text;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Breadcrumb
    {
        internal nint ListAnsi, ListWide, QueueAnsi, QueueWide, Commands, Queue;
        internal uint Count;
        internal uint* Completed;
        internal int* History;
        internal Breadcrumb* Next;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AllocationNode
    {
        internal nint NameAnsi, NameWide;
        internal int Type;
        internal AllocationNode* Next;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Fault
    {
        internal ulong Address;
        internal AllocationNode* Live;
        internal AllocationNode* Freed;
    }

    private static void EnableRemovalDiagnostics()
    {
        Guid iid = new("82bc481c-6b9b-4030-aedb-7ee3d1df1e63");
        nint settings = 0;
        int status = D3D12GetDebugInterface(&iid, &settings);
        if (status < 0)
        {
            Logger.Warning($"D3D12 DRED unavailable (0x{status:X8}).");
            return;
        }
        try
        {
            ((delegate* unmanaged[Stdcall]<nint, int, void>)V(settings)[3])(settings, 2);
            ((delegate* unmanaged[Stdcall]<nint, int, void>)V(settings)[4])(settings, 2);
        }
        finally { Release(settings); }
    }

    private void RecordRemoval(Exception error, int reason)
    {
        RecordDeviceRemovedDiagnostic(reason, null);
        Guid iid = new("98931d33-5ae8-4791-aa3c-1a73a2934e71");
        nint dred = 0;
        int status = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(_device)[0])(_device, &iid, &dred);
        error.Data["D3D12.DredStatus"] = status;
        if (status < 0) return;
        try
        {
            var summary = new StringBuilder();
            summary.Append($"D3D12 removal 0x{reason:X8}, generation {Generation}, DIRECT {_submitted}.");
            Breadcrumb* head = null;
            int breadcrumbs = ((delegate* unmanaged[Stdcall]<nint, Breadcrumb**, int>)V(dred)[3])(dred, &head);
            summary.Append($" Breadcrumbs 0x{breadcrumbs:X8}.");
            if (breadcrumbs >= 0)
            {
                for (var node = head; node != null; node = node->Next)
                {
                    if (node->Completed == null) continue;
                    uint done = *node->Completed;
                    summary.Append($" List {done}/{node->Count}");
                    if (node->History != null && done > 0 && done <= node->Count)
                    {
                        // The runtime exposes a circular history of D3D12_MAX_AUTO_BREADCRUMB_OPS.
                        summary.Append($" last operation {node->History[(done - 1) % 65536]}");
                    }
                    summary.Append('.');
                }
            }
            Fault fault = default;
            int page = ((delegate* unmanaged[Stdcall]<nint, Fault*, int>)V(dred)[4])(dred, &fault);
            summary.Append($" Page fault status 0x{page:X8}.");
            if (page >= 0)
            {
                summary.Append($" VA 0x{fault.Address:X}.");
                for (var node = fault.Live; node != null; node = node->Next)
                    summary.Append($" Live type {node->Type}.");
                for (var node = fault.Freed; node != null; node = node->Next)
                    summary.Append($" Freed type {node->Type}.");
            }
            string details = summary.ToString();
            error.Data["D3D12.Dred"] = details;
            RecordDeviceRemovedDiagnostic(reason, details);
            Logger.Error(details);
        }
        finally { Release(dred); }
    }
}
