#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

// Each surface owns one queue. Register detached imports under the presentation gate,
// after compositor use has completed. Never await retirement on the presentation path.
internal sealed class CompositionResourceRetirement
{
    private readonly HashSet<Task> _pending = new();
    private List<Exception>? _failures;

    public void Retire(IImportedGpuResource? resource)
    {
        if (resource == null) return;
        Task pending;
        try
        {
            var release = resource.DisposeAsync();
            if (release.IsCompletedSuccessfully)
            {
                release.GetAwaiter().GetResult();
                return;
            }
            pending = release.AsTask();
        }
        catch (Exception ex)
        {
            lock (_pending) (_failures ??= []).Add(ex);
            return;
        }

        lock (_pending) _pending.Add(pending);
        _ = pending.ContinueWith(static (task, owner) =>
            ((CompositionResourceRetirement)owner!).Complete(task), this,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void Complete(Task task)
    {
        lock (_pending)
        {
            if (!_pending.Remove(task)) return;
            if (task.IsFaulted) (_failures ??= []).AddRange(task.Exception!.InnerExceptions);
            if (task.IsCanceled) (_failures ??= []).Add(new TaskCanceledException(task));
        }
    }

    public async Task DrainAsync()
    {
        Task[] outstanding;
        lock (_pending)
        {
            outstanding = _pending.Count == 0 ? Array.Empty<Task>() : [.. _pending];
        }

        // Completion can run on a compositor thread. Account for failures exactly once
        // even when the continuation has not yet run when WhenAll completes.
        if (outstanding.Length > 0)
        {
            await Task.WhenAll(outstanding).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            foreach (var task in outstanding) Complete(task);
        }
        lock (_pending)
        {
            if (_failures == null) return;
            var failures = _failures;
            _failures = null;
            throw new AggregateException("Could not release imported graphics resources.", failures);
        }
    }
}
