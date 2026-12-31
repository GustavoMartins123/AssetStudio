using System;
using System.Runtime.InteropServices;
using System.Text;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private nint _messages;
    internal bool CollectLiveObjectsOnClose { get; set; }
    internal int? LiveDeviceChildren { get; private set; }

    // D3D12CreateDevice can return a process-wide device for the same adapter.
    // A count belongs to that device, so only request it in an isolated diagnostic run.
    private void ReportLiveChildren()
    {
        if (_messages == 0) throw new InvalidOperationException("Live object accounting requires the D3D12 debug layer.");
        ValidateMessages();
        nint debug = Interface(_device, new("3febd6dd-4973-4787-8194-e45f9e28923e"));
        try
        {
            const int summaryDetailIgnoreInternal = 1 | 2 | 4;
            Check(((delegate* unmanaged[Stdcall]<nint, int, int>)V(debug)[5])(debug, summaryDetailIgnoreInternal),
                "ReportLiveDeviceObjects");
            ValidateMessages(collectLive: true);
            if (LiveDeviceChildren == null) throw new InvalidOperationException("The D3D12 live object report was not received.");
        }
        finally { Release(debug); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DebugMessage
    {
        internal int Category, Severity, Id;
        internal nint Text;
        internal nuint Length;
    }

    private void OpenValidationQueue()
    {
        if (Environment.GetEnvironmentVariable("ASSETSTUDIO_D3D12_VALIDATION") is not ("debug" or "gpu")) return;
        Guid iid = new("0742a90b-c387-483f-b946-30a7e4e61458");
        nint queue = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(_device)[0])(_device, &iid, &queue), "ID3D12InfoQueue");
        _messages = queue;
    }

    internal void ValidateMessages() => ValidateMessages(collectLive: false);

    private void ValidateMessages(bool collectLive)
    {
        nint queue = _messages;
        if (queue == 0) return;
        ulong count = ((delegate* unmanaged[Stdcall]<nint, ulong>)V(queue)[8])(queue);
        if (count == 0) return;
        StringBuilder? errors = null;
        int children = 0;
        bool deviceReported = false;
        var read = (delegate* unmanaged[Stdcall]<nint, ulong, DebugMessage*, nuint*, int>)V(queue)[5];
        for (ulong i = 0; i < count; ++i)
        {
            nuint size = 0;
            Check(read(queue, i, null, &size), "GetMessage size");
            var item = (DebugMessage*)NativeMemory.Alloc(size);
            try
            {
                Check(read(queue, i, item, &size), "GetMessage");
                if (collectLive)
                {
                    // LIVE_DEVICE and the summary describe the reporting interface itself.
                    if (item->Id == 274) deviceReported = true;
                    if (item->Id is 275 or >= 570 and <= 573 or >= 575 and <= 582 or 967 or 1281)
                        children++;
                }
                if (item->Severity <= 2)
                {
                    var description = Marshal.PtrToStringAnsi(item->Text);
                    if (item->Severity <= 1) (errors ??= new()).AppendLine($"D3D12 {item->Id}: {description}");
                    else Logger.Warning($"D3D12 {item->Id}: {description}");
                }
            }
            finally { NativeMemory.Free(item); }
        }
        ((delegate* unmanaged[Stdcall]<nint, void>)V(queue)[4])(queue);
        if (deviceReported) LiveDeviceChildren = children;
        if (errors != null) throw new InvalidOperationException(errors.ToString());
    }
}
