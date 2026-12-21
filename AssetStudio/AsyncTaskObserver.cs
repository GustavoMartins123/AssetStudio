#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio;

/// <summary>
/// Observes background and UI-event tasks so unexpected faults are logged cleanly
/// instead of going unobserved or crashing the process.
/// </summary>
public static class AsyncTaskObserver
{
    public static void Observe(Task task, string operationName, Action<Exception>? onError = null)
        => Observe(task, operationName, onError, ignoreObjectDisposed: true);

    public static void Observe(
        Task task,
        string operationName,
        Action<Exception>? onError,
        bool ignoreObjectDisposed)
    {
        if (task == null)
        {
            return;
        }

        if (task.IsCompletedSuccessfully || task.IsCanceled)
        {
            return;
        }

        var safeName = NormalizeName(operationName);
        if (task.IsFaulted)
        {
            HandleAggregateFault(task.Exception, safeName, onError, ignoreObjectDisposed);
            return;
        }

        _ = task.ContinueWith(
            static (completedTask, state) =>
            {
                var (name, errorCallback, ignoreDisposed) = ((string, Action<Exception>?, bool))state!;
                HandleAggregateFault(completedTask.Exception, name, errorCallback, ignoreDisposed);
            },
            (safeName, onError, ignoreObjectDisposed),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    public static Task RunGuardedUiEventAsync(Func<Task> action, string eventName, Action<Exception>? onError = null)
        => RunGuardedUiEventAsync(action, eventName, onError, ignoreObjectDisposed: true);

    public static async Task RunGuardedUiEventAsync(
        Func<Task> action,
        string eventName,
        Action<Exception>? onError,
        bool ignoreObjectDisposed)
    {
        if (action == null)
        {
            return;
        }

        var safeName = NormalizeName(eventName);
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException) when (ignoreObjectDisposed)
        {
        }
        catch (Exception ex)
        {
            LogAndNotify(safeName, ex, onError);
        }
    }

    private static void HandleAggregateFault(
        AggregateException? aggregate,
        string operationName,
        Action<Exception>? onError,
        bool ignoreObjectDisposed)
    {
        if (aggregate == null)
        {
            return;
        }

        var flattened = aggregate.Flatten();
        for (var i = 0; i < flattened.InnerExceptions.Count; i++)
        {
            var inner = flattened.InnerExceptions[i];
            if (inner is OperationCanceledException)
            {
                continue;
            }

            if (ignoreObjectDisposed && inner is ObjectDisposedException)
            {
                continue;
            }

            LogAndNotify(operationName, inner, onError);
        }
    }

    private static void LogAndNotify(string operationName, Exception exception, Action<Exception>? onError)
    {
        try
        {
            Logger.Error($"Unhandled error in '{operationName}'.", exception);
        }
        catch
        {
        }

        if (onError == null)
        {
            return;
        }

        try
        {
            onError(exception);
        }
        catch
        {
        }
    }

    private static string NormalizeName(string? name)
        => string.IsNullOrWhiteSpace(name) ? "background-task" : name.Trim();
}
