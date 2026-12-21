#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

// The UI owns this gate. A render holds it from acquisition through its last
// compositor callback. Closing must yield to that callback on the same UI thread.
internal sealed class NativeMeshPresentationGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Task? _close;

    internal bool IsClosed { get; private set; }
    internal Task WaitAsync() => _gate.WaitAsync();
    internal void Release() => _gate.Release();

    internal Task CloseAsync(Action releaseResources)
    {
        IsClosed = true;
        return _close ??= CloseCoreAsync(releaseResources);
    }

    internal async Task ResetAsync(Action releaseResources)
    {
        if (IsClosed)
        {
            if (_close != null) await _close.ConfigureAwait(true);
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (!IsClosed)
            {
                releaseResources();
            }
        }
        finally { _gate.Release(); }
    }

    private async Task CloseCoreAsync(Action releaseResources)
    {
        await _gate.WaitAsync().ConfigureAwait(true);
        try { releaseResources(); }
        finally { _gate.Release(); }
    }
}
